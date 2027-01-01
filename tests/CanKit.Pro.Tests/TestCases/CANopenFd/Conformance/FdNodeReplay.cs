using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.Infrastructure.Replay;
using CanKit.Pro.Tests.TestCases.CANopen.Conformance;
using CanKit.Pro.Tests.TestCases.CANopen.Lss;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// One CANopen FD device on a scripted bus. The script switches the device on, puts frames on the
// bus, lets the application request the NMT service and set the heartbeat times, decides whether
// the bus confirms what the device sends, and lets time pass. What the device hands to the bus is
// an observation, and so is every change of its NMT state, every heartbeat and heartbeat event it
// indicates, and what a call returns to the application.
//
// Time is a virtual clock that only Advance moves.
internal sealed class FdNodeReplay : IReplayAdapter<FdNodeReplay.Input, FdNodeReplay.Observation>
{
    // How a frame is on the bus. The first two are what CiA 1301 clause 7.2 allows.
    internal const string Fd = "FD", FdBrs = "FD BRS", Classic = "classic", Remote = "classic remote",
        FdExtended = "FD extended";

    internal const string Initialization = "initialization", PreOperational = "pre-operational",
        Operational = "operational", Stopped = "stopped";

    [DataContract, KnownType(typeof(PowerOn)), KnownType(typeof(Frame)), KnownType(typeof(Request)), KnownType(typeof(Bus)),
        KnownType(typeof(Release)), KnownType(typeof(Confirm)), KnownType(typeof(Advance)), KnownType(typeof(Probe)), KnownType(typeof(Local)),
        KnownType(typeof(Producer)), KnownType(typeof(Consumer))]
    internal abstract record Input;

    [DataContract]
    internal sealed record PowerOn : Input;

    // A frame on the bus. Echo: the adapter marks it as sent by this host, which is how a frame of
    // another device on the same bus service reaches this one.
    [DataContract]
    internal sealed record Frame([property: DataMember] uint Id, [property: DataMember] string Data,
        [property: DataMember] string Format = Fd, [property: DataMember] bool Echo = false) : Input;

    // The application requests the NMT service of the device as NMT manager.
    [DataContract]
    internal sealed record Request([property: DataMember] byte CommandSpecifier, [property: DataMember] byte Address) : Input;

    // The application asks for the local NMT service of the device.
    [DataContract]
    internal sealed record Local([property: DataMember] byte CommandSpecifier) : Input;

    // The application sets the producer heartbeat time. Zero: no heartbeat.
    [DataContract]
    internal sealed record Producer([property: DataMember] int Milliseconds) : Input;

    // The application sets the consumer heartbeat time for a producer. Zero: the watch ends.
    [DataContract]
    internal sealed record Consumer([property: DataMember] byte NodeId, [property: DataMember] int Milliseconds) : Input;

    // How the bus treats what the device sends from here on.
    // Confirms: it confirms the transmission, or not.
    // Echoes: it hands the frame back to the device, at once or, with Holds, at the next Release.
    // Unmarked: what it hands back is not marked as sent by this host, as one adapter does it.
    // Defers: it answers a send only with the next Confirm. Until then the frame is with the bus.
    [DataContract]
    internal sealed record Bus([property: DataMember] bool Confirms, [property: DataMember] bool Echoes = false,
        [property: DataMember] bool Holds = false, [property: DataMember] bool Defers = false,
        [property: DataMember] bool Unmarked = false) : Input;

    // The bus answers a send it deferred, as the Bus input in force when it was sent said: the
    // oldest, or with Newest the one it was handed last.
    [DataContract]
    internal sealed record Confirm([property: DataMember] bool Newest = false) : Input;

    // The bus hands back the frames it held. They arrive now.
    [DataContract]
    internal sealed record Release : Input;

    [DataContract]
    internal sealed record Advance([property: DataMember] int Milliseconds) : Input;

