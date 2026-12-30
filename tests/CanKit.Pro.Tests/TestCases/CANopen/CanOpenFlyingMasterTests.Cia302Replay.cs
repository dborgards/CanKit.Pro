using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.FlyingMasterRig;
using Role = CanKit.Pro.CANopen.Nmt.FlyingMasterRole;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-031. The expected wire bytes and deadlines are independent of the node's encoder and timers.
public partial class CanOpenFlyingMasterTests
{
    private static void StartCandidate(CanOpenNode node, ushort priority, int timeoutMs = 2000, uint cycleMs = 0)
    {
        Tighten(node);
        node.ObjectDictionary.WriteUnsigned(Startup, 0, SuppressSelfStart | SuppressSlaveStart);
        node.ObjectDictionary.WriteUnsigned(Timing, 6, cycleMs);
        node.StartFlyingMaster(priority, TimeSpan.FromMilliseconds(timeoutMs));
    }

    private static void CheckMaster(CanOpenNode node, Role role, byte? id, ushort? priority)
    {
        node.FlyingMasterRole.Should().Be(role);
        node.ActiveFlyingMasterNodeId.Should().Be(id);
        node.ActiveFlyingMasterPriority.Should().Be(priority);
    }

    private static string[] ElectionFrames(FrameLog log) => log.Snapshot()
        .Where(f => f.Id is 0 or 0x071 or 0x072 or 0x073 or 0x076)
        .Select(f => f.Data.Length == 0 ? $"{f.Id:X3}" : $"{f.Id:X3} {BitConverter.ToString(f.Data)}")
        .ToArray();

