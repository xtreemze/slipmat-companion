"""
Slipmat companion plugin for Music Assistant.

Slipmat keeps its own player, queue and transitions. Music Assistant only streams
to its own player queues, so this plugin gives the Slipmat client the provider's
original encoded bytes for one track at a time:

- ``slipmat/capabilities``: the server-extension capability document.
- ``slipmat/source/resolve``: picks a provider mapping whose stream is an original
  (plain HTTP or local file) and mints a short-lived token for it.
- ``GET /slipmat/source?token=...``: relays those bytes with HTTP range support.
  The upstream URL (which may embed a provider API key, as MA's Jellyfin provider
  does) never leaves the server: the route proxies, it never redirects.

The plugin is optional acceleration and never authoritative; Slipmat treats a
missing or unhealthy plugin as "original source unavailable".
"""

from __future__ import annotations

import mimetypes
import time
from collections.abc import Callable
from contextlib import suppress
from typing import TYPE_CHECKING, Any

from aiohttp import ClientError, ClientTimeout, web
from music_assistant_models.auth import Scope
from music_assistant_models.enums import MediaType
from music_assistant_models.errors import InvalidDataError, MediaNotFoundError

from music_assistant.controllers.webserver.helpers.auth_middleware import get_current_user
from music_assistant.models.plugin import PluginProvider

from .capabilities import build_capabilities
from .source_plan import (
    FORWARDED_REQUEST_HEADERS,
    RELAYED_RESPONSE_HEADERS,
    OriginalSource,
    UnsupportedSource,
    pick_headers,
    plan_original_source,
)
from .source_tokens import SourceTokenStore, is_short_lease

if TYPE_CHECKING:
    from music_assistant_models.config_entries import ProviderConfig
    from music_assistant_models.enums import ProviderFeature
    from music_assistant_models.provider import ProviderManifest

    from music_assistant.mass import MusicAssistant
    from music_assistant.models import ProviderInstanceType

PLUGIN_VERSION = "0.1.0"
SOURCE_ROUTE = "/slipmat/source"
CHUNK_SIZE = 256 * 1024
# A cold file behind a cloud (rclone VFS) mount can take many seconds to produce its first
# byte and minutes to stream in full, and Slipmat preloads whole tracks. aiohttp's default
# 300 s *total* timeout would cut those off, so bound only connect and stalls between reads.
UPSTREAM_TIMEOUT = ClientTimeout(total=None, connect=15, sock_connect=15, sock_read=120)
CORS_HEADERS = {
    "Cache-Control": "private, no-store",
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Methods": "GET, HEAD, OPTIONS",
    "Access-Control-Allow-Headers": "Range, If-Range",
    "Access-Control-Expose-Headers": "Content-Length, Content-Range, Accept-Ranges, ETag",
}
SUPPORTED_FEATURES: set[ProviderFeature] = set()


async def setup(
    mass: MusicAssistant, manifest: ProviderManifest, config: ProviderConfig
) -> ProviderInstanceType:
    """Initialize the provider instance."""
    return SlipmatCompanionProvider(mass, manifest, config, SUPPORTED_FEATURES)


