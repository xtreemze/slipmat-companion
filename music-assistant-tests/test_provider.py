"""The plugin inside Music Assistant: commands, token flow, and the byte relay.

Upstream originals are served by a real aiohttp server (with Range support) and the
plugin's route runs in a real aiohttp app, so byte-identity and range handling are
exercised end to end. MA itself is stubbed at the provider boundary.
"""

from __future__ import annotations

import hashlib
import os
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import aiohttp
import pytest
from aiohttp import web
from music_assistant_models.enums import ContentType, ProviderType, StreamType
from music_assistant_models.errors import InvalidDataError, MediaNotFoundError
from music_assistant_models.media_items.audio_format import AudioFormat
from music_assistant_models.streamdetails import StreamDetails

from music_assistant.providers.slipmat import (
    SOURCE_ROUTE,
    SUPPORTED_FEATURES,
    SlipmatCompanionProvider,
)

from music_assistant.providers.slipmat.source_tokens import SourceTokenStore

AUDIO = os.urandom(300_000)
API_KEY = "jf-secret-api-key"


def mapping(provider: str, item_id: str, *, available: bool = True, quality: int = 0):
    return SimpleNamespace(
        provider_instance=provider, item_id=item_id, available=available, quality=quality
    )


def details(stream_type: StreamType, path, provider="jellyfin--1", item_id="jf-1", key=None):
    return StreamDetails(
        provider=provider,
        item_id=item_id,
        audio_format=AudioFormat(
            content_type=ContentType.FLAC, sample_rate=96000, bit_depth=24, channels=2
        ),
        stream_type=stream_type,
        path=path,
        duration=180,
        size=len(AUDIO),
        decryption_key=key,
    )


@pytest.fixture
async def upstream(aiohttp_server):
    """A Jellyfin-like origin: /Audio/{id}/stream?static=true&api_key=... with ranges."""
    seen: list[dict[str, str]] = []

    async def handler(request: web.Request) -> web.StreamResponse:
        seen.append(dict(request.headers))
        if request.query.get("api_key") != API_KEY:
            return web.Response(status=401)
        body = AUDIO
        status = 200
        headers = {"Content-Type": "audio/flac", "Accept-Ranges": "bytes", "Set-Cookie": "x=1"}
        if rng := request.headers.get("Range"):
            start, _, end = rng.removeprefix("bytes=").partition("-")
            first, last = int(start), int(end) if end else len(AUDIO) - 1
            body = AUDIO[first : last + 1]
            status = 206
            headers["Content-Range"] = f"bytes {first}-{last}/{len(AUDIO)}"
        return web.Response(status=status, body=body, headers=headers)

    app = web.Application()
    app.router.add_get("/Audio/{id}/stream", handler)
    server = await aiohttp_server(app)
    server.seen = seen
    return server


