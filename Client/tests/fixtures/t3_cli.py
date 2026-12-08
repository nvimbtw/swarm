"""Small test CLI for T3's show/list/send contract."""
import json
from pathlib import Path
import sys
import uuid


args = sys.argv[1:]
assert args[0] == "thread" and "--json" in args
verb = args[1]
state = Path(__file__).with_name("t3_state.json")
config = json.loads(state.read_text())
if verb == "show":
    with state.with_suffix(".shown").open("a") as log:
        log.write(args[-1] + "\n")
    if config.get("gone"):
        print(f"Thread {args[-1]} is no longer available.", file=sys.stderr)
        sys.exit(1)
    related = config.get("threads", {})
    if args[-1] in related:
        # Other threads: {"parent": ..., "relationship": "subagent" | None, "settled": bool}.
        parent = related[args[-1]]
        print(json.dumps({"thread": {"threadId": args[-1], "parentThreadId": parent["parent"],
                                     "relationshipToParent": parent["relationship"],
                                     "settled": parent.get("settled", False)}}))
        sys.exit(0)
    assert args[-1] == config["id"]
    print(json.dumps({"thread": {"threadId": config["id"], "worktreePath": config["workspace"],
                                 "model": config.get("model"), "archived": config.get("archived", False),
                                 "settled": config.get("settled", False),
                                 "parentThreadId": None, "relationshipToParent": None}}))
elif verb == "list":
    print(json.dumps([{"threadId": config["id"]}]))
elif verb == "send":
    assert "--wait" in args and args[-2:] == [config["id"], "-"]
    message = sys.stdin.read()
    with state.with_suffix(".sent").open("a") as log:
        log.write(json.dumps(message) + "\n")
    if "lost result" in message:
        sys.exit(1)
    if "needs approval" in message:
        print(json.dumps({"threadId": config["id"], "runId": str(uuid.uuid4()), "status": "waiting"}))
        sys.exit(2)
    print(json.dumps({"threadId": config["id"], "runId": str(uuid.uuid4()),
                      "status": "completed", "reply": "T3 final answer"}))
else:
    raise AssertionError(verb)
