using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia406;

// CANopen runs this on the node actor. The J1939 adapter holds its dictionary lock instead.
// Validate is also called on the dictionary writer's thread, and never modifies process state.
internal sealed partial class Cia406Process
{
    private readonly Cia406Configuration _config;
    private readonly ObjectDictionary _od;
    private readonly Action<ushort, byte, byte[]> _write;
    private readonly HashSet<CanOpenObjectAddress> _writable = new();
    private readonly Dictionary<CanOpenObjectAddress, long> _parameters = new();
    private readonly List<CanOpenObjectAddress> _changed = new();
    private readonly bool[] _rangeFaults;
    private readonly int[] _raw;
    private readonly byte[] _cams;
    private readonly ushort[] _warnings;
    private long _wide;
    private readonly HashSet<CanOpenObjectAddress> _failedPresets = new();
    private bool _defect;
    private bool _diagnosticFailure;

    internal Cia406Process(Cia406Configuration config, ObjectDictionary od, Action<ushort, byte, byte[]> write, bool adopt)
    {
        _config = config;
        _od = od;
        _write = write;
        _raw = new int[config.Channels + 1];
        _rangeFaults = new bool[_raw.Length];
        _cams = new byte[_raw.Length];
        _warnings = new ushort[_raw.Length];
        Declare(adopt);
        Reset();
    }

    internal IReadOnlyList<CanOpenObjectAddress> Commands { get; private set; } = Array.Empty<CanOpenObjectAddress>();
    internal IReadOnlyList<CanOpenObjectAddress> Changed => _changed;
    internal bool Fault { get; private set; }

    private ushort Shift(ushort index) => CanOpenLogicalDeviceAddressing.Index(_config.LogicalDevice, index);
    private ushort Local(ushort index) => (ushort)(index - _config.LogicalDevice * 0x800);

