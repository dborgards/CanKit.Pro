using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace CanKit.Pro.J1939.Diagnostics;

/// <summary>Stateless SAE J1939-73 DM1 and DM2 decoder for direct and reassembled messages.</summary>
public static class J1939Diagnostics
{
    /// <summary>Decodes a complete DM1 or DM2 from <see cref="IJ1939Node.MessageReceived"/> or a capture.</summary>
    /// <param name="message">Application message with transport framing and TP padding removed.</param>
    /// <param name="report">A snapshot on success, otherwise <c>null</c>.</param>
    /// <returns>
    /// <c>false</c> for other PGNs, malformed lengths, invalid padding, all-ones DTCs or a
    /// no-DTC marker mixed with other entries. No partial report is returned.
    /// </returns>
    /// <remarks>
    /// A single frame has two lamp bytes, one DTC (all zero for no faults) and two FF bytes.
    /// A TP payload has two lamp bytes followed by two or more complete four-byte DTCs.
    /// Legacy CM=1 entries retain their raw bits and have no inferred SPN.
    /// </remarks>
    public static bool TryDecode(J1939Message message, [NotNullWhen(true)] out J1939DiagnosticReport? report)
    {
        report = null;
        var type = (J1939DiagnosticMessageType)message.Pgn;
        if (type is not (J1939DiagnosticMessageType.Dm1 or J1939DiagnosticMessageType.Dm2))
            return false;

        const int lampBytes = 2;
        const int dtcBytes = 4;
        const int maxTpBytes = 255 * 7;
        int length = message.Payload.Length;
        if (length != 8 && (length < 10 || length > maxTpBytes || (length - lampBytes) % dtcBytes != 0))
            return false;

        var payload = message.Payload.ToArray();
        if (length == 8 && (payload[6] != 0xFF || payload[7] != 0xFF))
            return false;

        int count = (length - lampBytes) / dtcBytes;
        var codes = new J1939Dtc[count];
        for (int i = 0; i < count; i++)
        {
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(lampBytes + i * dtcBytes));
            if (raw == uint.MaxValue)
                return false;
            if (raw == 0)
            {
                if (count != 1)
                    return false;
                codes = Array.Empty<J1939Dtc>();
                break;
            }
            codes[i] = new J1939Dtc(raw);
        }

        report = new J1939DiagnosticReport(type, message.SourceAddress, payload, codes);
        return true;
    }
}
