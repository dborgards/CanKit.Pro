# CiA 302-2 slave identity replay

[Issue #709](https://github.com/dborgards/CanKit.Pro/issues/709) under #696 · FR-CO-032, FR-CO-064–066

[Replay tests](../CanOpenBootIdentityTests.Cia302Identity.cs) use a virtual CAN network and a manual
protocol clock. Run the following after a Release build.

```sh
dotnet tests/CanKit.Pro.Tests/bin/Release/net10.0/CanKit.Pro.Tests.dll -method "CanKit.Pro.Tests.TestCases.CANopen.CanOpenBootIdentityTests.Cia302_Identity_*"
```

## Register v1

The rows describe nine checks against CiA 302-2 v4.1.0 and the named library policies.
The 82 vectors reuse these checks and do not measure coverage of the entire standard.

| Source | Master input | Expected observation |
| --- | --- | --- |
| §§3.4, 6.3 | An unassigned node or an assigned node with bit 2 clear announces itself | No identity upload or Start. Only the assigned node has a boot result. |
| §3.4 c–e, FR-CO-064–066 | Node 5 has zero expected device type | Default announcement mode skips 1000h. Required reachability waits for an announcement and reads 1000h. Active mode reads it without an announcement. |
| §§3.4, 6.6–6.10 | Set all five expectations or only the revision | Upload 1000h:00 and selected 1018h subindices in order. A newer minor within the same major passes. |
| §§3.4, 3.8 | Substitute one wrong value, peer abort or silent peer | Stop at the first failing pair. Check index, subindex, expected and actual values, failure status, abort origin and code as applicable. No individual or broadcast Start. |
| §§3.3, 6.11, FR-CO-066 | Active boot encounters an optional failure or mandatory 1000h timeout | Retry at 100 ms after failure. The optional node releases the master after its first attempt. The mandatory node keeps it Pre-operational. Other mandatory identity failures halt. |
| §3.1 h, FR-CO-032, FR-CO-064 | A repaired node passes every check on retry or fresh boot | Exactly one Start to node 5. The simultaneous-start control without verification uses target zero. |
| FR-CO-032, FR-CO-064 | Replace the vendor expectation while a previously approved Start waits behind node 1's reset | The new mismatch blocks both forms of stale Start. The new boot's Reset Node still reaches node 5. Check both NMT queues. |
| §3.1 e–f, FR-CO-064 | Node 5 passes identity verification while node 1's reset holds the queue. Node 6 then reports. | A mandatory mismatch halts the boot and only Reset Node to 6 is sent to the pair. An optional mismatch permits Start to 5. On success both start in order. Check both NMT queues. |
| FR-CO-066 | Hold node 5's reset ahead of node 6's active boot | Stopping the master drops node 6's reset, upload and Start. Without Stop, node 6 receives all three. |

## Inputs and boundaries

- 60 vectors combine announcement or active boot, mandatory or optional assignment, five fields and three faults. Mandatory cases request simultaneous startup. Optional cases use individual startup. In the 60 cases all five expectations are nonzero. After repair, retryable failures resume automatically. The others restart the master on the same bus.
- Four exclusion cases, six zero-device-type cases and twelve queue cases cover the other branches. The assignment's keep-alive bit isolates identity reads from the individual reset pass except in the two-node active reset test. The optional keep-alive state check is disabled.
- The oracle compares literal SDO upload payloads on 605h and NMT commands to node 5 or zero. Diagnostics identify the first divergent step. The local timeout abort at 50 ms and the NMT error reaction can be sent independently, so the abort is checked separately. The configured boot deadline is 500 ms in the fault matrix.
- The mapping of mismatches to fields follows §3.8 C, D, M, N and O. A silent 1000h upload corresponds to B. The library exposes structured results and distinguishes peer aborts from local timeouts. Its default announcement policy, individual addressing when identity checks are enabled and cancellation mechanics are implementation choices.
- The scope ends at the queued Start and observed frames. It excludes confirmation of the remote Operational state, configuration download, runtime supervision and withdrawal of frames already handed to the driver.

## Regression and negative control

On the PR base the ordinary queue released an obsolete individual Start and an obsolete
broadcast Start after a changed vendor expectation failed. Active boot also sent a queued reset
to node 6 after Stop. In the two-slave halt case, the ordinary queue sent Start to node 5
before Reset Node to node 6. The timed Start controls already discarded the old commands.
The library records `StartRequested` when the command enters the queue. The tests check
that snapshot separately from the frames observed after the queue drains.

In a disposable build, skipping the 1018h:01 upload failed 70 of 82 vectors. For example, with
a missing vendor ID the next request addressed 1018h:02 instead of 1018h:01.
