using System;
using System.Collections.Generic;
using System.Linq;
using CanKit.Pro.Reliability;

namespace CanKit.Pro.CANopen.Heartbeat;

/// <summary>
/// Watches heartbeat producers named by <c>1016h</c>. It does not send heartbeats, and it does
/// not know whether a <see cref="HeartbeatProducer"/> exists.
/// </summary>
/// <remarks>
/// Actor loop only. Each watched node-id has its own deadline. It is not armed when the watch is
/// installed: CiA 301 v4.2.0 §7.5.2.19 starts the monitoring with the first heartbeat received
/// from the producer, whose state is unknown until then (#760). So a producer that never
/// appears is not reported here; waiting for a node to appear is the business of whoever boots
/// it. Every received heartbeat rearms that one watch. A producer that has been heard stays
/// known when the time of its watch is changed: the new time runs from the change, since a
/// producer that falls silent at that very moment would otherwise never be reported.
/// <see cref="TimedOut"/> is the only signal; a flying master subscribes to it instead of
/// sharing the producer's timer.
/// </remarks>
internal interface IHeartbeatConsumer : IDisposable
{
    /// <summary>True when <paramref name="producerNodeId"/> is in the current watch set.</summary>
    bool IsWatching(byte producerNodeId);

    /// <summary>
    /// Replaces the watch set. An entry whose node-id and timeout are unchanged keeps its
    /// deadline, or goes on waiting for its first heartbeat. An entry whose timeout changed
    /// starts the new time now if its producer had been heard, and goes on waiting if not. A
    /// node-id that was not watched before waits for the first heartbeat of its producer.
    /// </summary>
    void Replace(IReadOnlyDictionary<byte, TimeSpan> watches);

    /// <summary>
    /// A heartbeat arrived from <paramref name="producerNodeId"/>. Starts that watch's time, or
    /// starts it anew, when one exists.
    /// </summary>
    void NoteReceived(byte producerNodeId);

    /// <summary>
    /// Starts the time of a watch that still waits for its first heartbeat, as that heartbeat
    /// would: for a producer the caller knows to be on the bus by other means. A watch whose time
    /// is running, or that has already timed out, is left as it is.
    /// </summary>
    void Start(byte producerNodeId);

    /// <summary>
    /// Raised on the actor when a watched producer stays silent for its timeout. The watch is
    /// rearmed before the event, so a producer that stays silent times out again.
    /// </summary>
    event Action<byte, TimeSpan>? TimedOut;
}

/// <summary>Default <see cref="IHeartbeatConsumer"/>: one deadline per watched producer.</summary>
internal sealed class HeartbeatConsumer : IHeartbeatConsumer
{
    private readonly IDeadlineScheduler _scheduler;
    private readonly Dictionary<byte, Watch> _watches = new();

    public HeartbeatConsumer(IDeadlineScheduler scheduler)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
    }

    public event Action<byte, TimeSpan>? TimedOut;

    public bool IsWatching(byte producerNodeId) => _watches.ContainsKey(producerNodeId);

    public void Replace(IReadOnlyDictionary<byte, TimeSpan> watches)
    {
        if (watches is null) throw new ArgumentNullException(nameof(watches));

        var stale = _watches
            .Where(kv => !watches.TryGetValue(kv.Key, out var timeout) || timeout != kv.Value.Timeout)
            .Select(kv => kv.Key)
            .ToList();
        var heard = new HashSet<byte>();
        foreach (var nodeId in stale)
        {
            if (_watches[nodeId].Deadline is { } deadline)
            {
                heard.Add(nodeId);
                deadline.Dispose();
            }
            _watches.Remove(nodeId);
        }

        foreach (var kv in watches)
        {
            if (_watches.ContainsKey(kv.Key)) continue;
            var producer = kv.Key;
            var watch = new Watch(kv.Value);
            if (heard.Contains(producer)) watch.Deadline = _scheduler.Arm(kv.Value, () => OnMissed(producer));
            _watches[producer] = watch;
        }
    }

    public void NoteReceived(byte producerNodeId)
    {
        if (!_watches.TryGetValue(producerNodeId, out var watch)) return;
        var deadline = watch.Deadline;
        if (deadline is null || deadline.IsExpired || deadline.IsCancelled || !deadline.Rearm(watch.Timeout))
        {
            deadline?.Dispose();
            watch.Deadline = _scheduler.Arm(watch.Timeout, () => OnMissed(producerNodeId));
        }
    }

    public void Start(byte producerNodeId)
    {
        if (!_watches.TryGetValue(producerNodeId, out var watch) || watch.Deadline is not null) return;
        watch.Deadline = _scheduler.Arm(watch.Timeout, () => OnMissed(producerNodeId));
    }

    public void Dispose()
    {
        foreach (var watch in _watches.Values)
            watch.Deadline?.Dispose();
        _watches.Clear();
    }

    private void OnMissed(byte producerNodeId)
    {
        if (!_watches.TryGetValue(producerNodeId, out var watch)) return;
        watch.Deadline?.Dispose();
        watch.Deadline = _scheduler.Arm(watch.Timeout, () => OnMissed(producerNodeId));
        TimedOut?.Invoke(producerNodeId, watch.Timeout);
    }

    private sealed class Watch
    {
        public Watch(TimeSpan timeout) => Timeout = timeout;

        public TimeSpan Timeout { get; }
        public IDeadline? Deadline { get; set; }
    }
}
