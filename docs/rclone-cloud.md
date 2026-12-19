# rclone cloud setup and recovery

Audio Gateway treats rclone as an operator-owned cloud adapter. The Jellyfin plugin never performs provider login, reads `rclone.conf`, or returns provider credentials.

## Server contract

The Jellyfin service/container must be able to execute the intended rclone binary and see the intended rclone configuration.

- Put `rclone` on the Jellyfin service `PATH`, or set `SLIPMAT_RCLONE`.
- Use rclone's normal config location, or set `RCLONE_CONFIG` for the Jellyfin service/container.
- Confirm the same execution context can run `rclone listremotes` and browse the selected remote.

The selected cloud library is exposed with `rclone mount`, not `rclone copy`. The Jellyfin service/container must therefore also have the platform filesystem-mount dependency required by rclone. On Linux this normally means FUSE is installed and the service/container can access the FUSE device. Audio Gateway does not elevate privileges or add container capabilities itself.

Each configured cloud-library profile starts its own read-only mount with an independent full VFS cache. A profile owns one rclone remote/root, one Jellyfin library projection, one mount path, and one cache path/policy. Existing single-projection configuration is imported as the stable `legacy` profile.

Fresh profiles default to:

- 16 GiB target cache maximum;
- 24 hours maximum idle cache age;
- 4 GiB minimum free space on the cache volume.

These values are configurable in the Jellyfin plugin page. The cache is disposable: eviction removes only local cached bytes. The cloud object remains authoritative. Open/in-use files can temporarily prevent rclone from immediately reaching the configured cache target.

## Docker recipe

