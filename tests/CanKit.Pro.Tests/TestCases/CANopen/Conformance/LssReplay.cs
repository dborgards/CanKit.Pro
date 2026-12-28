using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// One CanOpenNode as LSS slave on a scripted bus. The script sends LSS master frames on 7E5h and
// NMT commands on 000h. Everything the node transmits is an observation, whatever its CAN-ID.
// The identity is 1018h: vendor 11223344h, product 55667788h, revision 00010002h, serial 0A0B0C0Dh.
internal sealed class LssReplay : IReplayAdapter<LssReplay.Input, LssReplay.Observation>
{
    internal const byte Unconfigured = 0xFF;

    [DataContract, KnownType(typeof(Master)), KnownType(typeof(Nmt)), KnownType(typeof(Inspect))]
    internal abstract record Input;
    [DataContract]
    internal sealed record Master([property: DataMember] string Data) : Input;
    [DataContract]
    internal sealed record Nmt([property: DataMember] string Data) : Input;
    [DataContract]
    internal sealed record Inspect : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(Status))]
    internal abstract record Observation;
    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data}";
    }

    // The LSS state and the node-ID the node currently communicates with, FFh for none.
    [DataContract]
    internal sealed record Status([property: DataMember] string Lss, [property: DataMember] byte NodeId) : Observation
    {
        internal const string Waiting = "waiting", Configuration = "configuration";

        public override string ToString() => $"{Lss}, node-ID {NodeId:X2}h";
    }

    // A store that accepts the configuration, or reports that its media cannot be accessed.
    internal sealed class Storage(bool works) : ILssConfigurationStore
    {
        // Nothing was stored before the vector starts: the slave powers on with the node-ID it was built with.
        public bool TryLoad(out byte nodeId, out byte tableSelector, out byte tableIndex)
        {
            nodeId = tableSelector = tableIndex = 0;
            return false;
        }

        public bool TryStore(byte nodeId, byte tableSelector, byte tableIndex, out byte specError)
        {
            specError = 0;
            return works;
        }
    }

    private readonly ManualTimeSource _clock = new();
    private readonly ControllableBus _bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("cia305-lss"));
    private readonly Channel<Wire> _wire = Channel.CreateUnbounded<Wire>();
    private readonly SemaphoreSlim _fence = new(0);
    private bool _started;

    internal CanOpenNode Node { get; }

    internal LssReplay(byte nodeId, LssSlaveOptions? lss = null)
    {
        _bus.OnTransmitting = frame => _wire.Writer.TryWrite(new Wire((uint)frame.ID, SdoReplay.Hex(frame.Data.ToArray())));
        Node = new CanOpenNode(new CanBusService(_bus), nodeId, new CanOpenNodeOptions { Lss = lss ?? new LssSlaveOptions() },
            ownsService: true, timeSource: _clock);
        var od = Node.ObjectDictionary;
        od.WriteUnsigned(0x1018, 0x00, 4);
        od.WriteUnsigned(0x1018, 0x01, 0x11223344);
        // The default dictionary has the vendor-ID only.
        od.AddU32(0x1018, 0x02, 0x55667788);
        od.AddU32(0x1018, 0x03, 0x00010002);
        od.AddU32(0x1018, 0x04, 0x0A0B0C0D);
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

    // The node whose heartbeat fences the receive path. Unlike SYNC, a heartbeat of another node
    // is reported in every NMT state, also by a slave that has no node-ID.
    private const byte Witness = 0x7E;

    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        if (!_started)
        {
            // A configured slave announces itself when it is opened. That boot-up is not part of any vector.
            _started = true;
            await SettleAsync();
            while (_wire.Reader.TryRead(out _)) { }
        }
        if (input is Master or Nmt)
        {
            using var frame = input is Master master
                ? CanFrame.Classic(0x7E5, SdoReplay.Bytes(master.Data))
                : CanFrame.Classic(0x000, SdoReplay.Bytes(((Nmt)input).Data));
            _bus.RaiseObserved(frame, isEcho: false);
            // The bus reader is asynchronous. The heartbeat behind the frame tells when it has been handled.
            using var witness = CanFrame.Classic(0x700 + Witness, new byte[] { 0x05 });
            _bus.RaiseObserved(witness, isEcho: false);
            await _fence.WaitAsync(stop).WithTimeoutAsync(SdoReplay.Guard);
        }
        await SettleAsync();
        var sent = new List<Wire>();
        while (_wire.Reader.TryRead(out var frame)) sent.Add(frame);
        // A boot-up message and the other frames of one step leave through independent paths and
        // CiA 305 defines no order between them. They are reported in wire order, boot-up last.
        var result = new List<Observation>(sent.Where(frame => !IsBootUp(frame)));
        result.AddRange(sent.Where(IsBootUp));
        if (input is Inspect)
        {
            // Any value other than the two states of the automaton is reported as what it is.
            string state = Node.LssState() switch
            {
                LssState.Waiting => Status.Waiting,
                LssState.Configuration => Status.Configuration,
                var other => other.ToString()
            };
            result.Add(new Status(state, Node.NodeId));
        }
        return result.ToArray();
    }

    private static bool IsBootUp(Wire frame) => frame.Id is > 0x700 and <= 0x77F && frame.Data == "00";

    // Boot-up messages leave through a chain of their own that the transmit barrier does not see.
    // It is read on the actor and awaited until it is the same task twice.
    private async Task SettleAsync()
    {
        await CanOpenTransmitBarrier.DrainAsync(Node);
        Task? last = null;
        while (true)
        {
            Task? current = null;
            await Node.PostToActorAsync(() => current = Node.HeartbeatSendChain);
            await current!.WithTimeoutAsync(SdoReplay.Guard);
            if (ReferenceEquals(current, last)) break;
            last = current;
        }
        await CanOpenTransmitBarrier.DrainAsync(Node);
    }
}
