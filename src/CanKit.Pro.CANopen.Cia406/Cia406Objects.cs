using System;
using System.IO;
using CanKit.Pro.CANopen.Application;
using static CanKit.Pro.CANopen.OdDataType;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>One unshifted application entry, including transport access from 406-C Annex A.</summary>
public sealed class Cia406ObjectDefinition
{
    internal Cia406ObjectDefinition(ushort index, byte subindex, string name, OdDataType type, bool writable, bool pdo, bool srdo)
    {
        Index = index;
        Subindex = subindex;
        Name = name;
        DataType = type;
        Access = writable ? OdAccess.ReadWrite : OdAccess.ReadOnly;
        PdoMappable = pdo;
        SrdoMappable = srdo;
    }

    /// <summary>Index relative to logical device zero.</summary>
    public ushort Index { get; }
    /// <summary>Zero for a scalar or the highest supported subindex of an array.</summary>
    public byte Subindex { get; }
    /// <summary>Application parameter name.</summary>
    public string Name { get; }
    /// <summary>Wire type including the signed representation of linear measurements.</summary>
    public OdDataType DataType { get; }
    /// <summary>Profile access. A description or the device can impose additional restrictions.</summary>
    public OdAccess Access { get; }
    /// <summary>Whether this entry can carry process data over a PDO.</summary>
    public bool PdoMappable { get; }
    /// <summary>Whether this entry carries Safety process data.</summary>
    public bool SrdoMappable { get; }

    internal byte[] ForDownload(long value)
    {
        if (Access != OdAccess.ReadWrite || Index is >= 0x6100 and <= 0x61FF)
            throw new InvalidOperationException("The encoder peer only writes ordinary writable parameters.");
        // 600Ah uses the full unsigned width. The common codec carries its bits in a long.
        if (Index == 0x600A) return CanOpenValueCodec.Encode(DataType, value);
        if (!CanOpenValueCodec.IsInRange(DataType, value) || (Index == 0x6003 && value > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(value));
        return CanOpenValueCodec.Encode(DataType, value);
    }

    internal long Decode(byte[] bytes)
    {
        long value = CanOpenValueCodec.Decode(DataType, bytes);
        if (Index == 0x600A) return value;
        if ((DataType == Unsigned64 && value < 0) || (Index == 0x6004 && value > int.MaxValue))
            throw new InvalidDataException("Encoder value outside the supported positive range.");
        return value;
    }
}

/// <summary>CiA 406-B application dictionary. Resolve channels on demand, without allocating
/// all 254 channels of every CAM, measurement and diagnostic array.</summary>
public static class Cia406Objects
{
    /// <summary>Resolves an entry. Use linear for encoder types 06h through 0Ah.</summary>
    public static Cia406ObjectDefinition Get(ushort index, byte subindex = 0, bool linear = false)
        => Find(index, subindex, linear) ?? throw new ArgumentOutOfRangeException(nameof(subindex),
            $"Unknown CiA 406 entry {index:X4}h:{subindex:X2}.");

