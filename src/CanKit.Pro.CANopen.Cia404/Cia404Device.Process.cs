using System;
using System.Threading;
using static CanKit.Pro.CANopen.Cia404.Cia404Blocks;

namespace CanKit.Pro.CANopen.Cia404;

public sealed partial class Cia404Device
{
    /// <summary>Posts a raw field sample. The channel number starts at one. Use the raw
    /// integer value before applying the decimal places of 6102h.</summary>
    public void SetMeasurement(byte channel, double fieldValue, bool sensorFault = false)
    {
        var state = Channel(channel, AnalogInput);
        double value = Cia404Codec.Decode(_config.ValueType, Cia404Codec.Encode(_config.ValueType, fieldValue));
        Host.Post(() =>
        {
            state.Field = value;
            state.SensorFault = sensorFault;
            Measure(channel);
            if (_config.Has(Device)) Put(0x6F20, channel, (byte)((int)Read(0x6F20, channel) + 1));
            if (_config.Has(Alarm)) Evaluate(channel);
            Flush();
        });
    }

    /// <summary>Sets eight input lines before polarity inversion. Bit zero is the first line.</summary>
    public void SetDigitalInputs(byte channel, byte lines)
    {
        var state = Channel(channel, DigitalInput);
        Host.Post(() =>
        {
            state.Digital = lines;
            UpdateDigitalInput(channel);
            Flush();
        });
    }

    /// <summary>Current terminal output including fault override and polarity.</summary>
    public byte ReadDigitalOutputs(byte channel) => Channel(channel, DigitalOutput).Output;

    /// <summary>Current analog output FV including fault override.</summary>
    public double ReadAnalogOutput(byte channel) => Volatile.Read(ref Channel(channel, AnalogOutput).AnalogOutput);

    private void UpdateDigitalInput(byte c) => Put(0x6000, c, _channels[c].Digital ^ (int)Read(0x6002, c));

    private double Quantize(double value)
    {
        double limited = Math.Max(_minimum, Math.Min(_maximum, value));
        return _config.ValueType == OdDataType.Real32 ? (float)limited : Math.Round(limited, MidpointRounding.AwayFromZero);
    }

    private double Scale(byte c, int start, double input)
    {
        double x1 = Read(X(start), c, 1);
        double y1 = Read(X(start + 1), c, 1);
        double x2 = Read(X(start + 2), c, 2);
        double y2 = Read(X(start + 3), c, 2);
        return y1 + (input - x1) * (y2 - y1) / (x2 - x1);
    }

    private double BaseValue(byte c) => _config.TwoPointScaling
        ? Scale(c, 0x120, _channels[c].Field)
        : _channels[c].Field * Read(0x6126, c, 1);

    private ushort Offset => _config.TwoPointScaling ? X(0x124) : (ushort)0x6127;

    private void Measure(byte c)
    {
        var state = _channels[c];
        bool enabled = ReadFlag(0x6112, c, fallback: true);
        var status = state.Changed ? Cia404InputStatus.DictionaryChanged : Cia404InputStatus.Valid;
        bool invalid = !enabled || state.SensorFault;
        double scaled = BaseValue(c) + Read(Offset, c);
        double pv = Quantize(scaled);
        double net = pv - Read(X(0x138), c);
        if (invalid) status |= Cia404InputStatus.Invalid;
        else
        {
            if (scaled > Read(X(0x149), c, _maximum)) status |= Cia404InputStatus.PositiveOverload;
            if (scaled < Read(X(0x148), c, _minimum)) status |= Cia404InputStatus.NegativeOverload;
            if (scaled > _maximum || scaled < _minimum) status |= Cia404InputStatus.Invalid;
            PublishInput(c, 0, 0x100, state.Field);
            PublishInput(c, 1, 0x130, pv);
            PublishInput(c, 2, 0x140, Quantize(net));
        }
        Put(0x6150, c, (byte)status);
        if (_config.Function != Cia404Function.Generic)
            Put(0x6152, c, ((byte)status & 7) | (state.SensorFault ? 0x1000 : 0));
        Error(0x5030, c, enabled && state.SensorFault, 3);
        Error(0xF001, c, ((int)status & 6) != 0, 0);
        Error(0xF020, c, !invalid && (net < _minimum || net > _maximum), 0);
    }

