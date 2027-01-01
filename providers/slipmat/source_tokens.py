"""
Short-lived, single-track source tokens (pure; no Music Assistant imports).

A token is the only credential the source route accepts, the same pattern Music
Assistant uses for its own ``/preview`` route: the API command that mints it runs
behind MA's WebSocket authentication and ``library_read`` scope, and the token then
names exactly one track for a bounded time. Tokens are never logged and never
carry provider credentials.
"""

from __future__ import annotations

import secrets
from collections.abc import Callable
from dataclasses import dataclass

DEFAULT_TOKEN_TTL_SECONDS = 6 * 60 * 60  # long enough for a paused track to resume
MAX_LIVE_TOKENS = 512


@dataclass(frozen=True)
class SourceGrant:
    """What one token allows: a single item of a single provider."""

    provider_instance_id_or_domain: str
    item_id: str
    user_id: str | None
    expires_at: float


class SourceTokenStore:
    """Bounded in-memory token store with an injected monotonic clock."""

    def __init__(
        self,
        clock: Callable[[], float],
        ttl_seconds: float = DEFAULT_TOKEN_TTL_SECONDS,
        max_tokens: int = MAX_LIVE_TOKENS,
        token_factory: Callable[[], str] = lambda: secrets.token_urlsafe(24),
    ) -> None:
        """Create a store; ``clock`` must be monotonic seconds."""
        if ttl_seconds <= 0 or max_tokens <= 0:
            raise ValueError("ttl_seconds and max_tokens must be positive")
        self._clock = clock
        self._ttl = ttl_seconds
        self._max = max_tokens
        self._factory = token_factory
        self._grants: dict[str, SourceGrant] = {}

    def __len__(self) -> int:
        """Return the number of stored (possibly expired) grants."""
        return len(self._grants)

    def mint(
        self, provider_instance_id_or_domain: str, item_id: str, user_id: str | None
    ) -> tuple[str, SourceGrant]:
        """Mint a token for one item; sweeps expired tokens and evicts the oldest."""
        if not provider_instance_id_or_domain or not item_id:
            raise ValueError("provider and item_id are required")
        now = self._clock()
        self._sweep(now)
        while len(self._grants) >= self._max:
            oldest = min(self._grants, key=lambda key: self._grants[key].expires_at)
            del self._grants[oldest]
        token = self._factory()
        grant = SourceGrant(provider_instance_id_or_domain, item_id, user_id, now + self._ttl)
        self._grants[token] = grant
        return token, grant

    def resolve(self, token: str) -> SourceGrant | None:
        """Return the grant for a live token, or None (unknown or expired)."""
        if not token:
            return None
        grant = self._grants.get(token)
        if grant is None:
            return None
        if grant.expires_at <= self._clock():
            del self._grants[token]
            return None
        return grant

    def revoke_all(self) -> None:
        """Forget every token (provider unload)."""
        self._grants.clear()

    def _sweep(self, now: float) -> None:
        for key in [k for k, g in self._grants.items() if g.expires_at <= now]:
            del self._grants[key]
