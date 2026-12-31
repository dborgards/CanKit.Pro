using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.Infrastructure.Replay;
using CanKit.Pro.Tests.TestCases.CANopen.Lss;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// One LSS master on a scripted bus. The script is the application that calls a service of the
// master, the slaves that answer on 7E4h, and the time that passes. Everything the master sends
// is an observation, and so is what a service returns to the application.
//
// One service runs at a time. Its timeouts run on a virtual clock that only Advance moves.
internal sealed class LssMasterReplay : IReplayAdapter<LssMasterReplay.Input, LssMasterReplay.Observation>
{
    [DataContract, KnownType(typeof(Call)), KnownType(typeof(Answer)), KnownType(typeof(Frame)), KnownType(typeof(Advance))]
    internal abstract record Input;

    // The application calls a service. The step ends when the service has returned or waits for
    // time to pass.
    [DataContract]
    internal sealed record Call([property: DataMember] string Service, [property: DataMember] uint[] Arguments) : Input
    {
        internal const string SwitchGlobal = "switch-state-global", SwitchSelective = "switch-state-selective",
            ConfigureNodeId = "configure-node-id", ConfigureBitTiming = "configure-bit-timing",
            ActivateBitTiming = "activate-bit-timing", Store = "store-configuration", Inquire = "inquire",
            InquireAddress = "inquire-address", IdentifyRemote = "identify-remote-slave",
            IdentifyNonConfigured = "identify-non-configured-remote-slave", Fastscan = "fastscan";

        public override string ToString() => $"{Service}({string.Join(", ", Arguments.Select(a => $"{a:X}h"))})";
    }

    // A frame on 7E4h that the service in progress acts on at once: it returns, or it sends its
    // next request. The step ends when it has. A master that does not act on the frame fails the
    // vector by the hang guard, which asserts nothing about time.
    [DataContract]
    internal sealed record Answer([property: DataMember] string Data) : Input;

    // Any other frame: one the master has to leave alone, or one whose effect shows only when a
    // window ends. The step ends when the master's reader has taken the frame; what the master
    // makes of it shows in the steps that follow.
    [DataContract]
    internal sealed record Frame([property: DataMember] uint Id, [property: DataMember] string Data,
        [property: DataMember] bool Extended = false) : Input;

