using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// Observing a PDO that belongs to another node (#163): the COB-ID and the mapping are read
/// from the peer over SDO when the peer-SDO gate allows the pair. The file is used when that
/// read aborts, times out, or is refused. The bytes go to the caller's sink. This node's
/// object dictionary is left alone, and a frame that is not one of its RPDOs still is
/// (FR-CO-030).
/// </summary>
public partial class CanOpenForeignPdoObserveTests : IClassFixture<VirtualAdapterFixture>
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);

    private const byte Peer = 0x11;
    private const byte Tool = 0x01;

    private static uint Tpdo1 => 0x180 + Peer;
    private static uint Tpdo4 => 0x480 + Peer;
    private static uint Rpdo1 => 0x200 + Peer;

    private static string NewSession() => VirtualAdapterFixture.NewSession("canopen-observe");

    private static ICanBus Open(string session, int channel) => VirtualAdapterFixture.Open(session, channel);

    private static async Task WaitForStateAsync(ICanOpenNode node, NmtState state)
    {
        var deadline = DateTime.UtcNow + ShortTimeout;
        while (node.State != state)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Node 0x{node.NodeId:X2} did not reach {state}; it is in {node.State}.");
            await Task.Delay(5);
        }
    }

    private static void Settle(ICanOpenNode node)
    {
        _ = node.State;
        _ = node.State;
    }

    /// <summary>The peer the live-mapping tests reconfigure. TPDO1's file mapping is a 16-bit
    /// <c>2000h</c> plus a dummy; the test then points the live record at an 8-bit <c>2001h</c>
    /// in the slots the file already lists. TPDO4 and RPDO1 each have one listed slot whose
    /// file value is the 8-bit object.</summary>
    private static CanOpenDeviceDescription PeerFile() => CanOpenDeviceDescription.ParseEds(Eds(
        optional: @"SupportedObjects=6
1=0x1400
2=0x1600
3=0x1800
4=0x1A00
5=0x1803
6=0x1A03",
        manufacturer: @"SupportedObjects=2
1=0x2000
2=0x2001",
        sections: @"
" + Comm("1400", "$NODEID+0x200", tpdo: false) + @"
" + Map("1600", "1", "0x20010008") + @"
" + Comm("1800", "$NODEID+0x180", tpdo: true) + @"
" + Map("1A00", "2", "0x20000010", "0x00050008") + @"
" + Comm("1803", "$NODEID+0x480", tpdo: true) + @"
" + Map("1A03", "1", "0x20010008") + @"
" + Var("2000", "0x0006", "0x1234") + @"
" + Var("2001", "0x0005", "7")));

    [Fact]
    public Task Live_mapping_splits_a_peer_TPDO_and_the_local_dictionary_is_not_written()
        => LiveMappingSplitsAPeerTpdoAsync(stallTheServersDelivery: false);

    [Fact]
    public Task Live_mapping_upload_order_survives_a_delivery_stalled_behind_the_server()
        => LiveMappingSplitsAPeerTpdoAsync(stallTheServersDelivery: true);

    private static async Task LiveMappingSplitsAPeerTpdoAsync(bool stallTheServersDelivery)
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        // On the peer's bus, not a bystander's, and before the peer's node subscribes to it: this
        // test asserts the order of the uploads (see SdoTap).
        var uploads = new SdoTap(peerBus, Peer);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        // Right behind the peer's node, so it holds the 1A00:00 delivery in the window #424 raced
        // through: the peer already has the request, and the tap must already have it too.
        using var stall = stallTheServersDelivery ? new DeliveryStall(peerBus, Peer,
            hold: (0x1A00, 0x00), until: (0x1A00, 0x01)) : null;
        stall?.Watch(uploads);
        // The tool's SDO deadline on a clock nobody advances: a delivery the stall holds keeps its
        // request inside the driver call, and the thread pool takes its time to bring another
        // worker for the peer's answer. On the wall clock the deadline could expire meanwhile, and
        // a timed-out request still in the driver waits for its send outcome -- the held delivery
        // -- while ignoring the answer (OnSdoClientTimeout). Nothing here asserts a timeout.
        using var tool = new CanOpenNode(new CanBusService(toolBus), Tool, new CanOpenNodeOptions(),
            ownsService: true, new ManualTimeSource());
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(1, new PdoMapping()
            .Add(0x0005, 0x00, 8)
            .Add(0x2001, 0x00, 8));
        var sink = new ListSink();
        var background = new List<Exception>();
        tool.BackgroundExceptionOccurred += (_, ex) => background.Add(ex);

        peerBus.Transmit(CanFrame.Classic(unchecked((int)Tpdo1), new byte[] { 0x00, 0x5A, 0xFF }));
        var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tool.HeartbeatReceived += (_, e) =>
        {
            if (e.ProducerNodeId == 0x22) seen.TrySetResult(true);
        };
        peerBus.Transmit(CanFrame.Classic(unchecked((int)CanOpenCobId.Heartbeat(0x22)), new byte[] { 0x05 }));
        await seen.Task.WithTimeoutAsync(ShortTimeout);
        Settle(tool);

        tool.ObjectDictionary.ContainsIndex(0x2000).Should().BeFalse();
        tool.ObjectDictionary.ContainsIndex(0x2001).Should().BeFalse();
        tool.ObjectDictionary.ReadUnsigned(0x1001, 0x00).Should().Be(0u);
        background.Should().BeEmpty();
        tool.BindPeerDeviceDescription(Peer, file);

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x00, 0x5A, 0xFF }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Decoded.Should().BeTrue();
        result.Reason.Should().BeNull();
        result.Observations.Should().ContainSingle();
        var observation = result.Observations[0];
        observation.Kind.Should().Be(ForeignPdoKind.Tpdo);
        observation.PdoNumber.Should().Be(1);
        observation.Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        observation.SignalsWritten.Should().Be(1);
        sink.Signals.Should().ContainSingle();
        var signal = sink.Signals[0];
        signal.PeerNodeId.Should().Be(Peer);
        signal.Kind.Should().Be(ForeignPdoKind.Tpdo);
        signal.PdoNumber.Should().Be(1);
        signal.CobId.Should().Be(Tpdo1);
        signal.Index.Should().Be(0x2001);
        signal.SubIndex.Should().Be(0);
        signal.Value.Should().Equal(0x5A);
        signal.Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        tool.ObjectDictionary.ContainsIndex(0x2001).Should().BeFalse();
        background.Should().BeEmpty();

        if (stall is not null)
        {
            (await stall.Released.WithTimeoutAsync(ShortTimeout)).Should().BeTrue(
                "the stall must have held a delivery until the next request, or no interleaving was forced");
        }
        uploads.Uploads.Should().Equal(
            ((ushort)0x1800, (byte)0x01),
            ((ushort)0x1803, (byte)0x01),
            ((ushort)0x1400, (byte)0x01),
            ((ushort)0x1A00, (byte)0x00),
            ((ushort)0x1A00, (byte)0x01),
            ((ushort)0x1A00, (byte)0x02));
    }

    [Fact]
    public async Task Live_mapping_of_TPDO4_and_RPDO1_is_read_from_those_records()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(4, new PdoMapping().Add(0x2000, 0x00, 16));
        peer.ConfigureRpdo(1, new PdoMapping().Add(0x2000, 0x00, 16));
        tool.BindPeerDeviceDescription(Peer, file);

        var tpdo = new ListSink();
        var tpdoResult = await tool.ObserveForeignPdoAsync(Peer, Tpdo4, new byte[] { 0x34, 0x12 }, file, tpdo)
            .WithTimeoutAsync(ShortTimeout);
        tpdoResult.Observations.Should().ContainSingle();
        tpdoResult.Observations[0].Kind.Should().Be(ForeignPdoKind.Tpdo);
        tpdoResult.Observations[0].PdoNumber.Should().Be(4);
        tpdoResult.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        tpdo.Signals.Should().ContainSingle();
        tpdo.Signals[0].Index.Should().Be(0x2000);
        tpdo.Signals[0].Value.Should().Equal(0x34, 0x12);

        var rpdo = new ListSink();
        var rpdoResult = await tool.ObserveForeignPdoAsync(Peer, Rpdo1, new byte[] { 0x78, 0x56 }, file, rpdo)
            .WithTimeoutAsync(ShortTimeout);
        rpdoResult.Observations.Should().ContainSingle();
        rpdoResult.Observations[0].Kind.Should().Be(ForeignPdoKind.Rpdo);
        rpdoResult.Observations[0].PdoNumber.Should().Be(1);
        rpdoResult.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        rpdo.Signals[0].Index.Should().Be(0x2000);
        rpdo.Signals[0].Value.Should().Equal(0x78, 0x56);
    }

    [Fact]
    public async Task An_empty_live_mapping_is_used_and_does_not_fall_back_to_the_file()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(4, new PdoMapping());
        tool.BindPeerDeviceDescription(Peer, file);

        var sink = new ListSink();
        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo4, new byte[] { 0x11, 0x22 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Observations.Should().ContainSingle();
        result.Observations[0].Decoded.Should().BeTrue();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        result.Observations[0].SignalsWritten.Should().Be(0);
        sink.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_short_payload_against_a_live_mapping_writes_nothing()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ObjectDictionary.ReadUnsigned(0x1A00, 0x00).Should().Be(2u);
        tool.BindPeerDeviceDescription(Peer, file);

        var sink = new ListSink();
        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x11 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Decoded.Should().BeFalse();
        result.Observations.Should().ContainSingle();
        result.Observations[0].Decoded.Should().BeFalse();
        result.Observations[0].Reason.Should().Contain("payload");
        sink.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task An_SDO_abort_falls_back_to_the_mapping_in_the_EDS()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        using var peer = CanOpen.OpenNode(peerBus, Peer, MinimalEds());
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        var sink = new ListSink();

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x34, 0x12, 0x00 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Observations.Should().ContainSingle();
        result.Observations[0].Decoded.Should().BeTrue();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2000);
        sink.Signals[0].Value.Should().Equal(0x34, 0x12);
        sink.Signals[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1A00);
    }

    [Fact]
    public async Task An_SDO_timeout_falls_back_to_the_mapping_in_the_EDS()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(200) });
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(4, new PdoMapping().Add(0x2000, 0x00, 16));
        await tool.SendNmtCommandAsync(NmtCommand.Stop, Peer);
        await WaitForStateAsync(peer, NmtState.Stopped);
        tool.BindPeerDeviceDescription(Peer, file);

        var sink = new ListSink();
        var watch = Stopwatch.StartNew();
        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo4, new byte[] { 0x5A }, file, sink)
            .WithTimeoutAsync(ShortTimeout);
        watch.Stop();

        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2001);
        sink.Signals[0].Value.Should().Equal(0x5A);
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public async Task A_DCF_parameter_value_is_the_fallback_mapping()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var peer = CanOpen.OpenNode(peerBus, Peer, MinimalEds());
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        var file = CanOpenDeviceDescription.ParseDcf(Dcf());
        var sink = new ListSink();

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x34, 0x12 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2000);
        sink.Signals[0].Value.Should().Equal(0x34, 0x12);
    }

    [Fact]
    public async Task A_subindex_the_bound_description_omits_falls_back_to_the_file()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var narrow = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=2