`docs/docker/` holds a verified `Dockerfile` and `docker-compose.yml`: Jellyfin 12.1 plus rclone 1.75.2 and FUSE, run with `SYS_ADMIN`, `/dev/fuse` and an unconfined AppArmor profile. This records the historical 12.1 macOS PoC route (Homebrew rclone refuses `rclone mount`, and there is no native Jellyfin server). The current companion target is 12.4.0; that historical recipe is not certification or an installation target for the recovery candidate. Use a matching 12.4 host and validate its FUSE runtime separately. Notes learned in the macOS PoC (#82):

- Mount the rclone config **directory**, not a copy, so one token state exists.
- On Docker Desktop only paths under `$HOME` are shared, and bind mounts are sshfs-backed (slow cache reads, misreported free space); keep the VFS cache on a named volume.
- Distro rclone packages are too old (`rclone-version-unsupported`); the image copies the official binary.
- After install, check `GET /Plugins/AudioGateway/cloud/rclone/preflight`.

## OAuth refresh failures

A remote may still appear in `rclone listremotes` even when its provider OAuth token can no longer be refreshed. Audio Gateway classifies known rclone OAuth refresh failures as:

`remote-authentication-required`

Authentication remains an operator action outside Jellyfin. Reconnect the existing remote:

```bash
rclone config reconnect REMOTE:
```

Then verify provider access:

```bash
rclone lsd REMOTE:
```

Do not replace the remote's backing account/root without also choosing a new mount path. The adjacent projection marker binds the local mount identity to the selected rclone remote name/type/root and rejects mismatches.

## Headless Tele2 / Jottacloud traditional OAuth

Tele2 uses rclone's Jottacloud backend with traditional OAuth. The Jottacloud backend does **not** support `rclone authorize` for this authentication mode.

On the browser workstation, open an SSH tunnel to the Jellyfin/rclone server:

```bash
ssh -L localhost:53682:localhost:53682 USER@SERVER
```

Keep that SSH session open. On the server run:

```bash
rclone config reconnect tele2:
```

For the reconnect prompts:

1. **Already have a token - refresh?** → `y`
2. **Use web browser to automatically authenticate rclone with remote?** → `y`
3. If rclone cannot launch a browser on the server, copy the printed `http://127.0.0.1:53682/auth?...` URL into the browser on the workstation.
4. Complete the Tele2 login and wait for rclone to report `Got code`.
5. Choose the desired device/mountpoint. Answering **No** to the non-standard mountpoint prompt selects the default Archive area; choose **Yes** when Sync or a backup-device mountpoint is required.
6. Verify the recovered remote:

```bash
rclone lsd tele2:
```

The authoritative rclone references are:

- Jottacloud backend and OAuth/session behavior: https://rclone.org/jottacloud/
- Headless SSH-tunnel setup on localhost port 53682: https://rclone.org/remote_setup/

### Token-rotation caution

Jottacloud documents refresh-token rotation and automatic reuse detection. Reusing copied refresh-token state from multiple active rclone installations can invalidate the token family and cause `invalid_grant`. Traditional OAuth also has stricter session behavior than many other rclone backends.

Prefer one active server-side Tele2/Jottacloud authentication for the companion. When a reconnect is needed, reconnect that server remote rather than attempting `rclone authorize jottacloud`.


## Media, metadata, and analysis storage

The cloud media tree and the local caches have deliberately different lifetimes:

- media files remain authoritative on the rclone remote;
- the VFS cache contains only recently read media bytes and may be evicted;
- Jellyfin catalog metadata remains in Jellyfin's normal data/database storage;
- Slipmat waveform, spectral, loudness, rhythm, and related analysis sidecars remain in the companion artifact store;
- artwork palette evidence is a bounded derived cache keyed by the Jellyfin artwork revision.

The mount is read-only. Do not enable a workflow that expects Jellyfin to write `.nfo`, artwork, or other metadata files back through this mount. Cloud-side metadata mutation should be a separate explicit operator workflow if ever required.

Automatic Companion analysis deliberately skips every cloud-mounted item, across every configured VFS profile. Otherwise a scheduled backfill or library-change callback could force remote files through FFmpeg and defeat the bounded-cache design. A Slipmat artifact/track request can still enqueue analysis for the specific item being used; that explicit read may temporarily cache the full source file.

Jellyfin's own catalog/library scan is a different operation: it enumerates the mounted namespace so remote files can exist in the Jellyfin catalog and performs bounded media reads (tag/duration probes, about 4 MB per track with the mount's `--vfs-read-ahead=0` and 4M read chunks; measured about 2.5 MB/track, 10 GB for a 4,478-track / 258 GB library). Without those flags, or with Jellyfin's Audio "Image Extractor" enabled, a scan downloads every track in full (about 83 MB/track measured), so cloud-safe policy also empties the Audio image fetchers; embedded-only cover art is therefore not extracted, while folder art such as `cover.jpg` still works. Audio Gateway does not describe that as analysis or promise that a Jellyfin catalog refresh is payload-free. Making Jellyfin's catalog scan strictly cache-only would hide uncached cloud objects from the Jellyfin library, defeating the VFS namespace projection. Before an existing VFS library is scanned, Audio Gateway therefore forces cloud-safe Jellyfin library options: realtime monitoring, LUFS scanning, chapter-image extraction, trickplay extraction, local metadata saving, and subtitle/lyrics/trickplay writes beside media are disabled. Reconciliation fails closed if those settings cannot be applied. Companion-owned waveform/peak/spectral/loudness/rhythm scheduled work never traverses VFS media at all, so no Companion background scan can materialize an uncached cloud collection. Explicit playback or artifact requests may read an individual VFS item and populate its bounded cache entry. See [Sidecar-first cloud music scans](sidecar-first-vfs.md) for a metered test that separates metadata transfer from original audio reads.

## Namespace refresh

rclone maintains directory metadata for the mounted namespace and polls supported remotes. Audio Gateway reconciles every enabled VFS profile once when Jellyfin starts and every six hours thereafter. Each profile is handled independently, so an unavailable provider does not block unrelated mounts. The task can queue Jellyfin namespace/catalog refresh after a mount is ready; it never performs Companion analysis backfill or copies the media collection.

## Diagnosing a saved profile that is not mounted

Saving a VFS profile persists its settings; it does **not** start the mount. On the current dashboard select the saved profile and use **Mount / refresh cloud library**. That button calls the elevated `POST /Plugins/AudioGateway/cloud/rclone/reconcile?projectionId=...` API, which invokes the rclone mount command after preflight. Startup and scheduled reconciliation use the same service.

If the installed dashboard does not show **Mount / refresh cloud library**, it is not serving the current configuration page. Verify the deployed Audio Gateway plugin build against the repository/release and restart Jellyfin after installing the updated plugin; do not infer mount failure solely from an older page. Confirm mount readiness as the Jellyfin service identity using a mount-table probe and a directory listing. Do not treat the presence of a profile JSON file or the plugin's adjacent identity marker alone as a live FUSE mount.

