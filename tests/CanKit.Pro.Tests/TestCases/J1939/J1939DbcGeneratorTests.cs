using System.Linq;
using System.Threading;
using AwesomeAssertions;
using CanKit.Pro.J1939.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

public class J1939DbcGeneratorTests
{
    [Fact]
    public void Generator_reports_the_same_file_and_token_as_the_importer()
    {
        var result = Run(new Input("Invalid.dbc", DbcFixtures.Invalid)).GetRunResult();
        var error = Assert.Single(result.Diagnostics);
        error.Id.Should().Be("CKDBC001");
        error.GetMessage().Should().Contain("Motorola");
        var location = error.Location.GetLineSpan();
        location.Path.Should().Be("Invalid.dbc");
        location.StartLinePosition.Should().Be(new LinePosition(1, 20));
        result.GeneratedTrees.Should().BeEmpty();
    }

    [Fact]
    public void Only_selected_dbc_files_are_read()
    {
        var result = Run(new Input("missing.dbc", null, enabled: null),
            new Input("disabled.dbc", null, enabled: "false"),
            new Input("device.eds", null),
            new Input("selected.DBC", "BO_ 2565866624 record: 8 Node", ns: "Vendor.Truck")).GetRunResult();
        result.Diagnostics.Should().BeEmpty();
        Assert.Single(result.GeneratedTrees).ToString().Should().Contain("namespace Vendor.Truck").And.Contain("class _record");
    }

    [Theory]
    [InlineData(null, null, "Could not read")]
    [InlineData("BO_ 2565866624 Engine: 8 Node", "Vendor.class", "CanKitNamespace")]
    [InlineData("BO_ 2565866624 Engine: 8 Node", "Bad-Name", "CanKitNamespace")]
    public void Invalid_file_or_namespace_is_reported_at_the_file_start(string? text, string? ns, string reason)
    {
        var result = Run(new Input("input.dbc", text, ns: ns)).GetRunResult();
        var error = Assert.Single(result.Diagnostics);
        error.Id.Should().Be("CKDBC001");
        error.GetMessage().Should().Contain(reason);
        error.Location.GetLineSpan().Path.Should().Be("input.dbc");
        error.Location.GetLineSpan().StartLinePosition.Should().Be(new LinePosition(0, 0));
        result.GeneratedTrees.Should().BeEmpty();
    }

    [Fact]
    public void A_preexisting_suffixed_name_causes_a_second_suffix_for_types_and_members()
    {
        const string text = """
            BO_ 2565866624 Decode_PgnF005: 8 Node
            BO_ 2565866881 Decode: 8 Node
             SG_ Decode_Bit1 : 0|1@1+ (1,0) [0|1] "" Node
             SG_ Decode : 1|1@1+ (1,0) [0|1] "" Node
            """;
        var result = Run(new Input("collisions.dbc", text)).GetRunResult();
        result.Diagnostics.Should().BeEmpty();
        var source = result.Results.Single().GeneratedSources.Single(s => s.HintName == "PGN_F005.g.cs");
        var code = source.SourceText.ToString();
        code.Should().Contain("class Decode_PgnF005_PgnF005")
            .And.Contain("void WriteDecode_Bit1(")
            .And.Contain("void WriteDecode_Bit1_Bit1(");
    }

    [Fact]
    public void Duplicate_pgn_in_different_files_is_an_error_at_both_locations()
    {
        var result = Run(new Input("one.dbc", "BO_ 2364486529 First: 2 Node"),
            new Input("two.dbc", "BO_ 2565817728 Second: 8 Node")).GetRunResult();
        result.Diagnostics.Select(d => d.Location.GetLineSpan().Path).Should().Equal("one.dbc", "two.dbc");
        result.GeneratedTrees.Should().BeEmpty();
    }

    [Fact]
    public void Names_are_independent_of_file_order_and_an_edit_reuses_unaffected_steps()
    {
        var vehicle = new Input("Vehicle.dbc", DbcFixtures.Vehicle);
        var other = new Input("Other.dbc", DbcFixtures.Other);
        var driver = Run(vehicle, other);
        var original = driver.GetRunResult();
        original.Diagnostics.Should().BeEmpty();
        original.GeneratedTrees.Should().HaveCount(4);
        Run(other, vehicle).GetRunResult().GeneratedTrees.Select(t => t.ToString())
            .Should().Equal(original.GeneratedTrees.Select(t => t.ToString()));

        var change = new Input(vehicle.Path, DbcFixtures.Vehicle.Replace("0.125", "0.25"));
        var result = driver.ReplaceAdditionalText(vehicle, change)
            .RunGenerators(CSharpCompilation.Create("consumer")).GetRunResult().Results.Single();
        foreach (var name in new[] { "ParseDbc", "EmitDbc" })
        {
            var reasons = result.TrackedSteps[name].SelectMany(step => step.Outputs).Select(o => o.Reason);
            reasons.Count(r => r == IncrementalStepRunReason.Cached).Should().Be(2);
        }
    }

    private static GeneratorDriver Run(params AdditionalText[] files)
        => CSharpGeneratorDriver.Create(new[] { new J1939DbcGenerator().AsSourceGenerator() },
                additionalTexts: files, optionsProvider: new OptionsProvider(),
                driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true))
            .RunGenerators(CSharpCompilation.Create("consumer"));

    private sealed class Input(string path, string? text, string? enabled = "true", string? ns = null) : AdditionalText
    {
        public override string Path => path;
        public AnalyzerConfigOptions Options { get; } = new Options(enabled, ns);
        public override SourceText? GetText(CancellationToken cancellationToken = default)
            => text is null ? null : SourceText.From(text);
    }

    private sealed class OptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(null, null);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => ((Input)textFile).Options;
    }

    private sealed class Options(string? enabled, string? ns) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = key switch
            {
                "build_metadata.AdditionalFiles.CanKitGenerate" => enabled ?? "",
                "build_metadata.AdditionalFiles.CanKitNamespace" => ns ?? "",
                _ => "",
            };
            return value.Length > 0;
        }
    }
}
