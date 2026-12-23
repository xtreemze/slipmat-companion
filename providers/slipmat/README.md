# Slipmat companion for Music Assistant

A Music Assistant `plugin` provider (domain `slipmat`). It lets the Slipmat player use a
Music Assistant library while Slipmat keeps its own player, queue, transitions and DSP.

Music Assistant only streams to its own player queues. This plugin closes that gap by
serving a track's **original encoded bytes** to Slipmat, one track at a time.

## API

| Surface | Scope | What it does |
| --- | --- | --- |
| `slipmat/capabilities` (WebSocket command) | any signed-in user | Returns the shared `server-extension-capabilities-v1` document (`authoritative: false`). |
| `slipmat/source/resolve` (WebSocket command) | `library_read` | Arguments `item_id` and `provider_instance_id_or_domain` (default `library`). Picks the best available provider mapping whose stream is an original, then mints a short-lived token. Returns `{available, url, expiresInSeconds, provider, providerItemId, representation, audioFormat, durationSeconds, sizeBytes}`, or `{available: false, reasons}`. |
| `GET/HEAD /slipmat/source?token=…` | token | Relays the original bytes with HTTP `Range` support and CORS headers. |

Only plain HTTP and local-file streams count as originals. Encrypted, HLS, ICY, custom and
multi-part streams are refused with a reason, so Slipmat can label a track instead of
guessing. Music Assistant's Jellyfin provider streams Jellyfin's `?static=true` original
file, so Jellyfin-backed tracks stay bit-perfect.

## Security

- The token, minted behind Music Assistant's own authentication, is the only credential
  the route accepts. It names one track and expires after 6 hours. At most 512 tokens are
  live, and unloading the plugin revokes them all. This follows Music Assistant's own
  `/preview` token pattern.
- The route **proxies and never redirects**. Upstream URLs can embed provider API keys
  (the Jellyfin provider does), so they never leave the server. Only `Range` and `If-Range`
  are forwarded upstream, and only content headers come back.

## Install

The plugin is meant for Music Assistant's community catalog, which installs from this
repository's `providers/slipmat` folder. Until the catalog lists it, copy the folder into
the Music Assistant server's development providers folder. On Home Assistant, use the
[Music Assistant DEV SERVER app](https://contributors.music-assistant.io/providers/building-a-provider/#on-home-assistant)
with `provider_repo` set to `xtreemze/slipmat-companion@<commit>`, replacing `<commit>`
with the tested revision. Use the dev app's separate data; do not run it alongside
another Music Assistant app on the same host, because they share ports.

## Tests

```bash
# from a Music Assistant server checkout with its dev dependencies installed
python -m pytest music-assistant-tests
```

The tests run the real route against a real aiohttp origin, which checks range relay and
byte identity, and stub Music Assistant at the provider boundary. They were last run
against music-assistant/server `e53b636` (API schema 132).

For a real-server smoke test, use a current Music Assistant server checkout that
provides `music_assistant.testing`, with its test dependencies and the dependencies
from its bundled Sendspin provider installed. Run:

```bash
python -m pytest -rs music-assistant-tests/test_server_startup.py
```

This test starts a temporary server on loopback, with device discovery disabled.
It configures the companion using the authenticated API and verifies command and
HTTP route registration and removal. A skip means the checkout lacks the upstream
test fixture; it is not a pass. The smoke test does not connect to Jellyfin or certify
playback through Slipmat.
