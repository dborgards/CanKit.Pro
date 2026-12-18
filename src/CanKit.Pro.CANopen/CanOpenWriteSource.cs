namespace CanKit.Pro.CANopen;

/// <summary>The source of a committed object dictionary write reported to a profile.</summary>
public enum CanOpenWriteKind
{
    Dictionary,
    Sdo,
    Rpdo,
    Mpdo,
    Srdo,
}

/// <summary>The service that committed a dictionary write. For a command callback,
/// AnsweringRpdo is set only when the node will also tell this claimant of that reception.</summary>
public readonly record struct CanOpenWriteSource(CanOpenWriteKind Kind, int? AnsweringRpdo = null)
{
    /// <summary>For a command designated as the application's <see cref="Application.CanOpenApplicationRequirements.RpdoTrigger"/>,
    /// counts NMT stops, resets and communication failure onsets reported to the application
    /// between commit and delivery. A trigger written by SDO or the local dictionary is counted
    /// the same way. All other entries report zero.</summary>
    public uint TriggerInterruptionCount { get; init; }
}
