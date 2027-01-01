# Jellyfin Audio Gateway Plugin

Audio Gateway is an **optional acceleration and enrichment extension** for Slipmat. Jellyfin remains the media server and Slipmat remains fully capable without this plugin.

The plugin may precompute, cache, batch, synchronize, or enrich information that Slipmat can also obtain or own through its client/Rust paths. It must never become the sole owner of a user-visible Slipmat capability.

## Jellyfin catalog installation

For a normal Jellyfin installation, adding the repository and installing **Audio Gateway** is sufficient:

1. Add `https://xtreemze.github.io/slipmat-companion/manifest.json` under **Dashboard → Plugins → Repositories**.
2. Install **Audio Gateway**.
3. Restart Jellyfin.

No separate artifact-store mount or analyzer service is required for the plugin's core batching, podcast acquisition, or subscription-replica capabilities. The plugin creates a writable store under Jellyfin's own data directory automatically.

The dashboard's **Artifact store override** is advanced configuration only. Existing deployments with a real `/store` mount remain compatible, and `SLIPMAT_ARTIFACT_STORE_ROOT` can override the managed path.

Audio analysis is integrated into the plugin and uses the FFmpeg binary already managed by Jellyfin. The companion amplitude fallback is explicitly identified as `awf_v1_riff_mono_u8_peak`; it is a mono RIFF/WAVE u8 max-peak envelope and is not byte-compatible with Slipmat's retired `audiowaveform` `awf_v1_native_mono_b8` DAT format. No second analyzer service, URL, or analyzer container is required. Missing artifacts are queued asynchronously from normal companion requests. Local Jellyfin audio additions/updates are also analyzed through the bounded worker and the daily **Slipmat audio analysis** task. On repeat passes, the task reuses complete local artifacts when their persisted source size and modification time match, without reading the media payload or recomputing its SHA-256 hash. Missing or changed source stamps fall back to a full-source fingerprint before deciding whether to reuse or regenerate artifacts. Size and modification time are an efficient change detector, not a cryptographic guarantee: a replacement preserving both attributes is not detected by this fast path. Cloud-mounted media is intentionally excluded from automatic worker/backfill traversal so the analyzer cannot materialize an entire remote library merely by scanning it. Missing cloud analysis remains request-driven. The integrated analyzer preserves the source-declared sample rate and the first one or two source channels, matching Slipmat's canonical Rust accumulator topology. It writes amplitude envelopes, SLWS v2 five-band spectral tiers with Rust-matching proportional max-pooling for coarse tiers, canonical v6 `SBND` source-boundary evidence, conservative `SRHY` rhythm evidence with Rust-equivalent candidate/phase tie-breaking and f32 BPM quantization, optional checksummed `SHRM` v1 harmonic-key evidence with typed pitch/mode/confidence, and `AnalysisBlocks` containing timing, harmonic, legacy-compatible loudness fields, provider-neutral measured EBU loudness evidence (LUFS/dBTP/LRA with analyzer provenance), and an energy curve. Multichannel sources select their first two lanes rather than downmixing. Missing source stream metadata or weak evidence fails closed while Slipmat retains its local fallback.

### Analysis artifact retention

The plugin dashboard can optionally limit the reproducible analysis sidecar and waveform/spectral cache by total size and idle age. Both limits default to **0 (disabled)** so existing artifacts remain untouched after upgrade. The daily **Slipmat analysis artifact retention** task applies enabled limits, evicts least-recently-requested subjects first when the size cap is exceeded, and skips subjects currently being analyzed or served. It marks intentional eviction in the preserved source stamp so routine local backfill does not immediately recreate evicted artifacts; a later on-demand request can regenerate them. It does not delete source-stamp metadata, Jellyfin catalog/user data, source media, the rclone VFS cache, or the separately bounded Package Inspector material cache. Current use and policy are available from the dashboard and `GET /Plugins/AudioGateway/diagnostics/artifact-retention`.

## Music Assistant plugin

`providers/slipmat/` holds a separate Music Assistant `plugin` provider. It lets Slipmat play a Music Assistant library bit-perfect while Slipmat keeps its own player and queue. See [providers/slipmat/README.md](providers/slipmat/README.md). It shares the `server-extension-capabilities-v1` contract with the Jellyfin plugin and is not part of the Jellyfin package.

## Compatibility policy

This repository carries no legacy plugin/API compatibility surface.

- Supported Jellyfin server: **12.4.0**, the current Jellyfin 12 release targeted by this plugin contract.
- Plugin package references must match that server release exactly.
- `/Plugins/AudioGateway/v1` is removed; there is no v1 compatibility shim.
- When Jellyfin support moves to a new certified release, update and certify the plugin rather than accumulating old-server compatibility code.
- If the plugin is absent, incompatible, unhealthy, or partially configured, Slipmat continues through its canonical client-side path.

