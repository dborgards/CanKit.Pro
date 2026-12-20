using System;
using System.IO;
using CanKit.Pro.CANopen;
using EdsDcfNet;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Safety;

public sealed class CanOpenSrdoMappingDescriptionTests
{
    private sealed class Rig : CanOpenProfileRig
    {
        public Rig(CanOpenDeviceDescription description) : base("srdo-permissions", new CanOpenNodeOptions(), description) { }
    }

    private const string Source = """
        [FileInfo]
        EDSVersion=4.0
        [DeviceInfo]
        VendorNumber=1
        [OptionalObjects]
        SupportedObjects=2
        1=0x2000
        2=0x2001
        [2000]
        ParameterName=Legacy mapping
        ObjectType=7
        DataType=5
        AccessType=ro
        DefaultValue=0
        PDOMapping=1
        [2001]
        ParameterName=Explicit mapping
        ObjectType=9
        SubNumber=4
        [2001sub0]
        ParameterName=Count
        DataType=5
        AccessType=ro
        DefaultValue=3
        [2001sub1]
        ParameterName=PDO only
        DataType=5
        AccessType=ro
        DefaultValue=0
        PDOMapping=1
        SRDOMapping=0
        [2001sub2]
        ParameterName=SRDO only
        DataType=5
        AccessType=ro
        DefaultValue=0
        PDOMapping=0
        SRDOMapping=1
        [2001sub3]
        ParameterName=Inherited mapping
        DataType=5
        AccessType=ro
        DefaultValue=0
        PDOMapping=1
        """;

    [Theory]
    [InlineData("eds", false)]
    [InlineData("dcf", false)]
    [InlineData("eds", true)]
    [InlineData("dcf", true)]
    public void TextAndFilesDistinguishOmittedAndExplicitPermissions(string extension, bool file)
    {
        // The input selects the fixture format, not a path component.
        var suffix = extension == "eds" ? ".eds" : ".dcf";
        // GetTempPath already ends with the platform directory separator.
        var path = Path.GetTempPath() + Guid.NewGuid().ToString("N") + suffix;
        try
        {
            if (file) File.WriteAllText(path, Source);
            var description = file ? CanOpenDeviceDescription.Load(path)
                : extension == "eds" ? CanOpenDeviceDescription.ParseEds(Source) : CanOpenDeviceDescription.ParseDcf(Source);
            using var rig = new Rig(description);
            AssertPermission(rig.Od, 0x2000, 0, true, true);
            AssertPermission(rig.Od, 0x2001, 1, true, false);
            AssertPermission(rig.Od, 0x2001, 2, false, true);
            AssertPermission(rig.Od, 0x2001, 3, true, true);
        }
        finally
        {
            if (file) File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlreadyParsedModelsRetainLegacyFallback(bool dcf)
    {
        var description = dcf
            ? CanOpenDeviceDescription.FromDcf(CanOpenFile.Dcf.ReadString(Source))
            : CanOpenDeviceDescription.FromEds(CanOpenFile.Eds.ReadString(Source));
        using var rig = new Rig(description);
        AssertPermission(rig.Od, 0x2000, 0, true, true);
        AssertPermission(rig.Od, 0x2001, 1, true, true);
        AssertPermission(rig.Od, 0x2001, 2, false, true);
    }

    private static void AssertPermission(ObjectDictionary od, ushort index, byte subindex, bool pdo, bool srdo)
    {
        Assert.True(od.TryGet(index, subindex, out var entry));
        Assert.Equal(pdo, entry.PdoMappable);
        Assert.Equal(srdo, entry.SrdoMappable);
    }
}
