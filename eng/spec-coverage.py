#!/usr/bin/env python3
"""Specification coverage of the replay registers, from what a test run wrote down.

    python3 eng/spec-coverage.py <directory> [--json <file>]

Two kinds of file are read from <directory>, both written by the replay infrastructure under
tests/CanKit.Pro.Tests/Infrastructure/Replay:

    register.<scope>.json   every obligation of one versioned scope, written whether or not a
                            vector exists for it. This is the denominator.
    evidence.*.jsonl        one line per replayed vector: the rule it names, how far it got and
                            where it first disagreed.

An obligation is *covered* when at least one vector established its precondition, applied its
action and compared the expected effect -- whatever the comparison said. A failed implementation
still exercises a rule (#700), so a failing vector covers its rule and is listed as failed. A
vector that disagreed before its action never established the precondition: it covers nothing and
is listed as inconclusive, as is one that ended in a timeout or an adapter error.

The percentage is bounded by the register. It is the share of the obligations this repository
wrote down for one scope, not a share of the cited specification, and no threshold is enforced on
it. What does fail this script is evidence that cannot be attributed: an unknown scope or rule, a
version other than the register's, a duplicate identifier, two different registers for one scope.

Standard library only; the unit tests are eng/test_spec_coverage.py.
"""

import argparse
import json
import sys
from pathlib import Path

# Worst first: the result of a vector that ran more than once is the worst of its runs.
OUTCOMES = ('failed', 'error', 'unestablished', 'passed')
EXERCISED = ('failed', 'passed')
KINDS = ('Normative', 'Policy')


def load(directory: Path):
    """The registers and evidence records under `directory`, and what was wrong with the files."""
    errors, registers, records = [], {}, []
    for file in sorted(directory.rglob('register.*.json')):
        try:
            register = json.loads(file.read_text(encoding='utf-8'))
            scope, rules = register['scope'], register['rules']
            ids = [rule['id'] for rule in rules]
            for rule in rules:
                if rule['kind'] not in KINDS:
                    errors.append(f'{file.name}: rule {rule["id"]} has the unknown kind {rule["kind"]!r}.')
        except (ValueError, KeyError, TypeError) as error:
            errors.append(f'{file.name}: not a register ({type(error).__name__}: {error}).')
            continue
        for duplicate in sorted({i for i in ids if ids.count(i) > 1}):
            errors.append(f'{file.name}: rule {duplicate} is defined more than once.')
        if scope in registers and registers[scope] != register:
            errors.append(f'{file.name}: a different register for scope {scope} was already read.')
        registers.setdefault(scope, register)
    for file in sorted(directory.rglob('evidence.*.jsonl')):
        for number, line in enumerate(file.read_text(encoding='utf-8').splitlines(), 1):
            if not line.strip():
                continue
            try:
                record = json.loads(line)
                record['scope'], record['version'], record['rule'], record['vector'], record['outcome']
            except (ValueError, KeyError, TypeError) as error:
                errors.append(f'{file.name}:{number}: not an evidence record ({type(error).__name__}: {error}).')
                continue
            records.append((f'{file.name}:{number}', record))
    return registers, records, errors