## Shipping capability boundary

The current build advertises and ships only capabilities that are already client-owned:

- `analysisArtifacts` — optional precomputed waveform/spectral/analysis artifacts;
- `trackMetadataBatching` — optional reduction of Jellyfin metadata request fan-out;
- `artworkPalette` — optional bounded extraction of provenance-bearing RGB swatches from album/track primary artwork so clients can receive colour evidence in pre-playback metadata instead of decoding artwork locally;
- `podcastDirectorySearch` — optional authenticated server-side Podcast Index search; API credentials never leave the Jellyfin process;
- `podcastSubscriptions` — optional authenticated per-user replica of Slipmat podcast subscription intent for cross-device continuity;
- `podcastFeedRefresh` — optional authenticated bounded server fetch for podcast feeds, chapters, and transcripts when direct browser acquisition is blocked by CORS;
- `directoryResourceFetch` — bounded raw-JSON fallback for client-owned gpodder, Radio Browser, and iptv-org discovery;
- `liveGuideResourceFetch` — bounded XMLTV acquisition for guide URLs published by the current iptv-org catalog; parsing remains client-owned;
- `remoteMediaRelay` — short-lived opaque SSRF-hardened relay for browser media/sample acquisition without exposing a generic proxy;
- native iptv-org Live TV projection — administrator-selected channels published through Jellyfin's `ILiveTvService`, separate from Slipmat's per-user subscription authority.

The following protocol slots intentionally advertise `false`:

- `atlasProjectionCache` — the existing C# Atlas implementation still contains resolver and product-semantic decisions;
- `acquisitionSearch` — the experimental streamrip implementation has no production client-owned equivalent yet;
- `podcastFeedCache` — the fetch endpoint serves public feed responses from a server-side raw-response cache (see below);
- `podcastSnapshotCache` — normalized feed snapshots remain client/provider-owned; the companion fetcher does not persist or normalize them.

Those Atlas/provider sources remain in the repository as refactoring material, but they are excluded from the shipping plugin assembly in `Jellyfin.Plugin.AudioGateway.csproj`. The test project compiles them separately so their behavioral tests remain available while the implementations are reduced to pure cache/adapter behavior. Their controllers also retain `[NonController]` as a second guard.

Presence of experimental source code does not grant product authority. The capability response declares `authoritative: false`, and a Slipmat client rejects an extension that claims authority or exposes an incompatible protocol/server version.

## Measure first-page library performance

See [first-page catalog measurements](docs/initial-catalog-measurement.md) for a bounded,
read-only baseline that times the stock Jellyfin query separately from optional Companion negotiation.

## Active endpoints

