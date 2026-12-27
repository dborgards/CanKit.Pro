# CiA 304 passive SRDO replay

Register v1 · [FR-CO-061](../../../../../docs/requirements/SRS-CanKit.Pro-en.md#432-canopen-cia-301) ·
[#702](https://github.com/dborgards/CanKit.Pro/issues/702) under #696

The role under test is the receive-only `ForeignSrdoMonitor` from #401.
EN 50325-5:2010 §7.1.1 supplies the inversion rule and §7.1.2 the timing
concepts. See the [project review](../../../../../docs/reviews/2026-11-04-en50325-5-conformance.md)
and the [monitor contract](../../../../../src/CanKit.Pro.CANopen/Safety/ForeignSrdoMonitor.cs).
The P rows describe CanKit.Pro observer policy. The tests make no assertions
about local safety consumer actions, a remote safe state, physical bus timing,
safety approval or SIL.

## Obligations

| ID | Given | Action | Expected evidence |
| --- | --- | --- | --- |
| INV | One pending normal byte, both deadlines open | Supply its bitwise inverse or the previous byte's inverse | Only the matching inverse completes the pair (§7.1.1) |
| P-REPLACE | A second normal arrives | Replace the pending byte and start a fresh 10 ms SRVT | Discard the first byte and its deadline. Keep the existing SCT |
| P-RACE | SRVT before, tied with or after SCT | Deliver the inverted frame one tick before, on or after the first deadline | Expire before an equal-time frame. SCT cancels pending SRVT on a tie. Earlier SRVT leaves SCT armed. A late inverse is out of order |
| P-ORDER | A and B have pending bytes | Replace both at the 11 ms boundary ± one tick, then complete B first | Equal deadlines use configuration order. Check each timer and value independently |
| P-HISTORY | A pair was valid at 2 ms | Wait for a replacement, reject it or let it expire | Preserve timestamp and age only. A fresh pair updates history and renews SCT |
| P-GAP | A is current, B pending | Overflow a two-entry subscription by one, then recover B | Drop counter and sequence jump each produce a gap at the last watermark. Suppress both values. Only B regains contiguous quality. The session remains incomplete |
| P-CONFIG | Pending normal, valid history and queued frames | Reuse the identifiers with a new mapping at 6 ms | Clear history, report earlier frames, treat an inverse at 6 ms as startup. Decode only a fresh pair under the new mapping |
| P-POLL | Same inputs and clock advances | Drain with limits 1, 2 and 16 | Match the ordered transcript and final snapshots. Full batches suppress current data and defer wall-clock expiry. Zero transmissions through disposal |

## Reproduce

```sh
dotnet test tests/CanKit.Pro.Tests -c Release -f net10.0 --filter FullyQualifiedName~Cia304SrdoReplayTests
```

[The vectors](Cia304SrdoReplayTests.cs) use classic CAN on 101h/102h and
103h/104h. Each run starts a [fresh bus and monitor](SrdoReplay.cs).
One tick is 100 ns. The manual clock starts at one second and adapter times
are twice the scripted offsets so a timestamp mix-up is observable.
Frame injections, replacements and checkpoints advance the clock explicitly. Each full poll consumes its
specified number of captured frames. The last poll must drain the queue.

For example, the first pair 11h/EEh completes at 2 ms, putting SCT at 32 ms.
Send 22h at 17 ms and replace it with 33h at 22 ms. The replacement's SRVT
also expires at 32 ms. One tick early, CCh yields 33h and DDh gives a
mismatch. At exactly 32 ms either byte produces cycle expiry followed by
an order error. A 44h/BBh pair at 34/35 ms recovers and expires at 65 ms.
The expected bytes and deadlines are independent of production codecs and
timer helpers. The xUnit arguments, poll limit, checkpoint tick and event
or state position identify a divergence.