1=0x1800
2=0x1A00",
            manufacturer: @"SupportedObjects=2
1=0x2000
2=0x2001",
            sections: Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010")
                      + Var("2000", "0x0006", "0") + Var("2001", "0x0005", "0")));
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        using var peer = CanOpen.OpenNode(peerBus, Peer, narrow);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(1, new PdoMapping().Add(0x2001, 0x00, 8).Add(0x2001, 0x00, 8));
        tool.BindPeerDeviceDescription(Peer, narrow);
        var sink = new ListSink();

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0xAB, 0xCD }, narrow, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2000);
        sink.Signals[0].Value.Should().Equal(0xAB, 0xCD);
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1A00 && pair.Sub == 0);
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1A00 && pair.Sub == 1);
        uploads.Uploads.Should().NotContain(pair => pair.Index == 0x1A00 && pair.Sub == 2);
    }

    [Fact]
    public async Task A_mapping_record_the_bound_description_omits_is_not_read_over_SDO()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        using var peer = CanOpen.OpenNode(peerBus, Peer, PeerFile());
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(1, new PdoMapping().Add(0x2001, 0x00, 8));
        var file = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=1
1=0x1800",
            manufacturer: "SupportedObjects=0",
            sections: Comm("1800", "$NODEID+0x180", tpdo: true)));
        tool.BindPeerDeviceDescription(Peer, file);
        var sink = new ListSink();

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Decoded.Should().BeFalse();
        result.Observations.Should().ContainSingle();
        result.Observations[0].Decoded.Should().BeFalse();
        result.Observations[0].Reason.Should().Contain("not in the peer description");
        sink.Signals.Should().BeEmpty();
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1800 && pair.Sub == 1);
        uploads.Uploads.Should().NotContain(pair => pair.Index == 0x1A00);
    }

    [Fact]
    public async Task A_live_COB_ID_is_used_ahead_of_the_one_in_the_file()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        const uint moved = 0x222;
        peer.ConfigureTpdo(1, new PdoMapping().Add(0x2001, 0x00, 8), cobId: moved);
        tool.BindPeerDeviceDescription(Peer, file);

        var onTheFileId = new ListSink();
        var missed = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A }, file, onTheFileId)
            .WithTimeoutAsync(ShortTimeout);
        missed.Observations.Should().BeEmpty();
        missed.Reason.Should().Contain("COB-ID");
        onTheFileId.Signals.Should().BeEmpty();

        var onTheLiveId = new ListSink();
        var hit = await tool.ObserveForeignPdoAsync(Peer, moved, new byte[] { 0x5A }, file, onTheLiveId)
            .WithTimeoutAsync(ShortTimeout);
        hit.Observations.Should().ContainSingle();
        hit.Observations[0].PdoNumber.Should().Be(1);
        hit.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        onTheLiveId.Signals.Should().ContainSingle();
        onTheLiveId.Signals[0].CobId.Should().Be(moved);
        onTheLiveId.Signals[0].Index.Should().Be(0x2001);
        onTheLiveId.Signals[0].Value.Should().Equal(0x5A);
    }

    [Fact]
    public async Task A_live_invalid_COB_ID_is_not_replaced_by_the_file()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        using var peer = CanOpen.OpenNode(peerBus, Peer);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        var file = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=2
