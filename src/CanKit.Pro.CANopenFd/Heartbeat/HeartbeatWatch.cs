using System;
using System.Collections.Generic;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen.Nmt;

namespace CanKit.Pro.CANopenFd.Heartbeat;

/// <summary>
/// The heartbeat consumer (CiA 1301 §8.4.3, consumer heartbeat time 1016h): the producers the
/// device watches, each with its own time. Used on the actor only.
/// </summary>
/// <param name="actor">The actor the times run on, and whose clock they count on.</param>
/// <param name="silent">Called with the node-ID of a producer whose heartbeat did not come
/// within its time, and the state it indicated last.</param>
internal sealed class HeartbeatWatch(ProtocolActor actor, Action<byte, NmtState> silent)
{
    private readonly Dictionary<byte, Producer> _producers = new();

    /// <summary>
    /// Takes the consumer heartbeat time for a producer; zero ends the watch. A producer that has
    /// been heard is given the new time from now. One never heard, or silent since its event,
    /// waits for a heartbeat as before.
    /// </summary>
    public void Set(byte nodeId, TimeSpan time)
    {
        if (!_producers.TryGetValue(nodeId, out var producer))
        {
            if (time != TimeSpan.Zero) _producers[nodeId] = new Producer(time);
            return;
        }
        if (time == producer.Time) return;
        if (time == TimeSpan.Zero)
        {
            producer.Timer?.Dispose();
            _producers.Remove(nodeId);
            return;
        }
        producer.Time = time;
        if (producer.Timer is not null) Expect(nodeId, producer);
    }

    /// <summary>Ends every watch and begins those given, each waiting for a first heartbeat.</summary>
    public void Reset(IEnumerable<KeyValuePair<byte, TimeSpan>> watches)
    {
        foreach (var producer in _producers.Values) producer.Timer?.Dispose();
        _producers.Clear();
        foreach (var watch in watches) _producers[watch.Key] = new Producer(watch.Value);
    }

    /// <summary>
    /// A heartbeat of a device: if it is watched, its time starts anew. Says what the heartbeat
    /// means for the watch, so that the caller indicates it when the watch is in order again.
    /// </summary>
    public HeartbeatNews Heard(byte nodeId, NmtState state)
    {
        if (!_producers.TryGetValue(nodeId, out var producer)) return HeartbeatNews.None;
        var news = HeartbeatNews.None;
        if (producer.Silent) news |= HeartbeatNews.HeardAgain;
        // What the producer indicated last is what is expected of it: another state is the
        // unexpected one of §8.4.3, and becomes the expected one with its indication.
        if (producer.State is { } before && before != state) news |= HeartbeatNews.AnotherState;
        producer.Silent = false;
        producer.State = state;
        Expect(nodeId, producer);
        return news;
    }

    // The next heartbeat is expected within the consumer heartbeat time from now.
    private void Expect(byte nodeId, Producer producer)
    {
        producer.Timer?.Dispose();
        var clock = actor.TimeSource;
        producer.Timer = actor.ScheduleAt(TickMath.DueAt(clock.GetTimestamp(), producer.Time, clock.Frequency), () =>
        {
            producer.Timer = null;
            producer.Silent = true;
            silent(nodeId, producer.State!.Value);
        });
    }

    private sealed class Producer(TimeSpan time)
    {
        public TimeSpan Time { get; set; } = time;

        // Runs while the next heartbeat is expected. None before the first heartbeat (§9.6.19),
        // and none after the event until the producer is heard again.
        public IDisposable? Timer { get; set; }

        public bool Silent { get; set; }

        public NmtState? State { get; set; }
    }
}

/// <summary>What a heartbeat means for the watch of its producer.</summary>
[Flags]
internal enum HeartbeatNews
{
    /// <summary>Nothing: the producer is not watched, or goes on as before.</summary>
    None = 0,

    /// <summary>The producer was silent past its time and is heard again.</summary>
    HeardAgain = 1,

    /// <summary>The producer indicates another NMT state than it did last.</summary>
    AnotherState = 2,
}
