"""Loopback HTTP contract tests for the catalog-only benchmark."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import unittest
from urllib.parse import parse_qs, urlsplit
from uuid import UUID

SCRIPT = Path(__file__).resolve().parents[1] / "measure_catalog_first_page.py"
TOKEN = "fixture-test-token"
PARENT = "aa" * 16


class CatalogFirstPageTests(unittest.TestCase):
    def measure(self, mismatch=False, kind="MusicAlbum", limit=30):
        requests = []

        class Catalog(BaseHTTPRequestHandler):
            def do_GET(self):
                url = urlsplit(self.path)
                query = parse_qs(url.query)
                token = self.headers.get("X-Emby-Token")
                requests.append((url.path, query, token))
                if url.path == "/Items":
                    if token != TOKEN:
                        self.send_error(401)
                        return
                    count = query["enableTotalRecordCount"] == ["true"]
                    content = {
                        "Items": [{"Id": UUID(int=1 if count or not mismatch else 2).hex}],
                        "TotalRecordCount": 4321 if count else 0,
                    }
                    body = json.dumps(content).encode()
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.end_headers()
                    self.wfile.write(body)
                else:
                    self.send_error(404)

            def log_message(self, _format, *args):
                pass

        with ThreadingHTTPServer(("127.0.0.1", 0), Catalog) as server:
            thread = threading.Thread(target=server.serve_forever)
            thread.start()
            try:
                result = subprocess.run(
                    [sys.executable, str(SCRIPT), f"http://127.0.0.1:{server.server_port}",
                     PARENT, "--trials", "2", "--probe-companion", "--kind", kind,
                     "--limit", str(limit)],
                    env={**os.environ, "JELLYFIN_BROWSE_TOKEN": TOKEN},
                    capture_output=True, text=True, timeout=10,
                    check=False,
                )
            finally:
                server.shutdown()
                thread.join()

        summary = json.loads(result.stdout)
        self.assertNotIn(TOKEN, result.stdout + result.stderr)
        self.assertNotIn(PARENT, result.stdout + result.stderr)
        self.assertEqual(len(requests), 5)
        for (path, query, token), expected in zip(requests[:4], ("true", "false", "false", "true")):
            self.assertEqual(path, "/Items")
            self.assertEqual(query["parentId"], [PARENT])
            self.assertEqual(query["enableTotalRecordCount"], [expected])
            self.assertEqual(query["limit"], [str(limit)])
            self.assertEqual(query["includeItemTypes"], [kind])
            if kind == "MusicArtist":
                self.assertEqual(query["fields"], ["SortName,PrimaryImageAspectRatio"])
            else:
                self.assertNotIn("fields", query)
            self.assertEqual(token, TOKEN)
        self.assertEqual(requests[4], ("/Plugins/AudioGateway/diagnostics/capabilities", {}, None))
        self.assertEqual(summary["companion_probe"]["status"], 404)
        return result, summary

    def test_orders_queries_without_waiting_for_optional_companion(self):
        result, summary = self.measure()
        self.assertEqual(result.returncode, 0)
        self.assertTrue(summary["ordered_id_parity"])
        self.assertEqual(summary["catalog_requests"], 4)
        self.assertEqual(summary["items_in_first_page"], 1)
        self.assertGreater(
            summary["with_total_count"]["median_bytes"],
            summary["without_total_count"]["median_bytes"],
        )

    def test_artist_page_carries_first_grid_fields_and_limit(self):
        result, summary = self.measure(kind="MusicArtist", limit=60)
        self.assertEqual(result.returncode, 0)
        self.assertTrue(summary["ordered_id_parity"])

    def test_incompatible_page_fails_parity(self):
        result, summary = self.measure(mismatch=True)
        self.assertEqual(result.returncode, 1)
        self.assertFalse(summary["ordered_id_parity"])


if __name__ == "__main__":
    unittest.main()
