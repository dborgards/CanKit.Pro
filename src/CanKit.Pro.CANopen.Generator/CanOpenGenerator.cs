using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using EdsDcfNet;
using EdsDcfNet.Diagnostics;
using EdsDcfNet.Exceptions;
using EdsDcfNet.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace CanKit.Pro.CANopen.Generator;

/// <summary>Generates a device API for each explicitly selected CiA 306 description.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class CanOpenGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor Invalid = new("CKCO001", "Invalid device description",
        "{0}", "CanKit", DiagnosticSeverity.Error, isEnabledByDefault: true);
    private static readonly DiagnosticDescriptor Unsupported = new("CKCO002", "Unsupported device feature",
        "{0}", "CanKit", DiagnosticSeverity.Warning, isEnabledByDefault: true);
    private static readonly DiagnosticDescriptor Repair = new("CKCO003", "Device description parser diagnostic",
        "{0}", "CanKit", DiagnosticSeverity.Warning, isEnabledByDefault: true);
    private static readonly DiagnosticDescriptor Mapping = new("CKCO004", "Unsupported PDO layout",
        "{0}", "CanKit", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private sealed record Input(AdditionalText File, string Namespace, string Class);
    private sealed record Finding(DiagnosticDescriptor Rule, string Message, TextSpan Span, LinePositionSpan Lines);
    private sealed record Result(string Path, Device? Device, Values<Finding> Findings);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var devices = context.AdditionalTextsProvider
            .Where(static f => f.Path.EndsWith(".eds", StringComparison.OrdinalIgnoreCase)
                || f.Path.EndsWith(".dcf", StringComparison.OrdinalIgnoreCase))
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, _) =>
            {
                var options = pair.Right.GetOptions(pair.Left);
                string Get(string name, string fallback) =>
                    options.TryGetValue("build_metadata.AdditionalFiles." + name, out var value)
                    && !string.IsNullOrEmpty(value) ? value : fallback;

                if (!string.Equals(Get("CanKitGenerate", ""), "true", StringComparison.OrdinalIgnoreCase)) return null;
                return new Input(pair.Left, Get("CanKitNamespace", "CanKit.Pro.CANopen.Generated"),
                    Get("CanKitClass", Names.ClassName(Path.GetFileNameWithoutExtension(pair.Left.Path))));
            })
            .Where(static input => input != null)
            .Select(static (input, token) => Parse(input!, token)).WithTrackingName("ParseCanOpen");

        context.RegisterSourceOutput(devices, static (context, result) =>
        {
            foreach (var f in result.Findings.Items)
                context.ReportDiagnostic(Diagnostic.Create(f.Rule, Location.Create(result.Path, f.Span, f.Lines), f.Message));
        });

        // Only type names cross file boundaries. A value change in one file leaves the
        // collision check and emission of all other devices cached.
        var valid = devices.Where(static result => result.Device != null);
        var names = valid.Select(static (result, _) => result.Device!.FullName).Collect();
        var outputs = valid.Combine(names).Select(static (pair, _) =>
        {
            var device = pair.Left.Device!;
            // Roslyn compares hint names without regard to case.
            bool conflict = pair.Right.Count(n => StringComparer.OrdinalIgnoreCase.Equals(n, device.FullName)) > 1
                || pair.Right.Any(n => n.StartsWith(device.FullName + ".", StringComparison.Ordinal));
            return (pair.Left.Path, device, conflict);
        }).Select(static (item, token) => (item.Path, item.device.FullName,
            Code: item.conflict ? null : Emitter.Emit(item.device, token))).WithTrackingName("EmitCanOpen");

        context.RegisterSourceOutput(outputs, static (context, result) =>
        {
            if (result.Code == null)
                context.ReportDiagnostic(Diagnostic.Create(Invalid, Location.Create(result.Path, default, default),
                    $"Conflicting generated type '{result.FullName}'. Set CanKitNamespace or CanKitClass."));
            else context.AddSource(result.FullName + ".g.cs", SourceText.From(result.Code, Encoding.UTF8));
        });
    }

    internal static TextSpan DiagnosticSpan(SourceText source, IReadOnlyDictionary<string, int> sections, string? section, int? line)
    {
        int number = line.GetValueOrDefault();
        if (number <= 0 && section != null) sections.TryGetValue(section, out number);
        return source.Lines[number > 0 && number <= source.Lines.Count ? number - 1 : 0].Span;
    }

    private static Result Parse(Input input, CancellationToken token)
    {
        SourceText? source = null;
        var findings = new List<Finding>();
        var sections = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Report(DiagnosticDescriptor rule, string message, string? section = null, int? line = null)
        {
            var text = source ?? SourceText.From("");
            var span = DiagnosticSpan(text, sections, section, line);
            findings.Add(new Finding(rule, message, span, text.Lines.GetLinePositionSpan(span)));
        }

        Result Error(string reason, string? section = null, int? line = null)
        {
            Report(Invalid, reason, section, line);
            return new Result(input.File.Path, null, new(findings));
        }

        try
        {
            source = input.File.GetText(token);
            if (source == null) return Error("Could not read the device description.");
            if (!input.Namespace.Split('.').All(Names.Valid)) return Error("Invalid CanKitNamespace.");
            if (!Names.Valid(input.Class) || Names.ReservedClass(input.Class)) return Error("Invalid or reserved CanKitClass.");

            foreach (var line in source.Lines)
            {
                token.ThrowIfCancellationRequested();
                var text = line.ToString().Trim();
                int end = text.IndexOf(']');
                if (end > 1 && text[0] == '[')
                    sections[text.Substring(1, end - 1).Trim()] = line.LineNumber + 1;
            }

            ElectronicDataSheet? eds = null;
            DeviceConfigurationFile? dcf = null;
            IReadOnlyList<ParseDiagnostic> diagnostics;
            if (input.File.Path.EndsWith(".dcf", StringComparison.OrdinalIgnoreCase))
            {
                var result = CanOpenFile.Dcf.ReadStringWithDiagnostics(source.ToString());
                dcf = result.Model;
                diagnostics = result.Diagnostics;
            }
            else
            {
                var result = CanOpenFile.Eds.ReadStringWithDiagnostics(source.ToString());
                eds = result.Model;
                diagnostics = result.Diagnostics;
            }
            var unreliable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var diagnostic in diagnostics)
            {
                string section = diagnostic.Path.Split('.', '/')[0].Trim('[', ']');
                Report(Repair, diagnostic.ToString(), section, diagnostic.Line);
                if (diagnostic.Code is ParseDiagnosticCodes.UnknownAccessTypeToken or ParseDiagnosticCodes.InvalidDataType
                    or ParseDiagnosticCodes.InvalidObjectType)
                    unreliable.Add(section);
            }

            var od = eds?.ObjectDictionary ?? dcf!.ObjectDictionary;
            var info = eds?.DeviceInfo ?? dcf!.DeviceInfo;
            if (od.Objects.Count == 0) return Error("No object dictionary entries were found.");
            foreach (var missing in od.MandatoryObjects.Concat(od.OptionalObjects).Concat(od.ManufacturerObjects)
                         .Distinct().Where(i => !od.Objects.ContainsKey(i)))
                Report(Unsupported, $"Object 0x{missing:X4} is listed but its section is missing.");
            if (info.CompactPdo != 0)
                Report(Unsupported, "CompactPDO is not expanded. Only explicit PDO records are generated.", "DeviceInfo");
            if (info.DynamicChannelsSupported != 0 || (eds?.DynamicChannels ?? dcf?.DynamicChannels) != null)
                Report(Unsupported, "Dynamic channels are not expanded.", "DeviceInfo");
            if ((eds?.SupportedModules ?? dcf!.SupportedModules).Count != 0 || dcf?.ConnectedModules.Count > 0)
                Report(Unsupported, "Module definitions are not expanded.", "SupportedModules");

            var names = new HashSet<string>(Names.Reserved, StringComparer.Ordinal) { input.Class };
            var entries = new List<Entry>();
            foreach (var obj in od.Objects.Values.OrderBy(o => o.Index))
            {
                token.ThrowIfCancellationRequested();
                void Add(byte sub, string name, ushort? type, AccessType access, bool pdo, string? value, string section)
                {
                    if (unreliable.Contains(section) || unreliable.Contains($"{obj.Index:X4}")) return;
                    if (obj.Index < 0x1000 || type == null || Scalar.For(type.Value) is not { } scalar)
                    {
                        Report(Unsupported, $"0x{obj.Index:X4}:{sub:X2} has no supported scalar SDO type. Skipping typed access.", section);
                        return;
                    }
                    var member = Names.UniqueMember(name, obj.Index, sub, names);
                    entries.Add(new Entry(obj.Index, sub, member, scalar, access, pdo, value));
                }

                if (obj.SubObjects.Count == 0)
                    Add(0, obj.ParameterName, obj.DataType, obj.AccessType, obj.PdoMapping,
                        DescriptionValues.Effective(obj.ParameterValue, obj.DefaultValue), $"{obj.Index:X4}");
                foreach (var sub in obj.SubObjects.Values.OrderBy(s => s.SubIndex))
                    Add(sub.SubIndex, sub.ParameterName, sub.DataType, sub.AccessType, sub.PdoMapping,
                        DescriptionValues.Effective(sub.ParameterValue, sub.DefaultValue), $"{obj.Index:X4}sub{sub.SubIndex:X}");
            }

            var layouts = new Values<Layout>(Layout.Read(od.Objects.Keys, entries,
                (section, reason) => Report(Mapping, reason, section)));
            var factory = DescriptionEmitter.Factory(info, od, dcf?.DeviceCommissioning, diagnostics, token);
            return new Result(input.File.Path, new Device(input.Namespace, input.Class, new(entries), layouts, factory), new(findings));
        }
        catch (EdsParseException ex)
        {
            return Error(ex.Message, ex.SectionName, ex.LineNumber);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
                                   or ArgumentException or OverflowException or NotSupportedException)
        {
            return Error(ex.Message);
        }
    }
}
