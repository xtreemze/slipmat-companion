#!/usr/bin/env python3
"""Read-only loopback HTTP origin for synthetic Jellyfin/rclone fixtures."""

import argparse
import functools
import http.server
import json
from pathlib import Path
import re
import sys
from urllib.parse import unquote, urlsplit

_AUDIO = frozenset({".aac", ".alac", ".flac", ".m4a", ".mp3", ".ogg", ".opus", ".wav", ".wma"})
_SIDECAR = frozenset({".nfo", ".jpg", ".jpeg", ".png", ".webp", ".lrc"})


class MeteredFixture(http.server.SimpleHTTPRequestHandler):
    """Serve files and listings, logging bytes written separately from HEAD/stat traffic."""

    def __init__(self, *args, deny_audio_get=False, **kwargs):
        self._deny_audio_get = deny_audio_get
        super().__init__(*args, **kwargs)

    _remaining = None
    _written = 0

    def send_head(self):
        # Fixtures are static, synthetic directories. Reject symlink aliases
        # rather than permitting a different suffix to hide an audio read.
        root = Path(self.directory).resolve()
        target = Path(self.translate_path(self.path))
        if not target.is_relative_to(root):
            self.send_error(404)
            return None
        relative = target.relative_to(root)
        if any(root.joinpath(*relative.parts[:index]).is_symlink()
               for index in range(1, len(relative.parts) + 1)):
            self.send_error(404)
            return None
        # The inherited directory handler can implicitly open an index file
        # after validating the directory itself; validate those aliases too.
        if target.is_dir() and any(
            (target / name).is_symlink() for name in ("index.html", "index.htm")
        ):
            self.send_error(404)
            return None

        # The base handler serves directories (needed for the rclone HTTP backend),
        # HEAD and full GETs. Add single explicit byte ranges to model VFS reads.
        if self.command == "GET" and self._deny_audio_get and target.suffix.lower() in _AUDIO:
            self.send_response(503)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return None

        range_value = self.headers.get("Range")
        if self.command != "GET" or range_value is None or not target.is_file():
            return super().send_head()

        match = re.fullmatch(r"bytes=([0-9]{1,19})-([0-9]{0,19})", range_value)
        with target.open("rb") as probe:
            size = probe.seek(0, 2)
        start = int(match[1]) if match else size
        requested_end = int(match[2]) if match and match[2] else size - 1
        end = min(requested_end, size - 1)
        if start > end:
            self.send_response(416)
            self.send_header("Content-Range", f"bytes */{size}")
            self.send_header("Content-Length", "0")
            self.end_headers()
            return None

        stream = target.open("rb")
        stream.seek(start)
        self._remaining = end - start + 1
        self.send_response(206)
        self.send_header("Content-Type", self.guess_type(str(target)))
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.send_header("Content-Length", str(self._remaining))
        self.end_headers()
        return stream

    def send_response(self, code, message=None):
        self._status = code
        super().send_response(code, message)

    def copyfile(self, source, outputfile):
        while self._remaining is None or self._remaining > 0:
            limit = 16_384 if self._remaining is None else min(16_384, self._remaining)
            chunk = source.read(limit)
            if not chunk:
                break
            outputfile.write(chunk)
            self._written += len(chunk)
            if self._remaining is not None:
                self._remaining -= len(chunk)

    def handle_one_request(self):
        self._written = 0
        self._remaining = None
        self._status = None
        try:
            super().handle_one_request()
        except (BrokenPipeError, ConnectionResetError):
            self.close_connection = True
        finally:
            if self._status is not None:
                path = Path(unquote(urlsplit(self.path).path))
                suffix = path.suffix.lower()
                kind = "audio" if suffix in _AUDIO else "sidecar" if suffix in _SIDECAR else "other"
                record = {
                    "method": self.command,
                    "kind": kind,
                    "status": self._status,
                    "bytes_written": self._written,
                }
                # No URLs, filenames, headers, or credentials in the evidence.
                print(json.dumps(record), file=sys.stderr, flush=True)

    def log_message(self, _format, *args):
        """Suppress the inherited access log, which includes the raw URL."""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", type=Path, help="directory with synthetic media only")
    parser.add_argument("--port", type=int, default=18787)
    parser.add_argument("--deny-audio-get", action="store_true")
    args = parser.parse_args()
    if not args.fixture.is_dir():
        parser.error("fixture must be a directory")
    handler = functools.partial(
        MeteredFixture, directory=str(args.fixture.resolve()), deny_audio_get=args.deny_audio_get
    )
    with http.server.ThreadingHTTPServer(("127.0.0.1", args.port), handler) as origin:
        print(f"http://127.0.0.1:{origin.server_port}/", flush=True)
        origin.serve_forever()


if __name__ == "__main__":
    main()
