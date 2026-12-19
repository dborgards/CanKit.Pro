using System;
using System.Numerics;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia406;

internal sealed partial class Cia406Process
{
    internal static void CheckSample(Cia406Configuration config, int raw, byte channel, long? highResolution)
    {
        if (channel == 0 || channel > config.Channels) throw new ArgumentOutOfRangeException(nameof(channel));
        if (!config.IsLinear && (raw < 0 || raw >= config.NormalRange)) throw new ArgumentOutOfRangeException(nameof(raw));
        if (highResolution is not { } wide) return;
        if (!config.HighResolution) throw new ArgumentOutOfRangeException(nameof(highResolution));
        if (!config.IsLinear && (wide < 0 || wide >= config.PhysicalRange))
            throw new ArgumentOutOfRangeException(nameof(highResolution));
    }

    internal void Measure(int raw, byte channel, long? highResolution)
    {
        _changed.Clear();
        int previous = _raw[channel];
        long previousWide = _wide;
        System.Threading.Volatile.Write(ref _raw[channel], raw);
        if (_config.HighResolution) _wide = highResolution ?? raw;
        if (!_config.Multi) Publish(0x600C, raw);
        if (_config.HighResolution) Publish(0x600B, _wide);
        UpdatePosition(channel);
        if (_config.Class == Cia406Class.C3 || _config.Multi)
            UpdateMotion(channel, previous, previousWide);
        UpdateDiagnostics();
    }

    internal void SetDefect(bool active, bool commissioning)
    {
        if (commissioning) _diagnosticFailure = active;
        else _defect = active;
        _changed.Clear();
        UpdateDiagnostics();
    }

    internal void Apply(CanOpenObjectAddress address, byte[] bytes)
    {
        ushort index = Local(address.Index);
        byte sub = address.Subindex;
        long value = Cia406Objects.Get(index, sub, _config.IsLinear).Decode(bytes);
        _parameters[address] = value;
        _changed.Clear();
        if (index is 0x6003 or 0x6009 or 0x6010)
        {
            bool wide = index == 0x6009;
            byte channel = index == 0x6010 ? sub : (byte)1;
            var baseline = Uncorrected(wide ? _wide : _raw[channel], wide);
            var offset = value - baseline;
            if (Fits(offset, wide))
            {
                _failedPresets.Remove(address);
                if (wide) Publish(0x650F, (long)offset, 1);
                else if (_config.Multi) Publish(0x650C, (long)offset, channel);
                else Publish(0x6509, (long)offset);
            }
            else
            {
                // A queued sample may have overtaken the preset after write validation.
                // Keep the last calibration and report the failure until a new preset succeeds.
                _failedPresets.Add(address);
            }
            UpdatePosition(channel);
            UpdateDiagnostics();
        }
        else if (index is >= 0x6301 and <= 0x6367)
        {
            UpdatePosition(sub);
        }
        else Refresh();
    }

    internal void Refresh()
    {
        _changed.Clear();
        Publish(0x6500, Parameter(0x6000));
        if (!_config.Multi) Publish(0x600C, _raw[1]);
        if (_config.HighResolution) Publish(0x600B, _wide);
        for (byte channel = 1; channel <= _config.Channels; channel++) UpdatePosition(channel);
        UpdateDiagnostics();
    }

    private static bool Fits(BigInteger value, bool wide)
        => wide ? value >= long.MinValue && value <= long.MaxValue : value >= int.MinValue && value <= int.MaxValue;

    private bool PresetAllowed(ushort index, byte sub, long value)
    {
        bool wide = index == 0x6009;
        long flags = Read(0x6000);
        if (!_config.IsLinear) return value >= 0 && value < Range(wide, flags, live: true);
        // Read a published sample under the OD write gate, without touching actor-owned parameters.
        long raw = wide ? Read(0x600B) : System.Threading.Volatile.Read(ref _raw[index == 0x6010 ? sub : 1]);
        var baseline = Linear(raw, wide, flags, Read(0x6005, 1));
        return Fits(value - baseline, wide) && InLinearRange(value, wide, flags, live: true);
    }

    private static bool Scaling(long flags, bool wide) => (flags & (wide ? 16 : 4)) != 0;

    private BigInteger Range(bool wide, long flags, bool live = false)
    {
        if (!Scaling(flags, wide)) return wide ? _config.PhysicalRange : _config.NormalRange;
        ushort index = wide ? (ushort)0x600A : (ushort)0x6002;
        // 600Ah counts distinguishable steps (406-B §6.3.9). Its top bit is part of
        // the range even though §5.4 limits positive positions to 63 bits.
        long bits = live ? Read(index) : Parameter(index);
        return new BigInteger(unchecked((ulong)bits));
    }

    private bool InLinearRange(BigInteger position, bool wide, long flags, bool live = false)
    {
        if (!Fits(position, wide)) return false;
        if (!Scaling(flags, wide)) return true;
        BigInteger span = Range(wide, flags, live);
        return position >= -(span / 2) && position < span - span / 2;
    }

    private BigInteger Linear(long raw, bool wide, long flags, long step)
    {
        BigInteger oriented = (flags & 8) == 0 ? raw : -(BigInteger)raw;
        return Scaling(flags, wide) ? oriented * _config.Resolution / step : oriented;
    }

    private static BigInteger Wrap(BigInteger value, BigInteger range)
    {
        var remainder = value % range;
        return remainder.Sign < 0 ? remainder + range : remainder;
    }

