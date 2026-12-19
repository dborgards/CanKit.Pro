using System;
using System.Collections.Generic;
using System.Linq;
using static CanKit.Pro.CANopen.OdAccess;
using static CanKit.Pro.CANopen.OdDataType;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>One object in the profile. For arrays the properties describe the elements.
/// Subindex zero is a read-only UNSIGNED8 count. A VAR has only subindex zero.</summary>
public sealed record Cia404ObjectDefinition(ushort Index, string Name, OdDataType DataType,
    OdAccess Access, bool PdoMappable, bool IsArray)
{
    /// <summary>Validates an address and resolves its actual wire type.</summary>
    public OdDataType EntryType(byte subindex)
    {
        if (subindex > (IsArray ? Cia404Objects.MaxChannels : 0)) throw new ArgumentOutOfRangeException(nameof(subindex));
        return IsArray && subindex == 0 ? Unsigned8 : DataType;
    }
}

/// <summary>CiA 404-1 §9 and 404-2 §4, including optional objects. Presence on the bus
/// depends on the device description. Indices are absolute, including the numeric bank.</summary>
public static class Cia404Objects
{
    /// <summary>Highest channel subindex (C7h).</summary>
    public const int MaxChannels = 199;

    private static readonly Dictionary<ushort, Cia404ObjectDefinition> Objects = Build();

    /// <summary>Catalogue in index order.</summary>
    public static IReadOnlyList<Cia404ObjectDefinition> All { get; } =
        Array.AsReadOnly(Objects.Values.OrderBy(d => d.Index).ToArray());

    /// <summary>Looks up an absolute profile index. Reserved addresses are absent.</summary>
    public static bool TryGet(ushort index, out Cia404ObjectDefinition definition)
        => Objects.TryGetValue(index, out definition!);

    /// <summary>Looks up an absolute index, e.g. 8130h for INTEGER24 input PV.</summary>
    public static Cia404ObjectDefinition Get(ushort index) => TryGet(index, out var item)
        ? item : throw new ArgumentOutOfRangeException(nameof(index));

    // Every banked object has an INTEGER16 entry. Fixed objects share the 6000h area with REAL32.
    internal static bool IsBanked(int offset) => Objects.ContainsKey((ushort)(0x7000 + offset));

    /// <summary>Resolves an xNNNh object. Pass the low three hexadecimal digits, e.g. 130h.</summary>
    public static ushort Numeric(int offset, OdDataType type)
    {
        int bank = Cia404Codec.Layout(type).Bank;
        if (offset is < 0 or > 0xFFF || !IsBanked(offset))
            throw new ArgumentOutOfRangeException(nameof(offset));
        return (ushort)(bank + offset);
    }

    /// <summary>Address of the given alarm's parameter, e.g. 6508h and 16 give 65F8h.</summary>
    public static ushort Alarm(ushort firstIndex, int number)
    {
        if (number is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(number));
        if ((firstIndex & 0xFF0) != 0x500 || !Objects.ContainsKey(firstIndex))
            throw new ArgumentOutOfRangeException(nameof(firstIndex));
        return (ushort)(firstIndex + (number - 1) * 16);
    }

