# DS312 coverage and implementation plan

Companion to the [CANopen conformance test strategy](canopen-conformance-strategy.md).
This is an initial source inventory and backlog, inspected against repository commit
`fe8d800243ad9664f4e04c597f7aaa6db92d6700`. Existing tests below are **candidate evidence**:
their presence has not established complete coverage of the supplied test plans. Family rows
must be expanded into leaf cases before calculating coverage or claiming a pass.

## Baseline and ownership

| Suite | Source / obligation | Existing entry point | Gap and responsible area |
| --- | --- | --- | --- |
| General dependency | CiA 312-1 §§4–6: generic plus profile EDS/device tests | CANopen protocol tests and diagnostic runner | CanKit.Pro: obtain/inventory CiA 310-1 v1.0.5 and reconcile with the implemented CiA 301 edition |
| Static EDS/DCF | CiA 312-1 §5; 312-2 §5; 312-4 §6 | EdsDcfNet loading and profile fixtures | eds-dcf-net: [#730](https://github.com/dborgards/eds-dcf-net/issues/730) for static profile rules; CanKit.Pro: checker result/fixture integration and file-to-device comparison |
| Performance | CiA 312-1 §7; 312-2 §7 | Virtual clocks and runner period statistics | Bench/test owner: obtain applicable CiA 313 parts, define calibrated measurement and bus-load campaign; host statistics are not conformance evidence |
| Upper/interoperability | CiA 312-1 §8; 312-2 §8 and informative Annex B; 312-4 §8 | Profile process models and end-to-end tests | Application/bench owner: define device-specific upper procedures and independent peers; no blanket interoperability claim |
| CiA 408 | Package baseline CiA 408 v2.2.0; SRS FR-CO-080 | `Cia408ObjectsTests`, `Cia408StateMachineTests`, `Cia408Device*Tests`, `Cia408PeerTests`, `Cia408EndToEndTests` | Profile owner: obtain applicable test plan or derive explicitly project-defined cases from CiA 408; 312-4 is not its test plan |

The static upstream work is planned, not a fulfilled dependency. Its issue currently proposes
CiA 401 first and later CiA 408/402, excludes bus/runtime tests, and leaves activation/severity
choices open. Do not assume proposed `PRF001`–`PRF004` identifiers or CLI switches are stable.
Upstream defaults such as warning severity must not silently weaken a conformance gate.

## CiA 312-2: generic I/O

All rows below use **v1.0.0** of the supplied plan. Review the CiA 401 v3.0 versus CiA 401-1
v3.1.0 difference before treating existing tests (SRS FR-CO-079) as equivalent. Project IDs
are family IDs, not official CiA identifiers. The EDS rows belong in #730; runtime checking
of the same objects remains in CanKit.Pro.

| Project case/family | Source | Planned obligations and selection | Candidate tests / remaining work |
| --- | --- | --- | --- |
| DS312-2-LOGICAL | §4.2, Table 1 | Resolve `1000h` and logical device types; select every 401 instance; apply profile/PDO offsets | `CanOpenDeviceTypeTests`, `CanOpenLogicalDevicesTests`, `Cia401ConfigurationTests`; trace all source steps, mixed profiles and last-slot coverage; FR-CO-063 |
| DS312-2-EDS-DI | §5.2.1, Tables 2–4 | DI object ranges, conditional/optional entries and declared attributes | Upstream #730; `Cia401ObjectsTests` and `Cia401DeviceDescriptionTests` are integration candidates, not an independent EDS conformance checker |
| DS312-2-EDS-DO | §5.2.2, Tables 5–7 | DO ranges, presence and attributes under the selected function set | Same upstream/static and CanKit.Pro/binding split; positive and single-defect fixtures |
| DS312-2-EDS-AI | §5.2.3, Tables 8–10 | AI ranges, data types, sub-index structure, limits/defaults and mapping flags as specified | Upstream #730 plus fixture-to-OD comparison; include absent optional entries and conditional requirements |
| DS312-2-EDS-AO | §5.2.4, Tables 11–13 | AO ranges and attributes with independent expected values | Upstream #730 plus fixture-to-OD comparison; distinguish file defaults and DCF configured values |
| DS312-2-EDS-COMM | §5.2.5, Tables 14–19 | `1029h`, RPDO/TPDO communication and mapping descriptions; evaluate each applicable subcase | Upstream #730 for static rules; `CanOpenErrorBehaviorTests`, `Cia401ConfigurationTests`, `Cia401DeviceDescriptionTests` for runtime/binding candidates |
| DS312-2-DEV-TYPE | §6.2.1, Table 20 | Profile 401, at least one I/O function, capability/object consistency and manufacturer-specific mapping branch | `Cia401ConfigurationTests`, `Cia401DeviceDescriptionTests`; prove wrong profile, wrong bits and missing required objects are detected |
| DS312-2-DEV-DI-MAP | §6.2.2, Table 21 | Declared digital inputs and generic TPDO mapping of applicable `6000h` entries | `Cia401ConfigurationTests`, `Cia401EndToEndTests`; leaf cases for boundary channel groups and every applicable logical device |
| DS312-2-DEV-DO-MAP | §6.2.3, Table 22 | Declared digital outputs and generic RPDO mapping of applicable `6200h` entries | Same candidates; corrupt a mapping entry and observe a failure independently of the catalogue |
| DS312-2-DEV-AI-MAP | §6.2.4, Table 23 | Declared analogue inputs, `6401h`, applicable TPDO2–4 and the table's conditional exits | Same candidates; cover groups 1–4, 5–8, 9–12 and optional PDO presence without inventing requirements |
| DS312-2-DEV-AO-MAP | §6.2.5, Table 24 | Declared analogue outputs, `6411h`, applicable RPDO2–4 and conditional exits | Same candidates; exercise valid and inconsistent object/mapping combinations |
| DS312-2-DEV-JOYSTICK | §6.2.6, Table 25 | Joystick indicator and required combinations of function/reserved bits | Applicability and exact runtime test mapping still open; do not infer support merely from generic I/O tests |
| DS312-2-DYNAMIC | §7 | No additional profile-specific dynamic tests; CiA 313 still required; report reference SDO/PDO timeout values with and without bus load as recommended | Bench campaign pending; deterministic timer tests do not satisfy physical performance requirements |
| DS312-2-UPPER | §8; Annex B, especially B.2.1–B.2.6 (informative) | Application-specific digital/analogue I/O, polarity, filters/interrupts, error handling and physical effects | `Cia401DeviceDigital*Tests`, `Cia401DeviceAnalog*Tests`, `Cia401ProcessTests`, `Cia401DeviceResetTests`; trace candidates to selected procedures, then add real fixture/manual evidence |

For EDS tables, distinguish mandatory (`M`), optional (`O`) and conditional (`C`) entries;
expand the source's index/sub-index patterns rather than comparing only explicitly named
objects. Respect alternative permitted values, unspecified/default-free fields and
manufacturer-specific attributes. Apply only the attributes the selected test step requires:
§5.1 explicitly limits access-type testing. Stronger product or newer-profile checks must be
labelled with their own source, not attributed to this older plan.

Source ambiguities require review. For example, Table 1's repeated references to chapters 5
and 5.2.3 must be reconciled with §4.2's instruction to run chapters 5–8 per applicable logical
device. Record the interpretation and its affected cases; do not silently omit device tests.

### First executable vertical slice

Use `DS312-2-DEV-DI-MAP` after resolving the relevant version differences:

1. Select a single CiA 401 logical device with 16 DI, generic default mapping and a validated
   EDS. Set the required pre-operational state; save the initial configuration for an external DUT.
2. Read the device type, implemented `6000h` entries and `1A00h` mapping through an independent
   peer. Check the DI indicator and that the applicable groups map to the declared entries
   with the required widths. Record the raw replies and the exact source step.
3. Repeat with a deliberately incorrect mapping and with a missing required object. Each
   must fail the intended assertion, not a prerequisite or parser error.
4. Add a second logical device and verify that both the OD index and PDO-record offset are
   applied independently. Keep the expected addresses as reviewed literal vectors.
5. Separately test application-to-TPDO payloads and physical terminal behaviour. These extend
   product/upper evidence; Table 21 alone does not establish them.

## CiA 312-4: extension design, not present CiA 425 coverage

These families reserve the obligations for a future injector profile. No current CiA 401/408
test is evidence of their completion. Activate them only for a declared CiA 425 test subject;
if that subject is selected before support exists, report not-run/blocked instead of removing
the cases. The source edition is v1.0.0 throughout.

| Family | Source | Extension requirements |
| --- | --- | --- |
| DS312-4-HARNESS | §§4.1–4.4 | Lower/upper tester separation, run metadata, operator or automated actions, supported-transition input and intermediate-state handling |
| DS312-4-PHYSICAL | §§5.2.1.1–5.2.1.2, 5.2.2.1 | Connector implementation/pinout and supported bit rates; physical fixture/manual evidence, not library unit tests |
| DS312-4-LOGICAL | §5.3.1.1 | Logical devices and selection of the CiA 425 instance; reuse addressing mechanics, keep profile predicates independent |
| DS312-4-EDS | §§6.2.1–6.2.4, especially 6.2.2.1 and 6.2.4.1–6.2.4.3 | Profile and communication attributes, PDO description ranges and mapped-object presence; future upstream checker extension, beyond #730's initial 401 scope |
| DS312-4-TYPE | §7.2.1.1 | Runtime device-type consistency for the selected injector |
| DS312-4-COHERENCE | §§7.2.2.1–7.2.2.13 | Compliance class, mode, piston count/ratios, volume/pressure/flow limits and units, language, supported functions and global attributes |
| DS312-4-FSA | §§7.2.3.1–7.2.3.9 | Monitor/tracking/control, global-attribute interaction, undefined transitions, operating methods and state-dependent configurability; explicit upper-tester actions |
| DS312-4-COMM | §§7.2.4.1–7.2.4.3 | Runtime PDO description, COB-IDs and behaviour in the relevant modes/states |
| DS312-4-EMCY | §§7.2.5.1–7.2.5.2 | Induced errors, observable emergency behaviour and correct error codes; passive silence is not a pass |
| DS312-4-UPPER | §8; Appendix A (informative cross-reference) | §8.2 specifies no additional upper tests. Preserve the general prerequisites; absence of additions does not establish interoperability. Use Appendix A to cross-check trace completeness |

The supplied part has no separate dynamic-test chapter. Carry the CiA 312-1/CiA 313
dependency forward rather than inventing injector performance thresholds. Likewise reconcile
§8.1's reference to a generic upper test with CiA 312-1 §8 when defining a claim; do not infer
an unspecified executable procedure.

## Implementation order and exit criteria

| Phase | Deliverable | Exit criterion |
| --- | --- | --- |
| 0 — Baseline | This strategy, source inventory, explicit boundaries | Review scope, source editions, upstream ownership and no unsubstantiated coverage claims |
| 1 — Static EDS | eds-dcf-net #730, then pinned checker integration and good/bad profile fixtures | Supported profile pass demonstrably detects intended defects; metadata/diagnostics retained; unimplemented profiles explicit; upstream red/green/mutation evidence |
| 2 — Traceable 401 slice | Version-delta decisions, one runtime mapping family and case/result contract | Independent positive/negative runtime cases, logical-device isolation, restoration and blocked-prerequisite reporting; no aggregate claim while baseline cases remain open |
| 3 — Complete selected lower scope | CiA 310-1 inventory plus applicable 312-2 leaf cases | Every applicable source step maps to an executed test/evidence; no unresolved edition, applicability or implementation gaps for the claimed scope |
| 4 — Dynamic and upper | CiA 313 plan, calibrated bench and application procedures | Required physical/performance and independent interoperability evidence for the exact DUT configuration; informative Annex B clearly distinguished from normative requirements |
| 5 — Extensions | CiA 408 and future profiles/services as separate suites | Own baseline, static rules, runtime/upper cases, role selection and regression against existing suites; no inherited pass from another profile |

The first implementation should also test the tester: empty selection, missing prerequisite,
optional absence versus mandatory absence, unsupported profile, a warning-level static
violation, timeout/transport failure, cancellation, failed restoration and a simulated run
must never produce a misleading complete conformance result. Evolve the existing runner
instead of creating a parallel reporting system; preserve its diagnostic mode and explicitly
version any new conformance aggregation.

Relevant existing requirements are [SRS](../requirements/SRS-CanKit.Pro.md) FR-CO-025–028
(description integration), FR-CO-063 (device type/logical devices), FR-CO-078 (application
seam), FR-CO-079 (CiA 401) and FR-CO-080 (CiA 408). Their tests remain the product regression
suite; new conformance trace records add source/edition/step precision without inventing
new product obligations. Later behavioural additions update the SRS in their own implementation PR.
