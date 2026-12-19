"""
Decide how one Music Assistant stream can reach Slipmat (pure).

Slipmat's renderer needs the provider's original encoded bytes. Only two MA stream
types carry those without MA decoding them first: a plain HTTP URL and a local
file. Everything else (encrypted, HLS, ICY, custom generators, multi-part paths)
is refused here with a reason, so Slipmat can label the track as unavailable for
bit-perfect playback instead of guessing. A labelled transcode fallback is a later
capability.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Literal

OriginalKind = Literal["http", "file"]

# MA StreamType values (music_assistant_models.enums.StreamType)
_HTTP_TYPES = frozenset({"http"})
_FILE_TYPES = frozenset({"local_file"})


@dataclass(frozen=True)
class OriginalSource:
    """A stream that can be relayed byte-for-byte."""

    kind: OriginalKind
    location: str  # URL or filesystem path; never sent to the client


@dataclass(frozen=True)
class UnsupportedSource:
    """A stream that cannot be relayed as an original."""

    reason: str


def plan_original_source(
    stream_type: str, path: object, decryption_key: str | None = None
) -> OriginalSource | UnsupportedSource:
    """Classify MA stream details into an original source or a refusal reason."""
    if decryption_key:
        return UnsupportedSource("encrypted-stream")
    if not isinstance(path, str) or not path:
        return UnsupportedSource("multi-part-or-missing-path")
    if stream_type in _HTTP_TYPES:
        if not path.startswith(("http://", "https://")):
            return UnsupportedSource("invalid-http-path")
        return OriginalSource("http", path)
    if stream_type in _FILE_TYPES:
        return OriginalSource("file", path)
    return UnsupportedSource(f"stream-type-{stream_type or 'unknown'}")


# Response headers relayed from an upstream original. Everything else (cookies,
# auth challenges, server banners, upstream redirect targets) is dropped.
RELAYED_RESPONSE_HEADERS = (
    "Content-Type",
    "Content-Length",
    "Content-Range",
    "Accept-Ranges",
    "Last-Modified",
    "ETag",
)

# Request headers forwarded upstream: only what range playback needs.
FORWARDED_REQUEST_HEADERS = ("Range", "If-Range")


def pick_headers(headers: object, allowed: tuple[str, ...]) -> dict[str, str]:
    """Copy only the allowed headers (case-insensitive lookup on a mapping)."""
    picked: dict[str, str] = {}
    getter = getattr(headers, "get", None)
    if getter is None:
        return picked
    for name in allowed:
        value = getter(name)
        if isinstance(value, str) and value:
            picked[name] = value
    return picked