    private static Dictionary<ushort, Cia404ObjectDefinition> Build()
    {
        var result = new Dictionary<ushort, Cia404ObjectDefinition>();
        void Add(int index, string name, OdDataType type, OdAccess access = ReadWrite, bool pdo = false, bool scalar = false)
        {
            var key = checked((ushort)index);
            result.Add(key, new(key, name, type, access, pdo, !scalar));
        }

        void Number(int offset, string name, OdAccess access = ReadWrite, bool pdo = false)
        {
            foreach (var type in new[] { Real32, Integer16, Integer24, Integer32 })
                Add(Cia404Codec.Layout(type).Bank + offset, name, type, access, pdo);
        }

        Add(0x6000, "Digital inputs", Unsigned8, ReadOnly, true);
        Add(0x6002, "Input polarity", Unsigned8);
        Add(0x6020, "Digital input bit", OdDataType.Boolean, ReadOnly, true);
        Add(0x6030, "Input polarity bit", OdDataType.Boolean);
        Number(0x100, "Input field value", ReadOnly, true);
        Add(0x6101, "Input FV unit", Unsigned32);
        Add(0x6102, "Input FV decimals", Unsigned8);
        Number(0x103, "Input FV delta");
        Add(0x6110, "Sensor type", Unsigned16);
        Add(0x6111, "Calibrate", Unsigned32, WriteOnly);
        Add(0x6112, "Input mode", Unsigned8);
        Add(0x6114, "ADC rate", Unsigned32);
        Add(0x6115, "Sensor manufacturer", VisibleString, ReadOnly);
        Add(0x6116, "Sensor model", VisibleString, ReadOnly);
        Add(0x6117, "Sensor version", VisibleString, ReadOnly);
        Add(0x6118, "Sensor serial", VisibleString, ReadOnly);
        Add(0x6119, "Sensor location", UnicodeString, ReadOnly);
        // The core represents both six-byte CANopen time types by their wire width.
        Add(0x611A, "Calibration date", Unsigned48, ReadOnly);
        Add(0x611B, "Calibration period", Unsigned48, ReadOnly);
        Add(0x611C, "TEDS control", Unsigned8, ReadWrite, true);
        Add(0x611D, "TEDS data", OctetString, ReadOnly);
        Number(0x120, "Input FV 1");
        Number(0x121, "Input PV 1");
        Number(0x122, "Input FV 2");
        Number(0x123, "Input PV 2");
        Number(0x124, "Input offset");
        Add(0x6125, "Zero input", Unsigned32, WriteOnly);
        Add(0x6126, "Input gain", Real32);
        Add(0x6127, "Scaling offset", Real32);
        Number(0x130, "Input process value", ReadOnly, true);
        Add(0x6131, "Input PV unit", Unsigned32);
        Add(0x6132, "Input PV decimals", Unsigned8);
        Number(0x138, "Tare", ReadWrite);
        Add(0x6139, "Auto tare", Unsigned32, WriteOnly);
        Number(0x140, "Net process value", ReadOnly, true);
        foreach (var offset in new[] { 0x130, 0x140 })
        {
            string pv = offset == 0x130 ? "Input PV" : "Net PV";
            Number(offset + 3, pv + " delta");
            Number(offset + 4, pv + " low limit");
            Number(offset + 5, pv + " high limit");
            Number(offset + 6, pv + " hysteresis");
        }
        Number(0x148, "Span minimum");
        Number(0x149, "Span maximum");
        Add(0x6150, "Input status", Unsigned8, ReadOnly, true);
        Add(0x6160, "Input control", Unsigned8, WriteOnly, true);
        Add(0x6161, "Input command mask", Unsigned8);
        Add(0x61A0, "Filter", Unsigned8);
        Add(0x61A1, "Filter constant", Unsigned16);
        Add(0x61A2, "Filter cut-off", Real32);
        Add(0x61B0, "Signal", VisibleString);
        Add(0x61B1, "Connector", VisibleString);

        Add(0x6200, "Digital outputs", Unsigned8, ReadWrite, true);
        Add(0x6202, "Output polarity", Unsigned8);
        Add(0x6206, "Output fault mask", Unsigned8);
        Add(0x6207, "Output fault state", Unsigned8);
        Add(0x6210, "Output source", Unsigned32);
        Add(0x6220, "Digital output bit", OdDataType.Boolean, ReadWrite, true);
        Add(0x6240, "Output polarity bit", OdDataType.Boolean);
        Add(0x6250, "Output fault mask bit", OdDataType.Boolean);
        Add(0x6260, "Output fault state bit", OdDataType.Boolean);
        Add(0x6280, "Output bit source", Unsigned32);
        Number(0x300, "Output process value", ReadWrite, true);
        Add(0x6301, "Output PV unit", Unsigned32);
        Add(0x6302, "Output PV decimals", Unsigned8);
        Add(0x6303, "Output PV source", Unsigned32);
        Add(0x6310, "Output type", Unsigned16);
        Add(0x6312, "Output mode", Unsigned8);
        Number(0x320, "Output PV 1");
        Number(0x321, "Output FV 1");
        Number(0x322, "Output PV 2");
        Number(0x323, "Output FV 2");
        Number(0x324, "Output offset");
        Add(0x6325, "Zero output", Unsigned32, WriteOnly);
        Number(0x330, "Output field value", ReadWrite, true);
        Add(0x6331, "Output FV unit", Unsigned32);
        Add(0x6332, "Output FV decimals", Unsigned8);
        Add(0x6340, "Output fault mode", Unsigned8);
        Number(0x341, "Fault FV");
        Number(0x342, "Fault PV");

        Number(0x400, "Current value", ReadWrite, true);
        Number(0x401, "Active set point", ReadOnly, true);
        Number(0x402, "Set point W", ReadWrite, true);
        Number(0x403, "Set point W2", ReadWrite, true);
        Number(0x404, "Minimum set point");
        Number(0x405, "Maximum set point");
        Add(0x6406, "Set point unit", Unsigned32);
        Add(0x6407, "Set point decimals", Unsigned8);
        Add(0x6410, "Controller output", Unsigned16, ReadOnly, true);
        Add(0x6411, "Output difference", Unsigned16, ReadOnly, true);
        Add(0x6412, "Manual output", Unsigned16, ReadWrite, true);
        Add(0x6413, "Minimum output", Unsigned16);
        Add(0x6414, "Maximum output", Unsigned16);
        Add(0x6415, "Controller output unit", Unsigned32);
        Add(0x6420, "Select W2", OdDataType.Boolean, ReadWrite, true);
        Add(0x6421, "Manual mode", OdDataType.Boolean, ReadWrite, true);
        Add(0x6422, "Controller on", OdDataType.Boolean, ReadWrite, true);
        Add(0x6423, "Controller mode", Unsigned8, ReadWrite, true);
        Add(0x6424, "Self-optimization", OdDataType.Boolean, ReadWrite, true);
        Add(0x6425, "Controller control", Unsigned8, ReadWrite, true);
        Add(0x6426, "Controller command mask", Unsigned8);
        Add(0x6427, "Controller status", Unsigned16, ReadOnly, true);
        Number(0x430, "Minimum pulse 1");
        Number(0x431, "Minimum pulse 2");
        Number(0x432, "Motor response time");
        Number(0x433, "Minimum pulse duration");
        Add(0x6434, "Pulse time unit", Unsigned32);
        Add(0x6435, "Pulse time decimals", Unsigned8);
        Number(0x440, "Dead band 1");
        Number(0x441, "Dead band 2");
        Number(0x442, "Stepping dead band");
        Number(0x443, "Signaller differential");
        Number(0x444, "Contact differential");
        Number(0x445, "Contact separation");
        for (int i = 0; i < 2; i++)
        {
            Number(0x450 + i, $"Proportional band {i + 1}");
            Number(0x452 + i, $"Integral time {i + 1}");
            Number(0x454 + i, $"Derivative time {i + 1}");
            Number(0x456 + i, $"Cycle time {i + 1}");
        }
        Add(0x6458, "PID time unit", Unsigned32);
        Add(0x6459, "PID time decimals", Unsigned8);

        for (int i = 0; i < 16; i++)
        {
            int offset = 0x500 + i * 16;
            int index = 0x6000 + offset;
            string name = $"Alarm {i + 1} ";
            Number(offset, name + "input", ReadWrite, true);
            Add(index + 3, name + "source", Unsigned32);
            Number(offset + 4, name + "reference");
            Add(index + 5, name + "reference source", Unsigned32);
            Add(index + 6, name + "fault mode", Unsigned8);
            Add(index + 7, name + "fault state", OdDataType.Boolean);
            Add(index + 8, name + "type", Unsigned8);
            Add(index + 9, name + "action", Unsigned8);
            Number(offset + 10, name + "level");
            Number(offset + 11, name + "hysteresis");
            Add(index + 12, name + "groups", Unsigned8);
            Add(index + 13, name + "state", OdDataType.Boolean, ReadOnly, true);
            Add(index + 14, name + "reset", OdDataType.Boolean, WriteOnly);
        }
        Add(0x6600, "Alarms 1-8", Unsigned8, ReadOnly, true);
        Add(0x6601, "Alarms 9-16", Unsigned8, ReadOnly, true);
        Add(0x6602, "Any alarm", OdDataType.Boolean, ReadOnly, true, true);
        Add(0x6603, "OR groups", Unsigned8, ReadOnly, true, true);
        Add(0x6610, "Reset alarms", OdDataType.Boolean, WriteOnly, true, true);
        Add(0x6611, "Reset alarms 1-8", Unsigned8, WriteOnly, true);
        Add(0x6612, "Reset alarms 9-16", Unsigned8, WriteOnly, true);
        Add(0x6F20, "Life counter", Unsigned8, ReadOnly, true);
        Add(0x6F30, "RPDO check", Unsigned8, WriteOnly, true);
        Add(0x6F31, "TPDO check", Unsigned8, ReadOnly, true);
        Number(0xF50, "Received PV", ReadWrite, true);
        Number(0xF51, "Alternate received PV", ReadWrite, true);
        Add(0x6F52, "Received status", Unsigned8, ReadWrite, true);
        Add(0x6F53, "Alternate received status", Unsigned8, ReadWrite, true);
        Add(0x6F60, "Transmission enable", OdDataType.Boolean, ReadWrite, false, true);

        // EUROMAP. Table 8 gives 6162h read-only access despite the command semantics.
        Add(0x611E, "Acquisition delay", Unsigned32, ReadOnly);
        Add(0x6152, "Input status 2", Unsigned16, ReadOnly, true);
        Add(0x6162, "Input control 2", Unsigned16, ReadOnly, true);
        Add(0x61E0, "Measuring channels", Unsigned8, scalar: true);
        Add(0x61E1, "Sensor mask", Unsigned32, ReadOnly);
        Add(0x61E2, "Detected sensor", Unsigned8, ReadOnly);
        Add(0x61E3, "Selected range", Unsigned8);
        Add(0x61E4, "Measuring ranges", Domain, ReadOnly, true);
        Number(0x60A, "Alarm snapshot");
        Number(0x60B, "Snapshot time", ReadOnly);
        for (int i = 0; i < 8; i++) Add(0x660C + i * 16, $"Alarm {i + 1} AND group", Unsigned8);
        Add(0x6622, "All alarms", OdDataType.Boolean, ReadOnly, true, true);
        Add(0x6623, "AND groups", Unsigned8, ReadOnly, true, true);
        Add(0x6630, "Trigger snapshot", OdDataType.Boolean, WriteOnly, true, true);
        Add(0x6E00, "EUROMAP 75 identity", Unsigned32, ReadOnly, false, true);
        return result;
    }
}
