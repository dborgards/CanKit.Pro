# CanKit.Pro.J1939

Application-layer SAE J1939 node for CanKit.Pro, covering SRS
FR-J1939-001..006 (Must) and FR-J1939-007 (Should).

## What it does

For DM1 and DM2 fault codes and lamp states, pass received messages to the optional
[`CanKit.Pro.J1939.Diagnostics`](https://github.com/dborgards/CanKit.Pro/tree/main/src/CanKit.Pro.J1939.Diagnostics) decoder.

- **PGN send/receive** with 29-bit Priority / PF / PS / SA encoding &
  decoding via `CanKit.Pro.Addressing.J1939Id` (**FR-J1939-001**).
- **SPN encoding and extraction** in PGN payloads with configurable resolution and
  offset (little-endian, 1..64-bit fields, unsigned or two's-complement
  signed) via `J1939Spn` (**FR-J1939-002**). Extraction returns a
  `J1939SpnValue`, not a `double`: SAE J1939-71 §5.1.1 reserves the top of
  every SPN's raw range for the *not available*, *error*, *reserved* and
  *parameter-specific* indicators, and a 16-bit engine-speed field reading
  `0xFFFF` means the ECU does not have the parameter — not 8191.875 rpm.
- **Address claiming** (PGN 0xEE00) with SAE J1939-81 §4.4.3 NAME arbitration
  and the 250 ms announcement window (**FR-J1939-003**).
- **Address-Claim fallback** (**FR-J1939-004**): after losing the preferred
  address to a higher-priority NAME — during the arbitration or after the
  claim had succeeded — the node scans the arbitrary address field
  (0x80..0xF7, wrapping once) and only broadcasts **Cannot Claim** (PGN
  0xEE00 from SA = 0xFE) when the field is exhausted. An equal NAME on that
  address is not a win for either CA (SAE J1939-81 §4.4.3.3) and ends in
  Cannot Claim without that scan. Governed by
  `J1939NodeOptions.EnableArbitraryAddressClaiming` (default: derived from
  the NAME's Arbitrary Address Capable bit). A move after a successful claim
  is announced through `AddressClaimChanged`; nobody awaits it. The Cannot
  Claim, and the next claim after losing, go out after the pseudo-random
  0..153 ms backoff of SAE J1939-81 §4.4.4.3 (the low byte of the NAME's bytes
  summed, times 0.6 ms), so two nodes colliding on an address do not answer in
  lockstep; and a second `ClaimAddressAsync` while one is in arbitration faults
  with `InvalidOperationException` rather than silently cancelling the first (#58).
  The move after a successful claim was lost is the exception: no caller awaits
  it, so a `ClaimAddressAsync` during it replaces it — in its backoff or in its
  announcement window — and the node claims the address the application asked
  for instead of finishing the move (#355).
- **Request for Address Claimed** (SAE J1939-81 §4.2.2): a Request for PGN
  0xEE00 is answered by the node itself — with its Address Claimed while it
  holds or arbitrates an address, with Cannot Claim while it holds none — so
  a network-management tool scanning the bus sees it. A Cannot Claim answer
  waits the §4.4.4.3 backoff below and shares it with the one a lost claim
  owes, since every Cannot Claim carries the same null source address; a
  claim still waiting its backoff answers by starting its round. The request
  still reaches `MessageReceived`. `ClaimAddressAsync` faults only once the
  Cannot Claim it owes has gone out, so a caller that disposes the node on the
  exception cannot suppress it. A request directed at a node's address is
  answered while the node holds it; one directed at the address the node is
  still arbitrating for is not, and does not reach `MessageReceived` either,
  because the node holds no address in that window and drops every PDU1 frame
  not sent to the global address. Whether SAE J1939-81 requires an answer
  there is an open question: the review behind #355 cited §4.2.2 from memory,
  and the text has not been checked. Until it is, only a global request is
  answered during the arbitration window.
- **Request-PGN** (PGN 0xEA00) transmission, directed replies and global collection (**FR-J1939-005**).
- **[Network discovery](#network-discovery)** tracks participants by NAME across address
  changes and supports both passive observation and a global scan.
- **Auto-routing** to J1939-TP for payloads > 8 bytes; direct 29-bit frames
  for payloads ≤ 8 bytes (**FR-J1939-006**).
- **TP sessions end silently when the address is lost.** Once a stronger
  claim for the node's address is processed, or a re-claim starts, the
  address is no longer the node's, and the TP sessions running under it end
  without a TP.Conn_Abort: an abort sent from that address would itself be a
  frame under an address the node no longer holds, and this stack sends
  nothing from the null address 0xFE but Cannot Claim. A multi-frame send in flight fails with
  `J1939NoAddressException`, a reassembly in progress is dropped, and the
  peer ends its side when its own T1..T4 timer expires. This is intended
  (#355); no session starts under an address the node has lost (#347).
- **Periodic PGN send** (**FR-J1939-007**): every periodic PGN — single-
  frame and multi-frame alike — is emitted on a fixed-rate grid anchored
  on the L2 `DeadlineScheduler` (t0 + n × period), so the long-run rate
  does not drift by the per-emission send time; ticks whose previous
  emission is still in flight are skipped and ticks that fell behind are
  coalesced. `StartPeriodicSend` uses its startup copy for every emission.
  [`StartUpdatablePeriodicSend`](#changing-engine-speed) also accepts
  new payloads while the schedule runs. `SendAsync`'s
  pre-flight claim gate runs on every emission, so the schedule stops
  putting frames on the wire as soon as the node leaves `Claimed` and
  resumes automatically after a fresh claim — the emitted 29-bit ID is
  composed from the currently-claimed SA. Send failures (including
  `J1939NoAddressException` from the claim gate) are surfaced via
  `BackgroundExceptionOccurred`. The caller supplies the transmit period;
  mapping application PGNs to their SAE J1939-71 standard rate is the
  caller's responsibility (no PGN rate catalog is embedded). A native L1
  `IPeriodicTx` optimization for single-frame PGNs remains a follow-up —
  its L1 error-propagation blocker is resolved (`IPeriodicTx.Faulted`).

## Architecture

- Composes strictly on L2 (`CanKit.Pro.RawCan.ICanBusService`,
  `CanKit.Pro.Actor.IProtocolActor`,
  `CanKit.Pro.Reliability.DeadlineScheduler`) — no vendor SDK dependency.
- Uses `CanKit.Pro.Addressing` helpers (`J1939Id`, `J1939Pgn`, `J1939Fields`,
  `J1939Name`); the node never reimplements ID / PGN / NAME math.
- Delegates multi-frame transport to `CanKit.Pro.J1939Tp` per FR-J1939-006.
- Follows the same factory / interface / impl pattern as `CanKit.Pro.Uds`
  and `CanKit.Pro.J1939Tp`.

## Usage

```csharp
var options = new J1939NodeOptions(
    new J1939Name(
        identityNumber: 0x12345,
        manufacturerCode: 0x0AB,
        ecuInstance: 0, functionInstance: 0, function: 0x81,
        reserved: false,
        vehicleSystem: 0, vehicleSystemInstance: 0,
        industryGroup: 0, arbitraryAddressCapable: false));

using var bus = CanBus.Open("virtual://demo/0", cfg => cfg.SetProtocolMode(CanProtocolMode.Can20));
using var node = J1939Node.Open(bus, options);

await node.ClaimAddressAsync(preferredAddress: 0x11);

// Direct single-frame PGN (≤ 8 bytes).
await node.SendAsync(new J1939Message(pgn: 0xFEF0, payload: new byte[] { 1, 2, 3, 4 }));

// Multi-frame PGN (> 8 bytes) auto-routes through J1939-TP.
await node.SendAsync(new J1939Message(pgn: 0xFECA, payload: new byte[64]));

// Send a request and wait only for transmission confirmation.
await node.RequestPgnAsync(requestedPgn: 0xFEF1, destinationAddress: 0xFF);

// SPN extraction (little-endian, physical = raw * resolution + offset).
node.MessageReceived += (_, msg) =>
{
    J1939SpnValue speed = J1939Spn.Extract(msg.Payload.Span,
        byteOffset: 3, startBit: 0, bitLength: 16,
        resolution: 0.125, offset: 0.0);

    // .Value throws unless the field really carries a measurement.
    if (speed.TryGetValue(out double rpm)) Use(rpm);
    else if (speed.IsNotAvailable) { /* the ECU does not have this parameter */ }
    else if (speed.IsError)        { /* the ECU flagged its own reading as wrong */ }

    // Or, for arithmetic that should stay visibly wrong rather than plausible:
    double rpmOrNaN = speed.GetValueOrDefault();          // NaN unless valid

    // Signed SPNs (two's-complement SLOTs) pass isSigned: true.
    J1939SpnValue trim = J1939Spn.Extract(msg.Payload.Span,
        byteOffset: 0, startBit: 0, bitLength: 16,
        resolution: 0.1, offset: 0.0, isSigned: true);
};
```

The indicator ranges follow SAE J1939-71 §5.1.1 and scale with the field
width — for one byte `0xFB` / `0xFC`..`0xFD` / `0xFE` / `0xFF`, for two bytes
the same codes in the leading byte (`0xFF00`..`0xFFFF` is *not available*),
and with the sign bit cleared (`0x7B`..`0x7F`) for a signed SPN. `Raw` on the
returned value is always the bit pattern as read off the wire, so the exact
code can still be logged or forwarded. `J1939Spn.Classify` exposes the range
check on its own, and `J1939SpnDefinition` carries an `IsSigned` flag so the
catalog decodes signed parameters too.

## Request a PGN and wait for replies

On a node opened by `J1939Node.Open` with a claimed address, ask one ECU for
engine temperature. A single-frame reply to this request is broadcast.

```csharp
try
{
    var reply = await node.RequestAsync(pgn: 0xFEEE, destinationAddress: 0x00,
        timeout: TimeSpan.FromSeconds(1), cancellationToken: ct);
    if (reply.Kind == J1939ResponseKind.Data)
        Console.WriteLine($"Engine temperature data from 0x{reply.SourceAddress:X2}, {reply.Message.Payload.Length} bytes");
    else
        Console.WriteLine($"ECU answered with {reply.Kind}");
}
catch (J1939RequestTimeoutException)
{
    Console.WriteLine("Engine temperature unknown");
}
```

To ask every ECU, send one global request (destination `0xFF`). The result
contains the first reply from each source in receive order. A NACK counts for
its sender and leaves the window open for other ECUs. Silence after a confirmed
send produces an empty list.

```csharp
var replies = await node.RequestAllAsync(pgn: 0xFEEE,
    responseWindow: TimeSpan.FromSeconds(1), cancellationToken: ct);
foreach (var reply in replies)
    Console.WriteLine($"0x{reply.SourceAddress:X2} returned {reply.Kind}");
```

The node registers before sending PGN 59904. When the bus service supplies a
handoff timestamp, frames received before the driver call are excluded.
The node normalizes the requested PGN
by clearing the destination byte for PDU1. It accepts data addressed to this
node or broadcast, from the specified remote source for a directed request.
An acknowledgement (PGN 59392) must also name this node in byte 5 and reference
the requested PGN in bytes 6–8. For a reassembled reply the node uses the
arrival time of the final TP.DT packet. `Kind` distinguishes `Data`, `Ack`, `Nack`,
`AccessDenied` and `CannotRespond`. The original message, including a complete
BAM or RTS/CTS payload, still reaches `MessageReceived`.

J1939 has no transaction ID. Matching periodic traffic or a late reply to an
earlier identical request can satisfy the current request. The first match
wins. Requests can run concurrently for different PGNs or different directed
sources. An overlapping request for the same normalized PGN and source, or
one involving a global request for that PGN, fails with `InvalidOperationException`.

The window starts when the node issues the request and includes transmission.
The built-in bus service timestamps driver acceptance and any required echo.
Both must precede the deadline. For a service without confirmation timestamps,
the node uses its own clock when it observes confirmation.
An unconfirmed send at expiry raises `J1939RequestTimeoutException` for either
method. A send failure propagates even if a reply arrived first. Cancellation
raises `OperationCanceledException`, loss of the claim raises
`J1939NoAddressException` and node disposal raises `ObjectDisposedException`.
Each ends collection and discards any partial result.

Use `RequestPgnAsync` when you only need transmission confirmation. The two
response methods take application PGNs. For Address Claimed use
[network discovery](#network-discovery).

## Changing engine speed

After claiming an address, send EEC1 (PGN 61444) every 20 ms. The catalog
entry for SPN 190 supplies the location and scale. At 1500 rpm the raw
value is 12000, so bytes 3 and 4 (zero-based) are `E0 2E`.

```csharp
var engineSpeed = J1939SpnCatalog.Default.Single(spn => spn.Spn == 190);
var payload = Enumerable.Repeat((byte)0xFF, 8).ToArray();
engineSpeed.Write(payload, 1500);
using var schedule = node.StartUpdatablePeriodicSend(
    new J1939Message(engineSpeed.Pgn, payload, priority: 3),
    TimeSpan.FromMilliseconds(20));

// Simulate a change in speed after one second.
await Task.Delay(1000);
engineSpeed.Write(payload, 1800);
schedule.UpdatePayload(payload);

// Simulate a sensor fault after a further second.
await Task.Delay(1000);
engineSpeed.WriteIndicator(payload, J1939SpnValueKind.Error);
schedule.UpdatePayload(payload);
await Task.Delay(1000);
```

The first send is due after one period. If several updates arrive between
emissions, the next send takes the latest complete copy.
The [J1939 quickstart](https://github.com/dborgards/CanKit.Pro/tree/main/samples/CanKit.Pro.Sample.J1939Quickstart)
with `--pro` waits for the receiver to observe each speed.

Build the payload on the application thread and keep it stable during
`UpdatePayload`. The call copies 0 through 1785 bytes before returning.
An update can change the length and hence the transport, while any TP
transfer already underway keeps all its original bytes. If building the
payload fails or the update is too large, the schedule keeps its last
copy. No application callback runs on the protocol actor. Disposing the
handle stops the timer and requests cancellation of a pending send.
Disposing the node also stops future ticks. Updates after either disposal
throw `ObjectDisposedException`. The extension requires a node opened by
`J1939Node.Open`.

`J1939SpnDefinition.Write` rounds `(value - Offset) / Resolution` to the
nearest integer, with ties away from zero. The input and scale parameters
must be finite and the resolution must be nonzero. The rounded integer
must fit the signed or unsigned field and decode to a finite measurement.
`WriteIndicator` selects the highest code of the requested band according
to `J1939Spn.Classify`, including for narrow fields. Use `WriteRaw` for an
exact bit pattern, including 64-bit values beyond the precision of a
`double`. Invalid fields, out-of-range values and unavailable indicator
kinds throw `ArgumentOutOfRangeException` before any bytes change.

## DBC import

Use `J1939Dbc.Parse` to read vendor layouts from text. The optional
[CanKit.Pro.J1939.Generator](https://github.com/dborgards/CanKit.Pro/tree/main/src/CanKit.Pro.J1939.Generator)
NuGet uses this same importer at build time for typed C# access.

```csharp
using System.Linq;
using CanKit.Pro.J1939;

var layouts = J1939Dbc.Parse(System.IO.File.ReadAllText("Vehicle.dbc"), "Vehicle.dbc");
var eec = layouts.Single(m => m.Pgn == 0xF004);
var speed = eec.Signals.Single(s => s.Spn == 190);
var payload = new byte[eec.Length];
speed.Write(payload, 1500);
J1939SpnValue reading = speed.Extract(payload);
```

### Supported subset

- One declaration per line, ASCII identifiers beginning with a letter or underscore,
  invariant decimal numbers (exponents allowed), quoted units. The importer reports
  the first layout error as `J1939DbcException` with the supplied path and one-based
  line and column. It returns no partial document.
- `BO_ 2565866624 Eec1: 8 Node` declares a 0–1785 byte payload. The decimal ID has
  the DBC extended flag (bit 31) and a 29-bit CAN ID. `Fields` retains priority and
  source. For PF below 240 the destination is separate and the PGN ends in 00.
  Otherwise the group extension belongs to the PGN. Repeated PGNs are ambiguous
  even if their routing differs.
- `SG_ EngineSpeed : 24|16@1+ (0.125,0) [0|8191.875] "rpm" Node` starts at absolute bit
  24 (zero-based LSB first), spans 16 bits and has factor 0.125 and offset 0.
  Fixed Intel fields may cross bytes and span 1–64 bits. Use `@1-` for two's complement.
  The factor must be finite and nonzero. The offset and bounds must be finite.
  Duplicate names in a message, overlap, fields past the payload, multiplexing,
  Motorola order and `SIG_VALTYPE_` overrides are errors.
- `BA_ "SPN" SG_ 2565866624 EngineSpeed 190;` explicitly assigns a positive 19-bit SPN
  after the signal declaration, using the full DBC ID and signal name. Missing
  assignments stay null. Defaults, names and the built-in catalogue never supply numbers.
- Version, symbol list, bus and node headers, comments, attribute definitions, other
  attributes, value tables, transmitter lists and signal groups are metadata only.
  Their contents are not validated. Multiline declarations and other keywords are outside
  the subset.

### Encoding and special values

All signals follow `J1939Spn.Classify`, including unnumbered signals. The DBC bounds
are descriptive. They neither clip measurements nor turn an indicator into a measurement.
For a vendor-specific code table use `Extract(payload).Raw` and `WriteRaw`, which also
preserve exact 64-bit patterns beyond double precision.

Both DBC signals and `J1939SpnDefinition` support the same [physical and indicator writes](#changing-engine-speed).

## Network discovery

For a silent listener, use `J1939Network.Listen(service)` with an existing
`ICanBusService`. It opens no node, sends no requests and never answers one.
It can see other participants on the same host, including their TX echoes.

To scan as well, attach the observer to a node opened by `J1939Node.Open`.
The observer excludes that node's NAME. The node still arbitrates claims
and answers requests as usual. Its `AddressClaimChanged` event describes
its own address and `MessageReceived` still delivers requests.

```csharp
using var network = J1939Network.Observe(node);
network.DeviceChanged += (_, change) =>
{
    var device = change.Device;
    string address = device.Address?.ToString("X2") ?? "Cannot Claim";
    string previous = change.Previous is null ? "new" :
        change.Previous.Address?.ToString("X2") ?? "Cannot Claim";
    Console.WriteLine($"{device.Name}  {previous} -> {address}");
    foreach (var other in change.ConflictingNames)
        Console.WriteLine($"  {other} also claimed {address}");
};

// The node must have completed ClaimAddressAsync before an active scan.
var devices = await network.DiscoverAsync(TimeSpan.FromSeconds(1), cancellationToken);
foreach (var device in devices)
    Console.WriteLine($"{device.Name}  {device.Address?.ToString("X2") ?? "Cannot Claim"}  {device.LastSeen:O}");

// Keep the observer alive for as long as you want to follow changes.
var allObserved = network.GetSnapshot();
```

`DiscoverAsync` sends one global Request (PGN 59904, DA `FF`, bytes
`00 EE 00`). It collects claims from the start of the driver call through
the chosen window after driver acceptance. Waiting for the TX echo never
extends the window. For a service without transmit timestamps, the window
starts when the observer issues the request. This includes immediate replies
and unsolicited claims, which carry no request identifier. Each scan
returns the last observation per NAME in that interval, or an empty list
if nobody replied. Run one scan at a time per observer. Cancellation or
a failed send ends the scan and leaves passive observation running.
Disposing the observer releases its subscription and stops any active
scan. The caller retains ownership of the node or bus service.

`GetSnapshot()` includes every NAME heard since observation began. Each
valid global Address Claimed (PGN 60928) updates the entry and its UTC
`LastSeen` time when the observer reads it. Cannot Claim (SA `FE`) sets
`Address` to `null`. Other PGNs leave the timestamp unchanged. Entries
never expire, so a last claim alone cannot establish current reachability.

`DeviceChanged` reports first sightings and address changes in order on
the thread pool. Repeated claims at the same address only refresh the
snapshot. During a conflict both NAMEs retain their last advertised
address. `ConflictingNames` lists the other participants last seen there.
A move or Cannot Claim removes the old association immediately.

## Status

**1.3.0 is the first stable release**: from 1.3.0 on the public API follows SemVer, so a breaking
change costs a major version. 1.0.0 – 1.2.3 were published as stable before the API had been reviewed
against the specifications; they are unlisted and deprecated on nuget.org and should not be used. See
[Versioning](https://github.com/dborgards/CanKit.Pro/blob/main/docs/decisions/0001-versioning-and-api-stability.md).

## What is validated, and what is not

**Validated:** PGN send and receive, SPN extraction and its indicator values, address claiming and its fallback, network discovery, Request-PGN and periodic sends, by the test suite in `tests/CanKit.Pro.Tests`, between nodes of this implementation over `CanKit.Adapter.Virtual`, directly or through a controllable bus double.

The separate [SocketCAN interoperability tests](https://github.com/dborgards/CanKit.Pro/tree/main/tools/CanKit.Pro.J1939Interop) run against the Linux kernel J1939 stack on `vcan`. They check address ownership with either NAME winning, fallback and Cannot Claim, and discovery in both directions.

**Not validated:** Physical CAN timing and arbitration, interoperability with hardware ECUs or SAE J1939/82 conformance.

**Not supported: PCAN in Echo mode.** Measured on a PCAN USB Pro FD, the adapter delivers the node's own frames in Echo mode without the echo flag ([#249](https://github.com/dborgards/CanKit.Pro/issues/249), filed upstream as [pkuyo/CanKit#71](https://github.com/pkuyo/CanKit/issues/71)). In Echo mode `CanBusService` confirms a send only by a flagged echo, so the confirmation of every Address Claim times out and every `ClaimAddressAsync` faults with `J1939NodeException`. This stays so until RawCan can match an echo that is not flagged.

## Install

```bash
dotnet add package CanKit.Pro.J1939

# plus a CanKit adapter for the hardware you actually talk to, e.g.
dotnet add package CanKit.Adapter.Virtual   # loopback, no hardware
```

Dependencies: `CanKit.Abstractions`, `CanKit.Pro.Actor`, `CanKit.Pro.Addressing`, `CanKit.Pro.J1939Tp`, `CanKit.Pro.RawCan`, `CanKit.Pro.Reliability`.

Part of [CanKit.Pro](https://github.com/dborgards/CanKit.Pro) — higher CAN protocol layers
built **on top of** [CanKit](https://github.com/pkuyo/CanKit), which is consumed as a NuGet
package rather than forked.

## License

MIT — see [LICENSE](https://github.com/dborgards/CanKit.Pro/blob/main/LICENSE).
CanKit itself is a separate project licensed under Apache-2.0; see
[THIRD-PARTY-NOTICES.md](https://github.com/dborgards/CanKit.Pro/blob/main/THIRD-PARTY-NOTICES.md).
