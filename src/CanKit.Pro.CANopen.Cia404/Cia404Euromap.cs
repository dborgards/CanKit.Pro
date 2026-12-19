using System;
using System.Collections.Generic;
using System.IO;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>A measuring interval in object 61E4h.</summary>
public readonly record struct Cia404MeasuringRange(int Start, int End);

/// <summary>Sensor types sharing the same measuring intervals.</summary>
public readonly record struct Cia404RangeGroup(uint SensorTypes, IReadOnlyList<Cia404MeasuringRange> Ranges);

/// <summary>EUROMAP 75 identification, object 6E00h.</summary>
public readonly record struct Cia404EuromapIdentity(byte Profile, byte Index, byte Version)
{
    /// <summary>Parses an amplifier (1) or alarm (2) profile code.</summary>
    public static Cia404EuromapIdentity Parse(uint value)
    {
        var result = new Cia404EuromapIdentity((byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24));
        if ((byte)value != 0x4B || result.Profile is not (1 or 2) || result.Version == 0)
            throw new InvalidDataException("Invalid EUROMAP 75 identity.");
        return result;
    }
}

/// <summary>EUROMAP measuring range domain, CiA 404-2 Table 18.</summary>
public static class Cia404Euromap
{
    /// <summary>Reads all groups, rejecting empty lists, truncation and trailing bytes.</summary>
    public static IReadOnlyList<Cia404RangeGroup> DecodeRanges(byte[] domain)
    {
        if (domain is null) throw new ArgumentNullException(nameof(domain));
        using var reader = new BinaryReader(new MemoryStream(domain, writable: false));
        int Count()
        {
            int count = reader.ReadByte();
            if (count == 0) throw new InvalidDataException("Expected a non-empty range list.");
            return count;
        }
        try
        {
            var groups = new Cia404RangeGroup[Count()];
            for (int i = 0; i < groups.Length; i++)
            {
                uint mask = reader.ReadUInt32();
                var ranges = new Cia404MeasuringRange[Count()];
                for (int j = 0; j < ranges.Length; j++) ranges[j] = new(reader.ReadInt32(), reader.ReadInt32());
                groups[i] = new(mask, Array.AsReadOnly(ranges));
            }
            if (reader.BaseStream.Position != domain.Length) throw new InvalidDataException("Trailing measuring range data.");
            return Array.AsReadOnly(groups);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated measuring range data.", ex);
        }
    }
}