On Linux, Companion reads `/proc/self/mountinfo` in the Jellyfin process namespace. Mounted FUSE directories are never enumerated synchronously on a Jellyfin request thread. A bounded `find` subprocess checks one directory entry with a 3-second deadline and a 30-second cooldown after timeout; the subprocess is terminated on failure where the kernel allows it. A missing `find` binary reports `mount-probe-helper-unavailable`; ensure the Jellyfin container or host has `findutils`. A wedged kernel FUSE task may remain uninterruptible even after SIGKILL, so this is a bounded application wait, not a guarantee that the kernel recovers. This probe never emits remote media names or provider tokens to clients.

Readiness requires an exact `fuse.rclone` mountpoint and remote source match plus bounded directory enumeration as Jellyfin. A successful `rclone mount --daemon` exit, saved identity marker, or nonempty directory is not enough. A healthy **empty remote** counts as mounted. Missing or foreign mounts fail closed. Mount verification currently requires Linux; macOS/BSD native rclone mounts are not certified by this probe.

If reconciliation reports `legacy-materialized-projection-present` or `projection-path-not-owned`, do **not** bypass the guard with `rclone mount --allow-non-empty`. Preserve any local files and marker. Choose a new, empty, dedicated mount path and save/reconcile the profile, or archive the old projection only after checking the authoritative remote and the retained local data. The mount command is executed in the Jellyfin process context and inherits its `RCLONE_CONFIG` and `SLIPMAT_RCLONE` environment settings.

## Recover a legacy copied-media projection

If status reports `legacy-materialized-projection-present`, the existing default mount path contains files from the previous copy-based projection. **Do not delete the marker, move the files without a custody plan, or use `--allow-non-empty`.** Use the **Use a new empty VFS mount path** recovery action in **Advanced local storage**. The server checks for an inactive original mount and selects a distinct unused sibling path that does not overlap another configured profile or cache. The action only stages a profile override; **Save settings**, then use **Mount / refresh cloud library**. The old copied-media directory remains unchanged and can be handled through explicit migration/retention decisions. If no safe path can be suggested, stop and inspect the filesystem; no action is taken.

For **local library → cloud VFS** migration, configure a *disabled* VFS profile whose **Jellyfin library name exactly matches** the existing library name. The migration workbench can create a draft profile for unmatched libraries and stage the disabled state for enabled profiles; Save settings to apply either change. Choose a configured remote and a **new empty cloud destination folder** first: even a file such as `podcasts_opml.xml` means the destination is nonempty. Prepare copies and verifies while the local source remains authoritative. The cutover step enables/mounts the VFS profile and retains the local rollback copy. Do not enable/mount a local-to-VFS migration profile manually before Prepare.

## Managed unmount

The elevated `POST /Plugins/AudioGateway/cloud/rclone/unmount?projectionId=...` action and **Unmount disabled profile** button are deliberate, guarded operations. First disable the selected VFS profile and **Save settings**; otherwise the startup/scheduled reconciler would remount it. Before detaching, remove the Jellyfin library mapping or complete a verified migration to a different path. The backend refuses unmount while the library still targets the VFS path, when the mount/remote identity cannot be verified, or when a foreign filesystem is present. A successful unmount retains the cloud media and local VFS cache; no automatic deletion or migration occurs. The endpoint exposes only bounded status codes, not command output or credentials.

## Migration from the former copy projection

Older Audio Gateway builds used additive `rclone copy` materialization and wrote a `.slipmat-rclone-cloud-projection.json` marker inside the local projection.

The VFS implementation does not automatically delete or reuse that directory. Reconciliation returns `legacy-materialized-projection-present` so the operator can inspect it safely. After confirming that the remote contains the authoritative media, either archive/remove the old local materialized directory manually or configure a new empty mount path, then reconcile again.

This migration rule is intentionally conservative: the plugin never decides that previously downloaded media is safe to delete.


## Multiple VFS libraries

The dashboard can maintain multiple cloud-library profiles. Use a separate profile for each independent Jellyfin library/root rather than collapsing several local paths into one remote namespace.

For each profile:

1. select an operator-configured rclone remote;
2. browse to or create the cloud folder;
3. choose the Jellyfin library name and collection type;
4. optionally override the local mount/cache paths;
5. set a bounded cache policy;
6. save the profile;
7. mount/refresh that profile.