1=0x1800
2=0x1A00",
            manufacturer: "SupportedObjects=0",
            sections: Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010")));
        tool.BindPeerDeviceDescription(Peer, file);
        var sink = new ListSink();

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x11, 0x22 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Decoded.Should().BeFalse();
        result.Observations.Should().BeEmpty();
        result.Reason.Should().Contain("COB-ID");
        sink.Signals.Should().BeEmpty();
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1800 && pair.Sub == 1);
        uploads.Uploads.Should().NotContain(pair => pair.Index == 0x1A00);
    }

    [Fact]
    public async Task An_unknown_COB_ID_and_an_invalid_PDO_are_not_decoded()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        using var peer = CanOpen.OpenNode(peerBus, Peer);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        var file = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=2
1=0x1800
2=0x1A00",
            manufacturer: "SupportedObjects=0",
            sections: Comm("1800", "0x80000191", tpdo: true) + Map("1A00", "1", "0x20000010")));
        tool.BindPeerDeviceDescription(Peer, file);
        var sink = new ListSink();

        var unknown = await tool.ObserveForeignPdoAsync(Peer, 0x192, new byte[] { 0x11, 0x22 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);
        unknown.CobId.Should().Be(0x192u);
        unknown.Decoded.Should().BeFalse();
        unknown.Observations.Should().BeEmpty();
        unknown.Reason.Should().Contain("COB-ID");

        var invalid = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x11, 0x22 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);
        invalid.Decoded.Should().BeFalse();
        invalid.Observations.Should().BeEmpty();
        sink.Signals.Should().BeEmpty();

        await tool.SdoUploadAsync(Peer, 0x1001, 0x00).WithTimeoutAsync(ShortTimeout);
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1800 && pair.Sub == 1);
        uploads.Uploads.Should().NotContain(pair => pair.Index == 0x1400);
        uploads.Uploads.Should().NotContain(pair => pair.Index == 0x1A00 || pair.Index == 0x1600);
        uploads.Uploads.Should().Contain(pair => pair.Index == 0x1001);
    }

    [Fact]
    public async Task A_file_whose_mapping_cannot_be_read_stays_undecoded_when_the_live_read_fails()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var peer = CanOpen.OpenNode(peerBus, Peer, MinimalEds());
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        var file = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=2
1=0x1800
2=0x1A00",
            manufacturer: "SupportedObjects=0",
            sections: Comm("1800", "$NODEID+0x180", tpdo: true) + @"