| Method | Path | Description |
|--------|------|-------------|
| GET | `/Plugins/AudioGateway/diagnostics/capabilities` | Public extension protocol/module negotiation |
| GET | `/Plugins/AudioGateway/diagnostics/artifact-retention` | Authenticated analysis artifact usage and retention policy |
| GET | `/Plugins/AudioGateway/artifacts/analysis/{itemId}` | Authenticated precomputed analyzer sidecar with ETag / 304 support |
| GET | `/Plugins/AudioGateway/artifacts/waveform/{itemId}?variant=awf_v1_riff_mono_u8_peak&pps=10` | Authenticated waveform/spectral artifact with ETag / 304 support |
| GET | `/Plugins/AudioGateway/events/track/{itemId}?include=waveform,sidecar&waveformPps=10` | Authenticated optional track metadata composition, including artwork palette evidence when available |
| POST | `/Plugins/AudioGateway/events/track/batch` | Authenticated batch track metadata lookup, including artwork palette evidence before activation |
| GET | `/Plugins/AudioGateway/artwork/palette/{itemId}` | Authenticated presentation-neutral palette evidence for any Jellyfin item with primary artwork |
| GET | `/Plugins/AudioGateway/podcasts/subscriptions` | Authenticated current-user podcast subscription replica |
| POST | `/Plugins/AudioGateway/podcasts/subscriptions/sync` | Authenticated deterministic merge of the current user's client/server subscription replicas |
| POST | `/Plugins/AudioGateway/podcasts/resources/fetch` | Authenticated bounded feed/chapter/transcript acquisition for browser CORS fallback |
| POST | `/Plugins/AudioGateway/podcasts/directory/search` | Authenticated bounded Podcast Index search using server-side credentials |
| POST | `/Plugins/AudioGateway/directories/resources/fetch` | Authenticated allowlisted raw-JSON directory fallback |
| POST | `/Plugins/AudioGateway/media/relay/prepare` | Authenticated bounded opaque media-relay preparation |
| GET | `/Plugins/AudioGateway/media/relay/{relayId}` | Authenticated short-lived relay response |
| GET | `/Plugins/AudioGateway/livetv/iptv-org/channels` | Elevated bounded iptv-org browse/search for Jellyfin Live TV publication |
| POST | `/Plugins/AudioGateway/livetv/iptv-org/catalog/refresh` | Elevated provider refresh with last-known-good fallback |
| POST | `/Plugins/AudioGateway/livetv/iptv-org/guide/fetch` | Authenticated bounded XMLTV fetch for catalog-listed guide URLs |
| POST | `/Plugins/AudioGateway/livetv/iptv-org/refresh` | Elevated refresh of Jellyfin's native Live TV projection |
| GET | `/Plugins/AudioGateway/music/status` | Elevated Music readiness, storage and verified receipts |
| POST | `/Plugins/AudioGateway/music/review` | Elevated private staging, tag inspection and conflict review |
| POST | `/Plugins/AudioGateway/music/import` | Elevated add-only import of a reviewed file with exclusive writer confirmation |
| POST | `/Plugins/AudioGateway/music/discard` | Discard an elevated session's uncommitted review |
| GET / POST | `/Plugins/AudioGateway/music/catalog` | Elevated scoped track search and revision-checked catalog corrections |
| GET | `/Plugins/AudioGateway/cloud/rclone/status` | Elevated sanitized rclone/cloud projection health |
| GET | `/Plugins/AudioGateway/cloud/rclone/remotes` | Elevated configured-rclone remote descriptors (no credentials) |
| GET | `/Plugins/AudioGateway/cloud/rclone/browse` | Elevated structured browse of one configured rclone remote |
| POST | `/Plugins/AudioGateway/cloud/rclone/mkdir` | Elevated creation of a folder within a configured rclone remote |
| POST | `/Plugins/AudioGateway/cloud/rclone/reconcile` | Elevated preparation/refresh of the bounded read-only rclone VFS mount and Jellyfin projection |
| GET | `/Plugins/AudioGateway/cloud/migrations/candidates?direction=...` | Elevated eligible-library inspection for staged local/VFS migration |
| GET | `/Plugins/AudioGateway/cloud/migrations` | Elevated durable migration job status |
| POST | `/Plugins/AudioGateway/cloud/migrations` | Elevated start of one additive copy + exact verification job |
| POST | `/Plugins/AudioGateway/cloud/migrations/bulk` | Elevated preparation of all eligible mapped libraries; no automatic cutover or cleanup |
| POST | `/Plugins/AudioGateway/cloud/migrations/{jobId}/rebaseline` | Elevated explicit current-source recovery: read-only cloud subset check before adopting a new baseline and resuming the same job |
| POST | `/Plugins/AudioGateway/cloud/migrations/{jobId}/recover-conflicts` | Elevated opt-in [verified archive-and-repair](docs/cloud-conflict-recovery.md); preserves originals and requires normal copy/content verification afterward |
| `POST` | `/Plugins/AudioGateway/cloud/migrations/{jobId}/diagnose` | Queue bounded read-only failure report; never adopt/copy/cut over. |
| POST | `/Plugins/AudioGateway/cloud/migrations/{jobId}/cutover` | Elevated final copy/check and explicit storage-authority cutover |
| POST | `/Plugins/AudioGateway/cloud/migrations/{jobId}/rollback` | Elevated rollback from VFS to the retained local source |
| POST | `/Plugins/AudioGateway/cloud/migrations/{jobId}/finalize` | Elevated explicit deletion of the retained local rollback backup after exact-path confirmation |

Podcast routes never accept a user ID parameter. The Jellyfin `Jellyfin-UserId` authentication claim selects the storage namespace for subscription replication; a client payload cannot address another user's subscriptions.

Atlas concept/catalog/request routes and streamrip status/search routes do not exist in the shipping plugin assembly.

## Music library management

[Import albums and edit Jellyfin track details](docs/music-library-management.md) from the dashboard. The administrator reviews files before publishing them through a separate add-only rclone operation. Playback stays read-only. Existing objects are preserved. Check the guide for supported profiles, transfer costs and exclusive writer requirements.

## Operator-managed rclone cloud projection

Audio Gateway uses a **pre-installed and pre-configured rclone** as its generic cloud-storage adapter. The plugin does not implement provider authentication itself and does not read or expose the credential-bearing rclone configuration.

Configure remotes on the server with rclone first. Tele2 Cloud and other supported cloud providers then appear through the same plugin interface. rclone itself owns provider-specific OAuth/session behavior, token refresh, and backend semantics.

The Jellyfin plugin settings provide:

