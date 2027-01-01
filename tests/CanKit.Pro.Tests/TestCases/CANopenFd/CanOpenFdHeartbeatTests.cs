using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.TestCases.CANopen.Lss;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopenFd;

// FR-COFD-003, FR-COFD-004. What the heartbeat registers of the replay contract do not reach: how
// the times are taken from the options and from the application, what becomes of a heartbeat
// when the bus fails, and what is left of the producer and the consumer when the device is
// disposed. No test here waits for time: the device runs on a clock the test moves, or the test
// waits for a signal under a hang guard that asserts nothing about time.
public class CanOpenFdHeartbeatTests
{
    private const byte Id = 0x0A, B = 0x0B;
    private const uint OwnCanId = 0x700u + Id;

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TxConfirmation Confirmed = new() { Confirmed = true, IsApproximated = true };

    // In ticks: TimeSpan.FromMilliseconds rounds to whole milliseconds on .NET Framework and not
    // on .NET, and the fractions are what some of these tests are about.
    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromTicks((long)Math.Round(milliseconds * TimeSpan.TicksPerMillisecond));

    // Everything the device was given is handled, but for the sends the bus still holds. Under
    // the hang guard: a device that never gets there fails the test instead of holding it.
    private static async Task SettleAsync(CanOpenFdNode node, int held = 0)
    {
        using var guard = new CancellationTokenSource(Guard);
        await node.SettleForTestsAsync(() => held, guard.Token);
    }

    private static CanFrameEvent Beat(byte nodeId, byte state) =>
        new(new CanFrameView(CanFrameType.CanFd, (int)(0x700u + nodeId), new[] { state }, FrameFlags.None), false, TimeSpan.Zero, 1);

    // A device on a clock the test moves, and what it hands to a bus that confirms everything.
    private sealed class Rig : IDisposable
    {
        internal readonly VirtualClock Clock = new();
        internal readonly LssTestService Service = new();
        internal readonly ProtocolActor Actor;
        internal readonly CanOpenFdNode Node;
        internal readonly List<(uint Id, byte[] Data)> Sent = new();
        internal readonly List<CanOpenFdHeartbeatEvent> Events = new();
        internal readonly List<Exception> Reported = new();

        internal Rig(CanOpenFdNodeOptions? options = null, Func<CanFrame, Task<TxConfirmation>>? send = null)
        {
            Service.Send = frame =>
            {
                lock (Sent) Sent.Add(((uint)frame.ID, frame.Data.ToArray()));
                return send?.Invoke(frame) ?? Task.FromResult(Confirmed);
            };
            Actor = Clock.NewActor();
            Node = new CanOpenFdNode(Service, Id, options ?? new CanOpenFdNodeOptions(), ownsService: false, Actor);
            Node.HeartbeatEventIndicated += (_, indicated) => { lock (Events) Events.Add(indicated); };
            Node.BackgroundExceptionOccurred += (_, error) => { lock (Reported) Reported.Add(error); };
        }

        // The heartbeats the device handed to the bus, by the state they carry.
        internal byte[] Beats()
        {
            lock (Sent) return [.. Sent.Where(frame => frame.Id == OwnCanId && frame.Data[0] != 0x00).Select(frame => frame.Data[0])];
        }

        internal async Task UpAsync()
        {
            _ = Node.StartAsync();
            await SettleAsync(Node);
            Node.State.Should().Be(NmtState.PreOperational);
        }

        internal async Task ReceiveAsync(CanFrameEvent received, int held = 0)
        {
            await Service.Subscription.Enqueue(received).WaitAsync(Guard);
            await SettleAsync(Node, held);
        }

        internal async Task AdvanceAsync(double milliseconds, int held = 0)
        {
            await Clock.AdvanceAsync(Ms(milliseconds));
            await SettleAsync(Node, held);
        }

        public void Dispose()
        {
            Node.Dispose();
            Service.Dispose();
            Clock.Dispose();
        }
    }

