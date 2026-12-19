namespace CanKit.Pro.J1939.Diagnostics;

/// <summary>SPN conversion method (CM), bit 7 of the fourth DTC byte.</summary>
public enum J1939ConversionMethod : byte
{
    /// <summary>Version 4, with a 19-bit SPN.</summary>
    Version4 = 0,
    /// <summary>Versions 1, 2 and 3 share this bit value. The ECU's format is needed to interpret the SPN.</summary>
    AmbiguousLegacy = 1,
}

/// <summary>One four-byte diagnostic trouble code from a DM1 or DM2.</summary>
public readonly struct J1939Dtc
{
    internal J1939Dtc(uint raw) => Raw = raw;

    /// <summary>All four wire bytes as a little-endian word, first byte in bits 0–7.</summary>
    public uint Raw { get; }

    /// <summary>The SPN conversion method as indicated by the ECU.</summary>
    public J1939ConversionMethod ConversionMethod => (J1939ConversionMethod)(Raw >> 31);

    /// <summary>
    /// Suspect parameter number for version 4, or <c>null</c> for an ambiguous legacy DTC.
    /// The low 16 bits occupy the first two bytes and the high three occupy bits 5–7 of byte three.
    /// </summary>
    public uint? Spn => ConversionMethod == J1939ConversionMethod.Version4
        ? (Raw & 0xFFFF) | ((Raw >> 5) & 0x70000)
        : null;

    /// <summary>Failure mode identifier, the low five bits of the third byte.</summary>
    public byte Fmi => (byte)((Raw >> 16) & 0x1F);

    /// <summary>Occurrence count (0–126), or <c>null</c> for the unavailable code 127.</summary>
    public byte? OccurrenceCount
    {
        get
        {
            var count = (byte)((Raw >> 24) & 0x7F);
            return count == 0x7F ? null : count;
        }
    }
}