@pytest.fixture
async def plugin(aiohttp_client, upstream, tmp_path):
    routes: dict[str, object] = {}
    commands: dict[str, object] = {}
    session = aiohttp.ClientSession()

    mass = MagicMock()
    mass.http_session = session
    mass.http_session_no_ssl = session
    mass.register_api_command = MagicMock(
        side_effect=lambda name, handler, **_: (
            commands.setdefault(name, handler) and (lambda: commands.pop(name))
        )
    )
    mass.webserver.register_dynamic_route = MagicMock(
        side_effect=lambda path, handler: (
            routes.setdefault(path, handler) and (lambda: routes.pop(path))
        )
    )
    manifest = MagicMock()
    manifest.type = ProviderType.PLUGIN
    manifest.domain = "slipmat"
    config = MagicMock()
    config.name = "Slipmat companion"
    config.instance_id = "slipmat"
    config.get_value = MagicMock(return_value="GLOBAL")
    provider = SlipmatCompanionProvider(mass, manifest, config, SUPPORTED_FEATURES)
    await provider.handle_async_init()
    await provider.loaded_in_mass()

    jellyfin = MagicMock()
    jellyfin.get_stream_details = AsyncMock(
        return_value=details(
            StreamType.HTTP,
            str(upstream.make_url(f"/Audio/jf-1/stream?static=true&api_key={API_KEY}")),
        )
    )
    flac_file = tmp_path / "a.flac"
    flac_file.write_bytes(AUDIO)
    local = MagicMock()
    local.get_stream_details = AsyncMock(
        return_value=details(StreamType.LOCAL_FILE, str(flac_file), provider="filesystem--1")
    )
    spotify = MagicMock()
    spotify.get_stream_details = AsyncMock(
        return_value=details(StreamType.CUSTOM, None, provider="spotify--1")
    )
    providers = {"jellyfin--1": jellyfin, "filesystem--1": local, "spotify--1": spotify}
    mass.get_provider = MagicMock(side_effect=providers.get)

    tracks = {
        "lib-1": [
            mapping("spotify--1", "sp-1", quality=50),
            mapping("jellyfin--1", "jf-1", quality=10),
        ],
        "lib-2": [mapping("filesystem--1", "fs-1")],
        "lib-3": [mapping("spotify--1", "sp-3"), mapping("jellyfin--1", "jf-3", available=False)],
    }

    async def get_item(media_type, item_id, provider, allow_update_metadata=True):
        if item_id not in tracks:
            raise MediaNotFoundError(item_id)
        return SimpleNamespace(provider_mappings=tracks[item_id])

    mass.music.get_item = AsyncMock(side_effect=get_item)

    app = web.Application()

    async def dispatch(request: web.Request) -> web.StreamResponse:
        return await routes[SOURCE_ROUTE](request)

    app.router.add_route("*", SOURCE_ROUTE, dispatch)
    client = await aiohttp_client(app)
    yield SimpleNamespace(
        provider=provider, commands=commands, routes=routes, client=client, upstream=upstream
    )
    await session.close()


async def test_registers_commands_and_route(plugin) -> None:
    assert set(plugin.commands) == {"slipmat/capabilities", "slipmat/source/resolve"}
    assert SOURCE_ROUTE in plugin.routes
    caps = await plugin.commands["slipmat/capabilities"]()
    assert caps["authoritative"] is False
    assert caps["modules"]["originalSource"] is True


async def test_resolve_skips_non_original_mappings_and_never_leaks_the_upstream(plugin) -> None:
    result = await plugin.commands["slipmat/source/resolve"]("lib-1")
    assert result["available"] is True
    assert result["provider"] == "jellyfin--1"
    assert result["representation"] == "original"
    assert result["audioFormat"] == {
        "contentType": "flac",
        "sampleRate": 96000,
        "bitDepth": 24,
        "channels": 2,
    }
    assert result["url"].startswith(f"{SOURCE_ROUTE}?token=")
    assert API_KEY not in repr(result)
    assert "Audio" not in repr(result)


async def test_full_stream_is_byte_identical(plugin) -> None:
    result = await plugin.commands["slipmat/source/resolve"]("lib-1")
    response = await plugin.client.get(result["url"], headers={"Cookie": "c=1"})
    assert response.status == 200
    body = await response.read()
    assert hashlib.sha256(body).hexdigest() == hashlib.sha256(AUDIO).hexdigest()
    assert response.headers["Access-Control-Allow-Origin"] == "*"
    assert "Set-Cookie" not in response.headers
    assert "Cookie" not in plugin.upstream.seen[-1]


async def test_range_requests_are_relayed(plugin) -> None:
    result = await plugin.commands["slipmat/source/resolve"]("lib-1")
    response = await plugin.client.get(result["url"], headers={"Range": "bytes=1000-1999"})
    assert response.status == 206
    assert response.headers["Content-Range"] == f"bytes 1000-1999/{len(AUDIO)}"
    assert await response.read() == AUDIO[1000:2000]


