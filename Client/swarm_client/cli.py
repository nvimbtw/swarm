import argparse
import asyncio
import json
import os
import shutil
from pathlib import Path
import sys
import uuid

from .harness import IDENTITY_ENV
from .storage import backend_origin, project_settings, read_json, write_json


async def rpc(home, request):
    if os.name == "nt":
        endpoint = read_json(home / "connector.json", {})
        if not isinstance(endpoint, dict) or not isinstance(endpoint.get("port"), int) or not endpoint.get("token"):
            raise OSError("Connector is not running.")
        reader, writer = await asyncio.open_connection("127.0.0.1", endpoint["port"], limit=1024 * 1024)
        request = {**request, "_auth": endpoint["token"]}
    else:
        reader, writer = await asyncio.open_unix_connection(str(home / "connector.sock"), limit=1024 * 1024)
    try:
        writer.write((json.dumps(request, ensure_ascii=False) + "\n").encode())
        await writer.drain()
        wait = 60 if request.get("operation") == "connect" else 40 if request.get("operation") == "agent" else 20
        return json.loads(await asyncio.wait_for(reader.readline(), wait))
    finally:
        writer.close()
        await writer.wait_closed()


async def execute(args, parser):
    home = Path(args.home).expanduser().resolve()
    if args.command == "serve":
        from .service import serve
        await serve(home)
        return
    if args.command == "status":
        return await rpc(home, {"operation": "status"})
    workspace = Path(args.workspace).expanduser().resolve()
    saved = project_settings(workspace)
    backend = args.backend or saved.get("backend")
    if not backend:
        parser.error("Supply --backend or save project settings with connect first.")
    backend = backend_origin(backend)
    request = {"operation": args.command, "backend": backend}
    if args.command == "pair-complete":
        code = sys.stdin.readline().strip() if args.code_stdin else input("Discord pairing code: ").strip()
        if len(code) != 8 or not code.isascii() or not code.isdigit():
            raise ValueError("The pairing code must contain eight digits.")
        request["code"] = code
    if args.command == "connect":
        project = args.project or saved.get("project_id")
        if not project:
            parser.error("Supply --project (a project label for this prototype).")
        if not workspace.is_dir():
            raise ValueError("Workspace does not exist.")
        detected = next((name for name in ("t3", "claude", "codex")
                         if os.environ.get(IDENTITY_ENV[name])), None)
        harness = args.harness or detected
        if not harness:
            raise ValueError("Harness identity unavailable. Run inside the conversation or supply --harness and its exact ID.")
        if detected == "t3" and harness in {"codex", "claude"}:
            raise ValueError("This is a T3-managed conversation. Use --harness t3.")
        name = args.name or saved.get("session_name_prefix", workspace.name) + "-" + harness
        mode = args.mode or saved.get("mode", "solo")
        for value, limit in ((name, 80), (project, 100), (harness, 40)):
            if not value.strip() or len(value) > limit or any(ord(c) < 32 for c in value):
                raise ValueError("Invalid session name, project, or harness.")
        current_id = os.environ.get(IDENTITY_ENV.get(harness, ""))
        harness_id = args.harness_session_id or current_id
        if current_id and harness_id != current_id:
            raise ValueError("The supplied ID differs from the current harness conversation.")
        if harness_id and (len(harness_id) > 250 or not harness_id[0].isalnum() or
                           any(c.isspace() or ord(c) < 32 for c in harness_id)):
            raise ValueError("Invalid harness conversation ID.")
        control = args.control if args.control is not None else harness in IDENTITY_ENV
        if control and harness in {"claude", "t3"} and not harness_id:
            raise ValueError(f"Run inside the conversation with {IDENTITY_ENV[harness]} or supply its exact ID.")
        if harness_id and harness == "claude":
            harness_id = str(uuid.UUID(harness_id))
        request.update(workspace=str(workspace), project=project, name=name, harness=harness,
                       mode=mode, harness_session_id=harness_id,
                       name_explicit=args.name is not None, mode_explicit=args.mode is not None,
                       control=control, codex_socket=args.codex_socket)
        if harness == "t3":
            installed = Path.home() / ".t3/bin/t3"
            cli = os.environ.get("T3CODE_CLI_PATH") or shutil.which("t3") or (str(installed) if installed.is_file() else None)
            request.update(t3_cli=cli, t3_home=os.environ.get("T3CODE_HOME"))
    if args.command == "disconnect":
        request["session_id"] = args.session
    result = await rpc(home, request)
    if args.command == "connect" and "session" in result:
        write_json(workspace / ".swarm" / "config.json", {
            "version": 1, "backend": backend, "project_id": project,
            "session_name_prefix": saved.get("session_name_prefix", workspace.name), "mode": mode})
        # Return backend confirmation when possible, rather than treating a queued registration as connected.
        session_id = result["session"]["registration"]["sessionId"]
        for _ in range(40):
            if result["status"] != "pending":
                break
            await asyncio.sleep(0.25)
            status = await rpc(home, {"operation": "status"})
            link = next((b for b in status["backends"] if b["backend"] == backend), None)
            if link and link["state"] == "pairing_required":
                return {"status": "pairing_required", "backend": backend}
            session = next((s for s in link["sessions"] if s["registration"]["sessionId"] == session_id), None) if link else None
            if session:
                result = {"status": session["state"], "session": session}
    if args.command == "connect" and "session" in result:
        result["mcp"] = result["session"].get("mcp", {"ready": False, "state": "unavailable"})
        controlled = result["session"]["registration"].get("control", False)
        result["delivery"] = {"ready": controlled and result["status"] == "registered",
            "state": "enabled" if controlled else "registration_only"}
        if not controlled:
            if harness == "claude" and control:
                result["delivery"].update(state="verify_channel",
                    hint="Run swarm_status in Claude Code with the Swarm channel enabled, then let Claude reply to the probe.")
            else:
                result["delivery"]["hint"] = "This session is hidden from Discord /agent until control is enabled."
    return result


