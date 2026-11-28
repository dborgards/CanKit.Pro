using System;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Pro.CANopen.Application;

/// <summary>The local node's monotonic clock for tool-side profiles. A pending pause ends when
/// its deadline arrives, the caller cancels, or the local node shuts down.</summary>
internal interface ICanOpenPeerClock
{
    Task DelayAsync(TimeSpan pause, CancellationToken cancellationToken);
}
