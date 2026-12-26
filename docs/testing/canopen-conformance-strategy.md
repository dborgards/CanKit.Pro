# CANopen conformance test strategy

This strategy defines how to build and maintain conformance evidence for
`CanKit.Pro.CANopen`, its profile packages, and devices tested with the diagnostic runner.
It is a plan, not a declaration that the current packages or runner pass CiA 312.
The [coverage plan](ds312-coverage-plan.md) records the source clauses, existing test
entry points, gaps and implementation order.
For network management and configuration, see [CiA 302 support by role](cia302-applicability.md).

## 1. Normative scope and version baseline

The three CiA 312 parts are **Draft Specification Proposals**, each version 1.0.0.

| Source | Supplied file | Scope |
| --- | --- | --- |
| CiA 312-1, 2008-04-11 | `312_1v01000005.pdf` | General definitions; dependency on the generic conformance and performance plans |
| CiA 312-2, 2008-04-11 | `312_2v01000005.pdf` | Additional tests for generic I/O, referencing CiA 401 v3.0 (October 2006) |
| CiA 312-4, 2009-01-16 | `312_4v01000005.pdf` | Contrast media injectors, referencing CiA 425-1 v2.0 and CiA 425-2 v2.0.2 |

CiA 312 is **not the generic CANopen protocol test plan**. Under CiA 312-1 §§4–8:

- EDS and device results require both the relevant CiA 310-1 tests and the profile
  additions. CiA 312-1 references CiA 310-1 v1.0.5 (April 2008).
- Performance additionally requires the CiA 313 dynamic tests and any profile additions.
- Interoperability additionally requires the applicable upper tests. A virtual bus or a
  successful exchange between two instances of the same stack does not establish this level.

