using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// FR-CO-008, FR-CO-023, #760: when a heartbeat consumer starts to monitor its producer.
/// CiA 301 v4.2.0 §7.5.2.19 starts it with the first heartbeat received; before that the state of
/// the producer is unknown and nothing is reported.
/// </summary>
/// <remarks>
/// A node with node-ID 2Ah on a scripted bus with a manual clock watches node 10h with a consumer
/// time of 100 ms. What is asserted is what the node told the application about node 10h, step
/// by step. Each step ends behind a heartbeat of node 7Eh, which nobody watches: the receive
/// path and the delivery of events keep their order, so once that heartbeat has been reported
/// everything before it has been. No assertion depends on the wall clock.
/// </remarks>
public sealed class CanOpenHeartbeatConsumerStartTests
{
    private const byte Device = 0x2A, Producer = 0x10, Witness = 0x7E;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConsumerTime = TimeSpan.FromMilliseconds(100);

    private sealed class Rig : IDisposable
    {
        private readonly ControllableBus _bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("canopen-hb-start"));
        private readonly ManualTimeSource _clock = new();
        private readonly List<string> _told = new();
        private readonly List<uint> _sent = new();
        private readonly SemaphoreSlim _fence = new(0);

        internal CanOpenNode Node { get; }

        internal Rig(CanOpenNodeOptions? options = null)
        {
            _bus.OnTransmitting = frame =>
            {
                lock (_sent) _sent.Add((uint)frame.ID);
            };
            Node = new CanOpenNode(new CanBusService(_bus), Device, options ?? new CanOpenNodeOptions(), ownsService: true, _clock);
            Node.HeartbeatTimeout += (_, e) =>
            {
                lock (_told) _told.Add($"timeout {e.ProducerNodeId:X2}h after {e.Timeout.TotalMilliseconds} ms");
            };
            Node.HeartbeatReceived += (_, e) =>
            {
                if (e.ProducerNodeId == Witness) _fence.Release();
                else lock (_told) _told.Add($"heartbeat {e.ProducerNodeId:X2}h");
            };
        }

        // What the node told the application since the last call.
        private string[] Told()
        {
            lock (_told)
            {
                var told = _told.ToArray();
                _told.Clear();
                return told;
            }
        }

        internal bool SentEmcy
        {
            get { lock (_sent) return _sent.Contains(0x080u + Device); }
        }

        private async Task SettleAsync()
        {
            await Node.PostToActorAsync(() => { });
            await Node.PostToActorAsync(() => { });
        }

        private async Task<string[]> FenceAsync()
        {
            await SettleAsync();
            using (var witness = CanFrame.Classic(0x700 + Witness, new byte[] { 0x05 })) _bus.RaiseObserved(witness, isEcho: false);
            await _fence.WaitAsync().WithTimeoutAsync(HangGuard);
            return Told();
        }

        internal async Task<string[]> AdvanceAsync(int ms)
        {
            await SettleAsync();
            _clock.Advance(TimeSpan.FromMilliseconds(ms));
            return await FenceAsync();
        }

        // A message of node 10h on 710h: its heartbeat with an NMT state, or its boot-up message.
        internal async Task<string[]> HeartbeatAsync(byte state = 0x05)
        {
            using (var frame = CanFrame.Classic(0x700 + Producer, new[] { state })) _bus.RaiseObserved(frame, isEcho: false);
            return await FenceAsync();
        }

        internal Task<string[]> DoAsync(Action<CanOpenNode> change)
        {
            change(Node);
            return FenceAsync();
        }