    // Asks the device for its NMT state. Shows a state that stayed, which no change reports.
    [DataContract]
    internal sealed record Probe : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(Unconfirmed)), KnownType(typeof(State)), KnownType(typeof(Returned)),
        KnownType(typeof(Now)), KnownType(typeof(Failure)), KnownType(typeof(Handed)), KnownType(typeof(Heard)), KnownType(typeof(Event))]
    internal abstract record Observation;

    // A frame the device handed to the bus, and the bus confirmed.
    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data,
        [property: DataMember] string Format = Fd) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data} ({Format})";
    }

    // A frame the device handed to the bus, and the bus did not confirm.
    [DataContract]
    internal sealed record Unconfirmed([property: DataMember] uint Id, [property: DataMember] string Data,
        [property: DataMember] string Format = Fd) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data} ({Format}), not confirmed";
    }

    // The device reported a change of its NMT state.
    [DataContract]
    internal sealed record State([property: DataMember] string Name) : Observation
    {
        public override string ToString() => $"state {Name}";
    }

    [DataContract]
    internal sealed record Returned([property: DataMember] string Value) : Observation
    {
        internal const string Done = "done", Refused = "refused", Unavailable = "unavailable", NotTransmitted = "not transmitted";

        public override string ToString() => $"returned {Value}";
    }

    [DataContract]
    internal sealed record Now([property: DataMember] string Name) : Observation
    {
        public override string ToString() => $"is {Name}";
    }

    // A frame the device handed to a bus that defers its answer.
    [DataContract]
    internal sealed record Handed([property: DataMember] uint Id, [property: DataMember] string Data,
        [property: DataMember] string Format = Fd) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data} ({Format}), with the bus";
    }

    // The device indicated a heartbeat of another device.
    [DataContract]
    internal sealed record Heard([property: DataMember] byte NodeId, [property: DataMember] string State) : Observation
    {
        public override string ToString() => $"heartbeat of {NodeId:X2}h, {State}";
    }

    // The device indicated a heartbeat event.
    [DataContract]
    internal sealed record Event([property: DataMember] byte NodeId, [property: DataMember] string Status,
        [property: DataMember] string Reason, [property: DataMember] string State) : Observation
    {
        internal const string Occurred = "occurred", Resolved = "resolved", TimeOut = "time out", StateChange = "state change";

        public override string ToString() => $"heartbeat event of {NodeId:X2}h: {Status}, {Reason}, {State}";
    }

    // The device reported a failure in the background. No vector expects one, so any fails its step.
    [DataContract]
    internal sealed record Failure([property: DataMember] string Text) : Observation
    {
        public override string ToString() => $"failure {Text}";
    }

    private readonly VirtualClock _clock = new();
    private readonly LssTestService _service = new();
    private readonly List<Observation> _seen = new();
    private readonly CanOpenFdNode _node;
    private bool _on;
    private readonly List<Func<CanFrameEvent>> _held = new();
    private readonly List<Task> _delivered = new();
    private readonly List<Action> _deferred = new();
    private volatile bool _confirms = true, _echoes, _holds, _defers, _unmarked;

    // One instant per event on the bus, in its order: when the bus was handed a frame, and when
    // it took one for the device. They are only ever compared with each other. Zero is none.
    private long _instant;

    internal FdNodeReplay(byte nodeId = 0x0A, CanOpenFdNodeOptions? options = null)
    {
        // Zero is how a transport says it has no time stamp.
        _clock.Advance(TimeSpan.FromSeconds(1));
        _service.Send = frame =>
        {
            long handedOver = Interlocked.Increment(ref _instant);
            bool confirmed = _confirms, returned = confirmed && _echoes, holds = _holds, marked = !_unmarked;
            uint id = (uint)frame.ID;
            byte[] payload = frame.Data.ToArray();
            bool brs = frame.BitRateSwitch;
            string data = SdoReplay.Hex(payload), format = Format(frame);

            // The frame comes back to the device, and arrives when this is called.
            CanFrameEvent Back() => new(new CanFrameView(CanFrameType.CanFd, (int)id, payload, brs ? FrameFlags.Brs : FrameFlags.None),
                marked, TimeSpan.Zero, Interlocked.Increment(ref _instant));

            // What the bus makes of the frame, now or when it is told to confirm. Under _seen.
            TxConfirmation Answer()
            {
                _seen.Add(confirmed ? new Wire(id, data, format) : new Unconfirmed(id, data, format));
                if (returned && holds) _held.Add(Back);
                else if (returned) _delivered.Add(_service.Subscription.Enqueue(Back()));
                return confirmed
                    ? new TxConfirmation { Confirmed = true, IsApproximated = !returned || !marked, HostHandoffTimestamp = handedOver, HostTransmitTimestamp = handedOver }
                    : new TxConfirmation { Confirmed = false, FailureReason = TxConfirmFailureReason.Timeout };
            }

            lock (_seen)
            {
                if (!_defers) return Task.FromResult(Answer());
                var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
                _seen.Add(new Handed(id, data, format));
                _deferred.Add(() => answer.SetResult(Answer()));
                return answer.Task;
            }
        };
        // Opened here and switched on by PowerOn, so that a vector can ask a device that is not
        // switched on yet.
        _node = new CanOpenFdNode(_service, nodeId, options ?? new CanOpenFdNodeOptions(), ownsService: false, _clock.NewActor());
        _node.NmtStateChanged += (_, state) =>
        {
            lock (_seen) _seen.Add(new State(Name(state)));
        };
        _node.HeartbeatReceived += (_, heartbeat) =>
        {
            lock (_seen) _seen.Add(new Heard(heartbeat.NodeId, Name(heartbeat.State)));
        };
        _node.HeartbeatEventIndicated += (_, indicated) =>
        {
            lock (_seen)
            {
                _seen.Add(new Event(indicated.NodeId,
                    indicated.Status == HeartbeatEventStatus.Occurred ? Event.Occurred : Event.Resolved,
                    indicated.Reason == HeartbeatEventReason.TimeOut ? Event.TimeOut : Event.StateChange,
                    Name(indicated.State)));
            }
        };
        _node.BackgroundExceptionOccurred += (_, error) =>
        {
            lock (_seen) _seen.Add(new Failure($"{error.GetType().Name}: {error.Message}"));
        };
    }

    // The device, for what a script does with one that is switched on.
    private CanOpenFdNode Node => _on ? _node : throw new InvalidOperationException("The script has not switched the device on.");

    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        Observation? result = null;
        switch (input)
        {
            case PowerOn:
                if (_on) throw new InvalidOperationException("The device is switched on already.");
                _on = true;
                // Not waited for: a vector may leave the device without a confirmed boot-up message.
                _ = _node.StartAsync();
                break;
            case Frame frame:
                _ = Node;
                await _service.Subscription.Enqueue(new CanFrameEvent(View(frame), frame.Echo, TimeSpan.Zero, Interlocked.Increment(ref _instant)))
                    .WaitAsync(stop);
                break;
            case Request request:
                if (_defers) throw new NotSupportedException("A request is not scripted on a bus that defers: the step would not end.");
                _ = Node;
                result = new Returned(await CallAsync(() => _node.SendNmtCommandAsync((NmtCommand)request.CommandSpecifier, request.Address, stop)));
                break;
            case Local local:
                _ = Node;
                result = new Returned(await CallAsync(() => _node.ApplyNmtCommandAsync((NmtCommand)local.CommandSpecifier, stop)));
                break;
            case Producer producer:
                result = new Returned(Call(() =>
                {
                    if (producer.Milliseconds == 0) _node.StopHeartbeatProducer();
                    else _node.StartHeartbeatProducer(TimeSpan.FromMilliseconds(producer.Milliseconds));
                }));
                break;
            case Consumer consumer:
                result = new Returned(Call(() =>
                {
                    if (consumer.Milliseconds == 0) _node.RemoveHeartbeatConsumer(consumer.NodeId);
                    else _node.AddHeartbeatConsumer(consumer.NodeId, TimeSpan.FromMilliseconds(consumer.Milliseconds));
                }));
                break;
            case Bus bus:
                _confirms = bus.Confirms;
                _echoes = bus.Echoes;
                _holds = bus.Holds;
                _defers = bus.Defers;
                _unmarked = bus.Unmarked;
                return [];
            case Confirm confirm:
                _ = Node;
                lock (_seen)
                {
                    int index = confirm.Newest ? _deferred.Count - 1 : 0;
                    var answer = _deferred[index];
                    _deferred.RemoveAt(index);
                    answer();
                }
                break;
            case Release:
                _ = Node;
                lock (_seen)
                {
                    _delivered.AddRange(_held.Select(back => _service.Subscription.Enqueue(back())));
                    _held.Clear();
                }
                break;
            case Advance advance:
                await _clock.AdvanceAsync(TimeSpan.FromMilliseconds(advance.Milliseconds));
                break;
            case Probe:
                await Node.SettleForTestsAsync(Deferred, stop);
                return [new Now(Name(Node.State))];
            default:
                throw new ArgumentOutOfRangeException(nameof(input));
        }

        // What the device sent may have come back as an echo, and what it does with that may send
        // again: until nothing is on its way any more.
        while (true)
        {
            await _node.SettleForTestsAsync(Deferred, stop);
            Task[] echoes;
            lock (_seen)
            {
                echoes = _delivered.ToArray();
                _delivered.Clear();
            }
            if (echoes.Length == 0) break;
            await Task.WhenAll(echoes).WaitAsync(stop);
        }
        lock (_seen)
        {
            if (result is not null) _seen.Add(result);
            var seen = _seen.ToArray();
            _seen.Clear();
            return seen;
        }
    }

    // The sends the bus has yet to answer.
    private int Deferred()
    {
        lock (_seen) return _deferred.Count;
    }

    private static string Call(Action write)
    {
        try
        {
            write();
            return Returned.Done;
        }
        catch (ArgumentException)
        {
            return Returned.Refused;
        }
        catch (InvalidOperationException)
        {
            return Returned.Unavailable;
        }
    }

    private static async Task<string> CallAsync(Func<Task> service)
    {
        try
        {
            await service();
            return Returned.Done;
        }
        catch (ArgumentOutOfRangeException)
        {
            return Returned.Refused;
        }
        catch (InvalidOperationException)
        {
            return Returned.Unavailable;
        }
        catch (CanOpenTransportException)
        {
            return Returned.NotTransmitted;
        }
    }

    private static CanFrameView View(Frame frame)
    {
        var (kind, flags) = frame.Format switch
        {
            Fd => (CanFrameType.CanFd, FrameFlags.None),
            FdBrs => (CanFrameType.CanFd, FrameFlags.Brs),
            FdExtended => (CanFrameType.CanFd, FrameFlags.Ext),
            Classic => (CanFrameType.Can20, FrameFlags.None),
            Remote => (CanFrameType.Can20, FrameFlags.Rtr),
            _ => throw new ArgumentOutOfRangeException(nameof(frame)),
        };
        return new CanFrameView(kind, (int)frame.Id, SdoReplay.Bytes(frame.Data), flags);
    }

    private static string Format(CanFrame frame) =>
        frame.FrameKind != CanFrameType.CanFd ? frame.IsRemoteFrame ? Remote : Classic
        : frame.IsExtendedFrame ? FdExtended
        : frame.BitRateSwitch ? FdBrs : Fd;

    private static string Name(NmtState state) => state switch
    {
        NmtState.Initializing => Initialization,
        NmtState.PreOperational => PreOperational,
        NmtState.Operational => Operational,
        NmtState.Stopped => Stopped,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public void Dispose()
    {
        _node.Dispose();
        _service.Dispose();
        _clock.Dispose();
    }
}
