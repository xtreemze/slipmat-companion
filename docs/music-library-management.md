# Music library management

Open the Audio Gateway dashboard as a Jellyfin administrator. Select the saved Music profile and choose **Manage music**. Verify the destination shown by **Check import readiness** before selecting any files.

## Import an album

1. Choose files, choose an album folder or drop either into the dashboard. For a folder named `Album`, set the destination subfolder to `Artist`. For individual tracks, use `Artist/Album`. Check the proposed paths, including capitalization.
2. Select **Review files**. Companion temporarily copies the files to private server storage and reads supported tags. Review can download existing objects to compare them. It makes no cloud changes.
3. Review each row. Remove unwanted files or correct the relative paths. For different content at an occupied name, **Keep both** proposes an alternate name. Check it and review again. For a capitalization conflict, match the existing parent folder spelling. A new filename can create a second Jellyfin track.
4. Pause external writers, sync clients and other administration sessions for this cloud folder. Confirm exclusive access and choose **Import new files**. Keep the dashboard open. Each file is verified separately. Stopping after a file preserves completed uploads.
5. Check **Verified imports** for the Jellyfin indexing status. Tracks appear automatically when the cloud listing catches up. If indexing fails, check mount health and the server log before retrying.

**Watch an incoming folder on this device** is optional on browsers with a secure directory picker. It reads a folder while the dashboard is open and visible, checking about every 45 seconds. The selected root name is omitted. Only the files below it are queued. Review and import still need your approval. The browser does not persist the handle in Companion. Stop watching or close the dashboard when done. Use the ordinary folder picker if watching is unavailable.

### File limits

- FLAC, MP3, M4A, Ogg Vorbis, Opus, WAV, JPEG, PNG and timestamped LRC are supported. Include a separate `cover.jpg` for artwork. Playlists, executable files, NFO and hidden paths are excluded.
- Choose up to 250 files per batch, each up to 256 MiB. Artwork is limited to 16 MiB and 25 megapixels, and LRC to 1 MiB. A proxy may have a lower limit. The server requires Content-Length. Structural checks and tag previews cannot guarantee decodability.
- Server staging is limited to 512 files and 4 GiB across administrators, with a 512 MiB disk reserve. Reviews expire after two hours or a restart. Clear the selection to discard temporary uploads. A folder watch is limited to 500 entries per check, 16 levels and 2,000 tracked paths per session.
- The storage view shows server staging space and the logical length of cache files. Sparse files can occupy fewer disk blocks. Large caches can show unknown. Provider quota is separate.

## Correct a track or album

Open **Edit track or album details in Jellyfin**. Choose **Tracks** or **Albums** under **Edit details for**, search by name, and check the relative path. Albums support title and release year. Tracks also support track number. An album edit leaves track tags and file names alone. Choose **Save to Jellyfin**. If someone changed the item or a scan is running, search again before saving.

To undo a correction, select an earlier value set, check the preview and save. Companion keeps the last ten distinct pre-save snapshots per library and item, including snapshots before an interrupted save. It does not change favorites, rename files, rewrite embedded tags or save sidecars.

**Keep album title and year after metadata refreshes** is selected by default for a first edit. With protection selected, Companion reapplies the saved title and year during Jellyfin metadata refreshes, including **Replace all metadata**. Other fields and new tracks can still receive metadata. Clear protection and save to let a later refresh choose the title and year again. Existing edits need to be saved with protection to opt in. Track edits can still be replaced by a refresh. Keep Companion installed and its **Slipmat album edits** provider enabled for protected edits. Protection checks the album ID, path, library and cloud profile binding. After moving an album or changing its profile, check the values and save again.

The year field sets Jellyfin’s production year. Clearing it preserves any separate premiere date, which some views use as a fallback. The original source tags remain available for other clients.

For permanent source edits, prepare a corrected copy locally and import it under a distinct filename. The original remains in the cloud. Alternate cover images are not guaranteed to become primary artwork. Keep a separate backup of new files. A retained migration backup represents the original cutover and does not receive later additions.

## Prevent NFO writes on a read-only Music mount

