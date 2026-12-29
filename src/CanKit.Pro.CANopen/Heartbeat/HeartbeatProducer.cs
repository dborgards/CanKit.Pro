using System;
using CanKit.Pro.Actor;

namespace CanKit.Pro.CANopen.Heartbeat;

/// <summary>
/// Sends this node's heartbeat on <c>1017h</c>'s interval. It does not watch anyone, and it
/// does not know whether a <see cref="HeartbeatConsumer"/> exists.
/// </summary>
/// <remarks>
/// Actor loop only. The object dictionary stays the configuration: the node reads <c>1017h</c>
/// and calls <see cref="Apply"/>. A flying master starts the producer the same way, by writing
/// <c>1017h</c>, rather than by owning a second timer.
/// </remarks>
internal interface IHeartbeatProducer : IDisposable
{
    /// <summary>The interval currently in force. <see cref="TimeSpan.Zero"/> means the producer is off.</summary>
    TimeSpan Interval { get; }

    /// <summary>
    /// Applies a new interval. Zero stops the producer. The same positive interval, already
    /// running, is left on its current period.
    /// </summary>
    /// <returns>True when a producer is now running and the schedule actually changed.</returns>
    bool Apply(TimeSpan interval);

    /// <summary>
    /// Drops the pending tick and arms a full period from now. Used after boot-up so the
    /// cycle starts from that heartbeat.
    /// </summary>
    void RestartCycle();
}

/// <summary>Default <see cref="IHeartbeatProducer"/>: one actor timer, rescheduled from its own callback.</summary>
/// <remarks>
/// The cycle is a grid of absolute due times one interval apart (#753, as #751 did for the SYNC).
/// It starts one interval after <see cref="Apply"/> or <see cref="RestartCycle"/>, as it always
/// did. From then on a tick is armed at its place on that grid, not one interval after the
/// previous callback happened to run, so the time a callback is late by stays with that one
/// heartbeat and is not added to every later one. After a stall of an interval or more the one
/// callback stands for the most recent place on the grid: one heartbeat leaves and the places
/// before it are skipped, not caught up.
/// </remarks>
internal sealed class HeartbeatProducer : IHeartbeatProducer
{
    private readonly IProtocolActor _actor;
    private readonly ITimeSource _time;
    private readonly Func<bool> _canEmit;
    private readonly Action _emit;
    private IDisposable? _handle;
    private TimeSpan _interval;

    // A callback already handed to the actor can still run after <see cref="Apply"/> disposes
    // its handle. The generation keeps that callback from emitting and from arming a second tick.
    private int _generation;
    private long _due;

    public HeartbeatProducer(IProtocolActor actor, ITimeSource time, Func<bool> canEmit, Action emit)
    {
        _actor = actor ?? throw new ArgumentNullException(nameof(actor));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _canEmit = canEmit ?? throw new ArgumentNullException(nameof(canEmit));
        _emit = emit ?? throw new ArgumentNullException(nameof(emit));
    }

    public TimeSpan Interval => _interval;

    public bool Apply(TimeSpan interval)
    {
        if (interval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "A heartbeat interval cannot be negative.");
        if (interval == _interval && (interval == TimeSpan.Zero || _handle is not null))
            return false;

        _generation++;
        _handle?.Dispose();
        _handle = null;
        _interval = interval;
        if (interval <= TimeSpan.Zero)
            return false;
        Schedule();
        return true;
    }

    public void RestartCycle()
    {
        if (_interval <= TimeSpan.Zero) return;
        _generation++;
        _handle?.Dispose();
        _handle = null;
        Schedule();
    }

    public void Dispose()
    {
        _generation++;
        _handle?.Dispose();
        _handle = null;
        _interval = TimeSpan.Zero;
    }

    // A new grid: the first tick one interval from now.
    private void Schedule()
    {
        _due = TickMath.DueAt(_time.GetTimestamp(), _interval, _time.Frequency);
        Arm();
    }

    // The tick at _due. The actor takes a delay, so the place on the grid is turned into what is
    // left until it. Rounding that delay cannot add up: the next place is counted from _due.
    private void Arm()
    {
        int generation = _generation;
        long due = _due;
        long remaining = Math.Max(0, due - _time.GetTimestamp());
        _handle = _actor.Schedule(TickMath.RemainingFromTicks(remaining, _time.Frequency), () =>
        {
            try
            {
                if (generation != _generation || !_canEmit()) return;
                _emit();
            }
            finally
            {
                if (generation == _generation && _canEmit() && _interval > TimeSpan.Zero)
                {
                    long period = Math.Max(1, TickMath.ToTicks(_interval, _time.Frequency));
                    long skipped = Math.Max(0, _time.GetTimestamp() - due) / period;
                    _due = due + ((skipped + 1) * period);
                    Arm();
                }
            }
        });
    }
}
