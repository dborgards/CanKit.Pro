using System;

namespace CanKit.Pro.J1939;

/// <summary>
/// A periodic send with a replaceable payload. The PGN, priority, destination and
/// schedule stay fixed. Disposing the node or this handle stops future emissions.
/// </summary>
public sealed class J1939PeriodicSend : IDisposable
{
    private readonly J1939NodeImpl.PeriodicSchedule _schedule;

    internal J1939PeriodicSend(J1939NodeImpl.PeriodicSchedule schedule) => _schedule = schedule;

    /// <summary>
    /// Copies <paramref name="payload"/> on the calling thread. Keep it stable during
    /// the call. Each non-skipped tick takes the latest complete copy, even after an
    /// address change. Updates never modify a transfer already in progress.
    /// A failed update leaves the previous payload in use.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The payload exceeds 1785 bytes.</exception>
    /// <exception cref="ObjectDisposedException">The handle or node has been disposed.</exception>
    public void UpdatePayload(ReadOnlySpan<byte> payload) => _schedule.UpdatePayload(payload);

    /// <summary>Stops future ticks and requests cancellation of any send in flight.
    /// Frames already handed to the driver may still appear on the bus.</summary>
    public void Dispose() => _schedule.Dispose();
}
