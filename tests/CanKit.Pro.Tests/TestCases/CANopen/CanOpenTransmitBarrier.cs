using System;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// The barrier a test waits on before it asserts what a node did <em>not</em> send, or that it sent
/// exactly so many frames.
/// </summary>
/// <remarks>
/// <para>
/// What it guarantees, and why. A node decides a transmission on its actor loop and reserves the
/// send there (<c>GateTransmit</c>), synchronously, in the same job; the frame then leaves on the
/// thread pool (<c>SendControlFrame</c>'s <c>Task.Run</c>) and the reservation is released once the
/// driver call has returned. The barrier first runs two empty jobs through the actor, so every job
/// queued before the call, and every job one of those queued in turn, has run and has reserved what
/// it sends; then it waits until the node holds no reservation (<c>HasLssTransmitsInFlight</c>) and
/// no send has still to report how it ended (<c>HasUnreportedSendOutcomesForTests</c>, #762): an SDO
/// client request reports that after it gave its reservation back, and the report is what posts
/// the reaction to the actor — the transfer completed, the next request, the timeout armed. Two
/// more empty jobs then run behind that reaction, and the round repeats until one has passed in
/// which no send reported (<c>SendOutcomeReportsForTests</c>), since a reaction can send again and
/// that send can report between two looks at what is in flight. On
/// the virtual adapter (CanKit v0.5.6 <c>VirtualTransceiver.Transmit</c> →
/// <c>VirtualBusHub.Broadcast</c>) the driver call delivers the frame to every other channel of the
/// session, synchronously, through its <c>FrameObserved</c> handlers, before it returns. So when the
/// barrier returns, every such frame has already been seen by a peer channel that was subscribed
/// before it was sent.
/// </para>
/// <para>
/// What it does not cover: frames the node decides later than those two jobs — on a timer or a
/// deadline that has not fired yet (an inhibit time, an event timer, a clock the test has not
/// moved), or behind a chain of more than two jobs. A frame held before its send by a test seam
/// (<c>BeforeControlFrameSendForTests</c>) keeps its reservation, so the barrier waits for it rather
/// than returning without it. The wait is bounded by a hang guard, which asserts nothing about time.
/// </para>
/// <para>
/// Each look the barrier takes is pinned by <c>CanOpenTransmitBarrierTests</c>, which holds a send
/// in the state that look is for.
/// </para>
/// <para>
/// The EMCY chain is not covered by <see cref="DrainAsync(CanOpenNode)"/>; <see cref="DrainEmcyAsync"/> is the
/// barrier for EMCYs.
/// </para>
/// <para>
/// A witness frame alone — a TPDO triggered last, whose arrival was taken to mean that everything
/// before it is on the wire — does not give this: each frame takes its own trip through the thread
/// pool, and a later one can overtake an earlier one. PDO and MPDO frames keep their order among
/// themselves since #774; a frame of another kind is not held behind them, nor they behind it.
/// </para>
/// </remarks>
internal static class CanOpenTransmitBarrier
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    internal static Task DrainAsync(CanOpenNode node) => DrainAsync(node, at: null);

    /// <summary>Where <see cref="DrainAsync(CanOpenNode, Action{Point})"/> stands.</summary>
    internal enum Point
    {
        /// <summary>A round begins: nothing of it has been read yet.</summary>
        RoundStarts,

        /// <summary>The round found a send in flight or an outcome not yet reported, and waits. Told once a round.</summary>
        Waiting,

        /// <summary>Nothing is in flight or untold any more; the two jobs behind that come next.</summary>
        Fencing,

        /// <summary>Those two jobs have run; the look that decides whether to leave comes next.</summary>
        Fenced,
    }

    /// <summary>
    /// <see cref="DrainAsync(CanOpenNode)"/>, telling <paramref name="at"/> where it stands. This is
    /// for the tests of the barrier itself (<c>CanOpenTransmitBarrierTests</c>): they hold a send's
    /// outcome back and let the barrier's own progress release it, so that a barrier which does not
    /// wait where it has to returns with the outcome still held, every time, and no clock decides.
    /// </summary>
    internal static async Task DrainAsync(CanOpenNode node, Action<Point>? at)
    {
        var deadline = DateTime.UtcNow + HangGuard;
        while (true)
        {
            at?.Invoke(Point.RoundStarts);
            long reports = node.SendOutcomeReportsForTests;
            await node.PostToActorAsync(() => { });
            await node.PostToActorAsync(() => { });
            bool told = false;
            while (node.HasLssTransmitsInFlight || node.HasUnreportedSendOutcomesForTests)
            {
                if (!told) at?.Invoke(Point.Waiting);
                told = true;
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for the node's sends to drain.");
                await Task.Delay(1);
            }
            // A send that reported its outcome has posted the reaction to the actor: the two jobs
            // below run behind it. The reaction can send in turn, and that send can report before
            // the check below sees it in flight (Bugbot on #763), so "nothing in flight" is not
            // enough to leave on. The round is repeated until one has passed in which no send
            // reported at all: then every reaction was posted before the round began and has run
            // ahead of its first two jobs.
            at?.Invoke(Point.Fencing);
            await node.PostToActorAsync(() => { });
            await node.PostToActorAsync(() => { });
            at?.Invoke(Point.Fenced);
            if (!node.HasLssTransmitsInFlight && !node.HasUnreportedSendOutcomesForTests
                && node.SendOutcomeReportsForTests == reports)
                return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for the node's sends to drain.");
        }
    }

    /// <summary>
    /// The barrier before asserting what EMCYs were <em>not</em> sent, or exactly how many were:
    /// <see cref="DrainAsync(CanOpenNode)"/>, so that every job queued before the call has run and ordered its
    /// EMCYs, then a wait until every EMCY ordered so far has been through the node's EMCY chain, and
    /// <see cref="DrainAsync(CanOpenNode)"/> again. A step of the chain completes once its frame's send has
    /// completed (the driver call has returned, so on the virtual adapter a peer channel has seen it),
    /// or once it decided to send nothing (the EMCY switched off, a reset in between); with the EMCY
    /// switched off it has written <c>1001h</c> by then.
    /// </summary>
    /// <remarks>
    /// <see cref="DrainAsync(CanOpenNode)"/> alone does not cover the chain: each step goes from a thread-pool
    /// continuation back to the actor before it reserves its send, so an EMCY ordered in the last job
    /// can still be on its way when the actor is idle and nothing is reserved. The chain is a field
    /// the actor extends, so it is read on the actor and awaited until it is the same task twice. A
    /// step that waits — for its inhibit time, for the node to leave Stopped, for a boot-up held by a
    /// test seam — keeps the chain from completing, and the hang guard ends the wait with a
    /// <see cref="TimeoutException"/>: assert that such an EMCY was not sent by its own state
    /// instead, or use <see cref="DrainEmcyOrWaitAsync"/>, which tells the wait. The guard asserts
    /// nothing about time.
    /// </remarks>
    internal static async Task DrainEmcyAsync(CanOpenNode node)
    {
        await DrainAsync(node);
        Task? last = null;
        while (true)
        {
            Task? current = null;
            await node.PostToActorAsync(() => current = node.EmcySendChainForTests);
            if (await Task.WhenAny(current!, Task.Delay(HangGuard)) != current)
                throw new TimeoutException("Timed out waiting for the EMCY chain.");
            if (ReferenceEquals(current, last)) break;
            last = current;
        }
        await DrainAsync(node);
    }

    /// <summary>
    /// <see cref="DrainEmcyAsync"/> for a node whose EMCYs may stand in a wait that only a later
    /// step ends: the inhibit time of object 1015h, or Stopped. Returns <see langword="false"/> once
    /// the chain has run out, as <see cref="DrainEmcyAsync"/> does, and <see langword="true"/> once
    /// its first unfinished step stands in that wait.
    /// </summary>
    /// <remarks>
    /// The two are told apart by the node's own state, read on the actor: the wait is a field the
    /// actor sets where a step begins to wait and clears where it wakes it. A step between the two —
    /// woken, or its predecessor sent, and on its way back to the actor — is neither; the barrier
    /// looks again until it is one of them. The steps of the chain run one after the other and the
    /// one before has recorded its send by the time the next begins, so a chain that waits has
    /// nothing in flight ahead of the wait. Nothing here reads a clock but the hang guard.
    /// <para>
    /// <c>CanOpenEmcyWaitBarrierTests</c> pins the two answers on the states that can be held: a
    /// wait for the inhibit time, a wait in Stopped, and a chain that ran out. The state between
    /// them lasts for one trip through the thread pool and has no seam to hold it; that the barrier
    /// does not take it for a wait rests on the field being read where it is written, on the actor.
    /// </para>
    /// </remarks>
    internal static async Task<bool> DrainEmcyOrWaitAsync(CanOpenNode node)
    {
        await DrainAsync(node);
        var deadline = DateTime.UtcNow + HangGuard;
        Task? last = null;
        while (true)
        {
            Task? current = null;
            bool waits = false;
            await node.PostToActorAsync(() =>
            {
                current = node.EmcySendChainForTests;
                waits = EmcyWait.GetValue(node) is not null;
            });
            if (waits)
            {
                await DrainAsync(node);
                return true;
            }
            if (current!.IsCompleted)
            {
                if (ReferenceEquals(current, last)) break;
                last = current;
                continue;
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for the EMCY chain.");
            await Task.WhenAny(current, Task.Delay(1));
        }
        await DrainAsync(node);
        return false;
    }

    private static readonly System.Reflection.FieldInfo EmcyWait =
        typeof(CanOpenNode).GetField("_emcyInhibitWait", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(CanOpenNode), "_emcyInhibitWait");

    /// <summary>
    /// The barrier before asserting which boot-up and heartbeat messages were sent.
    /// <see cref="DrainAsync(CanOpenNode)"/> does not cover them: they leave through a chain of their own. As in
    /// <see cref="DrainEmcyAsync"/> the chain is read on the actor and awaited until it is the same
    /// task twice.
    /// </summary>
    internal static Task DrainHeartbeatAsync(CanOpenNode node) => DrainChainAsync(node, () => node.HeartbeatSendChain, "heartbeat");

    /// <summary>
    /// The same barrier for the SYNC a producer sends: its frames leave through a chain of their own
    /// as well, started by a clock tick.
    /// </summary>
    internal static Task DrainSyncAsync(CanOpenNode node) => DrainChainAsync(node, () => node.SyncSendChainForTests, "SYNC");

    /// <summary>
    /// The same barrier for the pairs an SRDO producer sends: every pair of a node leaves through
    /// one chain, its plain frame before its inverted one.
    /// </summary>
    internal static Task DrainSrdoAsync(CanOpenNode node) => DrainChainAsync(node, () => node.SrdoSendChainForTests, "SRDO");

    private static async Task DrainChainAsync(CanOpenNode node, Func<Task> chain, string name)
    {
        await DrainAsync(node);
        Task? last = null;
        while (true)
        {
            Task? current = null;
            await node.PostToActorAsync(() => current = chain());
            if (await Task.WhenAny(current!, Task.Delay(HangGuard)) != current)
                throw new TimeoutException($"Timed out waiting for the {name} chain.");
            if (ReferenceEquals(current, last)) break;
            last = current;
        }
        await DrainAsync(node);
    }
}
