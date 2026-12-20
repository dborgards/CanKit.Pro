extern alias CanOpenAnalyzer;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CanOpenAnalyzer::CanKit.Pro.CANopen.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

public sealed class CanOpenGeneratorTests
{
    private static string Eds => File.ReadAllText(CanOpenDeviceDescriptionTests.Fixture("Vendor.eds"));
    private static string Dcf => File.ReadAllText(CanOpenDeviceDescriptionTests.Fixture("Commissioned.dcf"));

    [Fact]
    public void OnlySelectedDescriptionsProduceCodeAndMethodsRespectAccess()
    {
        var result = Run(new Input("Ignored.eds", null, enabled: null), new Input("Ignored.dcf", null, enabled: "false"),
            new Input("Ignored.xdd", null), new Input("My device.EDS", Eds, ns: "Vendor.Drives", name: "Motor")).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("namespace Vendor.Drives", code);
        Assert.Contains("class Motor", code);
        Assert.Contains("Task<short> ReadTemperatureAsync", code);
        Assert.DoesNotContain("WriteTemperatureAsync", code);
        Assert.Contains("WriteCommandAsync(byte", code);
        Assert.DoesNotContain("ReadCommandAsync", code);
        Assert.DoesNotContain("BindPeerDeviceDescription", code);
        Assert.DoesNotContain("ParseEds", code);
    }

    [Fact]
    public void NamesAndCollisionsDependOnlyOnTheFileAndObjectAddresses()
    {
        var text = Eds.Replace("Temperature", "class").Replace("Command", "class")
            .Replace("Offset", "_class_2001_00").Replace("Counter", "2-word value");
        var first = new Input("my device.eds", text);
        var second = new Input("other.eds", Eds);
        var result = Run(first, second).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = result.GeneratedTrees.First().ToString();
        Assert.Contains("class myDevice", code);
        Assert.Contains("Read_classAsync", code);
        Assert.Contains("Write_class_2001_00Async", code);
        Assert.Contains("Read_class_2001_00_2002_00Async", code);
        Assert.Contains("Read_2WordValueAsync", code);
        Assert.Equal(code, Run(second, first).GetRunResult().GeneratedTrees.Last().ToString());
    }

    [Fact]
    public void AParameterCanAlreadyOccupyTheAddressSuffixedName()
    {
        var text = Eds.Replace("Temperature", "---").Replace("Command", "Unnamed_2002_00").Replace("Offset", "Unnamed");
        var result = Run(new Input("Peer.eds", text)).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("class _Peer", code);
        Assert.Contains("ReadUnnamedAsync", code);
        Assert.Contains("WriteUnnamed_2002_00Async(byte", code);
        Assert.Contains("ReadUnnamed_2002_00_2002_00Async", code);
        Assert.Contains("WriteUnnamed_2002_00_2002_00Async(short", code);
    }

    [Theory]
    [InlineData("1", "bool")]
    [InlineData("2", "sbyte")]
    [InlineData("3", "short")]
    [InlineData("4", "int")]
    [InlineData("5", "byte")]
    [InlineData("6", "ushort")]
    [InlineData("7", "uint")]
    [InlineData("0x15", "long")]
    [InlineData("0x1B", "ulong")]
    public void ReadAndWriteMethodsUseTheDeclaredScalarType(string dataType, string type)
    {
        var text = Eds.Replace("DataType=0x1B", "DataType=" + dataType);
        var result = Run(new Input("device.eds", text)).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains($"Task<{type}> ReadCounterAsync", code);
        Assert.Contains($"WriteCounterAsync({type} value,", code);
    }

    [Fact]
    public void NumericPdoTypeNamesAreEscapedWithoutReservingOrdinaryPrefixes()
    {
        var text = Eds.Replace("Temperature", "Tpdo1").Replace("Command", "Rpdo12")
            .Replace("Offset", "Rpdo").Replace("Counter", "TpdoCount");
        var result = Run(new Input("drive.eds", text)).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("Read_Tpdo1Async", code);
        Assert.Contains("Write_Rpdo12Async", code);
        Assert.Contains("ReadRpdoAsync", code);
        Assert.Contains("ReadTpdoCountAsync", code);
    }

    [Fact]
    public void IncrementalValuesCompareAndHashByOrderedContent()
    {
        var values = new Values<string?>(new[] { "Speed", null, "Mode" });
        object copy = new Values<string?>(new[] { "Speed", null, "Mode" });
        Assert.True(values.Equals(copy));
        Assert.Equal(values.GetHashCode(), copy.GetHashCode());
        Assert.False(values.Equals(new Values<string?>(new[] { "Mode", null, "Speed" })));
        Assert.False(values.Equals(other: null));
        Assert.False(values.Equals(obj: null));
    }

