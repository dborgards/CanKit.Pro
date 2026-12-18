using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>Mapping direction in the generic drive profile, relative to the drive.</summary>
public enum Cia402PdoAccess
{
    /// <summary>No PDO mapping specified.</summary>
    None,
    /// <summary>Received by the drive.</summary>
    Rpdo,
    /// <summary>Transmitted by the drive.</summary>
    Tpdo,
}

/// <summary>One resolved entry of a variable, array or record, in axis zero.</summary>
public readonly record struct Cia402Entry(
    ushort Index, byte Subindex, OdDataType DataType, OdAccess Access, Cia402PdoAccess PdoAccess)
{
    internal CanOpenObjectAddress Address(int axis) => new(CanOpenLogicalDeviceAddressing.Index(axis, Index), Subindex);

    internal byte[] Encode(long value)
    {
        if (DataType == OdDataType.VisibleString) throw new NotSupportedException("Use raw access for a string.");
        if (!CanOpenValueCodec.IsInRange(DataType, value)) throw new ArgumentOutOfRangeException(nameof(value));
        return CanOpenValueCodec.Encode(DataType, value);
    }
}

/// <summary>A CiA 402 object. Use <see cref="Entry"/> to resolve types, access and mapping
/// for the individual fields, including count entries and heterogeneous records.</summary>
public sealed class Cia402ObjectDefinition
{
    private readonly OdDataType _type;
    private readonly OdAccess _access;
    private readonly Cia402PdoAccess _mapping;

    internal Cia402ObjectDefinition(ushort index, string name, OdDataType type, OdAccess access, Cia402PdoAccess mapping,
        byte highest = 0)
    {
        Index = index;
        Name = name;
        HighestSubindex = highest;
        _type = type;
        _access = access;
        _mapping = mapping;
    }

    /// <summary>Index in logical device zero.</summary>
    public ushort Index { get; }

    /// <summary>Profile object name.</summary>
    public string Name { get; }

    /// <summary>Maximum defined sub-index. A device may implement fewer elements.</summary>
    public byte HighestSubindex { get; }

    /// <summary>Resolves the wire format of one field. TIME_OF_DAY (6406h) uses its six raw bytes
    /// as Unsigned48. For the delta time fields Table 5 specifies Integer16.</summary>
    public Cia402Entry Entry(byte subindex = 0)
    {
        if (subindex > HighestSubindex) throw new ArgumentOutOfRangeException(nameof(subindex));
        if (HighestSubindex != 0 && subindex == 0)
            return new(Index, 0, OdDataType.Unsigned8, Index == 0x60E3 ? OdAccess.ReadWrite : OdAccess.ReadOnly, Cia402PdoAccess.None);

        var type = Index switch
        {
            0x6048 or 0x6049 or 0x604A => subindex == 1 ? OdDataType.Unsigned32 : OdDataType.Integer16,
            0x60C2 when subindex == 2 => OdDataType.Integer8,
            0x60C4 when subindex <= 2 => OdDataType.Unsigned32,
            0x60C4 when subindex == 4 => OdDataType.Unsigned16,
            _ => _type,
        };
        if (Index != 0x60C4) return new(Index, subindex, type, _access, _mapping);

        var access = subindex switch { 1 => OdAccess.ReadOnly, 5 or 6 => OdAccess.WriteOnly, _ => OdAccess.ReadWrite };
        return new(Index, subindex, type, access, subindex == 1 ? Cia402PdoAccess.None : Cia402PdoAccess.Rpdo);
    }
}

/// <summary>Object catalogue shared by the device, its default mappings and the tool.</summary>
public static partial class Cia402Objects
{
    /// <summary>Looks up an index in logical device zero.</summary>
    public static bool TryGet(ushort index, out Cia402ObjectDefinition definition) => ByIndex.TryGetValue(index, out definition!);

    /// <summary>Gets a known object, throwing <see cref="KeyNotFoundException"/> for an unknown index.</summary>
    public static Cia402ObjectDefinition Get(ushort index) => ByIndex[index];
}
