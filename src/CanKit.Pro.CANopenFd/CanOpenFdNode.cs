using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// A CANopen FD device on a CAN FD bus (CiA 1301 v1.1.0, FR-COFD-001). It runs the NMT state
/// machine of §5.4.3, sends its boot-up message (§8.3), obeys the NMT service as NMT server and
/// requests it as NMT manager (§8.2).
/// </summary>
/// <remarks>
/// <para>
/// Every frame the device sends is a CAN FD frame in base format, and only such frames are taken:
/// classical frames, extended frames and remote frames are not CANopen FD communication objects
/// (§7.2).
/// </para>
/// <para>
/// The state machine lives on one actor. Frames, timers and the requests of the application are
/// handled there one after the other, so no state is touched from two threads.
/// </para>
/// <para>
/// Several devices may share one bus service. What one of them sends reaches the others, as it
/// does for the classical node.
/// </para>
/// </remarks>
public sealed class CanOpenFdNode : ICanOpenFdNode
{
    private const byte StartRemoteNode = 0x01, StopRemoteNode = 0x02, EnterPreOperational = 0x80,
        ResetApplication = 0x81, ResetCommunication = 0x82;

    // The device whose reader is reporting a failure on this thread, if any.
    [ThreadStatic]
    private static CanOpenFdNode? t_readerReporting;

    private readonly ICanBusService _service;
    private readonly bool _ownsService;
    private readonly ProtocolActor _actor;
    private readonly bool _ownsActor;
    private readonly ISubscription _subscription;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;
    private readonly TaskCompletionSource<bool> _cameUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Held from taking a frame off the subscription until it is handed to the actor, so that
    // whoever holds it afterwards knows nothing taken is still on its way there.
    private readonly object _readGate = new();

    // Orders the requests of the application: each is chained behind the one before it.
    private readonly object _requestGate = new();
    private Task _lastRequest = Task.CompletedTask;

    // Actor only. The device's own requests, for all devices or for its own node-ID, whose frame
    // the bus has yet to hand back as an echo: command specifier and address.
    private readonly List<(byte CommandSpecifier, byte Address)> _awaitingEcho = new();

    // Actor only. While the boot-up message is with the bus: the NMT requests that arrived
    // meanwhile, with the instant the bus service took them.
    private readonly List<(byte[] Data, long Arrival)> _early = new();
    private bool _bootUpWithTheBus;

    private int _state = (int)NmtState.Initializing;
    private int _pending;
    private int _started;
    private int _disposed;

    /// <summary>
    /// Opens a CANopen FD device on <paramref name="service"/>. It is switched on by
    /// <see cref="StartAsync"/>, after the handlers of its events are in place.
    /// </summary>
    /// <param name="service">The bus service the device sends and receives on.</param>
    /// <param name="nodeId">The node-ID, 01h to 7Fh.</param>
    /// <param name="options">Settings; the defaults when <see langword="null"/>.</param>
    /// <param name="leaveOpen"><see langword="false"/> to dispose <paramref name="service"/> with the
    /// device. A device that could not be opened has taken nothing over: the service stays open and
    /// with the caller.</param>
    /// <exception cref="ArgumentOutOfRangeException">The node-ID or a setting is out of range.</exception>
    public CanOpenFdNode(ICanBusService service, byte nodeId, CanOpenFdNodeOptions? options = null, bool leaveOpen = true)
        : this(service, nodeId, options ?? new CanOpenFdNodeOptions(), ownsService: !leaveOpen, actor: null)
    {
    }