- multiple independently managed VFS library profiles;
- a selector populated from `rclone listremotes --long --json`;
- a structured remote file manager backed by `rclone lsjson`;
- remote folder creation through `rclone mkdir`;
- **Use this folder** selection for each profile's media root;
- a Jellyfin-managed read-only VFS mount path per profile, with an advanced absolute-path override;
- a separate disposable VFS cache path and policy per profile;
- bounded cache policy with defaults of 16 GiB target maximum, 24-hour idle expiry, and 4 GiB minimum free space;
- guided setup/migration explanations in the dashboard;
- manual per-profile mount/library reconciliation, including explicit Jellyfin catalog refresh when requested;
- one-shot mount reconciliation when Jellyfin starts, plus six-hour scheduled reconciliation; neither queues a Jellyfin catalog scan.

The executable is operator-owned. Audio Gateway invokes `rclone` from Jellyfin's service `PATH`, or `SLIPMAT_RCLONE` when explicitly provided by the host. rclone's own `RCLONE_CONFIG` mechanism may point the service at the intended config file. The plugin never calls `config dump`, `config show`, or any other command that returns provider secrets. The Jellyfin service/container must also have the platform mount support required by `rclone mount` (for example FUSE on Linux); otherwise reconciliation fails closed rather than falling back to full-library copying.

Audio Gateway intentionally does **not** start or expose rclone's remote-control API. rclone documents RC access as shell-equivalent and capable of reading stored credentials and running broad filesystem/command operations; that authority is too wide for this companion boundary.

The cloud projection is a namespace mount plus disposable cache:

```text
operator-configured rclone remote  (authoritative media)
        |
   rclone mount --read-only
        |
        v
Jellyfin-visible VFS namespace
        |
   reads populate bounded local cache
        |
        v
Jellyfin playback / FFmpeg on-demand analysis
```

The remote namespace is visible without pre-copying its media. A file is downloaded only when Jellyfin/FFmpeg reads it; cached bytes can then be reused by later playback/seeks until rclone evicts them according to cache age/size/free-space policy. Cache eviction deletes only local cache data and never the cloud object. Open files can temporarily keep the cache above its target until they are eligible for eviction.

Jellyfin catalog metadata remains in Jellyfin's own data/database storage. Slipmat waveform/spectral/analysis sidecars remain in the companion artifact store and are not deleted when a media cache entry is evicted. Artwork palette evidence remains a bounded derived cache keyed by artwork revision. The cloud media mount is read-only, so server-side metadata writers cannot mutate the remote media tree through this projection.

The six-hour reconciliation task independently verifies/prepares every enabled VFS profile without queuing a Jellyfin namespace/catalog scan. It does not copy remote libraries and does not run Companion analysis backfill. Scheduled waveform/peak/spectral/loudness/rhythm analysis skips every VFS mount; cloud analysis remains explicit/request-driven. This makes Companion-owned automatic tasks payload-safe for VFS media.

Jellyfin catalog refresh remains an explicit namespace-discovery action used for initial setup, migration cutover, or intentional catalog refresh. Jellyfin may probe uncached filesystem media while identifying catalog items and this adapter does not filter probes by VFS cache residency, so the plugin does not claim that an explicit Jellyfin catalog scan is payload-free. rclone's directory cache/polling can make namespace changes visible at the mounted filesystem layer between explicit catalog refreshes.

### VFS library migration lifecycle

Each VFS profile represents one independently managed Jellyfin library projection. Create as many profiles as needed, with separate remote roots, mount paths, cache paths, and cache budgets.

For local Jellyfin library → cloud VFS migration:

1. Create or select the matching VFS profile and empty remote destination.
2. **Prepare** performs additive `rclone copy` followed by exact `rclone check`; local media remains authoritative.
3. **Cut over** performs a final incremental copy/check, retains the original local directory as a rollback backup, mounts the cloud VFS at the preserved Jellyfin library path, and explicitly refreshes Jellyfin so the existing library continues to resolve.
4. **Finalize** deletes only the retained local rollback backup after exact-path confirmation. This is the step that reclaims local media space. Cloud objects are never deleted by finalize.

**Prepare all eligible** starts the additive copy/verify stage for every eligible one-path Jellyfin library that has exactly one matching VFS profile. Cutover and finalization remain per-library so one failure or destructive cleanup decision cannot affect unrelated libraries.

For cloud VFS → local migration, the plugin copies and verifies into local staging first, then cuts the Jellyfin library back to local storage. The cloud source is retained; rollback and deletion semantics remain explicit.

Legacy materialized projections are deliberately not auto-migrated or deleted. A directory containing the former `.slipmat-rclone-cloud-projection.json` marker fails closed with `legacy-materialized-projection-present`. Verify the cloud source, remove/archive the old local copy manually or choose a new mount path, then reconcile again. This protects local bytes from destructive migration.

