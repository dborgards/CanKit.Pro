using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using EdsDcfNet.Diagnostics;
using EdsDcfNet.Models;
using Microsoft.CodeAnalysis.CSharp;

namespace CanKit.Pro.CANopen.Generator;

internal static class DescriptionEmitter
{
    internal static string Literal(string? text) => text == null ? "null" : SymbolDisplay.FormatLiteral(text, true);
    private static string Bool(bool value) => value ? "true" : "false";

    // Copy the model consumed by OpenNode. In particular keep both value strings untouched:
    // only the node knows the effective node ID, and the loader owns conversion and recovery.
    internal static string Factory(DeviceInfo info, EdsDcfNet.Models.ObjectDictionary od, DeviceCommissioning? commissioning,
        IReadOnlyList<ParseDiagnostic> diagnostics, CancellationToken token)
    {
        var model = commissioning == null ? "ElectronicDataSheet" : "DeviceConfigurationFile";
        var method = commissioning == null ? "FromEds" : "FromDcf";
        var rates = info.SupportedBaudRates;
        var code = new StringBuilder($$"""
                public static global::CanKit.Pro.CANopen.CanOpenDeviceDescription CreateDescription()
                {
                    var model = new global::EdsDcfNet.Models.{{model}}();
                    var info = model.DeviceInfo;
                    info.VendorName = {{Literal(info.VendorName)}};
                    info.VendorNumber = {{info.VendorNumber}}U;
                    info.ProductName = {{Literal(info.ProductName)}};
                    info.ProductNumber = {{info.ProductNumber}}U;
                    info.RevisionNumber = {{info.RevisionNumber}}U;
                    info.OrderCode = {{Literal(info.OrderCode)}};
                    info.LssSupported = {{Bool(info.LssSupported)}};
                    info.Granularity = {{info.Granularity}};
                    info.NrOfRxPdo = {{info.NrOfRxPdo}};
                    info.NrOfTxPdo = {{info.NrOfTxPdo}};
                    info.CANopenSafetySupported = {{Bool(info.CANopenSafetySupported)}};
                    info.SimpleBootUpMaster = {{Bool(info.SimpleBootUpMaster)}};
                    info.SimpleBootUpSlave = {{Bool(info.SimpleBootUpSlave)}};
                    info.GroupMessaging = {{Bool(info.GroupMessaging)}};
                    info.CompactPdo = {{info.CompactPdo}};
                    info.DynamicChannelsSupported = {{info.DynamicChannelsSupported}};
                    info.SupportedBaudRates = new global::EdsDcfNet.Models.BaudRates {
                        BaudRate10 = {{Bool(rates.BaudRate10)}}, BaudRate20 = {{Bool(rates.BaudRate20)}},
                        BaudRate50 = {{Bool(rates.BaudRate50)}}, BaudRate100 = {{Bool(rates.BaudRate100)}},
                        BaudRate125 = {{Bool(rates.BaudRate125)}}, BaudRate250 = {{Bool(rates.BaudRate250)}},
                        BaudRate500 = {{Bool(rates.BaudRate500)}}, BaudRate800 = {{Bool(rates.BaudRate800)}},
                        BaudRate1000 = {{Bool(rates.BaudRate1000)}}, AutoBaudRate = {{Bool(rates.AutoBaudRate)}}
                    };
                    var od = model.ObjectDictionary;

            """);
        if (commissioning is { } dc)
        {
            code.AppendLine($"        model.DeviceCommissioning.NodeId = {dc.NodeId};");
            code.AppendLine($"        model.DeviceCommissioning.NodeName = {Literal(dc.NodeName)};");
            code.AppendLine($"        model.DeviceCommissioning.Baudrate = {dc.Baudrate};");
            code.AppendLine($"        model.DeviceCommissioning.NetNumber = {dc.NetNumber}U;");
            code.AppendLine($"        model.DeviceCommissioning.NetworkName = {Literal(dc.NetworkName)};");
            code.AppendLine($"        model.DeviceCommissioning.CANopenManager = {Bool(dc.CANopenManager)};");
        }
        foreach (var index in od.MandatoryObjects) code.AppendLine($"        od.MandatoryObjects.Add(0x{index:X4});");
        foreach (var index in od.OptionalObjects) code.AppendLine($"        od.OptionalObjects.Add(0x{index:X4});");
        foreach (var index in od.ManufacturerObjects) code.AppendLine($"        od.ManufacturerObjects.Add(0x{index:X4});");
        foreach (var pair in od.DummyUsage.OrderBy(p => p.Key))
            code.AppendLine($"        od.DummyUsage.Add(0x{pair.Key:X4}, {Bool(pair.Value)});");

        foreach (var obj in od.Objects.Values.OrderBy(o => o.Index))
        {
            token.ThrowIfCancellationRequested();
            code.AppendLine($"        od.Objects.Add(0x{obj.Index:X4}, new global::EdsDcfNet.Models.CanOpenObject {{");
            code.AppendLine($"            Index = 0x{obj.Index:X4}, SubNumber = {obj.SubNumber?.ToString(CultureInfo.InvariantCulture) ?? "null"}, CompactSubObj = {obj.CompactSubObj?.ToString(CultureInfo.InvariantCulture) ?? "null"},");
            WriteEntry(obj.ParameterName, obj.ObjectType, obj.DataType, obj.AccessType, obj.DefaultValue, obj.ParameterValue,
                obj.PdoMapping, obj.SrdoMappingSpecified, obj.SrdoMapping, obj.LowLimit, obj.HighLimit, obj.ObjFlags, obj.InvertedSrad);
            foreach (var sub in obj.SubObjects.Values.OrderBy(s => s.SubIndex))
            {
                code.AppendLine($"        od.Objects[0x{obj.Index:X4}].SubObjects.Add({sub.SubIndex}, new global::EdsDcfNet.Models.CanOpenSubObject {{");
                code.AppendLine($"            SubIndex = {sub.SubIndex},");
                WriteEntry(sub.ParameterName, sub.ObjectType, sub.DataType, sub.AccessType, sub.DefaultValue, sub.ParameterValue,
                    sub.PdoMapping, sub.SrdoMappingSpecified, sub.SrdoMapping, sub.LowLimit, sub.HighLimit, sub.ObjFlags, sub.InvertedSrad);
            }
        }

        code.AppendLine($"        return global::CanKit.Pro.CANopen.CanOpenDeviceDescription.{method}(model, new global::EdsDcfNet.Diagnostics.ParseDiagnostic[] {{");
        foreach (var d in diagnostics)
        {
            code.AppendLine($"            new global::EdsDcfNet.Diagnostics.ParseDiagnostic(global::EdsDcfNet.Diagnostics.ParseSeverity.{d.Severity}, " +
                $"{Literal(d.Code)}, {Literal(d.Path)}, {Literal(d.Message)}, {d.Line?.ToString(CultureInfo.InvariantCulture) ?? "null"}, {Literal(d.RawValue)}, {Literal(d.CoercedTo)}),");
        }
        code.AppendLine("        });");
        code.AppendLine("    }");
        return code.ToString();

        void WriteEntry(string name, byte kind, ushort? type, AccessType access, string? fallback, string? parameter,
            bool pdo, bool hasSrdo, bool srdo, string? low, string? high, uint flags, string? inverted)
        {
            code.AppendLine($"            ParameterName = {Literal(name)}, ObjectType = {kind}, DataType = {type?.ToString(CultureInfo.InvariantCulture) ?? "null"},");
            code.AppendLine($"            AccessType = global::EdsDcfNet.Models.AccessType.{access}, PdoMapping = {Bool(pdo)},");
            if (hasSrdo) code.AppendLine($"            SrdoMapping = {Bool(srdo)},");
            code.AppendLine($"            DefaultValue = {Literal(fallback)}, ParameterValue = {Literal(parameter)},");
            code.AppendLine($"            LowLimit = {Literal(low)}, HighLimit = {Literal(high)}, ObjFlags = {flags}U, InvertedSrad = {Literal(inverted)}");
            code.AppendLine("        });");
        }
    }
}
