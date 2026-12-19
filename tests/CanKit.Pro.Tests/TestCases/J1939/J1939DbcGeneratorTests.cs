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
        var result = Run(new Input("Invalid.dbc", J1939DbcTests.Fixture("Invalid.dbc"))).GetRunResult();
        var error = Assert.Single(result.Diagnostics);
        error.Id.Should().Be("CKDBC001");
        error.GetMessage().Should().Contain("Motorola");
        var location = error.Location.GetLineSpan();
        location.Path.Should().Be("Invalid.dbc");
        location.StartLinePosition.Should().Be(new LinePosition(1, 20));
        result.GeneratedTrees.Should().BeEmpty();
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
        var vehicle = new Input("Vehicle.dbc", J1939DbcTests.Fixture("Vehicle.dbc"));
        var other = new Input("Other.dbc", J1939DbcTests.Fixture("Other.dbc"));
        var driver = Run(vehicle, other);
        var original = driver.GetRunResult();
        original.Diagnostics.Should().BeEmpty();
        original.GeneratedTrees.Should().HaveCount(4);
        Run(other, vehicle).GetRunResult().GeneratedTrees.Select(t => t.ToString())
            .Should().Equal(original.GeneratedTrees.Select(t => t.ToString()));

        var change = new Input(vehicle.Path, J1939DbcTests.Fixture("Vehicle.dbc").Replace("0.125", "0.25"));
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

    private sealed class Input(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }

    private sealed class OptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options();
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

        private sealed class Options : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value)
            {
                value = key == "build_metadata.AdditionalFiles.CanKitGenerate" ? "true" : "";
                return value.Length > 0;
            }
        }
    }
}
