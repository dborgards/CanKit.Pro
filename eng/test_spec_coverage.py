#!/usr/bin/env python3
"""Tests for eng/spec-coverage.py (standard library only).

    python3 -m unittest discover -s eng -p "test_*.py"
"""

import contextlib
import importlib.util
import io
import json
import tempfile
import unittest
from pathlib import Path

_SPEC = importlib.util.spec_from_file_location('spec_coverage', Path(__file__).with_name('spec-coverage.py'))
spec_coverage = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(spec_coverage)


def rule(identifier, kind='Normative', excluded=None):
    return {'id': identifier, 'kind': kind, 'excluded': excluded}


def register(scope='s', version=1, *rules):
    return {'scope': scope, 'version': version, 'rules': list(rules)}


def record(rule_id, vector, outcome='passed', scope='s', version=1, **more):
    return {'scope': scope, 'version': version, 'rule': rule_id, 'vector': vector, 'outcome': outcome, **more}


def report(registers, records):
    located = [(f'evidence.t.jsonl:{n}', r) for n, r in enumerate(records, 1)]
    return spec_coverage.evaluate({r['scope']: r for r in registers}, located, [])


class Coverage(unittest.TestCase):
    def test_counts_exercised_obligations_over_all_in_scope_obligations(self):
        result = report([register('s', 1, rule('A'), rule('B', 'Policy'), rule('C'))],
                        [record('A', 'a1'), record('B', 'b1')])
        scope, = result['scopes']
        self.assertEqual((3, 2, 2), (scope['obligations'], scope['covered'], scope['passing']))
        self.assertEqual(['C'], scope['untested'])
        self.assertEqual({'obligations': 2, 'covered': 1, 'passing': 1}, scope['kinds']['Normative'])
        self.assertEqual({'obligations': 1, 'covered': 1, 'passing': 1}, scope['kinds']['Policy'])
        self.assertEqual([], result['errors'])

    def test_a_register_without_evidence_keeps_its_whole_denominator(self):
        scope, = report([register('s', 1, rule('A'), rule('B'))], [])['scopes']
        self.assertEqual((2, 0, ['A', 'B']), (scope['obligations'], scope['covered'], scope['untested']))

    def test_a_known_failing_vector_covers_its_rule_and_is_reported(self):
        result = report([register('s', 1, rule('A'))], [
            record('A', 'good'),
            record('A', 'bad', 'failed', step=2, observation=1, difference='missing 5AA 60')])
        scope, = result['scopes']
        self.assertEqual((1, 1, 0), (scope['obligations'], scope['covered'], scope['passing']))
        self.assertEqual('failed', scope['rules'][0]['status'])
        self.assertEqual([('bad', 2, 1, 'missing 5AA 60')],
                         [(v['vector'], v['step'], v['observation'], v['difference']) for v in scope['failed']])
        self.assertIn('`s` A/bad, failed at step 2, observation 1: missing 5AA 60', spec_coverage.markdown(result))

    def test_a_vector_that_never_reached_its_action_covers_nothing(self):
        for outcome in ('unestablished', 'error'):
            with self.subTest(outcome):
                scope, = report([register('s', 1, rule('A'))], [record('A', 'v', outcome)])['scopes']
                self.assertEqual((0, ['A']), (scope['covered'], scope['untested']))
                self.assertEqual([outcome], [v['outcome'] for v in scope['inconclusive']])

    def test_inconclusive_vectors_say_where_they_stopped(self):
        text = spec_coverage.markdown(report([register('s', 1, rule('A'))], [
            record('A', 'slow', 'error', step=3, observation=None, difference='watchdog'),
            record('A', 'setup', 'error', step=0, observation=None, difference='no bus'),
            record('A', 'early', 'unestablished', step=1, observation=2, difference='missing x'),
            record('A', 'untagged', 'unestablished', step=None, observation=None, difference=None)]))
        self.assertIn('- `s` A/early, unestablished at step 1, observation 2: missing x', text)
        self.assertIn('- `s` A/slow, error at step 3: watchdog', text)
        self.assertIn('- `s` A/setup, error at step 0: no bus', text)
        self.assertIn('- `s` A/untagged, unestablished', text)

    def test_the_worst_run_of_a_repeated_vector_counts(self):
        scope, = report([register('s', 1, rule('A'))], [
            record('A', 'v'), record('A', 'v', 'failed', step=1, observation=1, difference='x'), record('A', 'v')])['scopes']
        self.assertEqual({'failed': 1, 'error': 0, 'unestablished': 0, 'passed': 0}, scope['vectors'])
        self.assertEqual((3, 'x'), (scope['failed'][0]['runs'], scope['failed'][0]['difference']))

    def test_excluded_rules_leave_the_denominator_and_are_listed(self):
        result = report([register('s', 1, rule('A'), rule('B', excluded='Not implemented.'))], [record('A', 'v')])
        scope, = result['scopes']
        self.assertEqual((1, 1), (scope['obligations'], scope['covered']))
        self.assertEqual([{'id': 'B', 'reason': 'Not implemented.'}], scope['excluded'])
        self.assertIn('`s` B: Not implemented.', spec_coverage.markdown(result))

    def test_a_zero_denominator_is_not_a_percentage(self):
        for rules in ((), (rule('A', excluded='Out of scope.'),)):
            with self.subTest(rules=rules):
                result = report([register('s', 1, *rules)], [])
                self.assertEqual(0, result['scopes'][0]['obligations'])
                self.assertIn('| `s` | 1 | **n/a** |', spec_coverage.markdown(result))

    def test_the_summary_states_share_and_split(self):
        text = spec_coverage.markdown(report(
            [register('s', 3, rule('A'), rule('B', 'Policy'), rule('C'))], [record('A', 'v', version=3)]))
        self.assertIn('| `s` | 3 | **1 of 3 (33.3%)** | 1 | 1 of 2 | 0 of 1 | 1 passed |', text)
        self.assertIn('- `s`: B, C', text)


