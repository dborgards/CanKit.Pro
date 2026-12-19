using System;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Fixed CiA 406-J v1.3.0 parameter groups.</summary>
public enum Cia406Pgn : uint
{
    Position = 0xFC5F,
    HighResolutionPosition = 0xFC60,
    Speed = 0xFC61,
    Acceleration = 0xFC62,
    PositionSpeedAcceleration = 0xFC63,
}

/// <summary>Values present in one encoder PG. Position is a normal or high-resolution count as indicated by Group.</summary>
public readonly record struct Cia406J1939Value(Cia406Pgn Group, long? Position = null, short? Speed = null, short? Acceleration = null);

/// <summary>Little-endian process values without SPN offsets, priority 3, unused bytes FFh.</summary>
public static class Cia406J1939
{
    /// <summary>Builds a complete eight-byte process message.</summary>
    public static J1939Message Encode(Cia406J1939Value value, bool linear = false)
    {
        var bytes = new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 };
        void Put(long? number, OdDataType type, int offset)
        {
            if (number is not { } raw || !CanOpenValueCodec.IsInRange(type, raw))
                throw new ArgumentOutOfRangeException(nameof(value), "Missing or out-of-range process value.");
            if (type == OdDataType.Unsigned32 && raw > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(value), "The rotary position sign bit is reserved.");
            CanOpenValueCodec.Encode(type, raw).CopyTo(bytes, offset);
        }
        switch (value.Group)
        {
            case Cia406Pgn.Position:
            case Cia406Pgn.PositionSpeedAcceleration:
                Put(value.Position, linear ? OdDataType.Integer32 : OdDataType.Unsigned32, 0);
                if (value.Group == Cia406Pgn.PositionSpeedAcceleration)
                {
                    Put(value.Speed, OdDataType.Integer16, 4);
                    Put(value.Acceleration, OdDataType.Integer16, 6);
                }
                break;
            case Cia406Pgn.HighResolutionPosition:
                Put(value.Position, linear ? OdDataType.Integer64 : OdDataType.Unsigned64, 0);
                break;
            case Cia406Pgn.Speed: Put(value.Speed, OdDataType.Integer16, 0); break;
            case Cia406Pgn.Acceleration: Put(value.Acceleration, OdDataType.Integer16, 0); break;
            default: throw new ArgumentOutOfRangeException(nameof(value));
        }
        return new J1939Message((uint)value.Group, bytes, priority: 3);
    }

    /// <summary>Decodes one fixed PG using the configured encoder's position signedness.</summary>
    public static Cia406J1939Value Decode(J1939Message message, bool linear = false)
    {
        if (message.Payload.Length != 8) throw new ArgumentException("Expected eight bytes.", nameof(message));
        var group = (Cia406Pgn)message.Pgn;
        short Motion(int offset) => (short)CanOpenValueCodec.Decode(OdDataType.Integer16, message.Payload.Slice(offset, 2).ToArray());
        long Normal() => Cia406Objects.Get(0x6004, linear: linear).Decode(message.Payload.Slice(0, 4).ToArray());
        return group switch
        {
            Cia406Pgn.Position => new(group, Normal()),
            Cia406Pgn.HighResolutionPosition => new(group, Cia406Objects.Get(0x6008, linear: linear).Decode(message.Payload.ToArray())),
            Cia406Pgn.Speed => new(group, Speed: Motion(0)),
            Cia406Pgn.Acceleration => new(group, Acceleration: Motion(0)),
            Cia406Pgn.PositionSpeedAcceleration => new(group, Normal(), Motion(4), Motion(6)),
            _ => throw new ArgumentException("Unknown encoder PGN.", nameof(message)),
        };
    }
}
