# Daily metadata edits: pre-deployment acceptance contract

The visible media projection stays read-only. Jellyfin and the analyzer must not
receive a writable media mount. A future publisher may consume a **durable local
outbox** of separately staged, validated NFO, image and text edits. An entry
binds an exact inventory object, the revision and content digest observed when
editing began, and the proposed bytes. A suffix alone is not evidence of type.
This pilot only covers replacements, not deletes or creation. Never run the
offline migration repair operation as a recurring metadata job.

The reference model in `scripts/vfs_sidecar_acceptance.py` has no filesystem or
network writer. The adapter in its tests uses memory only. Its expected behavior:

- Identical desired/remote content: skip regardless of modification time.
  Unmodified local bytes: retain the new remote version.
- Changed remote content or revision since edit: keep the current remote object
  and retain the local proposal for review. Do not retry repeatedly or discard
  either copy. A provider rejecting the conditional write is also a conflict.
- Lost upload acknowledgement: keep the pending edit; reread the target on retry.
  Matching content establishes convergence without a second write.
- No atomic provider precondition: no live publication. A process-local lock,
  token ownership, `rclone copyto`, a recent timestamp, or a stat followed by
  an upload does not prove exclusivity. An enforceable sole-writer design is a
  separate certification track. Never run simultaneous provider OAuth refreshers.
- Preserve the analyzer artifact store separately from media and sidecars.
  For a *validated* portable descriptor, reuse a peak only when its subject,
  source fingerprint, producer/schema, duration and selected artifact all
  match and the restored bytes match an independently retained content digest.
  Do not treat the opaque ETag, a Jellyfin ID, or an adjacent filename as that
  digest. Retain mismatches rather than silently deleting or rebuilding peaks.

Run from the repository root:

```sh
python3 -m unittest discover -s scripts/tests -p test_vfs_sidecar_acceptance.py -v
```

This does not certify cloud conditional operations, payload inspection, a
durable conflict/outbox store, Windows service identity, or a production
migration. Continue to use the [read-only projection](rclone-cloud.md), existing
[interactive conflict recovery](cloud-conflict-recovery.md), and canonical
portable descriptor contract. No live credentials are needed to run the suite.
