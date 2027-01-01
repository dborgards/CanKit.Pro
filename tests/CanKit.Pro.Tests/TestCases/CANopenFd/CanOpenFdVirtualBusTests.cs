using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopenFd;

// FR-COFD-001 to FR-COFD-004, NFR-010. Devices opened through the factory on the virtual adapter of
// CanKit, in CAN FD mode: the real bus service, its reader and its confirmations. What is waited
// for is an event of a device, under a hang guard that asserts nothing about time.
public class CanOpenFdVirtualBusTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static ICanBus OpenBus(string session, int channel, ChannelWorkMode workMode = ChannelWorkMode.Normal) => CanBus.Open(
        $"virtual://{session}/{channel}",
        cfg => cfg.SetProtocolMode(CanProtocolMode.CanFd).Fd(VirtualAdapterFixture.Bitrate, VirtualAdapterFixture.DataBitrate).SetWorkMode(workMode));

    // The states a device reports, and a way to wait for the n-th.
    private sealed class Heard
    {
        private readonly List<NmtState> _states = new();
        private readonly List<(int Count, TaskCompletionSource<bool> Reached)> _waiting = new();

        internal Heard(ICanOpenFdNode node) => node.NmtStateChanged += (_, state) =>
        {
            lock (_states)
            {
                _states.Add(state);
                foreach (var (count, reached) in _waiting)
                    if (_states.Count >= count) reached.TrySetResult(true);
            }
        };

        internal Task CountAsync(int count)
        {
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_states)
            {
                if (_states.Count >= count) return Task.CompletedTask;
                _waiting.Add((count, reached));
            }
            return reached.Task.WaitAsync(Guard);
        }

        internal NmtState[] States()
        {
            lock (_states) return _states.ToArray();
        }
    }

    [Fact]
    public async Task A_Manager_On_One_Channel_Starts_And_Resets_A_Device_On_Another()
    {
        string session = VirtualAdapterFixture.NewSession("canopenfd");
        using var managerBus = OpenBus(session, 0);
        using var deviceBus = OpenBus(session, 1);
        using var manager = CanOpenFd.OpenNode(managerBus, 0x01);
        using var device = CanOpenFd.OpenNode(deviceBus, 0x0A);
        var heard = new Heard(device);
        var own = new Heard(manager);

        await Task.WhenAll(manager.StartAsync(), device.StartAsync()).WaitAsync(Guard);
        device.State.Should().Be(NmtState.PreOperational);

        await manager.SendNmtCommandAsync(NmtCommand.Start);
        await heard.CountAsync(2);
        device.State.Should().Be(NmtState.Operational);

        await manager.SendNmtCommandAsync(NmtCommand.ResetNode, 0x0A);
        await heard.CountAsync(4);
        heard.States().Should().Equal(NmtState.PreOperational, NmtState.Operational, NmtState.Initializing, NmtState.PreOperational);

        // This bus hands nothing back to the manager: its own state is its local service's.
        manager.State.Should().Be(NmtState.PreOperational);
        await manager.ApplyNmtCommandAsync(NmtCommand.Start);
        manager.State.Should().Be(NmtState.Operational);
        own.States().Should().Equal(NmtState.PreOperational, NmtState.Operational);
    }

    [Fact]
    public async Task On_A_Bus_In_Echo_Mode_A_Device_Carries_Its_Own_Request_Out_Once()
    {
        // The virtual adapter hands a sender in echo mode its frame back, without a mark, and
        // the bus service confirms by acceptance there: the case a device cannot see coming.
        string session = VirtualAdapterFixture.NewSession("canopenfd-echo");
        using var bus = OpenBus(session, 0, ChannelWorkMode.Echo);
        using var node = CanOpenFd.OpenNode(bus, 0x0A);
        var heard = new Heard(node);
        await node.StartAsync().WaitAsync(Guard);

        await node.SendNmtCommandAsync(NmtCommand.ResetNode);
        await heard.CountAsync(3);
        // Behind the reset on the bus. Frames are handled in their order, so when this one has
        // been, a second reset would have shown before it.
        await node.SendNmtCommandAsync(NmtCommand.Start);
        await heard.CountAsync(4);

        heard.States().Should().Equal(NmtState.PreOperational, NmtState.Initializing, NmtState.PreOperational, NmtState.Operational);
    }

    [Fact]
    public async Task Devices_That_Share_A_Service_In_Echo_Mode_Hear_Each_Other()
    {
        string session = VirtualAdapterFixture.NewSession("canopenfd-shared");
        using var bus = OpenBus(session, 0, ChannelWorkMode.Echo);
        using var service = new CanBusService(bus);
        using var manager = CanOpenFd.OpenNode(service, 0x01);
        using var device = CanOpenFd.OpenNode(service, 0x0A, new CanOpenFdNodeOptions { BitRateSwitch = true });
        var heard = new Heard(device);
        var own = new Heard(manager);
        await Task.WhenAll(manager.StartAsync(), device.StartAsync()).WaitAsync(Guard);

        await manager.SendNmtCommandAsync(NmtCommand.Start);
        await Task.WhenAll(heard.CountAsync(2), own.CountAsync(2));
        await device.SendNmtCommandAsync(NmtCommand.Stop, 0x01);
        await own.CountAsync(3);

        heard.States().Should().Equal(NmtState.PreOperational, NmtState.Operational);
        own.States().Should().Equal(NmtState.PreOperational, NmtState.Operational, NmtState.Stopped);
    }

    [Fact]
    public void The_Factory_Refuses_What_The_Device_Refuses_And_Leaves_The_Bus_Usable()
    {
        string session = VirtualAdapterFixture.NewSession("canopenfd-refused");
        using var bus = OpenBus(session, 0);

        var withoutBus = () => CanOpenFd.OpenNode((ICanBus)null!, 0x0A);
        withoutBus.Should().Throw<ArgumentNullException>().WithParameterName("bus");
        var withoutService = () => CanOpenFd.OpenNode((ICanBusService)null!, 0x0A);
        withoutService.Should().Throw<ArgumentNullException>().WithParameterName("service");
        var outOfRange = () => CanOpenFd.OpenNode(bus, 0x80);
        outOfRange.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("nodeId");

        // The service the refused device would have owned is gone with it: the bus takes another.
        using var node = CanOpenFd.OpenNode(bus, 0x7F, new CanOpenFdNodeOptions { NetworkId = 0x12 });
        node.NodeId.Should().Be(0x7F);
        node.NetworkId.Should().Be(0x12);
        node.Options.NetworkId.Should().Be(0x12);
        node.State.Should().Be(NmtState.Initializing);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void The_Factory_Hands_The_Service_Over_Only_When_Asked_To(bool leaveOpen, int disposals)
    {
        using var service = new CANopen.Lss.LssTestService();
        using var node = CanOpenFd.OpenNode(service, 0x0A, null, leaveOpen);
        node.Options.BootUpRetryInterval.Should().Be(TimeSpan.FromSeconds(1));
        node.Dispose();
        service.Disposals.Should().Be(disposals);
    }

    [Fact]
    public void A_Device_Opened_On_A_Bus_Releases_Its_Own_Service_With_Itself_And_When_It_Is_Refused()
    {
        // What a bus service attaches to its bus tells whether it is still there.
        using var bus = ControllableBus.Plain(VirtualAdapterFixture.NewSession("canopenfd-owned"));
        int before = bus.FaultSubscriberCount;

        var refused = () => CanOpenFd.OpenNode(bus, 0x00);
        refused.Should().Throw<ArgumentOutOfRangeException>();
        bus.FaultSubscriberCount.Should().Be(before, "the service of a device that was refused is released");

        using var node = CanOpenFd.OpenNode(bus, 0x0A);
        bus.FaultSubscriberCount.Should().Be(before + 1);
        node.Dispose();
        bus.FaultSubscriberCount.Should().Be(before, "the device takes its own service with it");
    }

    // The heartbeat events a device indicates, and a way to wait for one.
    private sealed class Watched
    {
        private readonly List<CanOpenFdHeartbeatEvent> _events = new();
        private readonly List<(Func<CanOpenFdHeartbeatEvent, bool> Wanted, TaskCompletionSource<bool> Seen)> _waiting = new();

        internal Watched(ICanOpenFdNode node) => node.HeartbeatEventIndicated += (_, indicated) =>
        {
            lock (_events)
            {
                _events.Add(indicated);
                foreach (var (wanted, seen) in _waiting)
                    if (wanted(indicated)) seen.TrySetResult(true);
            }
        };

        internal Task SeenAsync(Func<CanOpenFdHeartbeatEvent, bool> wanted)
        {
            var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_events)
            {
                if (_events.Exists(indicated => wanted(indicated))) return Task.CompletedTask;
                _waiting.Add((wanted, seen));
            }
            return seen.Task.WaitAsync(Guard);
        }
    }

    // On the host's clock, so nothing here says when: the test waits for what the consumer
    // indicates, and a host that stalls can only make it indicate more.
    [Fact]
    public async Task A_Device_On_One_Channel_Watches_The_Heartbeat_Of_A_Device_On_Another()
    {
        string session = VirtualAdapterFixture.NewSession("canopenfd");
        using var producerBus = OpenBus(session, 0);
        using var consumerBus = OpenBus(session, 1);
        var producer = CanOpenFd.OpenNode(producerBus, 0x0B, new CanOpenFdNodeOptions { ProducerHeartbeatTime = TimeSpan.FromMilliseconds(20) });
        try
        {
            using var consumer = CanOpenFd.OpenNode(consumerBus, 0x0A,
                new CanOpenFdNodeOptions { HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [0x0B] = TimeSpan.FromMilliseconds(500) } });
            var watched = new Watched(consumer);
            var heartbeat = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            consumer.HeartbeatReceived += (_, received) =>
            {
                if (received == new CanOpenFdHeartbeat(0x0B, NmtState.PreOperational)) heartbeat.TrySetResult(true);
            };

            await consumer.StartAsync().WaitAsync(Guard);
            await producer.StartAsync().WaitAsync(Guard);
            await heartbeat.Task.WaitAsync(Guard);

            // The producer announces its new state, and the consumer finds it unexpected.
            await producer.ApplyNmtCommandAsync(NmtCommand.Start).WaitAsync(Guard);
            await watched.SeenAsync(static indicated => indicated is
            { NodeId: 0x0B, Status: HeartbeatEventStatus.Occurred, Reason: HeartbeatEventReason.StateChange, State: NmtState.Operational });

            // The producer is gone, and is missed.
            producer.Dispose();
            await watched.SeenAsync(static indicated => indicated is
            { NodeId: 0x0B, Status: HeartbeatEventStatus.Occurred, Reason: HeartbeatEventReason.TimeOut });
        }
        finally
        {
            producer.Dispose();
        }
    }
}
