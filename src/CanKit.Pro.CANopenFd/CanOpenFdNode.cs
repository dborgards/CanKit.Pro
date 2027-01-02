using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd.Heartbeat;
using CanKit.Pro.CANopenFd.Usdo;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// A CANopen FD device on a CAN FD bus (CiA 1301 v1.1.0, FR-COFD-001). It runs the NMT state
/// machine of §5.4.3, sends its boot-up message (§8.3), obeys the NMT service as NMT server and
/// requests it as NMT manager (§8.2), with a local service for its own state.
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
internal sealed partial class CanOpenFdNode : ICanOpenFdNode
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
    private readonly CancellationToken _stop;
    private readonly Task _reader;
    private readonly TaskCompletionSource<bool> _cameUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _disposeDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The thread on which the device's disposal is calling out, or 0: while it cancels the token
    // and disposes the subscription, and while it releases what the device owns. What those call
    // back runs inside the disposal, on that thread. Kept by the device and not by the thread, so
    // that the disposal of another device in between takes nothing from it.
    private int _disposingOn;

    // Held from taking a frame off the subscription until it is handed to the actor, so that
    // whoever holds it afterwards knows nothing taken is still on its way there.
    private readonly object _readGate = new();

    // Orders the requests of the application: each is chained behind the one before it.
    private readonly object _requestGate = new();
    private Task _lastRequest = Task.CompletedTask;

    // Actor only. While the boot-up message is with the bus: the NMT requests that arrived
    // meanwhile, with the instant the bus service took them.
    private readonly List<(byte[] Data, long Arrival)> _early = new();
    private bool _bootUpWithTheBus;

    // Actor only. The instant the bus service was handed the boot-up message that was confirmed
    // last: from when on a request was sent to a device that had announced itself. Zero when the
    // service gave none.
    private long _announcedAt;

    private int _state = (int)NmtState.Initializing;
    private int _pending;
    private int _started;
    private int _disposed;

    // Opened through CanOpenFd.OpenNode. Tests open it with the defaults here.
    internal CanOpenFdNode(ICanBusService service, byte nodeId, CanOpenFdNodeOptions? options = null, bool leaveOpen = true)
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
        if (options.HeartbeatConsumers.ContainsKey(nodeId))
            throw new ArgumentException("A device does not watch its own heartbeat (CiA 1301 §9.6.19).", nameof(options));
        _producerTimeAtPowerOn = CanOpenFdNodeOptions.HeartbeatTime(options.ProducerHeartbeatTime, nameof(options), allowZero: true);
        _watchedAtPowerOn = [.. options.HeartbeatConsumers.Select(static watch =>
            new KeyValuePair<byte, TimeSpan>(watch.Key, CanOpenFdNodeOptions.HeartbeatTime(watch.Value, nameof(options), allowZero: false)))];
        _ownsActor = actor is null;
        _actor = actor ?? new ProtocolActor();
        _cycle = new HeartbeatCycle(_actor, OnHeartbeatDue);
        _watch = new HeartbeatWatch(_actor, OnSilent);
        try
        {
            // Echoes included, as for the classical node: several devices may share one service,
            // and an adapter marks what one of them sends as this host's echo for the others. The
            // device's own request comes back the same way, on some adapters without the mark, and
            // is carried out like theirs: the two cannot be told apart, and need not be.
            _subscription = service.Subscribe(IsCommunicationObject, includeEcho: true);
        }
        catch
        {
            if (_ownsActor) _actor.Dispose();
            _lifetime.Dispose();
            throw;
        }
        _stop = _lifetime.Token;
        _actor.BackgroundExceptionOccurred += OnActorException;
        // A service the device owns is one nobody else listens to: what fails in it, the receive
        // loop of an adapter for instance, is the device's to report. A shared service reports to
        // whoever holds it, once, and not through every device on it.
        if (_ownsService) _service.BackgroundExceptionOccurred += OnServiceException;
        _reader = Task.Run(ReadAsync).ContinueWith(static (read, node) => ReaderEnded((CanOpenFdNode)node!, read), this,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <inheritdoc />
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
        BeforePowerOnForTests?.Invoke();
        _actor.Post(PowerOn);
        return cancellationToken.CanBeCanceled ? UnlessCancelled(_cameUp.Task, cancellationToken) : _cameUp.Task;
    }

    // The task, or the cancellation, whichever comes first. The task itself goes on.
    private static Task UnlessCancelled(Task task, CancellationToken cancellationToken)
    {
        var either = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => either.TrySetCanceled(cancellationToken));
        task.ContinueWith(
            ended =>
            {
                registration.Dispose();
                if (ended.Exception is not { } failure)
                {
                    either.TrySetResult(true);
                    return;
                }
                // Read at once, as in Dispose: a task nobody waits for is no unobserved failure.
                either.TrySetException(failure.InnerExceptions);
                _ = either.Task.Exception;
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return either.Task;
    }

    /// <inheritdoc />
    public Task SendNmtCommandAsync(NmtCommand command, byte nodeId = 0, CancellationToken cancellationToken = default)
    {
        byte commandSpecifier = CommandSpecifier(command);
        if (nodeId > CanOpenCobId.MaxNodeId)
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "An NMT address is 00h for all devices or a node-ID, 01h to 7Fh.");
        // One request at a time: the next is sent when the one before it has ended. So requests
        // that overlap reach the bus in the order they were made, whatever the bus does with two
        // sends at once.
        lock (_requestGate)
        {
            var request = RequestAfterAsync(_lastRequest, commandSpecifier, nodeId, cancellationToken);
            _lastRequest = request;
            return request;
        }
    }

    /// <inheritdoc />
    public Task ApplyNmtCommandAsync(NmtCommand command, CancellationToken cancellationToken = default)
    {
        byte commandSpecifier = CommandSpecifier(command);
        ThrowIfDisposed();
        return _actor.PostAsync(
            () =>
            {
                ThrowIfDisposed();
                // §5.4.5 Table 5: as for a request from the bus.
                if (State == NmtState.Initializing)
                    throw new InvalidOperationException("The NMT service is not available in NMT state initialization.");
                Indicate(commandSpecifier);
            },
            cancellationToken);
    }

    private static byte CommandSpecifier(NmtCommand command) =>
        command is NmtCommand.Start or NmtCommand.Stop or NmtCommand.EnterPreOperational or NmtCommand.ResetNode or NmtCommand.ResetCommunication
            ? (byte)command
            : throw new ArgumentOutOfRangeException(nameof(command), command, "The NMT protocol defines start, stop, enter pre-operational, reset node and reset communication.");

    private async Task RequestAfterAsync(Task previous, byte commandSpecifier, byte address, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            await Ended(previous).ConfigureAwait(false);
            // Disposed before the request was made, or while it waited for its turn: nothing of
            // the device is touched any more, its token least of all.
            ThrowIfDisposed();

            // Ended by the caller's token or by the disposal of the device, whichever comes first:
            // a request that is with the bus does not outlive the device on a service it shares.
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop);
            try
            {
                // §5.4.5 Table 5: the NMT service is there in pre-operational, operational and
                // stopped. Asked and handed to the bus in one piece of the actor's work, so that
                // the state cannot change in between.
                var sending = await _actor.PostAsync(
                    () =>
                    {
                        // Asked again here: the actor still does the work it was given before the
                        // device was disposed.
                        ThrowIfDisposed();
                        return State == NmtState.Initializing ? null : SendAsync(CanOpenCobId.NmtCommand, new[] { commandSpecifier, address }, either.Token);
                    },
                    cancellationToken).ConfigureAwait(false);
                if (sending is null)
                    throw new InvalidOperationException("The NMT service is not available in NMT state initialization.");

                // §8.2.2: the service is unconfirmed, so this is all of it. What the device itself
                // makes of a request for all devices or for its own node-ID is not decided here:
                // it carries out what the bus hands back, and the application has the local
                // service for a bus that hands nothing back.
                var confirmation = await sending.ConfigureAwait(false);
                if (!confirmation.Confirmed)
                    throw new CanOpenTransportException($"The NMT request 0x{commandSpecifier:X2} was not confirmed: {confirmation.FailureReason}.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(CanOpenFdNode));
            }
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

    // ---- NMT state machine, §5.4.3. Actor only. ----

    private void PowerOn()
    {
        EnterResetApplication();
        // What the application wrote between the call that switched the device on and this reset
        // reached the actor first and was kept. It is a write to a device that is on, and is
        // carried out now, behind the reset that would have undone it.
        var early = _writtenEarly!;
        _writtenEarly = null;
        foreach (var write in early) write();
    }

    private void EnterResetApplication()
    {
        // The application-related parameters are reset here. There are none yet.
        EnterResetCommunication();
    }

    private void EnterResetCommunication()
    {
        SetState(NmtState.Initializing);
        // Waiting for node-ID and resetting: the node-ID and the network-ID are in range since the
        // device was opened, and the communication parameters there are go back to their power-on
        // values. What is left is the sub-state request boot-up, which the device leaves only
        // when the message is out.
        ResetErrorControl();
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
        var sending = SendAsync(CanOpenCobId.HeartbeatBase + NodeId, new byte[] { 0x00 }, _stop);
        await Ended(sending).ConfigureAwait(false);
        // Not transmitted unless the bus confirmed it. What the bus or its driver threw instead,
        // whatever it is, goes to whoever listens, and so does a send the bus cancelled; the
        // device stays where it is and asks again. Its own disposal cancels the send too, and is
        // no news: nothing is reported for a disposed device.
        var confirmation = default(TxConfirmation);
        if (sending.Status == TaskStatus.RanToCompletion) confirmation = sending.Result;
        else Report(sending.Exception?.GetBaseException() ?? new TaskCanceledException(sending));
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

        _announcedAt = confirmation.HostHandoffTimestamp;
        // §8.4.3: in a device that communicates the heartbeat starts. The boot-up message stands
        // for the first one, and the cycle counts from here.
        _cycle.Begin();
        SetState(NmtState.PreOperational);
        _cameUp.TrySetResult(true);

        // A request can follow the boot-up message faster than its confirmation gets here. What
        // the bus service took no earlier than it handed the boot-up message over was sent to a
        // device that had announced itself, and is carried out now, in the order of its arrival.
        // The instant of the hand-over and not the later one after the driver's call: the bus
        // service stamps a fast answer before that one, and a request that is lost leaves the
        // device in pre-operational for good, while one carried out a frame early does no harm.
        // A service that does not say when it handed the message over leaves nothing to compare
        // with, and the request is one from initialization; so is one without an instant, zero.
        foreach (var (data, arrival) in early)
        {
            if (_announcedAt != 0 && arrival >= _announcedAt) Address(data);
        }
    }

    private void OnNmt(byte[] data, long arrival)
    {
        // The protocol is a command specifier and an address (§8.2.3). What follows them is
        // padding. A message without an address is not the protocol.
        if (data.Length < 2) return;
        if (_bootUpWithTheBus)
        {
            _early.Add((data, arrival));
            return;
        }
        // Taken by the bus service before the device announced itself, and handled only now: a
        // request from initialization all the same. One without an instant cannot be told.
        if (arrival != 0 && arrival < _announcedAt) return;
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
            case StartRemoteNode: SetState(NmtState.Operational, announce: true); break;
            case StopRemoteNode: SetState(NmtState.Stopped, announce: true); break;
            case EnterPreOperational: SetState(NmtState.PreOperational, announce: true); break;
            case ResetApplication: EnterResetApplication(); break;
            case ResetCommunication: EnterResetCommunication(); break;
        }
    }

    private void SetState(NmtState state, bool announce = false)
    {
        if (State == state) return;
        Volatile.Write(ref _state, (int)state);
        if (!UsdoAvailable)
        {
            EndExchanges();
            EndServed();
        }
        // On the bus first, then to the application: what a handler does with the new state
        // comes after its announcement.
        if (announce) AnnounceState();
        Raise(NmtStateChanged, state);
    }

    private void Raise<T>(EventHandler<T>? handlers, T argument)
    {
        if (handlers is null) return;
        // One subscriber at a time: one that throws is reported and keeps nothing from the others.
        foreach (var subscriber in handlers.GetInvocationList())
        {
            // Asked before each: a handler may have disposed the device, and nothing is raised for
            // a disposed one.
            if (Volatile.Read(ref _disposed) != 0) return;
            Call((EventHandler<T>)subscriber, argument, reported: true);
        }
    }

    // Calls one subscriber of an event. What it throws is reported, or dropped where the event is
    // itself the report.
    private void Call<T>(EventHandler<T> subscriber, T argument, bool reported)
    {
        try
        {
            subscriber(this, argument);
        }
        catch (Exception error)
        {
            // Deliberately every exception: a subscriber is the application's code, and whatever
            // it throws must end neither the state machine nor the other subscribers' turn.
            if (reported) Report(error);
        }
    }

    // ---- Frames ----

    // §7.2: CAN FD base frame format, with or without bit rate switching. Nothing else is a
    // communication object of this device. A remote frame is a classical frame: CAN FD has none.
    private static bool IsCommunicationObject(CanFrameEvent received)
    {
        var frame = received.Frame;
        return frame.FrameKind == CanFrameType.CanFd && !frame.IsErrorFrame && !frame.IsExtendedFrame
            && ((uint)frame.ID == CanOpenCobId.NmtCommand || IsErrorControl((uint)frame.ID)
                || IsOf((uint)frame.ID, UsdoFrame.ClientBase) || IsOf((uint)frame.ID, UsdoFrame.ServerBase));
    }

    // A CAN-ID of the pre-defined connection set: its base + a node-ID of 01h to 7Fh.
    private static bool IsOf(uint canId, uint @base) => canId > @base && canId <= @base + CanOpenCobId.MaxNodeId;

    // 700h + node-ID (§8.3.2, §8.4.3).
    private static bool IsErrorControl(uint canId) => IsOf(canId, CanOpenCobId.HeartbeatBase);

    private async Task<TxConfirmation> SendAsync(uint canId, byte[] payload, CancellationToken cancellationToken)
    {
        using var frame = CanFrame.Fd(unchecked((int)canId), payload, BRS: Options.BitRateSwitch);
        return await _service.SendConfirmedAsync(frame, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadAsync()
    {
        while (await _subscription.WaitToReadAsync(_stop).ConfigureAwait(false))
        {
            lock (_readGate)
            {
                while (_subscription.TryRead(out var received)) Deliver(received);
            }
        }
    }

    // Hands a frame taken off the subscription to the actor. Under _readGate.
    private void Deliver(CanFrameEvent received)
    {
        // The filter of the subscription lets NMT, error control and USDO through.
        var data = received.Frame.Data.ToArray();
        uint canId = (uint)received.Frame.ID;
        long arrival = received.HostArrivalTimestamp;
        if (canId == CanOpenCobId.NmtCommand) _actor.Post(() => OnNmt(data, arrival));
        else if (IsErrorControl(canId)) _actor.Post(() => OnErrorControl((byte)(canId - CanOpenCobId.HeartbeatBase), data));
        else if (IsOf(canId, UsdoFrame.ClientBase)) _actor.Post(() => OnUsdoRequest((byte)(canId - UsdoFrame.ClientBase), data, arrival));
        else _actor.Post(() => OnUsdoResponse((byte)(canId - UsdoFrame.ServerBase), data, arrival));
    }

    // The read has ended: by the device's disposal, which cancels it and is no news, or by what
    // the subscription of the bus service threw, after which the device hears nothing any more.
    private static void ReaderEnded(CanOpenFdNode node, Task read)
    {
        if (read.Exception is not { } failure) return;
        var outer = t_readerReporting;
        t_readerReporting = node;
        try
        {
            node.Report(failure.GetBaseException());
        }
        finally
        {
            t_readerReporting = outer;
        }
    }

    // Test seam: ends when the device has stopped taking frames from its subscription.
    internal Task ReaderForTests => _reader;

    // Test seam: how long a disposal waits for the reader to end.
    internal TimeSpan ReaderShutdownTimeout { get; set; } = TimeSpan.FromSeconds(2);

    // Test seam: called by a disposal right before it waits for the reader.
    internal Action? BeforeReaderJoinForTests { get; set; }

    // Test seam: called while the device is being switched on, before its power-on reset is
    // handed to the actor.
    internal Action? BeforePowerOnForTests { get; set; }

    // Test seam: the sends and requests of the device that have not ended yet.
    internal int PendingForTests => Volatile.Read(ref _pending);

    // Test seam: everything delivered so far has been handled, and nothing the device sent for it
    // is still on its way, except for the sends the bus says it holds. Reads no clock.
    internal async Task SettleForTestsAsync(Func<int>? held = null, CancellationToken stop = default)
    {
        held ??= static () => 0;
        do
        {
            // In and out: whatever the reader had taken when this was entered is with the actor.
            Monitor.Enter(_readGate);
            Monitor.Exit(_readGate);
            await _actor.PostAsync(() => { }, stop).ConfigureAwait(false);
            while (Volatile.Read(ref _pending) != held())
            {
                stop.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            await _actor.PostAsync(() => { }, stop).ConfigureAwait(false);
        }
        while (Volatile.Read(ref _pending) != held());
    }

    private void OnActorException(object? sender, Exception error) => Report(error);

    private void OnServiceException(object? sender, Exception error) => Report(error);

    private void Report(Exception error)
    {
        var handlers = BackgroundExceptionOccurred;
        if (handlers is null) return;
        // One subscriber at a time, as the actor does. What a listener throws is dropped: this is
        // the last place a failure is reported to, so there is nowhere left for a listener's own.
        foreach (var subscriber in handlers.GetInvocationList())
        {
            // Nothing is raised for a disposed device. Asked before each listener, because one of
            // them may be what disposes it.
            if (Volatile.Read(ref _disposed) != 0) return;
            Call((EventHandler<Exception>)subscriber, error, reported: false);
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
        try
        {
            Stop();
            if (JoinsReader())
            {
                BeforeReaderJoinForTests?.Invoke();
                _reader.Wait(ReaderShutdownTimeout);
            }
        }
        finally
        {
            // Whatever a cancellation callback or the subscription threw on the way: what the
            // device owns is released, and a disposal that waits for this one is told it is over.
            FinishDispose();
        }
    }

    // The first half of a disposal: nothing new begins, and what runs is told to end.
    private void Stop()
    {
        Volatile.Write(ref _disposingOn, Environment.CurrentManagedThreadId);
        try
        {
            // Whoever waits for the device to come up learns that it will not. Read at once, so
            // that a task nobody waits for is not an unobserved failure later.
            _cameUp.TrySetException(new ObjectDisposedException(nameof(CanOpenFdNode)));
            _ = _cameUp.Task.Exception;
            // The subscription ends whatever a cancellation callback throws.
            using (_subscription)
            {
                _lifetime.Cancel();
            }
        }
        finally
        {
            // An asynchronous disposal gives the thread back while it waits for the reader, and
            // a call made from it then is anyone's.
            Volatile.Write(ref _disposingOn, 0);
        }
    }

    // A call from something the disposal itself calls back: it cannot wait for the disposal it
    // runs in.
    private bool InsideDisposal() => Volatile.Read(ref _disposingOn) == Environment.CurrentManagedThreadId;

    // Not from inside the reader: a listener that disposes the device when the reader reports its
    // failure would wait for the very task it runs in.
    private bool JoinsReader() => !ReferenceEquals(t_readerReporting, this);

    private void FinishDispose()
    {
        // Not taken back: once this has run the disposal is over, and a call that would wait
        // for it returns as one that does not.
        Volatile.Write(ref _disposingOn, Environment.CurrentManagedThreadId);
        try
        {
            _actor.BackgroundExceptionOccurred -= OnActorException;
            if (_ownsActor) _actor.Dispose();
            if (_ownsService)
            {
                _service.BackgroundExceptionOccurred -= OnServiceException;
                _service.Dispose();
            }
            // The token is the reader's until the reader has ended, which can be after a wait for
            // it that ran out.
            _reader.ContinueWith(static (_, lifetime) => ((CancellationTokenSource)lifetime!).Dispose(), _lifetime,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        finally
        {
            _disposeDone.TrySetResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // From inside one of the device's own callbacks, a listener on the reader's report, a
        // handler on the actor, or something the disposal itself calls back (a cancellation
        // callback, the subscription, a service the device owns), the caller holds the
        // thread a disposal has to get past, and may well wait for the task it is given. The
        // blocking path knows not to wait for itself.
        if (!JoinsReader() || _actor.IsOnCurrentActor || InsideDisposal())
        {
            Dispose();
            return default;
        }
        return DisposeCoreAsync();
    }

    private async ValueTask DisposeCoreAsync()
    {
        // A second caller awaits the disposal that is running: returning at once would tell it
        // that the reader has ended and an owned service is released while the first caller is
        // still waiting for the reader.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _disposeDone.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            Stop();
            BeforeReaderJoinForTests?.Invoke();
            // As Dispose, without holding the caller's thread for it.
            using var waited = new CancellationTokenSource();
            await Task.WhenAny(_reader, Task.Delay(ReaderShutdownTimeout, waited.Token)).ConfigureAwait(false);
            // Ends the delay when the reader was first, so that no timer outlives the disposal.
            waited.Cancel();
        }
        finally
        {
            FinishDispose();
        }
    }
}
