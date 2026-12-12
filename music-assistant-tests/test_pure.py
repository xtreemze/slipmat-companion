"""Pure helpers: tokens, source plan, capability document."""

from __future__ import annotations

import json
import pathlib

import pytest

from music_assistant.providers.slipmat.capabilities import build_capabilities
from music_assistant.providers.slipmat.source_plan import (
    FORWARDED_REQUEST_HEADERS,
    OriginalSource,
    UnsupportedSource,
    pick_headers,
    plan_original_source,
)
from music_assistant.providers.slipmat.source_tokens import SourceTokenStore

REPO = pathlib.Path(__file__).resolve().parent.parent


class Clock:
    def __init__(self) -> None:
        self.now = 100.0

    def __call__(self) -> float:
        return self.now


def counter_tokens():
    count = 0

    def factory() -> str:
        nonlocal count
        count += 1
        return f"t{count}"

    return factory


def test_token_grants_one_item_until_expiry() -> None:
    clock = Clock()
    store = SourceTokenStore(clock, ttl_seconds=60, token_factory=counter_tokens())
    token, grant = store.mint("jellyfin--abc", "track-1", "user-1")
    assert grant.expires_at == 160.0
    assert store.resolve(token) == grant
    clock.now = 159.9
    assert store.resolve(token) is not None
    clock.now = 160.0
    assert store.resolve(token) is None
    assert len(store) == 0


def test_token_store_is_bounded_and_evicts_oldest() -> None:
    clock = Clock()
    store = SourceTokenStore(clock, ttl_seconds=60, max_tokens=2, token_factory=counter_tokens())
    first, _ = store.mint("p", "1", None)
    clock.now += 1
    store.mint("p", "2", None)
    clock.now += 1
    store.mint("p", "3", None)
    assert len(store) == 2
    assert store.resolve(first) is None


def test_unknown_and_empty_tokens_resolve_to_nothing() -> None:
    store = SourceTokenStore(Clock())
    assert store.resolve("") is None
    assert store.resolve("nope") is None
    with pytest.raises(ValueError):
        store.mint("", "1", None)


def test_default_tokens_are_unguessable() -> None:
    store = SourceTokenStore(Clock())
    a, _ = store.mint("p", "1", None)
    b, _ = store.mint("p", "1", None)
    assert a != b
    assert len(a) >= 32


@pytest.mark.parametrize(
    ("stream_type", "path", "key", "expected"),
    [
        (
            "http",
            "https://jf.local/Audio/1/stream?static=true",
            None,
            OriginalSource("http", "https://jf.local/Audio/1/stream?static=true"),
        ),
        ("local_file", "/music/a.flac", None, OriginalSource("file", "/music/a.flac")),
        ("http", "https://x", "secret", UnsupportedSource("encrypted-stream")),
        ("encrypted_http", "https://x", None, UnsupportedSource("stream-type-encrypted_http")),
        ("hls", "https://x/m3u8", None, UnsupportedSource("stream-type-hls")),
        ("custom", None, None, UnsupportedSource("multi-part-or-missing-path")),
        ("http", ["a", "b"], None, UnsupportedSource("multi-part-or-missing-path")),
        ("http", "file:///etc/passwd", None, UnsupportedSource("invalid-http-path")),
    ],
)
def test_plan_original_source(stream_type, path, key, expected) -> None:
    assert plan_original_source(stream_type, path, key) == expected


def test_pick_headers_forwards_only_range_headers() -> None:
    headers = {"Range": "bytes=0-1", "Cookie": "x", "Authorization": "y"}
    assert pick_headers(headers, FORWARDED_REQUEST_HEADERS) == {"Range": "bytes=0-1"}
    assert pick_headers(object(), FORWARDED_REQUEST_HEADERS) == {}


def test_capabilities_match_the_shared_schema() -> None:
    jsonschema = pytest.importorskip("jsonschema")
    schema = json.loads(
        (REPO / "schema" / "server-extension-capabilities-v1.schema.json").read_text()
    )
    for original in (True, False):
        doc = build_capabilities("0.1.0", original_source=original)
        jsonschema.validate(doc, schema)
        assert doc["authoritative"] is False
        assert doc["modules"]["originalSource"] is original
    assert build_capabilities("0.1.0", original_source=False)["degradedReasons"] == [
        "original-source-unavailable"
    ]
