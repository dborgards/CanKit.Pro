using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Heartbeat;
using CanKit.Pro.Reliability;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// The heartbeat consumer on its own. No producer is constructed: the module only watches.
/// </summary>
/// <remarks>
/// A watch starts with the first heartbeat of its producer (CiA 301 v4.2.0 §7.5.2.19, #760). The
/// tests that are about what happens afterwards let that heartbeat arrive at 0 ms.
/// </remarks>
public class HeartbeatConsumerTests
{
    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public async Task No_Watch_Times_Out_Before_Its_First_Heartbeat()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<byte>();
        consumer.TimedOut += (id, _) => missed.Add(id);

        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(80) }));
        await clock.AdvanceAsync(Ms(50));
        await clock.AdvanceAsync(Ms(30));
        await clock.AdvanceAsync(Ms(60_000));
        missed.Should().BeEmpty("the state of a producer that was never heard is unknown");
        await actor.PostAsync(() => consumer.IsWatching(0x11).Should().BeTrue());
    }

    [Fact]
    public async Task The_Time_Of_A_Watch_Starts_With_Its_First_Heartbeat()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<(byte Id, TimeSpan At)>();
        consumer.TimedOut += (id, _) => missed.Add((id, clock.Elapsed));

        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(50) }));
        await clock.AdvanceAsync(Ms(200));
        await actor.PostAsync(() => consumer.NoteReceived(0x11));
        await clock.AdvanceAsync(Ms(49));
        missed.Should().BeEmpty();
        await clock.AdvanceAsync(Ms(1));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(250)) }, "the other producer has still not been heard");
    }

    [Fact]
    public async Task Each_Watched_Node_Times_Out_On_Its_Own_Interval()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<(byte Id, TimeSpan At)>();
        consumer.TimedOut += (id, _) => missed.Add((id, clock.Elapsed));

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(80) });
            consumer.NoteReceived(0x11);
            consumer.NoteReceived(0x12);
        });

        await clock.AdvanceAsync(Ms(50));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(50)) });

        await clock.AdvanceAsync(Ms(30));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(50)), ((byte)0x12, Ms(80)) });
    }

    [Fact]
    public async Task A_Received_Heartbeat_Postpones_The_Timeout()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<TimeSpan>();
        consumer.TimedOut += (_, _) => missed.Add(clock.Elapsed);

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) });
            consumer.NoteReceived(0x11);
        });
        await clock.AdvanceAsync(Ms(40));
        await actor.PostAsync(() => consumer.NoteReceived(0x11));
        await clock.AdvanceAsync(Ms(40));
        missed.Should().BeEmpty("the timeout is measured from the last heartbeat, not from the first");

        await clock.AdvanceAsync(Ms(10));
        missed.Should().Equal(Ms(90));
    }

    [Fact]
    public async Task Replacing_The_Set_Drops_A_Watch_Before_It_Can_Time_Out()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<byte>();
        consumer.TimedOut += (id, _) => missed.Add(id);

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) });
            consumer.NoteReceived(0x11);
        });
        await clock.AdvanceAsync(Ms(20));
        await actor.PostAsync(() =>
        {
            consumer.IsWatching(0x11).Should().BeTrue();
            consumer.Replace(new Dictionary<byte, TimeSpan>());
            consumer.IsWatching(0x11).Should().BeFalse();
        });
        await clock.AdvanceAsync(Ms(100));
        missed.Should().BeEmpty();
    }

    [Fact]
    public async Task Silence_After_A_Timeout_Times_Out_Again()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<TimeSpan>();
        consumer.TimedOut += (_, _) => missed.Add(clock.Elapsed);

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) });
            consumer.NoteReceived(0x11);
        });
        await clock.AdvanceAsync(Ms(50));
        await clock.AdvanceAsync(Ms(50));
        missed.Should().Equal(Ms(50), Ms(100));
    }

    [Fact]
    public async Task An_Unchanged_Timeout_Keeps_Its_Deadline_And_A_Changed_One_Does_Not()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<byte>();
        consumer.TimedOut += (id, _) => missed.Add(id);

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(80) });
            consumer.NoteReceived(0x11);
            consumer.NoteReceived(0x12);
        });
        await clock.AdvanceAsync(Ms(20));
        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(40) }));

        await clock.AdvanceAsync(Ms(30));
        missed.Should().Equal(new[] { (byte)0x11 }, "the unchanged watch still expires on its original deadline");

        await clock.AdvanceAsync(Ms(10));
        missed.Should().Equal(new[] { (byte)0x11, (byte)0x12 },
            "0x12 had been heard, so its new time runs from the replacement and needs no further heartbeat");
    }

    [Fact]
    public async Task A_Changed_Timeout_Of_A_Producer_Never_Heard_Goes_On_Waiting()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<(byte Id, TimeSpan At)>();
        consumer.TimedOut += (id, _) => missed.Add((id, clock.Elapsed));

        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) }));
        await clock.AdvanceAsync(Ms(20));
        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(40) }));
        await clock.AdvanceAsync(Ms(1000));
        missed.Should().BeEmpty("changing the time of a watch tells nothing about its producer");

        await actor.PostAsync(() => consumer.NoteReceived(0x11));
        await clock.AdvanceAsync(Ms(40));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(1060)) });
    }

    [Fact]
    public async Task A_Watch_Removed_And_Installed_Again_Waits_For_A_Heartbeat_Again()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<byte>();
        consumer.TimedOut += (id, _) => missed.Add(id);

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) });
            consumer.NoteReceived(0x11);
            consumer.Replace(new Dictionary<byte, TimeSpan>());
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) });
        });
        await clock.AdvanceAsync(Ms(1000));
        missed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_Unchanged_Watch_That_Still_Waits_Goes_On_Waiting()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<byte>();
        consumer.TimedOut += (id, _) => missed.Add(id);

        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) }));
        await clock.AdvanceAsync(Ms(20));
        await actor.PostAsync(() => consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(50) }));
        await clock.AdvanceAsync(Ms(1000));
        missed.Should().BeEmpty();
    }

    [Fact]
    public async Task Start_Begins_The_Time_Of_A_Waiting_Watch_And_Leaves_A_Running_One_Alone()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<(byte Id, TimeSpan At)>();
        consumer.TimedOut += (id, _) => missed.Add((id, clock.Elapsed));

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50), [0x12] = Ms(50) });
            consumer.Start(0x11);
            consumer.Start(0x13);
        });
        await clock.AdvanceAsync(Ms(30));
        // 30 ms: the time of 0x11 runs and is not started anew; 0x12 starts now.
        await actor.PostAsync(() =>
        {
            consumer.Start(0x11);
            consumer.Start(0x12);
        });
        await clock.AdvanceAsync(Ms(20));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(50)) });
        await clock.AdvanceAsync(Ms(30));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(50)), ((byte)0x12, Ms(80)) });

        // A watch that has timed out is waiting for nothing: its time already runs again.
        await actor.PostAsync(() => consumer.Start(0x11));
        await clock.AdvanceAsync(Ms(20));
        missed.Should().Equal(new[] { ((byte)0x11, Ms(50)), ((byte)0x12, Ms(80)), ((byte)0x11, Ms(100)) });
    }

    // Found by mutation: a second deadline armed by Start for a running watch is cleaned up by the
    // first timeout, so it shows only when a heartbeat has moved the watch on in between.
    [Fact]
    public async Task Start_On_A_Running_Watch_Leaves_No_Second_Deadline_Behind()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        using var consumer = new HeartbeatConsumer(new DeadlineScheduler(actor));
        var missed = new List<TimeSpan>();
        consumer.TimedOut += (_, _) => missed.Add(clock.Elapsed);

        await actor.PostAsync(() =>
        {
            consumer.Replace(new Dictionary<byte, TimeSpan> { [0x11] = Ms(50) });
            consumer.Start(0x11);
        });
        await clock.AdvanceAsync(Ms(30));
        await actor.PostAsync(() => consumer.Start(0x11));
        await clock.AdvanceAsync(Ms(10));
        await actor.PostAsync(() => consumer.NoteReceived(0x11));
        await clock.AdvanceAsync(Ms(49));
        missed.Should().BeEmpty("the heartbeat at 40 ms moved the one deadline there is to 90 ms");
        await clock.AdvanceAsync(Ms(1));
        missed.Should().Equal(Ms(90));
    }

    [Fact]
    public void Rejects_A_Null_Scheduler_And_A_Null_Watch_Set()
    {
        Action ctor = () => _ = new HeartbeatConsumer(null!);
        ctor.Should().Throw<ArgumentNullException>().WithParameterName("scheduler");

        var consumer = new HeartbeatConsumer(new ScriptedScheduler());
        Action replace = () => consumer.Replace(null!);
        replace.Should().Throw<ArgumentNullException>().WithParameterName("watches");
    }

    [Fact]
    public void A_Heartbeat_Rearms_From_Scratch_When_The_Deadline_Cannot()
    {
        var scheduler = new ScriptedScheduler { ReturnNull = true };
        using var consumer = new HeartbeatConsumer(scheduler);
        var missed = new List<byte>();
        consumer.TimedOut += (id, _) => missed.Add(id);

        consumer.Replace(One(0x11, 50));
        scheduler.Armed.Should().BeEmpty("a new watch waits for its first heartbeat");
        consumer.NoteReceived(0x11);
        consumer.NoteReceived(0x11);
        scheduler.Armed.Should().HaveCount(2, "a missing deadline is replaced by a fresh arm");
        scheduler.ReturnNull = false;

        // The first heartbeat arms the scripted deadline, the second finds it in its state.
        scheduler.Next = new ScriptedDeadline { IsExpired = true };
        consumer.Replace(One(0x12, 50));
        consumer.NoteReceived(0x12);
        consumer.NoteReceived(0x12);

        scheduler.Next = new ScriptedDeadline { IsCancelled = true };
        consumer.Replace(One(0x13, 50));
        consumer.NoteReceived(0x13);
        consumer.NoteReceived(0x13);

        scheduler.Next = new ScriptedDeadline { RearmResult = false };
        consumer.Replace(One(0x14, 50));
        consumer.NoteReceived(0x14);
        consumer.NoteReceived(0x14);

        scheduler.Next = new ScriptedDeadline { RearmResult = true };
        consumer.Replace(One(0x15, 50));
        consumer.NoteReceived(0x15);
        consumer.NoteReceived(0x15);

        scheduler.Armed.Should().HaveCount(9, "each watch is armed by its first heartbeat, and each dead deadline is armed again");
        missed.Should().BeEmpty();
    }

    [Fact]
    public void A_Timeout_With_Nobody_Listening_Rearms_And_A_Removed_Watch_Does_Not()
    {
        var scheduler = new ScriptedScheduler { ReturnNull = true };
        using var consumer = new HeartbeatConsumer(scheduler);
        consumer.Replace(One(0x11, 50));
        consumer.NoteReceived(0x11);
        scheduler.Armed.Should().HaveCount(1);

        scheduler.Armed[0].Callback();
        scheduler.Armed.Should().HaveCount(2, "silence rearms even when TimedOut has no subscriber");

        var orphan = scheduler.Armed[0].Callback;
        consumer.Replace(new Dictionary<byte, TimeSpan>());
        orphan();
        scheduler.Armed.Should().HaveCount(2, "the watch was gone, so the late timeout does not arm another");

        consumer.Replace(One(0x11, 50));
        consumer.Dispose();
        consumer.IsWatching(0x11).Should().BeFalse();
    }

    private static Dictionary<byte, TimeSpan> One(byte id, int ms)
        => new() { [id] = TimeSpan.FromMilliseconds(ms) };

    private sealed class ScriptedScheduler : IDeadlineScheduler
    {
        public List<(TimeSpan Timeout, Action Callback)> Armed { get; } = new();
        public ScriptedDeadline? Next { get; set; }
        public bool ReturnNull { get; set; }

        public IDeadline Arm(TimeSpan timeout, Action onExpired)
        {
            Armed.Add((timeout, onExpired));
            if (ReturnNull) return null!;
            var deadline = Next ?? new ScriptedDeadline();
            Next = null;
            return deadline;
        }
    }

    private sealed class ScriptedDeadline : IDeadline
    {
        public bool IsExpired { get; set; }
        public bool IsCompleted { get; set; }
        public bool IsCancelled { get; set; }
        public bool RearmResult { get; set; } = true;
        public int Disposed { get; private set; }

        public bool Rearm(TimeSpan timeout) => RearmResult;
        public bool Complete() => false;
        public void Dispose() => Disposed++;
    }
}
