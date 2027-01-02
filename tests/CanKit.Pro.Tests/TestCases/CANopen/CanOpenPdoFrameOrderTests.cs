using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// FR-CO-005, FR-CO-057, #774: PDO and MPDO frames reach the bus in the order the node decided
/// them. Each frame takes its own trip through the thread pool; before #774 nothing kept a later
/// one from overtaking an earlier one, and for two frames of one PDO the consumer then kept the
/// older value.
/// </summary>
/// <remarks>
/// No clock and no load decides here. The first frame is held in the send path
/// (<c>BeforeControlFrameSendForTests</c>), where it would be overtaken, and the frames behind it
/// are given every chance to leave: the actor is run through, and the bus is asked what it took.
/// What the bus took is the assertion.
/// <para>
/// Where a test says that the bus <em>has</em> a frame, it waits for the bus to take it
/// (<c>Rig.TakenAsync</c>) and does not count on how long the frame's trip through the thread pool
/// takes: a loaded runner made that trip longer than the yields the test used to allow for it
/// (#798). Where a test says that the bus has <em>not</em> taken a frame, nothing can be waited
/// for. There the yields stay, as the chance a frame gets to be where it must not be; a slow
/// host can only let such a check pass, never fail.
/// </para>
/// </remarks>
public sealed class CanOpenPdoFrameOrderTests
{
    private const byte Device = 0x11;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    private sealed class Rig : IDisposable
    {
        private readonly StarvedReaderBusService _service = new();
        private readonly List<string> _taken = new();
        private readonly TaskCompletionSource<bool> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _firstTaken = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hold;

        internal CanOpenNode Node { get; }

        // Refuses the frames whose data starts with this byte, as a bus that does not take them.
        internal byte? Refuse { get; set; }

        // The bus has the frames whose data starts with this byte only once Taking is completed:
        // a driver call that takes its time.
        internal byte? Slow { get; set; }

        internal TaskCompletionSource<bool> Taking { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Rig()
        {
            Node = new CanOpenNode(_service, Device, new CanOpenNodeOptions(), ownsService: false, new ManualTimeSource());
            _service.ConfirmSendAsync = (frame, _) =>
            {
                bool refused = frame.Data.Length != 0 && frame.Data.Span[0] == Refuse;
                if (!refused && frame.ID is >= 0x180 and < 0x580)
                {
                    lock (_taken) _taken.Add($"{frame.ID:X3} {Convert.ToHexString(frame.Data.Span)}");
                    _firstTaken.TrySetResult(true);
                }
                var confirmation = new CanKit.Pro.RawCan.TxConfirmation
                {
                    Confirmed = !refused,
                    FailureReason = refused ? CanKit.Pro.RawCan.TxConfirmFailureReason.Timeout : CanKit.Pro.RawCan.TxConfirmFailureReason.None,
                };
                return frame.Data.Length != 0 && frame.Data.Span[0] == Slow ? TakeSlowlyAsync(confirmation) : Task.FromResult(confirmation);
            };
            // The first PDO frame that reaches the send path once the hold is armed waits there.
            Node.BeforeControlFrameSendForTests = id => id is >= 0x180 and < 0x580
                && Interlocked.CompareExchange(ref _hold, 2, 1) == 1 && _held.TrySetResult(true) ? _release.Task : Task.CompletedTask;
        }

        private async Task<CanKit.Pro.RawCan.TxConfirmation> TakeSlowlyAsync(CanKit.Pro.RawCan.TxConfirmation confirmation)
        {
            await Taking.Task.ConfigureAwait(false);
            return confirmation;
        }

        internal static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            var od = rig.Node.ObjectDictionary;
            od.AddU32(0x2000, 0, 0, OdAccess.ReadWrite, pdoMappable: true);
            od.AddU32(0x2001, 0, 0, OdAccess.ReadWrite, pdoMappable: true);
            rig.Node.ConfigureTpdo(1, new PdoMapping().Add(0x2000, 0, 32), cobId: 0x191);
            rig.Node.ConfigureTpdo(2, new PdoMapping().Add(0x2001, 0, 32), cobId: 0x291);
            rig.Node.ConfigureMultiplexedTpdo(3, MpdoAddressMode.Destination, 0x391);
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(rig.Node);
            await rig.Node.PostToActorAsync(() => rig.Node.HandleIncoming(CanOpenCobId.NmtCommand, [(byte)NmtCommand.Start, Device], isRtr: false));
            await CanOpenTransmitBarrier.DrainAsync(rig.Node);
            rig.Node.State.Should().Be(NmtState.Operational);
            return rig;
        }

        internal void HoldTheNextPdoFrame() => Volatile.Write(ref _hold, 1);

        internal Task HeldAsync() => _held.Task.WithTimeoutAsync(HangGuard);

        // The bus has taken its first PDO frame: the driver call for it has begun. A signal of
        // the bus, so it holds however long the frame's trip through the thread pool took.
        internal Task FirstTakenAsync() => _firstTaken.Task.WithTimeoutAsync(HangGuard);

        // Everything the node has decided so far has had its chance to leave: the actor has run
        // what was queued, and what could be handed to the bus has been. The yields are that
        // chance for a frame the bus must not have beyond the <paramref name="expected"/> ones,
        // and they end as soon as it has one.
        internal async Task SettleAsync(int expected = 0)
        {
            for (int i = 0; i < 4; i++) await Node.PostToActorAsync(() => { });
            for (int i = 0; i < 50 && Taken.Length == expected; i++) await Task.Yield();
            for (int i = 0; i < 4; i++) await Node.PostToActorAsync(() => { });
        }

        internal async Task ReleaseAsync()
        {
            _release.TrySetResult(true);
            await CanOpenTransmitBarrier.DrainAsync(Node);
        }

        internal string[] Taken
        {
            get { lock (_taken) return _taken.ToArray(); }
        }

        // The object of a TPDO takes another value: one event of that TPDO, and with it one frame,
        // decided by the time this returns.
        internal async Task ChangeAsync(ushort index, uint value)
        {
            Node.ObjectDictionary.WriteUnsigned(index, 0, value);
            await Node.PostToActorAsync(() => { });
            await Node.PostToActorAsync(() => { });
        }

        public void Dispose()
        {
            _release.TrySetResult(true);
            Taking.TrySetResult(true);
            Node.Dispose();
            _service.Dispose();
        }
    }