    [Fact]
    public void AnEditCachesTheOtherFileAndAnEquivalentReparseStopsAtTheValueModel()
    {
        var eds = new Input("sensor.eds", Eds);
        var dcf = new Input("device.dcf", Dcf);
        var driver = Run(eds, dcf);
        var changed = new Input(eds.Path, Eds.Replace("-250", "-5"));
        driver = driver.ReplaceAdditionalText(eds, changed).RunGenerators(CSharpCompilation.Create("example"));
        var result = Assert.Single(driver.GetRunResult().Results);
        foreach (var name in new[] { "ParseCanOpen", "EmitCanOpen" })
        {
            var reasons = result.TrackedSteps[name].SelectMany(s => s.Outputs).Select(o => o.Reason);
            Assert.Contains(IncrementalStepRunReason.Cached, reasons);
            Assert.Contains(IncrementalStepRunReason.Modified, reasons);
        }

        driver = driver.ReplaceAdditionalText(dcf, new Input(dcf.Path, Dcf + "\n; comment\n"))
            .RunGenerators(CSharpCompilation.Create("example"));
        result = Assert.Single(driver.GetRunResult().Results);
        Assert.Contains(result.TrackedSteps["ParseCanOpen"].SelectMany(s => s.Outputs),
            o => o.Reason == IncrementalStepRunReason.Unchanged);
        Assert.All(result.TrackedSteps["EmitCanOpen"].SelectMany(s => s.Outputs),
            o => Assert.Equal(IncrementalStepRunReason.Cached, o.Reason));
    }

    [Fact]
    public void ConflictingHintNamesAreReportedAtBothFiles()
    {
        var result = Run(new Input("sensor.eds", Eds), new Input("Sensor.dcf", Dcf)).GetRunResult();
        Assert.Equal(new[] { "sensor.eds", "Sensor.dcf" }, result.Diagnostics.Select(d => d.Location.GetLineSpan().Path));
        Assert.All(result.Diagnostics, d => Assert.Equal("CKCO001", d.Id));
        Assert.Empty(result.GeneratedTrees);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("invalid-namespace", null, "")]
    [InlineData(null, "Peer", "")]
    [InlineData(null, "class", "")]
    [InlineData(null, null, "[DeviceInfo]")]
    public void UnusableInputsFailWithFileContext(string? ns, string? name, string? content)
    {
        var result = Run(new Input("bad.eds", content, ns: ns, name: name)).GetRunResult();
        Assert.Empty(result.GeneratedTrees);
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO001" && d.Location.GetLineSpan().Path == "bad.eds");
    }

