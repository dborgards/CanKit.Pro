# CiA 302-3 concise DCF replay

[Issue #711](https://github.com/dborgards/CanKit.Pro/issues/711) under #696 · FR-CO-068, FR-CO-075–077

[Replay tests](../CanOpenConciseDcfTests.Cia302Replay.cs) use a fresh virtual bus, manual clock
and literal bytes for each case. Run from the repository root after a Release build.

```sh
dotnet tests/CanKit.Pro.Tests/bin/Release/net10.0/CanKit.Pro.Tests.dll -method "CanKit.Pro.Tests.TestCases.CANopen.CanOpenConciseDcfTests.Cia302_Dcf_*"
```

## Register v1

The six checks below use CiA 302-3 v4.1.0. The 55 vectors exercise selected combinations.
The client uses a bound device description. Node 5 plays either the destination of individual
writes or a remote manager with explicitly configured SDO objects.

| Check and source | Role and input | Expected observation |
| --- | --- | --- |
| File order · §3.3, FR-CO-068 | Direct client, four records, two bytes allowed per value | Write A1 to 2345h:00, clear 2000h:00 with an empty segmented download, replace A1 with C1 C2 and write D1 to 2010h:07. Each acknowledgement precedes the next write. |
| First failure · FR-CO-068 | Direct client, reject one of the four writes | Stop at the first peer abort. Check index, sub-index, code, prior values and channel release. For record 3 the peer accepts one byte but rejects two with 06070012h. The other faults use read-only entries and 06010002h. |
| Preflight · §3.3, FR-CO-068, 076 | Direct client to node 1 and storage client to manager 5 for node 1, same invalid input | Reject locally without SDO or NMT traffic. Exercise all 36 proper prefixes, two wrong counts and three inconsistent final lengths, including a high bit set in the length. |
| Storage and read-back · §§3.3, 3.6, FR-CO-075–077 | Manager client, targets 1 and 127, 36-byte plan or four-byte zero count | Transfer the whole plan at 1F22h, read the same bytes from that slot, then write 63 6F 6E 66 to 1F25h only on request. The direct zero-count operation sends nothing. |
| Addressing · §3.6, FR-CO-068, 075–077 | Direct and manager clients, invalid target IDs 0, 128 and 255 | Reject all four single-target operations before transmission. The explicit all-nodes request sends one download to manager 5 at 1F25h:80h. |
| Recovery · §3.3, FR-CO-077 | Readable slot 127 on manager 5, classic and block uploads | Reject a missing final byte after upload. Release the channel and read the complete plan on retry from the same slot. |

## Comparison and scope

The direct and store/read/request histories compare both SDO directions and any NMT commands
after draining sends. The clock advances while the virtual peers exchange frames. The invalid
read-back cases check the upload initiations, endpoints and results, leaving individual block
segments to the SDO tests. The direct operation has one success and four failure vectors.
Preflight adds 41, manager round trips four, addressing three and read-back recovery two.

Complete preflight, per-value versus whole-stream limits, exception types and preserving earlier
writes on abort are library policies. The manager fixture exposes readable 1F22h slots and
write-only 1F25h entries. An acknowledgement proves delivery of the request. Applying the
configuration on another device, ignoring the manager's own request slot and processing
manager-side errors require a manager implementation. Read-back requires a readable slot.

The [boot replay](cia302-boot-replay.md) covers the master's optional date and time checks in
§§3.7–3.8 (1F26h and 1F27h versus 1020h). These explicit services run without automatic boot,
restore, store-parameters or version checks. Program download (§4) is outside this replay.

## Negative controls

Each temporary build changed the direct parser's output and ran all 55 cases.

| Mutation | Observed failures | First difference in the success case |
| --- | ---: | --- |
| Sort by index | 5 | The first download addresses 2000h before 2345h. |
| Keep the first occurrence of each pair | 3 | The second 2345h write and acknowledgement disappear. The two early aborts never reach the duplicate. |
| Replace every sub-index with zero | 5 | The client rejects undeclared 2010h:00 during preflight. |

The manager retains a complete byte stream, so these changes to the direct write list leave
the manager cases unaffected.
