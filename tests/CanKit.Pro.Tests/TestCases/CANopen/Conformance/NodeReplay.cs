using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// One CanOpenNode with node-ID 2Ah on a scripted bus with a manual clock. The script sends NMT
// commands on 000h, data frames such as an SDO request, and remote frames, and it acts as the
// application that reports an error, reports the event of a TPDO or writes one of its objects,
// and that is told about a SYNC and about its RPDOs.
// Everything the node transmits is an observation, the boot-up message at power-on included: it
// belongs to the first step.
internal sealed class NodeReplay : IReplayAdapter<NodeReplay.Input, NodeReplay.Observation>
{
    [DataContract, KnownType(typeof(Command)), KnownType(typeof(Receive)), KnownType(typeof(Poll)), KnownType(typeof(Advance)),
        KnownType(typeof(Inspect)), KnownType(typeof(Raise)), KnownType(typeof(Event)), KnownType(typeof(Set)), KnownType(typeof(ReceiveExtended)),
        KnownType(typeof(Control)), KnownType(typeof(Guard)), KnownType(typeof(Unguard)), KnownType(typeof(SendSource)),
        KnownType(typeof(SendDestination)), KnownType(typeof(Controller)), KnownType(typeof(Request)), KnownType(typeof(FailSafe))]
    internal abstract record Input;
    [DataContract]
    internal sealed record Command([property: DataMember] string Data) : Input;
    [DataContract]
    internal sealed record Receive([property: DataMember] int Id, [property: DataMember] string Data) : Input;

    // A data frame in the extended frame format, on a 29-bit CAN-ID.
    [DataContract]
    internal sealed record ReceiveExtended([property: DataMember] int Id, [property: DataMember] string Data) : Input;

    // A remote frame, as the node guarding protocol uses it.
    [DataContract]
    internal sealed record Poll([property: DataMember] int Id) : Input;
    [DataContract]
    internal sealed record Advance([property: DataMember] int Milliseconds) : Input;
    [DataContract]
    internal sealed record Inspect : Input;

    // The application reports an error: emergency error code, its part of the error register and
    // the manufacturer-specific error field.
    [DataContract]
    internal sealed record Raise([property: DataMember] ushort Code, [property: DataMember] byte Register,
        [property: DataMember] string Field) : Input;

    // The application reports the internal event of a TPDO, by its number.
    [DataContract]
    internal sealed record Event([property: DataMember] int Pdo) : Input;

    // The application writes an object of its own.
    [DataContract]
    internal sealed record Set([property: DataMember] int Index, [property: DataMember] int Subindex, [property: DataMember] uint Value) : Input;

    // The application, as NMT master, requests a node control service: the command specifier and
    // the node-ID it is for, 0 for all.
    [DataContract]
    internal sealed record Control([property: DataMember] int Specifier, [property: DataMember] int Node) : Input;

    // The application starts to guard a node: guard time and life time factor.
    [DataContract]
    internal sealed record Guard([property: DataMember] int Node, [property: DataMember] int Milliseconds, [property: DataMember] int Factor) : Input;

    // The application sends one of its objects in a source address mode MPDO, by TPDO number.
    [DataContract]
    internal sealed record SendSource([property: DataMember] int Pdo, [property: DataMember] int Index, [property: DataMember] int Subindex) : Input;

    // The application sends data for an object of another device in a destination address mode
    // MPDO: the TPDO number, the node-ID it is for (0 for all), the multiplexer and the data.
    [DataContract]
    internal sealed record SendDestination([property: DataMember] int Pdo, [property: DataMember] int Node, [property: DataMember] int Index,
        [property: DataMember] int Subindex, [property: DataMember] string Data) : Input;

    // The CAN controller of the device takes another state, as its driver reports it. The node
    // reads that state every 50 ms.
    [DataContract]
    internal sealed record Controller([property: DataMember] string State) : Input
    {
        internal const string ErrorActive = "error-active", ErrorPassive = "error-passive", BusOff = "bus-off";
    }

    // The application stops guarding a node.
    [DataContract]
    internal sealed record Unguard([property: DataMember] int Node) : Input;

    // The safety-related application asks for SRDO n now, in addition to its cycle.
    [DataContract]
    internal sealed record Request([property: DataMember] int Srdo) : Input;