Jellyfin 12.4 can run an explicitly selected NFO saver even with **Save local metadata** turned off. New Music libraries created by Companion start with an empty saver list. For an existing library, use Companion 0.5.2.23 or later. Version 0.5.2.22 could persist the temporary override during startup reconciliation. Set `SLIPMAT_READONLY_MUSIC_PROFILE` to its exact Companion profile ID in the Jellyfin service environment and restart Jellyfin. Use the profile ID shown in the plugin configuration, not the library name. The cloud scan policy must already be in place, including disabled audio image extraction. The profile must be enabled, have a single explicit projection path and match its read-only rclone mount. Leave local metadata saving off.

Wait for the server log to report **Read-only Music refresh policy active** before refreshing. Companion removes NFO from the cached saver list for that profile. A missing list becomes an explicit empty list to prevent fallback to global savers. NFO reading, local tags, protected edits and online providers remain enabled according to the library settings. The policy does not save `options.xml` or change the mount. It rechecks the cache every 15 seconds to handle library changes. After changing libraries, allow that interval before refreshing. Avoid saving library settings for a migration with a sealed options file, since Jellyfin can persist the current settings and change the checksum required for boot recovery. Remove the environment setting and restart to return to the on-disk settings.

## Live album pages in Jellyfin Web 12.4

On the Jellyfin server, enable the integration in the service environment. For systemd, use `systemctl edit jellyfin.service` and add

```ini
[Service]
Environment=SLIPMAT_ALBUM_LIVE=1
```

Restart Jellyfin. Companion adds one script to the served HTML for `/web/` and `/web/index.html`. Package files stay untouched, so replacing the web package preserves the integration. If you previously added the script manually, restore the matching package’s original HTML. To disable the integration, remove the setting and restart Jellyfin.

Open a fresh page after installation. The script checks the current album through the signed-in client on library notifications, when returning to the tab, and every 15 seconds while visible. It uses Jellyfin’s detail view to redraw changed albums. It does not scan the library, reload the browser, or change playback. A dialog or active edit can delay the redraw. After a major Web change, check that the detail view still redraws and the script loads once. Separately hosted web clients do not pass through this integration. Other clients control their own refresh behavior.

## Operator requirements and recovery

- This initial writer supports a saved Linux read-only rclone Music projection backed by a dedicated non-root Jottacloud folder, including compatible Tele2 profiles. Other projection types remain available for playback. Existing server-managed rclone authentication is used. A changed account needs a new remote name.
- The source and mount must match the saved profile and the exact Jellyfin library. The server checks Linux mount flags, provider readiness and migration custody. Overlapping migrations block publishing, except for completed or rolled-back work and stable promoted libraries still observing or uncertified. This operation grants no certification or retirement authority.
- The playback mount remains read-only. Imports use a separate direct rclone add operation. The server holds the shared migration journal lease and Companion writer fence and checks the destination again. Rclone cannot guarantee atomic create against an independent concurrent writer. **Only one writer may operate on the cloud folder.**
- Companion compares SHA-256 at the requested path and checks for case aliases. The dashboard detects repeated audio in the batch. The server also rechecks matching audio from its latest 500 verified receipts for that profile binding. The panel shows the latest 25. This is not a full-library content index. Identical cover art or lyrics can be used in several albums.
- Companion rechecks staged bytes, uses immutable copy with existing objects skipped and verifies the uploaded bytes by reading them back. Budget for upload and readback. A timeout can leave a new object without a receipt. Review again. Matching objects are skipped. A different object requires inspection or another name. There is no automatic cloud delete, rename, in-place overwrite or album-wide rollback.
- Verified audio imports are queued immediately. Companion checks the read-only mount and adds each new path to Jellyfin without scanning siblings. Pending receipts survive restarts. If the mount or library is busy, Companion retries for up to an hour. Check readiness for indexing status. Companion totals the catalog durations of all tracks in the album, including disc subfolders, after each audio import. If a duration is still missing, it retries without saving a partial total. Artwork and lyrics are sidecars and do not create catalog entries.
- The service owns the private `music-management` directory under the Companion store. Keep that store outside all media, cache and backup roots. Restrict its permissions to the server account. Receipts and snapshots include paths and metadata. Protect server and reverse-proxy logs because request URLs can contain file names.

Before enabling a new provider or deploying an upgrade, test a disposable profile with synthetic media. Confirm collision handling, failed transfers, refresh, catalog edits and playback before accepting real contributions.
