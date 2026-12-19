using System.Collections.Generic;
using CanKit.Pro.Addressing;

namespace CanKit.Pro.J1939;

/// <summary>One BO_ declaration and its signals. Addresses and priority describe the DBC
/// identifier, not the current participants on the network.</summary>
public sealed class J1939DbcMessage
{
    internal J1939DbcMessage(string name, J1939Fields fields, int length, int line, int column,
        IReadOnlyList<J1939DbcSignal> signals)
    {
        Name = name;
        Fields = fields;
        Length = length;
        Line = line;
        Column = column;
        Signals = signals;
    }

    /// <summary>Original BO_ identifier.</summary>
    public string Name { get; }
    /// <summary>Routing fields from the declared extended identifier.</summary>
    public J1939Fields Fields { get; }
    /// <summary>PGN with any PDU1 destination removed.</summary>
    public uint Pgn => Fields.Pgn;
    /// <summary>Declared payload length in bytes.</summary>
    public int Length { get; }
    /// <summary>Signals in declaration order.</summary>
    public IReadOnlyList<J1939DbcSignal> Signals { get; }
    /// <summary>One-based line of the message declaration.</summary>
    public int Line { get; }
    /// <summary>One-based column of the message declaration.</summary>
    public int Column { get; }
}
