using System;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia410;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410DescriptionTests
{
    private sealed class Rig : CanOpenProfileRig
    {
        public Rig(CanOpenDeviceDescription description) : base("cia410-eds", new CanOpenNodeOptions(), description) { }
    }

    [Theory]
    [InlineData(0, 1, false, true)]
    [InlineData(1, 0, true, false)]
    public void EdsRetainsIndependentMappingPermissions(int pdo, int srdo, bool expectedPdo, bool expectedSrdo)
    {
        var description = CanOpenDeviceDescription.ParseEds($"""
            [FileInfo]
            EDSVersion=4.0
            [DeviceInfo]
            VendorNumber=1
            [OptionalObjects]
            SupportedObjects=1
            1=0x2000
            [2000]
            ParameterName=Safety byte
            ObjectType=7
            DataType=0x0002
            AccessType=ro
            DefaultValue=0
            PDOMapping={pdo}
            SRDOMapping={srdo}
            """);
        using var rig = new Rig(description);
        Assert.True(rig.Od.TryGet(0x2000, 0, out var entry));
        Assert.Equal(expectedPdo, entry.PdoMappable);
        Assert.Equal(expectedSrdo, entry.SrdoMappable);
    }
    private sealed class ProfileRig : CanOpenProfileRig
    {
        public ProfileRig(string eds, Cia410Configuration configuration)
            : this(Cia410Device.FromDescription(configuration), CanOpenDeviceDescription.ParseEds(eds)) { }
        private ProfileRig(Cia410Device device, CanOpenDeviceDescription description)
            : base("cia410-adopt", Cia410Device.AddTo(WritablePdoRecords, device), description) { Device = device; }
        public Cia410Device Device { get; }
    }

    private static string Description(int resolution = 10, int slopeType = 3, uint deviceType = 0x1019A)
        => $"[FileInfo]\nEDSVersion=4.0\n[DeviceInfo]\nVendorNumber=1\n[OptionalObjects]\nSupportedObjects=4\n1=0x1000\n2=0x6000\n3=0x6010\n4=0x6011\n"
        + $"[1000]\nParameterName=Device type\nObjectType=7\nDataType=7\nAccessType=ro\nDefaultValue={deviceType}\n"
        + $"[6000]\nParameterName=Resolution\nObjectType=7\nDataType=6\nAccessType=rw\nDefaultValue={resolution}\n"
        + $"[6010]\nParameterName=Slope\nObjectType=7\nDataType={slopeType}\nAccessType=ro\nDefaultValue=0\nPDOMapping=1\n"
        + "[6011]\nParameterName=Operating\nObjectType=7\nDataType=5\nAccessType=rw\nDefaultValue=1\n";

    [Fact]
    public async Task DescriptionValuesAreAdoptedWithoutAddingOptionalObjects()
    {
        using var rig = new ProfileRig(Description(), new Cia410Configuration());
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 12345);
        await rig.FenceAsync();
        Assert.Equal(-1234, await rig.ReadI16Async(0x6010, 0));
        Assert.Equal(10, await rig.ReadU16Async(0x6000, 0));
        Assert.False(rig.Od.ContainsIndex(0x6012));
        Assert.False(rig.Od.ContainsIndex(0x6511));
        rig.Device.SetTemperature(20);
        await rig.FenceAsync();
        Assert.False(rig.Od.ContainsIndex(0x6511));
    }

    [Theory]
    [InlineData(2, 3, 0x1019A)]
    [InlineData(10, 4, 0x1019A)]
    [InlineData(10, 3, 0x2019A)]
    [InlineData(10, 3, 0x3001019A)]
    public void IncompatibleDescriptionsAreRejected(int resolution, int type, uint deviceType)
    {
        Assert.Throws<ArgumentException>(() => new ProfileRig(Description(resolution, type, deviceType), new Cia410Configuration()));
    }

}
