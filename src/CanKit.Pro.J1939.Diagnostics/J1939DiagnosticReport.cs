using System;
using System.Collections.Generic;

namespace CanKit.Pro.J1939.Diagnostics;

/// <summary>Supported SAE J1939-73 diagnostic messages, numbered by PGN.</summary>
public enum J1939DiagnosticMessageType : uint
{
    /// <summary>Active diagnostic trouble codes (65226).</summary>
    Dm1 = 0xFECA,
    /// <summary>Previously active diagnostic trouble codes (65227).</summary>
    Dm2 = 0xFECB,
}

/// <summary>One complete report from a single ECU. A DM2 does not describe current faults.</summary>
public sealed class J1939DiagnosticReport
{
    internal J1939DiagnosticReport(J1939DiagnosticMessageType type, byte sourceAddress,
        byte[] payload, J1939Dtc[] codes)
    {
        MessageType = type;
        SourceAddress = sourceAddress;
        RawPayload = payload;
        MalfunctionIndicator = new(payload[0], payload[1], 6);
        RedStop = new(payload[0], payload[1], 4);
        AmberWarning = new(payload[0], payload[1], 2);
        Protect = new(payload[0], payload[1], 0);
        TroubleCodes = Array.AsReadOnly(codes);
    }

    /// <summary>DM1 (active) or DM2 (previously active).</summary>
    public J1939DiagnosticMessageType MessageType { get; }

    /// <summary>Source address of the reporting ECU at reception.</summary>
    public byte SourceAddress { get; }

    /// <summary>Snapshot of the original application payload, including single-frame padding.</summary>
    public ReadOnlyMemory<byte> RawPayload { get; }

    /// <summary>Malfunction indicator lamp (MIL).</summary>
    public J1939DiagnosticLamp MalfunctionIndicator { get; }

    /// <summary>Red stop lamp (RSL).</summary>
    public J1939DiagnosticLamp RedStop { get; }

    /// <summary>Amber warning lamp (AWL).</summary>
    public J1939DiagnosticLamp AmberWarning { get; }

    /// <summary>Protect lamp (PL).</summary>
    public J1939DiagnosticLamp Protect { get; }

    /// <summary>DTCs in wire order. Empty only for an explicit no-DTC report of this type.</summary>
    public IReadOnlyList<J1939Dtc> TroubleCodes { get; }
}
