#!/usr/bin/env python3
"""Tests for eng/update-citation.py (standard library only).

    python3 -m unittest discover -s eng -p "test_*.py"

The script runs in the release's prepareCmd. A wrong version or date in CITATION.cff would be
committed by @semantic-release/git, so the tests pin what it rewrites and that it refuses a file
it cannot update instead of leaving the old version behind.
"""

import datetime
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name('update-citation.py')
REPO_CITATION = Path(__file__).resolve().parent.parent / 'CITATION.cff'


class UpdateCitationTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.file = Path(self.dir.name) / 'CITATION.cff'
        self.file.write_text(REPO_CITATION.read_text(encoding='utf-8'), encoding='utf-8')

    def run_script(self, *args):
        return subprocess.run([sys.executable, str(SCRIPT), *args], capture_output=True, text=True)

    def test_sets_version_with_v_prefix_and_utc_date(self):
        before = self.file.read_text(encoding='utf-8').splitlines()
        result = self.run_script('9.8.7', str(self.file))
        self.assertEqual(result.returncode, 0, result.stderr)
        after = self.file.read_text(encoding='utf-8').splitlines()
        today = datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%d')
        self.assertIn('version: v9.8.7', after)
        self.assertIn(f'date-released: {today}', after)
        changed = [(a, b) for a, b in zip(before, after) if a != b]
        self.assertEqual(len(before), len(after))
        self.assertTrue(all(a.split(':')[0] in ('version', 'date-released') for a, _ in changed))
        self.assertIn('cff-version: 1.2.0', after)

    def test_accepts_a_leading_v(self):
        self.assertEqual(self.run_script('v3.0.0', str(self.file)).returncode, 0)
        self.assertIn('version: v3.0.0', self.file.read_text(encoding='utf-8'))

    def test_refuses_a_missing_field_without_changing_the_file(self):
        text = ''.join(l for l in self.file.read_text(encoding='utf-8').splitlines(keepends=True)
                       if not l.startswith('date-released:'))
        self.file.write_text(text, encoding='utf-8')
        result = self.run_script('9.8.7', str(self.file))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('date-released', result.stderr)
        self.assertEqual(self.file.read_text(encoding='utf-8'), text)

    def test_refuses_a_version_that_is_not_semver(self):
        text = self.file.read_text(encoding='utf-8')
        result = self.run_script('latest', str(self.file))
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.file.read_text(encoding='utf-8'), text)


if __name__ == '__main__':
    unittest.main()