    // The safety-related application asks for the global fail-safe command.
    [DataContract]
    internal sealed record FailSafe : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(State)), KnownType(typeof(Refused)), KnownType(typeof(Sync)), KnownType(typeof(Rpdo)),
        KnownType(typeof(RpdoTimeout)), KnownType(typeof(Heard)), KnownType(typeof(HeartbeatLost)), KnownType(typeof(Emergency)),
        KnownType(typeof(Remote)), KnownType(typeof(Guarded)), KnownType(typeof(GuardLost)), KnownType(typeof(LifeGuarding)),
        KnownType(typeof(Srdo)), KnownType(typeof(SrdoEvent)), KnownType(typeof(FailSafeCommand))]
    internal abstract record Observation;
    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data}";
    }

    // A remote frame the node sent, as a node guarding consumer does.
    [DataContract]
    internal sealed record Remote([property: DataMember] uint Id) : Observation
    {
        public override string ToString() => $"{Id:X3} remote";
    }

    [DataContract]
    internal sealed record State([property: DataMember] string Name) : Observation
    {
        internal const string Initialisation = "initialisation", PreOperational = "pre-operational", Operational = "operational", Stopped = "stopped";

        public override string ToString() => Name;
    }

    // The library did not take the application's error report.
    [DataContract]
    internal sealed record Refused : Observation
    {
        public override string ToString() => "refused";
    }

    // The node took a SYNC, with the counter it carried if it carried one.
    [DataContract]
    internal sealed record Sync([property: DataMember] byte? Counter = null) : Observation
    {
        public override string ToString() => Counter is { } counter ? $"SYNC {counter}" : "SYNC";
    }

    // The node passed the data of an RPDO to the application, by the number of the RPDO.
    [DataContract]
    internal sealed record Rpdo([property: DataMember] int Pdo, [property: DataMember] string Data) : Observation
    {
        public override string ToString() => $"RPDO {Pdo} {Data}";
    }

    // The node told the application that an RPDO stayed away for longer than its event timer.
    [DataContract]
    internal sealed record RpdoTimeout([property: DataMember] int Pdo) : Observation
    {
        public override string ToString() => $"RPDO {Pdo} timeout";
    }

    // The node indicated a heartbeat of another node, with the NMT state it carried.
    [DataContract]
    internal sealed record Heard([property: DataMember] int Node, [property: DataMember] string State) : Observation
    {
        internal const string BootUp = "boot-up", Stopped = "stopped", Operational = "operational", PreOperational = "pre-operational";

        public override string ToString() => $"heartbeat {Node:X2}h {State}";
    }

    // The node told the application that a watched node sent no heartbeat within its consumer time.
    [DataContract]
    internal sealed record HeartbeatLost([property: DataMember] int Node, [property: DataMember] int Milliseconds) : Observation
    {
        public override string ToString() => $"heartbeat {Node:X2}h lost after {Milliseconds} ms";
    }

    // The node passed the emergency of another node on: its node-ID, the emergency error code, the
    // error register and the five bytes of the manufacturer-specific field.
    [DataContract]
    internal sealed record Emergency([property: DataMember] int Node, [property: DataMember] int Code, [property: DataMember] int Register,
        [property: DataMember] string Field) : Observation
    {
        public override string ToString() => $"emergency {Node:X2}h {Code:X4}h register {Register:X2}h field {Field}";
    }

    // The node took the response of a node it guards: the NMT state it carried and its toggle bit.
    [DataContract]
    internal sealed record Guarded([property: DataMember] int Node, [property: DataMember] string State, [property: DataMember] int Toggle) : Observation
    {
        public override string ToString() => $"guarding {Node:X2}h {State} toggle {Toggle}";
    }

    // The node told the application that a guarded node gave no response within its node life time.
    [DataContract]
    internal sealed record GuardLost([property: DataMember] int Node, [property: DataMember] int Milliseconds, [property: DataMember] int Factor) : Observation
    {
        public override string ToString() => $"guarding {Node:X2}h lost after {Milliseconds} ms x {Factor}";
    }

    // The node told the application of its life guarding event: that it was not polled within its
    // node life time, or that it is polled again, with the guard time and the life time factor.
    [DataContract]
    internal sealed record LifeGuarding([property: DataMember] string State, [property: DataMember] int Milliseconds, [property: DataMember] int Factor) : Observation
    {
        internal const string Occurred = "occurred", Resolved = "resolved";

        public override string ToString() => $"life guarding {State} ({Milliseconds} ms x {Factor})";
    }

    // The node passed the data of an SRDO to the safety-related application, by the number of the SRDO.
    [DataContract]
    internal sealed record Srdo([property: DataMember] int Number, [property: DataMember] string Data) : Observation
    {
        public override string ToString() => $"SRDO {Number} received {Data}";
    }

    // The node told the safety-related application that SRDO n is valid, or why it is not.
    [DataContract]
    internal sealed record SrdoEvent([property: DataMember] int Number, [property: DataMember] string What) : Observation
    {
        internal const string Valid = "valid", Sct = "SCT event", Srvt = "SRVT event", NotReceived = "not received yet",
            NotOperational = "not operational", ConfigurationInvalid = "configuration not valid", OutOfOrder = "out of order",
            Mismatch = "not the inverse", Deleted = "deleted";

        public override string ToString() => $"SRDO {Number} {What}";
    }

    // The node told the safety-related application that a global fail-safe command was received.
    [DataContract]
    internal sealed record FailSafeCommand : Observation
    {
        public override string ToString() => "GFC received";
    }

    // The node whose heartbeat fences the receive path. It is reported in every NMT state, Stopped included.
    private const byte Witness = 0x7E;

    private readonly ManualTimeSource _clock = new();
    private readonly ControllableBus _bus;
    private readonly Channel<Observation> _wire = Channel.CreateUnbounded<Observation>();
    private readonly Channel<Sync> _syncs = Channel.CreateUnbounded<Sync>();
    private readonly Channel<Observation> _pdos = Channel.CreateUnbounded<Observation>();
    private readonly Channel<Observation> _others = Channel.CreateUnbounded<Observation>();
    private readonly SemaphoreSlim _fence = new(0);
    private readonly List<Task> _waiting = new();
    private bool _switchedOn;

    internal CanOpenNode Node { get; }

    // echo: whether the bus hands back to the node what the node sends. It does unless a vector
    // is about the difference.
    internal NodeReplay(CanOpenNodeOptions? options = null, CanOpenDeviceDescription? description = null, bool echo = true)
    {
        string session = VirtualAdapterFixture.NewSession("cia301-node");
        _bus = echo ? ControllableBus.EchoCapable(session) : ControllableBus.Plain(session);
        _bus.OnTransmitting = frame => _wire.Writer.TryWrite(frame.IsRemoteFrame
            ? new Remote((uint)frame.ID)
            : new Wire((uint)frame.ID, SdoReplay.Hex(frame.Data.ToArray())));
        Node = new CanOpenNode(new CanBusService(_bus), 0x2A, options ?? new CanOpenNodeOptions(), ownsService: true, timeSource: _clock, description: description);
        Node.SyncReceived += (_, e) => _syncs.Writer.TryWrite(new Sync(e.Counter));
        Node.RpdoReceived += (_, e) => _pdos.Writer.TryWrite(new Rpdo(e.PdoIndex, SdoReplay.Hex(e.Payload)));
        ((CanKit.Pro.CANopen.Pdo.ICanOpenPdoMonitoring)Node).RpdoTimeout += (_, e) => _pdos.Writer.TryWrite(new RpdoTimeout(e.PdoIndex));
        Node.HeartbeatReceived += (_, e) =>
        {
            if (e.ProducerNodeId == Witness) _fence.Release();
            else
            {
                _others.Writer.TryWrite(new Heard(e.ProducerNodeId, Named(e.State)));
            }
        };
        Node.EmcyReceived += (_, e) => _others.Writer.TryWrite(new Emergency(e.Message.ProducerNodeId, e.Message.ErrorCode,
            e.Message.ErrorRegister, SdoReplay.Hex(e.Message.ManufacturerSpecific)));
        Node.NodeGuardingReceived += (_, e) => _others.Writer.TryWrite(new Guarded(e.ProducerNodeId, Named(e.State), e.Toggle ? 1 : 0));
        Node.NodeGuardingTimeout += (_, e) => _others.Writer.TryWrite(
            new GuardLost(e.ProducerNodeId, (int)e.GuardTime.TotalMilliseconds, e.LifeTimeFactor));
        Node.LifeGuardingEvent += (_, e) => _others.Writer.TryWrite(new LifeGuarding(
            e.State == LifeGuardingState.Occurred ? LifeGuarding.Occurred : LifeGuarding.Resolved, (int)e.GuardTime.TotalMilliseconds, e.LifeTimeFactor));
        Node.HeartbeatTimeout += (_, e) => _others.Writer.TryWrite(new HeartbeatLost(e.ProducerNodeId, (int)e.Timeout.TotalMilliseconds));
        if (Node.SrdoCount == 0) return;
        var safety = Node.Safety();
        safety.SrdoReceived += (_, e) => _others.Writer.TryWrite(new Srdo(e.SrdoNumber, SdoReplay.Hex(e.Payload)));
        safety.SrdoStateChanged += (_, e) => _others.Writer.TryWrite(new SrdoEvent(e.SrdoNumber, e.IsValid ? SrdoEvent.Valid : e.Reason switch
        {
            SrdoInvalidReason.SafeguardCycleExpired => SrdoEvent.Sct,
            SrdoInvalidReason.ValidationTimeExpired => SrdoEvent.Srvt,
            SrdoInvalidReason.NotReceived => SrdoEvent.NotReceived,
            SrdoInvalidReason.NotOperational => SrdoEvent.NotOperational,
            SrdoInvalidReason.ConfigurationInvalid => SrdoEvent.ConfigurationInvalid,
            SrdoInvalidReason.OutOfOrder => SrdoEvent.OutOfOrder,
            SrdoInvalidReason.Mismatch => SrdoEvent.Mismatch,
            null => SrdoEvent.Deleted,
            var other => other.ToString()!,
        }));
        safety.GlobalFailsafeCommandReceived += (_, _) => _others.Writer.TryWrite(new FailSafeCommand());
    }

    public void Dispose()
    {
        Node.Dispose();
        _bus.Dispose();
        // The disposal ends the calls that still waited. How is not part of any vector.
        foreach (var call in _waiting) call.ContinueWith(static ended => _ = ended.Exception, TaskScheduler.Default);
    }

    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        if (!_switchedOn)
        {
            _switchedOn = true;
            if (Node.SrdoCount > 0) await ForgetWhatWasToldWhileSwitchingOnAsync(stop);
        }
        bool refused = false;
        switch (input)
        {
            case Raise raise:
                // An emergency that has to wait, for the inhibit time or for the device to leave
                // Stopped, is not sent in this step. Its call ends in the step that sends it.
                var raised = Node.SendEmcyAsync(raise.Code, raise.Register, SdoReplay.Bytes(raise.Field), stop);
                if (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(Node) && !raised.IsCompleted)
                {
                    _waiting.Add(raised);
                    break;
                }
                try
                {
                    await raised.WithTimeoutAsync(SdoReplay.Guard);
                }
                catch (InvalidOperationException)
                {
                    refused = true;
                }
                break;
            case Event internalEvent:
                await Node.TriggerTpdoAsync(internalEvent.Pdo, stop).WithTimeoutAsync(SdoReplay.Guard);
                break;
            case Set set:
                // Least significant byte first, in the size the object has.
                int size = Node.ObjectDictionary.ReadRaw((ushort)set.Index, (byte)set.Subindex).Length;
                Node.ObjectDictionary.WriteRaw((ushort)set.Index, (byte)set.Subindex, BitConverter.GetBytes(set.Value).AsSpan(0, size).ToArray());
                break;
            case Command command:
                Inject(CanFrame.Classic(0x000, SdoReplay.Bytes(command.Data)));
                break;
            case Receive receive:
                Inject(CanFrame.Classic(receive.Id, SdoReplay.Bytes(receive.Data)));
                break;
            case ReceiveExtended extended:
                Inject(CanFrame.Classic(extended.Id, SdoReplay.Bytes(extended.Data), isExtendedFrame: true));
                break;
            case SendSource source:
                try
                {
                    await Node.SendSourceMpdoAsync(source.Pdo, (ushort)source.Index, (byte)source.Subindex, stop).WithTimeoutAsync(SdoReplay.Guard);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException)
                {
                    refused = true;
                }
                break;
            case SendDestination destination:
                try
                {
                    await Node.SendDestinationMpdoAsync(destination.Pdo, (byte)destination.Node, (ushort)destination.Index,
                        (byte)destination.Subindex, SdoReplay.Bytes(destination.Data), stop).WithTimeoutAsync(SdoReplay.Guard);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException)
                {
                    refused = true;
                }
                break;
            case Controller controller:
                _bus.BusState = controller.State switch
                {
                    Controller.ErrorActive => BusState.ErrActive,
                    Controller.ErrorPassive => BusState.ErrPassive,
                    Controller.BusOff => BusState.BusOff,
                    var other => throw new ArgumentException($"No controller state '{other}'.")
                };
                break;
            case Control control:
                try
                {
                    await Node.SendNmtCommandAsync((NmtCommand)control.Specifier, (byte)control.Node, stop).WithTimeoutAsync(SdoReplay.Guard);
                }
                catch (ArgumentOutOfRangeException)
                {
                    refused = true;
                }
                break;
            case Guard guard:
                try
                {
                    Node.StartNodeGuardingConsumer((byte)guard.Node, TimeSpan.FromMilliseconds(guard.Milliseconds), (byte)guard.Factor);
                }
                catch (ArgumentOutOfRangeException)
                {
                    refused = true;
                }
                break;
            case Unguard unguard:
                Node.StopNodeGuardingConsumer((byte)unguard.Node);
                break;
            case Request request:
                await Node.Safety().TriggerSrdoAsync(request.Srdo, stop).WithTimeoutAsync(SdoReplay.Guard);
                break;
            case FailSafe:
                try
                {
                    await Node.Safety().SendGlobalFailsafeCommandAsync(stop).WithTimeoutAsync(SdoReplay.Guard);
                }
                catch (InvalidOperationException)
                {
                    refused = true;
                }
                break;
            case Poll poll:
                Inject(CanFrame.Classic(poll.Id, ReadOnlyMemory<byte>.Empty, isRemoteFrame: true));
                break;
            case Advance advance:
                _clock.Advance(TimeSpan.FromMilliseconds(advance.Milliseconds));
                break;
        }
        // What the step made the node send is out once its chains have run. The fence behind it
        // tells that everything received up to here, the echo of those frames included, has been
        // handled and its events delivered, and what that handling sent is drained once more.
        await DrainAsync();
        await FenceAsync(stop);
        await DrainAsync();
        // A call that waited and has ended since tells what became of it, here as in its own step.
        foreach (var ended in _waiting.Where(call => call.IsCompleted).ToArray())
        {
            _waiting.Remove(ended);
            await ended;
        }
        // Frames in wire order, then the SYNCs the node took, then what it told the application
        // about its RPDOs, then about the heartbeats and emergencies of other nodes, in the order it told it. The
        // order between a frame and an indication, or between two of these groups, is not observed.
        var result = new List<Observation>();
        Take(_wire.Reader, result);
        Take(_syncs.Reader, result);
        Take(_pdos.Reader, result);
        Take(_others.Reader, result);
        if (refused) result.Add(new Refused());
        if (input is Inspect)
        {
            result.Add(new State(Node.State switch
            {
                NmtState.Initializing => State.Initialisation,
                NmtState.PreOperational => State.PreOperational,
                NmtState.Operational => State.Operational,
                NmtState.Stopped => State.Stopped,
                var other => other.ToString()
            }));
        }
        return result.ToArray();
    }

    // A node with an SRDO that exists by default tells its application, while it is switched on,
    // that the SRDO is not operational. The application's handler is attached once the node
    // exists, and the node reports from its own threads: whether that first report finds the
    // handler there is a race, and not one of any rule. So the first step begins once the node
    // has settled, and what it told about its SRDOs until then is not observed.
    private async Task ForgetWhatWasToldWhileSwitchingOnAsync(CancellationToken stop)
    {
        await DrainAsync();
        await FenceAsync(stop);
        var kept = new List<Observation>();
        Take(_others.Reader, kept);
        foreach (var told in kept.Where(static told => told is not SrdoEvent)) _others.Writer.TryWrite(told);
    }

    // Everything the channel holds by now, in the order it was written.
    private static void Take<T>(ChannelReader<T> reader, List<Observation> result)
        where T : Observation
    {
        while (reader.TryRead(out var observed)) result.Add(observed);
    }

    private void Inject(CanFrame frame)
    {
        using (frame) _bus.RaiseObserved(frame, isEcho: false);
    }

    // The NMT state another node reported, by heartbeat or by its guarding response.
    private static string Named(NmtState state) => state switch
    {
        NmtState.Initializing => Heard.BootUp,
        NmtState.Stopped => Heard.Stopped,
        NmtState.Operational => Heard.Operational,
        NmtState.PreOperational => Heard.PreOperational,
        var other => other.ToString()
    };

    private async Task DrainAsync()
    {
        await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(Node);
        await CanOpenTransmitBarrier.DrainHeartbeatAsync(Node);
        await CanOpenTransmitBarrier.DrainSyncAsync(Node);
        if (Node.SrdoCount > 0) await CanOpenTransmitBarrier.DrainSrdoAsync(Node);
    }

    // The bus reader and the delivery of events are asynchronous, and both keep their order. A
    // heartbeat of another node, sent last, has been reported once everything before it has.
    private async Task FenceAsync(CancellationToken stop)
    {
        using var witness = CanFrame.Classic(0x700 + Witness, new byte[] { 0x05 });
        _bus.RaiseObserved(witness, isEcho: false);
        await _fence.WaitAsync(stop).WithTimeoutAsync(SdoReplay.Guard);
    }
}
