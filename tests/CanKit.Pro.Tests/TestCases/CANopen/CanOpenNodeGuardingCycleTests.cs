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
/// FR-CO-009, #767: when the polls of a node guarding consumer leave. CiA 301 v4.2.0 §7.2.8.3.2.1
/// has the NMT master poll at regular time intervals, so a poll that is handled late must not move
/// the ones after it.
/// </summary>
/// <remarks>
/// A guard time of 100 ms on a manual clock. What is asserted is every remote frame on 710h the
/// bus accepted, with the time it left at. No assertion depends on the wall clock.
/// </remarks>
public sealed class CanOpenNodeGuardingCycleTests
{
    private const byte Device = 0x11, Guarded = 0x10;
    private static readonly TimeSpan GuardTime = TimeSpan.FromMilliseconds(100);

    private sealed class Rig : IDisposable
    {
        private readonly StarvedReaderBusService _service = new();
        private readonly ManualTimeSource _clock = new();
        private readonly List<int> _polls = new();
        private int _now;

        internal CanOpenNode Node { get; }

        private Rig()
        {
            Node = new CanOpenNode(_service, Device, new CanOpenNodeOptions(), ownsService: false, _clock);
            _service.ConfirmSendAsync = (frame, _) =>
            {
                if (frame.IsRemoteFrame && frame.ID == CanOpenCobId.Heartbeat(Guarded))
                    lock (_polls) _polls.Add(Volatile.Read(ref _now));
                return Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
            };
        }

        internal static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(rig.Node);
            return rig;
        }

        // Starts guarding now. The life time is long enough to stay out of every test here.
        internal async Task GuardAsync(TimeSpan? guardTime = null)
        {
            Node.StartNodeGuardingConsumer(Guarded, guardTime ?? GuardTime, lifeTimeFactor: 255);
            await CanOpenTransmitBarrier.DrainAsync(Node);
        }

        internal async Task StopAsync()
        {
            Node.StopNodeGuardingConsumer(Guarded);
            await CanOpenTransmitBarrier.DrainAsync(Node);
        }

        // One step of the clock: everything due within it is handled at its end, as late as that is.
        internal async Task AdvanceAsync(int ms)
        {
            await Node.PostToActorAsync(() => { });
            Volatile.Write(ref _now, _now + ms);
            _clock.Advance(TimeSpan.FromMilliseconds(ms));
            await CanOpenTransmitBarrier.DrainAsync(Node);
        }

        internal int[] Polls
        {
            get { lock (_polls) return _polls.ToArray(); }
        }

        public void Dispose()
        {
            Node.Dispose();
            _service.Dispose();
        }
    }

    [Fact]
    public async Task The_First_Poll_Leaves_At_Once_And_The_Next_Every_Guard_Time()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();
        rig.Polls.Should().Equal(0);

        await rig.AdvanceAsync(99);
        rig.Polls.Should().Equal(0);
        await rig.AdvanceAsync(1);
        await rig.AdvanceAsync(100);
        await rig.AdvanceAsync(100);

        rig.Polls.Should().Equal(0, 100, 200, 300);
    }

    [Fact]
    public async Task A_Poll_Handled_Late_Does_Not_Move_The_Ones_After_It()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();
        await rig.AdvanceAsync(100);

        // The poll of 200 ms is handled at 250 ms.
        await rig.AdvanceAsync(150);
        rig.Polls.Should().Equal(0, 100, 250);

        // The next one is due at 300 ms, a guard time after 200 ms and not after 250 ms.
        await rig.AdvanceAsync(49);
        rig.Polls.Should().Equal(0, 100, 250);
        await rig.AdvanceAsync(1);
        rig.Polls.Should().Equal(0, 100, 250, 300);
        await rig.AdvanceAsync(100);
        rig.Polls.Should().Equal(0, 100, 250, 300, 400);
    }

    [Fact]
    public async Task Of_Several_Overdue_Polls_One_Is_Sent_And_The_Grid_Stays()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();
        await rig.AdvanceAsync(100);
        await rig.AdvanceAsync(100);

        // The polls of 300 and 400 ms are both overdue at 450 ms. No burst: one poll.
        await rig.AdvanceAsync(250);
        rig.Polls.Should().Equal(0, 100, 200, 450);

        await rig.AdvanceAsync(49);
        rig.Polls.Should().Equal(0, 100, 200, 450);
        await rig.AdvanceAsync(1);
        await rig.AdvanceAsync(100);
        rig.Polls.Should().Equal(0, 100, 200, 450, 500, 600);
    }

    /// <summary>A poll handled exactly one guard time late stands for the one due then.</summary>
    [Fact]
    public async Task A_Poll_Handled_A_Whole_Guard_Time_Late_Is_The_Only_One_For_That_Instant()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();

        // The poll of 100 ms is handled at 200 ms, when the next one is due as well.
        await rig.AdvanceAsync(200);
        rig.Polls.Should().Equal(0, 200);

        await rig.AdvanceAsync(100);
        rig.Polls.Should().Equal(0, 200, 300);
    }

    [Fact]
    public async Task Late_Polls_Do_Not_Add_Up()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();

        // Every other poll is handled 30 ms late, and the one after it is looked for at its own
        // time. On a cycle counted from the handling that one would be 30 ms away each time, and
        // half the polls would be missing here.
        for (int i = 0; i < 5; i++)
        {
            await rig.AdvanceAsync(130);
            await rig.AdvanceAsync(70);
        }

        rig.Polls.Should().Equal(0, 130, 200, 330, 400, 530, 600, 730, 800, 930, 1000);
    }

    [Fact]
    public async Task Starting_The_Consumer_Again_Starts_A_New_Grid()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();
        await rig.AdvanceAsync(100);

        // Started again at 130 ms: a poll at once, and the grid runs from there.
        await rig.AdvanceAsync(30);
        await rig.GuardAsync();
        rig.Polls.Should().Equal(0, 100, 130);

        await rig.AdvanceAsync(70);
        rig.Polls.Should().Equal(0, 100, 130);
        await rig.AdvanceAsync(30);
        await rig.AdvanceAsync(100);
        rig.Polls.Should().Equal(0, 100, 130, 230, 330);
    }

    [Fact]
    public async Task Another_Guard_Time_Starts_A_New_Grid_With_That_Time()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();
        await rig.AdvanceAsync(100);

        await rig.GuardAsync(TimeSpan.FromMilliseconds(40));
        await rig.AdvanceAsync(40);
        await rig.AdvanceAsync(90);
        await rig.AdvanceAsync(30);

        // 140, then the poll of 180 handled at 230 with the one of 220 skipped, then 260.
        rig.Polls.Should().Equal(0, 100, 100, 140, 230, 260);
    }

    [Fact]
    public async Task A_Stopped_Consumer_Sends_No_Overdue_Poll()
    {
        using var rig = await Rig.StartAsync();
        await rig.GuardAsync();
        await rig.AdvanceAsync(100);
        await rig.StopAsync();

        await rig.AdvanceAsync(500);

        rig.Polls.Should().Equal(0, 100);
    }
}