    [Fact]
    public async Task A_Later_Frame_Of_A_Pdo_Does_Not_Overtake_An_Earlier_One_Held_In_The_Send_Path()
    {
        using var rig = await Rig.StartAsync();
        rig.HoldTheNextPdoFrame();
        await rig.ChangeAsync(0x2000, 1);
        await rig.HeldAsync();

        await rig.ChangeAsync(0x2000, 2);
        await rig.SettleAsync();
        rig.Taken.Should().BeEmpty("the frame with the older value has not left, so the one with the newer value waits");

        await rig.ReleaseAsync();
        rig.Taken.Should().Equal("191 01000000", "191 02000000");
    }

    [Fact]
    public async Task Frames_Of_Different_Pdos_Leave_In_The_Order_They_Were_Decided()
    {
        using var rig = await Rig.StartAsync();
        rig.HoldTheNextPdoFrame();
        await rig.ChangeAsync(0x2001, 0xAA);
        await rig.HeldAsync();

        await rig.ChangeAsync(0x2000, 0xBB);
        await rig.ChangeAsync(0x2001, 0xCC);
        await rig.SettleAsync();
        rig.Taken.Should().BeEmpty();

        await rig.ReleaseAsync();
        rig.Taken.Should().Equal("291 AA000000", "191 BB000000", "291 CC000000");
    }

    [Fact]
    public async Task Mpdos_For_The_Same_Object_Leave_In_The_Order_They_Were_Requested()
    {
        using var rig = await Rig.StartAsync();
        rig.HoldTheNextPdoFrame();
        await rig.Node.SendDestinationMpdoAsync(3, 0x10, 0x2004, 0, new byte[] { 1 });
        await rig.HeldAsync();

        await rig.Node.SendDestinationMpdoAsync(3, 0x10, 0x2004, 0, new byte[] { 2 });
        await rig.Node.SendDestinationMpdoAsync(3, 0x10, 0x2004, 0, new byte[] { 3 });
        await rig.ChangeAsync(0x2000, 4);
        await rig.SettleAsync();
        rig.Taken.Should().BeEmpty();

        await rig.ReleaseAsync();
        rig.Taken.Should().Equal("391 9004200001000000", "391 9004200002000000", "391 9004200003000000", "191 04000000");
    }

    /// <summary>A frame the bus does not take is given up; the ones behind it still leave, in their order.</summary>
    [Fact]
    public async Task A_Frame_The_Bus_Refuses_Does_Not_Hold_The_Ones_Behind_It()
    {
        using var rig = await Rig.StartAsync();
        // The failure is told through the node's event queue, so it is waited for, not read.
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Node.BackgroundExceptionOccurred += (_, e) => failure.TrySetResult(e);
        rig.Refuse = 0xEE;
        rig.HoldTheNextPdoFrame();
        await rig.ChangeAsync(0x2000, 0xEE);
        await rig.HeldAsync();
        await rig.ChangeAsync(0x2000, 5);
        await rig.ChangeAsync(0x2001, 6);

        await rig.ReleaseAsync();

        rig.Taken.Should().Equal("191 05000000", "291 06000000");
        (await failure.Task.WithTimeoutAsync(HangGuard)).Should().BeOfType<CanOpenTransportException>();
    }

