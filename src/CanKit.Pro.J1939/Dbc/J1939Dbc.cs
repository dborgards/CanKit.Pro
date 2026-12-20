using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using CanKit.Pro.Addressing;

namespace CanKit.Pro.J1939;

/// <summary>Reads extended J1939 BO_ declarations with fixed Intel SG_ fields and SPN assignments.</summary>
public static class J1939Dbc
{
    /// <summary>Imports a DBC document from text. The path is used only for diagnostics.</summary>
    /// <exception cref="J1939DbcException">The document is malformed, ambiguous or unsupported.</exception>
    public static IReadOnlyList<J1939DbcMessage> Parse(string text, string path = "<input>")
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        if (path is null) throw new ArgumentNullException(nameof(path));

        var messages = new List<J1939DbcMessage>();
        var pgns = new Dictionary<uint, J1939DbcMessage>();
        var fields = new Dictionary<(uint Id, string Name), (List<J1939DbcSignal> Signals, int Index)>();
        List<J1939DbcSignal>? signals = null;
        string?[] occupied = Array.Empty<string?>();
        uint id = 0;
        bool symbols = false;
        int number = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } source)
        {
            var line = new Line(source, path, ++number);
            if (line.End) continue;
            int column = line.Column;
            string tag = line.Identifier();
            // The NS_ header lists bare keywords (including unsupported ones) as data.
            if (symbols && line.End && tag != "BO_" && tag != "SG_") continue;
            symbols = false;
            switch (tag)
            {
                case "NS_":
                    line.Expect(':');
                    symbols = true;
                    break;
                case "BO_":
                    id = line.Unsigned();
                    if ((id & 0xE0000000u) != 0x80000000u)
                        throw line.Error("Expected a 29-bit J1939 identifier with DBC extended flag (bit 31).", column);
                    var address = J1939Id.Decompose(id & CanIdRange.ExtendedMax);
                    if (pgns.TryGetValue(address.Pgn, out var previous))
                        throw line.Error($"Ambiguous PGN 0x{address.Pgn:X}. Already declared on line {previous.Line}.", column);
                    line.Separator();
                    string name = line.Identifier();
                    line.Expect(':');
                    int length = line.Integer(0, 1785, "Payload length");
                    line.Separator();
                    line.Identifier(); // transmitter
                    line.Finish();
                    occupied = new string?[length * 8];
                    signals = new List<J1939DbcSignal>();
                    var message = new J1939DbcMessage(name, address, length, number, column, signals.AsReadOnly());
                    messages.Add(message);
                    pgns.Add(message.Pgn, message);
                    break;
                case "SG_":
                    if (signals is null) throw line.Error("Signal without a preceding BO_ message.", column);
                    var signal = ReadSignal(line);
                    if (signal.StartBit + signal.BitLength > occupied.Length)
                        throw line.Error($"Signal '{signal.Name}' extends past the payload.", column);
                    if (fields.ContainsKey((id, signal.Name)))
                        throw line.Error($"Duplicate signal '{signal.Name}' in this message.", column);
                    for (int bit = signal.StartBit; bit < signal.StartBit + signal.BitLength; bit++)
                    {
                        if (occupied[bit] is { } other)
                            throw line.Error($"Signal '{signal.Name}' overlaps '{other}' at bit {bit}.", column);
                        occupied[bit] = signal.Name;
                    }
                    fields.Add((id, signal.Name), (signals, signals.Count));
                    signals.Add(signal);
                    break;
                case "BA_":
                    if (line.Quoted() != "SPN") break;
                    if (line.Identifier() != "SG_") throw line.Error("SPN requires a signal assignment.", column);
                    uint messageId = line.Unsigned();
                    line.Separator();
                    string signalName = line.Identifier();
                    if (!fields.TryGetValue((messageId, signalName), out var field))
                        throw line.Error($"Unknown signal '{signalName}' on message {messageId}.", column);
                    var target = field.Signals[field.Index];
                    if (target.Spn.HasValue) throw line.Error($"Duplicate SPN assignment for '{target.Name}'.", column);
                    int spn = line.Integer(1, 0x7FFFF, "SPN");
                    line.Expect(';');
                    line.Finish();
                    field.Signals[field.Index] = new J1939DbcSignal(target.Name, target.StartBit, target.BitLength,
                        target.IsSigned, target.Factor, target.Offset, target.Unit, spn);
                    break;
                case "SG_MUL_VAL_":
                    throw line.Error("Extended multiplexing is unsupported.", column);
                case "SIG_VALTYPE_":
                    throw line.Error("SIG_VALTYPE_ overrides (including floating-point signals) are unsupported.", column);
                case "VERSION" or "BS_" or "BU_" or "CM_" or "BA_DEF_" or "BA_DEF_DEF_" or
                     "VAL_" or "VAL_TABLE_" or "BO_TX_BU_" or "SIG_GROUP_":
                    break; // Non-layout metadata. One declaration per line.
                default:
                    throw line.Error($"Unsupported DBC keyword '{tag}'.", column);
            }
        }
        if (messages.Count == 0) throw new J1939DbcException(path, 1, 1, "No BO_ messages found.");
        return messages.AsReadOnly();
    }

    private static J1939DbcSignal ReadSignal(Line line)
    {
        string name = line.Identifier();
        if (line.Peek is 'M' or 'm') throw line.Error("Multiplexed signals are unsupported.");
        line.Expect(':');
        int start = line.Integer(0, 1785 * 8, "Start bit");
        line.Expect('|');
        int width = line.Integer(1, 64, "Bit length");
        line.Expect('@');
        if (line.Peek == '0') throw line.Error("Motorola byte order is unsupported. Expected Intel (@1).");
        line.Expect('1');
        bool signed = line.Take('-');
        if (!signed) line.Expect('+');
        line.Expect('(');
        int column = line.Column;
        double factor = line.Number();
        // Like J1939SpnDefinition.Write, reject both signed zeros and allow arbitrarily small nonzero scales.
        if (factor.Equals(0d)) throw line.Error("Factor must be nonzero.", column);
        line.Expect(',');
        double offset = line.Number();
        line.Expect(')');
        line.Expect('[');
        double minimum = line.Number();
        line.Expect('|');
        if (line.Number() < minimum) throw line.Error("Maximum is below minimum.");
        line.Expect(']');
        string unit = line.Quoted();
        line.Identifier(); // receiver(s)
        while (line.Take(',')) line.Identifier();
        line.Finish();
        return new J1939DbcSignal(name, start, width, signed, factor, offset, unit);
    }

    // Consume the entire declaration and keep the original column, even for malformed tokens.
    private sealed class Line(string source, string path, int number)
    {
        private int _position;

        public int Column
        {
            get
            {
                while (_position < source.Length && char.IsWhiteSpace(source[_position])) _position++;
                return _position + 1;
            }
        }

        public bool End => Column > source.Length;
        public char Peek => End ? '\0' : source[_position];

        public J1939DbcException Error(string reason, int? column = null)
            => new(path, number, column ?? Column, reason);

        public void Separator()
        {
            if (_position == source.Length || !char.IsWhiteSpace(source[_position]))
                throw Error("Expected whitespace between fields.");
        }

        public void Finish()
        {
            if (!End) throw Error("Unexpected text at end of declaration.");
        }

        public bool Take(char token)
        {
            if (Peek != token) return false;
            _position++;
            return true;
        }

        public void Expect(char token)
        {
            if (!Take(token)) throw Error($"Expected '{token}'.");
        }

        private static bool Letter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_';
        private static bool Digit(char c) => c is >= '0' and <= '9';

        public string Identifier()
        {
            if (!Letter(Peek)) throw Error("Expected a DBC identifier.");
            int start = _position++;
            while (_position < source.Length && (Letter(source[_position]) || Digit(source[_position]))) _position++;
            return source.Substring(start, _position - start);
        }

        public uint Unsigned()
        {
            int start = Column - 1;
            while (_position < source.Length && Digit(source[_position])) _position++;
            if (!uint.TryParse(source.Substring(start, _position - start), NumberStyles.None,
                CultureInfo.InvariantCulture, out uint value))
                throw Error("Expected an unsigned decimal integer.", start + 1);
            return value;
        }

        public int Integer(int min, int max, string field)
        {
            int column = Column;
            uint value = Unsigned();
            if (value < min || value > max) throw Error($"{field} must be in [{min}, {max}].", column);
            return (int)value;
        }

        public double Number()
        {
            int start = Column - 1;
            while (_position < source.Length && (Digit(source[_position]) || source[_position] is '.' or '+' or '-' or 'e' or 'E'))
                _position++;
            if (!double.TryParse(source.Substring(start, _position - start), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double value) || double.IsInfinity(value))
                throw Error("Expected a finite decimal number.", start + 1);
            return value;
        }

        public string Quoted()
        {
            Expect('"');
            var result = new StringBuilder();
            while (_position < source.Length)
            {
                char c = source[_position++];
                if (c == '"') return result.ToString();
                if (c == '\\' && _position < source.Length && source[_position] is '\\' or '"')
                    c = source[_position++];
                result.Append(c);
            }
            throw Error("Unterminated quoted string.");
        }
    }
}