        public void Dispose()
        {
            Node.Dispose();
            _bus.Dispose();
        }
    }

    private const string Heard = "heartbeat 10h", TimedOut = "timeout 10h after 100 ms";

    [Fact]
    public async Task A_Producer_That_Was_Never_Heard_Is_Not_Reported()
    {
        using var rig = new Rig();
        (await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime))).Should().BeEmpty();
        (await rig.AdvanceAsync(100)).Should().BeEmpty("its state is unknown");
        (await rig.AdvanceAsync(100)).Should().BeEmpty();
        (await rig.AdvanceAsync(60_000)).Should().BeEmpty();
    }

    [Fact]
    public async Task Monitoring_Starts_With_The_First_Heartbeat()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        (await rig.AdvanceAsync(250)).Should().BeEmpty();
        (await rig.HeartbeatAsync()).Should().Equal(Heard);
        (await rig.AdvanceAsync(99)).Should().BeEmpty();
        (await rig.AdvanceAsync(1)).Should().Equal(new[] { TimedOut }, "the consumer time runs from the heartbeat, not from the registration");
    }

    [Fact]
    public async Task The_Boot_Up_Message_Is_A_First_Heartbeat()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        (await rig.HeartbeatAsync(state: 0x00)).Should().Equal(Heard);
        (await rig.AdvanceAsync(99)).Should().BeEmpty();
        (await rig.AdvanceAsync(1)).Should().Equal(TimedOut);
    }

    [Fact]
    public async Task A_Heartbeat_Before_The_Consumer_Was_Registered_Does_Not_Count()
    {
        using var rig = new Rig();
        (await rig.HeartbeatAsync()).Should().Equal(Heard);
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        (await rig.AdvanceAsync(1000)).Should().BeEmpty();
        (await rig.HeartbeatAsync()).Should().Equal(Heard);
        (await rig.AdvanceAsync(100)).Should().Equal(TimedOut);
    }

    // 1016h:01 = node 10h, 100 ms, written into the dictionary as a download does it.
    [Fact]
    public async Task A_Consumer_Written_To_1016h_Waits_For_The_First_Heartbeat_As_Well()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.ObjectDictionary.WriteUnsigned(0x1016, 0x01, 0x0010_0064));
        (await rig.AdvanceAsync(1000)).Should().BeEmpty();
        (await rig.HeartbeatAsync()).Should().Equal(Heard);
        (await rig.AdvanceAsync(100)).Should().Equal(TimedOut);
    }

    [Fact]
    public async Task A_New_Time_For_A_Producer_That_Was_Heard_Runs_From_The_Change()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        await rig.HeartbeatAsync();
        (await rig.AdvanceAsync(50)).Should().BeEmpty();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, TimeSpan.FromMilliseconds(200)));
        (await rig.AdvanceAsync(199)).Should().BeEmpty("the old time, which would have ended 50 ms after the change, is gone");
        (await rig.AdvanceAsync(1)).Should().Equal(new[] { "timeout 10h after 200 ms" },
            "a producer that falls silent at the moment of the change is reported without another heartbeat");
    }

    [Fact]
    public async Task A_New_Time_For_A_Producer_Never_Heard_Changes_Nothing()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, TimeSpan.FromMilliseconds(200)));
        (await rig.AdvanceAsync(1000)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_Consumer_Removed_And_Registered_Again_Waits_Again()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        await rig.HeartbeatAsync();
        await rig.DoAsync(node => node.RemoveHeartbeatConsumer(Producer));
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        (await rig.AdvanceAsync(1000)).Should().BeEmpty();
        (await rig.HeartbeatAsync()).Should().Equal(Heard);
        (await rig.AdvanceAsync(100)).Should().Equal(TimedOut);
    }

    [Fact]
    public async Task A_Silent_Producer_Is_Reported_Again_Every_Consumer_Time()
    {
        using var rig = new Rig();
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        await rig.HeartbeatAsync();
        (await rig.AdvanceAsync(100)).Should().Equal(TimedOut);
        (await rig.AdvanceAsync(100)).Should().Equal(TimedOut);
        (await rig.HeartbeatAsync()).Should().Equal(Heard);
        (await rig.AdvanceAsync(99)).Should().BeEmpty();
        (await rig.AdvanceAsync(1)).Should().Equal(TimedOut);
    }

    // With the EMCY for error control switched on, EMCY 8130h goes with a heartbeat timeout.
    [Fact]
    public async Task No_Emcy_And_No_Error_Bit_For_A_Producer_That_Was_Never_Heard()
    {
        using var rig = new Rig(new CanOpenNodeOptions { EmitGuardingErrorEmcy = true });
        await rig.DoAsync(node => node.AddHeartbeatConsumer(Producer, ConsumerTime));
        (await rig.AdvanceAsync(1000)).Should().BeEmpty();
        await CanOpenTransmitBarrier.DrainEmcyAsync(rig.Node);
        rig.SentEmcy.Should().BeFalse();
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0u);

        await rig.HeartbeatAsync();
        (await rig.AdvanceAsync(100)).Should().Equal(TimedOut);
        await CanOpenTransmitBarrier.DrainEmcyAsync(rig.Node);
        rig.SentEmcy.Should().BeTrue("the same device does send it once the producer was heard and then fell silent");
    }
}