    /// <summary>
    /// On a bus that does not confirm by echo, a frame is with the bus when its driver call has
    /// completed. Until then the frame behind it is not handed over: two calls in progress at once
    /// would leave their order to the driver.
    /// </summary>
    [Fact]
    public async Task The_Next_Frame_Is_Handed_Over_Only_When_The_Driver_Has_Taken_The_One_Before()
    {
        using var rig = await Rig.StartAsync();
        rig.Slow = 0x51;
        await rig.ChangeAsync(0x2000, 0x51);
        await rig.ChangeAsync(0x2000, 0x52);
        await rig.ChangeAsync(0x2001, 0x53);
        // The driver call for the first frame is in progress, and the two behind it have their
        // chance to be handed over beside it.
        await rig.FirstTakenAsync();
        await rig.SettleAsync(expected: 1);
        rig.Taken.Should().Equal(new[] { "191 51000000" }, "the driver call for the first frame has not completed");

        rig.Taking.TrySetResult(true);
        await CanOpenTransmitBarrier.DrainAsync(rig.Node);
        rig.Taken.Should().Equal("191 51000000", "191 52000000", "291 53000000");
    }

    /// <summary>Only PDO frames wait for one another: an SDO response is not held behind a PDO.</summary>
    [Fact]
    public async Task A_Held_Pdo_Frame_Does_Not_Hold_An_Sdo_Response()
    {
        using var rig = await Rig.StartAsync();
        var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = rig.Node.BeforeControlFrameSendForTests!;
        rig.Node.BeforeControlFrameSendForTests = id =>
        {
            if (id == CanOpenCobId.SdoTx(Device)) answered.TrySetResult(true);
            return inner(id);
        };
        rig.HoldTheNextPdoFrame();
        await rig.ChangeAsync(0x2000, 7);
        await rig.HeldAsync();

        // An upload of 1000h:00, as a client would request it.
        await rig.Node.PostToActorAsync(() => rig.Node.HandleIncoming(CanOpenCobId.SdoRx(Device), [0x40, 0x00, 0x10, 0x00, 0, 0, 0, 0], isRtr: false));
        await answered.Task.WithTimeoutAsync(HangGuard);
        rig.Taken.Should().BeEmpty("the PDO frame is still held");

        await rig.ReleaseAsync();
        rig.Taken.Should().Equal("191 07000000");
    }

    /// <summary>
    /// A bus that confirms a send by its echo has the frame once the driver call has returned,
    /// and the echo can take as long as the bus does. The next frame is handed over without
    /// waiting for it. Here the echoes are kept back altogether and the confirmation deadline
    /// runs on a clock that never moves, so a frame that waited for the echo of the one before
    /// would never leave.
    /// </summary>
    [Fact]
    public async Task With_Echo_Confirmation_The_Next_Frame_Does_Not_Wait_For_The_Echo_Of_The_One_Before()
    {
        var clock = new ManualTimeSource();
        using var bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("pdo-frame-order"));
        var handed = new List<string>();
        bus.OnTransmitting = frame =>
        {
            if (frame.ID is >= 0x180 and < 0x580)
                lock (handed) handed.Add($"{frame.ID:X3} {Convert.ToHexString(frame.Data.Span)}");
        };
        using var service = new ClockedCanBusService(bus, clock);
        using var node = new CanOpenNode(service, Device, new CanOpenNodeOptions(), ownsService: false, clock);
        node.ObjectDictionary.AddU32(0x2000, 0, 0, OdAccess.ReadWrite, pdoMappable: true);
        node.ConfigureTpdo(1, new PdoMapping().Add(0x2000, 0, 32), cobId: 0x191);
        await CanOpenTransmitBarrier.DrainHeartbeatAsync(node);
        await node.PostToActorAsync(() => node.HandleIncoming(CanOpenCobId.NmtCommand, [(byte)NmtCommand.Start, Device], isRtr: false));
        await CanOpenTransmitBarrier.DrainAsync(node);
        node.State.Should().Be(NmtState.Operational);

        bus.EchoMode = EchoDelivery.Deferred;
        try
        {
            foreach (uint value in new uint[] { 1, 2, 3 })
            {
                node.ObjectDictionary.WriteUnsigned(0x2000, 0, value);
                await node.PostToActorAsync(() => { });
                await node.PostToActorAsync(() => { });
            }

            // A bounded wait for a state: all three are with the driver, none of them confirmed.
            await bus.DeferredEchoes.WaitForEnqueuedAsync(3, HangGuard);
            lock (handed) handed.Should().Equal("191 01000000", "191 02000000", "191 03000000");
            bus.DeferredEchoes.Count.Should().Be(3, "no echo has been delivered, so no send has been confirmed");
        }
        finally
        {
            // The echoes arrive after all, so every send ends confirmed before the node is disposed.
            bus.DeferredEchoes.ReleaseAll();
            await CanOpenTransmitBarrier.DrainAsync(node);
        }
    }
}
