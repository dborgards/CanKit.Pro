using System;
using System.Text;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia410;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410PeerTests
{
    [Fact]
    public async Task ToolReadsAndPresetsThroughBoundSdoGate()
    {
        var configuration = new Cia410Configuration();
        using var rig = new Cia410DeviceTests.Rig(configuration);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), true, new ManualTimeSource());
        var peer = new Cia410Profile().CreatePeer(tool, 0x11, new CanOpenLogicalDevice(0, configuration.DeviceType));
        var eds = new StringBuilder("[FileInfo]\nEDSVersion=4.0\n[DeviceInfo]\nVendorNumber=1\n[OptionalObjects]\nSupportedObjects=4\n1=0x6000\n2=0x6010\n3=0x6011\n4=0x6012\n");
        foreach (var e in new[] { (0x6000, 6, "rw"), (0x6010, 3, "ro"), (0x6011, 5, "rw"), (0x6012, 3, "rw") })
            eds.Append($"[{e.Item1:X4}]\nParameterName=Parameter\nObjectType=7\nDataType={e.Item2}\nAccessType={e.Item3}\nPDOMapping=0\nDefaultValue=0\n");
        tool.BindPeerDeviceDescription(0x11, CanOpenDeviceDescription.ParseEds(eds.ToString()));
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 12345);
        await rig.FenceAsync();
        Assert.Equal(12345, await peer.ReadSlopeAsync(Cia410Axis.Longitudinal));
        Assert.Equal(12.345, await peer.ReadDegreesAsync(Cia410Axis.Longitudinal), 3);
        await peer.SetOperatingParameterAsync(Cia410Axis.Longitudinal, Cia410OperatingParameter.Scaling);
        await peer.PresetAsync(Cia410Axis.Longitudinal, -20);
        Assert.Equal(-20, await peer.ReadSlopeAsync(Cia410Axis.Longitudinal));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.WriteAsync(Cia410Objects.SlopeLong16, 5));
        Assert.Throws<ArgumentException>(() => new Cia410Profile().CreatePeer(tool, 0x11, new CanOpenLogicalDevice(0, new CanOpenDeviceType(401))));
    }
    [Fact]
    public async Task ToolCommitsSafetyApplicationAndInterpretsSignedSignals()
    {
        var c = new Cia410Configuration { Safety = true };
        using var rig = new Cia410DeviceTests.Rig(c);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), true, new ManualTimeSource());
        var peer = new Cia410Profile().CreatePeer(tool, 0x11, new CanOpenLogicalDevice(0, c.DeviceType));
        var eds = "[FileInfo]\nEDSVersion=4.0\n[DeviceInfo]\nVendorNumber=1\n[OptionalObjects]\nSupportedObjects=3\n1=0x6200\n2=0x63FF\n3=0x63FE\n"
            + "[6200]\nParameterName=Safety config\nObjectType=9\nSubNumber=3\n"
            + "[6200sub0]\nParameterName=Count\nDataType=5\nAccessType=ro\nDefaultValue=8\n"
            + "[6200sub1]\nParameterName=Preset\nDataType=3\nAccessType=rw\nDefaultValue=0\n"
            + "[6200sub5]\nParameterName=Operating\nDataType=5\nAccessType=rw\nDefaultValue=0\n"
            + "[63FF]\nParameterName=Signature\nObjectType=8\nSubNumber=2\n"
            + "[63FFsub0]\nParameterName=Count\nDataType=5\nAccessType=ro\nDefaultValue=1\n"
            + "[63FFsub1]\nParameterName=CRC\nDataType=6\nAccessType=rw\nDefaultValue=0\n"
            + "[63FE]\nParameterName=Valid\nObjectType=7\nDataType=5\nAccessType=rw\nDefaultValue=0\n";
        tool.BindPeerDeviceDescription(0x11, CanOpenDeviceDescription.ParseEds(eds));
        Assert.True(await peer.CommitSafetyApplicationAsync());
        Assert.True(rig.Device.IsSafetyValid);
        var values = peer.Interpret(new[] { new ForeignPdoSignal(0x11, ForeignPdoKind.Tpdo, 1, 0x191,
            0x6010, 0, new byte[] { 0xFF, 0xFF }, ForeignPdoMappingOrigin.LiveMapping) });
        Assert.Equal(-1, Assert.Single(values).Value);
        Assert.Same(Cia410Objects.SlopeLong16, values[0].Definition);
    }

    [Fact]
    public async Task ToolObservesLivePdoMappingThroughRegisteredProfile()
    {
        var configuration = new Cia410Configuration();
        using var rig = new Cia410DeviceTests.Rig(configuration);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), true, new ManualTimeSource());
        CanKit.Pro.CANopen.Application.ICanOpenProfile profile = new Cia410Profile();
        Assert.Equal(410, profile.ProfileNumber);
        Assert.Equal("CiA 410", profile.Name);
        var peer = Assert.IsType<Cia410Peer>(profile.CreatePeer(tool, 0x11, new CanOpenLogicalDevice(0, configuration.DeviceType)));
        var description = CanOpenDeviceDescription.ParseEds("""
            [FileInfo]
            EDSVersion=4.0
            [DeviceInfo]
            NrOfTXPDO=1
            [OptionalObjects]
            SupportedObjects=3
            1=0x1800
            2=0x1A00
            3=0x6010
            [1800]
            ParameterName=TPDO communication
            ObjectType=9
            SubNumber=1
            [1800sub1]
            ParameterName=COB-ID
            DataType=7
            AccessType=ro
            DefaultValue=0x191
            [1A00]
            ParameterName=Mapping
            ObjectType=9
            SubNumber=2
            [1A00sub0]
            ParameterName=Count
            DataType=5
            AccessType=ro
            DefaultValue=1
            [1A00sub1]
            ParameterName=Slope mapping
            DataType=7
            AccessType=ro
            DefaultValue=0x60100010
            [6010]
            ParameterName=Slope long16
            ObjectType=7
            DataType=3
            AccessType=ro
            PDOMapping=1
            """);
        tool.BindPeerDeviceDescription(0x11, description);
        var observed = await peer.ObserveAsync(0x191, new byte[] { 0xD7, 0xF6 }, description)
            .WithTimeoutAsync(TimeSpan.FromSeconds(5));
        Assert.True(observed.Result.Decoded);
        var value = Assert.Single(observed.Values);
        Assert.Equal(-2345, value.Value);
        Assert.Same(Cia410Objects.SlopeLong16, value.Definition);
        Assert.Equal(ForeignPdoMappingOrigin.LiveMapping, Assert.Single(observed.Result.Observations).Origin);
    }

}
