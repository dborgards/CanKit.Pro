using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;
using static CanKit.Pro.CANopen.Cia404.Cia404Blocks;

namespace CanKit.Pro.CANopen.Cia404;

public sealed partial class Cia404Device
{
    private void Declare(ObjectDictionary od)
    {
        var commands = new List<CanOpenObjectAddress>();
        var parameters = new List<CanOpenObjectAddress>();
        void Add(ushort index, double initial = 0, bool required = false)
        {
            var obj = Cia404Objects.Get(index);
            if (_fromDescription && !required && !od.ContainsIndex(index)) return;
            int count = obj.IsArray ? _config.Channels : 0;
            for (byte sub = 0; sub <= count; sub++)
            {
                bool header = obj.IsArray && sub == 0;
                var type = obj.EntryType(sub);
                var access = header ? OdAccess.ReadOnly : obj.Access;
                // CiA 404-2 Table 10 allows rw or const. A generated device has fixed capacity.
                if (index == 0x61E0) access = OdAccess.ReadOnly;
                if (_fromDescription)
                {
                    if (!od.TryGet(index, sub, out var item) || item.DataType != type)
                        throw new ArgumentException($"Missing or incompatible entry at {index:X4}h:{sub:X2}.", "options");
                    if (index == 0x61E0 && item.Access == OdAccess.ReadWrite) access = OdAccess.ReadWrite;
                    if (item.Access != access)
                        throw new ArgumentException($"Incompatible access at {index:X4}h:{sub:X2}.", "options");
                    if (!ValidInitial(index, item, header))
                        throw new ArgumentException($"Invalid initial value at {index:X4}h:{sub:X2}.", "options");
                }
                else
                {
                    od.AddRaw(index, sub, type, Cia404Codec.Encode(type, header ? count : initial),
                        access, !header && obj.PdoMappable);
                }
                if (_fromDescription && !header && access == OdAccess.ReadWrite) parameters.Add(new(index, sub));
                if (!header && (access == OdAccess.WriteOnly || index == X(0x330) || index is 0x6420 or 0x6421 or 0x6422 or 0x6425))
                    commands.Add(new(index, sub));
            }
        }

        if (_config.Has(DigitalInput))
        {
            Add(0x6000, required: true);
            Add(0x6002);
        }
        if (_config.Has(AnalogInput))
        {
            Add(X(0x100));
            Add(0x6101);
            Add(0x6102);
            Add(X(0x103));
            Add(0x6110);
            Add(0x6112, _config.EnableOnBoot ? 1 : 0);
            if (_config.TwoPointScaling)
            {
                Add(X(0x120), 1, true);
                Add(X(0x121), 1, true);
                Add(X(0x122), 2, true);
                Add(X(0x123), 2, true);
                Add(X(0x124), required: true);
            }
            else
            {
                Add(0x6126, 1);
                Add(0x6127, required: od.ContainsIndex(0x6125) || od.ContainsIndex(0x6160));
            }
            Add(0x6125);
            Add(X(0x130), required: true);
            Add(0x6131);
            Add(0x6132);
            Add(X(0x138), required: od.ContainsIndex(0x6139) || od.ContainsIndex(0x6160));
            Add(0x6139);
            Add(X(0x140));
            foreach (int pv in new[] { 0x130, 0x140 })
            {
                Add(X(pv + 3));
                Add(X(pv + 4));
                Add(X(pv + 5));
                Add(X(pv + 6));
            }
            Add(X(0x148), _minimum);
            Add(X(0x149), _maximum);
            Add(0x6150);
            Add(0x6160);
            Add(0x6161, required: od.ContainsIndex(0x6160));
        }
        if (_config.Has(DigitalOutput))
        {
            Add(0x6200, required: true);
            Add(0x6202);
            Add(0x6206, 255);
            Add(0x6207);
        }
        if (_config.Has(AnalogOutput))
        {
            Add(X(0x300), required: true);
            Add(0x6301);
            Add(0x6302);
            Add(0x6312, _config.EnableOnBoot ? 1 : 0);
            Add(X(0x320), 1);
            Add(X(0x321), 1);
            Add(X(0x322), 2);
            Add(X(0x323), 2);
            Add(X(0x324), required: od.ContainsIndex(0x6325));
            Add(0x6325);
            Add(X(0x330));
            Add(0x6331);
            Add(0x6332);
            Add(0x6340, 1);
            Add(X(0x341));
        }
        if (_config.Has(Controller))
        {
            Add(X(0x400), required: true);
            Add(X(0x401), required: true);
            Add(X(0x402), required: true);
            Add(X(0x403), required: true);
            Add(X(0x404), _minimum);
            Add(X(0x405), _maximum);
            Add(0x6406);
            Add(0x6407);
            Add(0x6410, required: true);
            Add(0x6412);
            Add(0x6413, unchecked((ushort)-1000));
            Add(0x6414, 1000);
            Add(0x6415);
            Add(0x6420, required: true);
            Add(0x6421, required: true);
            Add(0x6422, required: true);
            Add(0x6423, 3);
            Add(0x6425, required: true);
            Add(0x6426);
            Add(0x6427, required: true);
            Add(X(0x450), 100);
            Add(X(0x452));
            Add(X(0x454));
            Add(0x6458, 0x00030000);
        }
        if (_config.Has(Alarm))
        {
            for (int i = 0; i < _config.AlarmsPerChannel; i++)
            {
                int offset = 0x500 + i * 16;
                ushort A(int n) => (ushort)(0x6000 + offset + n);
                Add(X(offset), required: true);
                Add(A(3), _config.Has(AnalogInput) ? Link(X(0x130), 1) : 0);
                Add(X(offset + 4));
                Add(A(5));
                Add(A(6), 1);
                Add(A(7));
                Add(A(8), required: true);
                Add(A(9), required: true);
                Add(X(offset + 10), required: true);
                Add(X(offset + 11), 1);
                Add(A(12));
                Add(A(13));
                Add(A(14));
                if (!_fromDescription && _config.Has(AnalogInput))
                    for (byte c = 2; c <= _config.Channels; c++)
                        od.WriteUnsigned(A(3), c, Link(X(0x130), c));
            }
            Add(0x6600, required: true);
            if (_config.AlarmsPerChannel > 8) Add(0x6601, required: true);
            Add(0x6602);
            Add(0x6603);
            Add(0x6610);
            Add(0x6611);
            if (_config.AlarmsPerChannel > 8) Add(0x6612);
        }
        if (_config.Has(Device))
        {
            Add(0x6F20);
            Add(X(0xF50), required: true);
            Add(X(0xF51));
            Add(0x6F52, required: true);
            Add(0x6F53);
        }
        if (_config.Function != Cia404Function.Generic)
        {
            if (_config.Has(AnalogInput))
            {
                Add(0x611E);
                Add(0x6152);
                Add(0x61E0, _config.Channels);
            }
            if (_config.Function == Cia404Function.Euromap75)
                Add(0x6E00, _config.Has(Alarm) ? 0x0100024B : 0x0100014B);
            if (_config.Has(Alarm))
            {
                Add(X(0x60A));
                Add(X(0x60B));
                for (int i = 0; i < Math.Min(8, _config.AlarmsPerChannel); i++) Add((ushort)(0x660C + 16 * i));
                Add(0x6622);
                Add(0x6623);
                Add(0x6630);
            }
        }
        CommandEntries = commands.AsReadOnly();
        // Check relationships only after every array has passed type and size validation.
        foreach (var address in parameters)
        {
            ushort index = address.Index;
            byte c = address.Subindex;
            if (!Compatible(od, index, c, Read(od, index, c)))
                throw new ArgumentException($"Inconsistent settings at {index:X4}h:{c:X2}.", "options");
        }
    }

