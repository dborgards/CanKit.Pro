using System;
using System.Collections.Generic;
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
// bus, lets the application request the NMT service, decides whether the bus confirms what the
// device sends, and lets time pass. What the device hands to the bus is an observation, and so is
// every change of its NMT state and what a request returns to the application.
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
        KnownType(typeof(Advance)), KnownType(typeof(Probe))]
    internal abstract record Input;

    [DataContract]
    internal sealed record PowerOn : Input;

    [DataContract]
    internal sealed record Frame([property: DataMember] uint Id, [property: DataMember] string Data,
        [property: DataMember] string Format = Fd) : Input;

    // The application requests the NMT service of the device as NMT manager.
    [DataContract]
    internal sealed record Request([property: DataMember] byte CommandSpecifier, [property: DataMember] byte Address) : Input;

    // Whether the bus confirms what the device sends from here on.
    [DataContract]
    internal sealed record Bus([property: DataMember] bool Confirms) : Input;

    [DataContract]
    internal sealed record Advance([property: DataMember] int Milliseconds) : Input;

    // Asks the device for its NMT state. Shows a state that stayed, which no change reports.
    [DataContract]
    internal sealed record Probe : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(Unconfirmed)), KnownType(typeof(State)), KnownType(typeof(Returned)),
        KnownType(typeof(Now)), KnownType(typeof(Failure))]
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

    // The device reported a failure in the background. No vector expects one, so any fails its step.
    [DataContract]
    internal sealed record Failure([property: DataMember] string Text) : Observation
    {
        public override string ToString() => $"failure {Text}";
    }

    private readonly VirtualClock _clock = new();
    private readonly LssTestService _service = new();
    private readonly List<Observation> _seen = new();
    private readonly byte _nodeId;
    private readonly CanOpenFdNodeOptions _options;
    private CanOpenFdNode? _node;
    private volatile bool _confirms = true;

    internal FdNodeReplay(byte nodeId = 0x0A, CanOpenFdNodeOptions? options = null)
    {
        _nodeId = nodeId;
        _options = options ?? new CanOpenFdNodeOptions();
        // Zero is how a transport says it has no time stamp.
        _clock.Advance(TimeSpan.FromSeconds(1));
        _service.Send = frame =>
        {
            long now = _clock.Elapsed.Ticks;
            bool confirmed = _confirms;
            string data = SdoReplay.Hex(frame.Data.ToArray()), format = Format(frame);
            lock (_seen)
                _seen.Add(confirmed ? new Wire((uint)frame.ID, data, format) : new Unconfirmed((uint)frame.ID, data, format));
            return Task.FromResult(confirmed
                ? new TxConfirmation { Confirmed = true, HostHandoffTimestamp = now, HostTransmitTimestamp = now }
                : new TxConfirmation { Confirmed = false, FailureReason = TxConfirmFailureReason.Timeout });
        };
    }

    private CanOpenFdNode Node => _node ?? throw new InvalidOperationException("The device is not switched on.");

    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        Observation? result = null;
        switch (input)
        {
            case PowerOn:
                if (_node is not null) throw new InvalidOperationException("The device is switched on already.");
                _node = new CanOpenFdNode(_service, _nodeId, _options, ownsService: false, _clock.NewActor());
                _node.NmtStateChanged += (_, state) =>
                {
                    lock (_seen) _seen.Add(new State(Name(state)));
                };
                _node.BackgroundExceptionOccurred += (_, error) =>
                {
                    lock (_seen) _seen.Add(new Failure($"{error.GetType().Name}: {error.Message}"));
                };
                _node.Start();
                break;
            case Frame frame:
                _ = Node;
                await _service.Subscription.Enqueue(new CanFrameEvent(View(frame), false, TimeSpan.Zero, _clock.Elapsed.Ticks));
                break;
            case Request request:
                result = new Returned(await RequestAsync(request, stop));
                break;
            case Bus bus:
                _confirms = bus.Confirms;
                return [];
            case Advance advance:
                await _clock.AdvanceAsync(TimeSpan.FromMilliseconds(advance.Milliseconds));
                break;
            case Probe:
                await Node.SettleForTestsAsync();
                return [new Now(Name(Node.State))];
            default:
                throw new ArgumentOutOfRangeException(nameof(input));
        }

        await Node.SettleForTestsAsync();
        lock (_seen)
        {
            if (result is not null) _seen.Add(result);
            var seen = _seen.ToArray();
            _seen.Clear();
            return seen;
        }
    }

    private async Task<string> RequestAsync(Request request, CancellationToken stop)
    {
        try
        {
            await Node.SendNmtCommandAsync((NmtCommand)request.CommandSpecifier, request.Address, stop);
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
        _node?.Dispose();
        _service.Dispose();
        _clock.Dispose();
    }
}
