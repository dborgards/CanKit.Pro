using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd.Heartbeat;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.CANopenFd;

// Error control, CiA 1301 §8.4: the heartbeat, as producer and as consumer.
internal sealed partial class CanOpenFdNode
{
    private readonly HeartbeatCycle _cycle;
    private readonly HeartbeatWatch _watch;

    // The power-on values of the producer heartbeat time and of the consumer heartbeat times,
    // as the options had them when the device was opened.
    private readonly TimeSpan _producerTimeAtPowerOn;
    private readonly KeyValuePair<byte, TimeSpan>[] _watchedAtPowerOn;

    // One heartbeat is with the bus at a time. Actor only.
    private bool _heartbeatWithTheBus;

    // The state changed while a heartbeat was with the bus, and has not been announced yet.
    private bool _stateOwed;

    /// <inheritdoc />
    public event EventHandler<CanOpenFdHeartbeat>? HeartbeatReceived;

    /// <inheritdoc />
    public event EventHandler<CanOpenFdHeartbeatEvent>? HeartbeatEventIndicated;

    /// <inheritdoc />
    public void StartHeartbeatProducer(TimeSpan time)
    {
        time = CanOpenFdNodeOptions.HeartbeatTime(time, nameof(time), allowZero: false);
        Configure(() => _cycle.Set(time, Communicating));
    }

    /// <inheritdoc />
    public void StopHeartbeatProducer() => Configure(() =>
    {
        // A producer that is off announces nothing, and not later what it owed when it was
        // switched off.
        _stateOwed = false;
        _cycle.Set(TimeSpan.Zero, Communicating);
    });

    /// <inheritdoc />
    public void AddHeartbeatConsumer(byte producerNodeId, TimeSpan time)
    {
        ValidateProducer(producerNodeId, nameof(producerNodeId));
        time = CanOpenFdNodeOptions.HeartbeatTime(time, nameof(time), allowZero: false);
        Configure(() => _watch.Set(producerNodeId, time));
    }

    /// <inheritdoc />
    public void RemoveHeartbeatConsumer(byte producerNodeId)
    {
        ValidateProducer(producerNodeId, nameof(producerNodeId));
        Configure(() => _watch.Set(producerNodeId, TimeSpan.Zero));
    }

    // §9.6.19: a consumer heartbeat time is for another device's node-ID.
    private void ValidateProducer(byte producerNodeId, string parameter)
    {
        if (producerNodeId is < CanOpenCobId.MinNodeId or > CanOpenCobId.MaxNodeId)
            throw new ArgumentOutOfRangeException(parameter, producerNodeId, "A node-ID is 01h to 7Fh.");
        if (producerNodeId == NodeId)
            throw new ArgumentException("A device does not watch its own heartbeat (CiA 1301 §9.6.19).", parameter);
    }

    // The writes that reached the actor before the power-on reset did. Null once the device has
    // been through that reset. Actor only.
    private List<Action>? _writtenEarly = new();