    private void Declare(bool adopt)
    {
        var commands = new List<CanOpenObjectAddress>();
        void Add(ushort index, long initial = 0, byte sub = 0, bool required = false)
        {
            var definition = Cia406Objects.Get(index, sub, _config.IsLinear);
            ushort absolute = Shift(index);
            var address = new CanOpenObjectAddress(absolute, sub);
            if (adopt)
            {
                if (!_od.TryGet(absolute, sub, out var existing))
                {
                    if (required) throw new ArgumentException($"Missing encoder entry {absolute:X4}h:{sub:X2}.");
                    return;
                }
                // Some EDS files use the unsigned carriers from the individual object
                // tables for linear positions. Their bits are signed per 406-B §5.4.
                bool carrier = _config.IsLinear && index is 0x6003 or 0x6004 or 0x6008 or 0x6009 or 0x600C
                    && existing.DataType == (definition.DataType == OdDataType.Integer32 ? OdDataType.Unsigned32 : OdDataType.Unsigned64);
                if ((!carrier && existing.DataType != definition.DataType) || existing.Access != definition.Access)
                    throw new ArgumentException($"Incorrect type or access at {absolute:X4}h:{sub:X2}.");
            }
            else
            {
                // CANopen reserves the entire profile range before attaching. The J1939
                // adapter owns a fresh dictionary with only the communication entries.
                _od.AddRaw(absolute, sub, definition.DataType, CanOpenValueCodec.Encode(definition.DataType, initial),
                    definition.Access, definition.PdoMappable);
            }
            if (definition.Access == OdAccess.ReadWrite) commands.Add(address);
        }

        void ArrayObject(ushort index, byte count, long initial = 0, bool required = false)
        {
            Add(index, count, required: required);
            for (byte sub = 1; sub <= count; sub++) Add(index, initial, sub, required);
            if (adopt && _od.ContainsIndex(Shift(index)) && Read(index) != count)
                throw new ArgumentException($"Encoder array {index:X4}h does not match the configured channel count.");
        }

        bool scalable = _config.Class != Cia406Class.C1;
        bool c3 = _config.Class == Cia406Class.C3;
        byte channels = _config.Channels;
        Add(0x6000, required: true);
        if (_config.IsLinear)
        {
            Add(0x6005, 1, required: true);
            Add(0x6005, _config.Resolution, 1, true);
            if (Read(0x6005) is < 1 or > 4) throw new ArgumentException("Invalid linear step count.");
        }
        else if (scalable) Add(0x6001, _config.Resolution, required: true);
        if (scalable) Add(0x6002, _config.NormalRange, required: true);
        if (_config.Multi)
        {
            ArrayObject(0x6020, channels, required: true);
            if (scalable)
            {
                ArrayObject(0x6010, channels, required: true);
                ArrayObject(0x650C, channels, required: true);
            }
        }
        else
        {
            Add(0x6004, required: true);
            Add(0x600C, required: c3);
            if (scalable)
            {
                Add(0x6003, required: true);
                Add(0x6509, required: true);
            }
        }
        if (_config.HighResolution)
        {
            Add(0x6008, required: true);
            Add(0x6009, required: true);
            Add(0x600A, _config.IsLinear ? long.MaxValue : _config.PhysicalRange, required: true);
            Add(0x600B, required: true);
            ArrayObject(0x650F, 1, required: true);
        }
        if (c3 || _config.Multi)
        {
            for (ushort motion = 0x6030; motion <= 0x6050; motion += 0x10)
            {
                bool required = _config.Multi || (_config.IsLinear && motion == 0x6030);
                if (adopt && !required && !_od.ContainsIndex(Shift(motion))) continue;
                ArrayObject(motion, channels, required: true);
                ushort parameter = (ushort)(motion + 1);
                Add(parameter, 4, required: true);
                Add(parameter, _config.Multi ? 5 : 1, 1, true);
                Add(parameter, 100, 2, true);
                long highest = Read(parameter);
                if (highest is < 2 or > 4) throw new ArgumentException("Invalid motion record length.");
                if (highest >= 3) Add(parameter, 1, 3, true);
                if (highest == 4) Add(parameter, 1, 4, true);
            }
        }
        if (_config.Cams)
        {
            for (ushort i = 0x6300; i <= 0x6302; i++) ArrayObject(i, channels, required: true);
            ushort first = _config.HighResolution ? (ushort)0x6340 : (ushort)0x6310;
            for (ushort cam = 0; cam < 8; cam++)
                for (int field = 0; field < 3; field++) ArrayObject((ushort)(first + field * 16 + cam), channels, required: true);
        }
        long min = _config.IsLinear ? int.MinValue : 0;
        long max = _config.IsLinear ? int.MaxValue : _config.NormalRange - 1;
        ArrayObject(0x6400, channels);
        ArrayObject(0x6401, channels, min);
        ArrayObject(0x6402, channels, max);
        if (_config.HighResolution)
        {
            ArrayObject(0x6410, 1, required: true);
            ArrayObject(0x6411, 1, _config.IsLinear ? long.MinValue : 0, true);
            ArrayObject(0x6412, 1, _config.IsLinear ? long.MaxValue : _config.PhysicalRange - 1, true);
        }

        Add(0x6500, required: true);
        Add(0x6501, _config.Resolution, required: true);
        // 6502h is UNSIGNED32. Zero means the turn count is carried only by 6510h,
        // which is required when a C3 rotary count exceeds 32 bits.
        bool extendedTurns = c3 && !_config.IsLinear && _config.Revolutions > uint.MaxValue;
        Add(0x6502, extendedTurns ? 0 : _config.Revolutions, required: true);
        if (scalable)
        {
            Add(0x6503);
            Add(0x6504, 3);
            Add(0x6505);
            Add(0x6506, c3 || _config.Multi ? 0x01C0 : 0);
            Add(0x6507, 0x0100_0101);
            Add(0x6508, uint.MaxValue);
            Add(0x650A, 3);
            Add(0x650A, 0, 1);
            Add(0x650A, min, 2);
            Add(0x650A, max, 3);
            Add(0x650B, _od.TryReadUnsigned(0x1018, 4, out uint serial) ? serial : 0);
        }
        if (c3)
        {
            Add(0x650D, _config.AccuracyBits);
            if (!_config.IsLinear) Add(0x6510, _config.Revolutions);
        }
        long capability = (long)_config.Class | (_config.HighResolution ? 8L : 0);
        Add(0x650E, capability);
        if (adopt && (Read(0x6501) != _config.Resolution || Read(0x650E, fallback: capability) != capability
            || (!_config.IsLinear && (Read(0x6502) == 0 ? Read(0x6510) : Read(0x6502)) != _config.Revolutions)))
            throw new ArgumentException("Encoder class, capability or physical resolution conflicts with the description.");
        _writable.UnionWith(commands);
        Commands = commands.AsReadOnly();
    }