    private uint Link(ushort index, byte channel)
        => ((uint)index << 16) | ((uint)channel << 8) | (uint)(OdEntryLayout.FixedSize(_config.ValueType) * 8);

    private bool ValidLink(uint link, byte c)
    {
        if (link == 0) return true;
        ushort index = (ushort)(link >> 16);
        int offset = index & 0xFFF;
        return link == Link(index, c) && (index & 0xF000) == _bank &&
            (offset switch
            {
                0x100 or 0x130 or 0x140 => _config.Has(AnalogInput),
                0x400 or 0x401 or 0x402 or 0x403 => _config.Has(Controller),
                0xF50 or 0xF51 => _config.Has(Device),
                _ => false,
            });
    }

    private bool ValidInitial(ushort index, OdEntry entry, bool header)
    {
        var raw = entry.GetRawValue();
        if (header || index == 0x61E0) return raw[0] == _config.Channels;
        return ValidValue(index, entry.DataType, Cia404Codec.Decode(entry.DataType, raw));
    }

    private static bool ValidValue(ushort index, OdDataType type, double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return false;
        if (type == OdDataType.Boolean) return v is 0 or 1;
        int offset = index & 0xFFF;
        if (offset is >= 0x500 and < 0x600)
        {
            return (offset & 15) switch
            {
                6 => v is 0 or 1,
                8 => v is >= 0 and <= 7 or >= 0x12 and <= 0x17,
                9 => v <= 15,
                11 => v >= 0,
                _ => true,
            };
        }
        return offset switch
        {
            0x102 or 0x132 or 0x302 or 0x332 or 0x407 => v <= 9,
            0x103 or 0x133 or 0x136 or 0x143 or 0x146 or 0x452 or 0x454 => v >= 0,
            0x112 or 0x312 or 0x340 => v is 0 or 1,
            0x160 or 0x161 => ((int)v & ~0x0E) == 0,
            0x412 or 0x413 or 0x414 => Signed(v) is >= -1000 and <= 1000,
            0x423 => (byte)v == 3,
            0x425 or 0x426 => ((int)v & ~0x0D) == 0,
            0x450 => v > 0,
            >= 0x60C and <= 0x67C when (offset & 15) == 12 => v <= 8,
            _ => true,
        };
    }

