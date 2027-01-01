# Specification coverage

[Issue #700](https://github.com/dborgards/CanKit.Pro/issues/700) under
[epic #696](https://github.com/dborgards/CanKit.Pro/issues/696)

Line coverage says which code ran. Specification coverage says which written-down
obligations a replay vector exercised. CI prints it on the summary page of the Linux
leg and uploads `specification.json` with the test results. The figures are
informational and no threshold is enforced.

## What is counted

A replay register is one versioned scope of obligations. Each rule records the
specification, edition, clause, role, precondition, action, expected effect,
permitted alternatives and an SRS identifier. Classes marked `[ReplayCatalog]`
hold the registers, and a test run publishes every one of them, whether or not a
vector names its rules. That list is the denominator.

Each replayed vector names one rule and marks its steps: those that establish the
precondition, those that apply the action and those that only check afterwards.
Every step is compared with its expected observations, in the order they are
listed. A step may leave that order open (`InAnyOrder`): its observations are then
all expected, each as often as it is listed, in whatever order they come. That is
for observations the device under test does not order among themselves — two
frames that leave on different paths from one request — and for nothing else; what
has an order stays in a step of its own. The run leaves one evidence line with one
of four outcomes.

| Outcome | Meaning | Covers the rule |
| --- | --- | --- |
| `passed` | Every step matched | Yes |
| `failed` | The first difference is at the action or later | Yes |
| `unestablished` | The first difference is before the action, or no step is marked as the action | No |
| `error` | Watchdog timeout or an adapter exception | No |

A failing implementation still exercises a rule, so a failed vector covers its rule
and is listed as failed. A vector that never reached its action is listed as
inconclusive and covers nothing.

A rule can carry a reason for being excluded. It then leaves the denominator, takes
no vectors and is listed on its own.

Untested means no vector of the shared replay contract names the rule. Suites that
have not moved to the contract may still exercise the behaviour. They do not count
until they do.

## What the figure does not say

The percentage is the share of the obligations this repository wrote down for one
scope. It is not a share of the cited specification and not a statement of
conformance, certification or safety approval. A register that omits a clause
reports 100 % without it. Normative rules and library policy are counted
separately for that reason.

A register is only as good as its list. The ones written from the specification
text, clause by clause for one role, are the inventories of
[#737](https://github.com/dborgards/CanKit.Pro/issues/737). `cia301.sdo.server` is the
first. A register that restates part of an existing suite says so in
[CanOpenRules.cs](https://github.com/dborgards/CanKit.Pro/blob/main/tests/CanKit.Pro.Tests/TestCases/CANopen/Conformance/CanOpenRules.cs).

The registers of CANopen FD (CiA 1301), `cia1301.*`, are in
[CanOpenFdRules.cs](https://github.com/dborgards/CanKit.Pro/blob/main/tests/CanKit.Pro.Tests/TestCases/CANopenFd/Conformance/CanOpenFdRules.cs).
They grow with the package, slice by slice
([#788](https://github.com/dborgards/CanKit.Pro/issues/788)).

## Read it locally

```sh
rm -rf artifacts/test-results/replay
dotnet test tests/CanKit.Pro.Tests -c Release -f net10.0 --filter FullyQualifiedName~Replay
python3 eng/spec-coverage.py artifacts/test-results/replay
```

Delete the folder first. Evidence from an earlier run stays there and is counted
again. The script fails on evidence it cannot attribute: an unknown scope or rule,
a version other than the register's, a duplicate identifier or two different
registers for one scope.

The [runner](https://github.com/dborgards/CanKit.Pro/blob/main/tests/CanKit.Pro.Tests/Infrastructure/Replay/Replay.cs),
the [log and catalog](https://github.com/dborgards/CanKit.Pro/blob/main/tests/CanKit.Pro.Tests/Infrastructure/Replay/ReplayLog.cs)
and the [report script](https://github.com/dborgards/CanKit.Pro/blob/main/eng/spec-coverage.py) hold the details.
