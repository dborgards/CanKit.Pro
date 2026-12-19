using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace CanKit.Pro.J1939.Generator;

/// <summary>Generates typed J1939 payloads from DBC AdditionalFiles marked CanKitGenerate.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class J1939DbcGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor Invalid = new("CKDBC001", "Invalid J1939 DBC input",
        "{0}", "CanKit", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private sealed record Input(string Path, string Namespace, string? Text);
    private sealed record Entry(string Namespace, J1939DbcMessage? Message, Location Location, string? Error);
    private sealed record Output(string Namespace, string Name, J1939DbcMessage? Message, Diagnostic? Diagnostic);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".dbc", StringComparison.OrdinalIgnoreCase))
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, token) =>
            {
                var options = pair.Right.GetOptions(pair.Left);
                if (!options.TryGetValue("build_metadata.AdditionalFiles.CanKitGenerate", out var enabled)
                    || !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase)) return null;

                options.TryGetValue("build_metadata.AdditionalFiles.CanKitNamespace", out var ns);
                return new Input(pair.Left.Path, string.IsNullOrEmpty(ns) ? "CanKit.Pro.J1939.Generated" : ns!,
                    pair.Left.GetText(token)?.ToString());
            })
            .Where(static file => file is not null)
            .SelectMany(static (file, token) => Parse(file!, token)).WithTrackingName("ParseDbc");

        // Only naming and PGN uniqueness need the other files. Preserve the individual message
        // objects so the downstream emitter can stay cached for unchanged files.
        var outputs = files.Collect().SelectMany(static (entries, _) => Resolve(entries))
            .Select(static (item, _) => (item.Diagnostic, Hint: $"PGN_{item.Message?.Pgn:X}.g.cs",
                Code: item.Message is null ? null : Emitter.Emit(item.Namespace, item.Name, item.Message)))
            .WithTrackingName("EmitDbc");

        context.RegisterSourceOutput(outputs, static (context, result) =>
        {
            if (result.Diagnostic is { } diagnostic) context.ReportDiagnostic(diagnostic);
            else context.AddSource(result.Hint, SourceText.From(result.Code!, Encoding.UTF8));
        });
    }

    private static ImmutableArray<Entry> Parse(Input file, CancellationToken token)
    {
        var text = SourceText.From(file.Text ?? "");
        Location At(int line, int column)
        {
            var span = new TextSpan(text.Lines[line - 1].Start + column - 1, 0);
            return Location.Create(file.Path, span, text.Lines.GetLinePositionSpan(span));
        }

        ImmutableArray<Entry> Error(string reason, int line = 1, int column = 1)
            => ImmutableArray.Create(new Entry(file.Namespace, null, At(line, column), reason));

        if (file.Text is null) return Error("Could not read the DBC file.");
        if (!file.Namespace.Split('.').All(part => SyntaxFacts.IsValidIdentifier(part) &&
                SyntaxFacts.GetKeywordKind(part) == SyntaxKind.None))
            return Error("CanKitNamespace must be a dot-separated C# namespace without keywords.");

        try
        {
            var entries = ImmutableArray.CreateBuilder<Entry>();
            foreach (var message in J1939Dbc.Parse(file.Text, file.Path))
            {
                token.ThrowIfCancellationRequested();
                entries.Add(new Entry(file.Namespace, message, At(message.Line, message.Column), null));
            }
            return entries.ToImmutable();
        }
        catch (J1939DbcException ex)
        {
            return Error(ex.Reason, ex.Line, ex.Column);
        }
    }

    private static ImmutableArray<Output> Resolve(ImmutableArray<Entry> entries)
    {
        var result = ImmutableArray.CreateBuilder<Output>();
        // A type and a child namespace cannot share a fully qualified name.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ns in entries.Select(e => e.Namespace).Distinct(StringComparer.Ordinal))
        {
            names.Add(ns);
            for (int i = ns.IndexOf('.'); i >= 0; i = ns.IndexOf('.', i + 1))
                names.Add(ns.Substring(0, i));
        }
        var groups = entries.Where(e => e.Message != null).ToLookup(e => e.Message!.Pgn);
        foreach (var entry in entries.OrderBy(e => e.Message?.Pgn))
        {
            var message = entry.Message;
            string? error = entry.Error;
            if (message != null && groups[message.Pgn].Count() > 1)
                error = $"Ambiguous PGN 0x{message.Pgn:X} in multiple selected DBC files.";

            if (error != null)
            {
                result.Add(new Output("", "", null, Diagnostic.Create(Invalid, entry.Location, error)));
                continue;
            }

            string name = Emitter.Identifier(message!.Name);
            while (Emitter.Reserved.Contains(name) || !names.Add(entry.Namespace + "." + name))
                name += $"_Pgn{message.Pgn:X}";
            result.Add(new Output(entry.Namespace, name, message, null));
        }
        return result.ToImmutable();
    }
}
