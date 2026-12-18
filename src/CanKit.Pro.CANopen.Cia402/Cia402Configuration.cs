using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>Device type field of 1000h (CiA 402-3 Tables 1 and 2).</summary>
public enum Cia402DriveType
{
    /// <summary>Frequency converter.</summary>
    FrequencyConverter = 1,
    /// <summary>Servo drive.</summary>
    ServoDrive = 2,
    /// <summary>Stepper motor.</summary>
    StepperMotor = 4,
}

/// <summary>Requested and displayed mode codes (CiA 402-2 Table 54).</summary>
public enum Cia402Mode : sbyte
{
    /// <summary>No change requested, or no mode assigned in the display.</summary>
    None = 0,
    /// <summary>Profile position.</summary>
    ProfilePosition = 1,
    /// <summary>Velocity using the vl objects.</summary>
    Velocity = 2,
    /// <summary>Profile velocity.</summary>
    ProfileVelocity = 3,
    /// <summary>Profile torque.</summary>
    ProfileTorque = 4,
    /// <summary>Homing.</summary>
    Homing = 6,
    /// <summary>Interpolated position.</summary>
    InterpolatedPosition = 7,
    /// <summary>Cyclic synchronous position.</summary>
    CyclicSyncPosition = 8,
    /// <summary>Cyclic synchronous velocity.</summary>
    CyclicSyncVelocity = 9,
    /// <summary>Cyclic synchronous torque.</summary>
    CyclicSyncTorque = 10,
    /// <summary>Cyclic synchronous torque with commutation angle.</summary>
    CyclicSyncTorqueWithCommutationAngle = 11,
    /// <summary>Profile position with additional feedback.</summary>
    ProfilePositionWithFeedback = 12,
    /// <summary>Profile velocity with additional feedback.</summary>
    ProfileVelocityWithFeedback = 13,
    /// <summary>Homing with additional feedback.</summary>
    HomingWithFeedback = 14,
    /// <summary>Cyclic synchronous position with additional feedback.</summary>
    CyclicSyncPositionWithFeedback = 15,
    /// <summary>Cyclic synchronous velocity with additional feedback.</summary>
    CyclicSyncVelocityWithFeedback = 16,
}

/// <summary>Configuration of one simulated axis using the PDO sets of CiA 402-3 §6.</summary>
public sealed class Cia402Configuration
{
    /// <summary>Zero-based logical device number, from 0 to 7.</summary>
    public int LogicalDevice { get; init; }

    /// <summary>Drive type advertised by the device.</summary>
    public Cia402DriveType DriveType { get; init; } = Cia402DriveType.ServoDrive;

    /// <summary>Select the type-specific PDO set of §6.3 or §6.4. The default uses §6.2.</summary>
    public bool TypeSpecificMapping { get; init; }

    /// <summary>Supported local modes. The first is selected at power-on.</summary>
    public IReadOnlyList<Cia402Mode> Modes { get; init; } = Array.AsReadOnly(new[]
    {
        Cia402Mode.ProfilePosition, Cia402Mode.ProfileVelocity, Cia402Mode.ProfileTorque,
        Cia402Mode.Velocity, Cia402Mode.Homing, Cia402Mode.CyclicSyncPosition,
        Cia402Mode.CyclicSyncVelocity, Cia402Mode.CyclicSyncTorque,
    });

    /// <summary>Use the node's existing 1029h layout, for example when sharing a node with CiA 408.
    /// The drive then leaves the optional internal error class to that profile.</summary>
    public bool UseNodeErrorBehavior { get; init; }

    /// <summary>Interval of an optional process model on the node clock.</summary>
    public TimeSpan ProcessInterval { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>Device type with the selected mapping and no manufacturer bits.</summary>
    public CanOpenDeviceType DeviceType => new(((uint)DriveType << 16) | (TypeSpecificMapping ? 1u << 22 : 0) | Cia402Profile.Number);

    /// <summary>Highest PDO number of this axis.</summary>
    public int RequiredPdoCount => CanOpenLogicalDeviceAddressing.PdoNumber(LogicalDevice,
        !TypeSpecificMapping ? 8 : DriveType == Cia402DriveType.FrequencyConverter ? 1 : 5);

    /// <summary>Bit of 6502h for a standard mode. The feedback modes have a different ordering
    /// in Table 59 than in Table 54.</summary>
    public static uint ModeBit(Cia402Mode mode) => mode switch
    {
        Cia402Mode.HomingWithFeedback => 1u << 4,
        Cia402Mode.CyclicSyncPositionWithFeedback => 1u << 13,
        Cia402Mode.CyclicSyncVelocityWithFeedback => 1u << 14,
        >= Cia402Mode.ProfilePosition and <= Cia402Mode.ProfileTorque or
            >= Cia402Mode.Homing and <= Cia402Mode.ProfileVelocityWithFeedback => 1u << ((int)mode - 1),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    internal uint Validate()
    {
        if (DriveType is not (Cia402DriveType.FrequencyConverter or Cia402DriveType.ServoDrive or Cia402DriveType.StepperMotor))
            throw new ArgumentOutOfRangeException(nameof(DriveType));
        if (ProcessInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ProcessInterval));
        if (Modes is null || Modes.Count == 0) throw new ArgumentException("Select at least one drive mode.", nameof(Modes));
        uint mask = 0;
        foreach (var mode in Modes)
        {
            if (mode is not (Cia402Mode.ProfilePosition or Cia402Mode.ProfileVelocity or Cia402Mode.ProfileTorque
                or Cia402Mode.Velocity or Cia402Mode.Homing or Cia402Mode.CyclicSyncPosition
                or Cia402Mode.CyclicSyncVelocity or Cia402Mode.CyclicSyncTorque))
                throw new ArgumentOutOfRangeException(nameof(Modes), mode, "Unsupported simulation mode.");
            uint bit = ModeBit(mode);
            if ((mask & bit) != 0) throw new ArgumentException("Duplicate drive mode.", nameof(Modes));
            mask |= bit;
        }
        if (TypeSpecificMapping && DriveType == Cia402DriveType.FrequencyConverter && (mask & ModeBit(Cia402Mode.Velocity)) == 0)
            throw new ArgumentException("The frequency converter PDO set requires velocity mode.", nameof(Modes));
        return mask;
    }
}
