using System;

namespace CanKit.Pro.J1939;

/// <summary>A fixed little-endian DBC signal. The optional SPN is scoped to its message.</summary>
public sealed class J1939DbcSignal
{
    // The codec only uses the layout. Never expose or register a placeholder SPN.
    private readonly J1939SpnDefinition _codec;

    /// <summary>Creates a signal from DBC layout metadata. Start bit zero is the LSB of byte zero.</summary>
    public J1939DbcSignal(string name, int startBit, int bitLength, bool isSigned,
        double factor, double offset, string unit, int? spn = null)
    {
        StartBit = startBit;
        Spn = spn;
        _codec = new J1939SpnDefinition(spn.GetValueOrDefault(), name, 0, startBit / 8, startBit % 8,
            bitLength, factor, offset, unit, isSigned);
    }

    /// <summary>Original signal identifier.</summary>
    public string Name => _codec.Name;
    /// <summary>Absolute bit offset from the beginning of the payload.</summary>
    public int StartBit { get; }
    /// <summary>Field width in bits.</summary>
    public int BitLength => _codec.BitLength;
    /// <summary>Whether the field uses two's complement.</summary>
    public bool IsSigned => _codec.IsSigned;
    /// <summary>Physical units per raw increment.</summary>
    public double Factor => _codec.Resolution;
    /// <summary>Physical value at raw zero.</summary>
    public double Offset => _codec.Offset;
    /// <summary>Physical unit as declared by the DBC.</summary>
    public string Unit => _codec.Unit;
    /// <summary>Explicit SPN assignment, or null if absent.</summary>
    public int? Spn { get; }

    /// <summary>Extracts a measurement or J1939 indicator, retaining the exact wire bits.</summary>
    public J1939SpnValue Extract(ReadOnlySpan<byte> payload) => _codec.Extract(payload);

    /// <inheritdoc cref="J1939SpnDefinition.Write"/>
    public void Write(Span<byte> payload, double value) => _codec.Write(payload, value);

    /// <inheritdoc cref="J1939SpnDefinition.WriteIndicator"/>
    public void WriteIndicator(Span<byte> payload, J1939SpnValueKind kind) => _codec.WriteIndicator(payload, kind);

    /// <inheritdoc cref="J1939SpnDefinition.WriteRaw"/>
    public void WriteRaw(Span<byte> payload, ulong raw) => _codec.WriteRaw(payload, raw);
}
