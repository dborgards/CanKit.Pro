using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>Communication mapping of the shared CiA 410-B application.</summary>
public enum Cia410Transport { CanOpen, J1939 }
/// <summary>CiA 410-B §5.2 measurement classes.</summary>
public enum Cia410Class { C1 = 1, C2 = 2, C3 = 3, C4 = 4 }
/// <summary>CiA 410-C §6.4 predefined PDO layouts.</summary>
public enum Cia410PdoMapping { Default, Special1, Special2 }
/// <summary>Physical inclination axis.</summary>
public enum Cia410Axis { Longitudinal, Lateral }
/// <summary>Bits 0 and 1 of the operating parameter; bits 2 to 4 are reserved.</summary>
[Flags]
public enum Cia410OperatingParameter : byte { None = 0, Inversion = 1, Scaling = 2 }
/// <summary>A synchronous default transmit PDO, with absolute indices and PDO number.</summary>
public readonly record struct Cia410DefaultPdo(int Number, IReadOnlyList<(ushort Index, byte Subindex, byte Bits)> Entries);

/// <summary>Immutable configuration shared by the device and tool adapters.</summary>
public sealed class Cia410Configuration
{
    /// <summary>Selects the 410-C CANopen or 410-J J1939 adapter.</summary>
    public Cia410Transport Transport { get; init; }
    /// <summary>Measurement class: C1/C2 are 16-bit, C3/C4 are 32-bit; C2/C4 have two axes.</summary>
    public Cia410Class Class { get; init; } = Cia410Class.C1;
    /// <summary>Predefined CANopen PDO layout; J1939 always uses its fixed PG mapping.</summary>
    public Cia410PdoMapping PdoMapping { get; init; }
    /// <summary>CANopen logical device number, zero through seven.</summary>
    public int LogicalDevice { get; init; }
    /// <summary>Millidegrees per object unit: 1, 10, 100 or 1000.</summary>
    public ushort Resolution { get; init; } = 1;
    /// <summary>Enables the CANopen Safety application objects. Invalid for J1939.</summary>
    public bool Safety { get; init; }
    /// <summary>Adds the optional slope objects of the other integer width.</summary>
    public bool IncludeOtherWidth { get; init; }
    /// <summary>Whether the class has a lateral measurement axis.</summary>
    public bool HasLateral => Class is Cia410Class.C2 or Cia410Class.C4;
    /// <summary>Whether the class requires 32-bit measurements.</summary>
    public bool Is32Bit => Class is Cia410Class.C3 or Cia410Class.C4;

    /// <summary>Rejects reserved values and incompatible transport, class and mapping combinations.</summary>
    public void Validate()
    {
        if (Class < Cia410Class.C1 || Class > Cia410Class.C4) throw new ArgumentOutOfRangeException(nameof(Class));
        if (Transport != Cia410Transport.CanOpen && Transport != Cia410Transport.J1939) throw new ArgumentOutOfRangeException(nameof(Transport));
        if (LogicalDevice < 0 || LogicalDevice > 7) throw new ArgumentOutOfRangeException(nameof(LogicalDevice));
        if (!ValidResolution(Resolution)) throw new ArgumentOutOfRangeException(nameof(Resolution));
        if (PdoMapping < Cia410PdoMapping.Default || PdoMapping > Cia410PdoMapping.Special2) throw new ArgumentOutOfRangeException(nameof(PdoMapping));
        if ((PdoMapping == Cia410PdoMapping.Special1 && Is32Bit) || (PdoMapping == Cia410PdoMapping.Special2 && !Is32Bit))
            throw new ArgumentException("Special mapping 1 requires C1/C2; special mapping 2 requires C3/C4.");
        if (Transport == Cia410Transport.J1939 && (Safety || LogicalDevice != 0 || PdoMapping != Cia410PdoMapping.Default))
            throw new ArgumentException("CiA 410-J has no CANopen Safety, logical device addressing or configurable PDO mapping.");
    }

    internal static bool ValidResolution(long value) => value is 1 or 10 or 100 or 1000;
    /// <summary>1000h device-type word for this logical device, including mapping capability fields.</summary>
    public CanOpenDeviceType DeviceType
    {
        get { Validate(); return new CanOpenDeviceType(410u | ((uint)Class << 16) | ((uint)PdoMapping << 24) | (Safety ? 6u << 27 : 0)); }
    }
    /// <summary>The synchronous transmit mappings, with indices shifted for the logical device.</summary>
    public IReadOnlyList<Cia410DefaultPdo> DefaultPdos
    {
        get
        {
            Validate();
            var result = new List<Cia410DefaultPdo>();
            if (Transport == Cia410Transport.J1939) return result.AsReadOnly();
            if (PdoMapping == Cia410PdoMapping.Default)
            {
                if (!Is32Bit || IncludeOtherWidth) result.Add(MakePdo(1, false, false));
                if (Is32Bit || IncludeOtherWidth) result.Add(MakePdo(2, true, false));
            }
            else
            {
                result.Add(MakePdo(1, Is32Bit, PdoMapping == Cia410PdoMapping.Special1));
            }
            return result.AsReadOnly();
        }
    }
    /// <summary>Highest absolute PDO number required by the default mapping.</summary>
    public int RequiredPdoCount
    {
        get
        {
            var count = 1;
            foreach (var pdo in DefaultPdos)
            {
                count = Math.Max(count, pdo.Number);
            }

            return count;
        }
    }
    internal bool Supports(ushort index)
    {
        if (index is >= 0x6010 and <= 0x6124)
        {
            bool wide = index >= 0x6100;
            bool lateral = (index & 0xF0) == 0x20;
            return (!lateral || HasLateral) && (wide == Is32Bit || IncludeOtherWidth);
        }
        if (index is >= 0x6200 and <= 0x63FF)
        {
            if (!Safety) return false;
            if (index is 0x6200 or 0x63FE or 0x63FF) return true;
            return ((index >= 0x6300) == Is32Bit) && ((index & 0xF0) != 0x20 || HasLateral);
        }
        return index != 0x67FF;
    }
    private Cia410DefaultPdo MakePdo(int number, bool wide, bool temperature)
    {
        var entries = new List<(ushort, byte, byte)>();
        void Add(ushort index, byte bits) => entries.Add((CanOpenLogicalDeviceAddressing.Index(LogicalDevice, index), 0, bits));
        if (temperature) Add(0x6511, 16);
        Add(wide ? (ushort)0x6110 : (ushort)0x6010, wide ? (byte)32 : (byte)16);
        if (HasLateral) Add(wide ? (ushort)0x6120 : (ushort)0x6020, wide ? (byte)32 : (byte)16);
        return new Cia410DefaultPdo(CanOpenLogicalDeviceAddressing.PdoNumber(LogicalDevice, number), entries.AsReadOnly());
    }
}