    // ---- The options ----

    [Fact]
    public void By_Default_A_Device_Sends_No_Heartbeat_And_Watches_Nobody()
    {
        var options = new CanOpenFdNodeOptions();
        options.ProducerHeartbeatTime.Should().Be(TimeSpan.Zero);
        options.HeartbeatConsumers.Should().BeEmpty();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    public void A_Producer_Heartbeat_Time_Outside_The_Object_Is_Refused_When_The_Device_Is_Opened(int milliseconds)
    {
        using var service = new LssTestService();
        var open = () => new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(milliseconds) });
        open.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be(nameof(CanOpenFdNodeOptions.ProducerHeartbeatTime));
    }

    [Theory]
    [InlineData(0x00, 100)]
    [InlineData(0x80, 100)]
    [InlineData(B, 0)]
    [InlineData(B, -1)]
    [InlineData(B, 65536)]
    public void A_Consumer_Heartbeat_Time_Outside_The_Object_Is_Refused_When_The_Device_Is_Opened(byte nodeId, int milliseconds)
    {
        using var service = new LssTestService();
        var watches = new Dictionary<byte, TimeSpan> { [nodeId] = Ms(milliseconds) };
        var open = () => new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { HeartbeatConsumers = watches });
        open.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be(nameof(CanOpenFdNodeOptions.HeartbeatConsumers));
    }

    [Fact]
    public void Consumer_Heartbeat_Times_That_Are_Missing_Or_For_The_Device_Itself_Are_Refused_When_It_Is_Opened()
    {
        using var service = new LssTestService();
        var none = () => new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { HeartbeatConsumers = null! });
        none.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be(nameof(CanOpenFdNodeOptions.HeartbeatConsumers));

        var own = () => new CanOpenFdNode(service, Id,
            new CanOpenFdNodeOptions { HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [Id] = Ms(100) } });
        own.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("options");
        // Refused before anything was asked of the service.
        service.Subscription.Filter.Should().BeNull();
    }

    [Fact]
    public async Task The_Power_On_Values_Are_Those_The_Options_Had_When_The_Device_Was_Opened()
    {
        var watches = new Dictionary<byte, TimeSpan> { [B] = Ms(100) };
        using var rig = new Rig(new CanOpenFdNodeOptions { HeartbeatConsumers = watches });
        // The application goes on using its dictionary.
        watches[B] = Ms(20);
        watches[0x0C] = Ms(20);
        await rig.UpAsync();

        await rig.ReceiveAsync(Beat(B, 0x05));
        await rig.ReceiveAsync(Beat(0x0C, 0x05));
        await rig.AdvanceAsync(99);
        rig.Events.Should().BeEmpty();
        await rig.AdvanceAsync(1);
        rig.Events.Should().Equal(new CanOpenFdHeartbeatEvent(B, HeartbeatEventStatus.Occurred, HeartbeatEventReason.TimeOut, NmtState.Operational));
    }

    [Fact]
    public async Task A_Time_Is_Taken_In_Whole_Milliseconds()
    {
        // 99.6 ms is 100 ms, at power-on and from the application.
        using var rig = new Rig(new CanOpenFdNodeOptions
        {
            ProducerHeartbeatTime = Ms(99.6),
            HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [B] = Ms(99.6) },
        });
        await rig.UpAsync();
        await rig.ReceiveAsync(Beat(B, 0x05));
        await rig.AdvanceAsync(99.9);
        rig.Beats().Should().BeEmpty();
        rig.Events.Should().BeEmpty();
        await rig.AdvanceAsync(0.1);
        rig.Beats().Should().Equal(0x7F);
        rig.Events.Should().ContainSingle();

        rig.Node.StartHeartbeatProducer(Ms(19.5));
        rig.Node.AddHeartbeatConsumer(B, Ms(19.5));
        await rig.ReceiveAsync(Beat(B, 0x05));
        await rig.AdvanceAsync(19.9);
        rig.Beats().Should().Equal(0x7F);
        rig.Events.Should().HaveCount(2, "the producer is heard again");
        await rig.AdvanceAsync(0.1);
        rig.Beats().Should().Equal(0x7F, 0x7F);
        rig.Events.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_Time_That_Rounds_To_Nothing_Is_Refused()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var producer = () => rig.Node.StartHeartbeatProducer(Ms(0.4));
        producer.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("time");
        var consumer = () => rig.Node.AddHeartbeatConsumer(B, Ms(0.4));
        consumer.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("time");
        var nobody = () => rig.Node.AddHeartbeatConsumer(0x80, Ms(100));
        nobody.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("producerNodeId");
        var own = () => rig.Node.RemoveHeartbeatConsumer(Id);
        own.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("producerNodeId");

        // 0.6 ms is one millisecond.
        rig.Node.StartHeartbeatProducer(Ms(0.6));
        await SettleAsync(rig.Node);
        await rig.AdvanceAsync(1);
        rig.Beats().Should().Equal(0x7F);
    }

    // ---- The application's calls ----

    [Fact]
    public async Task A_Disposed_Device_Takes_No_Time()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        rig.Node.Dispose();

        ((Action)(() => rig.Node.StartHeartbeatProducer(Ms(100)))).Should().Throw<ObjectDisposedException>();
        ((Action)(() => rig.Node.StopHeartbeatProducer())).Should().Throw<ObjectDisposedException>();
        ((Action)(() => rig.Node.AddHeartbeatConsumer(B, Ms(100)))).Should().Throw<ObjectDisposedException>();
        ((Action)(() => rig.Node.RemoveHeartbeatConsumer(B))).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task What_Is_Set_While_The_Device_Is_Being_Switched_On_Is_Carried_Out_Behind_The_Power_On_Reset()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [0x0C] = Ms(100) } });
        // Between the call that switches the device on and its power-on reset: what is set here
        // reaches the actor before the reset does, and the reset would undo it.
        rig.Node.BeforePowerOnForTests = () =>
        {
            rig.Node.StartHeartbeatProducer(Ms(100));
            rig.Node.AddHeartbeatConsumer(B, Ms(50));
            rig.Node.RemoveHeartbeatConsumer(0x0C);
        };

        await rig.UpAsync();

        // The producer runs with the time that was set, from the entry into pre-operational.
        await rig.AdvanceAsync(99);
        rig.Beats().Should().BeEmpty();
        await rig.AdvanceAsync(1);
        rig.Beats().Should().Equal(0x7F);
        // The watch that was set is there, and the one that was ended is not.
        await rig.ReceiveAsync(Beat(B, 0x05));
        await rig.ReceiveAsync(Beat(0x0C, 0x05));
        await rig.AdvanceAsync(50);
        rig.Events.Should().Equal(new CanOpenFdHeartbeatEvent(B, HeartbeatEventStatus.Occurred, HeartbeatEventReason.TimeOut, NmtState.Operational));
        await rig.AdvanceAsync(600_000);
        rig.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Handler_Sets_A_Time_As_Soon_As_The_Device_Is_Up()
    {
        using var rig = new Rig();
        var refused = new List<Exception>();
        rig.Node.NmtStateChanged += (_, _) =>
        {
            try
            {
                rig.Node.StartHeartbeatProducer(Ms(100));
            }
            catch (InvalidOperationException error)
            {
                lock (refused) refused.Add(error);
            }
        };

        await rig.UpAsync();
        await SettleAsync(rig.Node);

        lock (refused) refused.Should().BeEmpty();
        await rig.AdvanceAsync(100);
        rig.Beats().Should().Equal(0x7F);
    }

    [Fact]
    public async Task What_The_Application_Sets_Is_Refused_Before_Anything_Is_Changed()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(100) });
        await rig.UpAsync();
        await rig.AdvanceAsync(40);

        // A refused time reaches neither the cycle nor the watch: the cycle stays on its grid.
        ((Action)(() => rig.Node.StartHeartbeatProducer(Ms(70_000)))).Should().Throw<ArgumentOutOfRangeException>();
        await rig.AdvanceAsync(60);
        rig.Beats().Should().Equal(0x7F);
        rig.Reported.Should().BeEmpty();
    }

    // ---- The bus ----

    [Fact]
    public async Task A_Bus_That_Throws_For_A_Heartbeat_Is_Reported_And_The_Next_Heartbeat_Follows_At_Its_Place()
    {
        var failure = new InvalidOperationException("driver");
        bool broken = false;
        using var rig = new Rig(new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(100) },
            _ => Volatile.Read(ref broken) ? throw failure : Task.FromResult(Confirmed));
        await rig.UpAsync();
        Volatile.Write(ref broken, true);

        await rig.AdvanceAsync(100);
        rig.Reported.Should().ContainSingle().Which.Should().BeSameAs(failure);

        Volatile.Write(ref broken, false);
        await rig.AdvanceAsync(99);
        rig.Beats().Should().Equal(0x7F);
        await rig.AdvanceAsync(1);
        rig.Beats().Should().Equal(0x7F, 0x7F);
        rig.Reported.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Heartbeat_The_Bus_Cancels_Is_Reported()
    {
        bool cancels = false;
        using var rig = new Rig(new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(100) },
            _ => Volatile.Read(ref cancels) ? Task.FromCanceled<TxConfirmation>(new CancellationToken(true)) : Task.FromResult(Confirmed));
        await rig.UpAsync();
        Volatile.Write(ref cancels, true);

        await rig.AdvanceAsync(100);

        rig.Reported.Should().ContainSingle().Which.Should().BeOfType<TaskCanceledException>();
    }

    [Fact]
    public async Task A_Heartbeat_That_Is_With_The_Bus_Is_Cancelled_With_The_Device()
    {
        var tokens = new List<CancellationToken>();
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new VirtualClock();
        using var service = new TokenService(tokens, frame => frame.Data.Span[0] == 0x00 ? Task.FromResult(Confirmed) : answer.Task);
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(100) }, ownsService: false, clock.NewActor());
        _ = node.StartAsync();
        await SettleAsync(node);
        await clock.AdvanceAsync(Ms(100));
        await SettleAsync(node, held: 1);
        tokens.Should().HaveCount(2);
        tokens[1].IsCancellationRequested.Should().BeFalse();

        node.Dispose();

        // A bus service ends an outstanding send when it is asked to.
        tokens[1].IsCancellationRequested.Should().BeTrue();
        answer.SetCanceled();
    }

    // ---- Disposal ----

    [Fact]
    public async Task The_Cycle_Ends_With_The_Device_On_An_Actor_That_Outlives_It()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(100) });
        await rig.UpAsync();
        await rig.AdvanceAsync(100);
        rig.Beats().Should().Equal(0x7F);

        rig.Node.Dispose();
        await rig.Clock.AdvanceAsync(Ms(100));
        await rig.Clock.AdvanceAsync(Ms(100));

        // Nothing is sent for a disposed device, and nothing of it waits on the actor any more.
        rig.Beats().Should().Equal(0x7F);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_Watch_Indicates_Nothing_For_A_Disposed_Device()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [B] = Ms(100) } });
        var heard = new List<CanOpenFdHeartbeat>();
        rig.Node.HeartbeatReceived += (_, heartbeat) => { lock (heard) heard.Add(heartbeat); };
        await rig.UpAsync();
        await rig.ReceiveAsync(Beat(B, 0x05));
        heard.Should().Equal(new CanOpenFdHeartbeat(B, NmtState.Operational));

        rig.Node.Dispose();
        await rig.Clock.AdvanceAsync(Ms(100));

        rig.Events.Should().BeEmpty();
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_Heartbeat_That_Was_Received_When_The_Device_Was_Disposed_Is_Not_Indicated()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [B] = Ms(100) } });
        var heard = new List<CanOpenFdHeartbeat>();
        rig.Node.HeartbeatReceived += (_, heartbeat) => { lock (heard) heard.Add(heartbeat); };
        await rig.UpAsync();
        // The actor is held up: the heartbeat is taken by the reader and queues there.
        using var gate = new ManualResetEventSlim();
        using (var blocked = new ManualResetEventSlim())
        {
            rig.Actor.Post(() =>
            {
                blocked.Set();
                gate.Wait(Guard).Should().BeTrue("the test lets the actor go on");
            });
            blocked.Wait(Guard).Should().BeTrue("the actor has taken the blocking work");
        }
        await rig.Service.Subscription.Enqueue(Beat(B, 0x05)).WaitAsync(Guard);
        rig.Node.Dispose();
        gate.Set();
        await rig.Clock.AdvanceAsync(Ms(100));

        heard.Should().BeEmpty();
        rig.Events.Should().BeEmpty();
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // The watch arms its timer before the application hears of the heartbeat. A handler may
    // dispose the device, and here the actor under it as well: an actor that is gone refuses a
    // timer, and the refusal would be a failure of the device's own making.
    [Fact]
    public async Task A_Handler_That_Disposes_The_Device_And_Its_Actor_Leaves_Nothing_Failing_Behind()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [B] = Ms(100) } });
        // What the actor reports, it reports in the order in which it happened. The handler
        // leaves one failure of its own behind the work it is called from: whatever that work
        // failed with afterwards is reported before it.
        var last = new InvalidOperationException("the last of it");
        var failed = new List<Exception>();
        var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Actor.BackgroundExceptionOccurred += (_, error) =>
        {
            lock (failed) failed.Add(error);
            if (ReferenceEquals(error, last)) reported.TrySetResult(true);
        };
        await rig.UpAsync();
        rig.Node.HeartbeatReceived += (_, _) =>
        {
            rig.Actor.Post(() => throw last);
            rig.Node.Dispose();
            rig.Actor.Dispose();
        };

        await rig.Service.Subscription.Enqueue(Beat(B, 0x05)).WaitAsync(Guard);
        await reported.Task.WaitAsync(Guard);

        lock (failed) failed.Should().ContainSingle().Which.Should().BeSameAs(last);
    }

    // Confirmed, failed or cancelled by the bus: nothing of it reaches anyone any more.
    [Theory]
    [InlineData(false, "confirmed")]
    [InlineData(true, "confirmed")]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    [InlineData(false, "cancelled")]
    [InlineData(true, "cancelled")]
    public async Task A_Heartbeat_That_Ends_After_The_Disposal_Sends_And_Reports_Nothing(bool ownActor, string ending)
    {
        using var clock = new VirtualClock();
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int sends = 0;
        using var service = new LssTestService();
        service.Send = frame =>
        {
            Interlocked.Increment(ref sends);
            if (frame.Data.Span[0] == 0x00) return Task.FromResult(Confirmed);
            handed.TrySetResult(true);
            return answer.Task;
        };
        // On its own actor the device runs on the host's clock: a millisecond there is soon over,
        // and the test waits for the heartbeat itself, not for the millisecond.
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(1) }, ownsService: false,
            ownActor ? null : clock.NewActor());
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        await node.StartAsync().WaitAsync(Guard);
        // A change of state while the heartbeat is with the bus is owed an announcement.
        if (!ownActor) await clock.AdvanceAsync(Ms(1));
        await handed.Task.WaitAsync(Guard);
        await node.ApplyNmtCommandAsync(NmtCommand.Start).WaitAsync(Guard);

        node.Dispose();
        if (ending == "failed") answer.SetException(new InvalidOperationException("driver"));
        else if (ending == "cancelled") answer.SetCanceled();
        else answer.SetResult(Confirmed);
        await clock.SettleAsync();
        var deadline = DateTime.UtcNow + Guard;
        while (node.PendingForTests != 0)
        {
            (DateTime.UtcNow < deadline).Should().BeTrue("the heartbeat's path ends");
            await Task.Yield();
        }
        await clock.SettleAsync();

        // The boot-up message and the one heartbeat: nothing was announced after the disposal.
        Volatile.Read(ref sends).Should().Be(2);
        reported.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Listener_That_Disposes_The_Device_When_A_Heartbeat_Fails_Ends_What_Was_Owed()
    {
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig(new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(100) },
            frame => frame.Data.Span[0] == 0x00 ? Task.FromResult(Confirmed) : answer.Task);
        rig.Node.BackgroundExceptionOccurred += (_, _) => rig.Node.Dispose();
        await rig.UpAsync();
        await rig.AdvanceAsync(100, held: 1);
        await rig.Node.ApplyNmtCommandAsync(NmtCommand.Start).WaitAsync(Guard);
        rig.Beats().Should().Equal(0x7F);

        answer.SetException(new InvalidOperationException("driver"));
        var deadline = DateTime.UtcNow + Guard;
        while (rig.Node.PendingForTests != 0)
        {
            (DateTime.UtcNow < deadline).Should().BeTrue("the heartbeat's path ends");
            await Task.Yield();
        }
        await rig.Clock.SettleAsync();

        rig.Beats().Should().Equal(0x7F);
    }

    private static void BeatAndDisposeWithoutWaiting()
    {
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handed = new ManualResetEventSlim();
        using var service = new LssTestService();
        service.Send = frame =>
        {
            if (frame.Data.Span[0] == 0x00) return Task.FromResult(Confirmed);
            handed.Set();
            return answer.Task;
        };
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions { ProducerHeartbeatTime = Ms(1) });
        node.StartAsync().Wait(Guard).Should().BeTrue("the device comes up");
        handed.Wait(Guard).Should().BeTrue("a heartbeat is with the bus");
        node.Dispose();
        // The bus answers a device that is gone, and its actor with it.
        answer.SetResult(Confirmed);
        var deadline = DateTime.UtcNow + Guard;
        while (node.PendingForTests != 0)
        {
            (DateTime.UtcNow < deadline).Should().BeTrue("the heartbeat's path ends");
            Thread.Yield();
        }
    }

    [Fact]
    public void A_Heartbeat_That_Ends_After_The_Disposal_Leaves_No_Unobserved_Failure_Behind()
    {
        var unobserved = new List<Exception>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            // Only what this path leaves behind: other tests run beside this one.
            var ours = e.Exception.Flatten().InnerExceptions.OfType<ObjectDisposedException>()
                .Where(static disposed => disposed.ObjectName == nameof(ProtocolActor));
            lock (unobserved) unobserved.AddRange(ours);
        }

        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            for (int i = 0; i < 20; i++) BeatAndDisposeWithoutWaiting();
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

    // A bus that confirms and remembers the token it was given with each frame.
    private sealed class TokenService(List<CancellationToken> tokens, Func<CanFrame, Task<TxConfirmation>> answer) : ICanBusService
    {
        private readonly LssTestService _inner = new();

        public CanKit.Abstractions.API.Can.ICanBus Bus => _inner.Bus;
        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => _inner.BackgroundExceptionOccurred += value;
            remove => _inner.BackgroundExceptionOccurred -= value;
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false) =>
            _inner.Subscribe(predicate, bufferCapacity, includeEcho);

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false) =>
            _inner.Subscribe(filter, bufferCapacity, includeEcho);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions() => _inner.FindOverlappingFilterSubscriptions();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            lock (tokens) tokens.Add(cancellationToken);
            return answer(frame);
        }

        public void Dispose() => _inner.Dispose();
    }
}
