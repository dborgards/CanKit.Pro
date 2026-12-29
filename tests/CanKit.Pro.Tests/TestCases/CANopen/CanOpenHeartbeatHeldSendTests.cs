using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// #753, a late heartbeat tick together with a send path that holds its heartbeat. Since the cycle
/// keeps its grid, the tick after a late one can follow it closely, and the node keeps one periodic
/// heartbeat outstanding: what that costs is pinned here (Bugbot on #757).
/// </summary>
/// <remarks>
/// Producer time 100 ms on a manual clock, written at 0 ms. The heartbeat of the tick at 200 ms is
/// handled at 250 ms and held in the send path. What is asserted is every heartbeat the bus
/// accepted, with the time it left at. No assertion depends on the wall clock.
/// </remarks>
public sealed class CanOpenHeartbeatHeldSendTests
{
    private const byte Device = 0x11;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    private sealed class Rig : IDisposable
    {
        private readonly StarvedReaderBusService _service = new();
        private readonly ManualTimeSource _clock = new();
        private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<int> _accepted = new();
        private int _now;
        private int _hold;

        private CanOpenNode Node { get; }

        private Rig()
        {
            Node = new CanOpenNode(_service, Device, new CanOpenNodeOptions(), ownsService: false, _clock);
            // The first heartbeat that reaches the send path once the hold is armed waits there.
            // Every other one passes, the boot-up message included.
            Node.BeforeControlFrameSendForTests = id => id == CanOpenCobId.Heartbeat(Device)
                && Volatile.Read(ref _hold) != 0 && _entered.TrySetResult(true) ? _release.Task : Task.CompletedTask;
            _service.ConfirmSendAsync = (frame, ct) =>
            {
                if (frame.ID == CanOpenCobId.Heartbeat(Device) && frame.Data.Span[0] != 0)
                    lock (_accepted) _accepted.Add(Volatile.Read(ref _now));
                return Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
            };
        }

        // The cycle starts at 0 ms, after the boot-up message has left.
        internal static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(rig.Node);
            rig.Node.ObjectDictionary.WriteUnsigned(0x1017, 0, 100);
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(rig.Node);
            return rig;
        }

        internal int[] Accepted
        {
            get { lock (_accepted) return _accepted.ToArray(); }
        }

        internal void HoldTheNextHeartbeat() => Volatile.Write(ref _hold, 1);

        // One step of the clock. With the send path held the chain cannot be awaited: two empty
        // jobs through the actor then tell that the timers the step made due have run.
        internal async Task AdvanceAsync(int ms, bool held = false)
        {
            await Node.PostToActorAsync(() => { });
            Volatile.Write(ref _now, _now + ms);
            _clock.Advance(TimeSpan.FromMilliseconds(ms));
            await Node.PostToActorAsync(() => { });
            await Node.PostToActorAsync(() => { });
            if (!held) await CanOpenTransmitBarrier.DrainHeartbeatAsync(Node);
        }

        internal Task HeldAsync() => _entered.Task.WithTimeoutAsync(HangGuard);

        internal async Task ReleaseAsync()
        {
            _release.TrySetResult(true);
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(Node);
        }

        public void Dispose()
        {
            _release.TrySetResult(true);
            Node.Dispose();
            _service.Dispose();
        }
    }

    [Fact]
    public async Task A_Late_Heartbeat_Still_In_The_Send_Path_Stands_For_The_Tick_It_Is_Held_Across()
    {
        using var rig = await Rig.StartAsync();
        await rig.AdvanceAsync(100);
        rig.Accepted.Should().Equal(100);

        rig.HoldTheNextHeartbeat();
        await rig.AdvanceAsync(150, held: true);
        await rig.HeldAsync();
        // 310 ms: the tick of 300 ms found the heartbeat of 200 ms still on its way.
        await rig.AdvanceAsync(60, held: true);
        rig.Accepted.Should().Equal(100);

        await rig.ReleaseAsync();
        rig.Accepted.Should().Equal(new[] { 100, 310 }, "the held heartbeat leaves once, and no second one is sent for the tick it was held across");

        await rig.AdvanceAsync(89);
        rig.Accepted.Should().Equal(100, 310);
        await rig.AdvanceAsync(1);
        rig.Accepted.Should().Equal(new[] { 100, 310, 400 }, "the cycle kept its grid");
        await rig.AdvanceAsync(100);
        rig.Accepted.Should().Equal(100, 310, 400, 500);
    }

    [Fact]
    public async Task A_Late_Heartbeat_That_Left_Before_The_Next_Tick_Does_Not_Cost_That_Tick()
    {
        using var rig = await Rig.StartAsync();
        await rig.AdvanceAsync(100);

        rig.HoldTheNextHeartbeat();
        await rig.AdvanceAsync(150, held: true);
        await rig.HeldAsync();
        await rig.AdvanceAsync(49, held: true);
        await rig.ReleaseAsync();
        rig.Accepted.Should().Equal(100, 299);

        // One millisecond is left to the place on the grid. The send is over, so the tick is sent.
        await rig.AdvanceAsync(1);
        rig.Accepted.Should().Equal(100, 299, 300);
        await rig.AdvanceAsync(100);
        rig.Accepted.Should().Equal(100, 299, 300, 400);
    }

    [Fact]
    public async Task A_Heartbeat_Held_Across_Several_Ticks_Leaves_Once()
    {
        using var rig = await Rig.StartAsync();
        await rig.AdvanceAsync(100);

        rig.HoldTheNextHeartbeat();
        await rig.AdvanceAsync(150, held: true);
        await rig.HeldAsync();
        // The ticks of 300, 400 and 500 ms each find the send path busy.
        await rig.AdvanceAsync(100, held: true);
        await rig.AdvanceAsync(100, held: true);
        await rig.AdvanceAsync(110, held: true);
        await rig.ReleaseAsync();
        rig.Accepted.Should().Equal(100, 560);

        await rig.AdvanceAsync(40);
        rig.Accepted.Should().Equal(100, 560, 600);
    }
}