    private bool UsesIndex(ushort index)
    {
        int offset = index & 0xFFF;
        return Cia404Objects.IsBanked(offset) ? index == X(offset) : index < 0x7000;
    }

    /// <inheritdoc />
    public OdWriteDecision ValidateWrite(ushort index, byte subindex, byte[] value, bool isOwnWrite)
    {
        if (isOwnWrite || _host is not { } host || !host.ObjectDictionary.TryGet(index, subindex, out var entry))
            return OdWriteDecision.Accept;
        if (entry.Access == OdAccess.ReadOnly) return OdWriteDecision.Reject(SdoAbortCode.AttemptWriteReadOnly);
        if (!UsesIndex(index) || !Cia404Objects.TryGet(index, out var obj) || OdEntryLayout.FixedSize(obj.DataType) <= 0)
            return OdWriteDecision.Accept;
        if (value.Length != OdEntryLayout.FixedSize(obj.DataType))
            return OdWriteDecision.Reject(SdoAbortCode.DataTypeLengthMismatch);
        var v = Cia404Codec.Decode(obj.DataType, value);
        if (index is 0x6125 or 0x6325 or 0x6139
            && (uint)v != (index == 0x6139 ? Cia404Signatures.Tare : Cia404Signatures.Zero))
            return OdWriteDecision.Reject(SdoAbortCode.DataCannotBeTransferred);
        if (!ValidValue(index, obj.DataType, v) || !Compatible(host.ObjectDictionary, index, subindex, v))
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        return OdWriteDecision.Accept;
    }

    private bool Compatible(ObjectDictionary od, ushort index, byte c, double v)
    {
        if (index == 0x61E0) return (byte)v == _config.Channels;
        if (index is >= 0x6500 and <= 0x65FF && (index & 15) is 3 or 5)
        {
            uint link = (uint)v;
            return ValidLink(link, c) && (link == 0 || od.TryGet((ushort)(link >> 16), c, out _));
        }
        // The calibration points are exact wire values. Adjacent REAL32 values are
        // distinct, while +0 and -0 would produce a zero denominator.
        return (index & 0xFFF) switch
        {
            0x120 or 0x320 => !v.Equals(Read(od, (ushort)(index + 2), c, 2)),
            0x122 or 0x322 => !v.Equals(Read(od, (ushort)(index - 2), c, 1)),
            0x148 => v <= Read(od, X(0x149), c, _maximum),
            0x149 => v >= Read(od, X(0x148), c, _minimum),
            0x402 or 0x403 => v >= Read(od, X(0x404), c, _minimum) && v <= Read(od, X(0x405), c, _maximum),
            0x404 => v <= Math.Min(Read(od, X(0x402), c), Read(od, X(0x403), c)),
            0x405 => v >= Math.Max(Read(od, X(0x402), c), Read(od, X(0x403), c)),
            0x413 => Signed(v) <= Signed(Read(od, 0x6414, c, 1000)),
            0x414 => Signed(v) >= Signed(Read(od, 0x6413, c, 64536)),
            _ => true,
        };
    }
}