[1A00]
ParameterName=TPDO1 mapping
SubNumber=1
ObjectType=0x9
[1A00sub0]
ParameterName=Number of mapped objects
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue=nope
PDOMapping=0
"));
        tool.BindPeerDeviceDescription(Peer, file);
        var sink = new ListSink();

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x11, 0x22 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Decoded.Should().BeFalse();
        result.Observations.Should().ContainSingle();
        result.Observations[0].Decoded.Should().BeFalse();
        result.Observations[0].Reason.Should().Contain("could not be read");
        sink.Signals.Should().BeEmpty();
    }

    [Fact]
    public void A_signal_rejects_a_null_value()
    {
        var act = () => new ForeignPdoSignal(Peer, ForeignPdoKind.Tpdo, 1, Tpdo1, 0x2000, 0, null!,
            ForeignPdoMappingOrigin.LiveMapping);
        act.Should().Throw<ArgumentNullException>().WithParameterName("value");
    }

    [Fact]
    public async Task A_file_that_is_not_a_usable_COB_ID_or_mapping_is_not_decoded()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var peer = CanOpen.OpenNode(peerBus, Peer, MinimalEds());
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);

        async Task<ForeignPdoObserveResult> Observe(CanOpenDeviceDescription file, byte[] payload)
        {
            var sink = new ListSink();
            var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, payload, file, sink)
                .WithTimeoutAsync(ShortTimeout);
            sink.Signals.Should().BeEmpty();
            return result;
        }

        var extended = await Observe(FileWith(Comm("1800", "0x20000191", tpdo: true) + Map("1A00", "1", "0x20010008")), new byte[] { 0x5A });
        extended.Observations.Should().BeEmpty();
        extended.Reason.Should().Contain("COB-ID");

        var stray = await Observe(FileWith(Comm("1800", "0x800", tpdo: true) + Map("1A00", "1", "0x20010008")), new byte[] { 0x5A });
        stray.Observations.Should().BeEmpty();

        var restricted = await tool.ObserveForeignPdoAsync(Peer, 0x000, new byte[] { 0x5A },
            FileWith(Comm("1800", "0x000", tpdo: true) + Map("1A00", "1", "0x20010008")), new ListSink())
            .WithTimeoutAsync(ShortTimeout);
        restricted.Observations.Should().BeEmpty();
        restricted.Reason.Should().Contain("COB-ID");

        var sdoRange = await tool.ObserveForeignPdoAsync(Peer, 0x581, new byte[] { 0x5A },
            FileWith(Comm("1800", "0x581", tpdo: true) + Map("1A00", "1", "0x20010008")), new ListSink())
            .WithTimeoutAsync(ShortTimeout);
        sdoRange.Observations.Should().BeEmpty();
        sdoRange.Reason.Should().Contain("COB-ID");

        var unreadableCob = await Observe(FileWith(Comm("1800", "nope", tpdo: true) + Map("1A00", "1", "0x20010008")), new byte[] { 0x5A });
        unreadableCob.Observations.Should().BeEmpty();

        var blankCob = await Observe(FileWith(Comm("1800", "", tpdo: true) + Map("1A00", "1", "0x20010008")), new byte[] { 0x5A });
        blankCob.Observations.Should().BeEmpty();

        var missingSub = await Observe(FileWith(@"
[1800]
ParameterName=PDO communication
SubNumber=1
ObjectType=0x9
[1800sub0]
ParameterName=Highest sub-index supported
ObjectType=0x7
DataType=0x0005
AccessType=ro
DefaultValue=0
PDOMapping=0
" + Map("1A00", "1", "0x20010008")), new byte[] { 0x5A });
        missingSub.Observations.Should().BeEmpty();

        var bareCob = await Observe(FileWith(@"
[1800]
ParameterName=COB-ID
ObjectType=0x7
DataType=0x0007
AccessType=rw
DefaultValue=0x191
PDOMapping=0
" + Map("1A00", "1", "0x20010008")), new byte[] { 0x5A });
        bareCob.Observations.Should().BeEmpty();

        async Task Undecoded(string sections, string reason)
        {
            var result = await Observe(FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + sections), new byte[] { 0x5A });
            result.Observations.Should().ContainSingle();
            result.Observations[0].Decoded.Should().BeFalse();
            result.Observations[0].Reason.Should().Contain(reason);
        }

        await Undecoded("", "not in the peer description");
        await Undecoded(Map("1A00", "65", "0x20010008"), "at most 64");
        await Undecoded(Map("1A00", "2", "0x20010008"), "no sub-index 2");
        await Undecoded(Map("1A00", "1", "0x0"), "could not be read");
        await Undecoded(Map("1A00", "1", "nope"), "could not be read");
        await Undecoded(Map("1A00", "1", "0x20010041"), "length");
        await Undecoded(Map("1A00", "2", "0x20000040", "0x20010008"), "longer than 8");
        await Undecoded(@"
[1A00]
ParameterName=TPDO1 mapping
SubNumber=1
ObjectType=0x9
[1A00sub1]
ParameterName=Mapping entry 1
ObjectType=0x7
DataType=0x0007
AccessType=rw
DefaultValue=0x20010008
PDOMapping=0
", "no sub-index 0");
        await Undecoded(@"
[1A00]
ParameterName=TPDO1 mapping
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue=1
PDOMapping=0
", "no sub-index 1");

        var empty = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A },
            FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + @"
[1A00]
ParameterName=TPDO1 mapping
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue=0
PDOMapping=0
"), new ListSink()).WithTimeoutAsync(ShortTimeout);
        empty.Observations.Should().ContainSingle();
        empty.Observations[0].Decoded.Should().BeTrue();
        empty.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        empty.Observations[0].SignalsWritten.Should().Be(0);
    }

    [Fact]
    public async Task A_live_read_that_is_not_a_usable_COB_ID_or_mapping_falls_back_to_the_file()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var responder = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        byte[]? cob = null;
        string mapping = "ok";
        using var server = new ScriptedUploadServer(responder, Peer, (index, sub) =>
        {
            if (index is >= 0x1400 and <= 0x1403 or >= 0x1800 and <= 0x1803)
            {
                if (index == 0x1800 && sub == 1 && cob is not null) return cob;
                return null;
            }
            if (index != 0x1A00) return null;
            return mapping switch
            {
                "short-count" => sub == 0 ? Array.Empty<byte>() : null,
                "wide-count" => sub == 0 ? new byte[] { 9 } : null,
                "short-entry" => sub == 0 ? new byte[] { 1 } : new byte[] { 0x08 },
                "zero-entry" => sub == 0 ? new byte[] { 1 } : new byte[4],
                "invalid-length" => sub == 0 ? new byte[] { 1 } : U32(0x20010041),
                "too-long" => sub switch
                {
                    0 => new byte[] { 2 },
                    1 => U32(0x20000040),
                    _ => U32(0x20010008),
                },
                "abort-entry" => sub == 0 ? new byte[] { 1 } : null,
                // Exact widths: sub-index 00h is UNSIGNED8, a slot UNSIGNED32 — neither is cut.
                "two-byte-count" => sub == 0 ? new byte[] { 1, 0 } : U32(0x20010008),
                "five-byte-entry" => sub == 0 ? new byte[] { 1 } : new byte[] { 0x08, 0x00, 0x01, 0x20, 0x00 },
                "three-byte-entry" => sub == 0 ? new byte[] { 1 } : new byte[] { 0x08, 0x00, 0x01 },
                _ => null,
            };
        });

        async Task<ForeignPdoObserveResult> Observe(string mode, byte[]? liveCob = null)
        {
            mapping = mode;
            cob = liveCob;
            var sink = new ListSink();
            return await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A, 0x00, 0x00 }, file, sink)
                .WithTimeoutAsync(ShortTimeout);
        }

        var extended = await Observe("ok", U32(0x20000191));
        extended.Observations.Should().BeEmpty();

        var stray = await Observe("ok", U32(0x800));
        stray.Observations.Should().BeEmpty();

        var shortCob = await Observe("ok", new byte[] { 0x91 });
        shortCob.Observations.Should().ContainSingle();
        shortCob.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        shortCob.Observations[0].Decoded.Should().BeTrue();

        foreach (var mode in new[] { "short-count", "wide-count", "short-entry", "zero-entry", "invalid-length", "too-long", "abort-entry",
                     "two-byte-count", "five-byte-entry", "three-byte-entry" })
        {
            var result = await Observe(mode);
            result.Observations.Should().ContainSingle();
            result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription, mode);
            result.Observations[0].Decoded.Should().BeTrue(mode);
        }

        cob = U32(0x000);
        var restrictedSink = new ListSink();
        var restricted = await tool.ObserveForeignPdoAsync(Peer, 0x000, new byte[] { 0x5A, 0x00, 0x00 },
            FileWith(Comm("1800", "0x000", tpdo: true) + Map("1A00", "1", "0x20010008")), restrictedSink)
            .WithTimeoutAsync(ShortTimeout);
        restricted.Observations.Should().BeEmpty();
        restrictedSink.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task Overlapping_observations_of_one_peer_both_read_the_live_mapping()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        // The first observation's upload is held on the scripted server below, and on the wall
        // clock the tool's SDO timeout (1 s by default) ran during the hold: a host stalled past
        // it turned the first snapshot into the file's (#362). On a clock nobody moves the
        // timeout cannot elapse, however long the hold takes.
        using var tool = new CanOpenNode(new CanBusService(toolBus), Tool, new CanOpenNodeOptions(),
            ownsService: true, timeSource: new ManualTimeSource());
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var entered = new SemaphoreSlim(0, 1);
        using var release = new ManualResetEventSlim();
        var held = 0;
        using var server = new ScriptedUploadServer(responder, Peer, (index, sub) =>
        {
            if (index == 0x1800 && sub == 1 && System.Threading.Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.Release();
                release.Wait();
            }
            if (index is >= 0x1400 and <= 0x1403 or >= 0x1800 and <= 0x1803)
                return index == 0x1800 && sub == 1 ? U32(Tpdo1) : null;
            if (index != 0x1A00) return null;
            return sub == 0 ? new byte[] { 1 } : U32(0x20010008);
        });

        var firstSink = new ListSink();
        var secondSink = new ListSink();
        try
        {
            var first = tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A }, file, firstSink);
            entered.Wait(ShortTimeout).Should().BeTrue();
            // The call runs synchronously up to its first wait, which is the per-peer queue while the
            // first observation holds it; without that queue it would take the peer's busy SDO
            // channel right here, be refused, and complete from the file. So when it returns, the
            // overlap under test has happened -- no sleep is needed to let it queue.
            var second = tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0xA5 }, file, secondSink);
            second.IsCompleted.Should().BeFalse("the second observation waits for the first");
            release.Set();

            var firstResult = await first.WithTimeoutAsync(ShortTimeout);
            var secondResult = await second.WithTimeoutAsync(ShortTimeout);
            firstResult.Observations.Should().ContainSingle();
            firstResult.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
            firstSink.Signals.Should().ContainSingle();
            firstSink.Signals[0].Value.Should().Equal(0x5A);
            secondResult.Observations.Should().ContainSingle();
            secondResult.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
            secondSink.Signals.Should().ContainSingle();
            secondSink.Signals[0].Value.Should().Equal(0xA5);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task The_payload_is_copied_before_the_live_read_waits()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var entered = new SemaphoreSlim(0, 1);
        using var release = new SemaphoreSlim(0, 1);
        var held = 0;
        using var server = new ScriptedUploadServer(responder, Peer, (index, sub) =>
        {
            if (index == 0x1800 && sub == 1 && Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.Release();
                release.Wait(ShortTimeout);
            }
            if (index is >= 0x1400 and <= 0x1403 or >= 0x1800 and <= 0x1803)
                return index == 0x1800 && sub == 1 ? U32(Tpdo1) : null;
            if (index != 0x1A00) return null;
            return sub == 0 ? new byte[] { 1 } : U32(0x20010008);
        });

        var bytes = new byte[] { 0x5A };
        var sink = new ListSink();
        var pending = tool.ObserveForeignPdoAsync(Peer, Tpdo1, bytes, file, sink);
        entered.Wait(ShortTimeout).Should().BeTrue();
        bytes[0] = 0xFF;
        release.Release();

        var result = await pending.WithTimeoutAsync(ShortTimeout);
        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Value.Should().Equal(0x5A);
    }

    [Fact]
    public async Task A_cancelled_live_read_is_not_replaced_by_the_file()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var entered = new SemaphoreSlim(0, 1);
        using var release = new SemaphoreSlim(0, 1);
        var held = 0;
        using var server = new ScriptedUploadServer(responder, Peer, (index, sub) =>
        {
            if (index == 0x1800 && sub == 1 && Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.Release();
                release.Wait(ShortTimeout);
            }
            if (index is >= 0x1400 and <= 0x1403 or >= 0x1800 and <= 0x1803)
                return index == 0x1800 && sub == 1 ? U32(Tpdo1) : null;
            if (index != 0x1A00) return null;
            return sub == 0 ? new byte[] { 1 } : U32(0x20010008);
        });

        using var cancel = new CancellationTokenSource();
        var sink = new ListSink();
        var pending = tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A }, file, sink, cancel.Token);
        entered.Wait(ShortTimeout).Should().BeTrue();
        cancel.Cancel();
        Func<Task> wait = async () => await pending.WithTimeoutAsync(ShortTimeout);
        try
        {
            await wait.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            release.Release();
        }

        sink.Signals.Should().BeEmpty();

        var again = new ListSink();
        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0xA5 }, file, again)
            .WithTimeoutAsync(ShortTimeout);
        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        again.Signals.Should().ContainSingle();
        again.Signals[0].Value.Should().Equal(0xA5);
    }

    [Fact]
    public void A_transport_failure_is_a_failed_live_read_and_an_unrelated_exception_is_not()
    {
        // A failed transmit is reported on BackgroundExceptionOccurred. The SDO client then
        // times out as SdoAbortException, so ObserveForeignPdoAsync never sees
        // CanOpenTransportException. The filter still treats that exception as a failed live
        // read, and it is invoked here because no upload throws it.
        LiveReadUnavailable(new CanOpenTransportException("tx failed")).Should().BeTrue();
        LiveReadUnavailable(new OperationCanceledException()).Should().BeFalse();
        LiveReadUnavailable(new ObjectDisposedException(nameof(CanOpenNode))).Should().BeFalse();
    }

    [Fact]
    public async Task Disposing_the_node_mid_observation_throws_and_does_not_fall_back_to_the_file()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var observer = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer, (_, _) => null,
            suppress: (index, sub) => index == 0x1800 && sub == 0x01);
        var uploads = new SdoTap(observer, Peer);
        var sink = new ListSink();

        var pending = tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x34, 0x12, 0x00 }, file, sink);
        await uploads.Recorded((0x1800, 0x01)).WithTimeoutAsync(ShortTimeout);
        tool.Dispose();

        Func<Task> wait = () => pending.WithTimeoutAsync(ShortTimeout);
        await wait.Should().ThrowAsync<ObjectDisposedException>();
        sink.Signals.Should().BeEmpty("the file's mapping must not stand in for a node that is gone");
    }

    /// <summary>After a timeout no upload of the observation asks the peer, so no failing request
    /// notices a node disposed meanwhile. Each upload asks the node first: the observation ends
    /// with the node's exception, and the file's mapping does not stand in for it.</summary>
    [Fact]
    public async Task Disposing_the_node_after_a_timeout_mid_observation_throws_and_does_not_fall_back_to_the_file()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var observer = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(200) });
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer, (_, _) => null,
            suppress: (index, sub) => index == 0x1800 && sub == 0x01);
        var uploads = new SdoTap(observer, Peer);
        var matched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((CanOpenNode)tool).AfterPdoMatchForTests = () =>
        {
            // The COB-ID came from the file after the timeout; the mapping reads come next.
            matched.TrySetResult(true);
            return resume.Task;
        };
        var sink = new ListSink();

        var pending = tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x34, 0x12, 0x00 }, file, sink);
        await matched.Task.WithTimeoutAsync(ShortTimeout);
        tool.Dispose();
        resume.TrySetResult(true);

        Func<Task> wait = () => pending.WithTimeoutAsync(ShortTimeout);
        await wait.Should().ThrowAsync<ObjectDisposedException>();
        sink.Signals.Should().BeEmpty("the file's mapping must not stand in for a node that is gone");
        uploads.Uploads.Should().Equal(new[] { ((ushort)0x1800, (byte)0x01) }, "after the timeout no upload asks the peer");
    }

    /// <summary>Once the reads are done and the first signal is in the sink, the observation is
    /// delivered: a token the sink cancels from inside <c>Write</c> does not turn it into an
    /// exception. RPDO1 listens on TPDO1's COB-ID here, so the frame matches two records, and both
    /// mappings are read before the first signal is written. Nothing is bound, so the gate refuses
    /// every live read and both come from the file.</summary>
    [Fact]
    public async Task A_sink_that_cancels_on_its_first_write_gets_every_matching_PDO_delivered()
    {
        var session = NewSession();
        using var toolBus = Open(session, 1);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        var file = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=4
1=0x1400
2=0x1600
3=0x1800
4=0x1A00",
            manufacturer: @"SupportedObjects=2
1=0x2000
2=0x2001",
            sections: @"
" + Comm("1400", "$NODEID+0x180", tpdo: false) + @"
" + Map("1600", "1", "0x20010008") + @"
" + Comm("1800", "$NODEID+0x180", tpdo: true) + @"
" + Map("1A00", "2", "0x20000010", "0x00050008") + @"
" + Var("2000", "0x0006", "0x1234") + @"
" + Var("2001", "0x0005", "7")));
        using var cancellation = new CancellationTokenSource();
        var sink = new CancellingSink(cancellation);

        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x34, 0x12, 0x00 }, file, sink,
            cancellation.Token).WithTimeoutAsync(ShortTimeout);

        cancellation.IsCancellationRequested.Should().BeTrue();
        result.Observations.Select(o => (o.Kind, o.PdoNumber)).Should().Equal((ForeignPdoKind.Tpdo, 1), (ForeignPdoKind.Rpdo, 1));
        result.Observations.Should().OnlyContain(o => o.Decoded && o.Origin == ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Select(s => (s.Kind, s.Index)).Should().Equal((ForeignPdoKind.Tpdo, (ushort)0x2000), (ForeignPdoKind.Rpdo, (ushort)0x2001));
        sink.Signals[0].Value.Should().Equal(0x34, 0x12);
        sink.Signals[1].Value.Should().Equal(0x34);
    }

    [Fact]
    public async Task An_SDO_already_in_flight_falls_back_to_the_file_instead_of_throwing()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var observer = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer, (_, _) => null, (index, _) => index == 0x1001);
        var uploads = new SdoTap(observer, Peer);
        using var cancel = new CancellationTokenSource();
        var pending = tool.SdoUploadAsync(Peer, 0x1001, 0x00, cancel.Token);

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (!uploads.Uploads.Any(pair => pair.Index == 0x1001))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the in-flight upload was not sent");
            await Task.Delay(5);
        }

        var sink = new ListSink();
        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x34, 0x12, 0x00 }, file, sink)
            .WithTimeoutAsync(ShortTimeout);
        cancel.Cancel();

        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        result.Observations[0].Decoded.Should().BeTrue();
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2000);
        Func<Task> wait = () => pending;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>#295: the live reads of one observation are one snapshot of the peer. A public
    /// SDO call of this node to the peer that cuts in between the COB-ID match and the mapping
    /// read is refused as in flight — the observer holds the peer's SDO channel for the whole
    /// snapshot — instead of taking the channel and turning the mapping into the file's, which
    /// would combine a live COB-ID with the file's mapping.</summary>
    [Fact]
    public async Task A_call_cutting_in_mid_snapshot_is_refused_and_the_snapshot_stays_live()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer, (index, sub) =>
        {
            if (index is >= 0x1400 and <= 0x1403 or >= 0x1800 and <= 0x1803)
                return index == 0x1800 && sub == 1 ? U32(Tpdo1) : null;
            if (index != 0x1A00) return null;
            return sub == 0 ? new byte[] { 1 } : U32(0x20010008);
        }, suppress: (index, _) => index == 0x1000); // a call that gets through would stay in flight

        Task<byte[]>? cutIn = null;
        ((CanOpenNode)tool).AfterPdoMatchForTests = () =>
        {
            // Between the observer's COB-ID reads and its mapping reads.
            cutIn = tool.SdoUploadAsync(Peer, 0x1000, 0x00);
            return Task.CompletedTask;
        };
        var sink = new ListSink();
        var result = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A }, file, sink)
            .WithTimeoutAsync(ShortTimeout);

        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping,
            "the observer held the channel; the call cutting in did not take it");
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2001);
        cutIn.Should().NotBeNull();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => cutIn!.WithTimeoutAsync(ShortTimeout));
        refused.Message.Should().Contain("already in flight");
        ((CanOpenNode)tool).PeerSdoChannelIsFreeForTests(Peer).Should().BeTrue("the observer released the channel");
    }

    [Fact]
    public async Task Observe_rejects_a_missing_file_a_missing_sink_and_a_payload_that_is_not_a_PDO()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var tool = CanOpen.OpenNode(bus, Tool);
        var file = MinimalEds();
        var sink = new ListSink();

        var missingFile = () => tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x11 }, null!, sink);
        var missingSink = () => tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x11 }, file, null!);
        var badNode = () => tool.ObserveForeignPdoAsync(0, Tpdo1, new byte[] { 0x11 }, file, sink);
        var badCob = () => tool.ObserveForeignPdoAsync(Peer, 0x800, new byte[] { 0x11 }, file, sink);
        var longPayload = () => tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[9], file, sink);

        await missingFile.Should().ThrowAsync<ArgumentNullException>();
        await missingSink.Should().ThrowAsync<ArgumentNullException>();
        await badNode.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await badCob.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await longPayload.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private static CanOpenDeviceDescription MinimalEds() => CanOpenDeviceDescription.ParseEds(Eds(
        optional: "SupportedObjects=0",
        manufacturer: "SupportedObjects=0",
        sections: ""));

    private static string Dcf() => @"
