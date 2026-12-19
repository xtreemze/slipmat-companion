#!/usr/bin/env python3
"""Measure bounded Jellyfin first-page queries without requesting media or artwork."""

import argparse
import ipaddress
import json
import os
import statistics
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener
from uuid import UUID

_MAX_BODY_BYTES = 4 * 1024 * 1024
_COMPANION = "/Plugins/AudioGateway/diagnostics/capabilities"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def catalog_origin(value):
    parsed = urlsplit(value)
    try:
        loopback = ipaddress.ip_address(parsed.hostname or "").is_loopback
    except ValueError:
        loopback = parsed.hostname == "localhost"
    if (
        parsed.scheme not in {"http", "https"} or not parsed.hostname
        or (parsed.scheme == "http" and not loopback)
        or parsed.username is not None or parsed.password is not None
        or parsed.query or parsed.fragment
    ):
        raise ValueError("use an HTTPS server URL or an HTTP loopback tunnel, without credentials")
    return value.rstrip("/")


def read_json(opener, base, path, token=None):
    headers = {"Accept": "application/json", "Accept-Encoding": "identity"}
    if token:
        headers["X-Emby-Token"] = token
    started = time.monotonic()
    with opener.open(Request(base + path, headers=headers), timeout=10) as response:
        headers_ms = (time.monotonic() - started) * 1000
        body = response.read(_MAX_BODY_BYTES + 1)
    elapsed_ms = (time.monotonic() - started) * 1000
    if len(body) > _MAX_BODY_BYTES:
        raise ValueError("catalog response exceeded the measurement limit")
    return json.loads(body), {
        "bytes": len(body), "headers_ms": headers_ms, "elapsed_ms": elapsed_ms
    }


def first_page(opener, base, token, parent, kind, limit, count):
    query = urlencode({
        "parentId": parent, "recursive": "true", "includeItemTypes": kind,
        "sortBy": "SortName", "sortOrder": "Ascending", "limit": limit,
        **({"fields": "SortName,PrimaryImageAspectRatio"} if kind == "MusicArtist" else {}),
        "enableImages": "true", "imageTypeLimit": 1,
        "enableImageTypes": "Primary,Backdrop", "enableUserData": "false",
        "enableTotalRecordCount": str(count).lower(),
    })
    result, sample = read_json(opener, base, "/Items?" + query, token)
    items = result["Items"]
    if not isinstance(items, list) or len(items) > limit:
        raise ValueError("server returned a malformed or unbounded catalog page")
    ids = tuple(UUID(item["Id"]) for item in items)
    return ids, sample


def compare_first_page(base, token, parent, kind, limit, trials):
    opener = build_opener(NoRedirect(), ProxyHandler({}))
    samples = {True: [], False: []}
    expected = None
    parity = True
    # AB/BA ordering reduces warm-cache bias; separate clean runs are needed for cold tests.
    for index in range(trials):
        for count in ((True, False) if index % 2 == 0 else (False, True)):
            ids, sample = first_page(opener, base, token, parent, kind, limit, count)
            if expected is None:
                expected = ids
            parity = parity and ids == expected
            samples[count].append(sample)

    result = {
        label: {
            f"median_{metric}": round(statistics.median(row[metric] for row in samples[count]), 2)
            for metric in ("bytes", "headers_ms", "elapsed_ms")
        }
        for count, label in ((True, "with_total_count"), (False, "without_total_count"))
    }
    result.update({
        "catalog_requests": 2 * trials,
        "ordered_id_parity": parity,
        "items_in_first_page": len(expected),
    })
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", help="HTTPS origin or HTTP loopback (including SSH tunnel)")
    parser.add_argument("parent_id", type=UUID, help="stock Jellyfin library item ID")
    parser.add_argument("--kind", choices=("MusicAlbum", "MusicArtist", "Audio", "Movie", "Video"), default="MusicAlbum")
    parser.add_argument("--limit", type=int, choices=range(1, 101), default=30, metavar="1..100")
    parser.add_argument("--trials", type=int, choices=range(1, 11), default=4, metavar="1..10")
    parser.add_argument("--probe-companion", action="store_true", help="time the public capability request separately")
    args = parser.parse_args()
    token = os.environ.get("JELLYFIN_BROWSE_TOKEN")
    if not token:
        parser.error("set JELLYFIN_BROWSE_TOKEN to a Jellyfin user access token")
    try:
        base = catalog_origin(args.server)
        result = compare_first_page(base, token, args.parent_id.hex, args.kind, args.limit, args.trials)
        if args.probe_companion:
            try:
                _, sample = read_json(build_opener(NoRedirect(), ProxyHandler({})), base, _COMPANION)
                result["companion_probe"] = {"status": 200, **{k: round(v, 2) for k, v in sample.items()}}
            except HTTPError as exc:
                result["companion_probe"] = {"status": exc.code}
            except (URLError, TimeoutError, ValueError):
                result["companion_probe"] = {"status": "unavailable"}
        print(json.dumps(result, indent=2))
    except HTTPError as exc:
        parser.exit(1, f"Catalog request failed: HTTP {exc.code}\n")
    except (URLError, TimeoutError, ValueError, KeyError, TypeError):
        parser.exit(1, "Catalog measurement failed: check server, authentication and JSON response.\n")
    return 0 if result["ordered_id_parity"] and result["items_in_first_page"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
