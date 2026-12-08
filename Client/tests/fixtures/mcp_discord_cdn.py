"""Stdio MCP entry point with a deterministic Discord CDN transport."""
from contextlib import asynccontextmanager
from pathlib import Path
import sys
from types import SimpleNamespace

import aiohttp

from swarm_client.cli import main


MIB = 1024 * 1024
FORMATS = {
    ".png": (b"\x89PNG\r\n\x1a\n", "image/png"),
    ".jpg": (b"\xff\xd8\xff", "image/jpeg"),
    ".webp": (b"RIFF\x00\x00\x00\x00WEBP", "image/webp"),
    ".gif": (b"GIF89a", "image/gif"),
}
SIZES = {
    "stream-large.png": 4 * MIB + 1,
    "full.png": 4 * MIB,
    "almost-full.png": 4 * MIB - 8,
    "over-total.png": 9,
    "fits-remaining.gif": 8,
}


class ImageStream:
    def __init__(self, size, signature):
        self.size = size
        self.signature = signature

    async def iter_chunked(self, chunk_size):
        yield self.signature
        remaining = self.size - len(self.signature)
        while remaining:
            length = min(chunk_size, remaining)
            yield b"\0" * length
            remaining -= length


@asynccontextmanager
async def cdn_get(session, url, *, allow_redirects, timeout):
    assert url.raw_host in {"cdn.discordapp.com", "media.discordapp.net"}
    assert url.raw_query_string == "ex=123&hm=test%2Fsignature"
    assert not allow_redirects
    with calls.open("a") as log:
        log.write(url.name + "\n")
    signature, mime = FORMATS[Path(url.name).suffix]
    yield SimpleNamespace(
        status={"old-link.png": 404, "redirect.png": 302}.get(url.name, 200),
        content_type=mime, content_length=None,
        content=ImageStream(SIZES.get(url.name, len(signature)), signature),
    )


if __name__ == "__main__":
    calls = Path(sys.argv.pop(1))
    aiohttp.ClientSession.get = cdn_get
    main()
