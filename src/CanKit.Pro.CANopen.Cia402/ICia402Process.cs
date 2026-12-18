using System;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>Actual values in the drive's object units. The application owns the physical motion.
/// ModeError indicates a following, slippage or homing error as appropriate.</summary>
public readonly record struct Cia402Feedback(
    long Position, int Velocity, short Torque, uint DigitalInputs = 0, bool HomingAttained = false,
    bool ModeError = false, bool InternalLimitActive = false, bool Warning = false);

/// <summary>One sample for an application-supplied plant. Targets are meaningful only
/// in OperationEnabled. In profile position mode Position is the accepted set-point,
/// including relative moves. Other modes expose the target objects directly.</summary>
public readonly record struct Cia402ProcessData(
    Cia402State State, Cia402Mode Mode, ushort ControlWord, long Position, int Velocity, short Torque,
    uint DigitalOutputs, Cia402Feedback Actual, TimeSpan Elapsed);

/// <summary>Optional synchronous model called on the node actor. Implementations must not block.</summary>
public interface ICia402Process
{
    /// <summary>Advances the model and returns the actual values for this cycle.</summary>
    Cia402Feedback Step(Cia402ProcessData data);
}
