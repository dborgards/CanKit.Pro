using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.TestCases.CANopen.Lss;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopenFd;

// FR-COFD-001, FR-COFD-002. What the registers of the replay contract do not reach: how a device
// is opened and disposed, and what it does when the bus or a handler fails. No test here waits
// for time: the device is asked to settle, or runs on a clock the test moves.
public class CanOpenFdNodeTests
{
    private const byte Id = 0x0A;

    // A hang guard. It asserts nothing about time.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TxConfirmation Confirmed = new() { Confirmed = true },
        TimedOut = new() { Confirmed = false, FailureReason = TxConfirmFailureReason.Timeout };

    // A bus that records what it is handed and confirms it.
    private static LssTestService Bus(List<(uint Id, byte[] Data)> sent)
    {
        var service = new LssTestService();
        service.Send = frame =>
        {
            lock (sent) sent.Add(((uint)frame.ID, frame.Data.ToArray()));
            return Task.FromResult(Confirmed);
        };
        return service;
    }

    private static CanFrameEvent Received(CanFrameType kind, uint id, FrameFlags flags, params byte[] data) =>
        new(new CanFrameView(kind, (int)id, data, flags), false, TimeSpan.Zero, 1);

    // ---- Opening ----

    [Fact]
    public async Task A_Device_Opens_With_The_Defaults_And_Comes_Up()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);

        node.NodeId.Should().Be(Id);
        node.NetworkId.Should().Be(0);
        node.Options.BitRateSwitch.Should().BeFalse();
        node.Options.BootUpRetryInterval.Should().Be(TimeSpan.FromSeconds(1));

        node.Start();
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.PreOperational);
        sent.Should().ContainSingle();
        sent[0].Id.Should().Be(0x70Au);
        sent[0].Data.Should().Equal(0x00);
    }

    [Fact]
    public async Task A_Device_That_Is_Not_Switched_On_Sends_Nothing_And_Carries_Out_Nothing()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);
        var states = new List<NmtState>();
        node.NmtStateChanged += (_, state) => states.Add(state);

        await service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x01, Id));
        await node.SettleForTestsAsync();
        var request = () => node.SendNmtCommandAsync(NmtCommand.Start);
        await request.Should().ThrowAsync<InvalidOperationException>();
        await node.SettleForTestsAsync();

        node.State.Should().Be(NmtState.Initializing);
        sent.Should().BeEmpty();
        states.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Device_Is_Switched_On_Once()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        var node = new CanOpenFdNode(service, Id);
        var states = new List<NmtState>();
        node.NmtStateChanged += (_, state) => states.Add(state);

        node.Start();
        var again = () => node.Start();
        again.Should().Throw<InvalidOperationException>();
        await node.SettleForTestsAsync();

        sent.Should().ContainSingle("the second call has switched nothing on");
        // The handler was in place before the device came up, so it has heard the first change.
        states.Should().Equal(NmtState.PreOperational);

        node.Dispose();
        again.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void A_Disposed_Device_Is_Not_Switched_On()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        var node = new CanOpenFdNode(service, Id);
        node.Dispose();

        var start = () => node.Start();
        start.Should().Throw<ObjectDisposedException>();
        sent.Should().BeEmpty();
    }

    [Fact]
    public void The_Network_Id_Is_The_One_Of_The_Options()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { NetworkId = 0x7F });
        node.NetworkId.Should().Be(0x7F);
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public void A_Node_Id_Outside_01h_To_7Fh_Is_Refused_Before_Anything_Is_Opened(byte nodeId)
    {
        using var service = new LssTestService();
        var open = () => new CanOpenFdNode(service, nodeId);
        open.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("nodeId");
        service.Subscription.Filter.Should().BeNull("no subscription was asked for");
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x7F)]
    public void The_Ends_Of_The_Node_Id_Range_Are_Taken(byte nodeId)
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, nodeId);
        node.NodeId.Should().Be(nodeId);
    }

    [Theory]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public void A_Network_Id_Above_7Fh_Is_Refused(byte networkId)
    {
        using var service = new LssTestService();
        var open = () => new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { NetworkId = networkId });
        open.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("NetworkId");
        service.Subscription.Filter.Should().BeNull();
    }

    public static TheoryData<TimeSpan> IntervalsOutOfRange() =>
        [TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromMilliseconds(int.MaxValue) + TimeSpan.FromTicks(1), TimeSpan.MaxValue];

    [Theory]
    [MemberData(nameof(IntervalsOutOfRange))]
    public void A_Retry_Interval_That_Is_Not_Positive_Or_Longer_Than_A_Timer_Measures_Is_Refused(TimeSpan interval)
    {
        using var service = new LssTestService();
        var open = () => new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { BootUpRetryInterval = interval });
        open.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("BootUpRetryInterval");
    }

    public static TheoryData<TimeSpan> IntervalsInRange() => [TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(int.MaxValue)];

    [Theory]
    [MemberData(nameof(IntervalsInRange))]
    public void The_Ends_Of_The_Retry_Interval_Range_Are_Taken(TimeSpan interval)
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { BootUpRetryInterval = interval });
        node.Options.BootUpRetryInterval.Should().Be(interval);
    }

    [Fact]
    public void Without_A_Service_Or_Options_Nothing_Opens()
    {
        var withoutService = () => new CanOpenFdNode(null!, Id);
        withoutService.Should().Throw<ArgumentNullException>().WithParameterName("service");

        using var service = new LssTestService();
        var withoutOptions = () => new CanOpenFdNode(service, Id, null!, ownsService: false, actor: null);
        withoutOptions.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }

    [Fact]
    public void A_Bus_That_Refuses_The_Subscription_Refuses_The_Device()
    {
        var refusal = new InvalidOperationException("no subscription");
        using var service = new RefusingService(refusal);
        var open = () => new CanOpenFdNode(service, Id);
        open.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(refusal);
        service.Sends.Should().Be(0);
    }

    // ---- The frames the device asks the bus for ----

    [Theory]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.None, true)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Brs, true)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Esi, true)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Ext, false)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Error, false)]
    [InlineData(CanFrameType.Can20, 0x000u, FrameFlags.None, false)]
    [InlineData(CanFrameType.Can20, 0x000u, FrameFlags.Rtr, false)]
    [InlineData(CanFrameType.CanFd, 0x001u, FrameFlags.None, false)]
    [InlineData(CanFrameType.CanFd, 0x70Au, FrameFlags.None, false)]
    [InlineData(CanFrameType.CanFd, 0x7FFu, FrameFlags.None, false)]
    public void The_Device_Subscribes_To_Can_Fd_Frames_In_Base_Format_On_The_Can_Ids_It_Serves(
        CanFrameType kind, uint id, FrameFlags flags, bool taken)
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        service.Subscription.Filter!(Received(kind, id, flags, 0x01, Id)).Should().Be(taken);
    }

    // ---- Disposal ----

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void The_Service_Is_Disposed_With_The_Device_Only_When_It_Was_Handed_Over(bool leaveOpen, int disposals)
    {
        var service = Bus([]);
        var node = new CanOpenFdNode(service, Id, null, leaveOpen);
        node.Dispose();
        node.Dispose();
        service.Disposals.Should().Be(disposals);
        service.Subscription.Disposed.Should().BeTrue();
    }

    // On an actor of its own, which goes with the device, and on one that outlives it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Disposed_Device_Requests_Nothing_And_Reports_Nothing(bool ownActor)
    {
        using var clock = new VirtualClock();
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, ownActor ? null : clock.NewActor());
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        node.Start();
        await node.SettleForTestsAsync();
        sent.Clear();

        await node.DisposeAsync();

        var request = () => node.SendNmtCommandAsync(NmtCommand.Start);
        (await request.Should().ThrowAsync<ObjectDisposedException>()).Which.ObjectName.Should().Be(nameof(CanOpenFdNode));
        await clock.SettleAsync();
        sent.Should().BeEmpty();
        // The reader ended by the disposal, which is no failure.
        reported.Should().BeEmpty();
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Device_Disposed_While_It_Waits_To_Ask_Again_Does_Not_Ask()
    {
        using var clock = new VirtualClock();
        int sends = 0;
        using var service = new LssTestService();
        service.Send = _ =>
        {
            Interlocked.Increment(ref sends);
            return Task.FromResult(TimedOut);
        };
        var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        node.Start();
        await node.SettleForTestsAsync();
        Volatile.Read(ref sends).Should().Be(1);

        node.Dispose();
        await clock.AdvanceAsync(TimeSpan.FromSeconds(5));

        Volatile.Read(ref sends).Should().Be(1);
        node.State.Should().Be(NmtState.Initializing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Boot_Up_Message_Confirmed_After_The_Disposal_Changes_Nothing(bool ownActor)
    {
        using var clock = new VirtualClock();
        var confirmation = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new LssTestService();
        service.Send = _ =>
        {
            handed.TrySetResult(true);
            return confirmation.Task;
        };
        var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, ownActor ? null : clock.NewActor());
        var states = new List<NmtState>();
        var reported = new List<Exception>();
        node.NmtStateChanged += (_, state) => { lock (states) states.Add(state); };
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        node.Start();
        await handed.Task.WaitAsync(Guard);

        node.Dispose();
        confirmation.SetResult(Confirmed);
        await clock.SettleAsync();
        // The boot-up path has ended when its count is back: on an actor of its own, which the
        // disposal took, as on one that is still there.
        var deadline = DateTime.UtcNow + Guard;
        while (node.PendingForTests != 0)
        {
            (DateTime.UtcNow < deadline).Should().BeTrue("the boot-up path ends");
            await Task.Yield();
        }
        await clock.SettleAsync();

        node.State.Should().Be(NmtState.Initializing);
        states.Should().BeEmpty();
        reported.Should().BeEmpty();
    }

    // ---- Failures of the bus ----

    [Fact]
    public async Task A_Bus_That_Throws_For_The_Boot_Up_Message_Is_Reported_And_Asked_Again()
    {
        using var clock = new VirtualClock();
        var failure = new InvalidOperationException("driver");
        var sent = new List<(uint Id, byte[] Data)>();
        bool broken = true;
        using var service = new LssTestService();
        service.Send = frame =>
        {
            if (Volatile.Read(ref broken)) throw failure;
            lock (sent) sent.Add(((uint)frame.ID, frame.Data.ToArray()));
            return Task.FromResult(Confirmed);
        };
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        node.Start();
        await node.SettleForTestsAsync();

        reported.Should().ContainSingle().Which.Should().BeSameAs(failure);
        node.State.Should().Be(NmtState.Initializing);

        Volatile.Write(ref broken, false);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await node.SettleForTestsAsync();

        node.State.Should().Be(NmtState.PreOperational);
        sent.Should().ContainSingle().Which.Id.Should().Be(0x70Au);
        reported.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Subscription_That_Fails_Is_Reported()
    {
        var failure = new InvalidOperationException("subscription");
        using var service = Bus([]);
        var node = new CanOpenFdNode(service, Id);
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, error) => reported.TrySetResult(error);
        node.Start();
        await node.SettleForTestsAsync();

        // The next read fails. The frame is only what makes the reader read.
        service.Subscription.ReadFailure = failure;
        _ = service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x01, Id));

        (await reported.Task.WaitAsync(Guard)).Should().BeSameAs(failure);
        node.State.Should().Be(NmtState.PreOperational);
        // Disposing a device whose reader has ended does not fail.
        node.Dispose();
    }

    [Fact]
    public async Task A_Service_Disposed_Under_The_Device_Ends_Its_Reception_Without_A_Report()
    {
        var service = Bus([]);
        var node = new CanOpenFdNode(service, Id);
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        node.Start();
        await node.SettleForTestsAsync();

        // Whoever owns the service has disposed it: the subscription is over, which is no failure.
        service.Dispose();
        await node.ReaderForTests.WaitAsync(Guard);

        reported.Should().BeEmpty();
        node.State.Should().Be(NmtState.PreOperational);
        node.Dispose();
    }

    [Fact]
    public async Task A_Request_The_Bus_Does_Not_Confirm_Names_The_Request_And_The_Reason()
    {
        bool confirm = true;
        using var service = new LssTestService();
        service.Send = _ => Task.FromResult(Volatile.Read(ref confirm) ? Confirmed : TimedOut);
        using var node = new CanOpenFdNode(service, Id);
        node.Start();
        await node.SettleForTestsAsync();
        Volatile.Write(ref confirm, false);

        var request = () => node.SendNmtCommandAsync(NmtCommand.ResetNode);
        (await request.Should().ThrowAsync<CanOpenTransportException>()).Which.Message.Should().Contain("0x81").And.Contain("Timeout");
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Bus_That_Throws_For_A_Request_Throws_To_The_Application()
    {
        var failure = new InvalidOperationException("driver");
        bool broken = false;
        using var service = new LssTestService();
        service.Send = _ => Volatile.Read(ref broken) ? throw failure : Task.FromResult(Confirmed);
        using var node = new CanOpenFdNode(service, Id);
        node.Start();
        await node.SettleForTestsAsync();
        Volatile.Write(ref broken, true);

        var request = () => node.SendNmtCommandAsync(NmtCommand.Start);
        (await request.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);

        // The device is as it was and takes the next request.
        Volatile.Write(ref broken, false);
        await node.SendNmtCommandAsync(NmtCommand.Start);
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.Operational);
    }

    [Fact]
    public async Task A_Request_Cancelled_Before_It_Is_Made_Sends_Nothing()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);
        node.Start();
        await node.SettleForTestsAsync();
        sent.Clear();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var request = () => node.SendNmtCommandAsync(NmtCommand.Start, 0, cancelled.Token);
        await request.Should().ThrowAsync<OperationCanceledException>();

        await node.SettleForTestsAsync();
        sent.Should().BeEmpty();
        node.State.Should().Be(NmtState.PreOperational);
    }

    // ---- Handlers that throw ----

    [Fact]
    public async Task A_Handler_Of_A_State_Change_That_Throws_Is_Reported_And_Keeps_Nothing_From_The_Others()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        node.Start();
        await node.SettleForTestsAsync();
        var failure = new InvalidOperationException("handler");
        var heard = new List<NmtState>();
        var reported = new List<Exception>();
        node.NmtStateChanged += (_, _) => throw failure;
        node.NmtStateChanged += (_, state) => heard.Add(state);
        node.BackgroundExceptionOccurred += (_, _) => throw new InvalidOperationException("listener");
        node.BackgroundExceptionOccurred += (_, error) => reported.Add(error);

        await node.SendNmtCommandAsync(NmtCommand.Start);
        await node.SendNmtCommandAsync(NmtCommand.ResetNode);
        await node.SettleForTestsAsync();

        heard.Should().Equal(NmtState.Operational, NmtState.Initializing, NmtState.PreOperational);
        reported.Should().HaveCount(3).And.OnlyContain(error => ReferenceEquals(error, failure));
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_State_Change_Without_A_Handler_And_A_Failure_Without_A_Listener_Are_Nothing()
    {
        int sends = 0;
        using var service = new LssTestService();
        // The first boot-up message throws, with nobody listening; the second is confirmed.
        service.Send = _ => Interlocked.Increment(ref sends) == 1 ? throw new InvalidOperationException("driver") : Task.FromResult(Confirmed);
        using var clock = new VirtualClock();
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        node.Start();
        await node.SettleForTestsAsync();
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await node.SettleForTestsAsync();

        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Failure_Of_The_Actor_Is_Reported_By_The_Device()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, actor);
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => reported.Add(error);
        var failure = new InvalidOperationException("work");

        actor.Post(() => throw failure);
        node.Start();
        await node.SettleForTestsAsync();
        reported.Should().ContainSingle().Which.Should().BeSameAs(failure);

        // Not after the disposal: the device has let go of an actor it does not own.
        node.Dispose();
        actor.Post(() => throw failure);
        await clock.SettleAsync();
        reported.Should().ContainSingle();
    }

    // A bus that hands out no subscription.
    private sealed class RefusingService(Exception refusal) : ICanBusService
    {
        public int Sends { get; private set; }
        public ICanBus Bus => throw new NotSupportedException();
        public int SubscriptionCount => 0;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add { }
            remove { }
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false) =>
            throw refusal;

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false) => throw refusal;

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions() => Array.Empty<FilterOverlap>();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Sends++;
            return Task.FromResult(Confirmed);
        }

        public void Dispose()
        {
        }
    }
}