    [Fact]
    public void ReadFailureIsReportedOnlyForTheAffectedFile()
    {
        var result = Run(new UnreadableInput(), new Input("Valid.eds", Eds)).GetRunResult();
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("CKCO001", error.Id);
        Assert.Equal("unreadable.eds", error.Location.GetLineSpan().Path);
        Assert.Contains("class Valid", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Theory]
    [InlineData(0, "[2000]")]
    [InlineData(-1, "[2000]")]
    [InlineData(3, "DataType=5")]
    [InlineData(4, "[DeviceInfo]")]
    public void DiagnosticLinesAreOneBasedAndStayInsideTheFile(int line, string expected)
    {
        var source = SourceText.From("[DeviceInfo]\n[2000]\nDataType=5");
        var sections = new Dictionary<string, int> { ["2000"] = 2 };
        var span = CanOpenGenerator.DiagnosticSpan(source, sections, "2000", line);
        Assert.Equal(expected, source.ToString(span));
    }

    [Fact]
    public void MalformedInputAndParserRepairsAreLocatedAndNeverGuessAccess()
    {
        var result = Run(new Input("bad.eds", "; line 1\nkey=outside-section")).GetRunResult();
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("CKCO001", error.Id);
        Assert.Equal(new LinePosition(1, 0), error.Location.GetLineSpan().StartLinePosition);
        Assert.Empty(result.GeneratedTrees);

        var text = Eds.Replace("AccessType=ro", "AccessType=invalid");
        result = Run(new Input("repair.eds", text)).GetRunResult();
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal("CKCO003", warning.Id);
        Assert.Equal("repair.eds", warning.Location.GetLineSpan().Path);
        Assert.Equal("AccessType=invalid", SourceText.From(text).ToString(warning.Location.SourceSpan));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("ReadTemperatureAsync", code);
        Assert.Contains("UNKNOWN_ACCESS_TYPE_TOKEN", code);
    }

    [Theory]
    [InlineData("DataType=3", "DataType=invalid", "INVALID_DATA_TYPE")]
    [InlineData("ObjectType=7", "ObjectType=invalid", "INVALID_OBJECT_TYPE")]
    public void RepairedTypesAreNotExposedAsTypedMethods(string original, string invalid, string diagnostic)
    {
        var result = Run(new Input("repair.eds", Eds.Replace(original, invalid))).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO003" && d.GetMessage().Contains(diagnostic));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("ReadTemperatureAsync", code);
        Assert.Contains(diagnostic, code);
    }

    [Fact]
    public void FactoryPreservesMandatoryObjectsCompactArraysAndDummyUsage()
    {
        const string text = """
            [DeviceInfo]
            [MandatoryObjects]
            SupportedObjects=1
            1=0x1000
            [1000]
            ParameterName=Device type
            DataType=7
            AccessType=ro
            [DummyUsage]
            Dummy0005=1
            DummyBadKey=1
            [ManufacturerObjects]
            SupportedObjects=1
            1=0x2000
            [2000]
            ParameterName=Channel
            ObjectType=8
            CompactSubObj=2
            DataType=6
            AccessType=rw
            """;
        var result = Run(new Input("array.eds", text)).GetRunResult();
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal("CKCO003", warning.Id);
        Assert.Equal("[DummyUsage]", SourceText.From(text).ToString(warning.Location.SourceSpan));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("od.MandatoryObjects.Add(0x1000)", code);
        Assert.Contains("od.DummyUsage.Add(0x0005, true)", code);
        Assert.Contains("INI_INVALID_DUMMY_USAGE_KEY", code);
        Assert.Contains("CompactSubObj = 2", code);
        Assert.Contains("ReadChannel2Async", code);
    }

    [Fact]
    public void MissingSectionsAndUntypedOrReservedEntriesDoNotHideValidObjects()
    {
        var text = Eds.Replace("0x2000", "0x0005").Replace("[2000]", "[5]").Replace("DataType=5", "").Replace("4=0x2003", "4=0x2FFF");
        var result = Run(new Input("limited.eds", text)).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("0x2FFF"));
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("0x0005:00"));
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("0x2001:00"));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("ReadTemperatureAsync", code);
        Assert.DoesNotContain("WriteCommandAsync", code);
        Assert.Contains("ReadOffsetAsync", code);
    }

    [Theory]
    [InlineData("module.eds", "[SupportedModules]\nNrOfEntries=1\n[M1ModuleInfo]\nProductName=Drive")]
    [InlineData("module.dcf", "[ConnectedModules]\nNrOfEntries=1\n1=1")]
    public void UnexpandedModulesAreReportedInBothFormats(string path, string modules)
    {
        var result = Run(new Input(path, Eds + "\n" + modules)).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("Module definitions"));
        Assert.Contains("ReadOffsetAsync", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void UnsupportedTypesAndUnexpandedFeaturesAreDiagnosedButTheLocalModelRetainsItsEntries()
    {
        var text = Eds.Replace("VendorNumber=42", "CompactPDO=1\nDynamicChannelsSupported=1")
            .Replace("DataType=0x1B", "DataType=9");
        var result = Run(new Input("limited.eds", text)).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("CompactPDO"));
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("Dynamic"));
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO002" && d.GetMessage().Contains("2003:00"));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("ReadCounterAsync", code);
        Assert.Contains("od.Objects.Add(0x2003", code);
    }

    [Fact]
    public void ZeroCountDisablesOnlyTheSelectedPdoWithoutWarning()
    {
        var result = Run(new Input("disabled.dcf", Dcf.Replace("ParameterValue=3", "ParameterValue=0"))).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("class Tpdo1", code);
        Assert.Contains("class Rpdo1", code);
    }

    [Fact]
    public void BooleanSupportsAWholeByteAsWellAsASingleBit()
    {
        var result = Run(new Input("byte.dcf", Dcf.Replace("0x20010001", "0x20010008"))).GetRunResult();
        Assert.Empty(result.Diagnostics);
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("class Tpdo1", code);
        Assert.Contains(".Add(0x2001, 0x00, 8)", code);
        Assert.Contains("public bool Ready", code);
    }

    [Theory]
    [InlineData("1001", true)]
    [InlineData("1005", false)]
    public void CommunicationObjectsRequireAnEligibleAddressEvenWithThePdoFlag(string index, bool eligible)
    {
        var text = Dcf.Replace("0x20010001", "0x20010008").Replace("DataType=1", "DataType=5").Replace("2001", index);
        var result = Run(new Input("communication.dcf", text)).GetRunResult();
        var code = Assert.Single(result.GeneratedTrees).ToString();
        if (eligible)
        {
            Assert.Empty(result.Diagnostics);
            Assert.Contains(".Add(0x1001, 0x00, 8)", code);
        }
        else
        {
            Assert.Contains(result.Diagnostics, d => d.Id == "CKCO004" && d.GetMessage().Contains("not PDO-mappable"));
            Assert.DoesNotContain("class Tpdo1", code);
        }
    }

    [Theory]
    [InlineData("[1A00sub0]", "[1A00sub4]", "UNSIGNED8")]
    [InlineData("ParameterName=Count\nDataType=5", "ParameterName=Count\nDataType=6", "UNSIGNED8")]
    [InlineData("ParameterValue=3", "ParameterValue=broken", "UNSIGNED8")]
    [InlineData("[1800sub1]", "[1800sub3]", "COB-ID")]
    [InlineData("ParameterName=COB-ID\nDataType=7", "ParameterName=COB-ID\nDataType=6", "COB-ID")]
    [InlineData("$NODEID+0x180", "$NODEID+0xFFFFFFFE", "COB-ID")]
    public void InvalidPdoHeadersIdentifyTheMissingOrInvalidWord(string original, string replacement, string reason)
    {
        var text = Dcf.Replace("\r\n", "\n").Replace(original, replacement);
        var result = Run(new Input("header.dcf", text)).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO004" && d.GetMessage().Contains("Tpdo1")
            && d.GetMessage().Contains(reason));
        Assert.DoesNotContain("class Tpdo1", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Theory]
    [InlineData("0x20020108", "0x21110108")]
    [InlineData("0x20010001", "0x20010007")]
    [InlineData("0x20020108", "0x20020109")]
    [InlineData("0x20020108", "0x20020100")]
    [InlineData("0x20020108", "0x20000010")]
    [InlineData("0x20020108", "$NODEID+0x20020108")]
    [InlineData("ParameterValue=3", "ParameterValue=254")]
    [InlineData("ParameterValue=3", "ParameterValue=4")]
    [InlineData("ParameterValue=$NODEID+0x180", "ParameterValue=broken")]
    [InlineData("AccessType=ro", "AccessType=wo")]
    [InlineData("PDOMapping=1", "PDOMapping=0")]
    [InlineData("DataType=3", "DataType=9")]
    public void InvalidMappingNeverProducesAPartialCodec(string oldValue, string newValue)
    {
        var result = Run(new Input("bad.dcf", Dcf.Replace(oldValue, newValue))).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO004" && d.GetMessage().Contains("Tpdo1"));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("class Tpdo1", code);
        Assert.Contains("CreateDescription()", code);
    }

    [Fact]
    public void OverlongTpdoAndReadOnlyRpdoTargetsAreRejectedSeparately()
    {
        var text = Dcf.Replace("DataType=3", "DataType=0x1B")
            .Replace("ParameterValue=0x20000010", "ParameterValue=0x20000040")
            .Replace("DefaultValue=0x20000010", "DefaultValue=0x20010001");
        var result = Run(new Input("wide.dcf", text)).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO004" && d.GetMessage().Contains("exceeds 64 bits"));
        Assert.Contains(result.Diagnostics, d => d.Id == "CKCO004" && d.GetMessage().Contains("incompatible access"));
        var code = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("class Tpdo1", code);
        Assert.DoesNotContain("class Rpdo1", code);
    }

    private static GeneratorDriver Run(params AdditionalText[] files)
        => CSharpGeneratorDriver.Create(new[] { new CanOpenGenerator().AsSourceGenerator() },
                additionalTexts: files, optionsProvider: new OptionsProvider(),
                driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true))
            .RunGenerators(CSharpCompilation.Create("example"));

    private class Input(string path, string? text, string? enabled = "true", string? ns = null, string? name = null) : AdditionalText
    {
        public override string Path => path;
        public AnalyzerConfigOptions Options { get; } = new Options(enabled, ns, name);
        public override SourceText? GetText(CancellationToken cancellationToken = default)
            => text == null ? null : SourceText.From(text);
    }

    private sealed class UnreadableInput() : Input("unreadable.eds", null)
    {
        public override SourceText? GetText(CancellationToken cancellationToken = default)
            => throw new IOException("Cannot read the additional file.");
    }

    private sealed class OptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(null, null, null);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => ((Input)textFile).Options;
    }

    private sealed class Options(string? enabled, string? ns, string? name) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = key switch
            {
                "build_metadata.AdditionalFiles.CanKitGenerate" => enabled ?? "",
                "build_metadata.AdditionalFiles.CanKitNamespace" => ns ?? "",
                "build_metadata.AdditionalFiles.CanKitClass" => name ?? "",
                _ => "",
            };
            return value.Length > 0;
        }
    }
}
