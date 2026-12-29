using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen.Heartbeat;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// The heartbeat producer on its own. No consumer is constructed: the module only sends.
/// </summary>
public class HeartbeatProducerTests
{
    [Fact]
    public async Task Sends_On_Each_Interval_And_Stops_When_Cleared()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        sent.Should().BeEmpty("the first heartbeat waits out the interval");

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        sent.Should().Equal(TimeSpan.FromMilliseconds(100));

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        sent.Should().Equal(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200));

        await actor.PostAsync(() => producer.Apply(TimeSpan.Zero));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(500));
        sent.Should().HaveCount(2, "clearing the interval stops the producer");
    }

    [Fact]
    public async Task Applying_The_Same_Interval_Keeps_The_Current_Period()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(60));
        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(40));

        sent.Should().Equal(new[] { TimeSpan.FromMilliseconds(100) },
            "writing the interval that is already running does not start the period over");
    }

    [Fact]
    public async Task RestartCycle_Waits_A_Full_Interval_From_The_Restart()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(40));
        await actor.PostAsync(() => producer.RestartCycle());
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(99));
        sent.Should().BeEmpty("the period starts again at the restart");

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        sent.Should().Equal(TimeSpan.FromMilliseconds(140));
    }

    // #753. The clock moves past one tick or several in one step, which is what a callback that
    // runs late looks like. Interval 100 ms, first heartbeat at 100 ms.
    private static TimeSpan[] Ms(params int[] at) => at.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();

    [Fact]
    public async Task A_Tick_Handled_Late_Does_Not_Move_The_Cycle()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        // The tick due at 200 ms runs at 250 ms.
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(150));
        sent.Should().Equal(Ms(100, 250));

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(49));
        sent.Should().Equal(Ms(100, 250), "the next tick is still due at 300 ms, not one interval after the late one");
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        sent.Should().Equal(Ms(100, 250, 300));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        sent.Should().Equal(Ms(100, 250, 300, 400));
    }

    [Theory]
    [InlineData(350, 450, 500)]       // the ticks of 200, 300 and 400 ms overdue
    [InlineData(200, 300, 400)]       // the tick of 200 ms a whole interval late, the one of 300 ms due
    [InlineData(60_050, 60_150, 60_200)]
    public async Task Overdue_Ticks_Are_Skipped_Not_Caught_Up(int stall, int late, int next)
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(stall));
        sent.Should().Equal(Ms(100, late), "one heartbeat stands for every tick that was missed");

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(next - late - 1));
        sent.Should().Equal(Ms(100, late));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        sent.Should().Equal(Ms(100, late, next));
    }

    [Fact]
    public async Task A_Restart_After_A_Late_Tick_Still_Waits_A_Full_Interval_From_The_Restart()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(150));
        // 250 ms. The grid says 300 ms; a restart starts a new one.
        await actor.PostAsync(() => producer.RestartCycle());
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(99));
        sent.Should().Equal(Ms(100, 250));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        sent.Should().Equal(Ms(100, 250, 350));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        sent.Should().Equal(Ms(100, 250, 350, 450));
    }

    [Fact]
    public async Task A_New_Interval_After_A_Late_Tick_Starts_Its_Grid_At_The_Write()
    {
        using var clock = new VirtualClock();
        var actor = clock.NewActor();
        var sent = new List<TimeSpan>();
        using var producer = new HeartbeatProducer(actor, clock.Source, () => true, () => sent.Add(clock.Elapsed));

        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(100)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(150));
        await actor.PostAsync(() => producer.Apply(TimeSpan.FromMilliseconds(40)));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(40));
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(40));
        sent.Should().Equal(Ms(100, 250, 290, 330));
    }

    [Fact]
    public void Rejects_A_Null_Collaborator_And_A_Negative_Interval()
    {
        var actor = new RecordingActor();
        var time = new ManualTimeSource();
        Action noActor = () => _ = new HeartbeatProducer(null!, time, () => true, () => { });
        noActor.Should().Throw<ArgumentNullException>().WithParameterName("actor");
        Action noTime = () => _ = new HeartbeatProducer(actor, null!, () => true, () => { });
        noTime.Should().Throw<ArgumentNullException>().WithParameterName("time");
        Action noGate = () => _ = new HeartbeatProducer(actor, time, null!, () => { });
        noGate.Should().Throw<ArgumentNullException>().WithParameterName("canEmit");
        Action noEmit = () => _ = new HeartbeatProducer(actor, time, () => true, null!);
        noEmit.Should().Throw<ArgumentNullException>().WithParameterName("emit");

        using var producer = new HeartbeatProducer(actor, time, () => true, () => { });
        Action negative = () => producer.Apply(TimeSpan.FromTicks(-1));
        negative.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("interval");
    }

    [Fact]
    public void Restarting_Before_A_Tick_Is_Armed_Still_Stops_The_Old_Callback()
    {
        var actor = new RecordingActor { FailSchedule = true };
        var time = new ManualTimeSource();
        using var producer = new HeartbeatProducer(actor, time, () => true, () => { });

        Action apply = () => producer.Apply(TimeSpan.FromMilliseconds(10));
        apply.Should().Throw<InvalidOperationException>();
        producer.Interval.Should().Be(TimeSpan.FromMilliseconds(10));

        // The failed arm left no handle. Restart still has to dispose that empty handle and
        // then fail the same way, rather than emit on a schedule that never landed.
        Action restart = () => producer.RestartCycle();
        restart.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task A_Superseded_Tick_Does_Not_Emit_And_A_Blocked_Node_Does_Not_Either()
    {
        var actor = new RecordingActor();
        var sent = 0;
        var allow = true;
        using var producer = new HeartbeatProducer(actor, new ManualTimeSource(), () => allow, () => sent++);

        producer.Apply(TimeSpan.FromMilliseconds(100));
        var superseded = actor.Callbacks[0];
        producer.Apply(TimeSpan.FromMilliseconds(80));
        superseded();
        sent.Should().Be(0, "the tick belonged to the interval that was replaced");

        allow = false;
        actor.Callbacks[1]();
        sent.Should().Be(0, "the node asked the producer not to emit");
        actor.Callbacks.Should().HaveCount(2, "a blocked tick does not arm the next one");

        allow = true;
        actor.Callbacks[1]();
        sent.Should().Be(1);
    }

    /// <summary>Records every timer the producer arms, so a test can run a callback the producer
    /// has already replaced.</summary>
    private sealed class RecordingActor : IProtocolActor
    {
        public List<Action> Callbacks { get; } = new();
        public bool FailSchedule { get; set; }
        public event EventHandler<Exception>? BackgroundExceptionOccurred { add { } remove { } }

        public void Post(Action work) => work();
        public Task PostAsync(Action work, CancellationToken cancellationToken = default) { work(); return Task.CompletedTask; }
        public Task<T> PostAsync<T>(Func<T> work, CancellationToken cancellationToken = default) => Task.FromResult(work());

        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            if (FailSchedule) throw new InvalidOperationException("The actor refused the timer.");
            Callbacks.Add(callback);
            return new CallbackHandle();
        }

        public void Dispose() { }

        private sealed class CallbackHandle : IDisposable
        {
            public void Dispose() { }
        }
    }
}
