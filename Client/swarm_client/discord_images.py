"""Fetch opted-in Discord attachments after the authorized metadata read."""
import asyncio
import base64
from pathlib import PurePath

import aiohttp
from mcp.types import ImageContent
from yarl import URL


CDN_HOSTS = {"cdn.discordapp.com", "media.discordapp.net"}
IMAGE_EXTENSIONS = {
    ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg",
    ".webp": "image/webp", ".gif": "image/gif",
}
IMAGE_TYPES = set(IMAGE_EXTENSIONS.values())
MAX_IMAGES = 3
MAX_IMAGE_BYTES = 4 * 1024 * 1024
MAX_PAGE_IMAGE_BYTES = 8 * 1024 * 1024
DOWNLOAD_WINDOW = 6


def _image_signature(data):
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "image/png"
    if data.startswith(b"\xff\xd8\xff"):
        return "image/jpeg"
    if data.startswith((b"GIF87a", b"GIF89a")):
        return "image/gif"
    if data.startswith(b"RIFF") and data[8:12] == b"WEBP":
        return "image/webp"
    return None


def _cdn_url(value):
    try:
        url = URL(value, encoded=True)
        if (url.scheme == "https" and url.raw_host in CDN_HOSTS and url.port == 443
                and url.raw_user is None and url.raw_password is None):
            return url
    except (TypeError, ValueError):
        pass
    return None


def _size_reason(size, remaining):
    if size > MAX_IMAGE_BYTES:
        return "too_large"
    if size > remaining:
        return "over_budget"
    return None


async def _download(session, url, mime_type, remaining, time_left):
    try:
        async with session.get(url, allow_redirects=False,
                               timeout=aiohttp.ClientTimeout(total=min(time_left, 3))) as response:
            if response.status != 200:
                return None, "download_failed"
            if response.content_type not in {mime_type, "application/octet-stream"}:
                return None, "unsupported_type"
            if response.content_length is not None:
                reason = _size_reason(response.content_length, remaining)
                if reason:
                    return None, reason
            data = bytearray()
            async for chunk in response.content.iter_chunked(64 * 1024):
                reason = _size_reason(len(data) + len(chunk), remaining)
                if reason:
                    return None, reason
                data.extend(chunk)
            if _image_signature(data) != mime_type:
                return None, "unsupported_type"
            return data, None
    except (aiohttp.ClientError, OSError, TimeoutError, ValueError):
        return None, "download_failed"


async def read_attachment_images(messages):
    results, images = [], []
    remaining = MAX_PAGE_IMAGE_BYTES
    clock = asyncio.get_running_loop().time
    deadline = clock() + DOWNLOAD_WINDOW
    # Keep signed URLs scoped to direct requests to the allowlisted hosts.
    async with aiohttp.ClientSession(trust_env=False, cookie_jar=aiohttp.DummyCookieJar(),
                                     auto_decompress=False, headers={"Accept-Encoding": "identity"}) as session:
        for message in reversed(messages):
            for index, attachment in enumerate(message["attachments"]):
                name = attachment["name"]
                result = {"messageId": message["id"], "attachmentIndex": index, "name": name}
                mime_type = attachment.get("contentType") or IMAGE_EXTENSIONS.get(PurePath(name).suffix.lower(), "")
                mime_type = mime_type.split(";", 1)[0].strip().lower()
                reason = _size_reason(attachment.get("size") or 0, remaining)
                url = _cdn_url(attachment.get("url"))
                time_left = deadline - clock()
                if mime_type not in IMAGE_TYPES:
                    result.update(status="skipped", reason="unsupported_type")
                elif url is None:
                    result.update(status="unavailable", reason="invalid_cdn_url")
                elif reason or len(images) >= MAX_IMAGES or remaining == 0:
                    result.update(status="skipped", reason=reason or "over_budget")
                elif time_left <= 0:
                    result.update(status="unavailable", reason="download_timeout")
                else:
                    data, reason = await _download(session, url, mime_type, remaining, time_left)
                    if data is None:
                        result.update(status="unavailable" if reason == "download_failed" else "skipped",
                                      reason=reason)
                    else:
                        result.update(status="included", imageIndex=len(images), mimeType=mime_type)
                        images.append(ImageContent(type="image", mimeType=mime_type,
                                                   data=base64.b64encode(data).decode("ascii")))
                        remaining -= len(data)
                results.append(result)
    return results, images
