# CiA 302-2/3 boot and configuration replay

[Issue #712](https://github.com/dborgards/CanKit.Pro/issues/712) · FR-CO-067, FR-CO-068, FR-CO-069

Run from the repository root with the .NET 10 runtime after a Release build.

```sh
dotnet tests/CanKit.Pro.Tests/bin/Release/net10.0/CanKit.Pro.Tests.dll -method "CanKit.Pro.Tests.TestCases.CANopen.CanOpenBootIdentityTests.Cia302_Boot_Replay"
```

[The test](../CanOpenBootIdentityTests.Cia302Replay.cs) uses a newly elected master, mandatory node 5, a virtual clock and one pre-operational heartbeat. The xUnit arguments identify each vector by version case, assignment bit 7, restore sub-index and second-write fault. The same tuple drives a fixed wire oracle and a live virtual peer. The oracle uses literal frames independent of the production SDO codec and DCF parser.

| Checkpoint | Source (both v4.1.0) | Observable result |
| --- | --- | --- |
| Cold startup | CiA 302-2 §3.1 | Check the broadcast reset and subsequent boot-up of node 5. |
| Identity | CiA 302-2 §3.4 | Upload device type before the configuration check. |
| Version | CiA 302-2 §3.5 a–c, CiA 302-3 §§3.7–3.8 | Compare expectations at 1F26h and 1F27h with 1020h. A matching pair skips the update. |
| Restore | CiA 302-2 §3.5 d, §§6.3, 6.12 | When selected, wait for the 1011h acknowledgement, reset and boot-up before writing. |
| Update | CiA 302-3 §3.3, CiA 302-2 §3.5 d–e | Apply two entries in file order. A failed transfer ends the attempt. |
| Start | CiA 302-2 §§3.1, 3.4 | Check the complete ordered sequence through individual Start or failure, including any broadcast Start. |

The matrix contains 52 cases. Eight version cases run under all four combinations of assignment bit and restore sub-index. Each of the five update paths also runs with a failure on the second write.

## Implementation choices and limits

The cold-start prefix includes the initial peer boot-up, broadcast Reset Communication and a second boot-up. The trace includes both SDO directions, NMT commands to node 5 or all nodes, and node 5 boot-up. It excludes election traffic and ordinary heartbeats. The comparison checks order and bytes, with no assertion on elapsed bus time.

CanKit.Pro treats either missing expectation as sufficient to update and stops comparing after the first mismatch. A failed upload stops this boot attempt. With startup flags clear, the master resets the failed mandatory node and the peer announces boot-up again. The selected restore uses Reset Node. The application supplies the concise DCF directly. This fixture does not test remote access to object 1F22h.

The DCF writes 2001h before 2000h. Removing the second object from the peer forces a remote abort. The first value must remain visible and no Start may follow. The replay checks the reported failure stage, index, sub-index and abort code. Missing sub-indices of 1020h return 06090011h. The absent 2000h object returns 06020000h.

Role loss, delayed confirmation, restart and retry of a partial configuration remain follow-up cases in #712.

## Mutation checks

Two changes were tested separately in disposable builds against the same 52 vectors.

| Change | Detected by |
| --- | --- |
| Require both expected values to be zero before bypassing the version reads | All 16 single-zero cases fail at the first unexpected 1020h request. |
| Sort the DCF writes by index before sending | All 40 update cases fail at the first download. |
