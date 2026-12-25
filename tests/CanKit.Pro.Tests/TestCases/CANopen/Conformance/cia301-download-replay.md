# CiA 301 segmented download replay

This hardware-free test of FR-CO-003 exercises one CanKit.Pro SDO server. It belongs to
the [CANopen test strategy](../../../../../docs/testing/canopen-conformance-strategy.md) and tracks #697 under #696.
The reference is CiA 301 v4.2.0 (2011-02-21), clauses 7.2.4.3.2–4 and 7.2.4.3.17.

## Scope and checkpoints

Use a fresh node 2Ah on a controllable bus with a stopped protocol clock. The client
injects eight-byte requests on 62Ah. Observe responses on 5AAh and read the writable
DOMAIN at 2134h:02h after every response. The five-second watchdog detects a missing
reply or stalled harness. It never advances SDO time. Drain the actor and outstanding
transmissions after each reply before checking for additional responses.

| ID | Source | When | Action | Expected observation |
| --- | --- | --- | --- | --- |
| DL-INIT | §7.2.4.3.3, Fig. 21 | Idle channel | Initiate a sized segmented download | 60h, same index and sub-index, zero reserved bytes |
| DL-ACK | §7.2.4.3.4, Fig. 22 | Transfer open | Send seven bytes, starting with toggle zero and alternating | Acknowledge the received toggle and clear reserved bits and bytes |
| DL-END | §§7.2.4.3.2–4 | One or two full segments accepted | Finish with the next toggle and 1–7 data bytes | Matching acknowledgement and the complete unpadded value |
| DL-IGNORE | §7.2.4.3.2 | Non-final segment accepted | Repeat its toggle with different data and the final flag | Repeated data must not contribute to a new value |
| P-ABORT | CanKit.Pro choice, §7.2.4.3.17, Table 22 | DL-IGNORE triggered | Observe the server's chosen rejection | Abort 0503 0000h naming 2134h:02h, previous value retained |
| P-RESTART | CanKit.Pro, FR-CO-003 | Aborted download | Initiate again on the same channel and write eight distinct bytes | Fresh toggle zero, no stale bytes, only the replacement committed |

CiA 301 permits a decision to abort on a repeated toggle. The exact rejection above
is the library's policy. Visibility only on completion is also checked as a library
guarantee. The six rows describe this pilot alone. They do not measure total CiA 301
coverage. Other roles, channels, transfer modes, invalid lengths, timeouts, hardware
and certification are outside this slice.

## Reproduce

From the repository root, run

```sh
dotnet test tests/CanKit.Pro.Tests -c Release -f net10.0 --filter FullyQualifiedName~Cia301DownloadReplayTests
```

The vector ID is `DL-<full segments>-<final bytes>-<valid|repeat>`. Cross two prefix
lengths with seven final lengths and two toggle choices. Each of the 14 rejected
histories continues through a successful download without resetting the node.
For example, `DL-2-1-repeat` sends 15 bytes in three segments. The final request
uses 1Dh instead of 0Dh. Expect 80-34-21-02-00-00-03-05 and the original value.

[The generator and endpoint test](Cia301DownloadReplayTests.cs)
feed the same frames into a [small reference model](SegmentedDownloadOracle.cs).
The generator flips the toggle while the model uses the parity of accepted segments.
Neither calls a production SDO codec. Two hand-written examples pin the generated
bytes and expected results. Divergences include the vector ID, step, rule and request.
