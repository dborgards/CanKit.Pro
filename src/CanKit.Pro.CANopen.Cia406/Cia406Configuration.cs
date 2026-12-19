using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Encoder class in 650Eh bits 0 to 2.</summary>
public enum Cia406Class { C1 = 1, C2 = 2, C3 = 3 }

/// <summary>Encoder type in 1000h bits 16 to 23, independent of the class.</summary>
public enum Cia406EncoderType : byte
{
    SingleTurnAbsolute = 1,
    MultiTurnAbsolute = 2,
    SingleTurnElectronic = 3,
    IncrementalRotary = 4,
    IncrementalRotaryElectronic = 5,
    IncrementalLinear = 6,
    IncrementalLinearElectronic = 7,
    AbsoluteLinear = 8,
    AbsoluteLinearCyclic = 9,
    MultiSensor = 10,
    MultiTurnHighResolution = 11,
}

/// <summary>Operating parameters at 6000h and corresponding status at 6500h.</summary>
[Flags]
public enum Cia406OperatingParameters : ushort
{
    None = 0,
    CounterClockwise = 1,
    CommissioningDiagnostics = 2,
    Scaling = 4,
    Backward = 8,
    HighResolutionScaling = 16,
}

/// <summary>One default TPDO shared by the CC and FD mapping tables, with absolute addresses.</summary>
public readonly record struct Cia406DefaultPdo(int Number, ushort Index, byte Subindex, byte Bits, byte TransmissionType);

/// <summary>Physical characteristics and optional functions of one encoder.</summary>
public sealed class Cia406Configuration
{
    /// <summary>By default a single-turn C2 device with scaling and presets.</summary>
    public Cia406Class Class { get; init; } = Cia406Class.C2;
    /// <summary>Type advertised in 1000h or 67FFh.</summary>
    public Cia406EncoderType EncoderType { get; init; } = Cia406EncoderType.SingleTurnAbsolute;
    /// <summary>Logical device number, zero through seven.</summary>
    public int LogicalDevice { get; init; }
    /// <summary>Counts per turn for rotary sensors, nanometres per count for linear sensors.</summary>
    public uint Resolution { get; init; } = 4096;
    /// <summary>Physical rotary travel in turns, up to 40 bits on high-resolution devices.</summary>
    public long Revolutions { get; init; } = 1;
    /// <summary>Number of channels for type 0Ah. Other types have one channel.</summary>
    public byte Channels { get; init; } = 1;
    /// <summary>Enables the additional 64-bit measurement on a C3 linear encoder.</summary>
    public bool HighResolutionLinear { get; init; }
    /// <summary>Expose eight electronic cams per channel.</summary>
    public bool Cams { get; init; }
    /// <summary>Physical accuracy in bits, zero when unspecified.</summary>
    public byte AccuracyBits { get; init; }
    /// <summary>Use the node's shared 1029h layout on a composite device.</summary>
    public bool UseNodeErrorBehavior { get; init; }
    /// <summary>Linear sensors report signed positions.</summary>
    public bool IsLinear => IsLinearType(EncoderType);
    /// <summary>Whether TPDO 3 and the 64-bit position objects are present.</summary>
    public bool HighResolution => EncoderType == Cia406EncoderType.MultiTurnHighResolution || HighResolutionLinear;
    internal bool Multi => EncoderType == Cia406EncoderType.MultiSensor;
    internal ushort ErrorCode => Multi ? (ushort)0x5062 : IsLinear ? (ushort)0x5060 : (ushort)0x5050;
    internal long PhysicalRange => Resolution * Revolutions;
    internal long NormalRange => IsLinear ? uint.MaxValue : Math.Min(1L << 31, PhysicalRange);
    internal static bool IsLinearType(Cia406EncoderType type) => type is >= Cia406EncoderType.IncrementalLinear and <= Cia406EncoderType.MultiSensor;

    /// <summary>Rejects reserved types and combinations with no corresponding wire representation.</summary>
    public void Validate()
    {
        if (Class is < Cia406Class.C1 or > Cia406Class.C3) throw new ArgumentOutOfRangeException(nameof(Class));
        if (EncoderType is < Cia406EncoderType.SingleTurnAbsolute or > Cia406EncoderType.MultiTurnHighResolution)
            throw new ArgumentOutOfRangeException(nameof(EncoderType));
        if (LogicalDevice is < 0 or > 7) throw new ArgumentOutOfRangeException(nameof(LogicalDevice));
        if (Resolution is 0 or > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(Resolution));
        if (Channels is 0 or 255 || (!Multi && Channels != 1)) throw new ArgumentOutOfRangeException(nameof(Channels));
        if (HighResolutionLinear && (!IsLinear || Multi)) throw new ArgumentException("HighResolutionLinear requires a single linear sensor.");
        if (HighResolution && Class != Cia406Class.C3) throw new ArgumentException("High resolution requires C3.");
        if (Revolutions < 1 || Revolutions > (HighResolution ? 0xFF_FFFF_FFFFL : uint.MaxValue)
            || Revolutions > (HighResolution ? long.MaxValue : 1L << 31) / Resolution
            || (Revolutions != 1 && (IsLinear || EncoderType == Cia406EncoderType.SingleTurnAbsolute)))
            throw new ArgumentOutOfRangeException(nameof(Revolutions));
    }

    /// <summary>Device type with default mapping and no Safety producer.</summary>
    public CanOpenDeviceType DeviceType
    {
        get { Validate(); return new CanOpenDeviceType(406u | ((uint)EncoderType << 16)); }
    }

    /// <summary>TPDO 1 is asynchronous. TPDOs 2 and 3 transmit on every SYNC.</summary>
    public IReadOnlyList<Cia406DefaultPdo> DefaultPdos
    {
        get
        {
            Validate();
            var mappings = new List<Cia406DefaultPdo>();
            void Map(int number, ushort index, byte sub, byte bits, byte transmission) =>
                mappings.Add(new Cia406DefaultPdo(CanOpenLogicalDeviceAddressing.PdoNumber(LogicalDevice, number),
                    CanOpenLogicalDeviceAddressing.Index(LogicalDevice, index), sub, bits, transmission));
            ushort position = Multi ? (ushort)0x6020 : (ushort)0x6004;
            byte sensor = Multi ? (byte)1 : (byte)0;
            Map(1, position, sensor, 32, 254);
            Map(2, position, sensor, 32, 1);
            // 406-C/F Annex A and DS406 define 6008h as VAR at subindex zero.
            if (HighResolution) Map(3, 0x6008, 0, 64, 1);
            return mappings.AsReadOnly();
        }
    }
}
