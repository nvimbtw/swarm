"""Small test CLI for T3's show/list/send/start contract."""
import json
from pathlib import Path
import sys
import uuid


args = sys.argv[1:]
assert args[0] == "thread" and "--json" in args
verb = args[1]
state = Path(__file__).with_name("t3_state.json")
config = json.loads(state.read_text())
# Threads created with `thread start`: {"workspace": ..., "model": ...}. They live in a project folder,
# so (like real T3) they have no worktree path and are found through `thread list --project`.
spawned = config.get("spawned", {})


def option(name):
    return args[args.index(name) + 1] if name in args else None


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
    if args[-1] in spawned:
        print(json.dumps({"thread": {"threadId": args[-1], "worktreePath": None,
                                     "model": spawned[args[-1]].get("model"), "archived": False, "settled": False,
                                     "parentThreadId": None, "relationshipToParent": None}}))
        sys.exit(0)
    assert args[-1] == config["id"]
    print(json.dumps({"thread": {"threadId": config["id"], "worktreePath": config["workspace"],
                                 "model": config.get("model"), "archived": config.get("archived", False),
                                 "settled": config.get("settled", False),
                                 "parentThreadId": None, "relationshipToParent": None}}))
elif verb == "list":
    project = option("--project")
    print(json.dumps([{"threadId": config["id"]}] +
                     [{"threadId": thread} for thread, data in spawned.items() if data["workspace"] == project]))
elif verb == "send":
    assert "--wait" in args and args[-1] == "-" and args[-2] in [config["id"], *spawned]
    message = sys.stdin.read()
    with state.with_suffix(".sent").open("a") as log:
        log.write(json.dumps(message) + "\n")
    if "lost result" in message:
        sys.exit(1)
    if "needs approval" in message:
        print(json.dumps({"threadId": args[-2], "runId": str(uuid.uuid4()), "status": "waiting"}))
        sys.exit(2)
    print(json.dumps({"threadId": args[-2], "runId": str(uuid.uuid4()),
                      "status": "completed", "reply": "T3 final answer"}))
elif verb == "start":
    assert args[-1] == "-" and args[-3] == "--"
    workspace = args[-2]
    message = sys.stdin.read()
    with state.with_suffix(".started").open("a") as log:
        log.write(json.dumps({"args": args[2:-3], "workspace": workspace, "message": message}) + "\n")
    if "outside" in workspace:
        print(f"No T3 Code project matches '{workspace}'. Pass a project id or a path inside a project.",
              file=sys.stderr)
        sys.exit(1)
    thread = "thread:spawned:" + str(uuid.uuid4())
    spawned[thread] = {"workspace": workspace, "model": option("--model") or "gpt-5.5"}
    state.write_text(json.dumps({**config, "spawned": spawned}))
    print(json.dumps({"threadId": thread, "projectId": "project-1", "runId": "run:" + thread}))
else:
    raise AssertionError(verb)
