"""Exercise the companion through a real Music Assistant dev server on loopback."""

from __future__ import annotations

import asyncio
from pathlib import Path
from typing import Any
from uuid import uuid4

import pytest
from aiohttp import ClientSession, ClientWebSocketResponse

REPO = Path(__file__).resolve().parents[1]
SOURCE_ROUTE = "/slipmat/source"


async def _command(ws: ClientWebSocketResponse, command: str, **args: Any) -> dict[str, Any]:
    """Wait for this command's response, ignoring unsolicited server events."""
    message_id = uuid4().hex
    async with asyncio.timeout(10):
        await ws.send_json({"message_id": message_id, "command": command, "args": args})
        while True:
            result: dict[str, Any] = await ws.receive_json()
            if result.get("message_id") == message_id:
                return result


async def test_dev_provider_registers_public_wire_surfaces(tmp_path: Path) -> None:
    """Discover, configure, exercise, and remove the unlisted development provider."""
    testing = pytest.importorskip(
        "music_assistant.testing", reason="requires the upstream real-server test fixture"
    )
    async with (
        testing.full_mass_context(tmp_path, dev_providers_path=REPO) as mass,
        ClientSession() as session,
    ):
        origin = mass.webserver.internal_base_url
        admin = await mass.webserver.auth.create_user(username="slipmat-test-admin", role="admin")
        token = await mass.webserver.auth.create_token(admin, "slipmat-test")
        async with session.ws_connect(f"{origin}/ws") as ws:
            hello = await ws.receive_json(timeout=10)
            assert hello["schema_version"] >= hello["min_supported_schema_version"]
            assert "result" in await _command(ws, "auth", token=token)

            setup = await _command(ws, "config/providers/setup", provider_domain="slipmat")
            instance_id = setup["result"]["result"]["instance_id"]
            assert mass.get_provider(instance_id) is not None

            capabilities = (await _command(ws, "slipmat/capabilities"))["result"]
            assert capabilities["serviceIdentity"] == "slipmat-music-assistant"
            assert capabilities["authoritative"] is False
            assert capabilities["modules"]["originalSource"] is True

            missing = await _command(ws, "slipmat/source/resolve", item_id="999999")
            assert missing["result"] == {"available": False, "reasons": ["no-provider-mapping"]}

            async with session.options(f"{origin}{SOURCE_ROUTE}") as response:
                assert response.status == 204
                assert "Range" in response.headers["Access-Control-Allow-Headers"]
            async with session.get(f"{origin}{SOURCE_ROUTE}") as response:
                assert response.status == 404
                assert response.reason == "Unknown or expired source token"

            removed = await _command(ws, "config/providers/remove", instance_id=instance_id)
            assert "result" in removed
            assert "error_code" in await _command(ws, "slipmat/capabilities")
            async with session.options(f"{origin}{SOURCE_ROUTE}") as response:
                assert response.status != 204