This projection is optional server acceleration. It does not own Slipmat media identity, source selection, playback, queue, Rail, podcast identity, or offline-retention policy.

## Album packaging captures

`AlbumPackagingImageProvider` ("Slipmat Packaging") is a Jellyfin remote image
provider for music albums. It offers scans of the physical package in the
image slots Slipmat's Package Inspector reads:

| Jellyfin image | Package Inspector part | Sources (in preference order) |
| --- | --- | --- |
| `Primary` | Front cover | Cover Art Archive `Front`, TheAudioDB `strAlbumThumbHQ`/`strAlbumThumb`, optional fanart.tv `albumcover` (release-group fallback), Discogs primary |
| `BoxRear` | Back cover / tray card | Exact-release Cover Art Archive `Back`, TheAudioDB `strAlbumBack` |
| `Disc` | Disc face | Cover Art Archive `Medium`, TheAudioDB `strAlbumCDart` |
| `Box` | Inner insert (booklet) | Exact-release Cover Art Archive `Booklet`, unclassified Discogs secondary |
| `Menu` | Inner insert (tray) | Cover Art Archive `Tray`, Discogs secondary |
| `Art` | Inner insert (liner/spine) | Cover Art Archive `Liner`/`Spine`/`Obi`, TheAudioDB `strAlbumSpine`, Discogs secondary |

- **Cover Art Archive** needs the album's MusicBrainz *release* id. Only a
  release carries confirmed back, disc and booklet scans; a release-group
  fallback is restricted to the front and never implies the same physical edition.
- **TheAudioDB** uses its public free key by default. Set
  `SLIPMAT_AUDIODB_API_KEY` in the server environment for a supporter key.
- **fanart.tv** is optional and uses the MusicBrainz *release-group* ID. Set
  `SLIPMAT_FANART_TV_API_KEY` in the Jellyfin server environment. Only `albumcover`
  is used as a generic front fallback. Its `cdart` is not evidence of a printed
  disc for a specific edition, and its music API exposes no named back cover.
- **Discogs** is used only when `SLIPMAT_DISCOGS_TOKEN` (a personal access
  token) is set in the server environment. Its images are unlabelled beyond
  primary/secondary, so secondary images are unclassified inserts, **not**
  asserted back-cover scans.
- Keys are environment settings, never plugin configuration (the
  configuration carries no credentials). Fanart credentials stay in the request
  header; image URLs never contain them. `PackagingImagesEnabled` switches the
  provider off.

A library whose metadata settings list explicit image fetchers for *Albums*
must have **Slipmat Packaging** ticked there (Dashboard → Libraries → the
music library → Image fetchers). Then "Refresh metadata → Search for missing
images" fills the new slots; one image per type is kept, preferring labelled
scans.

## Package Inspector material cache

Module `physicalMediaMaterials` (available when the store is writable) caches
the Package Inspector's surface maps (normal, roughness and, for foil,
anisotropy) that clients generate on their GPU. The first client to build a
map set uploads it; later opens on any device load the finished maps and skip
the generator passes and their shader compiles.

- `GET  /Plugins/AudioGateway/physical-media/materials/{key}` lists cached assets.
- `GET  /Plugins/AudioGateway/physical-media/materials/{key}/{asset}` serves one PNG (immutable).
- `PUT  /Plugins/AudioGateway/physical-media/materials/{key}/{asset}` stores one PNG; first write wins.

Keys are opaque client fingerprints (`pmv1-` + SHA-256 hex of identity,
condition recipe and quality tier); the companion owns no wear semantics.
Asset names are a closed vocabulary (`normal|roughness|anisotropy-<surface>-<variant>.png`),
uploads are PNG-only and at most 16 MiB, and the cache keeps 1 GiB, dropping
the least recently used keys first. Authenticated users only.

## Capability contract

`GET /Plugins/AudioGateway/diagnostics/capabilities` returns:

- `protocolVersion`: extension protocol understood by this build;
- `mode`: `optional-acceleration`;
- `authoritative`: always `false`;
- `supportedJellyfinVersion`: exact stable server release targeted by the plugin;
- `modules`: individually negotiable optional modules;
- analyzer/store health and degraded reasons.

A module being unavailable is not a product failure. It means Slipmat uses its canonical local/client implementation.

Artwork palette extraction is intentionally presentation-neutral. The companion samples Jellyfin-owned primary artwork with the same SkiaSharp image stack used by Jellyfin, emits at most six representative RGB swatches with normalized sampling weights plus an opaque artwork revision, and caches the result in bounded memory. Album-primary artwork is preferred with embedded track art as the fallback, matching the existing artwork URL projection. Filesystem paths and UI-specific CSS/token decisions never leave the server boundary.

## Jellyfin host integration

