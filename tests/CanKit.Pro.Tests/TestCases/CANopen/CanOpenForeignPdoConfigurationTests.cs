using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// Reading a peer's PDO configuration once and splitting its frames against it without a bus
/// access per frame (FR-CO-081). The reads follow the rules of an observation (FR-CO-030); the
/// decode follows its split rules, so both give the same result for the same records.
/// </summary>
public partial class CanOpenForeignPdoObserveTests
{
    [Fact]
    public async Task Reading_the_configuration_takes_the_live_records_and_decoding_sends_no_SDO()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(1, new PdoMapping().Add(0x0005, 0x00, 8).Add(0x2001, 0x00, 8),
            TpdoTransmission.EventTimer, eventTimerInterval: TimeSpan.FromMilliseconds(250),
            inhibitTime: TimeSpan.FromMilliseconds(10));
        tool.BindPeerDeviceDescription(Peer, file);

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        config.PeerNodeId.Should().Be(Peer);
        config.Pdos.Select(p => (p.Kind, p.Number)).Should().Equal(
            (ForeignPdoKind.Tpdo, 1), (ForeignPdoKind.Tpdo, 4), (ForeignPdoKind.Rpdo, 1));
        var tpdo1 = config.Pdos[0];
        tpdo1.CommunicationIndex.Should().Be(0x1800);
        tpdo1.MappingIndex.Should().Be(0x1A00);
        tpdo1.CobIdWord.Value.Should().Be(Tpdo1);
        tpdo1.CobIdWord.Origin.Should().Be(ForeignPdoParameterOrigin.Device);
        tpdo1.CobId.Should().Be(Tpdo1);
        tpdo1.IsMarkedInvalid.Should().BeFalse();
        Of(tpdo1.TransmissionType).Should().Be(Parameter(0xFE, ForeignPdoParameterOrigin.Device));
        Of(tpdo1.InhibitTime).Should().Be(Parameter(100, ForeignPdoParameterOrigin.Device));
        Of(tpdo1.EventTimer).Should().Be(Parameter(250, ForeignPdoParameterOrigin.Device));
        Entries(tpdo1).Should().Equal(((ushort)0x0005, (byte)0, (byte)8), ((ushort)0x2001, (byte)0, (byte)8));
        tpdo1.MappingOrigin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        tpdo1.MultiplexedMode.Should().BeNull();
        tpdo1.MappingFailure.Should().BeNull();
        var rpdo1 = config.Pdos[2];
        rpdo1.CommunicationIndex.Should().Be(0x1400);
        rpdo1.CobId.Should().Be(Rpdo1);
        Of(rpdo1.TransmissionType).Should().Be(Parameter(0xFE, ForeignPdoParameterOrigin.Device));
        rpdo1.InhibitTime.Should().BeNull("an RPDO has no inhibit time and is not asked for one");
        rpdo1.EventTimer.Should().BeNull("the bound description declares no 1400h:05, so the gate refuses it");
        Entries(rpdo1).Should().Equal(((ushort)0x2001, (byte)0, (byte)8));
        uploads.Uploads.Should().Equal(
            ((ushort)0x1800, (byte)0x01), ((ushort)0x1800, (byte)0x02), ((ushort)0x1800, (byte)0x03),
            ((ushort)0x1800, (byte)0x05), ((ushort)0x1A00, (byte)0x00), ((ushort)0x1A00, (byte)0x01),
            ((ushort)0x1A00, (byte)0x02),
            ((ushort)0x1803, (byte)0x01), ((ushort)0x1803, (byte)0x02), ((ushort)0x1803, (byte)0x03),
            ((ushort)0x1803, (byte)0x05), ((ushort)0x1A03, (byte)0x00), ((ushort)0x1A03, (byte)0x01),
            ((ushort)0x1400, (byte)0x01), ((ushort)0x1400, (byte)0x02), ((ushort)0x1600, (byte)0x00),
            ((ushort)0x1600, (byte)0x01));
        ((CanOpenNode)tool).PeerSdoChannelIsFreeForTests(Peer).Should().BeTrue("the read released the channel");

