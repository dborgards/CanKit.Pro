using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;
using Point = CanKit.Pro.Tests.TestCases.CANopen.CanOpenTransmitBarrier.Point;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// #762: what <see cref="CanOpenTransmitBarrier.DrainAsync(CanOpenNode)"/> has to wait for before a
/// test may ask what a node did. Each test builds the state in which a barrier that lacks one of
/// its looks returns too early, and holds it there.
/// </summary>
/// <remarks>
/// <para>
/// A send tells its <c>onSendCompleted</c> how it ended after the driver call has returned and the
/// reservation is free, and what that callback posts to the actor is the reaction: the transfer
/// completed, the next request. Here the callback is the test's own and waits at a gate, so the
/// send stays exactly there: nothing reserved, the actor idle, the outcome not yet told.
/// </para>
/// <para>
/// No clock decides. The gate is opened by the barrier itself, from the point at which it tells
/// that it waits (<see cref="Point"/>). A barrier that does not wait there never opens it and
/// returns with the outcome still held, every time; the assertion then fails on a state, not on a
/// race. The hang guards end a test that would otherwise never finish and assert nothing about time.
/// </para>
/// </remarks>
public sealed class CanOpenTransmitBarrierTests
{
    private const byte Device = 0x11;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    private sealed class Rig : IDisposable
    {
        private readonly StarvedReaderBusService _service = new();
        private readonly List<ManualResetEventSlim> _gates = new();
        private readonly List<Point> _points = new();
        private int _expired;

        internal CanOpenNode Node { get; }

        private Rig()
        {
            Node = new CanOpenNode(_service, Device, new CanOpenNodeOptions(), ownsService: false, new ManualTimeSource());
            _service.ConfirmSendAsync = (_, _) => Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
        }

        internal static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(rig.Node);
            return rig;
        }

        // A gate something waits at until the test, or the barrier through the test, opens it.
        // Disposing the rig opens every one, so nothing stays behind a failed assertion.
        internal ManualResetEventSlim Gate()
        {
            var gate = new ManualResetEventSlim();
            lock (_gates) _gates.Add(gate);
            return gate;
        }

        // Waits at a gate. A gate is opened by the barrier's progress; one that its hang guard
        // had to open instead is told at the end of the test, since what waited there went on
        // without the barrier.
        internal void Hold(ManualResetEventSlim gate)
        {
            if (!gate.Wait(HangGuard)) Volatile.Write(ref _expired, 1);
        }

        internal void AssertEveryGateWasOpened()
            => Volatile.Read(ref _expired).Should().Be(0, "every gate is opened by the barrier's progress, none by a hang guard");

        // Sends a frame from the actor, as a node sends. Its outcome is told to outcome, on the
        // pool thread of the send.
        internal void SendOnActor(uint id, Action outcome)
            => _ = Node.SendControlFrame(id, new byte[1], onSendCompleted: _ => outcome());

        internal void Post(Action work) => _ = Node.PostToActorAsync(work);

        internal Task SendAsync(uint id, Action outcome) => Node.PostToActorAsync(() => SendOnActor(id, outcome));

        // The barrier, with what the test does at each point it tells.
        internal Task DrainAsync(Action<Point, int> at)
        {
            var seen = new Dictionary<Point, int>();
            return CanOpenTransmitBarrier.DrainAsync(Node, point =>
            {
                lock (_points) _points.Add(point);
                seen[point] = seen.TryGetValue(point, out int count) ? count + 1 : 1;
                at(point, seen[point]);
            });
        }

        internal int Count(Point point)
        {
            lock (_points) return _points.Count(told => told == point);
        }

        // Waits until every send so far has told its outcome. A bounded wait for a state, no assertion about time.
        internal void AwaitReports(long reports)
            => SpinWait.SpinUntil(() => Node.SendOutcomeReportsForTests >= reports && !Node.HasUnreportedSendOutcomesForTests, HangGuard)
                .Should().BeTrue("the send was released and has to report its outcome");

        public void Dispose()
        {
            lock (_gates)
            {
                foreach (var gate in _gates) gate.Set();
            }
            Node.Dispose();
            _service.Dispose();
        }
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The window of #762 itself: the driver call has returned, the reservation is free, the actor
    /// is idle, and the send has not told how it ended.
    /// </summary>
    [Fact]
    public async Task The_Barrier_Waits_For_A_Send_That_Has_Not_Told_Its_Outcome()
    {
        using var rig = await Rig.StartAsync();
        var held = rig.Gate();
        var entered = Signal();
        int told = 0;
        await rig.SendAsync(0x123, () =>
        {
            entered.TrySetResult(true);
            rig.Hold(held);
            Volatile.Write(ref told, 1);
        });
        await entered.Task.WithTimeoutAsync(HangGuard);
        // Neither of the two things a barrier could see before #762 shows that something is to come.
        rig.Node.HasLssTransmitsInFlight.Should().BeFalse("the reservation covers the driver call only");
        rig.Node.HasUnreportedSendOutcomesForTests.Should().BeTrue();

        await rig.DrainAsync((point, _) =>
        {
            if (point == Point.Waiting) held.Set();
        });

        Volatile.Read(ref told).Should().Be(1, "the barrier returns only once the send has told its outcome");
        rig.Count(Point.Waiting).Should().Be(1);
        rig.AssertEveryGateWasOpened();
    }

