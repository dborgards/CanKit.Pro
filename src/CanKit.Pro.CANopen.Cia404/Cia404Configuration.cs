using System;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>One standalone measuring device. Each configured block has the same number
/// of channels. A digital channel represents a group of eight lines.</summary>
public sealed class Cia404Configuration
{
    /// <summary>Number of channels per block, 1 to 199.</summary>
    public int Channels { get; init; } = 1;

    /// <summary>Numeric bank of all xNNNh objects in the simulation.</summary>
    public OdDataType ValueType { get; init; } = OdDataType.Integer32;

    /// <summary>Blocks in the generated dictionary.</summary>
    public Cia404Blocks Blocks { get; init; } = Cia404Blocks.AnalogInput;

    /// <summary>Specific function announced by 1000h.</summary>
    public Cia404Function Function { get; init; }

    /// <summary>Number of comparators per alarm channel if the alarm block is present.</summary>
    public int AlarmsPerChannel { get; init; } = 1;

    /// <summary>Use the x120h to x124h calibration points instead of gain and offset.</summary>
    public bool TwoPointScaling { get; init; }

    /// <summary>Power up analog channels in normal operation instead of mode zero.</summary>
    public bool EnableOnBoot { get; init; }

    /// <summary>Manufacturer mapping, specific function, block mask and profile number.</summary>
    public CanOpenDeviceType DeviceType => new(0x80000194u | ((uint)Blocks << 16) | ((uint)Function << 23));

    internal bool Has(Cia404Blocks block) => (Blocks & block) != 0;

    internal void Validate()
    {
        if (Channels is < 1 or > Cia404Objects.MaxChannels) throw new ArgumentOutOfRangeException(nameof(Channels));
        if (Blocks == 0 || (byte)Blocks > 127) throw new ArgumentOutOfRangeException(nameof(Blocks));
        if (AlarmsPerChannel is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(AlarmsPerChannel));
        if (Function > Cia404Function.Euromap75) throw new ArgumentOutOfRangeException(nameof(Function));
        if (Function == Cia404Function.Euromap75 && !Has(Cia404Blocks.AnalogInput | Cia404Blocks.Alarm))
            throw new ArgumentException("EUROMAP 75 requires an input or alarm block.", nameof(Blocks));
    }
}
