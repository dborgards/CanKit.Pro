using System;
using static CanKit.Pro.CANopen.Cia404.Cia404Blocks;

namespace CanKit.Pro.CANopen.Cia404;

public sealed partial class Cia404Device
{
    /// <summary>Runs a continuous PID cycle with the supplied x400h process value.
    /// Elapsed time and the integral/derivative times are in seconds.</summary>
    public void StepController(byte channel, double current, TimeSpan elapsed)
    {
        Channel(channel, Controller);
        if (elapsed <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(elapsed));
        double sample = Cia404Codec.Decode(_config.ValueType, Cia404Codec.Encode(_config.ValueType, current));
        Host.Post(() =>
        {
            Put(X(0x400), channel, sample);
            Regulate(channel, elapsed.TotalSeconds);
            if (_config.Has(Alarm)) Evaluate(channel);
            Flush();
        });
    }

    // Table 207 uses two's complement in an UNSIGNED16 object, in tenths of a percent.
    private static short Signed(double value) => unchecked((short)(ushort)value);

    private byte ControlBits(byte c) => (byte)((int)Read(0x6422, c)
        | ((int)Read(0x6421, c) << 2) | ((int)Read(0x6420, c) << 3));

    private void ControllerCommand(byte c, ushort index, byte value)
    {
        int mask = index switch { 0x6422 => 1, 0x6421 => 4, 0x6420 => 8, _ => (int)Read(0x6426, c) };
        int requested = index == 0x6425 ? value : value * mask;
        var state = _channels[c];
        state.Control = (byte)((state.Control & ~mask) | (requested & mask));
        Put(0x6422, c, state.Control & 1);
        Put(0x6421, c, (state.Control >> 2) & 1);
        Put(0x6420, c, (state.Control >> 3) & 1);
        Regulate(c);
        if (_config.Has(Alarm)) Evaluate(c);
    }

    private void Regulate(byte c, double seconds = 0)
    {
        var state = _channels[c];
        byte control = state.Control;
        Put(0x6425, c, control);
        double target = Read(X((control & 8) == 0 ? 0x402 : 0x403), c);
        Put(X(0x401), c, target);
        bool running = (control & 1) != 0 && !_fault;
        double output = 0;
        if (!running || (control & 4) != 0)
        {
            state.Integral = 0;
            state.PreviousError = null;
            if (running) output = Signed(Read(0x6412, c));
        }
        else
        {
            double error = target - Read(X(0x400), c);
            double gain = 1000 / Read(X(0x450), c, 100);
            double tn = Read(X(0x452), c);
            double tv = Read(X(0x454), c);
            if (tn == 0) state.Integral = 0;
            else state.Integral = Math.Max(-1000, Math.Min(1000, state.Integral + gain * error * seconds / tn));
            double derivative = seconds > 0 && state.PreviousError is double previous ? tv * (error - previous) / seconds : 0;
            if (seconds > 0) state.PreviousError = error;
            output = gain * (error + derivative) + state.Integral;
        }
        if (running) output = Math.Max(Signed(Read(0x6413, c, 64536)), Math.Min(Signed(Read(0x6414, c, 1000)), output));
        Put(0x6410, c, unchecked((ushort)(short)Math.Round(output, MidpointRounding.AwayFromZero)));
        Put(0x6427, c, running ? control : control & ~1);
    }
}
