using System;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Pro.CANopen.Application;

/// <summary>The local node's monotonic clock for tool-side profiles. A pending pause ends when
/// its deadline arrives, the caller cancels, or the local node shuts down.</summary>
public interface ICanOpenPeerClock
{
    /// <summary>Waits for a nonnegative duration on the node clock. A zero pause is already due.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The pause is negative.</exception>
    Task DelayAsync(TimeSpan pause, CancellationToken cancellationToken);
}