    [DataContract]
    internal sealed record Advance([property: DataMember] int Milliseconds) : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(Returned))]
    internal abstract record Observation;

    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data) : Observation
    {
        public override string ToString() => $"{Id:X3} {Data}";
    }

    // What the service gave back to the application.
    [DataContract]
    internal sealed record Returned([property: DataMember] string Value) : Observation
    {
        internal const string Done = "done", Found = "found", None = "none", Timeout = "timeout", Refused = "refused";

        public override string ToString() => $"returned {Value}";
    }

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly VirtualClock _clock = new();
    private readonly ProtocolActor _timers;
    private readonly LssTestService _service = new();
    private readonly LssMaster _master;
    private readonly List<Wire> _sent = new();
    private int _sentCount;
    private Task<string>? _call;

    internal LssMasterReplay(LssMasterOptions? options = null)
    {
        // Zero is how a transport says it has no time stamp.
        _clock.Advance(TimeSpan.FromSeconds(1));
        _timers = _clock.NewActor();
        _service.Send = frame =>
        {
            long now = _clock.Elapsed.Ticks;
            lock (_sent)
            {
                _sent.Add(new Wire((uint)frame.ID, SdoReplay.Hex(frame.Data.ToArray())));
                _sentCount++;
            }
            return Task.FromResult(new TxConfirmation { Confirmed = true, HostHandoffTimestamp = now, HostTransmitTimestamp = now });
        };
        _master = new LssMaster(_service, options ?? new LssMasterOptions(), ownsService: false, _timers);
    }

    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        switch (input)
        {
            case Call call:
                if (_call is { IsCompleted: false }) throw new InvalidOperationException("A service is still in progress.");
                _call = Start(call, stop);
                break;
            case Answer answer:
                int before = Volatile.Read(ref _sentCount);
                await InjectAsync(CanOpenCobId.LssSlaveMessage, answer.Data, extended: false);
                await UntilAsync(() => _call is null or { IsCompleted: true } || Volatile.Read(ref _sentCount) != before, "act on an answer");
                break;
            case Frame frame:
                await InjectAsync(frame.Id, frame.Data, frame.Extended);
                break;
            case Advance advance:
                await _clock.AdvanceAsync(TimeSpan.FromMilliseconds(advance.Milliseconds));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(input));
        }

        // The service has returned, or it waits for a time only Advance brings. In between it is
        // on its way from one to the other, and the step waits for it.
        var deadline = DateTime.UtcNow + Guard;
        while (_call is { IsCompleted: false } && await _timers.NextTimerDelayAsync() is null)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The LSS master neither returned nor waited for a time.");
            await Task.Delay(1, stop);
        }

        var seen = new List<Observation>();
        lock (_sent)
        {
            seen.AddRange(_sent);
            _sent.Clear();
        }
        if (_call is { IsCompleted: true })
        {
            seen.Add(new Returned(await _call));
            _call = null;
        }
        return seen.ToArray();
    }

    private async Task UntilAsync(Func<bool> reached, string what)
    {
        var deadline = DateTime.UtcNow + Guard;
        while (!reached())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"The LSS master did not {what}.");
            await Task.Delay(1);
        }
    }

    private Task InjectAsync(uint id, string data, bool extended) => _service.Subscription.Enqueue(new CanFrameEvent(
        new CanFrameView(CanFrameType.Can20, (int)id, SdoReplay.Bytes(data), extended ? FrameFlags.Ext : FrameFlags.None),
        false, TimeSpan.Zero, _clock.Elapsed.Ticks));

    private async Task<string> Start(Call call, CancellationToken stop)
    {
        var a = call.Arguments;
        try
        {
            switch (call.Service)
            {
                case Call.SwitchGlobal:
                    await _master.SwitchStateGlobalAsync((LssState)a[0], stop);
                    return Returned.Done;
                case Call.SwitchSelective:
                    return await _master.SwitchStateSelectiveAsync(new LssAddress(a[0], a[1], a[2], a[3]), stop) ? Returned.Found : Returned.None;
                case Call.ConfigureNodeId:
                    return Text(await _master.ConfigureNodeIdAsync((byte)a[0], stop));
                case Call.ConfigureBitTiming:
                    return Text(await _master.ConfigureBitTimingAsync((byte)a[0], (byte)a[1], stop));
                case Call.ActivateBitTiming:
                    await _master.ActivateBitTimingAsync((ushort)a[0], returnToWaiting: a[1] != 0, cancellationToken: stop);
                    return Returned.Done;
                case Call.Store:
                    return Text(await _master.StoreConfigurationAsync(stop));
                case Call.Inquire:
                    return a[0] switch
                    {
                        LssCommand.InquireVendorId => $"{await _master.InquireVendorIdAsync(stop):X8}",
                        LssCommand.InquireProductCode => $"{await _master.InquireProductCodeAsync(stop):X8}",
                        LssCommand.InquireRevisionNumber => $"{await _master.InquireRevisionNumberAsync(stop):X8}",
                        LssCommand.InquireSerialNumber => $"{await _master.InquireSerialNumberAsync(stop):X8}",
                        LssCommand.InquireNodeId => $"{await _master.InquireNodeIdAsync(stop):X2}",
                        _ => throw new ArgumentOutOfRangeException(nameof(call)),
                    };
                case Call.InquireAddress:
                    return Text(await _master.InquireAddressAsync(stop));
                case Call.IdentifyRemote:
                    return await _master.IdentifyRemoteSlavesAsync(new LssIdentityRange(a[0], a[1], a[2], a[3], a[4], a[5]), stop)
                        ? Returned.Found : Returned.None;
                case Call.IdentifyNonConfigured:
                    return await _master.IdentifyNonConfiguredSlavesAsync(stop) ? Returned.Found : Returned.None;
                case Call.Fastscan:
                    var result = await _master.FastscanAsync(new LssFastscanRequest
                    {
                        VendorId = Field(a, 0),
                        ProductCode = Field(a, 3),
                        RevisionNumber = Field(a, 6),
                        SerialNumber = Field(a, 9),
                    }, stop);
                    return result.Status switch
                    {
                        LssFastscanStatus.Found => $"{Returned.Found} {Text(result.Address)}",
                        LssFastscanStatus.NoUnconfiguredSlave => Returned.None,
                        _ => $"no match {Text(result.Address)}",
                    };
                default:
                    throw new ArgumentOutOfRangeException(nameof(call));
            }
        }
        catch (LssTimeoutException)
        {
            return Returned.Timeout;
        }
        catch (ArgumentException)
        {
            return Returned.Refused;
        }
    }

    // Three numbers for each LSS number of a Fastscan: how it is treated, its value, and how many
    // of its high bits are known.
    private static LssFastscanField Field(uint[] a, int at) =>
        new() { Mode = (LssFastscanFieldMode)a[at], Value = a[at + 1], KnownHighBitCount = (int)a[at + 2] };

    private static string Text(LssServiceResult result) => result.ErrorCode == 0 && result.SpecError == 0
        ? "ok" : $"error {result.ErrorCode:X2} specific {result.SpecError:X2}";

    private static string Text(LssAddress address) =>
        $"{address.VendorId:X8} {address.ProductCode:X8} {address.RevisionNumber:X8} {address.SerialNumber:X8}";

    public void Dispose()
    {
        _master.Dispose();
        _service.Dispose();
        _clock.Dispose();
        // The disposal ends a service that still waited. How is not part of any vector.
        _call?.ContinueWith(static ended => _ = ended.Exception, TaskScheduler.Default);
    }
}