Mount and cache paths must not overlap across profiles. A conflicting profile fails closed.

## Library migration model

Migration is intentionally staged because the local source is the rollback authority until the cloud copy and cutover have both been verified.

### Local Jellyfin library -> cloud VFS

1. Copy the local library to an empty cloud destination using additive `rclone copy`; do not use `sync`, `move`, `delete`, or `purge`.
2. Verify the local source against the cloud destination with `rclone check` and report whether the backend supplied checksums or only weaker size/modification evidence.
3. Create a VFS profile for that remote root.
4. Cut the Jellyfin library over only after the VFS mount is healthy. The migration program in issue #50 preserves the existing Jellyfin library path where possible to minimize catalog identity churn.
5. Keep the original local directory as a rollback backup.
6. After the VFS-backed library has been rescanned and validated, explicitly finalize cleanup to reclaim local disk space. Cleanup is never automatic.

### Cloud VFS -> local Jellyfin library

1. Choose an empty local destination with enough free space.
2. Copy the cloud root to the local destination and verify it.
3. Switch the Jellyfin library back to the verified local path.
4. Keep the cloud source unchanged unless a separate explicit cloud-deletion workflow is ever approved.

### Bulk migration

The dashboard and migration API can prepare all eligible mapped libraries in one operation. Bulk preparation starts one independent staged migration job per eligible one-path Jellyfin library; it does not merge roots, skip exact verification, cut libraries over automatically, or delete local data.

For a full local-to-cloud conversion:

1. create one disabled VFS profile for each local Jellyfin library and assign an empty cloud destination;
2. use **Prepare all eligible** to run additive copy + exact verification for every eligible library;
3. review each job and cut it over only after it reaches **ready for cutover**;
4. validate the VFS-backed Jellyfin library while the original local directory remains as its rollback backup;
5. explicitly finalize each verified job to delete only that retained local rollback backup and reclaim disk space.

Local cleanup is intentionally not a bulk background action. Destructive reclamation remains separately confirmed per verified library so one bad mapping cannot erase several rollback sources at once. Cutover, rollback and finalization requests are serialized and require admission to the bounded migration worker. A full queue rejects the request and restores its prior durable journal phase, so a rejected transition is not silently replayed after a restart. VFS-to-local bulk preparation follows the same independent-job rule and never deletes the cloud source.

## Resume a failed local-to-VFS preparation

A new migration still requires an empty remote destination. A partial destination from an existing failed job is different: use **Resume verified source** on that original job rather than preparing a new one. The elevated `POST /cloud/migrations/{jobId}/resume` operation retains its ID, original inventory, source path and remote identity. It rejects changed source/profile/library bindings, competing journals or queued work, and any job beyond initial copy/verification. Only initial local-to-VFS transfer failures with a current manifest are resumable; reverse migration and interrupted cutover need their existing recovery paths.

On Jellyfin restart, queued or interrupted copy/verification work is requeued. If the bounded 32-job worker channel is full, the remaining durable jobs are staged in a startup overflow and admitted as earlier jobs complete. Terminally failed jobs are never retried automatically. The worker rechecks the live Jellyfin library and VFS profile bindings both before transfer and after content verification; a changed binding fails closed without permitting cutover.

Resume performs additive `copy --immutable` and a fresh content-download verification. Matching remote objects can be reused; differing objects are conflicts, never overwritten or removed. Source inventory is revalidated before transfer and after verification. This inventory binds paths, lengths and modification times; it is not a per-file content hash and cannot detect replacements preserving those attributes. The separate downloaded-content check remains required. A changed source requires an explicit custody/rebaseline decision, not silently accepting a new manifest. Keep the profile disabled and the local library active until verified cutover. Never clear the destination or edit a journal to make a job runnable.

The dashboard shows source totals, per-command numeric bytes/checks/transfers/errors, observation time and sanitized failure class/exit code. Samples arrive every 30 seconds when rclone emits JSON statistics. Each command/retry resets counters; they are not a whole-library completion or verification percentage. A stale/missing observation or a phase timestamp alone does not prove a running transfer. Raw rclone messages, filenames, URLs and credentials are not exposed through these diagnostic fields. Older failed jobs retain an unknown exit code until a new command runs.

