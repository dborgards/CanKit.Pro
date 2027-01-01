using System;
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
/// </remarks>
public sealed class CanOpenFdNode : ICanOpenFdNode
{
    private const byte StartRemoteNode = 0x01, StopRemoteNode = 0x02, EnterPreOperational = 0x80,
        ResetApplication = 0x81, ResetCommunication = 0x82;

    private static readonly TimeSpan ReaderShutdownTimeout = TimeSpan.FromSeconds(2);

    private readonly ICanBusService _service;
    private readonly bool _ownsService;
    private readonly ProtocolActor _actor;
    private readonly bool _ownsActor;
    private readonly ISubscription _subscription;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;

    // Held from taking a frame off the subscription until it is handed to the actor, so that
    // whoever holds it afterwards knows nothing taken is still on its way there.
    private readonly object _readGate = new();

    private int _state = (int)NmtState.Initializing;
    private int _pending;
    private int _started;
    private int _disposed;

    /// <summary>
    /// Opens a CANopen FD device on <paramref name="service"/>. It is switched on by
    /// <see cref="Start"/>, after the handlers of its events are in place.
    /// </summary>
    /// <param name="service">The bus service the device sends and receives on.</param>
    /// <param name="nodeId">The node-ID, 01h to 7Fh.</param>
    /// <param name="options">Settings; the defaults when <see langword="null"/>.</param>
    /// <param name="leaveOpen"><see langword="false"/> to dispose <paramref name="service"/> with the device.</param>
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
            _subscription = service.Subscribe(IsCommunicationObject);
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
    public void Start()
    {
        ThrowIfDisposed();
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The device is switched on already.");
        _actor.Post(EnterResetApplication);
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

    private async Task RequestNmtAsync(byte commandSpecifier, byte address, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            // §5.4.5 Table 5: the NMT service is there in pre-operational, operational and stopped.
            // Asked and handed to the bus in one piece of the actor's work, so that the state
            // cannot change in between and requests leave in the order they were made.
            var sending = await _actor.PostAsync(
                () => State == NmtState.Initializing ? null : SendAsync(CanOpenCobId.NmtCommand, new[] { commandSpecifier, address }, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (sending is null)
                throw new InvalidOperationException("The NMT service is not available in NMT state initialization.");

            var confirmation = await sending.ConfigureAwait(false);
            if (!confirmation.Confirmed)
                throw new CanOpenTransportException($"The NMT request 0x{commandSpecifier:X2} was not confirmed: {confirmation.FailureReason}.");

            // §8.2.2.1: a manager controls its own state by local services. A request to all
            // devices, or to this device's own node-ID, is one to this device as well.
            if (address == 0 || address == NodeId)
                await _actor.PostAsync(() => Indicate(commandSpecifier), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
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
        Interlocked.Increment(ref _pending);
        _ = BootUpAsync();
    }

    private async Task BootUpAsync()
    {
        bool transmitted = false;
        try
        {
            var confirmation = await SendAsync(CanOpenCobId.HeartbeatBase + NodeId, new byte[] { 0x00 }, _lifetime.Token).ConfigureAwait(false);
            transmitted = confirmation.Confirmed;
        }
        catch (Exception error)
        {
            // Not transmitted, whatever the bus or its driver gave as the reason. The device stays
            // where it is and asks again; the reason goes to whoever listens.
            Report(error);
        }
        try
        {
            await _actor.PostAsync(() => BootUpEnded(transmitted), CancellationToken.None).ConfigureAwait(false);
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

    private void BootUpEnded(bool transmitted)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (transmitted)
        {
            SetState(NmtState.PreOperational);
            return;
        }
        // No NMT service reaches the device in this sub-state (§5.4.5), so nothing can ask for a
        // second boot-up message while this one waits.
        _actor.Schedule(Options.BootUpRetryInterval, RequestBootUp);
    }

    private void OnNmt(byte[] data)
    {
        // The protocol is a command specifier and an address (§8.2.3). What follows them is
        // padding. A message without an address is not the protocol.
        if (data.Length < 2) return;
        byte address = data[1];
        if (address != 0 && address != NodeId) return;
        Indicate(data[0]);
    }

    // §5.4.3.3 Table 3. A request for the state the device is in is ignored, and so is a command
    // specifier the protocol reserves.
    private void Indicate(byte commandSpecifier)
    {
        // §5.4.5 Table 5: no NMT service in the two reset sub-states.
        if (State == NmtState.Initializing) return;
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
                        _actor.Post(() => OnNmt(data));
                    }
                }
            }
        }
        catch (Exception error)
        {
            // The subscription ended: by the device's disposal, which is no news, or by a failure
            // of the bus, after which the device hears nothing any more.
            Report(error);
        }
    }

    // Test seam: ends when the device has stopped taking frames from its subscription.
    internal Task ReaderForTests => _reader;

    // Test seam: the sends and requests of the device that have not ended yet.
    internal int PendingForTests => Volatile.Read(ref _pending);

    // Test seam: everything delivered so far has been handled, and nothing the device sent for it
    // is still on its way. Reads no clock.
    internal async Task SettleForTestsAsync()
    {
        do
        {
            lock (_readGate) { }
            await _actor.PostAsync(() => { }).ConfigureAwait(false);
            while (Volatile.Read(ref _pending) != 0) await Task.Yield();
            await _actor.PostAsync(() => { }).ConfigureAwait(false);
        }
        while (Volatile.Read(ref _pending) != 0);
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
                // There is nowhere left to report this one to.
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
        _lifetime.Cancel();
        _subscription.Dispose();
        _reader.Wait(ReaderShutdownTimeout);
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
