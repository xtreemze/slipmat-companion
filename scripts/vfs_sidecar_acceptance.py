"""Offline acceptance model, not a filesystem, sync client, or production writer."""
from dataclasses import dataclass
from enum import Enum
from hashlib import sha256


def digest(payload):
    return sha256(payload).hexdigest()


class Action(Enum):
    BLOCK = 'blocked'
    KEEP_REMOTE = 'local unchanged'
    ALREADY_PRESENT = 'desired bytes already present'
    CONFLICT = 'keep remote; retain local proposal'
    CONDITIONAL_REPLACE = 'replace only at the observed base revision'


@dataclass(frozen=True)
class Snapshot:
    revision: str
    sha256: str


@dataclass(frozen=True)
class Proposal:
    """An update to an existing catalog-classified object, never path discovery."""
    object_id: str
    base: Snapshot
    desired: bytes


def decide(proposal, observed, admitted_role, atomic_replace):
    # Role comes from a verified inventory, not from an untrusted filename or
    # a UI request. No creation, deletion, user-selected paths, or media writes.
    if admitted_role not in ('nfo', 'artwork', 'text'):
        return Action.BLOCK
    if observed is None or proposal.base is None:
        return Action.BLOCK
    for snapshot in (observed, proposal.base):
        if not snapshot.revision or len(snapshot.sha256) != 64 or any(
            c not in '0123456789abcdef' for c in snapshot.sha256
        ):
            return Action.BLOCK
    wanted = digest(proposal.desired)
    if observed.sha256 == wanted:
        return Action.ALREADY_PRESENT
    if wanted == proposal.base.sha256:
        return Action.KEEP_REMOTE
    if observed != proposal.base:
        return Action.CONFLICT
    return Action.CONDITIONAL_REPLACE if atomic_replace else Action.BLOCK


def verify_preserved_peak(expected, observed, expected_digest, body):
    """Compare two trusted descriptors for one selected artifact, and its bytes.

    The caller selects the reference from the existing portable descriptor;
    ETag is opaque. It is not a content hash.
    """
    required = ('protocolVersion', 'subject', 'sourceFingerprint', 'producerVersion',
                'sidecarSchemaVersion', 'durationMs', 'artifact')
    if not expected or not observed or any(key not in expected for key in required):
        return False
    if any(expected[key] != observed.get(key) for key in required):
        return False
    artifact = expected['artifact']
    if (not isinstance(artifact, dict) or artifact.get('kind') not in ('waveform', 'spectral-waveform')
            or not artifact.get('variant') or not artifact.get('etag')
            or not isinstance(artifact.get('ratePerSecond'), int) or artifact['ratePerSecond'] < 1):
        return False
    if artifact['kind'] == 'spectral-waveform' and not artifact.get('analysisVersion'):
        return False
    return bool(body) and digest(body) == expected_digest