    internal void Reset()
    {
        foreach (var address in Commands)
        {
            var bytes = _od.ReadRaw(address.Index, address.Subindex);
            // A stored preset is history. Its stored offset restores calibration.
            if (Local(address.Index) is not (0x6003 or 0x6009 or 0x6010)
                && Validate(address.Index, address.Subindex, bytes).Abort != null)
                throw new ArgumentException($"Invalid encoder parameter {address.Index:X4}h:{address.Subindex:X2}.");
            _parameters[address] = Read(Local(address.Index), address.Subindex);
        }
        _failedPresets.Clear();
        Array.Clear(_cams, 0, _cams.Length);
        Array.Clear(_warnings, 0, _warnings.Length);
    }

    internal OdWriteDecision Validate(ushort index, byte sub, byte[] bytes)
    {
        ushort local = Local(index);
        var entry = Cia406Objects.Find(local, sub, _config.IsLinear);
        if (entry == null || entry.Access != OdAccess.ReadWrite || !_writable.Contains(new CanOpenObjectAddress(index, sub)))
            return OdWriteDecision.Reject(SdoAbortCode.AttemptWriteReadOnly);
        long value = CanOpenValueCodec.Decode(entry.DataType, bytes);
        int allowed = (_config.IsLinear ? 8 : 1) | (_config.Class == Cia406Class.C1 ? 0 : 6) | (_config.HighResolution ? 16 : 0);
        bool valid = local switch
        {
            0x6000 => (value & ~allowed) == 0,
            0x6001 => value is > 0 and <= int.MaxValue,
            0x6002 => value > 0 && (_config.IsLinear || value <= 1L << 31),
            0x6005 => value > 0,
            0x600A => value != 0,
            0x6003 or 0x6009 or 0x6010 => PresetAllowed(local, sub, value),
            0x6031 or 0x6041 or 0x6051 => sub switch
            {
                // Only C3 single sensors and multi-sensor devices declare motion records.
                // C3 requires both 6004h and 600Ch, including when adopting a description.
                1 => _config.Multi ? value == 5 : value is 1 or 2 || (_config.HighResolution && value is 3 or 4),
                2 or 4 => value != 0,
                _ => true,
            },
            _ => true,
        };
        return valid ? OdWriteDecision.Accept : OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
    }

    private long Read(ushort index, byte sub = 0, long fallback = 0)
    {
        if (!_od.TryGet(Shift(index), sub, out var entry)) return fallback;
        return CanOpenValueCodec.Decode(WireType(index, entry), entry.GetRawValue());
    }

    private OdDataType WireType(ushort index, OdEntry entry) => !_config.IsLinear ? entry.DataType : index switch
    {
        0x6003 or 0x6004 or 0x600C => OdDataType.Integer32,
        0x6008 or 0x6009 => OdDataType.Integer64,
        _ => entry.DataType,
    };

    private long Parameter(ushort index, byte sub = 0, long fallback = 0)
        => _parameters.TryGetValue(new CanOpenObjectAddress(Shift(index), sub), out long value) ? value : fallback;

    private void Publish(ushort index, long value, byte sub = 0)
    {
        ushort absolute = Shift(index);
        if (!_od.TryGet(absolute, sub, out var entry) || CanOpenValueCodec.Decode(WireType(index, entry), entry.GetRawValue()) == value) return;
        _write(absolute, sub, CanOpenValueCodec.Encode(entry.DataType, value));
        if (entry.PdoMappable) _changed.Add(new CanOpenObjectAddress(absolute, sub));
    }
}
