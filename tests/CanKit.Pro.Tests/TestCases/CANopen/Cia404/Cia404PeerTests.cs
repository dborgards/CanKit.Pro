using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia404;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia404;

// FR-CO-086. Profile discovery, mapped PDOs and typed SDO access over a virtual bus.
public class Cia404PeerTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private const string Fixture = "cia404-sensor.eds";

    [Fact]
    public async Task Discovery_EDS_access_commands_and_PDO_observation_use_the_same_sensor()
    {
        var description = CanOpenFixtures.ValidatedEds(Fixture);
        using var rig = new Cia404Rig(new Cia404Configuration(), description);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), ownsService: true, new ManualTimeSource());
        var devices = await CanOpenLogicalDevices.ReadAsync(tool, DeviceId).WithTimeoutAsync(Guard);
        var catalog = new CanOpenProfileCatalog(new Cia404Profile());
        var peer = catalog.CreatePeers(tool, DeviceId, devices).Single().Should().BeOfType<Cia404Peer>().Which;
        peer.Blocks.Should().Be(Cia404Blocks.AnalogInput);
        peer.Function.Should().Be(Cia404Function.Generic);
        peer.ManufacturerSpecificMapping.Should().BeTrue();
        peer.Profile.Name.Should().Be("CiA 404");
        await Assert.ThrowsAsync<PeerSdoAccessException>(() => peer.ReadStatusAsync(1).WithTimeoutAsync(Guard));
        tool.BindPeerDeviceDescription(DeviceId, description);
        await rig.StartAsync();
        rig.Sample(-123);
        await rig.DrainAsync();
        const OdDataType type = OdDataType.Integer32;
        (await peer.ReadProcessValueAsync(1, type).WithTimeoutAsync(Guard)).Should().Be(-123);
        (await peer.ReadStatusAsync(1).WithTimeoutAsync(Guard)).Should().Be(Cia404InputStatus.Valid);
        (await peer.ReadAsync(0x6125, 0).WithTimeoutAsync(Guard)).Should().Be(1);
        var observed = await peer.ObserveAsync(Tpdo1, rig.Payloads(Tpdo1).Last(), description).WithTimeoutAsync(Guard);
        observed.Result.Decoded.Should().BeTrue();
        observed.Values.Single().Value.Should().Be(-123);
        await peer.TareAsync(1).WithTimeoutAsync(Guard);
        rig.Settle();
        rig.Sample(-130);
        (await peer.ReadNetValueAsync(1, type).WithTimeoutAsync(Guard)).Should().Be(-7);
        await peer.ZeroAsync(1).WithTimeoutAsync(Guard);
        rig.Settle();
        (await peer.ReadProcessValueAsync(1, type).WithTimeoutAsync(Guard)).Should().Be(0);
        await peer.WriteAsync(0x6127, 1, 1.5).WithTimeoutAsync(Guard);
        (await peer.ReadAsync(0x6127, 1).WithTimeoutAsync(Guard)).Should().Be(1.5);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.ReadStatusAsync(1, new CancellationToken(true)));
    }

    [Fact]
    public async Task Peer_rejects_bad_addresses_and_retains_unknown_or_partial_PDO_fields()
    {
        using var rig = new Cia404Rig(new Cia404Configuration());
        var profile = new Cia404Profile();
        var logical = new CanOpenLogicalDevice(0, new CanOpenDeviceType(0x81220194));
        var peer = profile.CreatePeer(rig.Node, 3, logical);
        peer.Function.Should().Be(Cia404Function.Euromap75);
        Assert.Throws<ArgumentNullException>(() => profile.CreatePeer(null!, 3, logical));
        Assert.Throws<ArgumentNullException>(() => profile.CreatePeer(rig.Node, 3, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.CreatePeer(rig.Node, 0, logical));
        Assert.Throws<ArgumentException>(() => profile.CreatePeer(rig.Node, 3, new CanOpenLogicalDevice(0, new CanOpenDeviceType(402))));
        Assert.Throws<ArgumentException>(() => profile.CreatePeer(rig.Node, 3, new CanOpenLogicalDevice(1, logical.DeviceType)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => peer.ReadStatusAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => peer.ReadStatusAsync(200));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.ReadAsync(0x6610, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.ReadAsync(0x6139, 1));
        await Assert.ThrowsAsync<NotSupportedException>(() => peer.ReadAsync(0x611D, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.WriteAsync(0x6138, 0, 3));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.WriteAsync(0x6150, 1, 3));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.WriteRawAsync(0x6126, 1, new byte[3]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => peer.WriteRawAsync(0x6126, 1, null!));
        ForeignPdoSignal Field(ushort index, byte sub, byte[] raw, int bits, byte node = 3)
            => new(node, ForeignPdoKind.Tpdo, 1, 0x183, index, sub, raw, ForeignPdoMappingOrigin.LiveMapping, bits);
        Assert.Throws<ArgumentNullException>(() => peer.Interpret(null!));
        Assert.Throws<ArgumentException>(() => peer.Interpret(new[] { Field(0x6150, 1, new byte[1], 8, 4) }));
        var fields = peer.Interpret(new[]
        {
            Field(0x8130, 2, new byte[] { 0xFF, 0xFF, 0xFF }, 24),
            Field(0x6130, 1, new byte[] { 0, 0, 0xC0, 0xBF }, 32),
            Field(0x6602, 0, new byte[] { 1 }, 1),
            Field(0x2100, 1, new byte[] { 7 }, 8),
            Field(0x7130, 1, new byte[] { 8 }, 8),
            Field(0x6150, 0, new byte[] { 1 }, 8),
            Field(0x6602, 1, new byte[] { 1 }, 1),
            Field(0x6110, 1, new byte[] { 1, 0 }, 16),
        });
        fields[0].Value.Should().Be(-1);
        fields[1].Value.Should().Be(-1.5);
        fields[2].Value.Should().Be(1);
        fields[3].Signal.Value.Should().Equal(7);
        fields.Skip(3).Should().OnlyContain(f => f.Value == null && f.Definition == null);
    }

    [Fact]
    public void Description_must_agree_with_the_device()
    {
        var description = CanOpenFixtures.ValidatedEds(Fixture);
        Assert.Throws<ArgumentException>(() => new Cia404Rig(new Cia404Device(new Cia404Configuration()), description));
        Assert.Throws<ArgumentException>(() => new Cia404Rig(new Cia404Configuration { Channels = 2 }, description));
        Assert.Throws<ArgumentException>(() => new Cia404Rig(new Cia404Configuration { Blocks = Cia404Blocks.Alarm }, description));
        Assert.Throws<ArgumentException>(() => new Cia404Rig(new Cia404Configuration { ValueType = OdDataType.Integer16 }, description));
    }

    [Fact]
    public async Task Euromap_and_controller_transfers_include_signed_percentages_and_segmented_domains()
    {
        var config = new Cia404Configuration
        {
            Blocks = Cia404Blocks.Controller | Cia404Blocks.Alarm,
            Function = Cia404Function.Euromap75,
        };
        using var rig = new Cia404Rig(config);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), true, new ManualTimeSource());
        var peer = new Cia404Profile().CreatePeer(tool, DeviceId, new CanOpenLogicalDevice(0, config.DeviceType));
        rig.Od.AddU8(0x61E4, 0, 1, OdAccess.ReadOnly, false);
        rig.Od.AddDomain(0x61E4, 1, new byte[] { 1, 3, 0, 0, 0, 1, 255, 255, 255, 255, 4, 0, 0, 0 }, OdAccess.ReadOnly, false);
        var eds = new StringBuilder("[FileInfo]\nEDSVersion=4.0\n[DeviceInfo]\nVendorNumber=1\n[OptionalObjects]\nSupportedObjects=5\n"
            + "1=0x6E00\n2=0x9402\n3=0x6410\n4=0x650D\n5=0x61E4\n"
            + "[6E00]\nParameterName=Profile\nObjectType=7\nDataType=7\nAccessType=ro\nDefaultValue=0x0100024B\n");
        foreach (var (index, type, access) in new[] { (0x9402, 4, "rw"), (0x6410, 6, "ro"), (0x650D, 1, "ro"), (0x61E4, 15, "ro") })
            AppendArray(eds, index, type, access);
        tool.BindPeerDeviceDescription(DeviceId, CanOpenDeviceDescription.ParseEds(eds.ToString()));
        (await peer.ReadEuromapIdentityAsync().WithTimeoutAsync(Guard)).Should().Be(new Cia404EuromapIdentity(2, 0, 1));
        var ranges = await peer.ReadRangesAsync(1).WithTimeoutAsync(Guard);
        ranges.Single().Ranges.Single().Should().Be(new Cia404MeasuringRange(-1, 4));
        rig.Write(0x6422, 1);
        rig.Write(0x6503, 0x94010120);
        rig.Write(0x6508, 3);
        await peer.WriteSetPointAsync(1, OdDataType.Integer32, -25).WithTimeoutAsync(Guard);
        rig.Settle();
        (await peer.ReadControllerOutputAsync(1).WithTimeoutAsync(Guard)).Should().Be(-25);
        (await peer.ReadAlarmAsync(1, 1).WithTimeoutAsync(Guard)).Should().BeTrue();
        rig.Device.StepController(1, -30, TimeSpan.FromSeconds(1));
        rig.Settle();
        (await peer.ReadControllerOutputAsync(1).WithTimeoutAsync(Guard)).Should().Be(5);
    }

    [Fact]
    public void Description_rejects_bad_defaults_and_inverted_spans_before_sampling()
    {
        string eds = CanOpenFixtures.Text(Fixture);
        void Reject(string text) => Assert.Throws<ArgumentException>(() =>
            new Cia404Rig(new Cia404Configuration(), CanOpenDeviceDescription.ParseEds(text)));
        string delta = eds.Substring(eds.IndexOf("[9133sub1]", StringComparison.Ordinal));
        Reject(eds.Replace(delta, delta.Replace("DefaultValue=1", "DefaultValue=-1")));
        Reject(eds.Replace(delta, delta.Replace("AccessType=rw", "AccessType=ro")));
        Reject(eds.Replace(delta, delta.Replace("DataType=0x0004", "DataType=0x0003")));
        // Preserve the tare object required by 6139h. Reuse the optional net value for the upper limit.
        string net = eds.Substring(eds.IndexOf("[9140sub1]", StringComparison.Ordinal));
        var inverted = eds.Replace(net, net.Replace("AccessType=ro", "AccessType=rw"))
            .Replace("9133", "9148").Replace("9140", "9149");
        var description = CanOpenDeviceDescription.ParseEds(inverted);
        var exception = Assert.Throws<ArgumentException>(() => new Cia404Rig(new Cia404Configuration(), description));
        exception.Message.Should().Contain("Inconsistent settings at 9148h");
    }

    private static void AppendArray(StringBuilder eds, int index, int type, string access)
    {
        eds.Append($"[{index:X4}]\nParameterName=Array\nObjectType=8\nSubNumber=2\n"
            + $"[{index:X4}sub0]\nParameterName=Count\nDataType=5\nAccessType=ro\nDefaultValue=1\n"
            + $"[{index:X4}sub1]\nParameterName=Channel\nDataType={type}\nAccessType={access}\n");
    }

    [Fact]
    public async Task Euromap_description_validates_channel_count_and_preserves_independent_alarm_source()
    {
        var config = new Cia404Configuration
        {
            Blocks = Cia404Blocks.AnalogInput | Cia404Blocks.Alarm,
            Function = Cia404Function.Euromap75,
        };
        CanOpenDeviceDescription Description(int channelCount, string access = "const")
        {
            var eds = new StringBuilder(CanOpenFixtures.Text(Fixture)
                .Replace("0x80020194", "0x81220194")
                .Replace("SupportedObjects=12", "SupportedObjects=19")
                .Replace("12=0x9140", "12=0x9140\n13=0x61E0\n14=0x9500\n15=0x6503\n16=0x6508\n17=0x6509\n18=0x950A\n19=0x6600"));
            eds.Append($"\n[61E0]\nParameterName=Channels\nObjectType=7\nDataType=5\nAccessType={access}\nDefaultValue={channelCount}\n");
            AppendArray(eds, 0x9500, 4, "rw");
            AppendArray(eds, 0x6503, 7, "rw");
            AppendArray(eds, 0x6508, 5, "rw");
            AppendArray(eds, 0x6509, 5, "rw");
            AppendArray(eds, 0x950A, 4, "rw");
            AppendArray(eds, 0x6600, 5, "ro");
            return CanOpenDeviceDescription.ParseEds(eds.ToString());
        }

        Assert.Throws<ArgumentException>(() => new Cia404Rig(config, Description(2))).Message.Should().Contain("61E0h");
        using var writable = new Cia404Rig(config, Description(1, "rw"));
        await writable.WriteU8Async(0x61E0, 0, 1);
        AbortCode(await writable.DownloadU8Async(0x61E0, 0, 2)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        writable.Read(0x61E0, 0).Should().Be(1);
        using var rig = new Cia404Rig(config, Description(1));
        AbortCode(await rig.DownloadU8Async(0x61E0, 0, 1)).Should().Be((uint)SdoAbortCode.AttemptWriteReadOnly);
        rig.Write(0x950A, 10);
        rig.Write(0x6508, (byte)Cia404AlarmType.AboveOrEqual);
        rig.Sample(20);
        rig.Read(0x6600).Should().Be(0);
        rig.Write(0x9500, 12);
        rig.Read(0x6600).Should().Be(1);
        rig.Sample(0, fault: true);
        rig.Read(0x6600).Should().Be(0);
    }

    [Theory]
    [InlineData(NmtCommand.ResetNode)]
    [InlineData(NmtCommand.ResetCommunication)]
    public async Task Persistent_sensor_fault_reapplies_the_described_stop_reaction_after_boot(NmtCommand reset)
    {
        string eds = CanOpenFixtures.Text(Fixture);
        string section = eds.Substring(eds.IndexOf("[1029sub3]", StringComparison.Ordinal));
        section = section.Substring(0, section.IndexOf("[1029sub4]", StringComparison.Ordinal));
        var description = CanOpenDeviceDescription.ParseEds(eds.Replace(section, section.Replace("DefaultValue=0", "DefaultValue=2")));
        using var rig = new Cia404Rig(new Cia404Configuration(), description);
        await rig.StartAsync();
        rig.Sample(10, fault: true);
        rig.Node.State.Should().Be(NmtState.Stopped);
        await rig.ResetAsync(reset);
        rig.Node.State.Should().Be(NmtState.Stopped);
        rig.Sample(11);
        await rig.ResetAsync(reset);
        rig.Node.State.Should().Be(NmtState.PreOperational);
    }
}