[FileInfo]
FileName=peer.dcf
FileVersion=1
FileRevision=0
EDSVersion=4.0
Description=peer
CreationTime=10:00AM
CreationDate=09-26-2026
CreatedBy=CanKit.Pro tests
LastEDS=peer.eds

[DeviceComissioning]
NodeID=17
NodeName=peer
Baudrate=500
NetNumber=1
NetworkName=test
CANopenManager=0
" + DeviceInfo + @"
[OptionalObjects]
SupportedObjects=2
1=0x1800
2=0x1A00

[ManufacturerObjects]
SupportedObjects=0
" + Comm("1800", "$NODEID+0x180", tpdo: true) + @"
[1A00]
ParameterName=TPDO1 mapping
SubNumber=2
ObjectType=0x9
[1A00sub0]
ParameterName=Number of mapped objects
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue=1
ParameterValue=1
PDOMapping=0
[1A00sub1]
ParameterName=Mapping entry 1
ObjectType=0x7
DataType=0x0007
AccessType=rw
DefaultValue=0x20010008
ParameterValue=0x20000010
PDOMapping=0
";

    private static string Eds(string optional, string manufacturer, string sections) => @"
[FileInfo]
FileName=peer.eds
FileVersion=1
FileRevision=0
EDSVersion=4.0
Description=peer
CreationTime=10:00AM
CreationDate=09-26-2026
CreatedBy=CanKit.Pro tests
" + DeviceInfo + @"
[MandatoryObjects]
SupportedObjects=3
1=0x1000
2=0x1001
3=0x1018

