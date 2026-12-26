# CiA 301 SDO replay

[Download pilot](cia301-download-replay.md) · [Test strategy](../../../../../docs/testing/canopen-conformance-strategy.md) · #701 under #696

This register covers FR-CO-002 to FR-CO-004 against CiA 301 v4.2.0 (2011-02-21).
Each row starts with a fresh node 2Ah on a controllable bus. As client it sends
on 611h and receives on 591h with the existing test EDS bound to peer 11h.
As server it receives on 62Ah and sends on 5AAh. The object is 2001h:02h
except for the concurrent server in the timeout tests (2235h:03h).

The scripts supply raw requests and responses independently of the CANopen
encoders. A step compares the ordered transmissions across both roles, including
the identifier and all eight bytes. No observed output drives the next input.
For silent inputs a following SYNC witnesses receive processing before the
transmit barrier. No PDOs are configured. Only explicit advances move the SDO
clock. The five-second wall-time guard detects a stalled test.

## Obligations

Clause numbers below are relative to §7.2.4. C and S are the roles under test.
Rows labelled P record CanKit.Pro policy and are excluded from normative claims.

| ID | Source | Role and stimulus | Observable result |
| --- | --- | --- | --- |
| EX | .3.3, .3.6 | C/S read and write 1 through 4 bytes | Size bits, echoed multiplexer, exact value and write acknowledgement |
| UP | .3.5–7 | C/S read 5, 7, 8, 14 or 15 bytes | Sized initiate, alternating requests and responses from zero, final length and complete data |
| P-MUX | #18 | C receives another index or sub-index, including a stray abort | No new request or completion, correct peer can continue |
| P-REC | .3.5–7, .3.17 | C/S repeat toggle or peer aborts, also C receives 9 bytes for 8 | Check local rejection or peer origin, fresh toggle and distinct data on same channel, unsized retry for C |
| B-LIMIT | .3.9–10, .3.13–14, .3.17 | Both senders offered 0 or 128, both receivers see sequence 0 or 4 in window 3 | Abort 05040002h or 05040003h for the right object |
| B-NEXT | .3.10, .3.14 | Download C sends 127 segments then accepts size 1, upload S uses size 1 | Sequence restarts at 1 on full ACK, final flag only on last data |
| B-GAP | .2.10, .2.14, .3.10, .3.14 | Both receivers see 1 then 3, both senders receive ACK 0 then ACK 1 | Acknowledge contiguous prefix, resend all then only missing payload, discard poisoned tail |
| P-SEQ | #39, #134 | Retry within the same window of 3 after ACK 1 | Original sequence numbers 2 and 3. See limitation below |
| B-END | .3.11, .3.15–16 | Both receivers negotiate all four CRC combinations, flip one CRC bit with both enabled | No early commit, exact unpadded data or 05040004h and unchanged dictionary |
| P-IDLE | .3.17, node timeout options | C uploads while S receives a download, segmented or block. Only one progresses at 60 ms | Neither expires at 99 ms. At 100 ms only the idle role aborts with 05040000h. Finish the survivor, reuse the expired channel and advance another 101 ms in silence |

## Reproduce and check the fixtures

```sh
dotnet test tests/CanKit.Pro.Tests -c Release -f net10.0 --filter FullyQualifiedName~Cia301
```

The xUnit class, method and arguments select a history. Failure messages identify
the wire step. For example, in the 15-byte block receive case, omit segment 2,
send 83h with FFh instead of 0Fh and expect A2-01-03 followed by five zeros.
After recovery the CRC covers 01h through 0Fh exactly once, excluding six pad
bytes. Changing the low byte from 3Dh to 3Ch must prevent delivery.

The following independent check computes the CRC in the literal end frames.
The low byte goes on the wire first.

```python
from binascii import crc_hqx
assert crc_hqx(b"123456789", 0) == 0x31C3
for n, crc in [(8, 0x76AC), (14, 0x9B92), (15, 0x513D), (890, 0x1D6F)]:
    assert crc_hqx(bytes(i % 256 for i in range(1, n + 1)), 0) == crc
```

## Limits

The partial-ACK fixtures test payload recovery under the existing numbering
policy. §§7.2.4.2.10 and 7.2.4.2.14 describe retry in the next block and
numbering from one. A separate probe on 546a3f5 found an interoperability
difference in both receiving roles. To reproduce it in the 15-byte fixture,
after ACK 1 send `01 08 09 0A 0B 0C 0D 0E` then `82 0F 00 00 00 00 00 00`
instead of segments 2 and 3. Both receivers respond with ACK 1 again where
a peer starting a new block would expect ACK 2. The upload stays pending and
the download retains its old value. P-SEQ records the current convention.
Conformance for this retry and changes of window size during retry remains open.

The maximum window is exercised on the download client only. Timeout coverage
excludes the download client and upload server. Protocol switching, additional
SDO channels, retransmission limits, cancellation, transport faults and physical
bus timing are outside these scripts. Vector counts do not measure total
specification coverage or mutation sensitivity.