async def test_short_source_lease_expires_and_is_resolved_again(plugin) -> None:
    now = 100.0
    plugin.provider._tokens = SourceTokenStore(lambda: now)
    caps = await plugin.provider.get_capabilities()
    assert caps["modules"]["shortOriginalSourceLease"] is True

    resolve = plugin.commands["slipmat/source/resolve"]
    first = await resolve("lib-1", lease_seconds=30)
    assert first["expiresInSeconds"] == 30
    async with plugin.client.get(first["url"], headers={"Range": "bytes=0-7"}) as response:
        assert response.status == 206
        assert response.headers["Cache-Control"] == "private, no-store"
        assert await response.read() == AUDIO[:8]

    now += 30.0
    read_count = len(plugin.upstream.seen)
    async with plugin.client.get(first["url"]) as response:
        assert response.status == 404
    assert len(plugin.upstream.seen) == read_count

    refreshed = await resolve("lib-1", lease_seconds=30)
    assert refreshed["url"] != first["url"]
    assert refreshed["expiresInSeconds"] == 30
    assert plugin.provider.mass.music.get_item.await_count == 2
    async with plugin.client.get(refreshed["url"], headers={"Range": "bytes=8-15"}) as response:
        assert response.status == 206
        assert await response.read() == AUDIO[8:16]


async def test_omitting_lease_preserves_legacy_expiry(plugin) -> None:
    plugin.provider._tokens = SourceTokenStore(lambda: 100.0)
    result = await plugin.provider.resolve_source("lib-1")
    assert result["expiresInSeconds"] == 6 * 60 * 60


@pytest.mark.parametrize("seconds", [0, 29, 121, True, 30.5, "30"])
async def test_invalid_leases_do_not_resolve_or_mint_tokens(plugin, seconds) -> None:
    with pytest.raises(InvalidDataError, match="between 30 and 120"):
        await plugin.provider.resolve_source("lib-1", lease_seconds=seconds)
    plugin.provider.mass.music.get_item.assert_not_awaited()
    assert len(plugin.provider._tokens) == 0


async def test_local_files_are_served_with_ranges(plugin) -> None:
    result = await plugin.commands["slipmat/source/resolve"]("lib-2")
    assert result["provider"] == "filesystem--1"
    full = await plugin.client.get(result["url"])
    assert await full.read() == AUDIO
    part = await plugin.client.get(result["url"], headers={"Range": "bytes=10-19"})
    assert part.status == 206
    assert await part.read() == AUDIO[10:20]


async def test_unavailable_tracks_explain_why(plugin) -> None:
    assert await plugin.commands["slipmat/source/resolve"]("lib-3") == {
        "available": False,
        "reasons": ["multi-part-or-missing-path"],
    }
    assert await plugin.commands["slipmat/source/resolve"]("missing") == {
        "available": False,
        "reasons": ["no-provider-mapping"],
    }


async def test_bad_tokens_and_methods_are_refused(plugin) -> None:
    assert (await plugin.client.get(f"{SOURCE_ROUTE}?token=nope")).status == 404
    assert (await plugin.client.get(SOURCE_ROUTE)).status == 404
    result = await plugin.commands["slipmat/source/resolve"]("lib-1")
    assert (await plugin.client.post(result["url"])).status == 405
    preflight = await plugin.client.options(result["url"])
    assert preflight.status == 204
    assert "Range" in preflight.headers["Access-Control-Allow-Headers"]


async def test_upstream_errors_become_bad_gateway_without_details(plugin) -> None:
    result = await plugin.commands["slipmat/source/resolve"]("lib-1")
    jellyfin = plugin.provider.mass.get_provider("jellyfin--1")
    jellyfin.get_stream_details.return_value = details(
        StreamType.HTTP, str(plugin.upstream.make_url("/Audio/jf-1/stream?api_key=wrong"))
    )
    response = await plugin.client.get(result["url"])
    assert response.status == 502
    assert "api_key" not in await response.text()


async def test_unload_unregisters_and_revokes(plugin) -> None:
    result = await plugin.commands["slipmat/source/resolve"]("lib-1")
    token_url = result["url"]
    handler = plugin.routes[SOURCE_ROUTE]
    await plugin.provider.unload()
    assert plugin.commands == {}
    assert plugin.routes == {}
    plugin.routes[SOURCE_ROUTE] = handler  # keep the app route alive to probe the token
    assert (await plugin.client.get(token_url)).status == 404