class Unattributable(unittest.TestCase):
    def errors(self, registers, records):
        return report(registers, records)['errors']

    def test_evidence_must_name_a_registered_scope_rule_and_version(self):
        registers = [register('s', 2, rule('A'), rule('X', excluded='Not implemented.'))]
        self.assertEqual(['evidence.t.jsonl:1: evidence for the unknown scope t.'],
                         self.errors(registers, [record('A', 'v', scope='t', version=2)]))
        self.assertEqual(['evidence.t.jsonl:1: evidence for the unknown rule s/B.'],
                         self.errors(registers, [record('B', 'v', version=2)]))
        self.assertEqual(['evidence.t.jsonl:1: evidence for s v1, but the register is v2.'],
                         self.errors(registers, [record('A', 'v', version=1)]))
        self.assertEqual(['evidence.t.jsonl:1: evidence for the excluded rule s/X.'],
                         self.errors(registers, [record('X', 'v', version=2)]))
        self.assertEqual(["evidence.t.jsonl:1: unknown outcome 'skipped'."],
                         self.errors(registers, [record('A', 'v', 'skipped', version=2)]))

    def test_rejected_evidence_is_not_counted(self):
        scope, = report([register('s', 2, rule('A'))], [record('A', 'v', version=1)])['scopes']
        self.assertEqual((0, ['A']), (scope['covered'], scope['untested']))


class Files(unittest.TestCase):
    def run_main(self, files: dict, *arguments):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name, content in files.items():
                (root / name).parent.mkdir(parents=True, exist_ok=True)
                (root / name).write_text(content if isinstance(content, str) else json.dumps(content), encoding='utf-8')
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                code = spec_coverage.main(['spec-coverage.py', str(root), *[a.replace('@', str(root)) for a in arguments]])
            written = json.loads((root / 'out' / 'report.json').read_text(encoding='utf-8')) if arguments else None
        return code, output.getvalue(), written

    def test_reads_registers_and_evidence_and_writes_the_report(self):
        lines = '\n'.join(json.dumps(r) for r in (record('A', 'v'), record('A', 'v'))) + '\n\n'
        code, text, written = self.run_main({
            'register.s.json': register('s', 1, rule('A'), rule('B')),
            'nested/evidence.net10.0.1.jsonl': lines}, '--json', '@/out/report.json')
        self.assertEqual(0, code)
        self.assertIn('**1 of 2 (50.0%)**', text)
        self.assertEqual((1, 1, ['B']), (written['schema'], written['scopes'][0]['covered'], written['scopes'][0]['untested']))
        self.assertEqual({'failed': 0, 'error': 0, 'unestablished': 0, 'passed': 1}, written['scopes'][0]['vectors'])

    def test_duplicate_identifiers_fail(self):
        code, text, _ = self.run_main({'register.s.json': register('s', 1, rule('A'), rule('A'))})
        self.assertEqual(1, code)
        self.assertIn('register.s.json: rule A is defined more than once.', text)

    def test_two_different_registers_for_one_scope_fail_and_identical_copies_do_not(self):
        same = register('s', 1, rule('A'))
        self.assertEqual(0, self.run_main({'a/register.s.json': same, 'b/register.s.json': same})[0])
        code, text, _ = self.run_main({'a/register.s.json': same, 'b/register.s.json': register('s', 1, rule('B'))})
        self.assertEqual(1, code)
        self.assertIn('a different register for scope s was already read.', text)

    def test_unreadable_files_and_unknown_kinds_fail(self):
        code, text, _ = self.run_main({
            'register.bad.json': '{"scope": "bad"}', 'register.k.json': register('k', 1, rule('A', 'Advisory')),
            'evidence.x.jsonl': 'not json\n{"scope": "k"}\n'})
        self.assertEqual(1, code)
        self.assertIn('register.bad.json: not a register (KeyError', text)
        self.assertIn("register.k.json: rule A has the unknown kind 'Advisory'.", text)
        self.assertIn('evidence.x.jsonl:1: not an evidence record (JSONDecodeError', text)
        self.assertIn('evidence.x.jsonl:2: not an evidence record (KeyError', text)

    def test_no_register_at_all_fails(self):
        code, text, _ = self.run_main({})
        self.assertEqual(1, code)
        self.assertIn('No register.*.json under', text)

        code, text, _ = self.run_main({'evidence.x.jsonl': json.dumps(record('A', 'v'))})
        self.assertEqual(1, code)
        self.assertIn('evidence.x.jsonl:1: evidence for the unknown scope s.', text)


if __name__ == '__main__':
    unittest.main()
