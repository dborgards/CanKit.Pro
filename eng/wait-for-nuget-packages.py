#!/usr/bin/env python3
"""Wait for every release package to become restorable from NuGet.org."""

import argparse
import json
import re
import sys
import time
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

BASE = "https://api.nuget.org/v3-flatcontainer"
STABLE_VERSION = re.compile(r"[0-9]+\.[0-9]+\.[0-9]+")
RETRY_INTERVAL = 5
REQUEST_TIMEOUT = 10


def package_ids(directory: Path, version: str) -> set[str]:
    suffix = f".{version}.nupkg"
    ids = set()
    for package in directory.glob("*.nupkg"):
        package_id = package.name.removesuffix(suffix)
        if not package.name.endswith(suffix) or not re.fullmatch(r"[a-zA-Z0-9_.-]+", package_id):
            raise ValueError(f"unexpected package filename for {version}: {package.name}")
        ids.add(package_id.lower())
    if not ids:
        raise ValueError(f"no .nupkg files in {directory}")
    return ids


def available(package_id: str, version: str, deadline: float) -> bool:
    root = f"{BASE}/{package_id}"
    # A successful push can precede both version listing and download availability.
    try:
        index_timeout = min(REQUEST_TIMEOUT, deadline - time.monotonic())
        if index_timeout <= 0:
            return False
        with urlopen(f"{root}/index.json", timeout=index_timeout) as response:
            if version not in json.load(response)["versions"]:
                return False
        download_timeout = min(REQUEST_TIMEOUT, deadline - time.monotonic())
        if download_timeout <= 0:
            return False
        request = Request(f"{root}/{version}/{package_id}.{version}.nupkg", method="HEAD")
        with urlopen(request, timeout=download_timeout) as response:
            return response.status == 200 and time.monotonic() < deadline
    except HTTPError as exc:
        # A first release can return 404 for the entire package ID until it is indexed.
        if exc.code in (404, 408, 429) or 500 <= exc.code < 600:
            return False
        raise
    except (URLError, TimeoutError, ConnectionError):
        return False


def wait_for_packages(ids: set[str], version: str, timeout: int) -> set[str]:
    pending = set(ids)
    deadline = time.monotonic() + timeout
    while pending and time.monotonic() < deadline:
        for package_id in sorted(pending):
            if time.monotonic() >= deadline:
                break
            if available(package_id, version, deadline):
                pending.remove(package_id)
        if pending:
            remaining = deadline - time.monotonic()
            if remaining > 0:
                time.sleep(min(RETRY_INTERVAL, remaining))
    return pending


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version")
    parser.add_argument("directory", type=Path)
    parser.add_argument("--timeout", type=int, default=300, help="maximum wait in seconds")
    args = parser.parse_args()
    if not STABLE_VERSION.fullmatch(args.version) or args.timeout <= 0:
        parser.error("version must be X.Y.Z and timeout must be positive")
    try:
        ids = package_ids(args.directory, args.version)
        pending = wait_for_packages(ids, args.version, args.timeout)
    except (ValueError, KeyError, TypeError, HTTPError) as exc:
        print(f"NuGet availability check failed: {exc}", file=sys.stderr)
        return 1
    if pending:
        print(f"Timed out after {args.timeout}s waiting for NuGet.org to serve {args.version}: "
              f"{', '.join(sorted(pending))}. Package validation baseline unchanged.", file=sys.stderr)
        return 1
    print(f"NuGet.org serves {len(ids)} package(s) for {args.version}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
