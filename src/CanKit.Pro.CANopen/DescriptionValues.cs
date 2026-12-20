using System;
using System.Globalization;
using EdsDcfNet;
using EdsDcfNet.Utilities;

namespace CanKit.Pro.CANopen;

// Linked into the analyzer so its fixed layouts use the node's value and mapping rules
// without bringing the CANopen stack into the compiler's load context.
internal static class DescriptionValues
{
    /// <summary>A DCF's <c>ParameterValue</c> overrides the <c>DefaultValue</c> it was commissioned from.</summary>
    internal static string? Effective(string? parameter, string? fallback)
        => string.IsNullOrEmpty(parameter) ? fallback : parameter;

    internal static uint? Unsigned(string? text, byte? nodeId)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            return Convert.ToUInt32(
                CanOpenValueConverter.Parse(text!, CanOpenDataType.Unsigned32, nodeId),
                CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or NotSupportedException
                                   or ArgumentException or InvalidCastException)
        {
            return null;
        }
    }

    // CiA 301 explicitly marks these communication entries as optionally PDO-mappable.
    // All still need their own PDOMapping flag and direction/access check.
    internal static bool IsCommunicationPdoTarget(ushort index, byte subindex)
    {
        if (index is 0x1001 or 0x1002 or 0x1013) return subindex == 0;
        if (index == 0x1026) return subindex is >= 1 and <= 3;
        return index is >= 0x1200 and <= 0x12FF && subindex is 1 or 2;
    }
}
