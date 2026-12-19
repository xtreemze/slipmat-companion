# Sidecar-first cloud music scans

Tracks remain in the read-only rclone VFS projection. Jellyfin owns the indexed
catalog, and Music Assistant should import the indexed catalog through Jellyfin's
API, not mount or separately scan the same cloud folder. Slipmat can use either
provider surface without making a second catalog or changing playback authority.

## What sidecars do and don't replace

- Supply an `album.nfo` and adjacent `cover.jpg` or `folder.jpg`; use `artist.nfo`
  only for a tested artist-folder layout. Keep tags on the original media as
  before. An album NFO describes a **Jellyfin album**, not each track's duration,
  stream layout, disc/track position or identity. Do not substitute empty files
  or write directly into Jellyfin's catalog database.
- Companion's [cloud-safe policy](rclone-cloud.md) disables the separate Audio
  Image Extractor and loudness, chapter/trickplay extraction, realtime
  monitoring, and writes beside media; it leaves adjacent artwork available.
  Companion's scheduled analysis skips VFS tracks. None of those settings switches
  off Jellyfin's normal file probe.
- Source inspection of [Jellyfin's album NFO provider](https://github.com/jellyfin/jellyfin/blob/bed024824397680afd7e1f6758988006c0715621/MediaBrowser.XbmcMetadata/Providers/AlbumNfoProvider.cs)
  shows it reads `album.nfo`. The [local artwork provider](https://github.com/jellyfin/jellyfin/blob/bed024824397680afd7e1f6758988006c0715621/MediaBrowser.LocalMetadata/Images/LocalImageProvider.cs)
  recognizes adjacent art separately. The [audio file prober](https://github.com/jellyfin/jellyfin/blob/bed024824397680afd7e1f6758988006c0715621/MediaBrowser.Providers/MediaInfo/AudioFileProber.cs)
  invokes the media encoder for ordinary audio files and consumes runtime, stream
  and tag information; restricting probes of remote **shortcuts** is not a switch
  for ordinary VFS files. Source inspection is not measured behavior of a
  specific packaged Jellyfin build.
- On-demand playback, seeking, and explicit original-byte requests may read the
  original track. Meter those separately. A warm rescan with no transfer proves
  reuse, not that pristine indexing is payload-free.

## Reproducible, bounded probe

Use an isolated Jellyfin with its own data, a synthetic fixture (at least three
albums, multi-disc and embedded-art-only controls), and separate empty rclone
cache directories. Keep Jellyfin/Companion/rclone builds, chunk flags, memory
buffer, online metadata/image options and mount topology constant. Never point
the test at a production remote, service or library.

For an HTTP fixture origin in the same network namespace as rclone:

```sh
python3 scripts/meter_vfs_fixture.py /path/to/synthetic-fixture --port 18787 2>origin.jsonl
# In another terminal, with the disposable rclone profile pointed at this HTTP origin:
RCLONE_HTTP_URL=http://127.0.0.1:18787/ rclone --config /dev/null ls :http:
```

The Python fixture is HTTP, not WebDAV: the origin does not implement DAV
discovery. If testing WebDAV, use the same tally on a disposable DAV origin,
including DAV discovery methods; don't replace the production remote with the
test protocol. The HTTP fixture supports ordinary listings, HEAD, full GET and
single explicit byte ranges and logs category, method, status and response-body
bytes written, not filenames or credentials. This measures source response body
bytes accepted by the HTTP socket, not disk allocation or production cloud
billing.

Run each cold case against a clean Jellyfin catalog and VFS cache:

1. Originals with embedded tags, external sidecars absent, cloud-safe policy on.
2. Same originals plus NFO and adjacent artwork, cloud-safe unchanged.
3. Same sidecars, relaunch the origin with `--deny-audio-get` (HTTP 503 for
   original GETs; HEAD, listings, NFO and art still work). No playing or explicit
   analysis during a scan. Start counting before mount; separately label setup,
   scan and playback windows. Restarts and warm rescans are additional runs.

For each run record audio GET attempts (including 503), bytes written for audio,
sidecars and listings separately, first visibility/scan completion, 3-album and
track counts, expected disc/track order, duration, identifiers, displayed artwork
and reported scan errors. Check direct read or range seek in the enabled case as
a positive control. The original-free requirement passes only if discovery and
catalog parity complete with **zero original GETs**; zero bytes with requests
denied is evidence the scan tried to probe and is not a pass. Without a verified
result, do not claim sidecars make scans probe-free. See
[#62](https://github.com/xtreemze/slipmat-companion/issues/62) for the remaining
catalog research and [#82](https://github.com/xtreemze/slipmat-companion/issues/82)
for the broader mounted-library PoC.

### Harness checks

```sh
python3 -m unittest discover -s scripts/tests -p test_meter_vfs_fixture.py -v
```

A macOS smoke check with rclone 1.76.0 confirmed that `ls :http:` used listing
GETs and file HEADs with no audio GET; an explicit `cat --offset 3 --count 3`
returned the expected three bytes with one audio GET (206). This validates the
HTTP meter's positive and negative controls, not Jellyfin's scan behavior.

### Observed cold WebDAV indexing

An isolated Jellyfin **12.4.0** server scanned six synthetic tracks in three albums
via **rclone 1.75.2** on a metered loopback WebDAV origin, with `--vfs-cache-mode full`.
Both arms used a fresh Jellyfin database, a cold VFS cache, three identical
`album.nfo` files and three adjacent `folder.jpg` files. Internet metadata, real-time
monitoring, LUFS, chapter and trickplay extraction were off; Audio ImageFetchers
was empty. Measurements exclude HTTP headers.

| Initial catalog pass | Original audio GETs / bytes | Sidecar GETs / bytes | Observed catalog |
| --- | ---: | ---: | --- |
| Allow original reads | 6 ranged / 18,019,598 | 6 ranged / 2,880 | All six exact track titles and durations; all three NFO descriptions and covers |
| Deny original reads with HTTP 503 | 10 denied / 0 successful | 0 / 0 | Filenames only; no durations, album NFO descriptions or covers in the observed pass |

The allow arm recorded 18,506 bytes of listing responses. The deny arm recorded
seven listing PROPFIND requests and one root control GET. Sidecars did not make
this initial scan payload-free: Jellyfin requested originals even when they were
denied, and the resulting catalog lacked metadata. This comparison does not
cover every refresh mode, warm cache behavior, or a different catalog projection.