Before retrying on a real host, install the reviewed recovery build, verify the installed version and Resume action, preserve the journal and both copies, and use the original job. Confirm progress observations update, then wait for `ready-for-cutover`. Cutover and source cleanup remain separate; this recovery does not authorize cleanup. See [the migration recovery retrospective](retrospectives/2026-10-26-migration-recovery.md) for the incident and deployment checklist.

## Explicit recovery when the local source has changed

`migration-source-changed` does not identify individual files. The original v1 manifest stored a digest of relative paths, lengths and modification times plus totals; it did not retain a per-file inventory. A different digest alone cannot distinguish new media from timestamp or sidecar changes, and an exact historical diff cannot be reconstructed from it.

When the operator chooses today's local tree as the intended source, use **Use current source and resume** on the original failed local-to-VFS job. The elevated `POST /cloud/migrations/{jobId}/rebaseline` body contains `expectedManifestDigestSha256` from the displayed original job. A stale confirmation, changed profile/library, competing operation or full history rejects the request. This explicit action queues large inventories and content reads in the existing worker, keeping the HTTP request short.

The worker captures today's inventory and performs the read-only `rclone check REMOTE LOCAL --one-way --download`: every already-uploaded cloud object must exist unchanged in the current local tree. Extra local files are expected for a partial copy; remote-only or differing objects fail recovery. This is a **subset preflight only**, never the final migration check. After the read, the worker rechecks source inventory and profile/library bindings. Only success appends the old manifest to bounded baseline history (at most 32 revisions), adopts the new inventory in the same durable job and starts the usual copy/verification flow. A restart during the review repeats the read-only checks; a failure before adoption retains the original manifest and both media trees. A later copy failure retains the accepted revision and its history.

Forward copying uses `--immutable --checksum`: matching contents with changed timestamps may be reused without rewriting the cloud object or its timestamp. Conflicting objects are not replaced. On backends without comparable hashes, rclone's checksum comparison can fall back to size; the preceding downloaded-content subset check and the unchanged full two-way `check --download` remain the actual content gates. [rclone's check contract](https://rclone.org/commands/rclone_check/) defines the read-only and one-way semantics. No move, sync, purge, journal editing or automatic cleanup is added.

Keep the source stable throughout these checks. A legacy job cannot provide a trustworthy per-file old/new change list. This action authorizes adopting the current source only after preserving existing partial-cloud contents; it is not permission to ignore a conflict or claim that the first failure's cause is known. The workbench displays baseline-review progress separately and retains prior-baseline counts; native Fetch Response errors show the server rejection code.

### Failure diagnosis without another full download

The elevated same-job `POST /cloud/migrations/{jobId}/diagnose` action applies to eligible failed pre-cutover local-to-VFS jobs. It uses the existing serialized worker and exact saved source/profile/library binding guards. A fresh source inventory rejects unsupported reparse points but is never adopted. `rclone check REMOTE LOCAL --one-way --combined -` produces advisory samples using available hashes; it does not use `--download`, copy, mount or delete. Jottacloud supports MD5. Other backends can fall back to size comparisons, so no diagnostic result is certification. The process watchdog is three minutes; a watchdog timeout may yield no path samples. Rclone's transfer-duration cutoff does not bound this check. Diagnostic samples discard matching rows before bounded capture, and separate numeric diagnostic progress includes an observation time. Pre-command inventory enumeration has its own cancellation support and can add time.

The job returns to Failed with its original code, exit status, source baseline, verification fields and transfer counters unchanged. A separate timestamped report retains at most 100 relative paths marked different, missing-local or read-error, plus diagnostic command outcome and truncation. No provider messages, credentials, arbitrary URLs or unsafe paths are persisted. The captured report itself is capped at 2 MiB and may be incomplete even below 100 samples; a duration limit, empty sample or hash success never permits adoption or cutover. Interrupted diagnostics return to Failed after restart rather than silently rerunning; queued but unstarted requests still execute. Use a fresh explicit action for another sample. Prior .10 failures cannot be retroactively reconstructed because their process output was not journaled.

Migration responses now disallow caching, and the workbench sends a fresh query key for job/eligibility reads so older cached responses cannot override live status.

The job-list response includes a read-only `actions` map derived from the same recovery predicates used by command admission. The workbench does not offer original-baseline Resume after `baseline-verification-failed`; use diagnosis and resolve its evidence before another current-source review. This projection is advisory: command admission still rechecks custody and bindings. No action flags are written into the migration journal.