class SlipmatCompanionProvider(PluginProvider):
    """Serve original track sources to Slipmat clients."""

    _tokens: SourceTokenStore
    _unregister: list[Callable[[], None]]

    async def handle_async_init(self) -> None:
        """Set up the token store."""
        self._tokens = SourceTokenStore(clock=time.monotonic)
        self._unregister = []

    async def loaded_in_mass(self) -> None:
        """Register the API commands and the source route."""
        self._unregister.append(
            self.mass.register_api_command("slipmat/capabilities", self.get_capabilities)
        )
        self._unregister.append(
            self.mass.register_api_command(
                "slipmat/source/resolve",
                self.resolve_source,
                required_scope=Scope.LIBRARY_READ,
            )
        )
        self._unregister.append(
            self.mass.webserver.register_dynamic_route(SOURCE_ROUTE, self._serve_source)
        )

    async def unload(self, is_removed: bool = False) -> None:
        """Remove everything this plugin registered and forget all tokens."""
        for remove in self._unregister:
            with suppress(Exception):
                remove()
        self._unregister.clear()
        self._tokens.revoke_all()
        await super().unload(is_removed)

    async def get_capabilities(self) -> dict[str, Any]:
        """Return the Slipmat server-extension capability document."""
        return build_capabilities(PLUGIN_VERSION, original_source=True)

    async def resolve_source(
        self,
        item_id: str,
        provider_instance_id_or_domain: str = "library",
        lease_seconds: int | None = None,
    ) -> dict[str, Any]:
        """
        Mint a source token for one track.

        :param item_id: Track id, as Slipmat received it from MA.
        :param provider_instance_id_or_domain: Provider of that id ("library" for MA's library).
        :param lease_seconds: Optional short grant duration, 30-120 seconds inclusive.
        """
        if lease_seconds is not None and not is_short_lease(lease_seconds):
            msg = "Source lease must be an integer between 30 and 120 seconds"
            raise InvalidDataError(msg)
        candidates = await self._candidate_mappings(item_id, provider_instance_id_or_domain)
        reasons: list[str] = []
        for provider_id, provider_item_id in candidates:
            details = await self._stream_details(provider_id, provider_item_id)
            if details is None:
                reasons.append("provider-unavailable")
                continue
            plan = plan_original_source(
                str(details.stream_type), details.path, details.decryption_key
            )
            if isinstance(plan, UnsupportedSource):
                reasons.append(plan.reason)
                continue
            user = get_current_user()
            token, grant = self._tokens.mint(
                provider_id,
                provider_item_id,
                user.user_id if user else None,
                lease_seconds=lease_seconds,
            )
            fmt = details.audio_format
            return {
                "available": True,
                "url": f"{SOURCE_ROUTE}?token={token}",
                "expiresInSeconds": self._tokens.remaining_seconds(grant),
                "provider": provider_id,
                "providerItemId": provider_item_id,
                "representation": "original",
                "audioFormat": {
                    "contentType": str(fmt.content_type),
                    "sampleRate": fmt.sample_rate,
                    "bitDepth": fmt.bit_depth,
                    "channels": fmt.channels,
                },
                "durationSeconds": details.duration,
                "sizeBytes": details.size,
            }
        return {"available": False, "reasons": reasons or ["no-provider-mapping"]}

    async def _candidate_mappings(
        self, item_id: str, provider_instance_id_or_domain: str
    ) -> list[tuple[str, str]]:
        """Return (provider instance, item id) pairs to try, best first."""
        try:
            track = await self.mass.music.get_item(
                MediaType.TRACK,
                item_id,
                provider_instance_id_or_domain,
                allow_update_metadata=False,
            )
        except MediaNotFoundError:
            return []
        mappings = sorted(
            getattr(track, "provider_mappings", ()) or (),
            key=lambda m: (m.available, m.quality),
            reverse=True,
        )
        return [(m.provider_instance, m.item_id) for m in mappings if m.available]

    async def _stream_details(self, provider_id: str, item_id: str) -> Any:
        provider = self.mass.get_provider(provider_id)
        if provider is None or not hasattr(provider, "get_stream_details"):
            return None
        try:
            return await provider.get_stream_details(item_id, MediaType.TRACK)
        except MediaNotFoundError:
            return None

    async def _serve_source(self, request: web.Request) -> web.StreamResponse:
        if request.method == "OPTIONS":
            return web.Response(status=204, headers=CORS_HEADERS)
        if request.method not in ("GET", "HEAD"):
            raise web.HTTPMethodNotAllowed(request.method, ["GET", "HEAD", "OPTIONS"])
        grant = self._tokens.resolve(request.query.get("token", ""))
        if grant is None:
            raise web.HTTPNotFound(reason="Unknown or expired source token", headers=CORS_HEADERS)
        details = await self._stream_details(grant.provider_instance_id_or_domain, grant.item_id)
        if details is None:
            raise web.HTTPNotFound(reason="Source no longer available", headers=CORS_HEADERS)
        plan = plan_original_source(str(details.stream_type), details.path, details.decryption_key)
        if not isinstance(plan, OriginalSource):
            raise web.HTTPConflict(reason=plan.reason, headers=CORS_HEADERS)
        if plan.kind == "file":
            content_type = mimetypes.guess_type(plan.location)[0] or "application/octet-stream"
            return web.FileResponse(
                plan.location, headers={**CORS_HEADERS, "Content-Type": content_type}
            )
        return await self._relay_http(request, plan.location, bool(details.verify_ssl))

    async def _relay_http(
        self, request: web.Request, url: str, verify_ssl: bool
    ) -> web.StreamResponse:
        session = self.mass.http_session if verify_ssl else self.mass.http_session_no_ssl
        upstream_headers = pick_headers(request.headers, FORWARDED_REQUEST_HEADERS)
        # bytes must be the stored original, so never let the origin compress them
        upstream_headers["Accept-Encoding"] = "identity"
        response: web.StreamResponse | None = None
        try:
            async with session.request(
                request.method, url, headers=upstream_headers, timeout=UPSTREAM_TIMEOUT
            ) as upstream:
                if upstream.status not in (200, 206, 416):
                    # never echo the upstream URL: it may embed a provider API key
                    self.logger.warning("Upstream source answered HTTP %s", upstream.status)
                    raise web.HTTPBadGateway(headers=CORS_HEADERS)
                headers = {
                    **CORS_HEADERS,
                    **pick_headers(upstream.headers, RELAYED_RESPONSE_HEADERS),
                }
                headers.setdefault("Accept-Ranges", "bytes")
                response = web.StreamResponse(status=upstream.status, headers=headers)
                await response.prepare(request)
                if request.method == "GET":
                    async for chunk in upstream.content.iter_chunked(CHUNK_SIZE):
                        await response.write(chunk)
                await response.write_eof()
                return response
        except ConnectionResetError:
            # the player left (seek, skip, or tab closed): leaving the `async with` above
            # already closed the upstream request, which stops the origin reading the file
            self.logger.debug("Slipmat client closed the source stream early")
            if response is not None:
                return response
            raise web.HTTPBadRequest(headers=CORS_HEADERS) from None
        except TimeoutError as err:
            self.logger.warning("Upstream source timed out")
            raise web.HTTPGatewayTimeout(headers=CORS_HEADERS) from err
        except ClientError as err:
            self.logger.warning("Upstream source request failed: %s", type(err).__name__)
            raise web.HTTPBadGateway(headers=CORS_HEADERS) from err