    // Test seam: an actor on a clock the test moves.
    internal CanOpenFdNode(ICanBusService service, byte nodeId, CanOpenFdNodeOptions options, bool ownsService, ProtocolActor? actor)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        if (nodeId is < CanOpenCobId.MinNodeId or > CanOpenCobId.MaxNodeId)
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "A node-ID is 01h to 7Fh.");
        options.Validate();
        NodeId = nodeId;
        _ownsService = ownsService;
        _ownsActor = actor is null;
        _actor = actor ?? new ProtocolActor();
        try
        {
            // Echoes included, as for the classical node: several devices may share one service,
            // and an adapter marks what one of them sends as this host's echo for the others. The
            // echo of this device's own request is told apart where the frame is handled.
            _subscription = service.Subscribe(IsCommunicationObject, includeEcho: true);
        }
        catch
        {
            if (_ownsActor) _actor.Dispose();
            _lifetime.Dispose();
            throw;
        }
        _actor.BackgroundExceptionOccurred += OnActorException;
        _reader = Task.Run(ReadAsync);
    }

    /// <summary>The settings the device was opened with.</summary>
    public CanOpenFdNodeOptions Options { get; }

    /// <inheritdoc />
    public byte NodeId { get; }

    /// <inheritdoc />
    public byte NetworkId => Options.NetworkId;

    /// <inheritdoc />
    public NmtState State => (NmtState)Volatile.Read(ref _state);

    /// <inheritdoc />
    public event EventHandler<NmtState>? NmtStateChanged;

    /// <inheritdoc />
    public event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The device is switched on already.");
        _actor.Post(EnterResetApplication);
        return cancellationToken.CanBeCanceled ? UnlessCancelledAsync(_cameUp.Task, cancellationToken) : _cameUp.Task;
    }

    // The task, or its cancellation, whichever comes first. The task itself goes on.
    private static async Task UnlessCancelledAsync(Task task, CancellationToken cancellationToken)
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled))
        {
            if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
                throw new OperationCanceledException(cancellationToken);
        }
        await task.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task SendNmtCommandAsync(NmtCommand command, byte nodeId = 0, CancellationToken cancellationToken = default)
    {
        if (command is not (NmtCommand.Start or NmtCommand.Stop or NmtCommand.EnterPreOperational
            or NmtCommand.ResetNode or NmtCommand.ResetCommunication))
            throw new ArgumentOutOfRangeException(nameof(command), command, "The NMT protocol defines start, stop, enter pre-operational, reset node and reset communication.");
        if (nodeId > CanOpenCobId.MaxNodeId)
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "An NMT address is 00h for all devices or a node-ID, 01h to 7Fh.");
        ThrowIfDisposed();
        return RequestNmtAsync((byte)command, nodeId, cancellationToken);
    }

    private Task RequestNmtAsync(byte commandSpecifier, byte address, CancellationToken cancellationToken)
    {
        // One request at a time: the next is sent when the one before it was transmitted and, where
        // it concerns this device, carried out. So requests that overlap reach the bus and this
        // device in the order they were made, whatever the bus does with two sends at once.
        lock (_requestGate)
        {
            var request = RequestAfterAsync(_lastRequest, commandSpecifier, address, cancellationToken);
            _lastRequest = request;
            return request;
        }
    }

    private async Task RequestAfterAsync(Task previous, byte commandSpecifier, byte address, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            await Ended(previous).ConfigureAwait(false);

            // §8.2.2.1: a manager controls its own state by local services. A request to all
            // devices, or to this device's own node-ID, is one to this device as well.
            bool own = address == 0 || address == NodeId;

            // §5.4.5 Table 5: the NMT service is there in pre-operational, operational and stopped.
            // Asked and handed to the bus in one piece of the actor's work, so that the state
            // cannot change in between.
            var sending = await _actor.PostAsync(
                () =>
                {
                    // Asked again here: the actor still does the work it was given before the
                    // device was disposed.
                    ThrowIfDisposed();
                    if (State == NmtState.Initializing) return null;
                    if (own) _awaitingEcho.Add((commandSpecifier, address));
                    return SendAsync(CanOpenCobId.NmtCommand, new[] { commandSpecifier, address }, cancellationToken);
                },
                cancellationToken).ConfigureAwait(false);
            if (sending is null)
                throw new InvalidOperationException("The NMT service is not available in NMT state initialization.");

            var confirmation = default(TxConfirmation);
            try
            {
                confirmation = await sending.ConfigureAwait(false);
            }
            finally
            {
                // Confirmed or not, or thrown by the bus: the actor settles what the device makes
                // of its own request.
                if (own) await _actor.PostAsync(() => OwnRequestEnded(commandSpecifier, address, confirmation), CancellationToken.None).ConfigureAwait(false);
            }
            if (!confirmation.Confirmed)
                throw new CanOpenTransportException($"The NMT request 0x{commandSpecifier:X2} was not confirmed: {confirmation.FailureReason}.");
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    // Ends when the task has, however it ended.
    private static Task Ended(Task task) => task.IsCompleted
        ? Task.CompletedTask
        : task.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // Actor only. The device's own request has ended on the bus.
    private void OwnRequestEnded(byte commandSpecifier, byte address, TxConfirmation confirmation)
    {
        // Only a transmission the bus confirmed by an echo is handed back as one. For every other
        // outcome none is to come, and a frame that looks like it is another device's.
        if (!confirmation.Confirmed || confirmation.IsApproximated) _awaitingEcho.Remove((commandSpecifier, address));
        if (confirmation.Confirmed) Indicate(commandSpecifier);
    }

    // ---- NMT state machine, §5.4.3. Actor only. ----

    private void EnterResetApplication()
    {
        // The application-related parameters are reset here. There are none yet.
        EnterResetCommunication();
    }

    private void EnterResetCommunication()
    {
        SetState(NmtState.Initializing);
        // Waiting for node-ID and resetting: the node-ID and the network-ID are in range since the
        // device was opened, and there are no communication parameters to reset yet. What is left
        // is the sub-state request boot-up, which the device leaves only when the message is out.
        RequestBootUp();
    }

    private void RequestBootUp()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _bootUpWithTheBus = true;
        Interlocked.Increment(ref _pending);
        _ = BootUpAsync();
    }

    private async Task BootUpAsync()
    {
        var confirmation = default(TxConfirmation);
        try
        {
            confirmation = await SendAsync(CanOpenCobId.HeartbeatBase + NodeId, new byte[] { 0x00 }, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Deliberately every exception: what a bus or its driver throws is not this package's
            // to list. Not transmitted, then; the device stays where it is and asks again, and the
            // reason goes to whoever listens.
            Report(error);
        }
        try
        {
            await _actor.PostAsync(() => BootUpEnded(confirmation), CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The device was disposed while the message was on its way.
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private void BootUpEnded(TxConfirmation confirmation)
    {
        _bootUpWithTheBus = false;
        var early = _early.ToArray();
        _early.Clear();
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!confirmation.Confirmed)
        {
            // No NMT service reaches the device in this sub-state (§5.4.5), so nothing can ask for
            // a second boot-up message while this one waits.
            _actor.Schedule(Options.BootUpRetryInterval, RequestBootUp);
            return;
        }

        SetState(NmtState.PreOperational);
        _cameUp.TrySetResult(true);

        // A request can follow the boot-up message faster than its confirmation gets here. What
        // the bus service took no earlier than it handed the boot-up message over was sent to a
        // device that had announced itself, and is carried out now, in the order of its arrival.
        // A service that does not say when it handed the message over leaves nothing to compare
        // with, and the request is one from initialization; so is one without an instant, zero.
        long handedOver = confirmation.HostHandoffTimestamp;
        foreach (var (data, arrival) in early)
        {
            if (handedOver != 0 && arrival >= handedOver) Address(data);
        }
    }

    private void OnNmt(byte[] data, bool isEcho, long arrival)
    {
        // The protocol is a command specifier and an address (§8.2.3). What follows them is
        // padding. A message without an address is not the protocol.
        if (data.Length < 2) return;
        // The device's own request, handed back by the bus. The local service has carried it out
        // or is about to; an echo that matches none is what another device on this service sent.
        if (isEcho && _awaitingEcho.Remove((data[0], data[1]))) return;
        if (_bootUpWithTheBus)
        {
            _early.Add((data, arrival));
            return;
        }
        Address(data);
    }

    private void Address(byte[] data)
    {
        byte address = data[1];
        if (address != 0 && address != NodeId) return;
        Indicate(data[0]);
    }

    // §5.4.3.3 Table 3. A request for the state the device is in is ignored, and so is a command
    // specifier the protocol reserves.
    private void Indicate(byte commandSpecifier)
    {
        // §5.4.5 Table 5: no NMT service in the two reset sub-states. And none for a device that
        // was disposed while this was on its way to it.
        if (State == NmtState.Initializing || Volatile.Read(ref _disposed) != 0) return;
        switch (commandSpecifier)
        {
            case StartRemoteNode: SetState(NmtState.Operational); break;
            case StopRemoteNode: SetState(NmtState.Stopped); break;
            case EnterPreOperational: SetState(NmtState.PreOperational); break;
            case ResetApplication: EnterResetApplication(); break;
            case ResetCommunication: EnterResetCommunication(); break;
        }
    }

    private void SetState(NmtState state)
    {
        if (State == state) return;
        Volatile.Write(ref _state, (int)state);
        Raise(state);
    }

    private void Raise(NmtState state)
    {
        var handlers = NmtStateChanged;
        if (handlers is null) return;
        // One subscriber at a time: one that throws is reported and keeps nothing from the others.
        foreach (var subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<NmtState>)subscriber)(this, state);
            }
            catch (Exception error)
            {
                // Deliberately every exception: a handler is the application's code.
                Report(error);
            }
        }
    }

    // ---- Frames ----

    // §7.2: CAN FD base frame format, with or without bit rate switching. Nothing else is a
    // communication object of this device. A remote frame is a classical frame: CAN FD has none.
    private static bool IsCommunicationObject(CanFrameEvent received)
    {
        var frame = received.Frame;
        return frame.FrameKind == CanFrameType.CanFd && !frame.IsErrorFrame && !frame.IsExtendedFrame
            && (uint)frame.ID == CanOpenCobId.NmtCommand;
    }

    private async Task<TxConfirmation> SendAsync(uint canId, byte[] payload, CancellationToken cancellationToken)
    {
        using var frame = CanFrame.Fd(unchecked((int)canId), payload, BRS: Options.BitRateSwitch);
        return await _service.SendConfirmedAsync(frame, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _subscription.WaitToReadAsync(_lifetime.Token).ConfigureAwait(false))
            {
                lock (_readGate)
                {
                    while (_subscription.TryRead(out var received))
                    {
                        // The filter of the subscription has let only NMT through so far.
                        var data = received.Frame.Data.ToArray();
                        bool isEcho = received.IsEcho;
                        long arrival = received.HostArrivalTimestamp;
                        _actor.Post(() => OnNmt(data, isEcho, arrival));
                    }
                }
            }
        }
        catch (Exception error)
        {
            // Deliberately every exception: the subscription is the bus service's, and so is what
            // it throws. It ended by the device's disposal, which is no news, or by a failure,
            // after which the device hears nothing any more.
            var outer = t_readerReporting;
            t_readerReporting = this;
            try
            {
                Report(error);
            }
            finally
            {
                t_readerReporting = outer;
            }
        }
    }

    // Test seam: ends when the device has stopped taking frames from its subscription.
    internal Task ReaderForTests => _reader;

    // Test seam: how long a disposal waits for the reader to end.
    internal TimeSpan ReaderShutdownTimeout { get; set; } = TimeSpan.FromSeconds(2);

    // Test seam: the sends and requests of the device that have not ended yet.
    internal int PendingForTests => Volatile.Read(ref _pending);

    // Test seam: everything delivered so far has been handled, and nothing the device sent for it
    // is still on its way, except for the sends the bus says it holds. Reads no clock.
    internal async Task SettleForTestsAsync(Func<int>? held = null)
    {
        held ??= static () => 0;
        do
        {
            // In and out: whatever the reader had taken when this was entered is with the actor.
            Monitor.Enter(_readGate);
            Monitor.Exit(_readGate);
            await _actor.PostAsync(() => { }).ConfigureAwait(false);
            while (Volatile.Read(ref _pending) != held()) await Task.Yield();
            await _actor.PostAsync(() => { }).ConfigureAwait(false);
        }
        while (Volatile.Read(ref _pending) != held());
    }

    private void OnActorException(object? sender, Exception error) => Report(error);

    private void Report(Exception error)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var handlers = BackgroundExceptionOccurred;
        if (handlers is null) return;
        // One subscriber at a time, as the actor does: one that throws ends neither the others'
        // notification nor the work that reported.
        foreach (var subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<Exception>)subscriber)(this, error);
            }
            catch (Exception)
            {
                // Deliberately every exception, and dropped: this is the last place a failure is
                // reported to, so there is nowhere left for the failure of a listener.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(CanOpenFdNode));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Whoever waits for the device to come up learns that it will not. Read at once, so that
        // a task nobody waits for is not an unobserved failure later.
        if (_cameUp.TrySetException(new ObjectDisposedException(nameof(CanOpenFdNode)))) _ = _cameUp.Task.Exception;
        _lifetime.Cancel();
        _subscription.Dispose();
        // Not from inside the reader: a listener that disposes the device when the reader reports
        // its failure would wait for the very task it runs in.
        if (!ReferenceEquals(t_readerReporting, this)) _reader.Wait(ReaderShutdownTimeout);
        _actor.BackgroundExceptionOccurred -= OnActorException;
        if (_ownsActor) _actor.Dispose();
        if (_ownsService) _service.Dispose();
        _lifetime.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