def main():
    parser = argparse.ArgumentParser(description="Local Swarm connector")
    parser.add_argument("--home", default=os.environ.get("SWARM_HOME", str(Path.home() / ".swarm")))
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("serve", help="Run the shared local service in the foreground")
    commands.add_parser("status", help="Inspect the local service and its session states")
    hook = commands.add_parser("claude-session-hook", help="Record live Claude Code identity for the channel")
    hook.add_argument("receiver")
    mcp = commands.add_parser("mcp", help="Serve session-bound Discord MCP tools over stdio")
    mcp.add_argument("--backend", help="Backend origin; defaults to workspace preferences")
    mcp.add_argument("--workspace", default=str(Path.cwd()))
    mcp.add_argument("--session", help="Swarm attachment ID (from connect)")
    mcp.add_argument("--harness-session-id", help="Native thread ID; defaults to CODEX_THREAD_ID")
    automatic = mcp.add_mutually_exclusive_group()
    automatic.add_argument("--auto", action="store_true", help="Route using Codex per-call thread metadata")
    automatic.add_argument("--auto-harness", choices=["claude", "t3"],
                           help="Route using the harness-provided ID of this stdio process")
    for command in ("pair-start", "pair-complete", "connect", "disconnect", "sessions"):
        sub = commands.add_parser(command)
        sub.add_argument("--backend", help="HTTP(S) backend origin, e.g. http://localhost:5142")
        sub.add_argument("--workspace", default=str(Path.cwd()))
        if command == "pair-complete":
            sub.add_argument("--code-stdin", action="store_true", help="Read the code from stdin without a prompt")
        if command == "connect":
            sub.add_argument("--project")
            sub.add_argument("--name")
            sub.add_argument("--harness", help="Override automatic detection of t3, claude or codex")
            sub.add_argument("--harness-session-id")
            delivery = sub.add_mutually_exclusive_group()
            delivery.add_argument("--control", dest="control", action="store_true", default=None,
                                  help="Verify and enable Discord delivery (default for Codex, Claude and T3)")
            delivery.add_argument("--registration-only", dest="control", action="store_false",
                                  help="Explicitly register metadata without Discord delivery")
            sub.add_argument("--codex-socket", help="Optional absolute path to the existing Codex daemon control socket")
            sub.add_argument("--mode", choices=["solo", "swarm"])
        if command == "disconnect":
            sub.add_argument("--session", required=True)
    args = parser.parse_args()
    if args.command == "claude-session-hook":
        from .claude import session_hook
        session_hook(args.home, args.receiver, json.loads(sys.stdin.read(65536)))
        return
    if args.command == "mcp":
        # Stdout belongs exclusively to MCP JSON-RPC, including startup failures.
        try:
            from .mcp import create_server
            server = create_server(args.home, args.backend, session_id=args.session,
                                   harness_session_id=args.harness_session_id, workspace=args.workspace,
                                   auto=args.auto, auto_harness=args.auto_harness)
            if args.auto_harness == "claude":
                from .claude_mcp import run_claude_mcp
                asyncio.run(run_claude_mcp(server))
            else:
                server.run(transport="stdio")
        except (ValueError, OSError) as error:
            print(str(error), file=sys.stderr)
            sys.exit(1)
        return
    try:
        result = asyncio.run(execute(args, parser))
    except (OSError, TimeoutError):
        result = {"status": "error", "error": "service_unavailable",
                  "hint": "Start 'swarm serve' with the same --home in another shell."}
    except (ValueError, RuntimeError) as error:
        result = {"status": "error", "error": str(error)}
    except KeyboardInterrupt:
        return
    if result is not None:
        print(json.dumps(result, indent=2))
        if result.get("status") in {"error", "pairing_required", "pending", "rejected"}:
            sys.exit(1)
        if args.command == "connect" and result.get("session", {}).get("control_requested"):
            if not (result.get("delivery", {}).get("ready") and result.get("mcp", {}).get("ready")):
                sys.exit(1)


if __name__ == "__main__":
    main()
