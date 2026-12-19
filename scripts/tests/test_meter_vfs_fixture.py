"""Contract checks for the metered synthetic origin (not a Jellyfin scan)."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from urllib.error import HTTPError
from urllib.request import build_opener, ProxyHandler, Request

SCRIPT = Path(__file__).resolve().parents[1] / "meter_vfs_fixture.py"


class MeteredFixtureTests(unittest.TestCase):
    def test_symlinks_never_serve_or_alias_fixture_bytes(self):
        with tempfile.TemporaryDirectory() as temp:
            parent = Path(temp)
            fixture = parent / "fixture"
            fixture.mkdir()
            outside = parent / "outside.txt"
            outside.write_bytes(b"synthetic outside marker")
            (fixture / "track.flac").write_bytes(b"0123456789")
            (fixture / "album").mkdir()
            (fixture / "album" / "index.html").symlink_to(outside)
            (fixture / "alias.txt").symlink_to(fixture / "track.flac")
            (fixture / "linked-directory").symlink_to(fixture / "album", target_is_directory=True)
            opener = build_opener(ProxyHandler({}))
            with subprocess.Popen(
                [sys.executable, str(SCRIPT), str(fixture), "--port", "0"],
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
            ) as proc:
                try:
                    origin = proc.stdout.readline().strip()
                    for path in ("album/", "album/index.html", "alias.txt", "linked-directory/"):
                        with self.subTest(path=path):
                            with self.assertRaises(HTTPError) as denied:
                                opener.open(origin + path, timeout=5)
                            with denied.exception as error:
                                self.assertEqual(error.code, 404)
                                self.assertNotIn(b"synthetic outside marker", error.read())
                    with opener.open(origin + "track.flac", timeout=5) as res:
                        self.assertEqual(res.read(), b"0123456789")
                finally:
                    proc.terminate()
                    proc.communicate(timeout=5)

    def test_allowed_and_blocked_original_audio(self):
        for blocked in (False, True):
            with self.subTest(blocked=blocked), tempfile.TemporaryDirectory() as temp:
                fixture = Path(temp)
                (fixture / "track.flac").write_bytes(b"0123456789")
                (fixture / "album.nfo").write_bytes(b"<album/>")
                args = [sys.executable, str(SCRIPT), temp, "--port", "0"]
                if blocked:
                    args.append("--deny-audio-get")
                opener = build_opener(ProxyHandler({}))
                with subprocess.Popen(
                    args, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True
                ) as proc:
                    try:
                        origin = proc.stdout.readline().strip()
                        with opener.open(Request(origin + "track.flac", method="HEAD"), timeout=5) as res:
                            self.assertEqual(res.headers["Content-Length"], "10")
                            self.assertEqual(res.read(), b"")
                        req = Request(origin + "track.flac", headers={"Range": "bytes=3-5"})
                        if blocked:
                            with self.assertRaises(HTTPError) as denied:
                                opener.open(req, timeout=5)
                            with denied.exception as error:
                                self.assertEqual(error.code, 503)
                                self.assertEqual(error.read(), b"")
                        else:
                            with opener.open(req, timeout=5) as res:
                                self.assertEqual(res.status, 206)
                                self.assertEqual(res.headers["Content-Range"], "bytes 3-5/10")
                                self.assertEqual(res.read(), b"345")
                        with opener.open(origin + "album.nfo", timeout=5) as res:
                            self.assertEqual(res.read(), b"<album/>")
                        # Barrier: the preceding response can be read slightly before its log.
                        records = [json.loads(proc.stderr.readline()) for _ in range(3)]
                        records.sort(key=lambda row: (row["method"] != "HEAD", row["kind"]))
                    finally:
                        proc.terminate()
                        proc.communicate(timeout=5)
                self.assertEqual(records[0], {
                    "method": "HEAD", "kind": "audio", "status": 200, "bytes_written": 0
                })
                self.assertEqual(records[1], {
                    "method": "GET", "kind": "audio",
                    "status": 503 if blocked else 206,
                    "bytes_written": 0 if blocked else 3,
                })
                self.assertEqual(records[2], {
                    "method": "GET", "kind": "sidecar", "status": 200, "bytes_written": 8
                })


if __name__ == "__main__":
    unittest.main()