        int before = uploads.Uploads.Length;
        var sink = new ListSink();
        var result = config.Decode(Tpdo1, new byte[] { 0x00, 0x5A, 0xFF }, sink);
        await tool.SdoUploadAsync(Peer, 0x1001, 0x00).WithTimeoutAsync(ShortTimeout);

        result.CobId.Should().Be(Tpdo1);
        result.Decoded.Should().BeTrue();
        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        result.Observations[0].SignalsWritten.Should().Be(1, "the dummy entry consumes its byte and writes nothing");
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].PeerNodeId.Should().Be(Peer);
        sink.Signals[0].CobId.Should().Be(Tpdo1);
        sink.Signals[0].Index.Should().Be(0x2001);
        sink.Signals[0].Value.Should().Equal(0x5A);
        uploads.Uploads.Skip(before).Should().Equal(((ushort)0x1001, (byte)0x00));
    }

    [Fact]
    public async Task Decoding_gives_what_an_observation_gives_for_the_same_frames()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(1, new PdoMapping().Add(0x0005, 0x00, 8).Add(0x2001, 0x00, 8));
        peer.ConfigureTpdo(4, new PdoMapping().Add(0x2000, 0x00, 16));
        peer.ConfigureRpdo(1, new PdoMapping().Add(0x2000, 0x00, 16));
        tool.BindPeerDeviceDescription(Peer, file);
        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        var frames = new (uint CobId, byte[] Payload)[]
        {
            (Tpdo1, new byte[] { 0x00, 0x5A, 0xFF }),
            (Tpdo1, new byte[] { 0x11 }),
            (Tpdo4, new byte[] { 0x34, 0x12 }),
            (Rpdo1, new byte[] { 0x78, 0x56, 0x00 }),
            (0x192, new byte[] { 0x01, 0x02 }),
        };
        foreach (var (cobId, payload) in frames)
        {
            var observedSink = new ListSink();
            var observed = await tool.ObserveForeignPdoAsync(Peer, cobId, payload, file, observedSink)
                .WithTimeoutAsync(ShortTimeout);
            var decodedSink = new ListSink();
            var decoded = config.Decode(cobId, payload, decodedSink);

            decoded.CobId.Should().Be(observed.CobId);
            decoded.Reason.Should().Be(observed.Reason);
            decoded.Observations.Select(Summary).Should().Equal(observed.Observations.Select(Summary),
                $"COB-ID 0x{cobId:X3} with {payload.Length} byte(s)");
            decodedSink.Signals.Select(Summary).Should().Equal(observedSink.Signals.Select(Summary));
        }
    }

    [Fact]
    public async Task An_offline_peer_costs_one_request_and_the_file_fills_the_configuration()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(200) });
        await WaitForStateAsync(peer, NmtState.PreOperational);
        await tool.SendNmtCommandAsync(NmtCommand.Stop, Peer);
        await WaitForStateAsync(peer, NmtState.Stopped);
        tool.BindPeerDeviceDescription(Peer, file);

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        uploads.Uploads.Should().Equal(new[] { ((ushort)0x1800, (byte)0x01) },
            "after the first timeout every other read of the snapshot uses the file at once");
        config.Pdos.Select(p => (p.Kind, p.Number)).Should().Equal(
            (ForeignPdoKind.Tpdo, 1), (ForeignPdoKind.Tpdo, 4), (ForeignPdoKind.Rpdo, 1));
        var tpdo1 = config.Pdos[0];
        Of(tpdo1.CobIdWord).Should().Be(Parameter(Tpdo1, ForeignPdoParameterOrigin.DeviceDescription));
        Of(tpdo1.TransmissionType).Should().Be(Parameter(254, ForeignPdoParameterOrigin.DeviceDescription));
        Of(tpdo1.InhibitTime).Should().Be(Parameter(0, ForeignPdoParameterOrigin.DeviceDescription));
        Of(tpdo1.EventTimer).Should().Be(Parameter(0, ForeignPdoParameterOrigin.DeviceDescription));
        Entries(tpdo1).Should().Equal(((ushort)0x2000, (byte)0, (byte)16), ((ushort)0x0005, (byte)0, (byte)8));
        tpdo1.MappingOrigin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        Of(config.Pdos[2].CobIdWord).Should().Be(Parameter(Rpdo1, ForeignPdoParameterOrigin.DeviceDescription));

        var sink = new ListSink();
        var result = config.Decode(Tpdo1, new byte[] { 0x34, 0x12, 0x00 }, sink);
        result.Observations.Should().ContainSingle();
        result.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2000);
        sink.Signals[0].Value.Should().Equal(0x34, 0x12);
    }

    [Fact]
    public async Task Without_a_bound_description_the_configuration_is_the_files_and_no_request_is_sent()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(peerBus, Peer); // ahead of the peer's node (see SdoTap)
        using var peer = CanOpen.OpenNode(peerBus, Peer, MinimalEds());
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        var file = CanOpenDeviceDescription.ParseDcf(Dcf());

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);
        // 1001h:00 passes the gate without a bound description; it marks the end of the read.
        await tool.SdoUploadAsync(Peer, 0x1001, 0x00).WithTimeoutAsync(ShortTimeout);

        uploads.Uploads.Should().Equal(((ushort)0x1001, (byte)0x00));
        config.Pdos.Should().ContainSingle();
        var tpdo1 = config.Pdos[0];
        Of(tpdo1.CobIdWord).Should().Be(Parameter(Tpdo1, ForeignPdoParameterOrigin.DeviceDescription));
        tpdo1.TransmissionType!.Value.Origin.Should().Be(ForeignPdoParameterOrigin.DeviceDescription);
        Entries(tpdo1).Should().Equal(new[] { ((ushort)0x2000, (byte)0, (byte)16) },
            "a DCF's ParameterValue is the mapping, not its DefaultValue");
        tpdo1.MappingOrigin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);

        var sink = new ListSink();
        config.Decode(Tpdo1, new byte[] { 0x34, 0x12 }, sink).Decoded.Should().BeTrue();
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Value.Should().Equal(0x34, 0x12);
    }

    [Fact]
    public async Task A_live_value_that_is_not_the_width_of_its_entry_is_replaced_by_the_file()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010"));
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer, (index, sub) => (index, sub) switch
        {
            (0x1800, 0x01) => U32(Tpdo1),
            (0x1800, 0x02) => new byte[] { 0xFC, 0x00 },
            (0x1800, 0x03) => new byte[] { 0x64 },
            (0x1800, 0x05) => new byte[] { 0xF4, 0x01 },
            (0x1A00, 0x00) => new byte[] { 1 },
            (0x1A00, 0x01) => U32(0x20010008),
            _ => null,
        });

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        var tpdo1 = config.Pdos.Should().ContainSingle().Which;
        Of(tpdo1.CobIdWord).Should().Be(Parameter(Tpdo1, ForeignPdoParameterOrigin.Device));
        Of(tpdo1.TransmissionType).Should().Be(Parameter(254, ForeignPdoParameterOrigin.DeviceDescription),
            "two bytes are not an UNSIGNED8, and the low byte is not taken");
        Of(tpdo1.InhibitTime).Should().Be(Parameter(0, ForeignPdoParameterOrigin.DeviceDescription),
            "one byte is not an UNSIGNED16");
        Of(tpdo1.EventTimer).Should().Be(Parameter(500, ForeignPdoParameterOrigin.Device));
        Entries(tpdo1).Should().Equal(new[] { ((ushort)0x2001, (byte)0, (byte)8) });
        tpdo1.MappingOrigin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
    }

    [Fact]
    public async Task A_PDO_the_device_marks_invalid_is_decoded_only_when_the_caller_includes_it()
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        await WaitForStateAsync(peer, NmtState.PreOperational);
        peer.ConfigureTpdo(1, new PdoMapping().Add(0x2001, 0x00, 8), cobId: CanOpenCobId.InvalidBit | Tpdo1);
        tool.BindPeerDeviceDescription(Peer, file);

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        var tpdo1 = config.Pdos[0];
        tpdo1.Number.Should().Be(1);
        Of(tpdo1.CobIdWord).Should().Be(Parameter(CanOpenCobId.InvalidBit | Tpdo1, ForeignPdoParameterOrigin.Device),
            "a live word with bit 31 set is the device's answer and is not replaced by the file");
        tpdo1.IsMarkedInvalid.Should().BeTrue();
        tpdo1.CobId.Should().Be(Tpdo1);
        Entries(tpdo1).Should().Equal(new[] { ((ushort)0x2001, (byte)0, (byte)8) });
        tpdo1.MappingOrigin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);

        var strict = new ListSink();
        var skipped = config.Decode(Tpdo1, new byte[] { 0x5A }, strict);
        skipped.Observations.Should().BeEmpty();
        skipped.Reason.Should().Contain("marked invalid").And.Contain(nameof(ForeignPdoMatch.IncludeMarkedInvalid));
        strict.Signals.Should().BeEmpty();
        var observed = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, new byte[] { 0x5A }, file, new ListSink())
            .WithTimeoutAsync(ShortTimeout);
        observed.Observations.Should().BeEmpty("an observation still matches valid PDOs only");

        var lenient = new ListSink();
        var included = config.Decode(Tpdo1, new byte[] { 0x5A }, lenient, ForeignPdoMatch.IncludeMarkedInvalid);
        included.Decoded.Should().BeTrue();
        included.Observations.Should().ContainSingle();
        included.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        lenient.Signals.Should().ContainSingle();
        lenient.Signals[0].Index.Should().Be(0x2001);
        lenient.Signals[0].Value.Should().Equal(0x5A);
    }

    [Fact]
    public async Task A_file_PDO_marked_invalid_is_listed_and_a_restricted_COB_ID_is_never_matched()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var tool = CanOpen.OpenNode(bus, Tool);
        var file = CanOpenDeviceDescription.ParseEds(Eds(
            optional: @"SupportedObjects=4
1=0x1800
2=0x1801
3=0x1A00
4=0x1A01",
            manufacturer: "SupportedObjects=0",
            sections: Comm("1800", "0x80000191", tpdo: true) + Map("1A00", "1", "0x20000010")
                      + Comm("1801", "0x7E5", tpdo: true) + Map("1A01", "1", "0x20010008")));

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        config.Pdos.Select(p => p.Number).Should().Equal(1, 2);
        config.Pdos[0].IsMarkedInvalid.Should().BeTrue();
        config.Pdos[0].CobId.Should().Be(Tpdo1);
        config.Pdos[0].CobIdWord.Origin.Should().Be(ForeignPdoParameterOrigin.DeviceDescription);
        config.Pdos[1].IsMarkedInvalid.Should().BeFalse();
        config.Pdos[1].CobId.Should().BeNull("CiA 301 §7.3.5 restricts 780h–7FFh");
        config.Pdos[1].TransmissionType.Should().BeNull();
        config.Pdos[1].EventTimer.Should().BeNull();
        config.Pdos[1].Mapping.Should().BeNull();
        config.Pdos[1].MappingFailure.Should().Contain("no usable CAN-ID");

        var sink = new ListSink();
        var skipped = config.Decode(Tpdo1, new byte[] { 0x11, 0x22 }, sink);
        skipped.Observations.Should().BeEmpty();
        skipped.Reason.Should().Contain("marked invalid");
        var restricted = config.Decode(0x7E5, new byte[] { 0x11 }, sink, ForeignPdoMatch.IncludeMarkedInvalid);
        restricted.Observations.Should().BeEmpty();
        restricted.Reason.Should().NotContain("marked invalid");
        sink.Signals.Should().BeEmpty();
        var included = config.Decode(Tpdo1, new byte[] { 0x11, 0x22 }, sink, ForeignPdoMatch.IncludeMarkedInvalid);
        included.Observations.Should().ContainSingle();
        included.Observations[0].Origin.Should().Be(ForeignPdoMappingOrigin.DeviceDescription);
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2000);
        sink.Signals[0].Value.Should().Equal(0x11, 0x22);
    }

    [Theory]
    [InlineData(254)]
    [InlineData(255)]
    public async Task A_live_MPDO_record_is_read_and_decoded(byte mode)
    {
        var session = NewSession();
        using var peerBus = Open(session, 0);
        using var toolBus = Open(session, 1);
        var file = PeerFile();
        using var peer = CanOpen.OpenNode(peerBus, Peer, file);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        peer.Pdo().ConfigureMultiplexedTpdo(1, (MpdoAddressMode)mode, Tpdo1);
        tool.BindPeerDeviceDescription(Peer, file);

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        var tpdo1 = config.Pdos[0];
        tpdo1.MultiplexedMode.Should().Be((MpdoAddressMode)mode);
        tpdo1.Mapping.Should().BeEmpty();
        tpdo1.MappingOrigin.Should().Be(ForeignPdoMappingOrigin.LiveMapping);
        var sink = new ListSink();
        var payload = new byte[] { mode == 254 ? Peer : (byte)0x80, 0x01, 0x20, 0x00, 42, 0, 0, 0 };
        var result = config.Decode(Tpdo1, payload, sink);
        result.Decoded.Should().BeTrue();
        sink.Signals.Should().ContainSingle();
        sink.Signals[0].Index.Should().Be(0x2001);
        sink.Signals[0].Value.Should().Equal(42, 0, 0, 0);
        var shortFrame = config.Decode(Tpdo1, new byte[7], sink);
        shortFrame.Decoded.Should().BeFalse();
        shortFrame.Observations[0].Reason.Should().Contain("eight bytes");
    }

    [Fact]
    public async Task A_mapping_neither_source_can_use_is_listed_with_its_reason_and_decodes_nothing()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var tool = CanOpen.OpenNode(bus, Tool);
        var file = FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + @"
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
");

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        var tpdo1 = config.Pdos.Should().ContainSingle().Which;
        tpdo1.Mapping.Should().BeNull();
        tpdo1.MappingOrigin.Should().BeNull();
        tpdo1.MappingFailure.Should().Contain("could not be read");
        var sink = new ListSink();
        var result = config.Decode(Tpdo1, new byte[] { 0x11, 0x22 }, sink);
        result.Decoded.Should().BeFalse();
        result.Observations.Should().ContainSingle();
        result.Observations[0].Reason.Should().Be(tpdo1.MappingFailure);
        sink.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_read_throws_and_does_not_fall_back_to_the_file()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var observer = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010"));
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer,
            (index, sub) => index == 0x1800 && sub == 0x01 ? U32(Tpdo1) : null,
            suppress: (index, sub) => index == 0x1800 && sub == 0x02);
        var uploads = new SdoTap(observer, Peer);
        using var cancel = new CancellationTokenSource();

        var reading = tool.ReadForeignPdoConfigurationAsync(Peer, file, cancel.Token);
        await uploads.Recorded((0x1800, 0x02)).WithTimeoutAsync(ShortTimeout);
        cancel.Cancel();

        Func<Task> wait = () => reading;
        await wait.Should().ThrowAsync<OperationCanceledException>();
        ((CanOpenNode)tool).PeerSdoChannelIsFreeForTests(Peer).Should().BeTrue("the cancelled read released the channel");
    }

    [Fact]
    public async Task Disposing_the_node_mid_read_throws_and_does_not_fall_back_to_the_file()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var observer = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010"));
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer,
            (index, sub) => index == 0x1800 && sub == 0x01 ? U32(Tpdo1) : null,
            suppress: (index, sub) => index == 0x1800 && sub == 0x02);
        var uploads = new SdoTap(observer, Peer);

        var reading = tool.ReadForeignPdoConfigurationAsync(Peer, file);
        await uploads.Recorded((0x1800, 0x02)).WithTimeoutAsync(ShortTimeout);
        tool.Dispose();

        Func<Task> wait = () => reading.WithTimeoutAsync(ShortTimeout);
        await wait.Should().ThrowAsync<ObjectDisposedException>();
    }

    /// <summary>A peer SDO channel that a call in flight holds at the start is the "already in
    /// flight" refusal every upload of the read meets: the configuration is the file's, no request
    /// is sent, and the call in flight is neither waited for nor ended.</summary>
    [Fact]
    public async Task An_SDO_already_in_flight_makes_the_configuration_the_files_and_sends_no_request()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        using var observer = Open(session, 2);
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        var file = PeerFile();
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer, (_, _) => null, suppress: (index, _) => index == 0x1001);
        var uploads = new SdoTap(observer, Peer);
        using var cancel = new CancellationTokenSource();
        var pending = tool.SdoUploadAsync(Peer, 0x1001, 0x00, cancel.Token);
        await uploads.Recorded((0x1001, 0x00)).WithTimeoutAsync(ShortTimeout);

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        pending.IsCompleted.Should().BeFalse("the read neither waits for nor ends the upload in flight");
        ((CanOpenNode)tool).PeerSdoChannelIsFreeForTests(Peer).Should().BeFalse("the upload in flight still holds the channel");
        config.Pdos.Select(p => (p.Kind, p.Number)).Should().Equal(
            (ForeignPdoKind.Tpdo, 1), (ForeignPdoKind.Tpdo, 4), (ForeignPdoKind.Rpdo, 1));
        config.Pdos.Should().OnlyContain(p => p.CobIdWord.Origin == ForeignPdoParameterOrigin.DeviceDescription
            && p.MappingOrigin == ForeignPdoMappingOrigin.DeviceDescription);
        Of(config.Pdos[0].CobIdWord).Should().Be(Parameter(Tpdo1, ForeignPdoParameterOrigin.DeviceDescription));
        Entries(config.Pdos[0]).Should().Equal(((ushort)0x2000, (byte)0, (byte)16), ((ushort)0x0005, (byte)0, (byte)8));

        cancel.Cancel();
        Func<Task> wait = () => pending;
        await wait.Should().ThrowAsync<OperationCanceledException>();
        // 1000h:00 marks the end: a request of the read would have been recorded before it.
        Func<Task> marker = () => tool.SdoUploadAsync(Peer, 0x1000, 0x00).WithTimeoutAsync(ShortTimeout);
        await marker.Should().ThrowAsync<SdoAbortException>();
        await uploads.Recorded((0x1000, 0x00)).WithTimeoutAsync(ShortTimeout);
        uploads.Uploads.Should().Equal(new[] { ((ushort)0x1001, (byte)0x00), ((ushort)0x1000, (byte)0x00) },
            "a busy channel refuses every upload of the read before it is sent");
    }

    [Fact]
    public async Task A_COB_ID_that_names_no_usable_CAN_ID_is_read_no_further()
    {
        var session = NewSession();
        using var responder = Open(session, 0);
        using var toolBus = Open(session, 1);
        var uploads = new SdoTap(responder, Peer); // ahead of the server (see SdoTap)
        using var tool = CanOpen.OpenNode(toolBus, Tool, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(2) });
        var file = FileWith(Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010"));
        tool.BindPeerDeviceDescription(Peer, file);
        using var server = new ScriptedUploadServer(responder, Peer,
            (index, sub) => index == 0x1800 && sub == 0x01 ? U32(CanOpenCobId.InvalidBit | 0x7E5) : null);

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        uploads.Uploads.Should().Equal(new[] { ((ushort)0x1800, (byte)0x01) },
            "no frame can carry the PDO, so neither its other entries nor its mapping are asked");
        var tpdo1 = config.Pdos.Should().ContainSingle().Which;
        Of(tpdo1.CobIdWord).Should().Be(Parameter(CanOpenCobId.InvalidBit | 0x7E5, ForeignPdoParameterOrigin.Device));
        tpdo1.CobId.Should().BeNull();
        tpdo1.TransmissionType.Should().BeNull();
        tpdo1.InhibitTime.Should().BeNull();
        tpdo1.EventTimer.Should().BeNull();
        tpdo1.Mapping.Should().BeNull();
        tpdo1.MappingOrigin.Should().BeNull();
        tpdo1.MappingFailure.Should().Contain("no usable CAN-ID");
    }

    [Fact]
    public async Task A_file_value_that_is_no_number_or_does_not_fit_its_entry_is_left_out()
    {
        var session = NewSession();
        using var toolBus = Open(session, 1);
        using var tool = CanOpen.OpenNode(toolBus, Tool);
        var comm = Comm("1800", "$NODEID+0x180", tpdo: true);
        comm = WithDefaultValue(comm, "[1800sub2]", "0x100");
        comm = WithDefaultValue(comm, "[1800sub3]", "soon");
        comm = WithDefaultValue(comm, "[1800sub5]", "0x10000");
        var file = FileWith(comm + Map("1A00", "1", "0x20000010"));

        // Nothing is bound, so the gate refuses every upload and each value is the file's.
        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);

        var tpdo1 = config.Pdos.Should().ContainSingle().Which;
        Of(tpdo1.CobIdWord).Should().Be(Parameter(Tpdo1, ForeignPdoParameterOrigin.DeviceDescription));
        tpdo1.TransmissionType.Should().BeNull("0x100 does not fit an UNSIGNED8, and its low byte is not taken");
        tpdo1.InhibitTime.Should().BeNull("the file's text is no number");
        tpdo1.EventTimer.Should().BeNull("0x10000 does not fit an UNSIGNED16");
        Entries(tpdo1).Should().Equal(new[] { ((ushort)0x2000, (byte)0, (byte)16) });
    }

    [Fact]
    public async Task Two_PDOs_on_one_COB_ID_each_decode_the_frame_as_an_observation_does()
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
            sections: Comm("1400", "$NODEID+0x180", tpdo: false) + Map("1600", "1", "0x20010008")
                + Comm("1800", "$NODEID+0x180", tpdo: true) + Map("1A00", "1", "0x20000010")
                + Var("2000", "0x0006", "0x1234") + Var("2001", "0x0005", "7")));
        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);
        var payload = new byte[] { 0x34, 0x12 };

        var decodedSink = new ListSink();
        var decoded = config.Decode(Tpdo1, payload, decodedSink);
        var observedSink = new ListSink();
        var observed = await tool.ObserveForeignPdoAsync(Peer, Tpdo1, payload, file, observedSink).WithTimeoutAsync(ShortTimeout);

        decoded.Observations.Select(o => (o.Kind, o.PdoNumber)).Should().Equal(
            (ForeignPdoKind.Tpdo, 1), (ForeignPdoKind.Rpdo, 1));
        decoded.Observations.Select(Summary).Should().Equal(observed.Observations.Select(Summary));
        decodedSink.Signals.Select(s => (s.Kind, s.Index)).Should().Equal(
            (ForeignPdoKind.Tpdo, (ushort)0x2000), (ForeignPdoKind.Rpdo, (ushort)0x2001));
        decodedSink.Signals.Select(Summary).Should().Equal(observedSink.Signals.Select(Summary));
    }

    [Fact]
    public void A_default_parameter_names_no_source()
    {
        var empty = default(ForeignPdoParameter);

        empty.Value.Should().Be(0u);
        empty.Origin.Should().Be(ForeignPdoParameterOrigin.None);
    }

    [Fact]
    public async Task Read_and_decode_reject_bad_arguments()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var tool = CanOpen.OpenNode(bus, Tool);
        var file = MinimalEds();

        var missingFile = () => tool.ReadForeignPdoConfigurationAsync(Peer, null!);
        var noNode = () => tool.ReadForeignPdoConfigurationAsync(0, file);
        var highNode = () => tool.ReadForeignPdoConfigurationAsync(128, file);
        var missingNode = () => CanOpenNodeExtensions.ReadForeignPdoConfigurationAsync(null!, Peer, file);
        await missingFile.Should().ThrowAsync<ArgumentNullException>();
        await noNode.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await highNode.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await missingNode.Should().ThrowAsync<ArgumentNullException>();

        var config = await tool.ReadForeignPdoConfigurationAsync(Peer, file).WithTimeoutAsync(ShortTimeout);
        config.Pdos.Should().BeEmpty();
        var sink = new ListSink();
        var empty = config.Decode(Tpdo1, new byte[] { 0x11 }, sink);
        empty.Observations.Should().BeEmpty();
        empty.Reason.Should().NotBeNullOrEmpty();

        Action missingSink = () => config.Decode(Tpdo1, new byte[] { 0x11 }, null!);
        Action badCob = () => config.Decode(0x800, new byte[] { 0x11 }, sink);
        Action invalidBit = () => config.Decode(CanOpenCobId.InvalidBit | Tpdo1, new byte[] { 0x11 }, sink);
        Action longPayload = () => config.Decode(Tpdo1, new byte[9], sink);
        Action badMatch = () => config.Decode(Tpdo1, new byte[] { 0x11 }, sink, (ForeignPdoMatch)2);
        missingSink.Should().Throw<ArgumentNullException>().WithParameterName("sink");
        badCob.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("cobId");
        invalidBit.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("cobId");
        longPayload.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("payload");
        badMatch.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("match");

        tool.Dispose();
        var disposed = () => tool.ReadForeignPdoConfigurationAsync(Peer, file);
        await disposed.Should().ThrowAsync<ObjectDisposedException>();
    }