    private static async Task CheckAfterAsync(MasterRig rig, int ms, Role role, byte? id, ushort? priority,
        params string[] frames)
    {
        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(ms));
        ElectionFrames(rig.Log).Should().Equal(frames, "the trace must match after advancing {0} ms to {1}", ms, role);
        CheckMaster(rig.Node, role, id, priority);
    }

    [Theory]
    [InlineData(0, 16, "071 00-10")]
    [InlineData(1, 216, "071 01-10")]
    [InlineData(2, 416, "071 02-10")]
    public async Task Cia302_Unanswered_Detection(ushort priority, int slot, string claim)
    {
        using var rig = OpenMaster();
        StartCandidate(rig.Node, priority);
        await CheckAfterAsync(rig, 39, Role.Delaying, null, null);
        await CheckAfterAsync(rig, 1, Role.Detecting, null, null, "073");
        await CheckAfterAsync(rig, 19, Role.Detecting, null, null, "073");
        await CheckAfterAsync(rig, 1, Role.Delaying, null, null, "073", "000 82-00");
        await CheckAfterAsync(rig, 40, Role.Detecting, null, null, "073", "000 82-00", "073");
        await CheckAfterAsync(rig, 20, Role.Negotiating, null, null, "073", "000 82-00", "073", "072");
        await CheckAfterAsync(rig, slot - 1, Role.Negotiating, null, null, "073", "000 82-00", "073", "072");
        await CheckAfterAsync(rig, 1, Role.Active, LeftId, priority, "073", "000 82-00", "073", "072", claim);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Cia302_Queued_Send_After_Late_Claim(bool superior, bool cycle, bool reelect)
    {
        using var rig = OpenMaster();
        StartCandidate(rig.Node, 1, cycleMs: cycle ? 30u : 0u);
        Transmit(rig.Peer, 0x072);
        await CheckAfterAsync(rig, 216, Role.Active, LeftId, 1, "072", "071 01-10");

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Node.BeforeControlFrameSendForTests = id => id == (cycle ? 0x072u : 0x071u) && entered.TrySetResult(true)
            ? release.Task : Task.CompletedTask;
        try
        {
            // The held worker cannot quiesce until released. Drain just the actor in this window.
            if (cycle) rig.Clock.Advance(TimeSpan.FromMilliseconds(30));
            else Transmit(rig.Peer, 0x073);
            await entered.Task.WaitAsync(ShortTimeout);
            Transmit(rig.Peer, 0x071, superior ? (byte)0 : (byte)1, RightId);
            await rig.Witness.SettleAsync();
            if (superior) CheckMaster(rig.Node, Role.Standby, RightId, 0);
            else CheckMaster(rig.Node, Role.Active, LeftId, 1);

            if (reelect)
            {
                Transmit(rig.Peer, 0x072);
                await rig.Witness.SettleAsync();
                rig.Node.FlyingMasterRole.Should().Be(Role.Negotiating);
                rig.Clock.Advance(TimeSpan.FromMilliseconds(216));
                await rig.Witness.SettleAsync();
                CheckMaster(rig.Node, Role.Active, LeftId, 1);
            }
        }
        finally
        {
            release.TrySetResult(true);
        }

        if (reelect)
            await CheckAfterAsync(rig, 0, Role.Active, LeftId, 1, "072", "071 01-10", "073", "071 00-20", "072", "071 01-10");
        else if (cycle)
            await CheckAfterAsync(rig, 0, Role.Standby, RightId, 0, "072", "071 01-10", "071 00-20");
        else if (superior)
            await CheckAfterAsync(rig, 0, Role.Standby, RightId, 0, "072", "071 01-10", "073", "071 00-20");
        else
            await CheckAfterAsync(rig, 0, Role.Active, LeftId, 1, "072", "071 01-10", "073", "071 01-20", "071 01-10");
    }

    // The trigger is injected once on a third channel so neither candidate depends on self-reception.
    [Theory]
    [InlineData(0, 0, 16, LeftId, 0, "071 00-10")]
    [InlineData(0, 1, 16, LeftId, 0, "071 00-10")]
    [InlineData(0, 2, 16, LeftId, 0, "071 00-10")]
    [InlineData(1, 0, 32, RightId, 0, "071 00-20")]
    [InlineData(1, 1, 216, LeftId, 1, "071 01-10")]
    [InlineData(1, 2, 216, LeftId, 1, "071 01-10")]
    [InlineData(2, 0, 32, RightId, 0, "071 00-20")]
    [InlineData(2, 1, 232, RightId, 1, "071 01-20")]
    [InlineData(2, 2, 416, LeftId, 2, "071 02-10")]
    public async Task Cia302_Two_Candidates(ushort a, ushort b, int slot, byte winner, ushort priority, string claim)
    {
        string session = NewSession();
        using var pair = OpenPair(session: session);
        using var peer = Open(session, 2);
        var (clock, left, right, lw, rw, log) = pair;
        StartCandidate(left, a);
        StartCandidate(right, b);
        Transmit(peer, 0x072);
        await AdvanceAsync(clock, lw, rw, TimeSpan.FromMilliseconds(slot - 1));
        CheckMaster(left, Role.Negotiating, null, null);
        CheckMaster(right, Role.Negotiating, null, null);
        // Both log taps receive the peer's trigger. A candidate's own transmission reaches only the other tap.
        ElectionFrames(log).Should().Equal("072", "072");
        await AdvanceAsync(clock, lw, rw, TimeSpan.FromMilliseconds(1));
        CheckWinner();
        await AdvanceAsync(clock, lw, rw, TimeSpan.FromMilliseconds(433 - slot));
        CheckWinner();

        void CheckWinner()
        {
            ElectionFrames(log).Should().Equal("072", "072", claim);
            CheckMaster(left, winner == LeftId ? Role.Active : Role.Standby, winner, priority);
            CheckMaster(right, winner == RightId ? Role.Active : Role.Standby, winner, priority);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cia302_Loss_And_Warm_Takeover(bool heartbeat)
    {
        using var rig = OpenMasterLossGate(out var gate);
        StartCandidate(rig.Node, 1, timeoutMs: 100);
        await CheckAfterAsync(rig, 40, Role.Detecting, null, null, "073");
        await CheckAfterAsync(rig, 19, Role.Detecting, null, null, "073");
        Transmit(rig.Peer, 0x071, 0, RightId);
        await CheckAfterAsync(rig, 0, Role.Standby, RightId, 0, "073", "071 00-20");
        if (heartbeat)
        {
            await CheckAfterAsync(rig, 99, Role.Standby, RightId, 0, "073", "071 00-20");
            TransmitHeartbeat(rig.Peer, RightId, 5);
        }

        await CheckAfterAsync(rig, 99, Role.Standby, RightId, 0, "073", "071 00-20");
        gate.Entered.IsCompleted.Should().BeFalse();
        await CheckAfterAsync(rig, 1, Role.Detecting, null, null, "073", "071 00-20");
        gate.Entered.IsCompleted.Should().BeTrue();
        await CheckAfterAsync(rig, 300, Role.Detecting, null, null, "073", "071 00-20");
        await ReleaseHeldResetAsync(gate, rig.Node, rig.Witness);
        await CheckAfterAsync(rig, 39, Role.Delaying, null, null, "073", "071 00-20", "000 82-00");
        await CheckAfterAsync(rig, 1, Role.Detecting, null, null, "073", "071 00-20", "000 82-00", "073");
        await CheckAfterAsync(rig, 20, Role.Negotiating, null, null, "073", "071 00-20", "000 82-00", "073", "072");
        await CheckAfterAsync(rig, 215, Role.Negotiating, null, null, "073", "071 00-20", "000 82-00", "073", "072");
        await CheckAfterAsync(rig, 1, Role.Active, LeftId, 1, "073", "071 00-20", "000 82-00", "073", "072", "071 01-10");
    }

    // #760. The application watches the winner with a consumer of its own, which the standby
    // leaves in place. As a consumer of CiA 301 §7.5.2.19 it waits for the winner's first
    // heartbeat: nothing is reported while the node is still detecting. Once this node stands by,
    // it has heard the winner claim the bus, and the time runs from there, so a winner that never
    // sends a heartbeat is lost one timeout after its claim.
    [Fact]
    public async Task A_Winner_That_Never_Sends_A_Heartbeat_Is_Lost_Under_The_Applications_Own_Consumer_Too()
    {
        using var rig = OpenMasterLossGate(out var gate);
        rig.Node.AddHeartbeatConsumer(RightId, TimeSpan.FromMilliseconds(100));
        StartCandidate(rig.Node, 1, timeoutMs: 100);
        await CheckAfterAsync(rig, 40, Role.Detecting, null, null, "073");
        await CheckAfterAsync(rig, 19, Role.Detecting, null, null, "073");
        Transmit(rig.Peer, 0x071, 0, RightId);
        await CheckAfterAsync(rig, 0, Role.Standby, RightId, 0, "073", "071 00-20");

        // 59 ms after the consumer was registered. Its time has not been running since then.
        await CheckAfterAsync(rig, 99, Role.Standby, RightId, 0, "073", "071 00-20");
        gate.Entered.IsCompleted.Should().BeFalse();
        await CheckAfterAsync(rig, 1, Role.Detecting, null, null, "073", "071 00-20");
        gate.Entered.IsCompleted.Should().BeTrue();
        await ReleaseHeldResetAsync(gate, rig.Node, rig.Witness);
    }

    // Bugbot on #761. The application removes its consumer for the winner while this node stands
    // by, and registers it again. The consumer is new, and for anybody else it would wait for a
    // heartbeat; for the master this node stands by for its time starts with the registration.
    [Fact]
    public async Task A_Consumer_For_The_Winner_Written_Anew_While_Standing_By_Does_Not_Wait_For_A_Heartbeat()
    {
        using var rig = OpenMasterLossGate(out var gate);
        rig.Node.AddHeartbeatConsumer(RightId, TimeSpan.FromMilliseconds(100));
        StartCandidate(rig.Node, 1, timeoutMs: 100);
        await CheckAfterAsync(rig, 59, Role.Detecting, null, null, "073");
        Transmit(rig.Peer, 0x071, 0, RightId);
        await CheckAfterAsync(rig, 0, Role.Standby, RightId, 0, "073", "071 00-20");

        await CheckAfterAsync(rig, 60, Role.Standby, RightId, 0, "073", "071 00-20");
        rig.Node.RemoveHeartbeatConsumer(RightId);
        // Without a consumer nothing reports the winner, however long it stays silent.
        await CheckAfterAsync(rig, 500, Role.Standby, RightId, 0, "073", "071 00-20");
        rig.Node.AddHeartbeatConsumer(RightId, TimeSpan.FromMilliseconds(100));

        await CheckAfterAsync(rig, 99, Role.Standby, RightId, 0, "073", "071 00-20");
        gate.Entered.IsCompleted.Should().BeFalse();
        await CheckAfterAsync(rig, 1, Role.Detecting, null, null, "073", "071 00-20");
        gate.Entered.IsCompleted.Should().BeTrue();
        await ReleaseHeldResetAsync(gate, rig.Node, rig.Witness);
    }

    // The same without a timeout of the flying master's own: the node takes part through 1F80h
    // alone (NMT master and flying master, bits 0 and 5), so no watch is installed for it and the
    // application's consumer is the only one there is.
    [Fact]
    public async Task A_Winner_That_Never_Sends_A_Heartbeat_Is_Lost_When_Only_1F80h_Makes_The_Node_Take_Part()
    {
        using var rig = OpenMaster();
        Tighten(rig.Node);
        rig.Node.AddHeartbeatConsumer(RightId, TimeSpan.FromMilliseconds(100));
        rig.Node.ObjectDictionary.WriteUnsigned(Startup, 0, SuppressSelfStart | SuppressSlaveStart | 0x21);
        await rig.Witness.SettleAsync();
        rig.Node.FlyingMasterRole.Should().NotBe(Role.Inactive);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(59));
        await rig.Witness.SettleAsync();
        Transmit(rig.Peer, 0x071, 0, RightId);
        await rig.Witness.SettleAsync();
        CheckMaster(rig.Node, Role.Standby, RightId, 0);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(99));
        await rig.Witness.SettleAsync();
        CheckMaster(rig.Node, Role.Standby, RightId, 0);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.Witness.SettleAsync();
        rig.Node.FlyingMasterRole.Should().NotBe(Role.Standby, "the winner has been silent for the consumer time since its claim");
        rig.Node.ActiveFlyingMasterNodeId.Should().BeNull();
    }

    // Found by mutation. A node that is the active master stands by for nobody, so no watch is
    // started on its behalf: a consumer the application registers for the node's own node-ID
    // waits for a heartbeat like any other. 20 ms is shorter than any heartbeat of its own could
    // take to arrive, and the heartbeat of a third node behind the step tells that every event
    // before it has been delivered.
    [Fact]
    public async Task The_Active_Master_Starts_No_Watch_On_Itself()
    {
        using var rig = OpenMaster();
        StartCandidate(rig.Node, 1);
        Transmit(rig.Peer, 0x072);
        await CheckAfterAsync(rig, 216, Role.Active, LeftId, 1, "072", "071 01-10");

        int timeouts = 0;
        var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Node.HeartbeatTimeout += (_, _) => Interlocked.Increment(ref timeouts);
        rig.Node.HeartbeatReceived += (_, e) =>
        {
            if (e.ProducerNodeId == 0x7E) delivered.TrySetResult(true);
        };
        rig.Node.AddHeartbeatConsumer(LeftId, TimeSpan.FromMilliseconds(20));
        rig.Clock.Advance(TimeSpan.FromMilliseconds(20));
        await rig.Witness.SettleAsync();
        rig.Node.HearOnce(0x7E);
        await delivered.Task.WaitAsync(ShortTimeout);
        Volatile.Read(ref timeouts).Should().Be(0);
    }

    [Theory]
    [InlineData(0, "071 00-20", Role.Standby)]
    [InlineData(2, "071 02-20", Role.Delaying)]
    public async Task Cia302_Claim_Just_Before_Slot(byte priority, string claim, Role role)
    {
        using var rig = OpenMaster();
        StartCandidate(rig.Node, 1);
        Transmit(rig.Peer, 0x072);
        await CheckAfterAsync(rig, 215, Role.Negotiating, null, null, "072");
        Transmit(rig.Peer, 0x071, priority, RightId);
        if (role == Role.Standby)
            await CheckAfterAsync(rig, 1, role, RightId, 0, "072", claim);
        else
            await CheckAfterAsync(rig, 1, role, null, null, "072", claim, "076");
    }

    [Theory]
    [InlineData(true, "076")]
    [InlineData(false, "072")]
    public async Task Cia302_Cycle_And_Late_Winner(bool force, string request)
    {
        using var rig = OpenMaster(force ? PeriodicForceOptions() : null);
        StartCandidate(rig.Node, 1, cycleMs: 30);
        Transmit(rig.Peer, 0x072);
        await CheckAfterAsync(rig, 216, Role.Active, LeftId, 1, "072", "071 01-10");
        await CheckAfterAsync(rig, 29, Role.Active, LeftId, 1, "072", "071 01-10");
        await CheckAfterAsync(rig, 1, Role.Active, LeftId, 1, "072", "071 01-10", request);
        Transmit(rig.Peer, 0x071, 0, RightId);
        await CheckAfterAsync(rig, 0, Role.Standby, RightId, 0, "072", "071 01-10", request, "071 00-20");
        for (int i = 0; i < 3; i++)
        {
            TransmitHeartbeat(rig.Peer, RightId, 5);
            await CheckAfterAsync(rig, 80, Role.Standby, RightId, 0, "072", "071 01-10", request, "071 00-20");
        }
    }
}
