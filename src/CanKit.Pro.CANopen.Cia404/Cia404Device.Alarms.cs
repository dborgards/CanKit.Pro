using System;

namespace CanKit.Pro.CANopen.Cia404;

public sealed partial class Cia404Device
{
    private struct AlarmState
    {
        internal int Type;
        internal bool Active;
        internal bool Armed;
        internal TimeSpan? Reached;
    }

    private void AlarmCommand(byte c, ushort index, byte value)
    {
        if (index == 0x6630)
        {
            for (byte channel = 1; channel <= _config.Channels; channel++)
            {
                var state = _channels[channel];
                state.Snapshot = Host.Now;
                Put(X(0x60A), channel, Source(channel, 0x6503, X(0x500)));
                SnapshotTime(channel, state.Alarms[0].Reached);
            }
        }
        else if (index == 0x6610)
        {
            for (byte channel = 1; channel <= _config.Channels; channel++)
            {
                _channels[channel].Snapshot = null;
                Put(X(0x60A), channel, 0);
                Put(X(0x60B), channel, 0);
                Evaluate(channel, 0xFFFF);
            }
        }
        else
        {
            int reset = index switch { 0x6611 => value, 0x6612 => value << 8, _ => 1 << ((index >> 4) & 15) };
            Evaluate(c, reset);
        }
    }

    private void SnapshotTime(byte c, TimeSpan? reached)
    {
        if (_channels[c].Snapshot is not { } trigger) return;
        Put(X(0x60B), c, reached is { } time ? Quantize((time - trigger).Ticks / 10.0) : 0);
    }

    private double Source(byte c, ushort link, ushort input)
    {
        uint address = (uint)Read(link, c);
        if (address == 0) return Read(input, c);
        double value = Read((ushort)(address >> 16), c);
        Put(input, c, value, false);
        return value;
    }

    private void Evaluate(byte c, int reset = 0)
    {
        var state = _channels[c];
        int bits = 0, groups = 0, members = 0, inactive = 0;
        int interrupts = 0;
        for (int i = 0; i < state.Alarms.Length; i++)
        {
            ref var alarm = ref state.Alarms[i];
            int offset = 0x500 + i * 16;
            ushort A(int n) => (ushort)(0x6000 + offset + n);
            double input = Source(c, A(3), X(offset));
            double reference = Source(c, A(5), X(offset + 4));
            int type = (int)Read(A(8), c);
            var actions = (Cia404AlarmAction)Read(A(9), c);
            bool before = alarm.Active;
            if ((reset & (1 << i)) != 0 || alarm.Type != type) alarm = new AlarmState { Type = type };
            bool next = Compare(type & 15, input, reference, Read(X(offset + 10), c),
                Read(X(offset + 11), c, 1), alarm.Active, state.SensorFault);
            if (!next) alarm.Armed = true;
            if (type >= 0x12 && !alarm.Armed) next = false;
            if (state.SensorFault && type > 1)
                next = ReadFlag(A(6), c, fallback: true) ? ReadFlag(A(7), c) : alarm.Active;

            if (next != alarm.Active)
            {
                alarm.Active = next;
                alarm.Reached = next ? Host.Now : null;
                if (i == 0 && next) SnapshotTime(c, alarm.Reached);
            }
            var edge = next ? Cia404AlarmAction.RisingInterrupt : Cia404AlarmAction.FallingInterrupt;
            bool notify = before != next && (actions & edge) != 0;
            if (notify) interrupts |= 1 << i;
            Error(0xF011, c, next && (actions & Cia404AlarmAction.Emergency) != 0, 0, (byte)(i + 1));
            Put(A(13), c, next ? 1 : 0, notify);
            if (next)
            {
                bits |= 1 << i;
                groups |= (int)Read(A(12), c);
            }
            if (_config.Function == Cia404Function.Generic || i >= 8) continue;
            int group = (int)Read((ushort)(0x660C + i * 16), c);
            if (group > 0)
            {
                members |= 1 << (group - 1);
                if (!next) inactive |= 1 << (group - 1);
            }
        }

        Put(0x6600, c, bits & 255, (interrupts & 255) != 0);
        Put(0x6601, c, bits >> 8, (interrupts >> 8) != 0);
        state.Active = bits;
        state.Groups = groups;
        state.Members = members;
        state.Inactive = inactive;
        bool all = true, any = false;
        for (byte other = 1; other <= _config.Channels; other++)
        {
            var item = _channels[other];
            any |= item.Active != 0;
            all &= item.Active == (1 << _config.AlarmsPerChannel) - 1;
            groups |= item.Groups;
            members |= item.Members;
            inactive |= item.Inactive;
        }
        bool interrupt = interrupts != 0;
        Put(0x6602, 0, any ? 1 : 0, interrupt);
        Put(0x6603, 0, groups, interrupt);
        Put(0x6622, 0, all ? 1 : 0, interrupt);
        Put(0x6623, 0, members & ~inactive, interrupt);
    }

    private static bool Compare(int type, double input, double reference, double level, double width, bool active, bool fault)
    {
        double margin = active ? width : 0;
        return type switch
        {
            1 => fault,
            2 => input >= level - margin,
            3 => input < level + margin,
            4 => input - reference > level - margin,
            5 => input - reference < level + margin,
            6 => input >= level && input <= level + width,
            7 => input < level || input > level + width,
            _ => false,
        };
    }
}
