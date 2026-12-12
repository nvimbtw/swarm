"""Overlap warning: report each Swarm-mode session's git branch and changed files to its backend.

Solo sessions report nothing. Git runs as a subprocess with a timeout and never takes the index lock, so
reporting cannot block the event loop or interfere with the user's own git commands. Reports go out only
when the snapshot (or the registration it belongs to) changed.
"""
import asyncio
import json
import os
from urllib.parse import urlsplit

import aiohttp

from .backend import BackendError

MAX_FILES = 500
MAX_PATH_CHARS = 1024
# Leaves room for the envelope and registration fields within one socket frame.
MAX_FILES_BYTES = 48 * 1024
GIT_TIMEOUT = 5
GIT_OUTPUT_BYTES = 4 * 1024 * 1024
# Wait after a Swarm request finishes, so the agent's final edits are on disk.
POKE_DELAY = 3


def normalize_remote(url):
    """A credential-free repository identity that matches SSH, HTTPS and scp-style remotes of one repo.

    git@github.com:Team/App.git, https://user:token@github.com/team/app and ssh://git@github.com:22/team/app/
    all become github.com/team/app. Local paths and file:// remotes return None (machine-specific).
    """
    if not isinstance(url, str):
        return None
    url = url.strip()
    if not url:
        return None
    if "://" in url:
        try:
            parts = urlsplit(url)
            host = parts.hostname
        except ValueError:
            return None
        if parts.scheme == "file" or not host:
            return None
        path = parts.path
    else:
        # scp-like syntax: [user@]host:path, where the colon comes before any slash.
        head, colon, path = url.partition(":")
        if not colon or "/" in head or not head or len(head) == 1:  # len 1: a Windows drive letter
            return None
        host = head.rsplit("@", 1)[-1]
    path = path.strip("/")
    if path.endswith(".git"):
        path = path[:-4].rstrip("/")
    if not path or not host:
        return None
    identity = f"{host}/{path}".lower()
    return identity if identity.isprintable() and len(identity) <= 300 else None


async def git(cwd, *args, timeout=GIT_TIMEOUT):
    """Run one read-only git command; None on any failure or timeout."""
    environment = {**os.environ, "GIT_OPTIONAL_LOCKS": "0", "GIT_TERMINAL_PROMPT": "0", "LC_ALL": "C"}
    try:
        process = await asyncio.create_subprocess_exec(
            "git", "-c", "core.quotepath=off", *args, cwd=cwd, env=environment,
            stdin=asyncio.subprocess.DEVNULL, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL)
    except (OSError, ValueError):
        return None
    async def collect():
        chunks, size = [], 0
        while chunk := await process.stdout.read(65536):
            size += len(chunk)
            if size > GIT_OUTPUT_BYTES:
                return None  # Too large to report (e.g. an unignored dependency tree).
            chunks.append(chunk)
        await process.wait()
        return b"".join(chunks)

    try:
        output = await asyncio.wait_for(collect(), timeout)
    except (TimeoutError, asyncio.TimeoutError):
        output = None
    finally:
        if process.returncode is None:
            process.kill()
            await process.wait()
    if output is None or process.returncode != 0:
        return None
    return output.decode("utf-8", "surrogateescape")


def parse_status(output):
    """Paths from `git status --porcelain=v1 -z`, including both sides of renames and copies."""
    paths = []
    entries = iter(output.split("\0"))
    for entry in entries:
        if len(entry) < 4:
            continue
        status, path = entry[:2], entry[3:]
        paths.append(path)
        if "R" in status or "C" in status:
            source = next(entries, "")
            if source:
                paths.append(source)
    return paths


async def default_base(root):
    """The remote default branch: origin/HEAD, else origin/main or origin/master. None if absent."""
    head = await git(root, "symbolic-ref", "-q", "refs/remotes/origin/HEAD")
    candidates = [head.strip()] if head and head.strip() else []
    candidates += ["refs/remotes/origin/main", "refs/remotes/origin/master"]
    for ref in candidates:
        if await git(root, "rev-parse", "--verify", "-q", ref + "^{commit}") is not None:
            return ref
    return None


