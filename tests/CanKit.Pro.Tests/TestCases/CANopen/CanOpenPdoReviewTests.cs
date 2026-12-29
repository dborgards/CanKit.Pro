using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

public partial class CanOpenPdoEngineTests
{
    [Theory]
    [InlineData(0xFE, false)]
    [InlineData(0xFF, false)]
    [InlineData(0xFE, true)]
    [InlineData(0xFF, true)]
    public async Task Mpdo_Transmission_Type_Writes_Require_Event_Driven_Types(byte mode, bool isTpdo)
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var masterBus = Open(session, 1);
        using var device = CanOpen.OpenNode(bus, Device, MasterConfigurable);
        using var master = CanOpen.OpenNode(masterBus, Master);
        if (isTpdo) device.Pdo().ConfigureMultiplexedTpdo(1, (MpdoAddressMode)mode, Tpdo1);
        else device.Pdo().ConfigureMultiplexedRpdo(1, (MpdoAddressMode)mode, Rpdo1);
        ushort comm = isTpdo ? (ushort)0x1800 : (ushort)0x1400;
        var od = device.ObjectDictionary;
        uint cobId = od.ReadUnsigned(comm, 1);
        foreach (bool disabled in new[] { false, true })
        {
            od.WriteUnsigned(comm, 1, disabled ? cobId | CanOpenCobId.InvalidBit : cobId);
            foreach (byte allowed in new byte[] { 254, 255 })
            {
                od.WriteUnsigned(comm, 2, allowed);
                await DownloadAsync(master, comm, 2, new[] { allowed });
                foreach (byte rejected in new byte[] { 0, 1, 240, 252, 253 })
                {
                    Action localWrite = () => od.WriteUnsigned(comm, 2, rejected);
                    localWrite.Should().Throw<ArgumentException>().WithMessage("*0x06040043*");
                    (await DownloadShouldAbortAsync(master, comm, 2, new[] { rejected })).AbortCode
                        .Should().Be((uint)CanKit.Pro.CANopen.Sdo.SdoAbortCode.GeneralParameterIncompatibility);
                    od.ReadUnsigned(comm, 2).Should().Be(allowed);
                }
            }
        }
    }

    [Fact]
    public void With_Overrides_The_Pdo_Count_And_Preserves_Other_Options()
    {
        var template = new CanOpenNodeOptions
        {
            SdoTimeout = TimeSpan.FromMilliseconds(123),
            EventQueueCapacity = 321,
            EnableChangeOfStateTpdo = false,
            SrdoCount = 2,
        };
        var derived = template.With(pdoCount: 512);
        derived.PdoCount.Should().Be(512);
        template.PdoCount.Should().Be(4);
        derived.SdoTimeout.Should().Be(template.SdoTimeout);
        derived.EventQueueCapacity.Should().Be(321);
        derived.EnableChangeOfStateTpdo.Should().BeFalse();
        derived.SrdoCount.Should().Be(2);
        derived.With(sdoTimeout: TimeSpan.FromMilliseconds(456)).PdoCount.Should().Be(512);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(15)]
    public void Existing_With_Signatures_Keep_Their_Overrides_And_Pdo_Count(int parameterCount)
    {
        var template = new CanOpenNodeOptions { PdoCount = 9, EventQueueCapacity = 321 };
        var oldSignature = typeof(CanOpenNodeOptions).GetMethods()
            .Single(m => m.Name == nameof(CanOpenNodeOptions.With) && m.GetParameters().Length == parameterCount);
        var arguments = new object?[parameterCount];
        arguments[0] = TimeSpan.FromMilliseconds(456);
        if (parameterCount == 15) arguments[13] = 2;
        var derived = (CanOpenNodeOptions)oldSignature.Invoke(template, arguments)!;
        derived.PdoCount.Should().Be(9);
        derived.SdoTimeout.Should().Be(TimeSpan.FromMilliseconds(456));
        derived.EventQueueCapacity.Should().Be(321);
        derived.SrdoCount.Should().Be(parameterCount == 15 ? 2 : 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(513)]
    public void With_Rejects_An_Out_Of_Range_Pdo_Count(int pdoCount)
    {
        Action derive = () => new CanOpenNodeOptions().With(pdoCount: pdoCount);
        derive.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_Unsent_Sync_Does_Not_Consume_Its_Counter(bool cancel)
    {
        using var service = new StarvedReaderBusService();
        using var node = new CanOpenNode(service, Device, new CanOpenNodeOptions(), ownsService: false, new ManualTimeSource());
        node.ObjectDictionary.WriteUnsigned(0x1019, 0, 3);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new System.Collections.Generic.List<byte>();
        service.ConfirmSendAsync = async (frame, ct) =>
        {
            if (frame.ID != CanOpenCobId.Sync) return new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true };
            if (entered.TrySetResult(true))
            {
                await release.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return new CanKit.Pro.RawCan.TxConfirmation { Confirmed = false };
            }
            lock (accepted) accepted.Add(frame.Data.Span[0]);
            return new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true };
        };
        using var cancellation = new CancellationTokenSource();
        try
        {
            var first = node.SendSyncAsync(cancellation.Token);
            await entered.Task.WithTimeoutAsync(ShortTimeout);
            if (cancel) cancellation.Cancel();
            release.TrySetResult(true);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            else await first.WithTimeoutAsync(ShortTimeout);
            await node.SendSyncAsync();
            await node.SendSyncAsync();
            lock (accepted) accepted.Should().Equal(1, 2);
        }
        finally { release.TrySetResult(true); }
    }

    [Fact]
    public async Task A_Stale_Periodic_Sync_Does_Not_Consume_Its_Counter()
    {
        using var service = new StarvedReaderBusService();
        var clock = new ManualTimeSource();
        using var node = new CanOpenNode(service, Device, new CanOpenNodeOptions(), ownsService: false, clock);
        node.ObjectDictionary.WriteUnsigned(0x1019, 0, 3);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BeforeControlFrameSendForTests = id => id == CanOpenCobId.Sync && entered.TrySetResult(true)
            ? release.Task : Task.CompletedTask;
        var accepted = new System.Collections.Generic.List<byte>();
        service.ConfirmSendAsync = (frame, ct) =>
        {
            if (frame.ID == CanOpenCobId.Sync) lock (accepted) accepted.Add(frame.Data.Span[0]);
            return Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
        };
        try
        {
            node.StartSyncProducer(TimeSpan.FromMilliseconds(100));
            Advance(clock, node, TimeSpan.FromMilliseconds(100));
            await entered.Task.WithTimeoutAsync(ShortTimeout);
            Advance(clock, node, TimeSpan.FromMilliseconds(100));
            release.TrySetResult(true);
            await node.SendSyncAsync();
            lock (accepted) accepted.Should().Equal(1);
        }
        finally { release.TrySetResult(true); }
    }

    // #751, the two causes of a missed tick at once: a send path that is blocked and a timer that is
    // handled late. Period 100 ms with a counter up to 3. The SYNC of the tick at 100 ms is held in
    // the send path, the clock then moves in one step, and the path is released. What is asserted
    // is every SYNC the bus accepted, with the time it left at and its counter.
    private sealed class HeldSyncRig : IDisposable
    {
        private readonly StarvedReaderBusService _service = new();
        private readonly ManualTimeSource _clock = new();
        private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Generic.List<(int At, byte Counter)> _accepted = new();
        private int _now;

        internal CanOpenNode Node { get; }

        internal HeldSyncRig()
        {
            Node = new CanOpenNode(_service, Device, new CanOpenNodeOptions(), ownsService: false, _clock);
            Node.ObjectDictionary.WriteUnsigned(0x1019, 0, 3);
            // The first SYNC that reaches the send path waits there. Every later one passes.
            Node.BeforeControlFrameSendForTests = id => id == CanOpenCobId.Sync && _entered.TrySetResult(true)
                ? _release.Task : Task.CompletedTask;
            _service.ConfirmSendAsync = (frame, ct) =>
            {
                if (frame.ID == CanOpenCobId.Sync)
                    lock (_accepted) _accepted.Add((Volatile.Read(ref _now), frame.Data.Span[0]));
                return Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
            };
            Node.StartSyncProducer(TimeSpan.FromMilliseconds(100));
        }

        internal (int At, byte Counter)[] Accepted
        {
            get { lock (_accepted) return _accepted.ToArray(); }
        }

        // One step of the clock. With the send path held the chain cannot be awaited.
        internal async Task AdvanceAsync(int ms, bool held = false)
        {
            Volatile.Write(ref _now, _now + ms);
            Advance(_clock, Node, TimeSpan.FromMilliseconds(ms));
            if (!held) await CanOpenTransmitBarrier.DrainSyncAsync(Node);
        }

        internal Task HeldAsync() => _entered.Task.WithTimeoutAsync(ShortTimeout);

        internal async Task ReleaseAsync()
        {
            _release.TrySetResult(true);
            await CanOpenTransmitBarrier.DrainSyncAsync(Node);
        }

        public void Dispose()
        {
            _release.TrySetResult(true);
            Node.Dispose();
            _service.Dispose();
        }
    }

    [Fact]
    public async Task Ticks_Overdue_Behind_A_Blocked_Send_Are_Not_Sent_When_It_Is_Released()
    {
        using var rig = new HeldSyncRig();
        await rig.AdvanceAsync(100, held: true);
        await rig.HeldAsync();

        // 450 ms: the ticks of 200, 300 and 400 ms are overdue and handled in one go, behind a
        // send path that still holds the SYNC of 100 ms.
        await rig.AdvanceAsync(350, held: true);
        await rig.ReleaseAsync();
        rig.Accepted.Should().BeEmpty("the held SYNC is 350 ms old and the overdue ticks were skipped, so nothing is left to send");

        await rig.AdvanceAsync(49);
        rig.Accepted.Should().BeEmpty("the next place on the grid is 500 ms");
        await rig.AdvanceAsync(1);
        rig.Accepted.Should().Equal((500, (byte)1));
        await rig.AdvanceAsync(100);
        rig.Accepted.Should().Equal((500, (byte)1), (600, (byte)2));
    }

    [Fact]
    public async Task A_Sync_Held_For_Less_Than_A_Period_Leaves_Late_And_The_Cycle_Keeps_Its_Grid()
    {
        using var rig = new HeldSyncRig();
        await rig.AdvanceAsync(100, held: true);
        await rig.HeldAsync();

        await rig.AdvanceAsync(50, held: true);
        await rig.ReleaseAsync();
        rig.Accepted.Should().Equal((150, (byte)1));

        await rig.AdvanceAsync(49);
        rig.Accepted.Should().Equal((150, (byte)1));
        await rig.AdvanceAsync(1);
        rig.Accepted.Should().Equal((150, (byte)1), (200, (byte)2));
    }

    [Theory]
    [InlineData(100)] // released exactly one period late, on the tick of 200 ms
    [InlineData(150)] // the tick of 200 ms handled 50 ms late, behind the blocked send
    [InlineData(199)]
    public async Task A_Sync_Held_For_A_Period_Or_More_Is_Dropped_With_The_Tick_It_Blocked(int held)
    {
        using var rig = new HeldSyncRig();
        await rig.AdvanceAsync(100, held: true);
        await rig.HeldAsync();

        // The tick of 200 ms finds the send path busy and is skipped. The SYNC it was skipped for
        // is a period old when the path opens and is not sent either.
        await rig.AdvanceAsync(held, held: true);
        await rig.ReleaseAsync();
        rig.Accepted.Should().BeEmpty();

        await rig.AdvanceAsync(200 - held);
        rig.Accepted.Should().Equal((300, (byte)1));
        await rig.AdvanceAsync(100);
        rig.Accepted.Should().Equal((300, (byte)1), (400, (byte)2));
    }

    [Fact]
    public async Task A_Late_Sync_Confirmation_Does_Not_Override_A_Counter_Reset()
    {
        using var service = new StarvedReaderBusService();
        using var node = new CanOpenNode(service, Device, new CanOpenNodeOptions(), ownsService: false, new ManualTimeSource());
        node.ObjectDictionary.WriteUnsigned(0x1019, 0, 3);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new System.Collections.Generic.List<byte>();
        service.ConfirmSendAsync = async (frame, ct) =>
        {
            if (frame.ID == CanOpenCobId.Sync)
            {
                if (entered.TrySetResult(true)) await release.Task.ConfigureAwait(false);
                lock (accepted) accepted.Add(frame.Data.Span[0]);
            }
            return new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true };
        };
        try
        {
            var first = node.SendSyncAsync();
            await entered.Task.WithTimeoutAsync(ShortTimeout);
            node.ObjectDictionary.WriteUnsigned(0x1019, 0, 8);
            Settle(node);
            node.ObjectDictionary.WriteUnsigned(0x1019, 0, 3);
            Settle(node);
            release.TrySetResult(true);
            await first.WithTimeoutAsync(ShortTimeout);
            await node.SendSyncAsync();
            lock (accepted) accepted.Should().Equal(1, 1);
        }
        finally { release.TrySetResult(true); }
    }

    [Fact]
    public async Task Starting_The_Sync_Producer_And_Resuming_Its_Period_Reset_The_Counter()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        var clock = new ManualTimeSource();
        using var node = OpenClocked(bus, Device, clock);
        node.ObjectDictionary.WriteUnsigned(0x1019, 0, 3);
        await node.SendSyncAsync();
        await node.SendSyncAsync();
        node.StartSyncProducer(TimeSpan.FromMilliseconds(100));
        Advance(clock, node, TimeSpan.FromMilliseconds(100));
        await wire.WaitForCountAsync(CanOpenCobId.Sync, 3);
        wire.Payloads(CanOpenCobId.Sync)[2].Should().Equal(1);
        node.StopSyncProducer();
        Settle(node);
        await node.SendSyncAsync();
        await wire.WaitForCountAsync(CanOpenCobId.Sync, 4);
        wire.Payloads(CanOpenCobId.Sync)[3].Should().Equal(2);
        node.StartSyncProducer(TimeSpan.FromMilliseconds(100));
        Advance(clock, node, TimeSpan.FromMilliseconds(100));
        await wire.WaitForCountAsync(CanOpenCobId.Sync, 5);
        wire.Payloads(CanOpenCobId.Sync)[4].Should().Equal(1);
        node.ObjectDictionary.WriteUnsigned(0x1006, 0, 0);
        Settle(node);
        await node.SendSyncAsync();
        node.ObjectDictionary.WriteUnsigned(0x1006, 0, 100000);
        Advance(clock, node, TimeSpan.FromMilliseconds(100));
        await wire.WaitForCountAsync(CanOpenCobId.Sync, 7);
        wire.Payloads(CanOpenCobId.Sync)[6].Should().Equal(1);
    }

    // FR-CO-052: start gates the initial sequence only; periods continue across overflow.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Sync_Start_Continues_Every_Nth_Sync_After_The_First_Match(byte type)
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        node.ObjectDictionary.AddU8(0x2000, 0, 42);
        node.ObjectDictionary.WriteUnsigned(0x1019, 0, 8);
        node.ConfigureTpdo(1, new PdoMapping().Add(0x2000, 0, 8), TpdoTransmission.Synchronous);
        SetSyncStart(node, 5, type);
        await StartAsync(wire, node);
        int sent = 0;
        for (int sequence = 0; sequence < 15; sequence++)
        {
            await Inject(node, CanOpenCobId.Sync, (byte)((sequence + 4) % 8 + 1));
            if ((sequence + 1) % type == 0) await wire.WaitForCountAsync(Tpdo1, ++sent);
        }
        wire.Count(Tpdo1).Should().Be(15 / type);
    }

    [Fact]
    public async Task Scanner_Change_Is_Visible_Before_The_Actor_Rebuild()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        var od = node.ObjectDictionary;
        od.AddU8(0x2000, 0, 1);
        od.AddU8(0x2001, 0, 2);
        od.AddU8(0x1FA0, 0, 1);
        od.AddU32(0x1FA0, 1, 0x01200000);
        node.Pdo().ConfigureMultiplexedTpdo(1, MpdoAddressMode.Source, Tpdo1);
        await StartAsync(wire, node);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = ((CanOpenNode)node).PostToActorAsync(() =>
        {
            entered.SetResult(true);
            release.Wait(ShortTimeout);
        });
        try
        {
            await entered.Task.WithTimeoutAsync(ShortTimeout);
            od.WriteUnsigned(0x1FA0, 1, 0x01200100);
            od.WriteUnsigned(0x2001, 0, 99);
        }
        finally { release.Set(); }
        await blocked;
        await wire.WaitForCountAsync(Tpdo1, 1);
        wire.Payloads(Tpdo1)[0].Should().Equal(Device, 1, 0x20, 0, 99, 0, 0, 0);
    }

    [Fact]
    public async Task Mpdo_Emergencies_Are_Latched_And_Rearmed_By_Recovery()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        node.ObjectDictionary.AddU8(0x2000, 0, 0);
        node.Pdo().ConfigureMultiplexedRpdo(1, MpdoAddressMode.Destination, Rpdo1);
        await StartAsync(wire, node);
        uint emcy = CanOpenCobId.Emcy(Device);
        for (int i = 0; i < 10; i++) await Inject(node, Rpdo1, 0x80);
        await wire.WaitForCountAsync(emcy, 1);
        // An eight-byte frame ends the length error (0000h, #379) before it names the missing target.
        for (int i = 0; i < 10; i++) await Inject(node, Rpdo1, 0x80, 0xFF, 0x2F, 0, 0, 0, 0, 0);
        await wire.WaitForCountAsync(emcy, 3);
        await Inject(node, Rpdo1, 0x80, 0, 0x20, 0, 42, 0, 0, 0);
        node.ObjectDictionary.ReadUnsigned(0x2000, 0).Should().Be(42);
        await wire.WaitForCountAsync(emcy, 4);
        await Inject(node, Rpdo1, 0x80);
        await wire.WaitForCountAsync(emcy, 5);
        await Inject(node, Rpdo1, 0x80, 0xFF, 0x2F, 0, 0, 0, 0, 0);
        await wire.WaitForCountAsync(emcy, 7);
        wire.Payloads(emcy).Select(p => p[1] << 8 | p[0]).Should().Equal(0x8210, 0, 0x8230, 0, 0x8210, 0, 0x8230);
    }

    // #358 (P-5): the DAM target passed the target check, and then the write itself is refused —
    // here by a write validator, in practice by a re-declaration in between. That is a target
    // that is not available (8230h), not an exception out of the frame handler; nothing is
    // actuated, and the next frame the target takes lands as usual.
    [Fact]
    public async Task Mpdo_Target_That_Refuses_The_Write_Raises_8230h_Instead_Of_Throwing()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        var od = node.ObjectDictionary;
        od.AddU8(0x2000, 0, 0);
        node.Pdo().ConfigureMultiplexedRpdo(1, MpdoAddressMode.Destination, Rpdo1);
        var background = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        node.BackgroundExceptionOccurred += (_, ex) => background.Enqueue(ex);
        var received = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        var landed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.RpdoReceived += (_, e) =>
        {
            if (e.CobId != Rpdo1) return;
            received.Enqueue(e.Payload);
            if (e.Payload[4] == 43) landed.TrySetResult(true);
        };
        await StartAsync(wire, node);

        var inner = od.WriteValidator!;
        bool refuse = true;
        od.WriteValidator = (index, subindex, value, writer) => refuse && index == 0x2000
            ? OdWriteDecision.Reject(CanKit.Pro.CANopen.Sdo.SdoAbortCode.General)
            : inner(index, subindex, value, writer);
        uint emcy = CanOpenCobId.Emcy(Device);
        wire.Transmit(Rpdo1, new byte[] { 0x80, 0x00, 0x20, 0x00, 42, 0, 0, 0 });
        await wire.WaitForCountAsync(emcy, 1);
        wire.Payloads(emcy)[0].Take(2).Should().Equal(0x30, 0x82);
        od.ReadUnsigned(0x2000, 0).Should().Be(0u, "the refused write did not land");

        refuse = false;
        wire.Transmit(Rpdo1, new byte[] { 0x80, 0x00, 0x20, 0x00, 43, 0, 0, 0 });
        await landed.Task.WithTimeoutAsync(ShortTimeout);
        od.ReadUnsigned(0x2000, 0).Should().Be(43u);
        background.Should().BeEmpty("a refused MPDO target is reported as 8230h, not thrown");
        received.Should().ContainSingle("only the frame that landed is reported as received");
    }

    // #358 (P-3) — an application trigger is an event (CiA 301 Table 72). A cyclic TPDO
    // (01h-F0h) is sent by the SYNC and an RTR-only one (FCh/FDh) by an RTR, so a trigger sends
    // neither. The witness is an event-driven TPDO2 triggered afterwards on the same actor and
    // sent through the same bus: once its frame is on the wire, a frame the first trigger had
    // sent would be there before it.
    [Theory]
    [InlineData(0x01)]
    [InlineData(0x05)]
    [InlineData(0xF0)]
    [InlineData(0xFC)]
    [InlineData(0xFD)]
    public async Task Trigger_Sends_Nothing_For_A_Cyclic_Or_Rtr_Only_Tpdo(int type)
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        var od = node.ObjectDictionary;
        od.AddU8(0x2000, 0, 0x5A);
        node.ConfigureTpdo(1, new PdoMapping().Add(0x2000, 0, 8), TpdoTransmission.Synchronous);
        node.ConfigureTpdo(2, new PdoMapping().Add(0x2000, 0, 8));
        uint cobId = od.ReadUnsigned(0x1800, 1);
        od.WriteUnsigned(0x1800, 1, cobId | CanOpenCobId.InvalidBit);
        od.WriteUnsigned(0x1800, 2, (uint)type);
        od.WriteUnsigned(0x1800, 1, cobId);
        await StartAsync(wire, node);

        await node.TriggerTpdoAsync(1);
        await node.TriggerTpdoAsync(2);
        await wire.WaitForCountAsync(Tpdo2, 1);
        wire.Count(Tpdo1).Should().Be(0, "transmission type {0:X2}h does not react to an application trigger", type);
    }

    [Fact]
    public async Task Sync_Length_Emergency_Is_Latched_Until_A_Valid_Sync()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        await StartAsync(wire, node);
        for (int i = 0; i < 10; i++) await Inject(node, CanOpenCobId.Sync, 1);
        await wire.WaitForCountAsync(CanOpenCobId.Emcy(Device), 1);
        await Inject(node, CanOpenCobId.Sync);
        await Inject(node, CanOpenCobId.Sync, 1);
        // The valid SYNC ends the error with 0000h (#379); the bad one after it is a new error.
        await wire.WaitForCountAsync(CanOpenCobId.Emcy(Device), 3);
        wire.Payloads(CanOpenCobId.Emcy(Device)).Select(p => p[1] << 8 | p[0]).Should().Equal(0x8240, 0, 0x8240);
    }

    [Fact]
    public async Task Stalled_Sync_Confirmation_Does_Not_Accumulate_Periodic_Ticks()
    {
        using var service = new StarvedReaderBusService();
        var clock = new ManualTimeSource();
        using var node = new CanOpenNode(service, Device, new CanOpenNodeOptions(), ownsService: false, clock);
        node.ObjectDictionary.WriteUnsigned(0x1019, 0, 8);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ConfirmSendAsync = (frame, _) =>
        {
            if (frame.ID == CanOpenCobId.Sync && frame.Data.Span[0] == 1 && entered.TrySetResult(true))
                release.Wait(ShortTimeout);
            return Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
        };
        try
        {
            node.StartSyncProducer(TimeSpan.FromMilliseconds(10));
            Advance(clock, node, TimeSpan.FromMilliseconds(10));
            await entered.Task.WithTimeoutAsync(ShortTimeout);
            for (int i = 0; i < 20; i++) Advance(clock, node, TimeSpan.FromMilliseconds(10));
            release.Set();
            await node.SendSyncAsync(); // completion barrier behind any erroneously queued ticks
            lock (service.Sent) service.Sent.Where(p => p.Length == 1 && p[0] != 0).Select(p => p[0]).Should().Equal(1, 2);
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(0, 0x81)]
    [InlineData(0x50, 42)]
    [InlineData(0x110, 42)]
    [InlineData(0x610, 42)]
    [InlineData(0x780, 42)]
    public async Task Extended_Pdo_Ids_Do_Not_Inherit_Base_Frame_Restrictions(uint id, byte value)
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        node.ObjectDictionary.AddU8(0x2000, 0, value);
        uint cobId = CanOpenCobId.ExtendedFrameBit | id;
        node.ConfigureTpdo(1, new PdoMapping().Add(0x2000, 0, 8), cobId: cobId);
        await StartAsync(wire, node);
        await node.TriggerTpdoAsync(1);
        await wire.WaitForCountAsync(cobId, 1);
        wire.Payloads(cobId)[0].Should().Equal(value);
    }

    [Fact]
    public async Task Dispatcher_Changes_Are_Applied_Without_Reconfiguring_The_Rpdo()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        var od = node.ObjectDictionary;
        od.AddU8(0x2100, 1, 0);
        od.AddU8(0x2100, 2, 0);
        od.AddU8(0x1FD0, 0, 1);
        od.AddRaw(0x1FD0, 1, OdDataType.Unsigned64, new byte[] { 2, 1, 0, 0x22, 1, 0, 0x21, 1 });
        node.Pdo().ConfigureMultiplexedRpdo(1, MpdoAddressMode.Source, Rpdo1);
        await StartAsync(wire, node);
        await Inject(node, Rpdo1, 2, 0, 0x22, 1, 42, 0, 0, 0);
        od.WriteRaw(0x1FD0, 1, new byte[] { 2, 1, 0, 0x22, 2, 0, 0x21, 1 });
        await Inject(node, Rpdo1, 2, 0, 0x22, 1, 99, 0, 0, 0);
        od.ReadUnsigned(0x2100, 1).Should().Be(42);
        od.ReadUnsigned(0x2100, 2).Should().Be(99);
    }

    [Fact]
    public async Task Fd_Heartbeat_Still_Reaches_The_Consumer_While_Fd_Pdo_Is_Ignored()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device);
        node.ObjectDictionary.AddU8(0x2000, 0, 0);
        node.ConfigureRpdo(1, new PdoMapping().Add(0x2000, 0, 8));
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.HeartbeatReceived += (_, e) => { if (e.ProducerNodeId == 2) received.TrySetResult(true); };
        await StartAsync(wire, node);
        await ((CanOpenNode)node).PostToActorAsync(() =>
        {
            var method = typeof(CanOpenNode).GetMethod("HandleIncomingFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
            method.Invoke(node, new object[] { Rpdo1, new byte[] { 42 }, false, true });
            method.Invoke(node, new object[] { CanOpenCobId.Heartbeat(2), new byte[] { 5 }, false, true });
        });
        await received.Task.WithTimeoutAsync(ShortTimeout);
        node.ObjectDictionary.ReadUnsigned(0x2000, 0).Should().Be(0);
    }

    [Theory]
    [InlineData(254, false)]
    [InlineData(255, false)]
    [InlineData(254, true)]
    [InlineData(255, true)]
    public async Task Device_Description_Loads_Mpdo_Modes(byte mode, bool dcf)
    {
        var description = CanOpenDeviceDescription.Load(PdoFixture(dcf ? "device.dcf" : "device.eds"));
        if (dcf)
        {
            description.Objects.Objects[0x1600].SubObjects[0].ParameterValue = mode.ToString();
            description.Objects.Objects[0x1A00].SubObjects[0].ParameterValue = mode.ToString();
            description.Objects.Objects[0x1800].SubObjects[5].ParameterValue = "0";
        }
        else
        {
            description.Objects.Objects[0x1600].SubObjects[0].DefaultValue = mode.ToString();
            description.Objects.Objects[0x1A00].SubObjects[0].DefaultValue = mode.ToString();
            description.Objects.Objects[0x1800].SubObjects[5].DefaultValue = "0";
        }
        var session = NewSession();
        using var bus = Open(session, 0);
        using var node = CanOpen.OpenNode(bus, Device, description);
        node.ObjectDictionary.ReadUnsigned(0x1600, 0).Should().Be(mode);
        node.ObjectDictionary.ReadUnsigned(0x1A00, 0).Should().Be(mode);
        (node.ObjectDictionary.ReadUnsigned(0x1800, 1) & CanOpenCobId.InvalidBit).Should().Be(0);
        (node.ObjectDictionary.ReadUnsigned(0x1400, 1) & CanOpenCobId.InvalidBit).Should().Be(0);
        node.DeviceDescription!.Findings.Should().NotContain(f => f.Outcome == DeviceDescriptionOutcome.PdoDisabled);
    }
    [Theory]
    [InlineData(OdDataType.Integer24, 3, "-2")]
    [InlineData(OdDataType.Integer40, 5, "-2")]
    [InlineData(OdDataType.Integer48, 6, "-2")]
    [InlineData(OdDataType.Integer56, 7, "-2")]
    [InlineData(OdDataType.Unsigned24, 3, "0x123456")]
    [InlineData(OdDataType.Unsigned40, 5, "0x123456789A")]
    [InlineData(OdDataType.Unsigned48, 6, "0x123456789ABC")]
    [InlineData(OdDataType.Unsigned56, 7, "0x123456789ABCDE")]
    public async Task Native_Integer_Widths_Load_From_Eds_And_Transmit(OdDataType type, int width, string value)
    {
        var description = CanOpenDeviceDescription.Load(PdoFixture("device.eds"));
        var entry = description.Objects.Objects[0x2000];
        entry.DataType = (ushort)type;
        entry.DefaultValue = value;
        description.Objects.Objects[0x1A00].SubObjects[1].DefaultValue = (0x20000000u | (uint)(width * 8)).ToString();
        description.Objects.Objects[0x1800].SubObjects[5].DefaultValue = "0";
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        using var node = CanOpen.OpenNode(bus, Device, description);
        byte[] expected = type < OdDataType.Unsigned24
            ? Enumerable.Range(0, width).Select(i => i == 0 ? (byte)0xFE : (byte)0xFF).ToArray()
            : Enumerable.Range(0, width).Select(i => (byte)(Convert.ToUInt64(value.Substring(2), 16) >> (8 * i))).ToArray();
        node.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(expected);
        await StartAsync(wire, node);
        await node.TriggerTpdoAsync(1);
        await wire.WaitForCountAsync(Tpdo1, 1);
        wire.Payloads(Tpdo1)[0].Should().Equal(expected);
    }

    [Fact]
    public async Task Source_Mpdo_Explicit_Send_And_Inhibit_Queue_Keep_Latest_Value_Per_Object()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var wire = new Wire(session, 2);
        var clock = new ManualTimeSource();
        using var node = OpenClocked(bus, Device, clock);
        var od = node.ObjectDictionary;
        od.AddU8(0x2000, 0, 1);
        od.AddU8(0x2001, 0, 2);
        node.Pdo().ConfigureMultiplexedTpdo(1, MpdoAddressMode.Source, Tpdo1);
        od.WriteUnsigned(0x1800, 1, od.ReadUnsigned(0x1800, 1) | CanOpenCobId.InvalidBit);
        od.WriteUnsigned(0x1800, 3, 1000); // 100 ms
        od.WriteUnsigned(0x1800, 1, Tpdo1 | CanOpenCobId.NoRtrBit);
        await node.Pdo().SendSourceMpdoAsync(1, 0x2000, 0); // inactive in Pre-operational
        await StartAsync(wire, node);
        await node.Pdo().SendSourceMpdoAsync(1, 0x2000, 0);
        await wire.WaitForCountAsync(Tpdo1, 1);
        await node.Pdo().SendSourceMpdoAsync(1, 0x2000, 0);
        await node.Pdo().SendSourceMpdoAsync(1, 0x2001, 0);
        od.WriteUnsigned(0x2000, 0, 99);
        await node.Pdo().SendSourceMpdoAsync(1, 0x2000, 0);
        Advance(clock, node, TimeSpan.FromMilliseconds(100));
        await wire.WaitForCountAsync(Tpdo1, 2);
        wire.Payloads(Tpdo1)[1].Should().Equal(Device, 0, 0x20, 0, 99, 0, 0, 0);
        Advance(clock, node, TimeSpan.FromMilliseconds(100));
        await wire.WaitForCountAsync(Tpdo1, 3);
        wire.Payloads(Tpdo1)[2].Should().Equal(Device, 1, 0x20, 0, 2, 0, 0, 0);
        await Assert.ThrowsAsync<ArgumentException>(() => node.Pdo().SendSourceMpdoAsync(1, 0x2FFF, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Pdo().SendSourceMpdoAsync(2, 0x2000, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => node.Pdo().SendSourceMpdoAsync(0, 0x2000, 0));
        Action mode = () => node.Pdo().ConfigureMultiplexedTpdo(1, (MpdoAddressMode)1, Tpdo1);
        mode.Should().Throw<ArgumentOutOfRangeException>();
        Action number = () => node.Pdo().ConfigureMultiplexedRpdo(5, MpdoAddressMode.Source, Rpdo1);
        number.Should().Throw<ArgumentOutOfRangeException>();
        Action address = () => node.Pdo().SendDestinationMpdoAsync(1, 128, 0x2000, 0, new byte[] { 1 });
        address.Should().Throw<ArgumentOutOfRangeException>();
        Action size = () => node.Pdo().SendDestinationMpdoAsync(1, 1, 0x2000, 0, new byte[5]);
        size.Should().Throw<ArgumentOutOfRangeException>();
        Action noNode = () => CanOpenPdoExtensions.Pdo(null!);
        noNode.Should().Throw<ArgumentNullException>();
        Action option = () => CanOpen.OpenNode(bus, 2, new CanOpenNodeOptions { PdoCount = 513 });
        option.Should().Throw<ArgumentOutOfRangeException>();
    }

}