#if NET5_0_OR_GREATER
    [Fact]
    public void Reading_a_configuration_through_a_foreign_node_is_refused_without_calling_it()
    {
        var foreign = System.Reflection.DispatchProxy.Create<ICanOpenNode, UncallableNode>();
        Assert.Throws<NotSupportedException>(() => { _ = foreign.ReadForeignPdoConfigurationAsync(Peer, MinimalEds()); });
    }

    private class UncallableNode : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? arguments)
            => throw new InvalidOperationException("The foreign node must not be called.");
    }
#endif

    private static (uint Value, ForeignPdoParameterOrigin Origin)? Of(ForeignPdoParameter? parameter)
        => parameter is { } p ? (p.Value, p.Origin) : null;

    private static (uint Value, ForeignPdoParameterOrigin Origin)? Parameter(uint value, ForeignPdoParameterOrigin origin)
        => (value, origin);

    private static string WithDefaultValue(string text, string section, string value)
    {
        int at = text.IndexOf(section, StringComparison.Ordinal);
        at.Should().BeGreaterThan(-1, section);
        int start = text.IndexOf("DefaultValue=", at, StringComparison.Ordinal) + "DefaultValue=".Length;
        int end = text.IndexOfAny(new[] { '\r', '\n' }, start);
        return text[..start] + value + text[end..];
    }

    private static IEnumerable<(ushort Index, byte Subindex, byte BitLength)> Entries(ForeignPdoRecord record)
    {
        record.Mapping.Should().NotBeNull("the mapping failed: {0}", record.MappingFailure);
        return record.Mapping!.Select(e => (e.Index, e.Subindex, e.BitLength));
    }

    private static string Summary(ForeignPdoObservation o)
        => $"{o.Kind} {o.PdoNumber} decoded={o.Decoded} origin={o.Origin} written={o.SignalsWritten} reason={o.Reason}";

    private static string Summary(ForeignPdoSignal s)
        => $"{s.PeerNodeId} {s.Kind} {s.PdoNumber} 0x{s.CobId:X} {s.Index:X4}:{s.SubIndex:X2} "
           + $"{BitConverter.ToString(s.Value)} bits={s.BitLength} origin={s.Origin}";
}