    private BigInteger Uncorrected(long raw, bool wide)
    {
        long flags = Parameter(0x6000);
        if (_config.IsLinear) return Linear(raw, wide, flags, Parameter(0x6005, 1));
        BigInteger position = raw;
        if (Scaling(flags, wide)) position = position * Parameter(0x6001) / _config.Resolution;
        return Wrap((flags & 1) == 0 ? position : -position, Range(wide, flags));
    }

    private BigInteger Position(long raw, byte channel, bool wide)
    {
        long offset = wide ? Read(0x650F, 1) : _config.Multi ? Read(0x650C, channel) : Read(0x6509);
        var position = Uncorrected(raw, wide) + offset;
        return _config.IsLinear ? position : Wrap(position, Range(wide, Parameter(0x6000)));
    }

    private void UpdatePosition(byte channel)
    {
        var normal = Position(_raw[channel], channel, false);
        var high = _config.HighResolution ? Position(_wide, channel, true) : 0;
        long flags = Parameter(0x6000);
        bool invalid = _config.IsLinear
            ? !InLinearRange(normal, false, flags) || (_config.HighResolution && !InLinearRange(high, true, flags))
            : high > long.MaxValue;
        _rangeFaults[channel] = invalid;
        if (invalid) return; // Hold the last complete pair of positions.
        long position = (long)normal;
        if (_config.Multi) Publish(0x6020, position, channel);
        else Publish(0x6004, position);
        Area(channel, position, false);
        if (_config.HighResolution)
        {
            Publish(0x6008, (long)high);
            Area(channel, (long)high, true);
        }
        if (_config.Cams) UpdateCams(channel, _config.HighResolution ? (long)high : position);
    }

    private void Area(byte channel, long position, bool wide)
    {
        ushort index = wide ? (ushort)0x6410 : (ushort)0x6400;
        if (!_od.TryGet(Shift(index), channel, out _)) return;
        long min = wide ? (_config.IsLinear ? long.MinValue : 0) : Read(0x650A, 2, int.MinValue);
        long max = wide ? (_config.IsLinear ? long.MaxValue : _config.PhysicalRange - 1) : Read(0x650A, 3, int.MaxValue);
        // 406-B Tables 120 and 127 set bit 0 at either physical limit. The work
        // area bits below use strict comparisons against separate software limits.
        int state = position <= min || position >= max ? 1 : 0;
        if (position < Read((ushort)(index + 1), channel, min)) state |= 4;
        if (position > Read((ushort)(index + 2), channel, max)) state |= 2;
        Publish(index, state, channel);
    }

    private void UpdateCams(byte channel, long position)
    {
        int enabled = (int)Parameter(0x6301, channel);
        int invert = (int)Parameter(0x6302, channel);
        int active = 0;
        for (int cam = 0; cam < 8; cam++)
        {
            int mask = 1 << cam;
            if ((enabled & mask) == 0) continue;
            ushort index = (ushort)((_config.HighResolution ? 0x6340 : 0x6310) + cam);
            long low = Parameter(index, channel);
            long high = Parameter((ushort)(index + 16), channel);
            long margin = (_cams[channel] & mask) != 0 ? Parameter((ushort)(index + 32), channel) : 0;
            bool above = position >= (decimal)low - margin;
            bool below = position <= (decimal)high + margin;
            if (low <= high ? above && below : above || below) active |= mask;
        }
        _cams[channel] = (byte)active;
        Publish(0x6300, (active ^ invert) & enabled, channel);
    }

    // One supplied sample completes one integration window for each selected source.
    // 406-B §6.3.15/17/19 use the position difference divided by Ti, Ti² or Ti³.
    private void UpdateMotion(byte channel, int previous, long previousWide)
    {
        ushort warnings = 0;
        for (int order = 1; order <= 3; order++)
        {
            ushort motion = (ushort)(0x6020 + 16 * order);
            ushort parameter = (ushort)(motion + 1);
            if (!_od.TryGet(Shift(motion), channel, out _)) continue;
            long source = Parameter(parameter, 1);
            bool wide = source is 3 or 4;
            bool raw = source is 2 or 4;
            long before = wide ? previousWide : previous;
            long now = wide ? _wide : _raw[channel];
            BigInteger delta = raw ? (BigInteger)now - before : Position(now, channel, wide) - Position(before, channel, wide);
            if (!_config.IsLinear)
            {
                BigInteger range = raw ? (wide ? _config.PhysicalRange : _config.NormalRange) : Range(wide, Parameter(0x6000));
                if (delta > range / 2) delta -= range;
                else if (delta < -(range / 2)) delta += range;
            }
            var value = delta * BigInteger.Pow(1000, order) * Parameter(parameter, 3, 1)
                / (BigInteger.Pow(Parameter(parameter, 2), order) * Parameter(parameter, 4, 1));
            if (value < short.MinValue || value > short.MaxValue) warnings |= (ushort)(1 << (5 + order));
            Publish(motion, (long)BigInteger.Max(short.MinValue, BigInteger.Min(short.MaxValue, value)), channel);
        }
        _warnings[channel] = warnings;
    }

    private void UpdateDiagnostics()
    {
        bool positionFault = _defect || _failedPresets.Count != 0 || Array.IndexOf(_rangeFaults, true) >= 0;
        bool diagnostic = _diagnosticFailure && (Parameter(0x6000) & 2) != 0;
        Fault = positionFault || diagnostic;
        Publish(0x6503, (positionFault ? 1 : 0) | (diagnostic ? 2 : 0));
        int warnings = 0;
        foreach (ushort bits in _warnings) warnings |= bits;
        Publish(0x6505, warnings);
    }
}
