using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.Addressing;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.J1939;

/// <summary>The last Address Claimed or Cannot Claim observed for one NAME.</summary>
public sealed class J1939Device
{
    internal J1939Device(J1939Name name, byte? address, DateTimeOffset lastSeen)
    {
        Name = name;
        Address = address;
        LastSeen = lastSeen;
    }

    /// <summary>The 64-bit identity carried by the claim.</summary>
    public J1939Name Name { get; }

    /// <summary>The advertised source address, or <c>null</c> for Cannot Claim (0xFE).
    /// Several NAMEs can advertise the same address during a contest.</summary>
    public byte? Address { get; }

    /// <summary>UTC when the observer read this claim. Repeated claims refresh it.
    /// Application traffic does not. A past observation gives no guarantee of reachability.</summary>
    public DateTimeOffset LastSeen { get; }
}

/// <summary>A first observation or a change of advertised source address.</summary>
public sealed class J1939DeviceChangedEventArgs : EventArgs
{
    internal J1939DeviceChangedEventArgs(J1939Device device, J1939Device? previous, J1939Name[] conflicts)
    {
        Device = device;
        Previous = previous;
        ConflictingNames = Array.AsReadOnly(conflicts);
    }

    /// <summary>The new observation.</summary>
    public J1939Device Device { get; }

    /// <summary>The previous observation of this NAME, or <c>null</c> for a new participant.</summary>
    public J1939Device? Previous { get; }

    /// <summary>Other observed NAMEs whose last claim advertised the same address.
    /// Always empty for Cannot Claim.</summary>
    public IReadOnlyList<J1939Name> ConflictingNames { get; }
}

/// <summary>
/// Tracks J1939 participants by NAME. <see cref="Listen"/> is entirely passive.
/// <see cref="Observe"/> also allows active discovery through a local node.
/// </summary>
public sealed class J1939Network : IDisposable
{
    private readonly J1939NodeImpl? _node;
    private readonly ProtocolActor? _actor;
    private readonly ISubscription _claims;
    private readonly CancellationTokenRegistration _nodeDisposal;
    private readonly CancellationTokenSource _stop = new();
    private readonly BackgroundExceptionDispatcher _events = new();
    private readonly object _gate = new();
    private readonly Dictionary<J1939Name, J1939Device> _devices = new();
    private Scan? _scan;
    private volatile bool _disposed;

    internal J1939Network(ICanBusService service, J1939NodeImpl? node, ProtocolActor? actor, CancellationToken lifetime)
    {
        _node = node;
        _actor = actor;
        // The echo bit belongs to the host. A sibling on this service is a participant too.
        // Exclude the local identity here only. The node still arbitrates equal NAMEs.
        _claims = service.Subscribe(IsClaim, CanBusService.DefaultBufferCapacity, includeEcho: true);
        var stop = _stop.Token;
        _nodeDisposal = lifetime.Register(Dispose);
        ReaderCompletion = ReadClaimsAsync(stop);
    }

    internal Task ReaderCompletion { get; }

    /// <summary>Listens without opening a node, claiming an address or answering requests.
    /// The caller retains ownership of <paramref name="service"/>.</summary>
    public static J1939Network Listen(ICanBusService service)
        => new(service ?? throw new ArgumentNullException(nameof(service)), null, null, default);

