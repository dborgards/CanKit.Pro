# CiA 302-2/3 boot and configuration replay

[Issue #712](https://github.com/dborgards/CanKit.Pro/issues/712) · FR-CO-066, FR-CO-067, FR-CO-068, FR-CO-069

Run from the repository root with the .NET 10 runtime after a Release build.

```sh
dotnet tests/CanKit.Pro.Tests/bin/Release/net10.0/CanKit.Pro.Tests.dll -method "CanKit.Pro.Tests.TestCases.CANopen.CanOpenBootIdentityTests.Cia302*"
```

[The initial boot matrix](../CanOpenBootIdentityTests.Cia302Replay.cs) uses a newly elected master, mandatory node 5, a virtual clock and one pre-operational heartbeat. The xUnit arguments identify each vector by version case, assignment bit 7, restore sub-index and second-write fault. The same tuple drives a fixed wire oracle and a live virtual peer. The oracle uses literal frames independent of the production SDO codec and DCF parser.

| Checkpoint | Source (both v4.1.0) | Observable result |
| --- | --- | --- |
| Cold startup | CiA 302-2 §3.1 | Check the broadcast reset and subsequent boot-up of node 5. |
| Identity | CiA 302-2 §3.4 | Upload device type before the configuration check. |
| Version | CiA 302-2 §3.5 a–c, CiA 302-3 §§3.7–3.8 | Compare expectations at 1F26h and 1F27h with 1020h. A matching pair skips a fresh update. An incomplete plan still needs a retry. |
| Restore | CiA 302-2 §3.5 d, §§6.3, 6.12 | When selected, wait for the 1011h acknowledgement, reset and boot-up before writing. |
| Update | CiA 302-3 §3.3, CiA 302-2 §3.5 d–e | Apply two entries in file order. A failed transfer ends the attempt. |
| Start | CiA 302-2 §§3.1, 3.4 | Check the complete ordered sequence through individual Start or failure, including any broadcast Start. |

The initial matrix contains 52 cases. Eight version cases run under all four combinations of assignment bit and restore sub-index. Each of the five update paths also runs with a failure on the second write.

## Implementation choices and limits

The cold-start prefix includes the initial peer boot-up, broadcast Reset Communication and a second boot-up. The trace includes both SDO directions, NMT commands to node 5 or all nodes, and node 5 boot-up. It excludes election traffic and ordinary heartbeats. The comparison checks order and bytes, with no assertion on elapsed bus time.

CanKit.Pro treats either missing expectation as sufficient to update and stops comparing after the first mismatch. A failed upload stops this boot attempt. With startup flags clear, the master resets the failed mandatory node and the peer announces boot-up again. The selected restore uses Reset Node. The application supplies the concise DCF directly. This fixture does not test remote access to object 1F22h.

The DCF writes 2001h before 2000h. Removing the second object from the peer forces a remote abort. The first value must remain visible and no Start may follow. The replay checks the reported failure stage, index, sub-index and abort code. Missing sub-indices of 1020h return 06090011h. The absent 2000h object returns 06020000h.

## Interrupted configuration

[Eight recovery cases](../CanOpenBootIdentityTests.Cia302Recovery.cs) compare the complete trace at intermediate checkpoints and after recovery. They reuse the initial matrix's literal version reads and wire projection. The delays and retry policy below are fixture settings.

| Theory and arguments | Interruption | Required observations |
| --- | --- | --- |
| `Cia302_Delayed_Confirmation(command, loseRole)` | Hold the local confirmation for Enter Pre-operational or Reset Node for 150 ms after transmission. Optionally inject a higher-priority master claim. | The trace stops before restore or before the first DCF write. A boot-up received during the reset hold cannot start a download. Confirmation allows an active master to finish. A former master must release the SDO channel before confirmation and remain silent afterwards. |
| `Cia302_Partial_Dcf_Recovery(mismatch, restart)` | Correct the date or time at 1020h, then abort the write to 2000h on an optional node. Make the object available and retry automatically or restart the local master. | Retain the acknowledged signature. No retry before the 100 ms interval and no stale attempt after Stop. Read both now-matching fields and replay both entries in order before Start. |

The role change uses CiA 302-2 §3.7 as an input to the §3.5 configuration check. The election itself belongs to #708. The local stop and restart keep the same node and in-memory plan. Persistence across processes is outside the fixture. The confirmation hold exceeds the configured 100 ms SDO timeout to check that the post-reset deadline starts on confirmation (FR-CO-069).

## Mutation checks

Each mutation ran in a disposable build. The first two were checked against the initial matrix and the last two against the recovery cases.

| Change | Detected by |
| --- | --- |
| Require both expected values to be zero before bypassing the version reads | All 16 single-zero cases fail at the first unexpected 1020h request. |
| Sort the DCF writes by index before sending | All 40 update cases fail at the first download. |
| Invert the incomplete-plan guard after a successful signature comparison | All four partial-download cases see Start in place of Enter Pre-operational. |
| Omit boot cancellation on transition to standby | Both role-loss cases fail the channel-release checkpoint before confirmation. |