    /// <summary>
    /// The reaction to an outcome sends again: an SDO client's next request. When the first
    /// outcome has been told, nothing is in flight and nothing is untold, and the send to come is a
    /// job in the actor's queue. The barrier has to run that queue and then wait for the send.
    /// </summary>
    [Fact]
    public async Task The_Barrier_Waits_For_The_Send_A_Reaction_Makes()
    {
        using var rig = await Rig.StartAsync();
        var first = rig.Gate();
        var second = rig.Gate();
        var actor = rig.Gate();
        int told = 0;
        long before = rig.Node.SendOutcomeReportsForTests;
        await rig.SendAsync(0x123, () =>
        {
            rig.Hold(first);
            // The reaction, posted to the actor as the node's own are.
            rig.Post(() => rig.SendOnActor(0x124, () =>
            {
                rig.Hold(second);
                Volatile.Write(ref told, 1);
            }));
        });

        await rig.DrainAsync((point, count) =>
        {
            switch (point)
            {
                case Point.Waiting when count == 1:
                    // The actor is kept busy while the first outcome is told, completely: the
                    // reaction stays queued, so the second send does not exist yet.
                    rig.Post(() => rig.Hold(actor));
                    first.Set();
                    rig.AwaitReports(before + 1);
                    break;
                case Point.Fencing when count == 1:
                    rig.Node.HasLssTransmitsInFlight.Should().BeFalse();
                    rig.Node.HasUnreportedSendOutcomesForTests.Should().BeFalse("the send the reaction makes is still a job in the queue");
                    actor.Set();
                    break;
                case Point.Waiting when count == 2:
                    second.Set();
                    break;
            }
        });

        Volatile.Read(ref told).Should().Be(1, "the send the reaction made has told its outcome too");
        rig.Count(Point.Waiting).Should().Be(2, "the second send is waited for in a round of its own");
        rig.AssertEveryGateWasOpened();
    }

    /// <summary>
    /// A send tells its outcome between the last job the barrier ran through the actor and the look
    /// that decides whether to leave (Bugbot on #763). At that look nothing is in flight and nothing
    /// is untold, and the reaction is still in the actor's queue. Only the number of outcomes told,
    /// which has grown in this round, says that another round is due.
    /// </summary>
    [Fact]
    public async Task The_Barrier_Goes_Another_Round_For_An_Outcome_Told_Behind_Its_Last_Job()
    {
        using var rig = await Rig.StartAsync();
        var first = rig.Gate();
        var second = rig.Gate();
        var queued = rig.Gate();
        var behind = rig.Gate();
        int reacted = 0;
        long before = rig.Node.SendOutcomeReportsForTests;
        await rig.SendAsync(0x123, () =>
        {
            rig.Hold(first);
            rig.Post(() => rig.SendOnActor(0x124, () =>
            {
                rig.Hold(second);
                // The reaction to the second outcome. It is posted behind the barrier's last job.
                rig.Post(() => Volatile.Write(ref reacted, 1));
            }));
        });

        await rig.DrainAsync((point, count) =>
        {
            switch (point)
            {
                case Point.Waiting when count == 1:
                    // As in the test above: the second send is made only once the first outcome is told.
                    rig.Post(() => rig.Hold(queued));
                    first.Set();
                    rig.AwaitReports(before + 1);
                    break;
                case Point.Fencing when count == 1:
                    queued.Set();
                    break;
                case Point.Fenced when count == 1:
                    // The two jobs ran behind the one that made the second send. The actor is kept
                    // busy again, so that what the second outcome posts stays queued, and then that
                    // outcome is told, completely, before the barrier looks.
                    rig.Post(() => rig.Hold(behind));
                    second.Set();
                    rig.AwaitReports(before + 2);
                    rig.Node.HasLssTransmitsInFlight.Should().BeFalse();
                    break;
                case Point.RoundStarts when count == 2:
                    behind.Set();
                    break;
            }
        });

        Volatile.Read(ref reacted).Should().Be(1, "the reaction to an outcome told behind the last job has run");
        rig.Count(Point.RoundStarts).Should().BeGreaterThan(1);
        rig.AssertEveryGateWasOpened();
    }

    /// <summary>
    /// A send is made while the barrier runs its last two jobs, and its driver call has returned by
    /// the look that follows: nothing is in flight, no outcome was told in this round, and one is
    /// still to be told. That look has to see it.
    /// </summary>
    [Fact]
    public async Task The_Barrier_Sees_An_Untold_Outcome_At_Its_Last_Look()
    {
        using var rig = await Rig.StartAsync();
        var held = rig.Gate();
        var entered = Signal();
        int told = 0;

        await rig.DrainAsync((point, count) =>
        {
            switch (point)
            {
                case Point.Fencing when count == 1:
                    // Queued ahead of the barrier's last two jobs, so the send is made before they have run.
                    rig.Post(() => rig.SendOnActor(0x123, () =>
                    {
                        entered.TrySetResult(true);
                        rig.Hold(held);
                        Volatile.Write(ref told, 1);
                    }));
                    break;
                case Point.Fenced when count == 1:
                    entered.Task.Wait(HangGuard).Should().BeTrue("the send was made and its driver call returns");
                    rig.Node.HasLssTransmitsInFlight.Should().BeFalse();
                    break;
                case Point.Waiting:
                    held.Set();
                    break;
            }
        });

        Volatile.Read(ref told).Should().Be(1, "the barrier returns only once the send has told its outcome");
        rig.Count(Point.Waiting).Should().Be(1, "nothing was to wait for before the send was made");
        rig.AssertEveryGateWasOpened();
    }
}
