using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using EdsDcfNet;
using EdsDcfNet.Models;
using Microsoft.CodeAnalysis.CSharp;

namespace CanKit.Pro.CANopen.Generator;

// ImmutableArray.Equals compares backing arrays. The incremental boundary needs content equality.
internal sealed class Values<T>(IEnumerable<T> items) : IEquatable<Values<T>>
{
    internal ImmutableArray<T> Items { get; } = items.ToImmutableArray();
    public bool Equals(Values<T>? other) => other != null && Items.SequenceEqual(other.Items);
    public override bool Equals(object? obj) => obj is Values<T> other && Equals(other);
    public override int GetHashCode()
    {
        int hash = 17;
        foreach (var item in Items) hash = unchecked(hash * 31 + (item?.GetHashCode() ?? 0));
        return hash;
    }
}

internal sealed record Device(string Namespace, string Class, Values<Entry> Entries, Values<Layout> Layouts, string Factory)
{
    internal string FullName => Namespace + "." + Class;
}

internal sealed record Entry(ushort Index, byte Subindex, string Name, Scalar Scalar, AccessType Access, bool Pdo, string? Value)
{
    internal bool Read => Access != AccessType.WriteOnly;
    internal bool Write => Access is AccessType.WriteOnly or AccessType.ReadWrite or AccessType.ReadWriteInput or AccessType.ReadWriteOutput;
}

internal sealed record Scalar(ushort Code, string Type)
{
    internal static Scalar? For(ushort code) => code switch
    {
        CanOpenDataType.Boolean => new(code, "bool"),
        CanOpenDataType.Integer8 => new(code, "sbyte"),
        CanOpenDataType.Integer16 => new(code, "short"),
        CanOpenDataType.Integer32 => new(code, "int"),
        CanOpenDataType.Integer64 => new(code, "long"),
        CanOpenDataType.Unsigned8 => new(code, "byte"),
        CanOpenDataType.Unsigned16 => new(code, "ushort"),
        CanOpenDataType.Unsigned32 => new(code, "uint"),
        CanOpenDataType.Unsigned64 => new(code, "ulong"),
        _ => null,
    };

    internal bool Supports(int bits) => CanOpenDataType.TryGetBitLength(Code) == bits
        || (Code == CanOpenDataType.Boolean && bits == 8);
}

internal static class Names
{
    internal static readonly string[] Reserved =
    {
        "Objects", "GetType", "Equals", "GetHashCode", "MemberwiseClone", "ReferenceEquals", "ToString",
        "Finalize", "Encode", "Decode", "Length", "DefaultCobId", "CreateMapping"
    };

    internal static bool Valid(string name) => SyntaxFacts.IsValidIdentifier(name)
        && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None && SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.None
        && !name.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    internal static bool ReservedClass(string name) => name is "Objects" or "Peer" or "CreateDescription"
        || IsPdoName(name);

    internal static string ClassName(string stem)
    {
        var name = Identifier(stem);
        return ReservedClass(name) ? "_" + name : name;
    }

    private static bool IsPdoName(string name) =>
        (name.StartsWith("Tpdo", StringComparison.Ordinal) || name.StartsWith("Rpdo", StringComparison.Ordinal))
        && name.Length > 4 && name.Skip(4).All(char.IsDigit);

    internal static string UniqueMember(string text, ushort index, byte subindex, HashSet<string> names)
    {
        var member = Identifier(text);
        if (names.Add(member)) return member;

        var suffix = $"_{index:X4}_{subindex:X2}";
        var candidate = new StringBuilder(member);
        do
        {
            member = candidate.Append(suffix).ToString();
        } while (!names.Add(member));
        return member;
    }

    private static string Identifier(string text)
    {
        var name = new StringBuilder();
        bool capitalize = false;
        foreach (char c in text)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                capitalize = true;
                continue;
            }
            if (name.Length == 0 && char.IsDigit(c)) name.Append('_');
            name.Append(capitalize ? char.ToUpperInvariant(c) : c);
            capitalize = false;
        }
        var result = name.Length == 0 ? "Unnamed" : name.ToString();
        return Valid(result) && !IsPdoName(result) ? result : "_" + result;
    }
}
