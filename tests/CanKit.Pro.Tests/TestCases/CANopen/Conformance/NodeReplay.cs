using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// One CanOpenNode with node-ID 2Ah on a scripted bus with a manual clock. The script sends NMT
// commands on 000h, data frames such as an SDO request, and remote frames, and it acts as the
// application that reports an error. Everything the node transmits is an observation, the boot-up
// message at power-on included: it belongs to the first step.
internal sealed class NodeReplay : IReplayAdapter<NodeReplay.Input, NodeReplay.Observation>
{
    [DataContract, KnownType(typeof(Command)), KnownType(typeof(Receive)), KnownType(typeof(Poll)), KnownType(typeof(Advance)),
        KnownType(typeof(Inspect)), KnownType(typeof(Raise))]
    internal abstract record Input;
    [DataContract]
    internal sealed record Command([property: DataMember] string Data) : Input;
    [DataContract]
    internal sealed record Receive([property: DataMember] int Id, [property: DataMember] string Data) : Input;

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

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(State)), KnownType(typeof(Refused))]
    internal abstract record Observation;
    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data}";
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

    // The node whose heartbeat fences the receive path. It is reported in every NMT state, Stopped included.
    private const byte Witness = 0x7E;

    private readonly ManualTimeSource _clock = new();
    private readonly ControllableBus _bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("cia301-node"));
    private readonly Channel<Wire> _wire = Channel.CreateUnbounded<Wire>();
    private readonly SemaphoreSlim _fence = new(0);

    internal CanOpenNode Node { get; }

    internal NodeReplay(CanOpenNodeOptions? options = null)
    {
        _bus.OnTransmitting = frame => _wire.Writer.TryWrite(new Wire((uint)frame.ID, SdoReplay.Hex(frame.Data.ToArray())));
        Node = new CanOpenNode(new CanBusService(_bus), 0x2A, options ?? new CanOpenNodeOptions(), ownsService: true, timeSource: _clock);
        Node.HeartbeatReceived += (_, e) =>
        {
            if (e.ProducerNodeId == Witness) _fence.Release();
        };
    }

    public void Dispose()
    {
        Node.Dispose();
        _bus.Dispose();
    }

    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        bool refused = false;
        switch (input)
        {
            case Raise raise:
                try
                {
                    await Node.SendEmcyAsync(raise.Code, raise.Register, SdoReplay.Bytes(raise.Field), stop).WithTimeoutAsync(SdoReplay.Guard);
                }
                catch (InvalidOperationException)
                {
                    refused = true;
                }
                break;
            case Command command:
                await InjectAsync(CanFrame.Classic(0x000, SdoReplay.Bytes(command.Data)), stop);
                break;
            case Receive receive:
                await InjectAsync(CanFrame.Classic(receive.Id, SdoReplay.Bytes(receive.Data)), stop);
                break;
            case Poll poll:
                await InjectAsync(CanFrame.Classic(poll.Id, ReadOnlyMemory<byte>.Empty, isRemoteFrame: true), stop);
                break;
            case Advance advance:
                _clock.Advance(TimeSpan.FromMilliseconds(advance.Milliseconds));
                break;
        }
        await CanOpenTransmitBarrier.DrainEmcyAsync(Node);
        await CanOpenTransmitBarrier.DrainHeartbeatAsync(Node);
        var result = new List<Observation>();
        while (_wire.Reader.TryRead(out var sent)) result.Add(sent);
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

    private async Task InjectAsync(CanFrame frame, CancellationToken stop)
    {
        using (frame)
        {
            _bus.RaiseObserved(frame, isEcho: false);
            // The bus reader is asynchronous. The heartbeat behind the frame tells when it has been handled.
            using var witness = CanFrame.Classic(0x700 + Witness, new byte[] { 0x05 });
            _bus.RaiseObserved(witness, isEcho: false);
            await _fence.WaitAsync(stop).WithTimeoutAsync(SdoReplay.Guard);
        }
    }
}
