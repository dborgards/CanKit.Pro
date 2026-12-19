using System;

namespace CanKit.Pro.J1939;

/// <summary>
/// Describes one Suspect Parameter Number (SPN) from a J1939 parameter group: where the
/// field sits in the PGN payload and how to scale the raw value to a physical one
/// (SAE J1939-71 §5.1.3). Used by <see cref="J1939SpnCatalog"/> to decode SPNs by number
/// instead of by hand-written offsets (FR-J1939-002 convenience layer).
/// </summary>
/// <param name="Spn">The SPN number (SAE J1939-71).</param>
/// <param name="Name">Human-readable parameter name.</param>
/// <param name="Pgn">PGN that carries the SPN (informational; the same SPN can in principle
/// appear in more than one PGN — decode works on any payload).</param>
/// <param name="ByteOffset">Zero-based byte index of the field's first byte in the payload.</param>
/// <param name="StartBit">Zero-based bit index within <paramref name="ByteOffset"/> (0 = LSB).</param>
/// <param name="BitLength">Field size in bits (1..64).</param>
/// <param name="Resolution">Physical units per raw increment (scale factor).</param>
/// <param name="Offset">Physical value at raw 0.</param>
/// <param name="Unit">Physical unit string (e.g. "rpm", "km/h", "%").</param>
/// <param name="IsSigned">Whether the raw field is two's-complement signed (a signed SAE J1939-71
/// SLOT). Defaults to <see langword="false"/>; most SPNs are unsigned and express a negative
/// physical range through <paramref name="Offset"/> instead.</param>
public sealed record J1939SpnDefinition(
    int Spn,
    string Name,
    uint Pgn,
    int ByteOffset,
    int StartBit,
    int BitLength,
    double Resolution,
    double Offset,
    string Unit,
    bool IsSigned = false)
{
    /// <summary>
    /// Decodes this SPN from a received PGN payload: <c>physical = raw × Resolution + Offset</c>
    /// for a measurement, or the SAE J1939-71 §5.1.1 indicator the field carries instead
    /// ("not available", "error", reserved, parameter-specific).
    /// </summary>
    public J1939SpnValue Extract(ReadOnlySpan<byte> payload)
        => J1939Spn.Extract(payload, ByteOffset, StartBit, BitLength, Resolution, Offset, IsSigned);

    /// <summary>
    /// Writes a measurement, rounding <c>(value - Offset) / Resolution</c> to the nearest
    /// integer with midpoint ties away from zero. The rounded integer must fit the field
    /// and decode as a finite measurement. Failure leaves the payload unchanged.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Invalid field, non-finite value or
    /// scaling, zero resolution, overflow, or a result in an indicator range.</exception>
    /// <remarks>Use <see cref="WriteRaw"/> for exact integers beyond double precision.</remarks>
    public void Write(Span<byte> payload, double value)
    {
        ulong mask = FieldMask();
        // Reject both signed zeros. Even the smallest nonzero scale can encode a measurement.
        if (!IsFinite(Resolution) || Resolution.Equals(0d))
            throw new ArgumentOutOfRangeException(nameof(Resolution), "Resolution must be finite and nonzero.");
        if (!IsFinite(Offset))
            throw new ArgumentOutOfRangeException(nameof(Offset), "Offset must be finite.");
        if (!IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Measurement must be finite.");

        double rounded = Math.Round((value - Offset) / Resolution, MidpointRounding.AwayFromZero);
        // Powers of two are exact at every width. Comparing against (double)long.MaxValue
        // or (double)ulong.MaxValue would admit the first integer that overflows the cast.
        double limit = Math.Pow(2, IsSigned ? BitLength - 1 : BitLength);
        if (rounded < (IsSigned ? -limit : 0) || rounded >= limit)
            throw new ArgumentOutOfRangeException(nameof(value), "Measurement exceeds the SPN field.");

        ulong raw = IsSigned ? unchecked((ulong)(long)rounded) & mask : (ulong)rounded;
        var decoded = J1939Spn.FromRaw(raw, BitLength, Resolution, Offset, IsSigned);
        if (!decoded.TryGetValue(out double physical) || !IsFinite(physical))
            throw new ArgumentOutOfRangeException(nameof(value), "SPN would decode as an indicator or overflow.");

        J1939Spn.WriteRaw(payload, ByteOffset, StartBit, BitLength, raw);
    }

    /// <summary>
    /// Writes the highest raw code for the requested indicator, for example 0xFFFF for
    /// unsigned 16-bit Not Available. Scaling does not apply to indicators.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Invalid field or no such indicator
    /// for this width and signedness. The payload is unchanged.</exception>
    public void WriteIndicator(Span<byte> payload, J1939SpnValueKind kind)
    {
        // Walk just the indicator bands (at most five). Classify decides which bands
        // exist, including the narrower fields that have two indicators or none.
        ulong raw = FieldMask() >> (IsSigned ? 1 : 0);
        ulong step = 1UL << Math.Max(0, BitLength - 8);
        for (; ; raw -= step)
        {
            var candidate = J1939Spn.Classify(raw, BitLength, IsSigned);
            if (candidate == J1939SpnValueKind.Valid) break;
            if (candidate == kind)
            {
                J1939Spn.WriteRaw(payload, ByteOffset, StartBit, BitLength, raw);
                return;
            }
        }
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such indicator for this SPN.");
    }

    /// <summary>Writes an exact, right-aligned bit pattern, including indicators and
    /// two's-complement patterns. No scaling or classification is applied.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Invalid field or bits outside the
    /// field width. The payload is unchanged.</exception>
    public void WriteRaw(Span<byte> payload, ulong raw)
    {
        if (raw > FieldMask()) throw new ArgumentOutOfRangeException(nameof(raw));
        J1939Spn.WriteRaw(payload, ByteOffset, StartBit, BitLength, raw);
    }

    private ulong FieldMask()
    {
        if (BitLength is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(BitLength));
        return ulong.MaxValue >> (64 - BitLength);
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
