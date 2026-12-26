# CiA 302 support by role

[Issue #713](https://github.com/dborgards/CanKit.Pro/issues/713) under
[epic #696](https://github.com/dborgards/CanKit.Pro/issues/696) · Review baseline
[275ec463](https://github.com/dborgards/CanKit.Pro/tree/275ec463731890b9e2cdc5cdc247b3b50fdafd3f)

CanKit.Pro can elect an NMT master, boot assigned devices and apply a configuration.
An SDO client can also access a separate configuration manager. **Do not rely on
`1F81h` bits 5 and 6 for software checks.** This revision accepts those settings
and can start the device without checking its software.

## Reading the inventory

The reference editions are CiA 302-1 through -6 v4.1.0 and CiA 302-7 through -9
v1.0.0. References below are local to the indicated part unless qualified. The
[requirements](../requirements/SRS-CanKit.Pro-en.md) use the prefix `FR-CO-` for
all three-digit identifiers below. The [node API][api], [options][options],
[extensions][ext] and [managed object dictionary][od] define the public entry
points and feature switches. Review notes describe their respective revisions.
Later requirements and tests take precedence over older lists of remaining work.

| Status | Meaning at this revision |
| --- | --- |
| Implemented | The named behaviour has an implementation and executable evidence. The claim ends at the stated boundary. |
| Opt-in | Implemented when the named switch, device description or configuration selects it. A switch being optional in the library says nothing about whether a clause is mandatory for a role. |
| Unverified | Evidence is insufficient to claim this role, combination or clause in full. |
| Unsupported | No dedicated behaviour was found in the stack, generator or profile packages. An application can still move raw bytes through permitted SDOs. |
| Excluded | A deliberate product or review boundary. Its omission adds no passing test. |

## Part 1 · role selection

| Clauses | Role and status | Evidence and limits |
| --- | --- | --- |
| §§4.1.1–4.1.5 | **Unverified** as a complete CANopen manager | The combined role requires NMT master functionality together with SDO management or configuration management on the same device. The [master scope][scope] selects flying master and slave boot (031–032). Local configuration during boot is a subset. Acting as a client of another manager proves neither local management role. |
| §§4.1.6–4.1.8 | **Implemented** SYNC producer and LSS master. **Excluded** TIME producer | `SendSyncAsync` (010, [integration tests][integration]) and `CanOpenLss.OpenMaster` / `LssCommissioning` (047, 049, [LSS tests][lss]) are separate services. TIME at `1012h` is data only per the [device review][device]. |
| §4.2 | **Implemented** full node-ID range for the managed boot arrays. **Unverified** across arbitrary partial device descriptions | [OD creation][od] allocates IDs 1–127 for assignment and identity, also for the enabled version and restore arrays. [Request tests][master] cover the separate write-only all-nodes slot on `1F82h`. No dedicated cross-array requirement was found for sparse descriptions. |
| §§4.3–4.4 | **Unsupported** redundant interfaces and multi-level operation | See parts 6 and 7. A standby master still operates on one network. |

## Part 2 · startup and supervision

| Clauses and objects | Role, feature and status | Requirements and evidence |
| --- | --- | --- |
| §§3.1–3.2, 6.2 · `1F80h` | **Implemented** manual NMT commands via `SendNmtCommandAsync`. **Unverified** as an autonomous fixed master | 007, 031–032, [integration][integration] and [master tests][master]. Bit 0 alone permits master detection replies. The [automatic election path][election] requires both bits 0 and 5. No distinct fixed-master startup sequence was found. |
| §§3.7, 5.2–5.5, 6.13 · `1F90h` | **Implemented** candidate, active and standby roles via `StartFlyingMaster` / `StopFlyingMaster` | 031, [election review][reset], [election replay][r708]. Claim, tie-break, yield, reset and warm takeover are covered. For §5.5.3 the cyclic force service on 076h requires `EnablePeriodicFlyingMasterForce`, a nonzero cycle and a bus without local echo. The compatibility default uses 072h. |
| §§5.1, 6.2, 6.14 · `1F80h`, `1F91h` | **Implemented** master detection responder. **Opt-in** self-starting slave | 031, [master][master] and [self-start tests][self]. `EnableSelfStartingNodes` enables the startup values 2 (probe, then possible broadcast) and 8 (local start). |
| §§3.1, 3.3, 6.2–6.4, 6.11 · `1F80h–1F82h`, `1F89h` | **Implemented** active-master assignment, startup resets, state tracking, mandatory deadline and Start policy | 032, [startup review][startup], [reset tests][startupTests], [request tests][master]. The tool profile initially suppresses self and slave start. `1F82h:80h` addresses all nodes. Requester-excluding command variants are **unsupported**. Software bits are discussed below. |
| §§3.4, 6.6–6.10 · `1F84h–1F88h` | **Implemented** nonzero identity checks against `1000h` and `1018h:01–04`. **Opt-in** unconditional device-type upload or proactive probing | 064–066, [reachability][reach], [active boot][active], [identity replay][r709]. Use `RequireBootDeviceTypeUpload` or a positive `ActiveSlaveBootRetryInterval`. Default boot waits for an announcement. |
| §§3.4, 3.6 · `1F81h` bit 4 | **Opt-in** state check before configuration | 073, [keep-alive review][keep], [supervision replay][r710]. `EnableBootKeepAlive` uses current heartbeat or a guarding probe. An initially Operational peer can skip configuration and Start. The initial reset exclusion is separate. |
| §§3.5, 6.12 · `1F8Ah` | **Opt-in** configuration comparison and update | 067, 069, [configuration review][config] and [boot replay][r712]. See part 3 for the local plan, version inputs and restore selection. |
| §3.8 | **Implemented** structured outcomes. **Unverified** complete status correspondence | 032, 064–073, [result types][results], [identity][r709] and [boot][r712]. `GetSlaveBootResults` exposes stage, object and failure details. `StartRequested` records queue admission. There is no complete A–O mapping, particularly for program-management failures. |
| §4.1 · `1016h`, `1F81h` | **Opt-in** startup supervision | 070, [error-control review][control], [supervision replay][r710]. `EnableBootErrorControl` prefers a fresh heartbeat over guard time and retries. The options for 071–073 also enable this stage. |
| §§4.2–4.3 · `1F80h`, `1F81h`, `1F89h` | **Opt-in** runtime loss and unexpected boot-up, independently | 071–072, [loss review][loss], [boot-up review][bootup], [supervision replay][r710]. `EnableNmtErrorHandler` selects individual recovery or network halt. `EnableNmtBootupHandler` restarts peer checks while preserving reset handshakes. |
| §6.1 · `102Ah` | **Opt-in** NMT spacing and ordering | 074, [inhibit tests][inhibit]. `EnableNmtInhibit` exposes the interval in 100 µs units. Default object availability conflicts with the mandatory classification in this edition. |
| §6.5 · `1F83h` | **Unsupported** guarding request and status object | 009 and 070 cover [local guarding][guard] and automatic boot monitoring. Neither exposes the optional remote control array. |

## Part 3 · configuration and program management

| Clauses and objects | Role and status | Requirements and evidence |
| --- | --- | --- |
| §§3.1–3.2, 3.4–3.5 · `1F20h–1F21h`, `1F23h–1F24h` | **Unsupported** manager file storage and format selection | 025 and [description tests][description] concern loading EDS/DCF files. No protocol service for remote file management was found. |
| §3.3 · concise DCF records | **Implemented** direct writes to the destination | 068, [download review][direct], [DCF replay][r711]. `DownloadConciseDcfAsync` validates the list before sending, preserves order and repeats, and stops on the first failure. A zero count sends nothing. |
| §§3.3, 3.6 · `1F22h`, `1F25h` | **Implemented** client of a remote configuration manager | 075–077, [DCF replay][r711], [request tests][request]. `StoreConciseDcfAsync` stores the complete stream, including a zero count. `ReadStoredConciseDcfAsync` requires a readable slot. `RequestConfigurationAsync` addresses 1–127 and `RequestAllConfigurationsAsync` uses sub-index 80h. An acknowledgement proves delivery of the request. |
| §§3.3, 3.6 · same objects | **Unsupported** local manager server | No managed store, self-configuration or dispatcher for incoming requests was found. The DCF tests create ordinary OD entries on a peer. They do not execute a remote configuration job. |
| §§3.7–3.8 · `1F26h–1F27h` | **Opt-in** active master using its own plan | 067, 069, [version review][config], [update review][update], [boot replay][r712]. `RequireBootConfigurationMatch` compares nonzero expectations with `1020h:01–02`. A zero or mismatch calls for configuration. `EnableBootConfigurationDownload` uses `SetSlaveBootConfiguration`. Assignment bit 7 and a nonzero `1F8Ah` entry select restore through `1011h`. |
| §§4.1–4.4 · `1F50h`, `1F51h`, `1F56h`, `1F57h` | **Unsupported** device bootloader, program control, software identity and flash status | **Excluded** from the [configuration update scope][update]. No program lifecycle SRS or executable sequence was found. SDO block transport (004) alone establishes no program state. |
| §§4.3, 4.5 · `1F55h`, `1F58h` | **Unsupported** manager software comparison, image selection and update | Part 2 §3.4 selects this branch using `1F81h`. Identity revision (`1018h:03`) and configuration date/time (`1020h`) cannot substitute for program identity. See the wire observation below. |

## Parts 4–9 · separate capabilities

For each row, the source review found no corresponding service requirement, dedicated
implementation or executable role test. Adjacent features identify the boundary of the
search. No pass or failure is assigned to these parts.

| Part and clauses | Role and object scope | Assessment |
| --- | --- | --- |
| 4 §§3–4 | Device or tool assigning network variables, segment offsets, direction and capacity, process image type `0027h` and `1F70h` | **Unsupported**. The [generator][generator] reports dynamic channel declarations without expanding them. [PDO remapping][mapping] (005) changes existing mappings. |
| 5 §§4.1–4.3, 5.1–5.9 | SDO requesting device and SDO manager, registration, connection allocation and release, `1F00h–1F06h`, `1F10h–1F11h` | **Unsupported** on both sides. [Peer access checks][peer] (029) and the transfer modes (002–004) operate on existing channels. A local per-peer lock cannot allocate a network connection. |
| 6 §§3–5 | Dual-interface device and master, `1F60h`, active interface indication, channel errors and handover for PDO, EMCY, TIME, SYNC, SDO and NMT | **Unsupported**. Election on a single bus (031) establishes no interface selection, duplicate suppression or failover between buses. |
| 7 §§4–7 | Router, remote SDO and emergency endpoints, PDO bridge, `1029h`, `1F2Ah–1F2Fh`, `1F30h–1F4Fh`, remote images `B000h–BEFFh` | **Unsupported**. Neither hierarchical nor peer routing, network-ID selection, remote filtering or forwarding was found. Observing a foreign PDO (030) stays local. |
| 8 §§5–6 | Project tool and programmable device, PLC configuration type `0028h`, project and configuration `1EF0h–1EF1h`, resources `1EF2h–1EF5h`, tasks `1EF6h–1EFCh` | **Unsupported**. Loading individual description entries does not implement project, resource and task relationships. |
| 9 §§5–7 | Controller and energy-aware device, mode support, selection, confirmation and display `1180h–1183h`, consumption `1184h–1186h` | **Unsupported**. No sleep, transition, confirmation or mode-error handling was found. NMT Stop (007) is a separate service. |

## Findings and follow-up order

### P1 · Reject unsupported software settings

[Bug #722](https://github.com/dborgards/CanKit.Pro/issues/722) tracks this defect.
Part 2 §6.3 requires an abort on attempts to change unsupported functionality.
The [assignment validator][boot] accepts changes to bits 5 and 6. The boot path has
no corresponding program check. This leaves an acknowledged setting with no effect.

A disposable virtual-bus probe used the unchanged library at the review baseline.
Configure flying master 10h with priority zero. Set `1F81h:05 = 00000005h`
before election and use default boot options. Drain the election and initial resets.
Perform the following exchange in order. All identifiers and data bytes are hexadecimal.

| Step | Input | Observed reply or command |
| --- | --- | --- |
| Enable software verification for node 5 | `610 23 81 1F 05 25 00 00 00` | `590 60 81 1F 05 00 00 00 00` |
| Read assignment back | `610 40 81 1F 05 00 00 00 00` | `590 43 81 1F 05 25 00 00 00` |
| Announce node 5 as Pre-operational | `705 7F` | `000 01 05` without any intervening SDO request to node 5 |

Fresh runs with low bytes `45` and `65` also succeeded and read back unchanged.
The control value `05` produced the same Start. Add an explicit requirement alongside
032. Test the supported control, each changed bit and both together. Require abort
`08000000h` or `06090030h`, preservation of the old assignment and no restart caused
by the rejected write. Define how incompatible EDS/DCF defaults are reported separately.
Implementing a firmware update mechanism is a different decision.

### P1 · Resolve the master profile and defaults

- **Part 2 §6.1.** On the same master, uploading `102Ah:00` returned `06020000h`.
  Distinguish the absent object from a present zero interval. Decide whether to expose
  it by default for this role and align 074, the OD, loaded descriptions and reset tests.
- **Part 2 §5.5.3.** Decide whether a claimed flying-master profile selects cyclic
  force by default. Keep the compatibility mode explicit in 031. Test two active
  masters with unequal cycles and document the adapter echo precondition.

### P2 · Close role and verification gaps

- Define whether fixed-master startup, requester-aware `1F82h` commands and `1F83h`
  are product requirements. The probe returned `06020000h` for `1F83h:05` with
  default options. The optional object needs its own acceptance criteria if selected.
- Check sparse arrays across enabled features, and map each applicable §3.8 outcome
  to a public observation. Specify which disabled and unsupported flags must be
  rejected under part 2 §§6.2–6.3.
- Decide separately on a local configuration manager and on the two program roles.
  Start a manager suite with absent slots, own-node handling, access rights and the
  distinction between accepting a request and finishing the job.

### P3 · Select additional roles explicitly

Prioritize part 5 if clients must obtain network-wide SDO channels, and part 4 for
devices using dynamic variables. Select parts 6 and 7 only with a defined topology
and failure model. Scope parts 8 and 9 against a named device capability. Each new
role needs an edition, requirements and a separate test register before counting it.

## Evidence boundary

The five linked replay registers cover selected behaviours. At the baseline the
following command executed **234 cases** after a Release build. The breakdown is
[election][r708] 22, [identity][r709] 82, [supervision][r710] 15, [DCF][r711] 55
and [boot and recovery][r712] 60. These are parameterized cases, not unique clauses.
The diagnostic probes above are separate observations. This inventory adds no
obligations to any existing coverage denominator and makes no certification claim.

```sh
dotnet tests/CanKit.Pro.Tests/bin/Release/net10.0/CanKit.Pro.Tests.dll -method "*.Cia302_*"
```

[api]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/ICanOpenNode.cs
[options]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/CanOpenNodeOptions.cs
[ext]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/CanOpenNodeExtensions.cs
[od]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/CanOpenNode.CommunicationProfile.cs
[election]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/CanOpenNode.FlyingMaster.cs
[boot]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/CanOpenNode.BootUp.cs
[results]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen/Nmt/SlaveBootResult.cs
[generator]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/src/CanKit.Pro.CANopen.Generator/CanOpenGenerator.cs
[master]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenFlyingMasterTests.cs
[integration]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenNodeIntegrationTests.cs
[lss]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/Lss/LssMasterTests.cs
[self]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenSelfStartTests.cs
[startupTests]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenBootIdentityTests.StartupResets.cs
[inhibit]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenNmtInhibitTests.cs
[guard]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenBootIdentityTests.ErrorControl.cs
[description]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenDeviceDescriptionTests.cs
[request]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenConfigurationRequestTests.cs
[mapping]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenDynamicMappingTests.cs
[peer]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/CanOpenPeerSdoGateTests.cs
[r708]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/Conformance/cia302-flying-master-replay.md
[r709]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/Conformance/cia302-identity-replay.md
[r710]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/Conformance/cia302-supervision-replay.md
[r711]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/Conformance/cia302-dcf-replay.md
[r712]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/tests/CanKit.Pro.Tests/TestCases/CANopen/Conformance/cia302-boot-replay.md
[scope]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-09-26-canopen-master-tool-scope.md
[device]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-09-15-canopen-scope.md
[reset]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-22-ds302-election-reset.md
[startup]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-22-ds302-startup-reset-selection.md
[reach]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-boot-followup.md
[active]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-active-boot.md
[keep]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-22-ds302-keep-alive.md
[config]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-configuration-check.md
[control]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-error-control.md
[loss]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-nmt-error-handler.md
[bootup]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-22-ds302-bootup-handler.md
[direct]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-concise-dcf-download.md
[update]: https://github.com/dborgards/CanKit.Pro/blob/275ec463731890b9e2cdc5cdc247b3b50fdafd3f/docs/reviews/2026-11-21-ds302-automatic-configuration.md
