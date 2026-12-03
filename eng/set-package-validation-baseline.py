#!/usr/bin/env python3
"""Point package validation at the release that has just been published.

src/Directory.Build.props compares every packed package with PackageValidationBaselineVersion,
the latest restorable release on nuget.org. The Release workflow calls this only after checking
the availability of all release packages. A rerun for an older or equal version is a no-op;
the baseline never moves backwards. The commit lands after the tag and carries [skip ci].

Exactly one matching baseline element must exist; missing or duplicate elements fail loudly.

Usage:
  set-package-validation-baseline.py X.Y.Z                     edit the file only
  set-package-validation-baseline.py X.Y.Z --commit-and-push BRANCH
                                                               edit, commit, push to BRANCH
  --worktree PATH                                              operate on another checkout

The push URL is built from GITHUB_REPOSITORY and GITHUB_TOKEN (the RELEASE_TOKEN the baseline
step holds, the same token semantic-release uses), never taken from the command line, which the
exec plugin logs. PACKAGE_VALIDATION_BASELINE_PUSH_URL overrides it, for a test against a local
repository. git's output is printed with the token redacted.
"""

import argparse
import os
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROPS = Path("src/Directory.Build.props")
ELEMENT = re.compile(r"<PackageValidationBaselineVersion>([^<]*)</PackageValidationBaselineVersion>")


def set_baseline(version: str, props: Path) -> str:
    text = props.read_text(encoding="utf-8")
    new_text, count = ELEMENT.subn(
        f"<PackageValidationBaselineVersion>{version}</PackageValidationBaselineVersion>", text)
    if count != 1:
        raise SystemExit(f"expected exactly one PackageValidationBaselineVersion in {props}, found {count}")
    previous = ELEMENT.search(text).group(1)
    if version_key(previous) < version_key(version):
        props.write_text(new_text, encoding="utf-8")
    return previous


def version_key(version: str) -> tuple[int, ...]:
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        raise SystemExit(f"expected a stable X.Y.Z baseline, found {version!r}")
    return tuple(map(int, version.split(".")))


def push_url() -> str:
    override = os.environ.get("PACKAGE_VALIDATION_BASELINE_PUSH_URL")
    if override:
        return override
    repo = os.environ.get("GITHUB_REPOSITORY")
    token = os.environ.get("GITHUB_TOKEN")
    if not repo or not token:
        raise SystemExit("GITHUB_REPOSITORY and GITHUB_TOKEN are needed to push (or PACKAGE_VALIDATION_BASELINE_PUSH_URL)")
    return f"https://x-access-token:{token}@github.com/{repo}.git"


def git(root: Path, *args: str, redact: str = "") -> None:
    completed = subprocess.run(["git", *args], cwd=root, capture_output=True, text=True)
    output = (completed.stdout + completed.stderr).replace(redact, "***") if redact else completed.stdout + completed.stderr
    if output.strip():
        print(output.strip())
    if completed.returncode != 0:
        shown = [("***" if redact and redact in a else a) for a in args]
        raise SystemExit(f"git {' '.join(shown)} failed with exit code {completed.returncode}")


def commit_and_push(version: str, branch: str, root: Path) -> None:
    # The identity semantic-release uses for its own commits unless overridden.
    name = os.environ.get("GIT_COMMITTER_NAME", "semantic-release-bot")
    email = os.environ.get("GIT_COMMITTER_EMAIL", "semantic-release-bot@martynus.net")
    url = push_url()
    token = os.environ.get("GITHUB_TOKEN", "")
    git(root, "add", "--", str(PROPS))
    git(root, "-c", f"user.name={name}", "-c", f"user.email={email}", "commit", "-q",
        "-m", f"chore(release): point package validation at {version} [skip ci]")
    git(root, "push", url, f"HEAD:refs/heads/{branch}", redact=token)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("version")
    parser.add_argument("--commit-and-push", metavar="BRANCH")
    parser.add_argument("--worktree", type=Path, default=ROOT)
    args = parser.parse_args(argv[1:])
    version = args.version
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        parser.error("version must be X.Y.Z")
    root = args.worktree.resolve()
    previous = set_baseline(version, root / PROPS)
    if version_key(previous) >= version_key(version):
        print(f"PackageValidationBaselineVersion already {previous}; not changing to {version}")
        return 0
    print(f"PackageValidationBaselineVersion: {previous} -> {version}")
    if args.commit_and_push:
        commit_and_push(version, args.commit_and_push, root)
        print(f"pushed to {args.commit_and_push}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