async def snapshot(workspace):
    """{"repo", "branch", "files", "truncated"} for the repository containing `workspace`, or None."""
    if not workspace or not os.path.isdir(workspace):
        return None
    root = await git(workspace, "rev-parse", "--show-toplevel")
    if not root or not root.strip():
        return None
    root = root.strip()
    repo = normalize_remote(await git(root, "remote", "get-url", "origin"))
    if repo is None:
        roots = await git(root, "rev-list", "--max-parents=0", "HEAD")
        first = sorted(roots.split())[0] if roots and roots.split() else None
        if first is None:
            return None  # No remote and no commit: nothing a teammate could share.
        repo = "root:" + first
    branch = await git(root, "symbolic-ref", "--short", "-q", "HEAD")
    if not branch or not branch.strip():
        commit = await git(root, "rev-parse", "--short", "HEAD")
        branch = "detached@" + commit.strip() if commit and commit.strip() else None
    else:
        branch = branch.strip()
    files = set()
    status = await git(root, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames")
    if status is None:
        return None
    files.update(parse_status(status))
    base = await default_base(root)
    if base:
        committed = await git(root, "diff", "--name-only", "-z", "--no-renames", base + "...HEAD")
        if committed:
            files.update(path for path in committed.split("\0") if path)
    files = sorted(path for path in files if 0 < len(path) <= MAX_PATH_CHARS and path.isprintable())
    truncated = False
    if len(files) > MAX_FILES:
        files, truncated = files[:MAX_FILES], True
    while files and len(json.dumps(files, ensure_ascii=False).encode()) > MAX_FILES_BYTES:
        files, truncated = files[:len(files) * 3 // 4], True
    if branch is not None:
        branch = branch[:255] if branch.isprintable() else None
    return {"repo": repo, "branch": branch, "files": files, "truncated": truncated}


class ActivityReporter:
    """Periodically sends `session.activity` for Swarm-mode sessions, only when something changed."""

    def __init__(self, connector, interval=60.0):
        self.connector = connector
        self.interval = interval
        self.sent = {}  # (origin, session ID) -> what the current socket last accepted
        self.wake = asyncio.Event()

    def poke(self):
        """Report soon, e.g. after a Swarm request finished."""
        self.wake.set()

    async def run(self):
        while True:
            try:
                await asyncio.wait_for(self.wake.wait(), self.interval)
                await asyncio.sleep(POKE_DELAY)
            except (TimeoutError, asyncio.TimeoutError):
                pass
            self.wake.clear()
            try:
                await self.report_all()
            except (OSError, ValueError, KeyError, TypeError, AttributeError):
                pass  # Best effort: a malformed attachment must not stop reporting for the others.

    async def report_all(self):
        snapshots = {}
        live = set()
        for link in list(self.connector.links.values()):
            for session in list(link.sessions.values()):
                registration = session["registration"]
                key = (link.origin, registration["sessionId"])
                live.add(key)
                if link.state != "connected" or session.get("state") != "registered" or link.ws is None:
                    continue
                previous = self.sent.get(key)
                if previous is not None and previous["socket"] is not link.ws:
                    previous = None  # A new socket: the backend dropped the old snapshot on disconnect.
                if registration.get("mode") != "swarm":
                    # Privacy: Solo sessions report nothing; withdraw anything sent while in Swarm mode.
                    session.pop("overlaps", None)
                    if previous is not None and previous["report"].get("repo") is not None:
                        await self.send(link, session, key, {"repo": None})
                    continue
                workspace = session.get("workspace")
                if workspace not in snapshots:
                    snapshots[workspace] = await snapshot(workspace)
                report = snapshots[workspace] or {"repo": None}
                if previous is None and report.get("repo") is None:
                    continue  # Nothing to report and nothing to withdraw.
                digest = (registration.get("projectId"), registration.get("name"), report)
                if previous is not None and previous["digest"] == digest:
                    continue
                await self.send(link, session, key, report, digest)
        for key in list(self.sent):
            if key not in live:
                self.sent.pop(key)

    async def send(self, link, session, key, report, digest=None):
        session_id = session["registration"]["sessionId"]
        socket = link.ws
        try:
            response = await link.request("session.activity", {"sessionId": session_id, **report})
        except (BackendError, TimeoutError, OSError, ValueError, aiohttp.ClientError):
            return  # Retried on the next pass: nothing was recorded as sent.
        self.sent[key] = {"socket": socket, "report": report, "digest": digest}
        overlaps = (response.get("payload") or {}).get("overlaps")
        if isinstance(overlaps, list) and link.sessions.get(session_id) is session:
            if report.get("repo") is None or session["registration"].get("mode") != "swarm":
                overlaps = []
            session["overlaps"] = overlaps