The plugin uses Jellyfin's native plugin surfaces rather than treating the server only as an HTTP host:

- `ServiceRegistrator` implements `IPluginServiceRegistrator` and registers reusable gateway services in Jellyfin's dependency-injection container;
- the integrated analyzer worker/backfill remains host-managed and non-authoritative;
- `IptvOrgLiveTvService` is registered as Jellyfin's native `ILiveTvService`;
- the operator-managed rclone cloud bridge registers its narrow CLI/process boundary and six-hour reconciliation task;
- artifact and track-event controllers consume reusable services through constructor injection;
- `Plugin` implements `IHasWebPages` and exposes a native Jellyfin dashboard for store/analyzer health, iptv-org publication, and generic rclone cloud projection administration;
- the configuration page reports current health through bounded, non-authoritative endpoints.

### Host-neutral artifact identity

Jellyfin item IDs are request-layer identities, not artifact-store keys. The adapter projects each Jellyfin item into the shared `AnalysisSubjectV1` contract:

```text
hostKind = jellyfin
providerInstanceId = IServerApplicationHost.SystemId
resourceId = Jellyfin item GUID in N format
representationId = absent until an exact media-source identity is available
```

Rust and C# implement the same length-prefixed SHA-256 key derivation and pin the same compatibility vector. Artifacts are stored under opaque `asv1-<sha256>` keys:

```text
analysis/{subjectStoreKey}.json
waveforms/{subjectStoreKey}/{variant}/pps_{pps}.dat
```

V2-family sidecars currently use schema 2.1.0 and carry the subject/store schema versions, the derived subject key, complete-source fingerprint, producer version, artifact references, and optional derived analysis facts. They do not carry a Jellyfin item ID. The plugin derives the expected subject key independently and treats a missing, corrupt, schema-incompatible, or mismatched sidecar as ordinary artifact absence. Client-facing track events add the Jellyfin item ID only at the host-adapter boundary.

Because Slipmat is unreleased, the former raw-`itemId` artifact layout is regenerated rather than dual-written or retained behind an indefinite compatibility shim.

Integrated analysis observes local Jellyfin audio additions/updates through a bounded single-worker queue, and the scheduled backfill reconciles existing local audio without blocking playback. Cloud-mounted audio is excluded from these automatic paths; companion artifact/track requests may enqueue analysis for a specific cloud item on demand, which can cause that source file to enter the VFS cache. One Jellyfin-FFmpeg source decode feeds exact-source-rate amplitude/spectral/source-boundary/rhythm analysis plus harmonic key/Camelot analysis aligned to Slipmat's Rust/WASM first-channel, framing, Hann-window, single-precision FFT, chroma, and profile-scoring semantics, a bounded energy curve, and EBU R128 loudness/true-peak/LRA measurement. `SBND` v6 is derived from the same 20 Hz four-band/RMS envelope contract and is embedded ahead of `SRHY` exactly as the client parser expects. Host-neutral subject identity remains canonical. Pairwise transition selection, playback policy, and client fallback remain Slipmat-owned.

## Podcast Index directory search

Podcast Index is optional and complements the public gpodder.net client adapter. The browser never receives the Podcast Index API key, API secret, signing input, or authorization digest.

Configure the Jellyfin host process with:

```text
SLIPMAT_PODCAST_INDEX_API_KEY=<your Podcast Index API key>
SLIPMAT_PODCAST_INDEX_API_SECRET=<your Podcast Index API secret>
SLIPMAT_PODCAST_INDEX_USER_AGENT=Slipmat-AudioGateway/1.0
```

The user-agent variable is optional. Both key values must be present before `podcastDirectorySearch` is advertised. Search is bounded to 50 results, uses only the official `search/byterm` endpoint, and returns normalized publisher-feed evidence. Subscription still passes through the client-owned RSS preflight and subscription repository.

Do not put these values in Slipmat browser settings, query parameters, logs, source control, or capability payloads. For Docker, inject them as container environment variables or secrets at deployment time.

## Podcast subscription replica

The companion persists only the portable subscription contract defined by Slipmat. It does not turn feeds into Jellyfin shows, episodes, or `AudioPodcast` library items.

- canonical feed/subscription identity remains defined by Slipmat's provider contracts;
- user identity is not embedded in the portable record;
- records use logical revisions and durable unsubscribe tombstones so stale clients cannot resurrect old subscriptions;
- merge batches are bounded and deterministic;
- credential-bearing/query-bearing feed locators are rejected from the portable record;
- files are stored per authenticated Jellyfin user under the configured plugin store root using atomic replacement;
- listening progress, queue state, downloads, Playback Rail state, and playback generations are not stored here.

## Podcast CORS fallback fetch