[1000]
ParameterName=Device type
ObjectType=0x7
DataType=0x0007
AccessType=ro
DefaultValue=0
PDOMapping=0

[1001]
ParameterName=Error register
ObjectType=0x7
DataType=0x0005
AccessType=ro
DefaultValue=0
PDOMapping=0

[1018]
ParameterName=Identity
SubNumber=2
ObjectType=0x9

[1018sub0]
ParameterName=Highest sub-index supported
ObjectType=0x7
DataType=0x0005
AccessType=ro
DefaultValue=1
PDOMapping=0

[1018sub1]
ParameterName=Vendor-ID
ObjectType=0x7
DataType=0x0007
AccessType=ro
DefaultValue=0
PDOMapping=0

[OptionalObjects]
" + optional + @"

[ManufacturerObjects]
" + manufacturer + @"
" + sections;

    private const string DeviceInfo = @"
[DeviceInfo]
VendorName=CanKit.Pro
VendorNumber=0x100
ProductName=Peer
ProductNumber=1
RevisionNumber=1
OrderCode=P
BaudRate_500=1
SimpleBootUpMaster=0
SimpleBootUpSlave=1
Granularity=8
DynamicChannelsSupported=0
GroupMessaging=0
NrOfRXPDO=4
NrOfTXPDO=4
LSS_Supported=0
";

    private static string Comm(string index, string cobId, bool tpdo)
    {
        if (!tpdo)
        {
            return $@"
[{index}]
ParameterName=PDO communication
SubNumber=3
ObjectType=0x9
[{index}sub0]
ParameterName=Highest sub-index supported
ObjectType=0x7
DataType=0x0005
AccessType=ro
DefaultValue=2
PDOMapping=0
[{index}sub1]
ParameterName=COB-ID
ObjectType=0x7
DataType=0x0007
AccessType=rw
DefaultValue={cobId}
PDOMapping=0
[{index}sub2]
ParameterName=Transmission type
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue=254
PDOMapping=0
";
        }
        return $@"
[{index}]
ParameterName=PDO communication
SubNumber=6
ObjectType=0x9
[{index}sub0]
ParameterName=Highest sub-index supported
ObjectType=0x7
DataType=0x0005
AccessType=ro
DefaultValue=5
PDOMapping=0
[{index}sub1]
ParameterName=COB-ID
ObjectType=0x7
DataType=0x0007
AccessType=rw
DefaultValue={cobId}
PDOMapping=0
[{index}sub2]
ParameterName=Transmission type
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue=254
PDOMapping=0
[{index}sub3]
ParameterName=Inhibit time
ObjectType=0x7
DataType=0x0006
AccessType=rw
DefaultValue=0
PDOMapping=0
[{index}sub5]
ParameterName=Event timer
ObjectType=0x7
DataType=0x0006
AccessType=rw
DefaultValue=0
PDOMapping=0
";
    }

    private static string Map(string index, string count, params string[] entries)
    {
        var text = new StringBuilder($@"
[{index}]
ParameterName=PDO mapping
SubNumber={entries.Length + 1}
ObjectType=0x9
[{index}sub0]
ParameterName=Number of mapped objects
ObjectType=0x7
DataType=0x0005
AccessType=rw
DefaultValue={count}
PDOMapping=0
");
        for (int i = 0; i < entries.Length; i++)
        {
            text.Append($@"
[{index}sub{i + 1}]
ParameterName=Mapping entry {i + 1}
ObjectType=0x7
DataType=0x0007
AccessType=rw
DefaultValue={entries[i]}
PDOMapping=0
");
        }
        return text.ToString();
    }

    private static CanOpenDeviceDescription FileWith(string sections)
    {
        bool mapping = sections.Contains("[1A00]", StringComparison.Ordinal);
        return CanOpenDeviceDescription.ParseEds(Eds(
            optional: mapping
                ? @"SupportedObjects=2
1=0x1800
2=0x1A00"
                : @"SupportedObjects=1
1=0x1800",
            manufacturer: "SupportedObjects=0",
            sections: sections));
    }

    private static byte[] U32(uint value)
        => new[] { (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24) };

    /// <summary><see cref="CanOpenNode"/> decides a failed live read with a private predicate.
    /// The transport arm cannot be reached through <c>SdoUploadAsync</c>.</summary>
    private static bool LiveReadUnavailable(Exception ex)
    {
        var method = typeof(CanOpenNode).GetMethod("IsLiveReadUnavailable",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();
        return (bool)method!.Invoke(null, new object[] { ex })!;
    }

    /// <summary>Answers SDO uploads for one server. A null payload is an abort. An empty payload
    /// is a segmented upload of no bytes. Anything else is an expedited upload of those bytes.</summary>
    private sealed class ScriptedUploadServer : IDisposable
    {
        private readonly ICanBus _bus;
        private readonly byte _server;
        private readonly Func<ushort, byte, byte[]?> _answer;
        private readonly Func<ushort, byte, bool>? _suppress;
        private readonly EventHandler<CanKit.Abstractions.API.Common.Definitions.CanReceiveDataView> _onFrame;

        public ScriptedUploadServer(ICanBus bus, byte server, Func<ushort, byte, byte[]?> answer,
            Func<ushort, byte, bool>? suppress = null)
        {
            _bus = bus;
            _server = server;
            _answer = answer;
            _suppress = suppress;
            _onFrame = OnFrame;
            _bus.FrameObserved += _onFrame;
        }

        public void Dispose() => _bus.FrameObserved -= _onFrame;

        private void OnFrame(object? sender, CanKit.Abstractions.API.Common.Definitions.CanReceiveDataView e)
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame || frame.IsRemoteFrame || (uint)frame.ID != CanOpenCobId.SdoRx(_server)) return;
            var data = frame.Data.ToArray();
            if (data.Length < 1) return;
            if ((data[0] & ~SdoFrames.ToggleBit) == SdoFrames.CcsUploadSegmentBase)
            {
                var pending = _segmentData;
                _segmentData = null;
                Reply(pending is null ? EmptySegment(data[0]) : LastSegment(data[0], pending));
                return;
            }
            if (data[0] != SdoFrames.CcsUploadInit || data.Length < 4) return;
            var index = (ushort)(data[1] | (data[2] << 8));
            var sub = data[3];
            if (_suppress?.Invoke(index, sub) == true) return;
            var payload = _answer(index, sub);
            if (payload is null)
                Reply(SdoFrames.BuildAbort(index, sub, (uint)SdoAbortCode.ObjectDoesNotExist));
            else if (payload.Length == 0)
                Reply(SegmentedEmptyInit(index, sub));
            else if (payload.Length > 4)
            {
                // Segmented, size indicated, one segment of up to seven bytes.
                _segmentData = payload;
                Reply(new byte[] { 0x41, (byte)index, (byte)(index >> 8), sub, (byte)payload.Length, 0, 0, 0 });
            }
            else
                Reply(Expedited(index, sub, payload));
        }

        private byte[]? _segmentData;

        private static byte[] LastSegment(byte request, byte[] payload)
        {
            byte toggle = (byte)(request & SdoFrames.ToggleBit);
            var buf = new byte[8];
            buf[0] = (byte)(SdoFrames.ContinueBit | ((7 - payload.Length) << 1) | toggle);
            payload.CopyTo(buf, 1);
            return buf;
        }

        private void Reply(byte[] data)
            => _bus.Transmit(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(_server)), data));

        private static byte[] Expedited(ushort index, byte sub, byte[] payload)
        {
            int unused = 4 - payload.Length;
            var buf = new byte[8];
            buf[0] = (byte)(SdoFrames.ScsUploadInitExpeditedBase | ((unused & 0x03) << 2) | 0x03);
            buf[1] = (byte)index;
            buf[2] = (byte)(index >> 8);
            buf[3] = sub;
            payload.CopyTo(buf, 4);
            return buf;
        }

        private static byte[] SegmentedEmptyInit(ushort index, byte sub)
            => new byte[] { 0x40, (byte)index, (byte)(index >> 8), sub, 0, 0, 0, 0 };

        private static byte[] EmptySegment(byte request)
        {
            byte toggle = (byte)(request & SdoFrames.ToggleBit);
            return new byte[] { (byte)(SdoFrames.ContinueBit | (7 << 1) | toggle), 0, 0, 0, 0, 0, 0, 0 };
        }
    }

    private static string Var(string index, string dataType, string value) => $@"
