# CiA 302-2 supervision replay

[Issue #710](https://github.com/dborgards/CanKit.Pro/issues/710) under #696 · FR-CO-070–073

[The replay](../CanOpenBootIdentityTests.Cia302Supervision.cs) drives an active master and one
assigned boot-enabled keep-alive slave (node 5) on a virtual bus. Run after a Release build.

```sh
dotnet tests/CanKit.Pro.Tests/bin/Release/net10.0/CanKit.Pro.Tests.dll -method "CanKit.Pro.Tests.TestCases.CANopen.CanOpenBootIdentityTests.Cia302_Supervision_*"
```

## Register v1

The seven checks below cover selected paths through CiA 302-2 v4.1.0 and the linked
CanKit.Pro requirements. The five test methods supply 15 vectors. Several vectors exercise
the same check.

| Source | Test and input | Expected observation |
| --- | --- | --- |
| §§3.4, 3.6, 4.1 · FR-CO-070, 073 | Loss after keep-alive · 1016h = 100 ms and guarding configured. Two Operational heartbeats 99 ms apart. | First heartbeat selects the keep-alive path. Second completes supervision. No guarding request, SDO, Start or reset before expiry. |
| §4.1 · FR-CO-070 | Initial timeout · withhold the second heartbeat through 100 ms. Send a late heartbeat and let it expire. | Mandatory startup flags 10h and 50h give individual Reset Node and Stop respectively. Optional 50h remains silent. No second action. |
| §4.2 · FR-CO-071 | Loss after keep-alive · let the monitored peer expire at 100 ms. | Mandatory 10h broadcasts Reset Node. Mandatory 40h or 50h broadcasts Stop. Neither halt is lifted by boot-up. Mandatory 00h and optional 50h reset only node 5. |
| §§4.1–4.2 · FR-CO-070, 071 | Loss after keep-alive · send Operational before the reset reply, then boot-up and Pre-operational. Lose the peer again. | Individual reset, silence until fresh supervision, one Start, another reset at the next timeout. |
| §§3.4, 3.6, 4.3 · FR-CO-072, 073 | Repeated boot-up · start Stopped or Pre-operational. After recovery send two unexpected boot-ups 60 ms apart. | Reset Communication once. A heartbeat cannot replace its boot-up. Each completed boot gets one Start. Only the enabled runtime handler resets the peer on the next loss. |
| §§3.6, 4.1–4.2 · FR-CO-070, 071, 073 | Guard retry and recovery · no 1016h. Answer the state probe at 99 ms with either Operational toggle. Miss one 20 ms window, reply, then repeat that toggle. | A valid reply restores one retry. A duplicate leaves the deadline unchanged. Reset at 40 ms from the valid reply, Start on boot-up, then another reset after two missed windows. |
| §4.3 · FR-CO-071, 072 | Reannouncements and boot time · boot-ups at 0 and 40 ms with 1F89h = 80 ms. | Initial boot times out at 80 ms with individual Reset Node. Runtime recovery fails locally at 120 ms. A heartbeat alone cannot release the failure. A new boot-up followed by a heartbeat can. |

## Comparison and limits

The manual clock advances only between drained steps. After election, each checkpoint compares
the entire ordered list of standard NMT data frames on COB-ID 000h against literal command and
target bytes. An unchanged list requires silence. The tests also compare the peer result and
exclude SDO requests on 605h. A separate probe counts guarding RTRs on 705h. It does not impose
an ordering between RTRs and NMT commands.

The tests use CanKit.Pro policies for opt-in handlers, status values, retries, deadlines and
individual Start after a known restart. They check commands on the bus, without claiming that a
physical peer executed them. They exclude hardware timing, configuration transfer and election.

## Negative controls

In separate disposable builds, sending Start when entering the heartbeat wait failed all 13
heartbeat vectors. For example, after Reset Communication and boot-up the trace already contained
`01-05` before the fresh heartbeat. Sending Reset Node when starting automatic guarding failed
both guarding vectors with `81-05` where silence was required. Neither mutation is in the branch.
