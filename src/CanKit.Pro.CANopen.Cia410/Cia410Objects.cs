using System;
using System.Collections.Generic;
using System.Linq;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>One entry from CiA 410-B and the access attributes of 410-C Annex A.</summary>
public sealed class Cia410ObjectDefinition
{
    internal Cia410ObjectDefinition(ushort index, byte subindex, string name, OdDataType type, OdAccess access, bool pdo, bool srdo, long initial)
    { Index = index; Subindex = subindex; Name = name; DataType = type; Access = access; PdoMappable = pdo; SrdoMappable = srdo; InitialValue = initial; }
    /// <summary>Object index in logical device zero.</summary>
    public ushort Index { get; }
    /// <summary>Sub-index within the variable, array or record.</summary>
    public byte Subindex { get; }
    /// <summary>Application parameter name.</summary>
    public string Name { get; }
    /// <summary>Wire data type, including signedness.</summary>
    public OdDataType DataType { get; }
    /// <summary>SDO access; Safety writes are additionally state-gated.</summary>
    public OdAccess Access { get; }
    /// <summary>Whether the entry may be mapped into a PDO.</summary>
    public bool PdoMappable { get; }
    /// <summary>Whether the entry is an SRDO process byte.</summary>
    public bool SrdoMappable { get; }
    /// <summary>Library initial value; zero where the specification leaves it implementation-specific.</summary>
    public long InitialValue { get; }
}

/// <summary>Complete application entry catalogue. Indexes are for logical device zero.</summary>
public static class Cia410Objects
{
    /// <summary>Every profile entry, including each array and record sub-index.</summary>
    public static IReadOnlyList<Cia410ObjectDefinition> All { get; } = Build();
    /// <summary>Measurement resolution at 6000h.</summary>
    public static Cia410ObjectDefinition Resolution => Get(0x6000);
    /// <summary>Signed 16-bit longitudinal slope at 6010h.</summary>
    public static Cia410ObjectDefinition SlopeLong16 => Get(0x6010);
    /// <summary>Signed 16-bit lateral slope at 6020h.</summary>
    public static Cia410ObjectDefinition SlopeLateral16 => Get(0x6020);
    /// <summary>Signed 32-bit longitudinal slope at 6110h.</summary>
    public static Cia410ObjectDefinition SlopeLong32 => Get(0x6110);
    /// <summary>Signed 32-bit lateral slope at 6120h.</summary>
    public static Cia410ObjectDefinition SlopeLateral32 => Get(0x6120);
    /// <summary>Signed device temperature in degrees Celsius at 6511h.</summary>
    public static Cia410ObjectDefinition Temperature => Get(0x6511);
    /// <summary>Looks up an entry by its unshifted index and sub-index; rejects unknown entries.</summary>
    public static Cia410ObjectDefinition Get(ushort index, byte subindex = 0)
        => All.FirstOrDefault(e => e.Index == index && e.Subindex == subindex)
            ?? throw new ArgumentOutOfRangeException(nameof(index), $"Unknown CiA 410 entry {index:X4}:{subindex:X2}.");
    private static IReadOnlyList<Cia410ObjectDefinition> Build()
    {
        var entries = new List<Cia410ObjectDefinition>();
        void Add(ushort i, byte s, string n, OdDataType t, OdAccess a = OdAccess.ReadWrite, bool p = false, bool safety = false, long initial = 0)
            => entries.Add(new Cia410ObjectDefinition(i, s, n, t, a, p, safety, initial));
        Add(0x6000, 0, "Resolution", OdDataType.Unsigned16, p: true, initial: 1);
        foreach (var i in new ushort[] { 0x6010, 0x6020, 0x6110, 0x6120 })
        {
            var type = i >= 0x6100 ? OdDataType.Integer32 : OdDataType.Integer16;
            var name = "Slope " + ((i & 0xF0) == 0x10 ? "long" : "lateral") + (i >= 0x6100 ? "32" : "16");
            Add(i, 0, name, type, OdAccess.ReadOnly, true);
            Add((ushort)(i + 1), 0, name + " operating parameter", OdDataType.Unsigned8);
            Add((ushort)(i + 2), 0, name + " preset value", type);
            Add((ushort)(i + 3), 0, name + " offset", type);
            Add((ushort)(i + 4), 0, "Differential " + name + " offset", type);
        }
        Add(0x6200, 0, "Safety configuration parameter", OdDataType.Unsigned8, OdAccess.ReadOnly, initial: 8);
        for (byte s = 1; s <= 8; s++)
            Add(0x6200, s, "Safety " + (s <= 4 ? "preset" : "operating parameter"), s <= 2 ? OdDataType.Integer16 : s <= 4 ? OdDataType.Integer32 : OdDataType.Unsigned8);
        foreach (var i in new ushort[] { 0x6210, 0x6211, 0x6220, 0x6221, 0x6310, 0x6311, 0x6320, 0x6321 })
        {
            var count = i >= 0x6300 ? 4 : 2;
            Add(i, 0, "Safety sequence count", OdDataType.Unsigned8, OdAccess.ReadOnly, initial: count);
            for (byte s = 1; s <= count; s++) Add(i, s, "Safety slope byte", OdDataType.Integer8, OdAccess.ReadOnly, safety: true, initial: (i & 1) == 0 ? 0 : -1);
        }
        Add(0x63FE, 0, "Safety application configuration valid", OdDataType.Unsigned8);
        Add(0x63FF, 0, "Safety application signature count", OdDataType.Unsigned8, OdAccess.ReadOnly, initial: 1);
        Add(0x63FF, 1, "Safety application signature", OdDataType.Unsigned16);
        Add(0x6511, 0, "Device temperature", OdDataType.Integer16, OdAccess.ReadOnly, true);
        Add(0x67FF, 0, "Device type", OdDataType.Unsigned32, OdAccess.ReadOnly);
        return entries.AsReadOnly();
    }
}