The [coverage plan](ds312-coverage-plan.md#executable-pdo-mapping-cases) records the first
executable cases and how they use these additional editions.

| Source | Use and limits |
| --- | --- |
| CiA 310-1 v1.1.0 (2009-02-04) | Generic lower tests for the NMT slave role. The history mentions a format conversion but does not establish equivalence to the v1.0.5 cited by CiA 312. |
| CiA 301 v4.2.0 (2011-02-21) | Protocol and OD requirements for the local node. Compare each selected procedure against this edition because 310-1 §2 cites v4.2 dated December 2007. |
| CiA 401-1 v3.1.0 (2013-02-12) | Generic I/O device including pre-defined mappings. Track joystick obligations separately after the split into parts. |
| CiA 402-1, 402-2 and 402-3 v5.0.0 | Drive state transitions, generic and type-specific PDOs, tool and device integration. The CiA 402 tests are project tests. |
| CiA 406-B and 406-C v1.1.0, 406-J v1.3.0 | Project tests for encoder measurements, presets, EDS access, CC PDOs, passive SRDO interpretation and J1939 groups. |
| CiA 408 v2.2.0 (2024-09-12) | Fluid power device types and mapping parameters. Identify cases derived directly from this profile as project tests. |
| CiA 308 v1.0.1 (2006-01-24) | Technical report on reaction and cycle times (§5) and bus load scenarios (§6). CiA 312-1 §§2, 4 and 7 refer separately to CiA 313. Its availability and applicable procedures remain unresolved. |

The shipped CiA 401 package targets **CiA 401-1 v3.1.0**, while the supplied test plan targets
v3.0. Record each reused case as unchanged, adapted, superseded or unresolved after a
clause comparison. An adapted case needs both references and an explanation; it must not
silently become a literal CiA 312-2 v1.0.0 pass. Keep the two baselines distinguishable in
reports. An unresolved difference blocks the affected conformance claim, not unrelated tests.

The CiA 408 package targets v2.2.0. None of the supplied parts provides its conformance plan.
CiA 312-4 is useful for designing extensible state-machine and upper-tester support, but its
injector requirements must **not** be applied to a CiA 408 valve. CiA 425 is a future profile
extension, not a feature introduced by this strategy.

Use the specifications as references; do not commit the supplied PDFs or reproduce their
tables. Store original test descriptions and the minimal reviewed test data needed for
execution. Record ambiguities and edition differences instead of repairing a draft silently.

## 2. Test subjects and responsibility

Every run declares what it tests, including role, package/firmware version, configuration,
profile edition and logical device. A library does not establish the conformity of every
device that embeds it.

| Subject | Observation and responsibility |
| --- | --- |
| EDS/DCF under test (EUT) | Static syntax, object attributes and profile coherence; no bus or physical I/O claim |
| CanKit.Pro local node and application (DUT) | Independent stimuli through CAN; check server, producer, consumer and application behaviour |
| CanKit.Pro peer/master APIs | Scripted independent responder or known reference device; verify outgoing requests, received results and error handling |
| External device through the runner | Evidence about that device, with separate tool, transport and setup findings |
| Complete device/system | Physical I/O, electrical properties, real timing and interoperability on a controlled bench |

### EDS checking comes first

[eds-dcf-net #730](https://github.com/dborgards/eds-dcf-net/issues/730) owns static profile
selection, mandatory objects, attributes and cross-object coherence. The initial opt-in
passes for [401](https://github.com/dborgards/eds-dcf-net/pull/732) and
[408](https://github.com/dborgards/eds-dcf-net/pull/734) extend the CiA 306/CiA 301 file
checks. Record the enabled rules and edition with each checker result.

CanKit.Pro should consume that checker rather than grow another EDS parser or duplicate its
static profile rule tables. The integration contract is:

1. Pin the released checker version and rule set; record its options, enabled profile pass,
   profile edition, exit status, complete diagnostics and the input file's SHA-256.
2. Keep positive and deliberately invalid EDS/DCF fixtures. Validate the file before binding
   it to a node or starting device tests. An unsupported profile is an explicit coverage gap.
3. Preserve diagnostic severity, rule, object/sub-index and location in JSON/SARIF. Map the
   rule to the source case separately: a warning-level conformance violation still prevents
   the affected EDS case passing. A successful process exit is not proof of profile coverage.
4. Distinguish EDS defaults from DCF configured values and from live OD values. A configured
   device is not defective merely because it no longer has the factory mapping or defaults.
5. Test the CanKit.Pro boundary: parsing/binding, diagnostics, peer access restrictions and
   correspondence between the validated description and the actual OD/SDO/PDO behaviour.

Until the integration is verified, record profile-aware static checking as
planned or blocked, not passed. Independently executable device tests may still run, with
their missing EDS prerequisite visible; they cannot produce an aggregate EDS/device claim.
File correctness never proves that the device implements the file correctly, and the
checker issue explicitly excludes runtime/bus testing.

## 3. Test layers

| Layer | Technique | What it establishes |
| --- | --- | --- |
| Static EDS/DCF | Upstream checker, reviewed good/bad fixtures, independent expected diagnostics | File format and profile declarations |
| Deterministic unit/component | xUnit, controlled bus/time, literal normative vectors | Encodings, OD contracts, state transitions, aborts, option selection and result aggregation |
| Virtual-bus integration | Raw frame peer and local node, profile process model, actor/transmit barriers | Complete CANopen exchanges and local application effects |
| Independent interoperability | Reference implementation or device, reciprocal roles where applicable | Cross-implementation behaviour for the declared configurations |
| HIL/dynamic/upper | Physical I/O fixture or operator, calibrated capture, controlled load | Electrical behaviour, measured performance and end-to-end application response |

Existing seams include `CanOpenProfileRig`, `Cia401Rig`, `Cia408Rig`, `ManualTimeSource`,
`ControllableBus` and `CanOpenTransmitBarrier` in the test project. Reuse them where their
contracts fit. Use a raw scripted peer when the two sides otherwise share the behaviour
being checked. Expected values must come from reviewed normative vectors, not from
`Cia401Objects`, `Cia408Objects`, the DUT serializer, or an EDS generated by the DUT itself.

Advance virtual time explicitly. Before asserting silence, drain the actor and transmit work
using the rig's barriers; a sleep is not evidence that no PDO was sent. Wall-clock timeouts
are hang guards only. Physical timing results need the measurement clock, resolution,
uncertainty, bus load and acceptance bounds from the selected source. Host arrival-time
statistics alone cannot gate CiA performance conformity.

## 4. Case catalogue and applicability

Start with reviewed Markdown records and existing tests. Introduce a machine-readable
catalogue only when the first executable consumer needs it. Each leaf case must contain:

| Field | Required information |
| --- | --- |
| Identity | Stable project case ID, revision and parent family; never reuse an ID for another requirement |
| Trace | Specification/edition, clause/table/step, normative or informative status, existing SRS requirement where applicable |
| Subject | DUT/EUT role, profile and logical-device ordinal; single/multiple-device configuration |
| Selection | Mandatory/conditional/optional rule, feature predicate, evidence used to resolve it and prerequisite cases |
| Setup | Fixture/hash, OD addresses, NMT/application state, default/configured mode, tier and required bench capabilities |
| Procedure | Ordered stimulus, observation, independent expected result, units and any source-defined time bounds |
| Recovery | Snapshot, restoration/reset procedure and how successful cleanup is verified |
| Execution | Exact automated test/check identifier or manual procedure, runner version and evidence location |
| Status | Planned, implemented, verified or blocked; gap/issue and owner role; separate from a run verdict |

For example, `DS312-2-DEV-DI-MAP` is a project ID for §6.2.2/Table 21, not a CiA-assigned
identifier. Parameter instances identify the logical device and channel group. Coverage
counts leaf obligations and parameter instances, not one broad family row as one passed test.

Resolve applicability from the declared test contract, EDS/DCF and observed device identity.
Contradictions between these are findings, not permission to silently disable tests. Missing
mandatory or conditionally required objects fail the relevant case; genuinely absent optional
features can be not applicable only with a documented rule. Unknown capability, unavailable
equipment, unsupported tester functionality and a missing description are not evidence of
non-applicability. Freeze the selected case set before execution and report every member,
including those not attempted.

### Logical devices and configurations

Inspect `1000h` before selecting profile cases. Handle the `FFFFh` additional-information
marker and the logical-device type objects `67FFh` through `9FFFh`. For zero-based ordinal
`n = 0..7`, profile-object offsets are `n * 0800h` and PDO-parameter offsets are `n * 0040h`.
Select each logical device's own profile and capabilities; do not apply the first profile to
every slot. Correlate the file with the observed device chain; a timeout or inconsistent
description is not an absent optional device.

Exercise single devices, multiple identical profiles and mixed profiles, including the last
supported ordinal and malformed chains. Cover DI/DO/AI/AO alone and mixed, minimal and
boundary channel counts, absent optional features, default and configured mappings, and
manufacturer-specific mappings. Generic mapping assertions require the source's applicability
conditions; they must not overwrite an application's intentionally configured mapping.

## 5. Execution design and extension points

Keep case selection, transport/actions, observations and verdict evaluation separate.
These are responsibilities to introduce incrementally, not new public interfaces in this PR:

- The **case catalogue** defines sources, predicates, vectors and expected observations.
- The **scheduler** resolves prerequisites, freezes selection and enforces the existing
  read/write/commission tiers. It cannot turn a missing prerequisite into success.
- The **lower tester** issues CAN/SDO/NMT actions and captures raw frames and OD results.
- The **upper tester** provides typed application actions and observations, implemented by a
  process model, an external fixture or a manual operator. It returns explicit unavailable,
  failed or completed outcomes; an unimplemented action cannot default to success.
- The **evaluator/reporting** records observations, source verdict, attribution and cleanup
  independently of formatting. Profile-specific behaviour stays with its profile suite.

For a future CiA 425 suite, CiA 312-4 §§4.2–4.4 require upper-tester operations, declared
supported FSA transitions and handling of intermediate states. Version and hash the transition
input alongside the EDS. Check both allowed and undefined transitions, mode changes and
state-dependent access. Missing manual/fixture actions block dependent cases; they do not
remove mandatory transitions from the profile. Do not copy injector commands into the
generic runner or CiA 408 tests.

Add future profiles by supplying their source baseline, applicability rules, static checker
support, vectors, runtime cases and upper-tester adapter. Add optional protocol services
(e.g. DS302, LSS, SRDO) as separate versioned suites with their own sources; the supplied
CiA 312 parts do not establish coverage for them. A new suite must not change existing case
IDs, default selection or the meaning of historic results. Version incompatible report or
catalogue changes and preserve the original evidence.

## 6. Verdicts and evidence

Retain the runner's useful distinction between verdict and attribution. The future conformance
aggregation must be stricter than its current diagnostic exit code:

| Case verdict | Meaning |
| --- | --- |
| Pass | All applicable observations and required cleanup match the declared expectation |
| Fail | An observed requirement violation or failed required restoration |
| Inconclusive | Attempted, but the observation/setup cannot establish conformity |
| Not applicable | A resolved source predicate excludes this obligation, with evidence and reason |
| Not run | Selected but not attempted, including unsupported implementation, excluded tier/group, cancellation or blocked prerequisite |

This is a target report contract, not an enum change. The existing runner uses `Skipped` and
sometimes uses it for missing setup; importing such results requires reviewing the reason.
Map only proven non-applicability to "Not applicable"; preserve missing setup as a gap.
Store source-level early exits separately where an old test plan says PASS because a
particular check cannot be performed (e.g. CiA 312-2 Table 20, manufacturer-specific mapping).
That exit does not establish that the generic mapping was measured.

Keep `Device`, `Tool`, `Transport`, `Setup`, `Unknown` attribution, with the run's explicit
subject. When CanKit.Pro itself is the DUT, a device-role failure is a CanKit.Pro defect.
Do not treat every timeout as proof of a protocol violation: retain transmission evidence,
bus state and the observation that makes its cause attributable.

A run report contains:

- Commit/package/firmware and checker versions, standards baseline, fixture/EDS/DCF hashes,
  DUT identity (`1018h`), role, logical-device selection, options, adapter/driver, bit rate,
  clock and timestamp, seed if generated cases were used, and operator/fixture identity for HIL.
- The complete selected case set and applicability decisions; source-to-case-to-test links;
  actual versus expected values, frames (ID, flags, DLC, payload, direction and timestamp),
  abort codes, state transitions, manual observations and restoration results.
- Counts of passes, failures, inconclusive, not-applicable and not-run cases, with reasons and
  prerequisites. Retain raw traces and the JSON plus a readable summary as CI/release artifacts.

Report completeness and measured pass rate separately. The denominator for measured pass
rate is all applicable obligations, including unimplemented, blocked and not-run cases.
An unresolved applicability decision blocks a complete claim; no selected cases means no claim.
A profile EDS/device claim requires all applicable baseline and profile cases to pass.
Performance additionally requires the dynamic evidence; Interoperability additionally requires
the applicable upper evidence. No skip, unknown, waiver or rerun that hides an earlier failure
can promote the aggregate. Report partial evidence as partial. These are engineering results,
not an official CiA certificate or a functional-safety certification.

## 7. TDD, Clean Code and validation gates

Each implementation slice follows this order:

1. Select one source obligation, review its edition and applicability, and add its trace record.
2. Write a focused failing test with an independent oracle. Run it and record why it fails;
   a setup exception is not the expected red result.
3. Implement the smallest behaviour that satisfies the case, then refactor with the test green.
4. Exercise a targeted mutation (wrong type, missing object, offset, state transition or verdict)
   and confirm the test fails. Remove the mutation and rerun the affected tests.
5. Update the source mapping and evidence, then run the repository gates before the PR.

Use small named scenarios and typed data, explicit units and immutable case definitions.
Factor shared transport/setup only after repetition shows the need. Do not build a speculative
plugin framework, add reflection into adapter internals or derive expected results from the
implementation. Keep parser/profile checking upstream; keep application protocol behaviour in
the appropriate CanKit.Pro package. New product requirements belong in the SRS and its existing
traceability mechanism, not in an unrelated second requirement registry.

| Gate | Intended scope |
| --- | --- |
| Every implementation PR | Source/fixture validation, targeted tests and mutations, deterministic applicable cases, full repository build/test/format/pack and requirement traceability checks |
| Runner changes | Positive/negative fixture runs, selection and aggregation regressions, cancellation/restoration, plus virtual smoke execution; no physical device required in standard CI |
| Scheduled or release candidate | Broader configuration combinations, seeded fault sequences and independently implemented peers; retain failing seeds and traces |
| Explicit bench campaign | HIL, physical-layer, dynamic and application upper tests; record device/configuration and all source-defined measurement conditions |

The existing CI only builds the diagnostic runner. Automating smoke/aggregation gates is a
future implementation step; it is not already enforced by this document. Keep hardware jobs
outside the hardware-free PR gate. Release notes may claim only the scope evidenced for that
release; missing required bench evidence blocks that claim, even with green software CI.

See [Contributing](../contributing.md) for executable repository checks. Use the actual SDK pin
in `global.json` when running them.
