using System;

namespace CanKit.Pro.J1939;

/// <summary>Malformed or unsupported DBC input. Line and column are one-based.</summary>
public sealed class J1939DbcException : FormatException
{
    internal J1939DbcException(string path, int line, int column, string reason)
        : base($"{path}({line},{column}): {reason}")
    {
        Path = path;
        Line = line;
        Column = column;
        Reason = reason;
    }

    /// <summary>Path supplied to the importer.</summary>
    public string Path { get; }
    /// <summary>One-based line number.</summary>
    public int Line { get; }
    /// <summary>One-based column number.</summary>
    public int Column { get; }
    /// <summary>Explanation without the location prefix.</summary>
    public string Reason { get; }
}
