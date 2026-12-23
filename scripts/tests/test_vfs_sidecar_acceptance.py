"""Synthetic reference adapter; no network, external processes, or vault access."""
from dataclasses import replace
from pathlib import Path
import json
import unittest

from scripts.vfs_sidecar_acceptance import Action, Proposal, Snapshot, decide, digest, verify_preserved_peak


class ProviderFixture:
    def __init__(self):
        self.body = b'first version'
        self.version = 1
        self.writes = 0

    def snapshot(self):
        return Snapshot(str(self.version), digest(self.body))

    def conditional_replace(self, expected, body):
        # Models a provider-side atomic operation, not two network calls.
        if expected != str(self.version):
            return False
        self.body = body
        self.version += 1
        self.writes += 1
        return True


class WritebackAcceptance(unittest.TestCase):
    def setUp(self):
        self.remote = ProviderFixture()
        self.pending = Proposal('object-A', self.remote.snapshot(), b'local edit')
        self.inventory = {'object-A': 'nfo', 'object-B': 'original-media'}

    def attempt(self, *, race=False, lost_ack=False, supports_cas=True):
        observed = self.remote.snapshot()
        action = decide(self.pending, observed, self.inventory.get(self.pending.object_id), supports_cas)
        if action is Action.CONDITIONAL_REPLACE:
            if race:
                self.remote.conditional_replace(observed.revision, b'external edit')
            if not self.remote.conditional_replace(observed.revision, self.pending.desired):
                return Action.CONFLICT
            if lost_ack:
                raise TimeoutError('synthetic missing acknowledgement')
        return action

    def test_hash_idempotence_even_if_timestamp_or_revision_changes(self):
        self.remote.conditional_replace('1', self.pending.desired)
        writes = self.remote.writes
        self.assertIs(self.attempt(), Action.ALREADY_PRESENT)
        self.assertEqual(self.remote.writes, writes)

    def test_remote_only_edit_never_rolls_back(self):
        self.pending = replace(self.pending, desired=self.remote.body)
        self.remote.conditional_replace('1', b'external edit')
        self.assertIs(self.attempt(), Action.KEEP_REMOTE)
        self.assertEqual(self.remote.body, b'external edit')

    def test_two_writers_preserve_both_proposals(self):
        self.remote.conditional_replace('1', b'external edit')
        self.assertIs(self.attempt(), Action.CONFLICT)
        self.assertEqual((self.remote.body, self.pending.desired), (b'external edit', b'local edit'))

    def test_changed_then_reverted_requires_review(self):
        first = self.remote.body
        self.remote.conditional_replace('1', b'external edit')
        self.remote.conditional_replace('2', first)
        self.assertIs(self.attempt(), Action.CONFLICT)

    def test_race_at_commit_does_not_overwrite_remote(self):
        self.assertIs(self.attempt(race=True), Action.CONFLICT)
        self.assertEqual((self.remote.body, self.pending.desired), (b'external edit', b'local edit'))

    def test_lost_ack_retry_proves_bytes_without_second_write(self):
        with self.assertRaises(TimeoutError):
            self.attempt(lost_ack=True)
        self.assertIs(self.attempt(), Action.ALREADY_PRESENT)
        self.assertEqual(self.remote.writes, 1)

    def test_unknown_or_media_object_rejected_even_with_metadata_suffix(self):
        for key in ('object-B', 'object-B.nfo', '../cover.jpg'):
            self.pending = replace(self.pending, object_id=key)
            self.assertIs(self.attempt(), Action.BLOCK)
        self.assertEqual(self.remote.writes, 0)

    def test_unsupported_atomic_operation_blocks_modification(self):
        self.assertIs(self.attempt(supports_cas=False), Action.BLOCK)
        self.assertEqual(self.remote.writes, 0)

    def test_absence_or_ambiguous_revision_not_creation_authority(self):
        for observed in (None, Snapshot('', digest(b'abc')), Snapshot('4', 'not-a-digest')):
            self.assertIs(decide(self.pending, observed, 'nfo', True), Action.BLOCK)


class PeakRetention(unittest.TestCase):
    def setUp(self):
        path = Path(__file__).resolve().parents[2] / 'schema/examples/server_extension_analysis_artifact.example.json'
        fixture = json.loads(path.read_text(encoding='utf-8'))
        ref = fixture.pop('artifacts')[1]
        self.expected = dict(fixture, artifact=ref)
        self.body = b'synthetic artifact bytes'
        self.preserved = digest(self.body)

    def test_exact_descriptor_and_separately_verified_bytes(self):
        self.assertTrue(verify_preserved_peak(self.expected, dict(self.expected), self.preserved, self.body))
        self.assertFalse(verify_preserved_peak(self.expected, self.expected, self.preserved, b'damaged'))
        self.assertFalse(verify_preserved_peak(self.expected, self.expected, self.expected['artifact']['etag'], self.body))

    def test_different_source_settings_or_artifact_not_reusable(self):
        for field in ('protocolVersion', 'subject', 'durationMs', 'sourceFingerprint', 'producerVersion', 'sidecarSchemaVersion'):
            with self.subTest(field=field):
                observed = dict(self.expected, **{field: None})
                self.assertFalse(verify_preserved_peak(self.expected, observed, self.preserved, self.body))
        for field in ('kind', 'variant', 'analysisVersion', 'ratePerSecond', 'etag'):
            with self.subTest(field=field):
                observed = dict(self.expected, artifact=dict(self.expected['artifact'], **{field: None}))
                self.assertFalse(verify_preserved_peak(self.expected, observed, self.preserved, self.body))
