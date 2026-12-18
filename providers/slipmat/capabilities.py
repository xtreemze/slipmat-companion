"""
Slipmat server-extension capabilities for the Music Assistant host (pure).

The response follows ``schema/server-extension-capabilities-v1.schema.json``:
optional acceleration, never authoritative. Host compatibility (MA's schema
version) is the Slipmat client's job, not this document's.
"""

from __future__ import annotations

from typing import Any

PROTOCOL_VERSION = "1.0.0"
SERVICE_IDENTITY = "slipmat-music-assistant"


def build_capabilities(producer_version: str, *, original_source: bool) -> dict[str, Any]:
    """Return the capability document for this plugin build."""
    degraded: list[str] = []
    if not original_source:
        degraded.append("original-source-unavailable")
    return {
        "protocolVersion": PROTOCOL_VERSION,
        "mode": "optional-acceleration",
        "authoritative": False,
        "serviceIdentity": SERVICE_IDENTITY,
        "producerVersion": producer_version,
        "host": "music-assistant",
        "modules": {
            # analysis artifacts arrive in a later phase
            "analysisArtifacts": False,
            "analysisCoverage": False,
            "originalSource": original_source,
            "shortOriginalSourceLease": original_source,
            "transcodeSource": False,
            "playbackReporting": False,
        },
        "health": {
            "analyzer": {"status": "unavailable"},
            "artifactStore": {"status": "unavailable"},
        },
        "degradedReasons": degraded,
    }