    /// <summary>Returns null for an unassigned index or subindex.</summary>
    public static Cia406ObjectDefinition? Find(ushort index, byte subindex = 0, bool linear = false)
    {
        var normal = linear ? Integer32 : Unsigned32;
        var wide = linear ? Integer64 : Unsigned64;
        Cia406ObjectDefinition Entry(string name, OdDataType type, bool rw = false, bool pdo = false, bool srdo = false)
            => new(index, subindex, name, type, rw, pdo, srdo);
        Cia406ObjectDefinition? ArrayEntry(string name, OdDataType type, bool rw = false, bool pdo = false,
            int max = 254, bool srdo = false) => subindex == 0 ? Entry("Highest subindex", Unsigned8)
                : subindex <= max ? Entry(name, type, rw, pdo, srdo) : null;

        if (subindex == 255) return null;
        switch (index)
        {
            case 0x6005: return ArrayEntry("Linear step", Unsigned32, true, max: 4);
            case 0x6010: return ArrayEntry("Sensor preset", Integer32, true);
            case 0x6020: return ArrayEntry("Sensor position", Integer32, pdo: true);
            case 0x6030: return ArrayEntry("Speed", Integer16, pdo: true);
            case 0x6040: return ArrayEntry("Acceleration", Integer16, pdo: true);
            case 0x6050: return ArrayEntry("Jerk", Integer16, pdo: true);
            case 0x6031 or 0x6041 or 0x6051:
                return subindex switch
                {
                    0 => Entry("Highest subindex", Unsigned8),
                    1 => Entry("Position source", Unsigned8, true),
                    2 => Entry("Integration time", Unsigned16, true, true),
                    3 => Entry("Multiplier", Unsigned16, true, true),
                    4 => Entry("Divider", Unsigned16, true, true),
                    _ => null,
                };
            case 0x6100 or 0x6101:
                return subindex switch
                {
                    0 => Entry("Highest subindex", Unsigned8),
                    1 => Entry("Safety direction", Unsigned16, true),
                    2 => Entry("Safety preset", Unsigned32, true),
                    3 => Entry("Safety high-resolution preset", Unsigned64, true),
                    4 when index == 0x6101 => Entry("Safety speed source", Unsigned8, true),
                    5 when index == 0x6101 => Entry("Safety integration time", Unsigned16, true),
                    6 when index == 0x6101 => Entry("Safety multiplier", Unsigned16, true),
                    7 when index == 0x6101 => Entry("Safety divider", Unsigned16, true),
                    _ => null,
                };
            case 0x6102: return ArrayEntry("Safety sensor preset", Integer32, true);
            case 0x6120 or 0x6121: return ArrayEntry("Safety position byte", Unsigned8, max: 4, srdo: true);
            case 0x6122 or 0x6123: return ArrayEntry("Safety high-resolution byte", Unsigned8, max: 8, srdo: true);
            case 0x6124 or 0x6125: return ArrayEntry("Safety speed byte", Integer8, max: 2, srdo: true);
            case 0x6126 or 0x6127: return ArrayEntry("Safety sensor speed", Integer16, srdo: true);
            case 0x6128 or 0x6129: return ArrayEntry("Safety sensor position", Integer32, srdo: true);
            case >= 0x612A and <= 0x612D: return ArrayEntry("Safety sensor byte", Integer8, srdo: true);
            case 0x61FF: return ArrayEntry("Safety application signature", Unsigned16, true, max: 2);
            case 0x6300: return ArrayEntry("Cam state", Unsigned8, pdo: true);
            case 0x6301: return ArrayEntry("Cam enable", Unsigned8, true, true);
            case 0x6302: return ArrayEntry("Cam polarity", Unsigned8, true, true);
            case >= 0x6310 and <= 0x6367 when (index & 15) < 8:
                int group = (index >> 4) & 15;
                string field = group is 1 or 4 ? "low limit" : group is 2 or 5 ? "high limit" : "hysteresis";
                return ArrayEntry($"Cam {(index & 15) + 1} {field}", group is 3 or 6 ? Unsigned16 : group < 3 ? Integer32 : Integer64, true);
            case 0x6400 or 0x6410: return ArrayEntry("Area state", Unsigned8, pdo: true);
            case 0x6401 or 0x6411: return ArrayEntry("Work area low limit", index == 0x6401 ? Integer32 : Integer64);
            case 0x6402 or 0x6412: return ArrayEntry("Work area high limit", index == 0x6402 ? Integer32 : Integer64);
            case 0x650A: return ArrayEntry("Module identification", Integer32, max: 3);
            case 0x650C: return ArrayEntry("Sensor offset", Integer32);
            case 0x650F: return ArrayEntry("High-resolution offset", Integer64);
        }
        if (subindex != 0) return null;
        return index switch
        {
            0x6000 => Entry("Operating parameters", Unsigned16, true),
            0x6001 => Entry("Units per revolution", Unsigned32, true),
            0x6002 => Entry("Measuring range", Unsigned32, true),
            0x6003 => Entry("Preset", normal, true),
            0x6004 => Entry("Position", normal, pdo: true),
            0x6008 => Entry("High-resolution position", wide, pdo: true),
            0x6009 => Entry("High-resolution preset", wide, true),
            0x600A => Entry("High-resolution range", Unsigned64, true),
            0x600B => Entry("Raw high-resolution position", wide, pdo: true),
            0x600C => Entry("Raw position", normal, pdo: true),
            0x61FE => Entry("Safety application configuration valid", Unsigned8, true),
            0x6200 => Entry("DS406 cyclic timer", Unsigned16, true),
            0x6500 => Entry("Operating status", Unsigned16),
            0x6501 => Entry("Physical resolution", Unsigned32),
            0x6502 => Entry("Revolutions", Unsigned32),
            0x6503 => Entry("Alarms", Unsigned16, pdo: true),
            0x6504 => Entry("Supported alarms", Unsigned16),
            0x6505 => Entry("Warnings", Unsigned16, pdo: true),
            0x6506 => Entry("Supported warnings", Unsigned16),
            0x6507 => Entry("Profile and software version", Unsigned32),
            0x6508 => Entry("Operating time", Unsigned32),
            0x6509 => Entry("Offset", Integer32),
            0x650B => Entry("Serial number", Unsigned32),
            0x650D => Entry("Absolute accuracy", Unsigned8),
            0x650E => Entry("Device capability", Unsigned16),
            0x6510 => Entry("High-resolution revolutions", Unsigned40),
            0x67FF => Entry("Logical device type", Unsigned32),
            _ => null,
        };
    }
}
