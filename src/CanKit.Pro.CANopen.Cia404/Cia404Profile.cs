using System;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>Implemented blocks in bits 16 to 22 of object 1000h.</summary>
[Flags]
public enum Cia404Blocks : byte
{
    None = 0,
    DigitalInput = 1,
    AnalogInput = 2,
    DigitalOutput = 4,
    AnalogOutput = 8,
    Controller = 16,
    Alarm = 32,
    Device = 64,
}

/// <summary>Specific function in bits 23 to 26 of object 1000h.</summary>
public enum Cia404Function : byte
{
    Generic = 0,
    Euromap66 = 1,
    Euromap75 = 2,
}

/// <summary>Input status at 6150h. Bits 1 and 2 are mutually exclusive.</summary>
[Flags]
public enum Cia404InputStatus : byte
{
    Valid = 0,
    Invalid = 1,
    PositiveOverload = 2,
    NegativeOverload = 4,
    SynchronizationLost = 8,
    TedsWarning = 16,
    TedsPresent = 32,
    DictionaryChanged = 64,
}

/// <summary>Alarm type at 6508h + (alarm - 1) * 10h.</summary>
public enum Cia404AlarmType : byte
{
    Disabled = 0,
    SensorFault = 1,
    AboveOrEqual = 2,
    Below = 3,
    DifferenceAbove = 4,
    DifferenceBelow = 5,
    InWindow = 6,
    OutOfWindow = 7,
    AboveAfterClear = 0x12,
    BelowAfterClear = 0x13,
    DifferenceAboveAfterClear = 0x14,
    DifferenceBelowAfterClear = 0x15,
    InWindowAfterClear = 0x16,
    OutOfWindowAfterClear = 0x17,
}

/// <summary>Actions on a state change, 6509h and following alarms.</summary>
[Flags]
public enum Cia404AlarmAction : byte
{
    None = 0,
    Emergency = 1,
    InternalAlarm = 2,
    RisingInterrupt = 4,
    FallingInterrupt = 8,
}

/// <summary>Write-only signatures in little-endian wire order.</summary>
public static class Cia404Signatures
{
    public const uint Calibrate = 0x696C6163;
    public const uint Zero = 0x6F72657A;
    /// <summary>Figure 16 spells "tara".</summary>
    public const uint Tare = 0x61726174;
}

/// <summary>CiA 404 profile descriptor for a CANopen profile catalogue.</summary>
public sealed class Cia404Profile : ICanOpenProfile
{
    /// <inheritdoc />
    public ushort ProfileNumber => 404;
    /// <inheritdoc />
    public string Name => "CiA 404";

    /// <summary>Creates a peer without issuing any SDO. The profile uses absolute indices
    /// throughout 6000h to 9FFFh and does not support a shifted device.</summary>
    public Cia404Peer CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        CanOpenCobId.ValidateNodeId(peerNodeId);
        if (logicalDevice is null) throw new ArgumentNullException(nameof(logicalDevice));
        if (logicalDevice.Index != 0 || logicalDevice.DeviceType.ProfileNumber != ProfileNumber
            || logicalDevice.DeviceType.HasFurtherLogicalDevices)
            throw new ArgumentException("Expected a standalone CiA 404 device.", nameof(logicalDevice));
        return new Cia404Peer(this, node, peerNodeId, logicalDevice);
    }

    ICanOpenProfilePeer ICanOpenProfile.CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
        => CreatePeer(node, peerNodeId, logicalDevice);
}