def evaluate(registers: dict, records: list, errors: list) -> dict:
    """The report: one entry per scope, plus every record that could not be attributed."""
    errors = list(errors)
    vectors = {scope: {} for scope in registers}
    for where, record in records:
        scope, rule, outcome = record['scope'], record['rule'], record['outcome']
        register = registers.get(scope)
        if register is None:
            errors.append(f'{where}: evidence for the unknown scope {scope}.')
            continue
        if record['version'] != register['version']:
            errors.append(f'{where}: evidence for {scope} v{record["version"]}, '
                          f'but the register is v{register["version"]}.')
            continue
        known = {r['id']: r for r in register['rules']}
        if rule not in known:
            errors.append(f'{where}: evidence for the unknown rule {scope}/{rule}.')
            continue
        if known[rule].get('excluded'):
            errors.append(f'{where}: evidence for the excluded rule {scope}/{rule}.')
            continue
        if outcome not in OUTCOMES:
            errors.append(f'{where}: unknown outcome {outcome!r}.')
            continue
        entry = vectors[scope].setdefault((rule, record['vector']), {
            'rule': rule, 'vector': record['vector'], 'outcome': outcome, 'runs': 0})
        entry['runs'] += 1
        if OUTCOMES.index(outcome) <= OUTCOMES.index(entry['outcome']):
            entry['outcome'] = outcome
            for key in ('step', 'observation', 'difference'):
                entry[key] = record.get(key)

    scopes = []
    for scope in sorted(registers):
        register = registers[scope]
        ran = sorted(vectors[scope].values(), key=lambda v: (v['rule'], v['vector']))
        rules = []
        for rule in register['rules']:
            mine = [v['outcome'] for v in ran if v['rule'] == rule['id']]
            status = ('excluded' if rule.get('excluded') else 'failed' if 'failed' in mine
                      else 'passed' if 'passed' in mine else 'untested')
            rules.append({'id': rule['id'], 'kind': rule['kind'], 'status': status,
                          'excluded': rule.get('excluded') or None, 'vectors': len(mine)})

        # An excluded rule has none of these statuses, so it is in no count below.
        def count(kind=None, statuses=('passed', 'failed', 'untested')):
            return sum(1 for r in rules if r['status'] in statuses and kind in (None, r['kind']))

        scopes.append({
            'scope': scope, 'version': register['version'],
            'obligations': count(), 'covered': count(statuses=EXERCISED), 'passing': count(statuses=('passed',)),
            'kinds': {kind: {'obligations': count(kind), 'covered': count(kind, EXERCISED),
                             'passing': count(kind, ('passed',))} for kind in KINDS},
            'untested': [r['id'] for r in rules if r['status'] == 'untested'],
            'excluded': [{'id': r['id'], 'reason': r['excluded']} for r in rules if r['status'] == 'excluded'],
            'vectors': {outcome: sum(1 for v in ran if v['outcome'] == outcome) for outcome in OUTCOMES},
            'failed': [v for v in ran if v['outcome'] == 'failed'],
            'inconclusive': [v for v in ran if v['outcome'] not in EXERCISED],
            'rules': rules,
        })
    return {'schema': 1, 'scopes': scopes, 'errors': errors}


def share(part: int, whole: int) -> str:
    return f'{part} of {whole} ({part / whole * 100:.1f}%)' if whole else 'n/a'


def markdown(report: dict) -> str:
    lines = ['### Specification coverage', '']
    if report['scopes']:
        lines += ['| Scope | Version | Covered obligations | Passing | Normative | Policy | Vectors |',
                  '| --- | ---: | ---: | ---: | ---: | ---: | --- |']
    for s in report['scopes']:
        kinds = [f'{s["kinds"][k]["covered"]} of {s["kinds"][k]["obligations"]}' for k in KINDS]
        ran = ', '.join(f'{n} {outcome}' for outcome, n in s['vectors'].items() if n) or 'none'
        lines.append(f'| `{s["scope"]}` | {s["version"]} | **{share(s["covered"], s["obligations"])}** | '
                     f'{s["passing"]} | {kinds[0]} | {kinds[1]} | {ran} |')

    def section(title, entries):
        if entries:
            lines.extend(['', f'**{title}**', ''] + [f'- {entry}' for entry in entries])

    def where(v):
        if v.get('step') is None:
            return v['outcome']
        # Step 0 is the adapter's construction: an error there has a message and no observation.
        at = f'step {v["step"]}' + ('' if v.get('observation') is None else f', observation {v["observation"]}')
        return f'{v["outcome"]} at {at}: {v["difference"]}'

    section('Untested obligations', [f'`{s["scope"]}`: {", ".join(s["untested"])}'
                                     for s in report['scopes'] if s['untested']])
    section('Failed vectors', [f'`{s["scope"]}` {v["rule"]}/{v["vector"]}, {where(v)}'
                               for s in report['scopes'] for v in s['failed']])
    section('Inconclusive vectors, which cover nothing', [
        f'`{s["scope"]}` {v["rule"]}/{v["vector"]}, {where(v)}' for s in report['scopes'] for v in s['inconclusive']])
    section('Excluded obligations', [f'`{s["scope"]}` {e["id"]}: {e["reason"]}'
                                     for s in report['scopes'] for e in s['excluded']])
    section('Errors', report['errors'])
    lines += ['', '<sub>Covered: at least one vector established the precondition, applied the action and '
              'compared the expected effect, whatever the result. Each figure is bounded by its register and '
              'says nothing about the rest of the cited specification. No threshold is enforced.</sub>']
    return '\n'.join(lines)


def main(argv) -> int:
    parser = argparse.ArgumentParser(description=__doc__.strip().split('\n\n')[0])
    parser.add_argument('directory', type=Path)
    parser.add_argument('--json', type=Path, help='also write the report as JSON to this file')
    arguments = parser.parse_args(argv[1:])

    registers, records, errors = load(arguments.directory) if arguments.directory.is_dir() else ({}, [], [])
    if not registers and not errors:
        errors = [f'No register.*.json under {arguments.directory}. The replay tests publish them.']
    report = evaluate(registers, records, errors)
    if arguments.json:
        arguments.json.parent.mkdir(parents=True, exist_ok=True)
        arguments.json.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(markdown(report))
    return 1 if report['errors'] else 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