`POST /Plugins/AudioGateway/podcasts/resources/fetch` is a narrow execution adapter for cases where the browser cannot directly acquire a podcast resource. It does **not** parse feeds, create normalized snapshots, or become a generic HTTP proxy.

The request contains only:

- `url`;
- `kind`: `feed`, `chapters`, or `transcript`;
- optional `etag` and `lastModified` validators.

The companion performs only GET requests and returns the exact bounded response bytes as base64 with the final URL, content type, validators, and byte length. Upstream `304 Not Modified` becomes `status: "not-modified"` with no body.

Security and resource bounds are enforced in the transport:

- HTTP/HTTPS only; URL credentials and fragments are rejected;
- DNS is resolved at connection time and **every** resolved address must be globally routable;
- loopback, private, link-local, carrier-NAT, documentation, benchmark, multicast, ULA/site-local, and equivalent special ranges are rejected, including mapped/embedded private addresses;
- system proxies and cookies are disabled;
- no Jellyfin authorization, browser cookie, or caller-defined target header is forwarded upstream;
- redirects are manual, capped at five, and each location is revalidated before connection;
- HTTPS-to-HTTP redirects are rejected;
- connection/request timeouts are bounded;
- decoded response ceilings are 4 MiB for feeds, 1 MiB for chapters, and 2 MiB for transcripts.

`podcastFeedRefresh` therefore means “the companion can safely execute bounded podcast resource acquisition.” The client still owns refresh generations, feed parsing, identity, last-known-good snapshot replacement, and all presentation/playback semantics. `podcastSnapshotCache` remains false.

### Feed response cache (`podcastFeedCache`)

For `kind: "feed"` the fetch endpoint keeps the exact upstream bytes, final URL, content type and validators under `{storeRoot}/podcast-feeds/`. A cached feed younger than 10 minutes is served without contacting the host; an older one (up to 7 days) is served immediately while a conditional revalidation runs in the background; a failed revalidation keeps serving the last copy. A request whose `etag`/`lastModified` matches the cached copy gets `not-modified`. This is an HTTP cache only: parsing, snapshots and last-known-good replacement stay with the client.

Entries are shared across users, so only credential-free feed URLs without a query string are cached. Tokenised or signed URLs, and chapters/transcripts, always go straight to the upstream host.

## Authority rules

The plugin may expose facts, reusable artifacts, bounded execution adapters, and optional replicas of client-owned user intent. It does not own:

- playback source/transport authority;
- queue, seek, crossfade, or Playback Rail semantics;
- normalization policy or gain application;
- realtime visualizer state;
- Atlas concept/edition/artifact/playback semantics or resolver decisions;
- podcast feed/show/episode identity semantics;
- normalized podcast feed snapshots or acceptance of refresh generations;
- podcast listening progress or offline-retention policy;
- acquisition/provider semantics without an equivalent client-owned implementation.

Atlas acquisition requests are persisted canonically in the client request store. Optional server synchronization may later cache those requests, but plugin absence or failure leaves them valid and `local-only` rather than producing a product error.

## Authentication

- `diagnostics/capabilities` is intentionally public for opportunistic discovery;
- all active data/artifact/subscription/podcast-resource routes require an authenticated Jellyfin session/token;
- podcast subscription storage derives the namespace from the authenticated Jellyfin user claim and accepts no user selector from request payload/query parameters;
- the podcast resource fetcher never forwards the Jellyfin token or ambient browser credentials to an upstream podcast host;
- the client uses Jellyfin's current `Authorization: MediaBrowser ...` mechanism rather than deprecated legacy token headers.

## Local prerequisites

- **.NET 10 SDK 10.0.401** (pinned by `global.json`)
- NuGet access to `nuget.org` (configured in `NuGet.Config`)
- A Jellyfin FFmpeg parity executable to run the full test suite. Set
  `SLIPMAT_PARITY_FFMPEG` to the executable for your host; the required version
  and checksum are owned by the `Resolve Jellyfin FFmpeg parity decoder` step
  in `.github/workflows/ci.yml`. Use the matching platform asset from the
  official Jellyfin FFmpeg release.

## Local build

```bash
# From repository root
dotnet restore
dotnet build --configuration Release
# Set SLIPMAT_PARITY_FFMPEG to the pinned Jellyfin FFmpeg executable first.
dotnet test Tests/ --logger "console;verbosity=normal"
```

For an installable development build:

```bash
dotnet publish -c Release -o ./dist/publish
```

Mount/copy the resulting plugin files into a dedicated Audio Gateway subdirectory under Jellyfin's plugin directory and restart Jellyfin. The plugin provisions its own managed store and analyzer pipeline by default; no external analyzer deployment is required.

