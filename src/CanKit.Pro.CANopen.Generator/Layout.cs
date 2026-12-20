using System;
using System.Collections.Generic;
using System.Linq;
using EdsDcfNet;
using EdsDcfNet.Models;

namespace CanKit.Pro.CANopen.Generator;

internal sealed record Field(Entry Entry, int Offset, int Width);
internal sealed record Layout(string Name, string CobId, Values<Field> Fields, int Bits)
{
    internal static IEnumerable<Layout> Read(IEnumerable<ushort> indices, List<Entry> entries, Action<string, string> warn)
    {
        var lookup = entries.ToDictionary(e => (e.Index, e.Subindex));
        foreach (var index in indices.Where(i => i is >= 0x1600 and <= 0x17FF or >= 0x1A00 and <= 0x1BFF).OrderBy(i => i))
        {
            bool transmit = index >= 0x1A00;
            var name = (transmit ? "Tpdo" : "Rpdo") + ((index & 0x1FF) + 1);
            if (TryRead(out var result) is { } problem)
                warn($"{index:X4}", $"{name} (0x{index:X4}): {problem}. No codec was generated.");
            else if (result != null)
                yield return result;

            string? TryRead(out Layout? layout)
            {
                layout = null;
                if (!lookup.TryGetValue((index, 0), out var countEntry) || countEntry.Scalar.Code != CanOpenDataType.Unsigned8
                    || DescriptionValues.Unsigned(countEntry.Value, null) is not uint count || count > 64)
                    return "expected a fixed UNSIGNED8 mapping count in 0..64";
                if (count == 0) return null;

                if (!lookup.TryGetValue(((ushort)(index - 0x200), 1), out var cob) || cob.Scalar.Code != CanOpenDataType.Unsigned32
                    || DescriptionValues.Unsigned(cob.Value, 1) == null || DescriptionValues.Unsigned(cob.Value, 127) == null)
                    return "missing or invalid COB-ID word";

                var fields = new List<Field>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                int offset = 0;
                for (byte slot = 1; slot <= count; slot++)
                {
                    if (!lookup.TryGetValue((index, slot), out var mapping) || mapping.Scalar.Code != CanOpenDataType.Unsigned32
                        || DescriptionValues.Unsigned(mapping.Value, null) is not uint word)
                        return $"slot {slot} requires a fixed UNSIGNED32 mapping";
                    ushort target = (ushort)(word >> 16);
                    byte sub = (byte)((word >> 8) & 255);
                    int width = (byte)(word & 255);
                    string address = $"0x{target:X4}:{sub:X2}";
                    if (!lookup.TryGetValue((target, sub), out var entry))
                        return $"slot {slot} refers to missing or unsupported entry {address}";
                    if (!entry.Pdo || (target <= 0x1FFF && !DescriptionValues.IsCommunicationPdoTarget(target, sub)))
                        return $"{address} is not PDO-mappable";
                    if (transmit ? !entry.Read || entry.Access == AccessType.ReadWriteOutput
                        : !entry.Write || entry.Access == AccessType.ReadWriteInput)
                        return $"{address} has incompatible access";
                    if (!entry.Scalar.Supports(width))
                        return $"{address} cannot be mapped as {width} bits";
                    if (offset + width > 64) return "the payload exceeds 64 bits";
                    if (!seen.Add(entry.Name)) return $"repeated entry {address} is unsupported";
                    fields.Add(new Field(entry, offset, width));
                    offset += width;
                }
                layout = new Layout(name, cob.Value!, new(fields), offset);
                return null;
            }
        }
    }
}
