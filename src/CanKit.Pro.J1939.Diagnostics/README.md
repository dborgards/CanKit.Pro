# CanKit.Pro.J1939.Diagnostics

Decode active faults (DM1, PGN 65226 or `0xFECA`) and previously active faults
(DM2, PGN 65227 or `0xFECB`) from a `J1939Message`. The decoder works offline
and in a node's receive handler. It keeps no state between messages.

```bash
dotnet add package CanKit.Pro.J1939.Diagnostics
```

## Monitor DM1

Given an open `IJ1939Node node`, subscribe once. The node delivers single frames
and reassembled transport messages through the same event.

```csharp
using CanKit.Pro.J1939;
using CanKit.Pro.J1939.Diagnostics;

node.MessageReceived += (_, message) =>
{
    if (message.Pgn != (uint)J1939DiagnosticMessageType.Dm1) return;
    if (!J1939Diagnostics.TryDecode(message, out var report))
    {
        Console.WriteLine($"Invalid DM1 from {message.SourceAddress:X2}");
        return;
    }

    var mil = report.MalfunctionIndicator;
    Console.WriteLine($"{report.SourceAddress:X2}  MIL {mil.Status}  {mil.FlashStatus}");
    if (report.TroubleCodes.Count == 0) Console.WriteLine("No active DTCs");
    foreach (var dtc in report.TroubleCodes)
        Console.WriteLine(dtc.Spn is { } spn
            ? $"SPN {spn}  FMI {dtc.Fmi}  OC {dtc.OccurrenceCount?.ToString() ?? "unknown"}"
            : $"Legacy DTC 0x{dtc.Raw:X8}, ambiguous SPN");
};
```

`SourceAddress` belongs to this report. Addresses can change during operation.
Keep reports from different ECUs separate and use NAME for longer-term tracking.

## Ask one ECU for DM2

Run the [virtual J1939 quickstart](https://github.com/dborgards/CanKit.Pro/tree/main/samples/CanKit.Pro.Sample.J1939Quickstart)
from the repository root. Part E shows a passive DM1, a directed request to
address `0x40` and four possible outcomes.

```bash
dotnet run --project samples/CanKit.Pro.Sample.J1939Quickstart -- --pro
```

| Outcome | Meaning |
| --- | --- |
| Valid DM2 with codes | These faults were previously active. |
| Valid DM2 with an empty list | The ECU reports no previously active faults. Current faults are a separate question. |
| NACK | The ECU declined the request. |
| Timeout or malformed DM2 | The fault history is unknown. |

After claiming a tester address, use `RequestAsync` from `CanKit.Pro.J1939`.
Only a decoded data reply can establish how many faults the ECU reported.

```csharp
try
{
    var reply = await node.RequestAsync(pgn: 0xFECB, destinationAddress: 0x40,
        timeout: TimeSpan.FromSeconds(1), cancellationToken: ct);
    if (reply.Kind == J1939ResponseKind.Nack)
        Console.WriteLine("The ECU declined the DM2 request");
    else if (reply.Kind != J1939ResponseKind.Data)
        Console.WriteLine($"DM2 acknowledgement {reply.Kind}, history unknown");
    else if (J1939Diagnostics.TryDecode(reply.Message, out var report))
        Console.WriteLine($"Previously active faults reported by the ECU = {report.TroubleCodes.Count}");
    else
        Console.WriteLine("Invalid DM2 payload, history unknown");
}
catch (J1939RequestTimeoutException)
{
    Console.WriteLine("DM2 timed out, history unknown");
}
```

The node matches the sender, destination and PGN, including the recipient
and referenced PGN of an acknowledgement. J1939 has no transaction ID, so a
matching periodic broadcast or late reply can satisfy the current request.

## Wire format and validation

The reference edition is [SAE J1939/73_202208, Application Layer – Diagnostics](https://www.sae.org/standards/content/j1939/73_202208/).
The supported subset is DM1 and DM2 on classic J1939. Fault clearing and
other diagnostic messages are outside this package.

- Byte one carries lamp status and byte two carries flash status. In each byte
  the two-bit pairs run from most to least significant in the order Malfunction
  Indicator, Red Stop, Amber Warning, Protect. Each field is reported independently.
- For CM = 0 (version 4), the first two DTC bytes are the low 16 SPN bits,
  little-endian. The third byte holds the remaining three SPN bits above the
  five FMI bits. The last byte contains CM in the top bit and the occurrence
  count in the low seven. Count 127 maps to `null`, while zero stays zero.
- For CM = 1, versions 1–3 cannot be distinguished from CM alone.
  `ConversionMethod` is `AmbiguousLegacy` and `Spn` is `null`. Use the ECU's
  documentation and `Raw` (four bytes as a little-endian word) to interpret
  the original code. `RawPayload` snapshots the entire application payload.
- A single frame must have eight bytes. After the lamp bytes come one DTC and
  two `FF` padding bytes. Only `00 00 00 00` in this DTC slot means no faults.
  For example, `00 FF 00 00 00 00 FF FF` yields a valid empty report.
- A reassembled TP payload contains the two lamp bytes and at least two
  complete DTCs, within the 1785-byte transport limit. The node has already
  removed TP packet padding. Pass the application payload directly.

`TryDecode` returns `false` and a null report for an unrelated PGN, bad length,
incorrect padding, an all-`FF` DTC slot or a zero marker among multiple codes.
Discard the whole invalid report. A truncated update must never clear a
previously observed fault.