    // A write to a communication parameter by the application. Before the device is switched on
    // there is nothing to write to: power-on sets the parameters to their power-on values
    // (§5.4.3.2.3.3), which are the options'. From the call that switches it on, a write is
    // taken, and carried out behind the power-on reset even where it reaches the actor first.
    private void Configure(Action write)
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _started) == 0)
            throw new InvalidOperationException("The device is not switched on. The power-on values are in its options.");
        _actor.Post(() =>
        {
            if (_writtenEarly is { } early) early.Add(write);
            else write();
        });
    }

    private bool Communicating => State != NmtState.Initializing;

    // §5.4.3.2.3.3: the communication parameters are set to their power-on values.
    private void ResetErrorControl()
    {
        _stateOwed = false;
        _cycle.End();
        _cycle.Set(_producerTimeAtPowerOn, communicating: false);
        _watch.Reset(_watchedAtPowerOn);
    }

    // ---- Producer ----

    private bool OnHeartbeatDue()
    {
        // A cycle on an actor the device shares ends with the device, at its next place.
        if (Volatile.Read(ref _disposed) != 0) return false;
        // A place of the grid that falls due while the heartbeat before it is still with the
        // bus is left out: that heartbeat stands for it, and nothing piles up behind a bus that
        // takes its time. That holds across a reset as well: a heartbeat from before it that
        // the bus has not answered yet is still the one heartbeat with the bus.
        if (!_heartbeatWithTheBus) EmitHeartbeat();
        return true;
    }

    // The state changed by an NMT service: with the producer on, the new state is announced at
    // once and the cycle stays where it is.
    private void AnnounceState()
    {
        if (_cycle.Time == TimeSpan.Zero) return;
        if (_heartbeatWithTheBus) _stateOwed = true;
        else EmitHeartbeat();
    }

    private void EmitHeartbeat()
    {
        _heartbeatWithTheBus = true;
        Interlocked.Increment(ref _pending);
        _ = HeartbeatAsync((byte)State);
    }

    private async Task HeartbeatAsync(byte state)
    {
        var sending = SendAsync(CanOpenCobId.HeartbeatBase + NodeId, new[] { state }, _stop);
        await Ended(sending).ConfigureAwait(false);
        try
        {
            await _actor.PostAsync(() => HeartbeatEnded(sending), CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The device was disposed while the heartbeat was on its way.
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private void HeartbeatEnded(Task<TxConfirmation> sending)
    {
        _heartbeatWithTheBus = false;
        // A heartbeat the bus did not confirm is not sent again: the next one follows at its own
        // time. What the bus threw instead goes to whoever listens, and so does a send the bus
        // cancelled; nothing is reported for a disposed device.
        if (sending.Status != TaskStatus.RanToCompletion)
            Report(sending.Exception?.GetBaseException() ?? new TaskCanceledException(sending));
        if (!_stateOwed) return;
        _stateOwed = false;
        // Announced now, unless what was just reported made a listener dispose the device. A
        // reset or the end of the producer meanwhile has taken back what was owed.
        if (Volatile.Read(ref _disposed) == 0) EmitHeartbeat();
    }

    // ---- Consumer ----

    private void OnErrorControl(byte nodeId, byte[] data)
    {
        // §5.4.5 Table 5: no error control in the two reset sub-states. A message on the
        // device's own CAN-ID is its own, handed back by the bus, and not another device's.
        // The state is the one the device is in when it handles the message: a heartbeat the bus
        // took a moment before the device entered pre-operational is a true sign of life, and
        // nothing is carried out on its account.
        if (!Communicating || nodeId == NodeId || Volatile.Read(ref _disposed) != 0) return;
        // §8.4.3 Table 12: one byte, the reserved bit 7 zero and the state one of four values,
        // 00h for the boot-up message (§8.3.2). What follows the byte is padding; a message
        // without it, or with another value, is not the protocol.
        if (data.Length == 0 || !IsIndicatedState(data[0])) return;
        var state = (NmtState)data[0];
        // The watch first, then the application: the watch arms a timer, and a handler may
        // dispose the device and the actor under it, which then refuses one.
        var news = _watch.Heard(nodeId, state);
        Raise(HeartbeatReceived, new CanOpenFdHeartbeat(nodeId, state));
        if ((news & HeartbeatNews.HeardAgain) != 0)
            Raise(HeartbeatEventIndicated, new CanOpenFdHeartbeatEvent(nodeId, HeartbeatEventStatus.Resolved, HeartbeatEventReason.TimeOut, state));
        if ((news & HeartbeatNews.AnotherState) != 0)
            Raise(HeartbeatEventIndicated, new CanOpenFdHeartbeatEvent(nodeId, HeartbeatEventStatus.Occurred, HeartbeatEventReason.StateChange, state));
    }

    private static bool IsIndicatedState(byte value) =>
        (NmtState)value is NmtState.Initializing or NmtState.Stopped or NmtState.Operational or NmtState.PreOperational;

    // No heartbeat of a watched producer within its consumer heartbeat time.
    private void OnSilent(byte nodeId, NmtState last) =>
        Raise(HeartbeatEventIndicated, new CanOpenFdHeartbeatEvent(nodeId, HeartbeatEventStatus.Occurred, HeartbeatEventReason.TimeOut, last));
}
