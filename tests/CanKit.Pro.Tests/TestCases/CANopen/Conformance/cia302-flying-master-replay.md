# CiA 302-2 flying master replay

FR-CO-031 · CiA 302-2 v4.1.0 · #708 under #696

[Replay tests](../CanOpenFlyingMasterTests.Cia302Replay.cs) use the virtual bus and manual clock.
Each row starts with a fresh network. The oracle consists of literal frame prefixes, roles,
winner IDs, priority levels and elapsed milliseconds. It observes standard data frames on
000h, 071h, 072h, 073h and 076h, including peer inputs. Both candidate taps see the single
external trigger in the two-node race. Only the opposite tap sees a candidate's claim.

## Register v1

The seven rows are scoped obligations. The 22 vectors exercise multiple paths through them.
No percentage of the full specification is implied.

| Source | Precondition and action | Observable result | Theory suffix |
| --- | --- | --- | --- |
| §3.7 b–e | Cold candidate, no reply to detection | Wait 40 ms, send 073h, wait 20 ms, broadcast Reset Communication once. Repeat detection on warm startup and send 072h on timeout. | `Unanswered_Detection` |
| §§5.3, 6.13 | Trigger simultaneous negotiation at IDs 10h and 20h with every pair of priorities 0–2 | Neither claims early. The higher priority wins, with lower ID breaking ties. Both report the same winner through the last possible slot. | `Two_Candidates` |
| §3.7 h–i | A claim arrives 1 ms before the medium-priority candidate's slot | A superior claim cancels the local bid. An inferior one forces negotiation via 076h. | `Claim_Just_Before_Slot` |
| §§3.7, 5.2, 5.5.2 | A superior master responds just before detection expires, then sends zero or one heartbeat | Standby times out 100 ms after installing the watch or after the last heartbeat. | `Loss_And_Warm_Takeover` |
| §5.5.2 and FR-CO-031 | Hold the resulting reset for 300 ms | No election during the hold. After confirmed broadcast 82-00, detection starts at +40 ms, negotiation at +60 ms, takeover at +276 ms. | `Loss_And_Warm_Takeover` |
| §5.5.3 and FR-CO-031 | Enable a 30 ms cycle on a channel without local echo, then inject a superior claim | With `EnablePeriodicFlyingMasterForce`, the active master sends 076h. The compatibility default sends 072h. Both stop on yielding. | `Cycle_And_Late_Winner` |
| §§5.2–5.3 and FR-CO-031 | Pause a detection reply or a compatibility trigger before driver handoff, then inject a competing claim | No stale transmission after yielding, even across re-election. An equal claim leaves an established master in place and the pending reply valid. | `Queued_Send_After_Late_Claim` |

The fixture uses 200 ms priority slots and 1 ms node slots. The 100 ms heartbeat timeout
is specific to the loss cases. Other vectors use 2 s. The cycle is disabled unless requested.
Local send confirmation, the compatibility cycle and the treatment of equal claims outside
a race are library policy. The tests exclude slave startup, physical arbitration, frames
already handed to the driver, malformed traffic and other timing configurations.

## Regression and negative control

On the parent revision, elect node 10h at priority 1, send 073h and pause its 071h reply.
Deliver 071h with bytes 00-20, verify standby and release the worker. The old master emits
an extra 071h with bytes 01-10. The same handoff also leaks a queued cyclic 072h.
The re-election variant permits exactly one fresh claim after the new trigger.

In a disposable build, reversing the priority comparison from `<=` to `>=` makes the
medium-priority candidate send 076h instead of accepting priority 0 in both loss cases.
