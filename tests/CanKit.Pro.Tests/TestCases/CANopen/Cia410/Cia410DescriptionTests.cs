using System;
using System.Linq;
using System.Text;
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

    [Theory]
    [InlineData(Cia410Class.C1, false)]
    [InlineData(Cia410Class.C1, true)]
    [InlineData(Cia410Class.C4, false)]
    [InlineData(Cia410Class.C4, true)]
    public async Task AdoptedSafetyParametersRequireFreshCalibration(Cia410Class kind, bool acknowledged)
    {
        var configuration = new Cia410Configuration { Class = kind, Safety = true };
        var signature = Cia410Safety.ComputeSignature(kind, 42, configuration.HasLateral ? 84 : 0, 2, configuration.HasLateral ? (byte)2 : (byte)0);
        using var rig = new ProfileRig(SafetyDescription(configuration, signature, acknowledged), configuration);
        Assert.False(rig.Device.IsSafetyValid);
        Assert.Equal(0, await rig.ReadU8Async(0x63FE, 0));
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 1000);
        if (configuration.HasLateral) rig.Device.SetMeasurement(Cia410Axis.Lateral, 2000);
        await rig.FenceAsync();
        Assert.Equal(0x80, (await rig.DownloadU8Async(0x63FE, 0, 0xA5))[0]);
        byte preset = configuration.Is32Bit ? (byte)3 : (byte)1;
        if (configuration.Is32Bit) await rig.WriteI32Async(0x6200, preset, 42);
        else await rig.WriteI16Async(0x6200, preset, 42);
        if (configuration.HasLateral)
        {
            await rig.WriteU16Async(0x63FF, 1, signature);
            Assert.Equal(0x80, (await rig.DownloadU8Async(0x63FE, 0, 0xA5))[0]);
            await rig.WriteI32Async(0x6200, (byte)(preset + 1), 84);
        }
        await rig.WriteU16Async(0x63FF, 1, signature);
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        Assert.True(rig.Device.IsSafetyValid);
        Assert.Equal(42, await rig.ReadU8Async(configuration.Is32Bit ? (ushort)0x6310 : (ushort)0x6210, 1));
    }

    private static string SafetyDescription(Cia410Configuration configuration, ushort signature, bool acknowledged)
    {
        var groups = Cia410Objects.All.GroupBy(d => d.Index).ToArray();
        var text = new StringBuilder("[FileInfo]\nEDSVersion=4.0\n[DeviceInfo]\nVendorNumber=1\n[OptionalObjects]\n");
        text.AppendLine($"SupportedObjects={groups.Length}");
        for (int i = 0; i < groups.Length; i++) text.AppendLine($"{i + 1}=0x{groups[i].Key:X4}");
        foreach (var group in groups)
        {
            bool record = group.Count() > 1;
            if (record) text.AppendLine($"[{group.Key:X4}]\nParameterName=Record\nObjectType=9\nSubNumber={group.Count()}");
            foreach (var d in group)
            {
                long value = d.InitialValue;
                if (d.Index == 0x6200 && d.Subindex > 0) value = d.Subindex <= 4 ? (d.Subindex % 2 == 1 ? 42 : 84) : 2;
                if (d.Index == 0x63FE) value = acknowledged ? 0xA5 : 0;
                if (d.Index == 0x63FF && d.Subindex == 1) value = signature;
                if (d.Index == 0x67FF) value = configuration.DeviceType.Value;
                var section = record ? $"{d.Index:X4}sub{d.Subindex:X}" : $"{d.Index:X4}";
                var access = d.Access == OdAccess.ReadOnly ? "ro" : "rw";
                text.AppendLine($"[{section}]\nParameterName={d.Name}\nObjectType=7\nDataType={(int)d.DataType}\nAccessType={access}\nDefaultValue={value}\nPDOMapping={(d.PdoMappable ? 1 : 0)}\nSRDOMapping={(d.SrdoMappable ? 1 : 0)}");
            }
        }
        return text.ToString();
    }

}
