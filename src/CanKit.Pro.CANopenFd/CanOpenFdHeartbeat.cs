using CanKit.Pro.CANopen.Nmt;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// A heartbeat of another device (CiA 1301 §8.4.3): the node-ID it came from and the NMT state
/// it carries.
/// </summary>
/// <param name="NodeId">The node-ID of the heartbeat producer, 01h to 7Fh.</param>
/// <param name="State">The NMT state the producer indicates. A boot-up message is indicated
/// as <see cref="NmtState.Initializing"/> (§8.3.2).</param>
public readonly record struct CanOpenFdHeartbeat(byte NodeId, NmtState State);

/// <summary>Whether a heartbeat event has occurred or is over (CiA 1301 §8.4.2 Table 11).</summary>
public enum HeartbeatEventStatus
{
    /// <summary>The event has occurred.</summary>
    Occurred,

    /// <summary>The event is over: the producer is heard again.</summary>
    Resolved,
}

/// <summary>What a heartbeat event is about (CiA 1301 §8.4.2 Table 11).</summary>
public enum HeartbeatEventReason
{
    /// <summary>No heartbeat within the consumer heartbeat time.</summary>
    TimeOut,

    /// <summary>The producer indicates another NMT state than it did before.</summary>
    StateChange,
}

/// <summary>
/// A heartbeat event of a producer the device watches (CiA 1301 §8.4.2 Table 11).
/// </summary>
/// <param name="NodeId">The node-ID of the heartbeat producer.</param>
/// <param name="Status">Whether the event has occurred or is over.</param>
/// <param name="Reason">What the event is about.</param>
/// <param name="State">The NMT state the producer indicated last: for a time out the one
/// before it fell silent, for a state change the new one.</param>
public readonly record struct CanOpenFdHeartbeatEvent(byte NodeId, HeartbeatEventStatus Status, HeartbeatEventReason Reason, NmtState State);
