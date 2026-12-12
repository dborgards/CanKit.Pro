using System;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>A decoded CiA 410-J slope. Units are the device's 6000h resolution.</summary>
public readonly record struct Cia410J1939Value(Cia410ObjectDefinition Definition, int Value);
/// <summary>Fixed PGs of CiA 410-J v1.2.0 tables 1-9; no offset-binary J1939 SPN conversion.</summary>
public static class Cia410J1939
{
    /// <summary>Encodes a supported slope in its fixed PG with priority 3 and FFh reserved bytes.</summary>
    public static J1939Message Encode(Cia410ObjectDefinition definition, int value)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        uint pgn = definition.Index switch { 0x6010 => 0xFC64u, 0x6110 => 0xFC65u, 0x6020 => 0xFC66u, 0x6120 => 0xFC67u, _ => throw new ArgumentException("A CiA 410-J PG carries a slope.", nameof(definition)) };
        var bytes = Cia410Codec.Encode(definition.DataType, value);
        var payload = new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 };
        bytes.CopyTo(payload, 0);
        return new J1939Message(pgn, payload, priority: 3);
    }
    /// <summary>Decodes a fixed eight-byte slope PG; rejects unknown PGs and other payload lengths.</summary>
    public static Cia410J1939Value Decode(J1939Message message)
    {
        ushort index = message.Pgn switch { 0xFC64 => 0x6010, 0xFC65 => 0x6110, 0xFC66 => 0x6020, 0xFC67 => 0x6120, _ => throw new ArgumentException("Not a CiA 410-J PG.", nameof(message)) };
        if (message.Payload.Length != 8) throw new ArgumentException("CiA 410-J PGs contain exactly eight bytes.", nameof(message));
        var definition = Cia410Objects.Get(index);
        var size = index >= 0x6100 ? 4 : 2;
        return new Cia410J1939Value(definition, (int)CanOpenValueCodec.Decode(definition.DataType, message.Payload.Slice(0, size).ToArray()));
    }
}