    private void PublishInput(byte c, int slot, int offset, double value)
    {
        var state = _channels[c];
        double delta = Read(X(offset + 3), c);
        bool trigger = delta > 0 && Math.Abs(value - state.LastEvent[slot]) >= delta;
        if (slot != 0)
        {
            double low = Read(X(offset + 4), c);
            double high = Read(X(offset + 5), c);
            double h = Read(X(offset + 6), c);
            int previous = state.LimitState[slot];
            int next = 0;
            if (low < high)
            {
                if (value >= high || (previous > 0 && value > high - h)) next = 1;
                else if (value <= low || (previous < 0 && value < low + h)) next = -1;
            }
            trigger |= previous != next;
            state.LimitState[slot] = next;
        }
        if (trigger) state.LastEvent[slot] = value;
        Put(X(offset), c, value, trigger);
    }

    private void InputCommand(byte c, ushort index, byte value)
    {
        int bits = index switch
        {
            0x6125 => 2,
            0x6139 => 4,
            _ => value & (int)Read(0x6161, c),
        };
        var state = _channels[c];
        // A sensor fault freezes the published PV. Its raw sample is not a calibration reference.
        // Acknowledge dictionary changes independently of the sensor state.
        if (state.SensorFault) bits &= 8;
        if ((bits & 2) != 0)
        {
            double baseline = BaseValue(c);
            double offset = _config.TwoPointScaling ? Quantize(-baseline) : (float)-baseline;
            // A rounded offset must still give a representable zero, including at the
            // asymmetric endpoints of signed integer banks.
            bool failed = double.IsInfinity(offset) || !Quantize(baseline + offset).Equals(0d);
            Error(0x6311, c, failed, 3);
            if (!failed)
            {
                Put(Offset, c, offset);
                state.Changed = true;
            }
        }
        if ((bits & 4) != 0)
        {
            Put(X(0x138), c, Quantize(BaseValue(c) + Read(Offset, c)));
            state.Changed = true;
        }
        if ((bits & 8) != 0) state.Changed = false;
        Measure(c);
        if (_config.Has(Alarm)) Evaluate(c);
    }

    private void ApplyOutputs(byte c, Cia404Blocks changed = DigitalOutput | AnalogOutput)
    {
        // A direct field write can differ from the scaled PV until the next analog command.
        var outputs = _config.Blocks & changed;
        var state = _channels[c];
        if ((outputs & DigitalOutput) != 0)
        {
            int polarity = (int)Read(0x6202, c);
            int mask = (int)Read(0x6206, c, 255);
            state.Output = _fault
                ? (byte)((state.Output & ~mask) | (((int)Read(0x6207, c) ^ polarity) & mask))
                : (byte)((int)Read(0x6200, c) ^ polarity);
        }
        if ((outputs & AnalogOutput) == 0) return;
        double output;
        if (_fault)
        {
            if (!ReadFlag(0x6340, c, fallback: true)) return;
            output = Read(X(0x341), c);
        }
        else if (!ReadFlag(0x6312, c, fallback: true)) output = 0;
        else output = Scale(c, 0x320, Read(X(0x300), c)) + Read(X(0x324), c);
        SetOutput(c, output);
    }

    private void SetOutput(byte c, double output)
    {
        double value = Quantize(output);
        Volatile.Write(ref _channels[c].AnalogOutput, value);
        Put(X(0x330), c, value);
        Error(0xF002, c, output < _minimum || output > _maximum, 5);
    }

    private void ZeroOutput(byte c)
    {
        double reference = Math.Min(Read(X(0x321), c, 1), Read(X(0x323), c, 2));
        double offset = reference - Scale(c, 0x320, Read(X(0x300), c));
        Put(X(0x324), c, Quantize(offset));
        ApplyOutputs(c, AnalogOutput);
    }
}
