# DS312 coverage and implementation plan

Companion to the [CANopen conformance test strategy](canopen-conformance-strategy.md).
The inventory distinguishes [executable PDO mapping cases](#executable-pdo-mapping-cases)
from candidate tests and open work. Track each selected device and configuration separately.
No family row establishes complete coverage of a test plan.

## Baseline and ownership

| Suite | Source / obligation | Existing entry point | Gap and responsible area |
| --- | --- | --- | --- |
| General dependency | CiA 312-1 §§4–6 | CiA 310-1 v1.1.0 Table 24 subset below | Inventory remaining steps and reconcile v1.0.5 with v1.1.0 and the applicable CiA 301 edition |
| Static EDS/DCF | CiA 312-1 §5; 312-2 §5; 312-4 §6 | EdsDcfNet loading and profile fixtures | eds-dcf-net: [#730](https://github.com/dborgards/eds-dcf-net/issues/730) for static profile rules; CanKit.Pro: checker result/fixture integration and file-to-device comparison |
| Performance | CiA 312-1 §7 and 312-2 §7 | CiA 308 v1.0.1 §§5–6 for measurement definitions and load scenarios | Resolve the CiA 313 reference before claiming Performance. Bench calibration and bus load measurements remain open. |
| Upper/interoperability | CiA 312-1 §8; 312-2 §8 and informative Annex B; 312-4 §8 | Profile process models and end-to-end tests | Application/bench owner: define device-specific upper procedures and independent peers; no blanket interoperability claim |
| CiA 402 | CiA 402-1, 402-2 and 402-3 v5.0.0 and FR-CO-084 | Drive commands, status, PDO sets, mixed CiA 402/408 devices, EDS and SDO round trips | Project tests only. |
| CiA 406 | CiA 406-B/-C v1.1.0 and FR-CO-085 | Encoder simulation, signedness, scaling and presets, EDS and PDO tests, passive Safety mapping | Project tests only. Hardware interoperability and Safety certification are outside this suite. |
| CiA 408 | CiA 408 v2.2.0 and FR-CO-080 | Mixed modules and the pQ valve below plus the existing `Cia408` profile tests | An applicable conformance plan is still needed. CiA 312-4 covers CiA 425. |

The initial upstream 401 and 408 checks have landed in eds-dcf-net. The tests below use the
generic validation available in the repository's pinned library. A pinned profile-aware
checker and a complete EDS verdict remain open. Preserve warning-level findings when
integrating the upstream profile pass.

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

### Executable PDO mapping cases

Run the cases from the repository root with the pinned SDK. The normal CI suite includes
them. The filter below isolates the virtual nodes for local review.

```sh
dotnet test tests/CanKit.Pro.Tests -c Release -f net10.0 \
  --filter FullyQualifiedName~CANopen.Conformance \
  --logger trx --results-directory artifacts/test-results
```

Revision 1 covers CanKit.Pro in the device role on a fresh virtual bus, node `11h`.
The tests choose the factory configuration before probing it. A raw CAN master uploads
the expected type, highest sub-indices, mapping counts, active mapping words and their
targets in Pre-operational. The expected words are literals independent of the product
catalogue and the input file. A missing reply fails the test harness without establishing
the cause. A device abort and a value mismatch give distinct results at the failing
index and sub-index. The TRX test output includes the probe's raw SDO uploads.
To reproduce a CI observation, use the tested commit for the fixture and SDK versions.
In the `test-results-<os>` artifact, select the TRX for the framework and match the
fully qualified method and theory arguments. Each row below has a project ID for this
revision. The arguments distinguish individual executions. For the three positive EDS
fixtures, `CanOpenFixtures.ValidatedEds` requires generic validation including reader
and model diagnostics to pass before binding the same text.

| Case ID, family and steps | Executable case or method | Scope of the observation |
| --- | --- | --- |
| MAP-01 · DS312-2-DEV-TYPE and DI/DO-MAP, Tables 20–22 | `Cia401DefaultMappingTests.Digital_Eds_Exposes_Both_Groups_In_Each_Direction` | `cia401-digital.eds` with 16 DI and 16 DO. Check both group counts and every entry of TPDO1 and RPDO1. |
| MAP-02 · DS312-2-DEV-TYPE and all four mappings, Tables 20–24 | `Mixed_Eds_Exposes_All_Four_Advertised_Blocks` | `cia401.eds` adds two analog channels per direction. Check both additional counts and every entry of TPDO2 and RPDO2. |
| MAP-03 · DS312-2-DEV-DI-MAP, Table 21 | `One_Digital_Channel_Still_Occupies_A_Whole_Byte` | One DI maps to one eight-bit entry. |
| MAP-04 · DS312-2-DEV-DI/DO/AI/AO-MAP, Tables 21–24 | `Default_Pdos_Stop_At_Eight_Bytes_And_Twelve_Analog_Channels` | 64 and 65 digital channels, 12 and 13 analog channels in each direction. The OD grows while the default PDOs retain their limits. |
| MAP-05 · DS312-2-DEV-AI-MAP and AO-MAP, Tables 23–24 | `An_Analog_Pdo_Carries_Only_Its_Implemented_Channels` | Partial groups at 5 AI and 9 AO. Verify PDOs 2–4 where the fixture declares channels. |
| MAP-06 · DS312-2-LOGICAL, Table 1 and CiA 301 §§7.2.2.1, 7.4.1, 7.5.2.1 | `Eight_Devices_Expose_Independent_Profile_And_Pdo_Ranges` | Check the marker, type of each known slot and independent profile/PDO offsets across eight I/O devices. |
| MAP-07 · DS312-2-LOGICAL and project cases for CiA 408 v2.2.0 §§8.4.2, 8.5.2 and 8.6.2 | `A_Fluid_Power_Device_And_An_Io_Device_Keep_Their_Own_Word_Widths` | Compare the first control/status mappings of a 16-bit spool valve and a 32-bit velocity drive with the second device's two digital output groups. |
| MAP-08 · CiA 310-1 v1.1.0 §6.2.1.2.2 Table 24, writable mappings | `Reordering_Requires_Both_Disable_Steps_And_Changes_The_Wire_Order` | Verify each disable step, reverse two entries, observe the changed TPDO/RPDO payload order, restore the original pair and COB-ID and verify both via SDO. |
| MAP-09 · Table 24, length | `A_Ninth_Valid_Byte_Cannot_Be_Enabled_In_A_Classic_Pdo` | Write a valid ninth entry with the PDO disabled. Activating 72 bits must abort and leave the count at zero. |
| MAP-10 · Table 24, mapping restrictions | `Invalid_Target_Is_Refused_Without_Overwriting_The_Entry` | Reject a read-only RPDO target, a non-mappable device type and a width mismatch. Check the original entry and inactive count. |
| MAP-11 · Project case for CiA 408 v2.2.0 Tables 15, 21, 34 and 40 | `Pq_Valve_Eds_Exposes_Control_Status_And_Both_Process_Values` | `cia408-pq-valve.eds` selects control mode 5. Check mappings 1 and 4 for both directions. The choice of PDOs 1 and 2 belongs to this fixture. |

The negative controls in `Cia401DefaultMappingTests` inject an inconsistent device type,
a shorter active mapping, a different mappable target, an absent advertised function
and a dangling target. They require the precise discrepancy, including the remote abort
code for absent objects and sub-indices. For MAP-11,
`Swapping_The_Two_Process_Values_Reports_The_First_Wrong_Entry` exchanges two 16-bit
values in the file and must identify `1601h:02h` or `1A01h:02h` depending on direction.
Only the test setup injects faults. Writable
tests use disposable nodes, and the reordering case restores the mapping in a `finally`
block. There is no store command or hardware access.

**Edition decisions and limits.** These cases adapt the 312-2 device steps to the
shipped 401-1 v3.1.0. Table 2 fixes the capability bits. Tables 8, 12, 16, 20, 24, 28,
32 and 36 supply the default order and widths, a stronger check than membership alone.
CiA 301 v4.2.0 §§7.5.2.36 and 7.5.2.38 define the mapping word and write sequence.
Configured layouts can legitimately differ. Manufacturer-specific mappings, discovery
of unknown populations and the optional analog early exits remain outside these vectors.
The 310-1 cases use disposable nodes with writable communication parameters. A full
Table 24 claim still needs its EDS prerequisite and remaining branches. The I/O payload
observations extend the product regression suite (FR-CO-005, FR-CO-063 and FR-CO-079).
Physical I/O, performance, interoperability and aggregate device verdicts remain open.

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