This standalone companion repository is licensed under GNU GPL v3. Public plugin distribution is approved in `distribution-policy.json`. CI runs automatically on pull requests and pushes; a successful `main` build automatically publishes a new plugin version when that reviewed four-part version has not already been released.

`SLIPMAT_ARTIFACT_STORE_ROOT` can override the Jellyfin-managed companion store. The historical `/store` path is retained automatically when that mount actually exists. The former external analyzer URL is no longer required for catalog installs.

## Directory layout

```text
./
  Jellyfin.Plugin.AudioGateway.csproj   — shipping Jellyfin 12.4.0 / net10.0 plugin boundary
  Plugin.cs                              — BasePlugin<PluginConfiguration> entry point
  Configuration/                        — optional analyzer/store configuration
  Models/                               — serialized optional-extension contracts
  Api/                                  — active fact/artifact/user-replica adapters plus excluded experimental source
  Services/                             — active adapters plus excluded Atlas/provider refactoring material
  Tests/                                — contract tests and test-only compilation of quarantined code
```

## Naming conventions

- all time values use milliseconds (`durationMs`, `timeMs`, `startMs`, ...);
- `year` is an integer;
- artwork URLs use bounded `maxWidth` values;
- analysis/provider payloads describe facts and provenance; playback policy stays in Slipmat.


## Releases and Jellyfin repository manifest

This is the standalone Slipmat companion repository. Slipmat remains authoritative for product semantics; the plugin is an optional Jellyfin-side acceleration, enrichment, batching, precomputation, synchronization, and bounded server-adapter layer.

- `global.json` pins the supported .NET SDK.
- `Directory.Build.props` carries the reviewed four-part plugin version used for local builds and releases.
- `Jellyfin.Plugin.AudioGateway.slnx` builds the shipping plugin and its test project from the repository root.
- `build.yaml` carries Jellyfin plugin repository metadata, including the stable plugin GUID and target ABI.
- `scripts/verify_release_metadata.py` rejects drift between the Jellyfin target ABI, package references, plugin GUID, assembly artifact, target framework, and reviewed release version.
- `distribution-policy.json` records the owner-approved GPL-3.0-only public-distribution policy.
- `scripts/package_plugin.py` creates the deterministic plugin ZIP.
- `scripts/generate_manifest.py` emits the Jellyfin repository JSON containing the release URL and package checksum.
- `.github/workflows/ci.yml` validates metadata, builds, runs unit/contract tests plus the shared source-boundary media corpus through the runner FFmpeg decoder, packages, exercises manifest generation, and uploads the exact tested release candidate for successful `main` pushes.
- `.github/workflows/release.yml` runs only after successful `main` CI, consumes that exact tested artifact, creates a GitHub Release for an unreleased version, and publishes the Jellyfin repository manifest through GitHub Pages.

To publish a new version, update the same four-part version in `build.yaml` and `Directory.Build.props`, update the quoted `changelog` in `build.yaml`, and merge to `main`. CI and release publication then proceed automatically. Commits that keep an already-published version still run CI but do not create or replace a release. The Pages manifest preserves previously published versions for Jellyfin compatibility selection.

The generated Pages artifact contains `manifest.json`. GitHub Pages is a distribution surface only; Slipmat must continue to work with stock Jellyfin when this companion is absent or unavailable.


## Cross-repository contract parity

Slipmat owns the canonical portable analysis contracts. The companion mirrors the relevant JSON schemas
and their example payloads so normal builds and tests remain deterministic without depending on
cross-repository credentials or network availability. `schema/upstream-parity-files.txt` declares
the reviewed mirror set, intentionally excluding unrelated Slipmat schemas such as credits/viewmodels.
`schema/upstream-parity-provenance.json` records the exact reviewed Slipmat commit plus each canonical
file's Git blob identity. Companion CI and the focused `Canonical Contract Provenance` workflow
recompute those blob identities locally and fail closed on unreviewed schema or fixture drift.

Updating the snapshot is an explicit cross-repository contract action: inspect the new Slipmat
canonical commit, update the mirrored files and provenance together, then review the resulting
companion PR. This records exact authority without giving the companion workflow credentials to the
Slipmat repository.


## Companion website

The public landing and onboarding site is an Astro static app under `site/`. Astro uses Vite for development and production builds.

Local development:

```bash
npm install --prefix site --no-audit --no-fund
npm run dev --prefix site
```

Production verification:

```bash
npm run build --prefix site
test -f site/dist/index.html
test -f site/dist/onboarding/index.html
```

GitHub Pages deploys the built site at `https://xtreemze.github.io/slipmat-companion/`. The Jellyfin repository manifest remains at `/manifest.json`: ordinary site deployments preserve the currently published manifest, while release publication rebuilds the Astro site and writes the newly generated manifest into the same Pages artifact.
