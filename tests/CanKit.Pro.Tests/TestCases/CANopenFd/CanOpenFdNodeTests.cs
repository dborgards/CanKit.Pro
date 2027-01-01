using System;
using System.Collections.Generic;
using System.Linq;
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

    // Confirmed as a bus without echoes does it, by accepting the frame; and not confirmed.
    private static readonly TxConfirmation Confirmed = new() { Confirmed = true, IsApproximated = true },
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

        _ = node.StartAsync();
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
    public async Task A_Device_Is_Switched_On_Once_And_The_Task_Ends_When_It_Is_Pre_Operational()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);
        var states = new List<NmtState>();
        node.NmtStateChanged += (_, state) => states.Add(state);

        await node.StartAsync().WaitAsync(Guard);

        node.State.Should().Be(NmtState.PreOperational);
        // Both services are there at once: no waiting for an event in between.
        await node.SendNmtCommandAsync(NmtCommand.Start);
        await node.ApplyNmtCommandAsync(NmtCommand.Start);
        node.State.Should().Be(NmtState.Operational);

        var again = () => node.StartAsync();
        await again.Should().ThrowAsync<InvalidOperationException>();
        await node.SettleForTestsAsync();
        sent.Should().HaveCount(2, "the second call has switched nothing on");
        // The handler was in place before the device came up, so it has heard the first change.
        states.Should().Equal(NmtState.PreOperational, NmtState.Operational);

        node.Dispose();
        await again.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task The_Task_Of_Switching_On_Goes_On_Until_The_Boot_Up_Message_Was_Confirmed()
    {
        using var clock = new VirtualClock();
        bool confirms = false;
        using var service = new LssTestService();
        service.Send = _ => Task.FromResult(Volatile.Read(ref confirms) ? Confirmed : TimedOut);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());

        var up = node.StartAsync();
        await node.SettleForTestsAsync();
        await clock.AdvanceAsync(TimeSpan.FromSeconds(3));
        await node.SettleForTestsAsync();
        up.IsCompleted.Should().BeFalse("no boot-up message was confirmed");

        Volatile.Write(ref confirms, true);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await up.WaitAsync(Guard);
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task Cancelling_Ends_The_Waiting_And_Not_The_Device()
    {
        using var clock = new VirtualClock();
        bool confirms = false;
        using var service = new LssTestService();
        service.Send = _ => Task.FromResult(Volatile.Read(ref confirms) ? Confirmed : TimedOut);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        using var cancellation = new CancellationTokenSource();

        var up = node.StartAsync(cancellation.Token);
        await node.SettleForTestsAsync();
        up.IsCompleted.Should().BeFalse();
        cancellation.Cancel();
        var waited = () => up.WaitAsync(Guard);
        (await waited.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(cancellation.Token);
        up.IsCanceled.Should().BeTrue();

        // The device goes on coming up.
        Volatile.Write(ref confirms, true);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.PreOperational);
        // And the waiting that was cancelled stays cancelled, whatever the device does later.
        node.Dispose();
        up.IsCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task A_Waiting_That_Was_Cancelled_Stays_Cancelled_When_The_Device_Is_Disposed_Before_It_Is_Up()
    {
        using var service = new LssTestService();
        service.Send = _ => Task.FromResult(TimedOut);
        using var node = new CanOpenFdNode(service, Id);
        using var cancellation = new CancellationTokenSource();

        var up = node.StartAsync(cancellation.Token);
        await node.SettleForTestsAsync();
        cancellation.Cancel();
        node.Dispose();

        var waited = () => up.WaitAsync(Guard);
        await waited.Should().ThrowAsync<OperationCanceledException>();
        up.IsCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task A_Token_That_Can_Be_Cancelled_And_Is_Not_Lets_The_Task_End_With_The_Device()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        using var cancellation = new CancellationTokenSource();

        await node.StartAsync(cancellation.Token).WaitAsync(Guard);

        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Token_That_Is_Cancelled_Already_Switches_Nothing_On()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var start = () => node.StartAsync(cancellation.Token);
        await start.Should().ThrowAsync<OperationCanceledException>();
        await node.SettleForTestsAsync();
        sent.Should().BeEmpty();
        node.State.Should().Be(NmtState.Initializing);

        // And it has not used up the one time the device is switched on.
        await node.StartAsync().WaitAsync(Guard);
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Device_Disposed_Before_It_Is_Up_Ends_The_Task_Of_Switching_On()
    {
        using var clock = new VirtualClock();
        using var service = new LssTestService();
        service.Send = _ => Task.FromResult(TimedOut);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());

        var up = node.StartAsync();
        await node.SettleForTestsAsync();
        node.Dispose();

        var waited = () => up.WaitAsync(Guard);
        (await waited.Should().ThrowAsync<ObjectDisposedException>()).Which.ObjectName.Should().Be(nameof(CanOpenFdNode));
    }

    [Fact]
    public async Task A_Disposed_Device_Is_Not_Switched_On()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);
        node.Dispose();

        var start = () => node.StartAsync();
        await start.Should().ThrowAsync<ObjectDisposedException>();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Bus_That_Refuses_The_Subscription_Refuses_The_Device_And_Keeps_Its_Service(bool leaveOpen)
    {
        var refusal = new InvalidOperationException("no subscription");
        using var service = new RefusingService(refusal);
        var open = () => new CanOpenFdNode(service, Id, null, leaveOpen);
        open.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(refusal);
        service.Sends.Should().Be(0);
        // A device that was not opened has taken nothing over, whatever it was told about the service.
        service.Disposals.Should().Be(0);
    }

    // ---- The frames the device asks the bus for ----

    [Fact]
    public void The_Device_Asks_For_The_Echoes_Too()
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id);
        // Several devices may share one service; what one sends reaches the others as an echo.
        service.IncludeEcho.Should().BeTrue();
    }

    [Theory]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.None, true)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Brs, true)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Esi, true)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Ext, false)]
    [InlineData(CanFrameType.CanFd, 0x000u, FrameFlags.Error, false)]
    [InlineData(CanFrameType.Can20, 0x000u, FrameFlags.None, false)]
    [InlineData(CanFrameType.Can20, 0x000u, FrameFlags.Rtr, false)]
    [InlineData(CanFrameType.CanFd, 0x001u, FrameFlags.None, false)]
    [InlineData(CanFrameType.CanFd, 0x6FFu, FrameFlags.None, false)]
    [InlineData(CanFrameType.CanFd, 0x700u, FrameFlags.None, false)]
    [InlineData(CanFrameType.CanFd, 0x701u, FrameFlags.None, true)]
    [InlineData(CanFrameType.CanFd, 0x70Au, FrameFlags.None, true)]
    [InlineData(CanFrameType.CanFd, 0x70Bu, FrameFlags.Brs, true)]
    [InlineData(CanFrameType.CanFd, 0x77Fu, FrameFlags.None, true)]
    [InlineData(CanFrameType.CanFd, 0x780u, FrameFlags.None, false)]
    [InlineData(CanFrameType.CanFd, 0x70Bu, FrameFlags.Ext, false)]
    [InlineData(CanFrameType.CanFd, 0x70Bu, FrameFlags.Error, false)]
    [InlineData(CanFrameType.Can20, 0x70Bu, FrameFlags.None, false)]
    [InlineData(CanFrameType.Can20, 0x70Bu, FrameFlags.Rtr, false)]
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
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, null, leaveOpen);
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
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, ownActor ? null : clock.NewActor());
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        _ = node.StartAsync();
        await node.SettleForTestsAsync();
        sent.Clear();

        await node.DisposeAsync();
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
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        _ = node.StartAsync();
        await node.SettleForTestsAsync();
        Volatile.Read(ref sends).Should().Be(1);

        node.Dispose();
        await clock.AdvanceAsync(TimeSpan.FromSeconds(5));

        Volatile.Read(ref sends).Should().Be(1);
        node.State.Should().Be(NmtState.Initializing);
    }

    // Confirmed, failed or cancelled by the bus: nothing of it reaches anyone any more.
    [Theory]
    [InlineData(false, "confirmed")]
    [InlineData(true, "confirmed")]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    [InlineData(false, "cancelled")]
    [InlineData(true, "cancelled")]
    public async Task A_Boot_Up_Message_That_Ends_After_The_Disposal_Changes_And_Reports_Nothing(bool ownActor, string ending)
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
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, ownActor ? null : clock.NewActor());
        var states = new List<NmtState>();
        var reported = new List<Exception>();
        node.NmtStateChanged += (_, state) => { lock (states) states.Add(state); };
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        _ = node.StartAsync();
        await handed.Task.WaitAsync(Guard);

        node.Dispose();
        if (ending == "failed") confirmation.SetException(new InvalidOperationException("driver"));
        else if (ending == "cancelled") confirmation.SetCanceled();
        else confirmation.SetResult(Confirmed);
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

    [Fact]
    public async Task A_Boot_Up_Message_That_Is_With_The_Bus_Is_Cancelled_With_The_Device()
    {
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new RecordingService { Answer = answer.Task };
        using var node = new CanOpenFdNode(service, Id);
        _ = node.StartAsync();
        await node.SettleForTestsAsync(static () => 1);
        service.Token.CanBeCanceled.Should().BeTrue();
        service.Token.IsCancellationRequested.Should().BeFalse();

        node.Dispose();

        // A bus service ends an outstanding send when it is asked to.
        service.Token.IsCancellationRequested.Should().BeTrue();
        answer.SetCanceled();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Service_The_Device_Owns_Reports_Its_Failures_Through_The_Device(bool owned)
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id, null, leaveOpen: !owned);
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => reported.Add(error);
        var failure = new InvalidOperationException("receive loop");

        service.Fail(failure);

        // A shared service reports to whoever holds it, and not through every device on it.
        if (owned) reported.Should().ContainSingle().Which.Should().BeSameAs(failure);
        else reported.Should().BeEmpty();
        service.Listeners.Should().Be(owned ? 1 : 0);

        node.Dispose();
        service.Listeners.Should().Be(0);
    }

    // ---- What was on its way to the actor when the device was disposed ----

    // An actor that does nothing until the test lets it: what is posted meanwhile queues behind.
    private static ManualResetEventSlim Block(Actor.ProtocolActor actor)
    {
        var gate = new ManualResetEventSlim();
        using var blocked = new ManualResetEventSlim();
        actor.Post(() =>
        {
            blocked.Set();
            gate.Wait(Guard).Should().BeTrue("the test lets the actor go on");
        });
        blocked.Wait(Guard).Should().BeTrue("the actor has taken the blocking work");
        return gate;
    }

    [Fact]
    public async Task A_Request_That_Was_On_Its_Way_To_The_Bus_When_The_Device_Was_Disposed_Is_Not_Sent()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, actor);
        await node.StartAsync().WaitAsync(Guard);
        sent.Clear();

        using var gate = Block(actor);
        var request = node.SendNmtCommandAsync(NmtCommand.Start);
        node.Dispose();
        gate.Set();

        var ended = () => request.WaitAsync(Guard);
        await ended.Should().ThrowAsync<ObjectDisposedException>();
        await clock.SettleAsync();
        sent.Should().BeEmpty();
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Request_That_Was_Received_When_The_Device_Was_Disposed_Is_Not_Carried_Out()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, actor);
        var states = new List<NmtState>();
        await node.StartAsync().WaitAsync(Guard);
        node.NmtStateChanged += (_, state) => { lock (states) states.Add(state); };

        using var gate = Block(actor);
        // Taken by the reader and handed to the actor, which is held up: it queues there.
        await service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x01, Id)).WaitAsync(Guard);
        node.Dispose();
        gate.Set();
        await clock.SettleAsync();

        node.State.Should().Be(NmtState.PreOperational);
        lock (states) states.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Listener_That_Disposes_The_Device_When_Its_Reader_Fails_Does_Not_Wait_For_The_Reader()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        // Without an end: a disposal that waited for the reader from inside the reader would
        // never return, and the guard below would say so. No margin of time is involved.
        node.ReaderShutdownTimeout = Timeout.InfiniteTimeSpan;
        var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, _) =>
        {
            node.Dispose();
            disposed.TrySetResult(true);
        };
        await node.StartAsync().WaitAsync(Guard);

        service.Subscription.ReadFailure = new InvalidOperationException("subscription");
        _ = service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x01, Id));

        await disposed.Task.WaitAsync(Guard);
        await node.ReaderForTests.WaitAsync(Guard);
    }

    // The reader is held inside a read and is let go by the disposal itself, at the point where it
    // begins to wait for the reader; then it is held a second time, until the test lets it go. So
    // when the second hold is reached, the disposal is past that point and has nothing left to
    // wait for but the reader.
    //
    // What the test asserts about time is one thing only, and it cannot fail for a disposal that
    // waits: such a disposal does not end while the reader is held, however long the host takes.
    // The interval bounds how long a disposal that does not wait is given to show itself; on a
    // host that stalls for longer, that defect would go unnoticed here, and nothing would fail.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Disposal_From_Anywhere_Else_Waits_For_The_Reader(bool asynchronous)
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id) { ReaderShutdownTimeout = Timeout.InfiniteTimeSpan };
        await node.StartAsync().WaitAsync(Guard);
        using var first = new ManualResetEventSlim();
        using var joining = new ManualResetEventSlim();
        using var second = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int reads = 0;
        service.Subscription.BeforeRead = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                first.Set();
                joining.Wait(Guard).Should().BeTrue("the disposal lets the reader go on");
            }
            else
            {
                second.Set();
                release.Wait(Guard).Should().BeTrue("the test lets the reader go on");
            }
        };
        _ = service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x80, Id));
        first.Wait(Guard).Should().BeTrue("the reader has begun to read");
        node.BeforeReaderJoinForTests = joining.Set;

        var disposal = asynchronous ? node.DisposeAsync().AsTask() : Task.Run(node.Dispose);
        // A second asynchronous disposal, made while the first is under way, is told the same:
        // it ends when the first has, not before. Under the same interval, for the same reason.
        Task again = Task.CompletedTask;
        try
        {
            second.Wait(Guard).Should().BeTrue("the disposal has begun to wait and let the reader on");
            again = node.DisposeAsync().AsTask();
            var delay = Task.Delay(TimeSpan.FromMilliseconds(100));
            (await Task.WhenAny(disposal, again, delay)).Should().BeSameAs(delay, "the reader has not ended");
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(disposal, again).WaitAsync(Guard);
        node.ReaderForTests.IsCompleted.Should().BeTrue("the disposal returns when the reader has ended");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Disposal_That_Fails_On_The_Way_Still_Releases_What_The_Device_Owns(bool asynchronous)
    {
        var failure = new InvalidOperationException("subscription");
        using var service = new RecordingService { SubscriptionDisposing = () => throw failure };
        using var node = new CanOpenFdNode(service, Id, null, leaveOpen: false);
        await node.StartAsync().WaitAsync(Guard);

        var disposal = asynchronous ? () => node.DisposeAsync().AsTask() : new Func<Task>(() => Task.Run(node.Dispose));
        (await disposal.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);

        // The failure is the caller's to see, and the device is disposed all the same: its
        // service is released and its listener gone, and a disposal that follows has nothing to
        // wait for.
        service.Disposals.Should().Be(1);
        service.Listeners.Should().Be(0);
        await node.DisposeAsync().AsTask().WaitAsync(Guard);
        await node.ReaderForTests.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_Cancellation_Callback_That_Throws_Does_Not_Keep_The_Subscription_Open()
    {
        using var service = new RecordingService { Answer = new TaskCompletionSource<TxConfirmation>().Task };
        bool subscriptionDisposed = false;
        service.SubscriptionDisposing = () => subscriptionDisposed = true;
        using var node = new CanOpenFdNode(service, Id);
        _ = node.StartAsync();
        await node.SettleForTestsAsync(static () => 1);
        // The token the device gave the bus for its boot-up message: what is registered on it runs
        // when the device cancels it, and this one throws.
        var failure = new InvalidOperationException("callback");
        using var registration = service.Token.Register(() => throw failure);

        var disposal = () => node.Dispose();
        disposal.Should().Throw<AggregateException>().Which.InnerExceptions.Should().ContainSingle().Which.Should().BeSameAs(failure);

        subscriptionDisposed.Should().BeTrue();
        await node.DisposeAsync().AsTask().WaitAsync(Guard);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Asynchronous_Disposal_Called_Back_From_Inside_The_Disposal_Is_Done_When_It_Returns(bool asynchronous)
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id);
        await node.StartAsync().WaitAsync(Guard);
        bool? done = null;
        // Something the disposal calls back disposes the device once more, and may wait for it.
        service.SubscriptionDisposing = () => done = node.DisposeAsync().IsCompleted;

        if (asynchronous) await node.DisposeAsync().AsTask().WaitAsync(Guard);
        else node.Dispose();

        done.Should().BeTrue();
    }

    [Fact]
    public async Task A_Disposal_From_Another_Thread_Waits_While_The_First_Is_Calling_Out()
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id);
        await node.StartAsync().WaitAsync(Guard);
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.SubscriptionDisposing = () =>
        {
            inside.Set();
            release.Wait(Guard).Should().BeTrue("the test lets the disposal go on");
        };

        var first = Task.Run(node.Dispose);
        Task second = Task.CompletedTask;
        try
        {
            inside.Wait(Guard).Should().BeTrue("the disposal is calling out");
            // From another thread this is no call from inside the disposal, whatever the disposal
            // is doing at the moment: it waits like any other.
            second = node.DisposeAsync().AsTask();
            second.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(first, second).WaitAsync(Guard);
    }

    [Fact]
    public async Task A_Disposal_Of_Another_Device_In_Between_Leaves_The_Outer_One_Recognised()
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id);
        using var otherService = new RecordingService();
        using var other = new CanOpenFdNode(otherService, 0x21);
        await node.StartAsync().WaitAsync(Guard);
        await other.StartAsync().WaitAsync(Guard);
        bool? during = null, after = null;
        // The callback disposes a second device, whose disposal begins and ends inside this one.
        // A call to the first from inside the second's disposal, and one after it, are both
        // still calls from inside the first's own disposal.
        otherService.SubscriptionDisposing = () => during = node.DisposeAsync().IsCompleted;
        service.SubscriptionDisposing = () =>
        {
            other.Dispose();
            after = node.DisposeAsync().IsCompleted;
        };

        node.Dispose();

        during.Should().BeTrue();
        after.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Asynchronous_Disposal_Called_Back_By_A_Service_The_Device_Owns_Is_Done_When_It_Returns(bool asynchronous)
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id, null, leaveOpen: false);
        await node.StartAsync().WaitAsync(Guard);
        bool? done = null;
        // The service is released at the end of the disposal, and what it calls back is as much
        // inside the disposal as what the subscription does.
        service.Disposing = () => done = node.DisposeAsync().IsCompleted;

        if (asynchronous) await node.DisposeAsync().AsTask().WaitAsync(Guard);
        else node.Dispose();

        done.Should().BeTrue();
    }

    // From inside a callback of the device an asynchronous disposal is done when it returns: the
    // caller holds a thread the disposal has to get past, and may wait for the task it is given.
    [Fact]
    public async Task An_Asynchronous_Disposal_From_A_Listener_Of_The_Readers_Failure_Is_Done_When_It_Returns()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id) { ReaderShutdownTimeout = Timeout.InfiniteTimeSpan };
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, _) => done.TrySetResult(node.DisposeAsync().IsCompleted);
        await node.StartAsync().WaitAsync(Guard);

        service.Subscription.ReadFailure = new InvalidOperationException("subscription");
        _ = service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x01, Id));

        (await done.Task.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task An_Asynchronous_Disposal_From_A_Handler_On_The_Actor_Is_Done_When_It_Returns()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id) { ReaderShutdownTimeout = TimeSpan.FromMilliseconds(1) };
        await node.StartAsync().WaitAsync(Guard);
        // The reader is held, so a disposal that went the asynchronous way would still be waiting
        // for it when it returns.
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.Subscription.BeforeRead = () =>
        {
            reading.Set();
            release.Wait(Guard).Should().BeTrue("the test lets the reader go on");
        };
        _ = service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x80, Id));
        reading.Wait(Guard).Should().BeTrue("the reader has begun to read");
        bool? done = null;
        node.NmtStateChanged += (_, _) => done = node.DisposeAsync().IsCompleted;

        try
        {
            await node.ApplyNmtCommandAsync(NmtCommand.Start).WaitAsync(Guard);
            done.Should().BeTrue();
        }
        finally
        {
            release.Set();
        }
        await node.ReaderForTests.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_Disposal_That_Has_Waited_Long_Enough_Returns_Without_The_Reader()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id) { ReaderShutdownTimeout = TimeSpan.FromMilliseconds(1) };
        await node.StartAsync().WaitAsync(Guard);
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.Subscription.BeforeRead = () =>
        {
            reading.Set();
            release.Wait(Guard).Should().BeTrue("the test lets the reader go on");
        };
        _ = service.Subscription.Enqueue(Received(CanFrameType.CanFd, 0x000, FrameFlags.None, 0x80, Id));
        reading.Wait(Guard).Should().BeTrue("the reader has begun to read");

        try
        {
            // The reader is held for as long as the test says, so the wait can only run out.
            await node.DisposeAsync().AsTask().WaitAsync(Guard);
            node.ReaderForTests.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.Set();
        }
        // What is left of the device is cleaned up when the reader ends after all.
        await node.ReaderForTests.WaitAsync(Guard);
    }

    // ---- A request that follows the boot-up message ----

    // The boot-up message is with the bus until the test confirms it, with the instant the bus
    // service says it was handed over. Frames carry the instant the service took them.
    [Theory]
    [InlineData(100, 100, true)]
    [InlineData(100, 101, true)]
    [InlineData(100, 99, false)]
    [InlineData(100, 0, false)]
    [InlineData(0, 100, false)]
    [InlineData(0, 0, false)]
    public async Task A_Request_Is_Carried_Out_When_The_Bus_Took_It_No_Earlier_Than_The_Boot_Up_Message(
        long handedOver, long arrival, bool carriedOut)
    {
        var confirmation = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new LssTestService();
        service.Send = _ =>
        {
            handed.TrySetResult(true);
            return confirmation.Task;
        };
        using var node = new CanOpenFdNode(service, Id);
        var up = node.StartAsync();
        await handed.Task.WaitAsync(Guard);

        await service.Subscription.Enqueue(new CanFrameEvent(
            new CanFrameView(CanFrameType.CanFd, 0x000, new byte[] { 0x01, Id }, FrameFlags.None), false, TimeSpan.Zero, arrival)).WaitAsync(Guard);
        await node.SettleForTestsAsync(static () => 1);
        node.State.Should().Be(NmtState.Initializing);

        confirmation.SetResult(new TxConfirmation { Confirmed = true, HostHandoffTimestamp = handedOver, HostTransmitTimestamp = handedOver });
        await up.WaitAsync(Guard);
        await node.SettleForTestsAsync();

        node.State.Should().Be(carriedOut ? NmtState.Operational : NmtState.PreOperational);
    }

    // The reader is held while the boot-up message is confirmed, so the frame it holds is handled
    // when the device is in pre-operational already. What counts is when the bus service took it.
    [Theory]
    [InlineData(100, 99, false)]
    [InlineData(100, 100, true)]
    [InlineData(100, 150, true)]
    [InlineData(100, 0, true)]
    [InlineData(0, 50, true)]
    public async Task A_Request_From_Before_The_Boot_Up_Message_Is_Not_Carried_Out_However_Late_It_Is_Handled(
        long handedOver, long arrival, bool carriedOut)
    {
        var confirmation = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new LssTestService();
        service.Send = _ => confirmation.Task;
        using var node = new CanOpenFdNode(service, Id);
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.Subscription.BeforeRead = () =>
        {
            reading.Set();
            release.Wait(Guard).Should().BeTrue("the test lets the reader go on");
        };
        var delivered = service.Subscription.Enqueue(new CanFrameEvent(
            new CanFrameView(CanFrameType.CanFd, 0x000, new byte[] { 0x01, Id }, FrameFlags.None), false, TimeSpan.Zero, arrival));
        reading.Wait(Guard).Should().BeTrue("the reader holds the frame");

        var up = node.StartAsync();
        confirmation.SetResult(new TxConfirmation { Confirmed = true, IsApproximated = true, HostHandoffTimestamp = handedOver, HostTransmitTimestamp = handedOver });
        await up.WaitAsync(Guard);
        node.State.Should().Be(NmtState.PreOperational);

        release.Set();
        await delivered.WaitAsync(Guard);
        await node.SettleForTestsAsync();

        node.State.Should().Be(carriedOut ? NmtState.Operational : NmtState.PreOperational);
    }

    // ---- A task of switching on that nobody waits for ----

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void StartAndDisposeWithoutWaiting(bool withToken)
    {
        using var source = new CancellationTokenSource();
        using var service = new LssTestService();
        service.Send = _ => Task.FromResult(TimedOut);
        using var node = new CanOpenFdNode(service, Id);
        _ = withToken ? node.StartAsync(source.Token) : node.StartAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Device_Disposed_Before_It_Is_Up_Leaves_No_Unobserved_Failure_Behind(bool withToken)
    {
        var unobserved = new List<Exception>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            // Only what this package leaves behind: other tests run beside this one.
            var ours = e.Exception.Flatten().InnerExceptions.OfType<ObjectDisposedException>()
                .Where(disposed => disposed.ObjectName == nameof(CanOpenFdNode));
            lock (unobserved) unobserved.AddRange(ours);
        }

        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            for (int i = 0; i < 20; i++) StartAndDisposeWithoutWaiting(withToken);
            // An unobserved failure is reported when its task is finalized, so finalization is
            // forced: the one thing this test cannot do without.
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Collect;
        }

        lock (unobserved) unobserved.Should().BeEmpty();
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
        _ = node.StartAsync();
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
    public async Task A_Boot_Up_Message_The_Bus_Cancels_Is_Reported_And_Asked_Again()
    {
        using var clock = new VirtualClock();
        bool cancels = true;
        using var service = new LssTestService();
        service.Send = _ => Volatile.Read(ref cancels)
            ? Task.FromCanceled<TxConfirmation>(new CancellationToken(canceled: true))
            : Task.FromResult(Confirmed);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        _ = node.StartAsync();
        await node.SettleForTestsAsync();

        // A bus service that is disposed under the device cancels the send, for instance.
        reported.Should().ContainSingle().Which.Should().BeOfType<TaskCanceledException>();
        node.State.Should().Be(NmtState.Initializing);

        Volatile.Write(ref cancels, false);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.PreOperational);
        reported.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Subscription_That_Fails_Is_Reported()
    {
        var failure = new InvalidOperationException("subscription");
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, error) => reported.TrySetResult(error);
        _ = node.StartAsync();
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
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        _ = node.StartAsync();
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
        _ = node.StartAsync();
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
        _ = node.StartAsync();
        await node.SettleForTestsAsync();
        Volatile.Write(ref broken, true);

        var request = () => node.SendNmtCommandAsync(NmtCommand.Start);
        (await request.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);

        // The device is as it was and takes the next request.
        Volatile.Write(ref broken, false);
        await node.SendNmtCommandAsync(NmtCommand.Start);
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Request_Cancelled_Before_It_Is_Made_Sends_Nothing()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        using var service = Bus(sent);
        using var node = new CanOpenFdNode(service, Id);
        _ = node.StartAsync();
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

    // ---- The local service, and a request that is with the bus at the disposal ----

    [Fact]
    public async Task The_Local_Service_Is_Not_There_For_A_Disposed_Device_Or_A_Cancelled_Token()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        await node.StartAsync().WaitAsync(Guard);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var withToken = () => node.ApplyNmtCommandAsync(NmtCommand.Start, cancelled.Token);
        await withToken.Should().ThrowAsync<OperationCanceledException>();
        await node.SettleForTestsAsync();
        node.State.Should().Be(NmtState.PreOperational);

        node.Dispose();
        var disposed = () => node.ApplyNmtCommandAsync(NmtCommand.Start);
        (await disposed.Should().ThrowAsync<ObjectDisposedException>()).Which.ObjectName.Should().Be(nameof(CanOpenFdNode));
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Local_Command_That_Was_On_Its_Way_When_The_Device_Was_Disposed_Is_Not_Carried_Out()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, actor);
        await node.StartAsync().WaitAsync(Guard);

        using var gate = Block(actor);
        var command = node.ApplyNmtCommandAsync(NmtCommand.Start);
        node.Dispose();
        gate.Set();

        var ended = () => command.WaitAsync(Guard);
        await ended.Should().ThrowAsync<ObjectDisposedException>();
        node.State.Should().Be(NmtState.PreOperational);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Request_That_Is_With_The_Bus_Ends_With_The_Device_Or_With_Its_Callers_Token(bool byTheCaller)
    {
        using var service = new RecordingService();
        using var node = new CanOpenFdNode(service, Id);
        await node.StartAsync().WaitAsync(Guard);
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Answer = answer.Task;
        using var callers = new CancellationTokenSource();

        var request = node.SendNmtCommandAsync(NmtCommand.Start, 0x0B, callers.Token);
        await node.SettleForTestsAsync(static () => 1);
        service.Token.IsCancellationRequested.Should().BeFalse();

        if (byTheCaller) callers.Cancel();
        else node.Dispose();

        // The bus service is asked to end the send, and does.
        service.Token.IsCancellationRequested.Should().BeTrue();
        answer.SetCanceled();
        var ended = () => request.WaitAsync(Guard);
        if (byTheCaller) await ended.Should().ThrowAsync<OperationCanceledException>();
        else (await ended.Should().ThrowAsync<ObjectDisposedException>()).Which.ObjectName.Should().Be(nameof(CanOpenFdNode));
    }

    [Fact]
    public async Task A_Listener_That_Disposes_The_Device_Ends_The_Report_For_The_Listeners_Behind_It()
    {
        using var clock = new VirtualClock();
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        await node.StartAsync().WaitAsync(Guard);
        int behind = 0;
        node.NmtStateChanged += (_, _) => throw new InvalidOperationException("handler");
        node.BackgroundExceptionOccurred += (_, _) => node.Dispose();
        node.BackgroundExceptionOccurred += (_, _) => Interlocked.Increment(ref behind);

        await node.ApplyNmtCommandAsync(NmtCommand.Start);
        await clock.SettleAsync();

        // Nothing is raised for a disposed device, not even the rest of a report under way.
        Volatile.Read(ref behind).Should().Be(0);
    }

    [Fact]
    public async Task A_Handler_That_Disposes_The_Device_Ends_The_Notification_For_The_Handlers_Behind_It()
    {
        using var clock = new VirtualClock();
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        await node.StartAsync().WaitAsync(Guard);
        int behind = 0;
        node.NmtStateChanged += (_, _) => node.Dispose();
        node.NmtStateChanged += (_, _) => Interlocked.Increment(ref behind);

        // The command is carried out and the first handler disposes the device while it is told.
        await node.ApplyNmtCommandAsync(NmtCommand.Start);
        await clock.SettleAsync();

        node.State.Should().Be(NmtState.Operational);
        Volatile.Read(ref behind).Should().Be(0);
    }

    [Fact]
    public async Task A_Request_That_Waits_For_Its_Turn_When_The_Device_Is_Disposed_Is_Not_Sent()
    {
        using var clock = new VirtualClock();
        var bus = new HeldBus();
        using var service = bus.Service;
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        await node.StartAsync().WaitAsync(Guard);

        var first = node.SendNmtCommandAsync(NmtCommand.Start, 0x0B);
        var waiting = node.SendNmtCommandAsync(NmtCommand.Stop, 0x0B);
        await bus.NextAsync();
        node.Dispose();
        await node.ReaderForTests.WaitAsync(Guard);

        // The first ends with the device. The second never had its turn.
        bus.Answer(confirmation => confirmation.TrySetCanceled());
        var firstEnded = () => first.WaitAsync(Guard);
        (await firstEnded.Should().ThrowAsync<ObjectDisposedException>()).Which.ObjectName.Should().Be(nameof(CanOpenFdNode));
        var waitingEnded = () => waiting.WaitAsync(Guard);
        (await waitingEnded.Should().ThrowAsync<ObjectDisposedException>()).Which.ObjectName.Should().Be(nameof(CanOpenFdNode));
        bus.Sent().Should().Equal("010B");
    }

    // ---- Requests that overlap ----

    // A bus that confirms the boot-up message at once and every NMT request when the test says so.
    private sealed class HeldBus
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource<TxConfirmation>> _open = new();
        private TaskCompletionSource<bool> _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal LssTestService Service { get; } = new();
        internal List<string> Requests { get; } = new();

        internal HeldBus() => Service.Send = frame =>
        {
            if (frame.ID != 0x000) return Task.FromResult(Confirmed);
            var data = frame.Data.ToArray();
            lock (_gate)
            {
                Requests.Add($"{data[0]:X2}{data[1]:X2}");
                var confirmation = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
                _open.Add(confirmation);
                _arrived.TrySetResult(true);
                return confirmation.Task;
            }
        };

        // Waits until a request is with the bus that it has not answered yet.
        internal async Task NextAsync()
        {
            Task arrived;
            lock (_gate) arrived = _open.Count != 0 ? Task.CompletedTask : _arrived.Task;
            await arrived.WaitAsync(Guard);
        }

        internal void Answer(Func<TaskCompletionSource<TxConfirmation>, bool> how)
        {
            TaskCompletionSource<TxConfirmation> oldest;
            lock (_gate)
            {
                oldest = _open[0];
                _open.RemoveAt(0);
                if (_open.Count == 0) _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            how(oldest).Should().BeTrue();
        }

        internal string[] Sent()
        {
            lock (_gate) return Requests.ToArray();
        }
    }

    [Fact]
    public async Task Requests_That_Overlap_Are_Sent_One_After_The_Other()
    {
        using var clock = new VirtualClock();
        var bus = new HeldBus();
        using var service = bus.Service;
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        var states = new List<NmtState>();
        node.NmtStateChanged += (_, state) => { lock (states) states.Add(state); };
        _ = node.StartAsync();
        await clock.SettleAsync();

        // Three requests, none awaited: start all, stop all, start all again.
        var first = node.SendNmtCommandAsync(NmtCommand.Start);
        var second = node.SendNmtCommandAsync(NmtCommand.Stop);
        var third = node.SendNmtCommandAsync(NmtCommand.Start);

        await bus.NextAsync();
        await clock.SettleAsync();
        bus.Sent().Should().Equal("0100");

        bus.Answer(confirmation => confirmation.TrySetResult(Confirmed));
        await first.WaitAsync(Guard);
        await bus.NextAsync();
        await clock.SettleAsync();
        bus.Sent().Should().Equal("0100", "0200");

        bus.Answer(confirmation => confirmation.TrySetResult(Confirmed));
        await second.WaitAsync(Guard);
        await bus.NextAsync();
        bus.Answer(confirmation => confirmation.TrySetResult(Confirmed));
        await third.WaitAsync(Guard);

        bus.Sent().Should().Equal("0100", "0200", "0100");
        // The requests are the service on the bus: this bus hands nothing back, and the device is
        // where it was.
        node.State.Should().Be(NmtState.PreOperational);
        lock (states) states.Should().Equal(NmtState.PreOperational);
    }

    [Fact]
    public async Task A_Request_That_Fails_Or_Is_Cancelled_Keeps_Nothing_From_The_Ones_Behind_It()
    {
        using var clock = new VirtualClock();
        var bus = new HeldBus();
        using var service = bus.Service;
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, clock.NewActor());
        _ = node.StartAsync();
        await clock.SettleAsync();
        var failure = new InvalidOperationException("driver");
        using var cancelled = new CancellationTokenSource();

        var failing = node.SendNmtCommandAsync(NmtCommand.Start);
        var waiting = node.SendNmtCommandAsync(NmtCommand.ResetNode, 0, cancelled.Token);
        var last = node.SendNmtCommandAsync(NmtCommand.Stop);

        await bus.NextAsync();
        // Cancelled while it waits for its turn: it ends when its turn comes, and sends nothing.
        cancelled.Cancel();
        await clock.SettleAsync();
        waiting.IsCompleted.Should().BeFalse("the request before it has not ended");

        bus.Answer(confirmation => confirmation.TrySetException(failure));
        var failed = () => failing.WaitAsync(Guard);
        (await failed.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        var ended = () => waiting.WaitAsync(Guard);
        await ended.Should().ThrowAsync<OperationCanceledException>();

        await bus.NextAsync();
        bus.Answer(confirmation => confirmation.TrySetResult(Confirmed));
        await last.WaitAsync(Guard);

        bus.Sent().Should().Equal("0100", "0200");
    }

    // ---- Handlers that throw ----

    [Fact]
    public async Task A_Handler_Of_A_State_Change_That_Throws_Is_Reported_And_Keeps_Nothing_From_The_Others()
    {
        using var service = Bus([]);
        using var node = new CanOpenFdNode(service, Id);
        _ = node.StartAsync();
        await node.SettleForTestsAsync();
        var failure = new InvalidOperationException("handler");
        var heard = new List<NmtState>();
        var reported = new List<Exception>();
        node.NmtStateChanged += (_, _) => throw failure;
        node.NmtStateChanged += (_, state) => heard.Add(state);
        node.BackgroundExceptionOccurred += (_, _) => throw new InvalidOperationException("listener");
        node.BackgroundExceptionOccurred += (_, error) => reported.Add(error);

        await node.ApplyNmtCommandAsync(NmtCommand.Start);
        await node.ApplyNmtCommandAsync(NmtCommand.ResetNode);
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
        _ = node.StartAsync();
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
        _ = node.StartAsync();
        await node.SettleForTestsAsync();
        reported.Should().ContainSingle().Which.Should().BeSameAs(failure);

        // Not after the disposal: the device has let go of an actor it does not own.
        node.Dispose();
        actor.Post(() => throw failure);
        await clock.SettleAsync();
        reported.Should().ContainSingle();
    }

    // A bus that records how it was subscribed to.
    private sealed class RecordingService : ICanBusService
    {
        private readonly LssTestService _inner = new();

        public bool? IncludeEcho { get; private set; }

        // What the last send was given to be cancelled by, and what it is answered with.
        public CancellationToken Token { get; private set; }
        public Task<TxConfirmation> Answer { get; set; } = Task.FromResult(Confirmed);
        public ICanBus Bus => _inner.Bus;
        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred;

        public int Listeners => BackgroundExceptionOccurred?.GetInvocationList().Length ?? 0;

        public int Disposals { get; private set; }

        // Called when the service is disposed, before it ends.
        public Action? Disposing { get; set; }

        public void Fail(Exception error) => BackgroundExceptionOccurred?.Invoke(this, error);

        // Called when the device disposes its subscription, before the subscription ends.
        public Action? SubscriptionDisposing { get; set; }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
        {
            IncludeEcho = includeEcho;
            return new Watched(_inner.Subscribe(predicate, bufferCapacity, includeEcho), this);
        }

        private sealed class Watched(ISubscription inner, RecordingService owner) : ISubscription
        {
            public IAsyncEnumerable<CanFrameEvent> Frames => inner.Frames;
            public bool TryRead(out CanFrameEvent frameEvent) => inner.TryRead(out frameEvent);
            public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);
            public void Reconfigure(CanIdFilter filter) => inner.Reconfigure(filter);
            public void Reconfigure(Func<CanFrameEvent, bool>? predicate) => inner.Reconfigure(predicate);

            public void Dispose()
            {
                using (inner)
                {
                    owner.SubscriptionDisposing?.Invoke();
                }
            }
        }

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false) =>
            _inner.Subscribe(filter, bufferCapacity, includeEcho);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions() => _inner.FindOverlappingFilterSubscriptions();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            return Answer;
        }

        public void Dispose()
        {
            Disposals++;
            using (_inner)
            {
                Disposing?.Invoke();
            }
        }
    }

    // A bus that hands out no subscription.
    private sealed class RefusingService(Exception refusal) : ICanBusService
    {
        public int Sends { get; private set; }
        public int Disposals { get; private set; }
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

        public void Dispose() => Disposals++;
    }
}
