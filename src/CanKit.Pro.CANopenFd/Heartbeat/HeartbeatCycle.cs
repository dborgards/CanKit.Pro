using System;
using CanKit.Pro.Actor;

namespace CanKit.Pro.CANopenFd.Heartbeat;

/// <summary>
/// The cycle of the heartbeat producer (CiA 1301 §8.4.3, producer heartbeat time 1017h): a grid
/// of due instants one producer time apart. Used on the actor only.
/// </summary>
/// <param name="actor">The actor the cycle runs on, and whose clock it counts on.</param>
/// <param name="due">Called at each place of the grid. Returns whether the cycle goes on.</param>
internal sealed class HeartbeatCycle(ProtocolActor actor, Func<bool> due)
{
    private IDisposable? _timer;

    /// <summary>The producer heartbeat time. Zero: no heartbeat (§9.6.20).</summary>
    public TimeSpan Time { get; private set; }

    /// <summary>
    /// Takes another producer heartbeat time. In a device that communicates the cycle starts
    /// anew with it, one producer time from now (§8.4.3); the time the cycle has already leaves
    /// the grid where it is.
    /// </summary>
    public void Set(TimeSpan time, bool communicating)
    {
        if (time == Time) return;
        Time = time;
        if (communicating) Begin();
    }

    /// <summary>A new grid: the first heartbeat one producer time from now.</summary>
    public void Begin()
    {
        End();
        if (Time == TimeSpan.Zero) return;
        var clock = actor.TimeSource;
        Arm(TickMath.DueAt(clock.GetTimestamp(), Time, clock.Frequency));
    }

    /// <summary>Ends the cycle. The time stays.</summary>
    public void End() => _timer?.Dispose();

    private void Arm(long at)
    {
        _timer = actor.ScheduleAt(at, () =>
        {
            if (!due()) return;
            // The next place of the grid that is still ahead. Counted from this place and not
            // from the clock, so that a tick handled late moves nothing: it is one heartbeat,
            // and the places it has passed meanwhile are left out.
            var clock = actor.TimeSource;
            long period = TickMath.ToTicks(Time, clock.Frequency);
            long passed = (clock.GetTimestamp() - at) / period;
            Arm(at + ((passed + 1) * period));
        });
    }
}
