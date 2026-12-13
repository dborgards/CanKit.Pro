#!/usr/bin/env python3
"""Set version and date-released in CITATION.cff for the release being prepared.

    update-citation.py <version> [CITATION.cff]

semantic-release runs this from the exec plugin's prepareCmd with
`${nextRelease.version}`, and @semantic-release/git then commits CITATION.cff
together with CHANGELOG.md. The version is written the way the file already
spells it: with the leading "v" of the release tag (v1.7.0). date-released is
today's date in UTC (YYYY-MM-DD).

Only the two top-level keys are rewritten; every other line is kept byte for
byte. The script fails, without touching the file, if either key is missing or
appears more than once, or if the version is not a semantic version: a citation
that silently keeps an old version would be worse than a stopped release.
Standard library only, like the other scripts in eng/.
"""

import datetime
import re
import sys
from pathlib import Path

VERSION = re.compile(r"^v?(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)$")


def fail(message: str) -> None:
    print(f"update-citation: {message}", file=sys.stderr)
    sys.exit(1)


def main(argv: list[str]) -> None:
    if len(argv) not in (2, 3):
        fail("usage: update-citation.py <version> [CITATION.cff]")

    match = VERSION.match(argv[1])
    if not match:
        fail(f"'{argv[1]}' is not a semantic version")
    version = "v" + match.group(1)

    path = Path(argv[2]) if len(argv) == 3 else Path(__file__).resolve().parent.parent / "CITATION.cff"
    if not path.is_file():
        fail(f"{path} does not exist")

    with path.open("r", encoding="utf-8", newline="") as handle:
        text = handle.read()

    lines = text.splitlines(keepends=True)
    today = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%d")
    wanted = {"version": f"version: {version}", "date-released": f"date-released: {today}"}
    found = {key: 0 for key in wanted}

    for index, line in enumerate(lines):
        body = line.rstrip("\r\n")
        ending = line[len(body):]
        for key in wanted:
            if re.match(rf"^{re.escape(key)}\s*:", body):
                found[key] += 1
                lines[index] = wanted[key] + ending

    missing = [key for key, count in found.items() if count == 0]
    repeated = [key for key, count in found.items() if count > 1]
    if missing:
        fail(f"{path} has no top-level {', '.join(missing)} field")
    if repeated:
        fail(f"{path} has more than one top-level {', '.join(repeated)} field")

    with path.open("w", encoding="utf-8", newline="") as handle:
        handle.write("".join(lines))
    print(f"update-citation: {path} now says version {version}, released {today}")


if __name__ == "__main__":
    main(sys.argv)