[{index}]
ParameterName=Object {index}
ObjectType=0x7
DataType={dataType}
AccessType=rw
DefaultValue={value}
PDOMapping=1
";

    private sealed class ListSink : IForeignPdoSink
    {
        public List<ForeignPdoSignal> Signals { get; } = new();

        public void Write(ForeignPdoSignal signal) => Signals.Add(signal);
    }

    private sealed class CancellingSink : IForeignPdoSink
    {
        private readonly CancellationTokenSource _cancellation;

        public CancellingSink(CancellationTokenSource cancellation) => _cancellation = cancellation;

        public List<ForeignPdoSignal> Signals { get; } = new();

        public void Write(ForeignPdoSignal signal)
        {
            Signals.Add(signal);
            _cancellation.Cancel();
        }
    }

    /// <summary>SDO upload initiates addressed to one server, in the order the tapped bus saw them.</summary>
    /// <remarks>
    /// <para>That is the order they were sent in only on a bus that takes part in the exchange. The
    /// Virtual hub hands one frame to its targets one after another on the sender's thread, with
    /// nothing holding the targets together; between the server's bus and a bystander's the sender
    /// can be preempted, the server answers, and the next request — sent only after that answer —
    /// reaches the bystander first. Tap the server's bus for an ordered assertion (#321), and for
    /// any other assertion made once an exchange is over (#569): the client goes on as soon as the
    /// answer comes, whether or not its request has reached the bystander yet, so the sender can
    /// still be preempted short of the bystander when the observation completes and the test reads
    /// the tap. A bystander is fine only for waiting until a request appears.</para>
    /// <para>On the server's bus, too, only if the tap is created before the server's node is
    /// opened on it (#424). A bus raises <c>FrameObserved</c> to its handlers in subscription order
    /// on the delivering thread, again with nothing holding them together: subscribed after the
    /// node, the tap can be preempted after the server has the request and answered it, and the
    /// next request, delivered on another thread, is recorded first. Subscribed ahead of it, the
    /// tap records each request before the server can answer it, so before the next one exists.
    /// <see cref="DeliveryStall"/> forces exactly that preemption.</para>
    /// </remarks>
    private sealed class SdoTap
    {
        private readonly List<(ushort Index, byte Sub)> _uploads = new();
        private readonly object _gate = new();
        private readonly List<((ushort Index, byte Sub) Upload, TaskCompletionSource<bool> Seen)> _awaited = new();

        public SdoTap(ICanBus bus, byte server)
        {
            uint cobId = CanOpenCobId.SdoRx(server);
            bus.FrameObserved += (_, e) =>
            {
                var frame = e.CanFrame;
                if (frame.IsExtendedFrame || frame.IsRemoteFrame || (uint)frame.ID != cobId) return;
                var data = frame.Data.ToArray();
                if (data.Length < 4 || data[0] != 0x40) return;
                var index = (ushort)(data[1] | (data[2] << 8));
                lock (_gate)
                {
                    _uploads.Add((index, data[3]));
                    var upload = (index, data[3]);
                    foreach (var awaited in _awaited.Where(a => a.Upload == upload))
                        awaited.Seen.TrySetResult(true);
                }
            };
        }

        public (ushort Index, byte Sub)[] Uploads
        {
            get
            {
                lock (_gate) return _uploads.ToArray();
            }
        }

        /// <summary>Completes once the tap has recorded <paramref name="upload"/> -- at once if
        /// it already has.</summary>
        public Task Recorded((ushort Index, byte Sub) upload)
        {
            lock (_gate)
            {
                if (_uploads.Contains(upload)) return Task.CompletedTask;
                var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _awaited.Add((upload, seen));
                return seen.Task;
            }
        }
    }

    /// <summary>Holds one SDO request's delivery on the thread delivering it -- after the
    /// handlers subscribed before this one, before those subscribed after it -- until the tap has
    /// recorded a named later request, the one the client sends only after the server's answer. That forces the interleaving behind #424 instead of waiting for
    /// the scheduler to produce it: the server, subscribed earlier, has the request and answers it
    /// while the delivery is held, and the client's next request, delivered on another thread,
    /// reaches the tap first unless the tap was subscribed ahead of the server.</summary>
    private sealed class DeliveryStall : IDisposable
    {
        private readonly ICanBus _bus;
        private readonly uint _cobId;
        private readonly (ushort Index, byte Sub) _hold;
        private readonly (ushort Index, byte Sub) _until;
        private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private SdoTap? _tap;
        private int _armed = 1;

        /// <summary>Holds the delivery of <paramref name="hold"/> until the tap has recorded
        /// <paramref name="until"/>. A named request rather than "the next one": where this thread
        /// is descheduled before it starts waiting, the rest of the exchange may be over, and there
        /// is no next request left to wait for (Codex on #439).</summary>
        public DeliveryStall(ICanBus bus, byte server, (ushort Index, byte Sub) hold, (ushort Index, byte Sub) until)
        {
            _bus = bus;
            _cobId = CanOpenCobId.SdoRx(server);
            _hold = hold;
            _until = until;
            bus.FrameObserved += OnFrame;
        }

        /// <summary>Completes when the held delivery is let go: true if the tap's
        /// recording the awaited request released it, false if the hang guard ran out first, i.e.
        /// no interleaving was forced. A task rather than a flag, because the delivering thread
        /// sets it after the wait, and the test can get there first.</summary>
        public Task<bool> Released => _released.Task;

        /// <summary>The tap whose recording of the awaited request releases the held delivery. Set apart from the
        /// constructor so that where this stall subscribes does not depend on where the tap
        /// does.</summary>
        public void Watch(SdoTap tap) => Volatile.Write(ref _tap, tap);

        private void OnFrame(object? sender, CanReceiveDataView e)
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame || frame.IsRemoteFrame || (uint)frame.ID != _cobId) return;
            var data = frame.Data.ToArray();
            if (data.Length < 4 || data[0] != 0x40) return;
            if (((ushort)(data[1] | (data[2] << 8)), data[3]) != _hold) return;
            var tap = Volatile.Read(ref _tap);
            if (tap is null || Interlocked.Exchange(ref _armed, 0) == 0) return;
            // Task.Wait rather than a monitor: a pool thread blocked in it is one the pool replaces
            // at once, so the peer's answer and the client's next request -- both queued to the
            // pool -- do not wait for its starvation heuristic to add a worker.
            _released.TrySetResult(tap.Recorded(_until).Wait(ShortTimeout));
        }

        public void Dispose() => _bus.FrameObserved -= OnFrame;
    }
}
