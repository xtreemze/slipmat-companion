# Slipmat companion for Music Assistant

A Music Assistant `plugin` provider (domain `slipmat`). It lets the Slipmat player use a
Music Assistant library while Slipmat keeps its own player, queue, transitions and DSP.

Music Assistant only streams to its own player queues. This plugin closes that gap by
serving a track's **original encoded bytes** to Slipmat, one track at a time.

## API

| Surface | Scope | What it does |
| --- | --- | --- |
| `slipmat/capabilities` (WebSocket command) | any signed-in user | Returns the shared `server-extension-capabilities-v1` document (`authoritative: false`). |
| `slipmat/source/resolve` (WebSocket command) | `library_read` | Arguments `item_id` and `provider_instance_id_or_domain` (default `library`). Picks the best available provider mapping whose stream is an original, then mints a source token. Optional `lease_seconds` requests a 30–120-second lease. Returns `{available, url, expiresInSeconds, provider, providerItemId, representation, audioFormat, durationSeconds, sizeBytes}`, or `{available: false, reasons}`. |
| `GET/HEAD /slipmat/source?token=…` | token | Relays the original bytes with HTTP `Range` support and CORS headers. |

Only plain HTTP and local-file streams count as originals. Encrypted, HLS, ICY, custom and
multi-part streams are refused with a reason, so Slipmat can label a track instead of
guessing. Music Assistant's Jellyfin provider streams Jellyfin's `?static=true` original
file, so the relay can preserve the original encoded bytes. This does not certify playback output.

## Security

- The token, minted behind Music Assistant's own authentication, is the only credential
  the route accepts. It names one track. Clients that see
  `modules.shortOriginalSourceLease: true` should pass `lease_seconds` (30–120)
  and call the authenticated resolve command again for the same library item
  before the next request needs a fresh grant. This rechecks the item and its
  provider mapping; the old URL is never extended. Responses are marked
  `private, no-store`. Omitting `lease_seconds` keeps the v0 six-hour default.
  At most 512 tokens are live. Unloading the plugin revokes them all; closing
  a WebSocket does not revoke already issued URLs, and expiry applies to new
  requests, not a transfer already in progress.
- The route **proxies and never redirects**. Upstream URLs can embed provider API keys
  (the Jellyfin provider does), so they never leave the server. Only `Range` and `If-Range`
  are forwarded upstream, and only content headers come back.

## Install

The plugin is meant for Music Assistant's community catalog, which installs from this
repository's `providers/slipmat` folder. Until the catalog lists it, copy the folder into
the Music Assistant server's development providers folder.

## Tests

```bash
# from a Music Assistant server checkout with its dev dependencies installed
python -m pytest music-assistant-tests
```

The tests run the real route against a real aiohttp origin, which checks range relay and
byte identity, and stub Music Assistant at the provider boundary. They were last run
against music-assistant/server `e53b636` (API schema 132).
