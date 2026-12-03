"""Regression tests for the NuGet restore race (#642), with no network or GitHub writes."""

import importlib.util
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.error import HTTPError

ENG = Path(__file__).resolve().parent
VERSION = "1.5.0"
BASELINE = ENG / "set-package-validation-baseline.py"
SPEC = importlib.util.spec_from_file_location("wait_for_nuget_packages", ENG / "wait-for-nuget-packages.py")
wait = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(wait)


class NuGetAvailability(unittest.TestCase):
    def setUp(self):
        self.now = 0

    def sleep(self, seconds):
        self.now += seconds

    def test_waits_until_last_package_can_restore(self):
        def available(package, version, deadline):
            self.assertEqual(version, VERSION)
            return package == "core" or self.now >= wait.RETRY_INTERVAL

        with patch.object(wait.time, "monotonic", lambda: self.now), \
                patch.object(wait.time, "sleep", self.sleep), \
                patch.object(wait, "available", side_effect=available) as probe:
            self.assertEqual(wait.wait_for_packages({"core", "new-profile"}, VERSION, 20), set())
            self.assertEqual([call.args[0] for call in probe.call_args_list], ["core", "new-profile", "new-profile"])

    def test_timeout_returns_only_missing_packages(self):
        with patch.object(wait.time, "monotonic", lambda: self.now), \
                patch.object(wait.time, "sleep", self.sleep), \
                patch.object(wait, "available", side_effect=lambda package, *_: package == "core"):
            self.assertEqual(wait.wait_for_packages({"core", "new-profile"}, VERSION, 7), {"new-profile"})
            self.assertEqual(self.now, 7)

    def test_cli_reports_missing_packages_with_nonzero_exit(self):
        with tempfile.TemporaryDirectory() as directory:
            (Path(directory) / f"CanKit.Pro.{VERSION}.nupkg").touch()
            with patch.object(sys, "argv", ["wait", VERSION, directory, "--timeout", "7"]), \
                    patch.object(wait, "wait_for_packages", return_value={"cankit.pro"}), \
                    patch("sys.stderr", new_callable=io.StringIO) as stderr:
                self.assertEqual(wait.main(), 1)
                self.assertIn("cankit.pro", stderr.getvalue())
                self.assertIn("baseline unchanged", stderr.getvalue())

    def test_new_package_id_or_missing_blob_retries(self):
        missing = HTTPError("https://example.test/nuget", 404, "Not Found", {}, None)
        with patch.object(wait, "urlopen", side_effect=missing):
            self.assertFalse(wait.available("new-profile", VERSION, wait.time.monotonic() + 10))
        index = io.BytesIO(json.dumps({"versions": [VERSION]}).encode())
        with patch.object(wait, "urlopen", side_effect=[index, missing]) as urlopen:
            self.assertFalse(wait.available("new-profile", VERSION, wait.time.monotonic() + 10))
            request = urlopen.call_args.args[0]
            self.assertEqual(request.get_method(), "HEAD")
            self.assertTrue(request.full_url.endswith(f"/new-profile/{VERSION}/new-profile.{VERSION}.nupkg"))

    def test_package_ids_preserve_dots_and_reject_wrong_version_or_empty_batch(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            with self.assertRaisesRegex(ValueError, "no .nupkg"):
                wait.package_ids(root, VERSION)
            (root / f"CanKit.Pro.CANopen.Cia401.{VERSION}.nupkg").touch()
            (root / f"CanKit.Pro.CANopen.Cia401.{VERSION}.snupkg").touch()
            self.assertEqual(wait.package_ids(root, VERSION), {"cankit.pro.canopen.cia401"})
            (root / "CanKit.Pro.1.4.0.nupkg").touch()
            with self.assertRaisesRegex(ValueError, "unexpected package"):
                wait.package_ids(root, VERSION)


class BaselineCommit(unittest.TestCase):
    def test_update_push_then_rerun_or_run_older_release_without_rolling_back(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            checkout, remote = root / "main", root / "remote.git"

            def git(*args):
                return subprocess.check_output(["git", *args], text=True, stderr=subprocess.STDOUT).strip()

            git("init", "--bare", str(remote))
            git("init", "-b", "main", str(checkout))
            props = checkout / "src/Directory.Build.props"
            props.parent.mkdir()
            props.write_text("<PackageValidationBaselineVersion>1.4.0</PackageValidationBaselineVersion>\n", encoding="utf-8")
            git("-C", str(checkout), "add", ".")
            git("-C", str(checkout), "-c", "user.name=Test", "-c", "user.email=test@example.test", "commit", "-m", "baseline")
            git("-C", str(checkout), "push", str(remote), "main")

            for version in (VERSION, VERSION, "1.4.9"):
                subprocess.run(
                    [sys.executable, str(BASELINE), version, "--commit-and-push", "main", "--worktree", str(checkout)],
                    env={**os.environ, "PACKAGE_VALIDATION_BASELINE_PUSH_URL": str(remote), "GITHUB_TOKEN": ""},
                    check=True, capture_output=True, text=True,
                )
            self.assertIn(VERSION, git("--git-dir", str(remote), "show", "main:src/Directory.Build.props"))
            self.assertEqual(git("--git-dir", str(remote), "rev-list", "--count", "main"), "2")
            self.assertTrue(git("--git-dir", str(remote), "log", "-1", "--format=%s", "main").endswith("[skip ci]"))


if __name__ == "__main__":
    unittest.main()
