# Measure first-page Jellyfin catalog cost

Slipmat can open and browse a Jellyfin library without Audio Gateway. The
first page must use Jellyfin's current-user catalog, not a second index, a
filesystem walk, or a cache keyed only by a library ID. The Companion's
`events/track/batch` API serves queue-adjacent playback enrichment, can enqueue
analysis, and isn't a first-paint browse path. The optional artwork palette
also isn't needed to display the first rows.

## Compare count cost on an isolated catalog

Use Jellyfin with a synthetic, already indexed library, a regular test-user
token scoped to that library, and Audio Gateway installed if measuring its
optional negotiation. Put the token in the `JELLYFIN_BROWSE_TOKEN` environment
variable, not in command arguments or source control. Use loopback or HTTPS:

```sh
python3 scripts/measure_catalog_first_page.py http://127.0.0.1:8096 LIBRARY_GUID \
  --kind MusicAlbum --limit 30 --trials 6 --probe-companion
```

The runner alternates count-enabled and count-disabled stock `/Items`
requests and checks that every response has the same ordered IDs. It reports
median response body bytes, time until headers are available, and time for
the complete body. These are HTTP measurements, not user-perceived paint time
or disk bytes. The approximate first-page query requests image references (not
image binaries) and does not request user data or every filter used by the app.
For the default Slipmat Artists grid's page size and projected fields, use
`--kind MusicArtist --limit 60`. This matches that route's two explicit fields,
not its complete sort/filter/cache behavior or first paint. A successful result does not authorize removing the
count from pagination: verify next-page detection and total-dependent UI
against the exact client query before changing it.

The companion capability probe runs afterward and without the user token. Its
absence or an HTTP error does not fail a valid catalog comparison. No catalog
requests are sent to the Companion. All requests are GETs, with no redirects,
no image/media URLs, and no refresh or extraction endpoints. On a VFS-backed
test, confirm the absence of original-source GETs at the metered origin rather
than assuming catalog-only URLs prove this invariant. Do not query during scan,
playback or automated enrichment and attribute their traffic to the runner.

Use separate cold runs or a stable warmed server when comparing candidates.
Record server/plugin builds, dataset size, both HTTP timing distributions and
ordered-ID parity. Repeat as a restricted test user before proposing a server
read accelerator. Treat any candidate that changes visibility, returns a
different page, blocks on missing Companion, or silently drops pagination
semantics as a failed comparison.

## Verify the runner

```sh
python3 -m unittest discover -s scripts/tests -p test_measure_catalog_first_page.py -v
```

This standard-library test starts only a local synthetic HTTP origin. It checks
bounded request arguments, order of both count arms, parity failure, and optional
plugin absence. It doesn't benchmark live Jellyfin or certify a speedup.