    /// <summary>Observes the bus of a node opened by <see cref="J1939Node"/>, excluding its
    /// own NAME. Observation sends nothing. The node continues its normal protocol behaviour.
    /// Disposing the node also disposes this observer.</summary>
    /// <exception cref="NotSupportedException">The node was not opened by <see cref="J1939Node"/>.</exception>
    public static J1939Network Observe(IJ1939Node node)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        if (node is not J1939NodeImpl local)
            throw new NotSupportedException("Network discovery requires a node opened by J1939Node.Open.");
        return local.ObserveNetwork();
    }

    /// <summary>Raised in observation order on the thread pool for a new NAME or a change
    /// of address, including transitions to or from Cannot Claim. Repeats only refresh LastSeen.</summary>
    public event EventHandler<J1939DeviceChangedEventArgs>? DeviceChanged;

    /// <summary>Reports a failed reader or a throwing event handler on the thread pool.</summary>
    public event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>Returns a point-in-time copy of all participants heard since observation began,
    /// ordered by NAME. Entries do not expire.</summary>
    public IReadOnlyList<J1939Device> GetSnapshot()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            DrainClaims();
            return _devices.Values.OrderBy(d => d.Name).ToArray();
        }
    }

    /// <summary>
    /// Sends a global Request for Address Claimed and returns one entry per NAME heard during
    /// the driver call and for <paramref name="window"/> after driver acceptance, ordered by NAME.
    /// Waiting for a TX echo does not extend this interval. If the service supplies no
    /// transmit timestamps, the interval starts when the observer issues the request.
    /// Unsolicited claims in this interval also count. Earlier observations stay in
    /// <see cref="GetSnapshot"/> only.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The window is not positive.</exception>
    /// <exception cref="InvalidOperationException">This observer is passive or already scanning.</exception>
    /// <exception cref="J1939NoAddressException">The node has no claimed address.</exception>
    /// <exception cref="ObjectDisposedException">The observer or node was disposed.</exception>
    public async Task<IReadOnlyList<J1939Device>> DiscoverAsync(TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        if (_node is null || _actor is null)
            throw new InvalidOperationException("Use J1939Network.Observe(node) for active discovery.");
        cancellationToken.ThrowIfCancellationRequested();

        var scan = new Scan();
        using var linked = BeginScan(scan, cancellationToken);
        try
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = linked.Token.Register(() => cancelled.TrySetCanceled(cancellationToken));
            var time = _actor.TimeSource;
            long issued = time.GetTimestamp();
            var request = _node.RequestPgnWithTimestampsAsync(J1939Pgn.AddressClaimed, J1939Pgn.GlobalAddress, linked.Token);
            if (await Task.WhenAny(request, cancelled.Task).ConfigureAwait(false) != request)
            {
                // A custom service may ignore cancellation while awaiting TX confirmation.
                _ = request.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                linked.Token.ThrowIfCancellationRequested();
            }
            var stamps = await request.ConfigureAwait(false);
            long start = stamps.Handoff != 0 ? stamps.Handoff : issued;
            long end = TickMath.DueAt(stamps.Transmit != 0 ? stamps.Transmit : start, window, time.Frequency);
            lock (_gate)
            {
                ThrowIfDisposed();
                scan.SetWindow(start, end);
            }
            await ClockTimeout.WaitUntilAsync(_actor, end, linked.Token).ConfigureAwait(false);
            lock (_gate)
            {
                ThrowIfDisposed();
                DrainClaims();
                return scan.Heard.Values.OrderBy(d => d.Name).ToArray();
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
            throw new ObjectDisposedException(nameof(J1939Network));
        }
        finally
        {
            lock (_gate) _scan = null;
        }
    }

    private CancellationTokenSource BeginScan(Scan scan, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_scan is not null) throw new InvalidOperationException("A scan is already running.");
            DrainClaims();
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            _scan = scan; // A response can arrive inside the driver's transmit call.
            return linked;
        }
    }

    private sealed class Scan
    {
        internal readonly Dictionary<J1939Name, J1939Device> Heard = new();
        private List<(J1939Device Device, long Arrival)>? _pending = new();
        private long _start;
        private long _end;

        internal void Record(J1939Device device, long arrival)
        {
            if (_pending is not null) _pending.Add((device, arrival));
            else if (arrival >= _start && arrival < _end) Heard[device.Name] = device;
        }

        // RawCan returns both timestamps with the confirmation. Until then a late claim
        // for the same NAME must not overwrite an earlier, punctual one.
        internal void SetWindow(long start, long end)
        {
            _start = start;
            _end = end;
            var pending = _pending!;
            _pending = null;
            foreach (var claim in pending) Record(claim.Device, claim.Arrival);
        }
    }

    private static bool IsClaim(CanFrameEvent input)
    {
        var frame = input.Frame;
        if (!frame.IsExtendedFrame || frame.FrameKind != CanFrameType.Can20 || frame.IsRemoteFrame ||
            frame.IsErrorFrame || frame.Data.Length != 8) return false;
        var id = J1939Id.Decompose((uint)frame.ID);
        // Address Claimed is PDU1, so PDU Specific is its destination.
        return J1939Pgn.IsAddressClaim(id.Pgn) && id.PduSpecific == J1939Pgn.GlobalAddress
            && id.SourceAddress != J1939Pgn.GlobalAddress;
    }

    private async Task ReadClaimsAsync(CancellationToken stop)
    {
        try
        {
            while (await _claims.WaitToReadAsync(stop).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    DrainClaims();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception ex) when (!IsFatal(ex)) { _events.Raise(this, BackgroundExceptionOccurred, ex); }
        finally { Dispose(); }
    }

    internal static bool IsFatal(Exception error)
        => error is OutOfMemoryException or StackOverflowException or AccessViolationException;

    // All reads, including a final drain at the deadline, share the same lock. Drain up
    // to one full buffer so new arrivals cannot hold up a snapshot or disposal forever.
    private void DrainClaims()
    {
        for (int i = 0; i < CanBusService.DefaultBufferCapacity && _claims.TryRead(out var input); i++)
        {
            var name = J1939Name.FromBytes(input.Frame.Data.ToArray());
            if (_node?.Name == name) continue;
            byte sa = J1939Id.Decompose((uint)input.Frame.ID).SourceAddress;
            var device = new J1939Device(name, sa == J1939Pgn.NullAddress ? null : sa, DateTimeOffset.UtcNow);
            _devices.TryGetValue(name, out var previous);
            _devices[name] = device;
            if (_scan is { } scan)
            {
                long arrival = input.HostArrivalTimestamp != 0 ? input.HostArrivalTimestamp : _actor!.TimeSource.GetTimestamp();
                scan.Record(device, arrival);
            }

            if (previous is null || previous.Address != device.Address)
                ReportChange(device, previous);
        }
    }

    private void ReportChange(J1939Device device, J1939Device? previous)
    {
        var handlers = DeviceChanged;
        if (handlers is null) return;
        // Derive conflicts from the same snapshot. Moving or losing an address replaces
        // the NAME's only entry, so the former address cannot retain a stale reference.
        var conflicts = device.Address is byte address
            ? _devices.Values.Where(d => d.Address is byte claimed && claimed == address && d.Name != device.Name)
                .Select(d => d.Name).ToArray()
            : Array.Empty<J1939Name>();
        var args = new J1939DeviceChangedEventArgs(device, previous, conflicts);
        _events.Post(() =>
        {
            foreach (EventHandler<J1939DeviceChangedEventArgs> handler in handlers.GetInvocationList())
            {
                try { handler(this, args); }
                catch (Exception ex) when (!IsFatal(ex)) { _events.Raise(this, BackgroundExceptionOccurred, ex); }
            }
        });
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(J1939Network));
    }

    /// <summary>Stops observation, releases the subscription and ends a pending scan.
    /// The node and service remain open. Already queued notifications may still run.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _nodeDisposal.Dispose();
        using (_claims)
        using (_stop)
            _stop.Cancel();
    }
}
