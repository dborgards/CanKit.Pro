using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>Little-endian profile values. The double carrier represents all four wire
/// formats exactly. Decimal places are metadata and are never applied implicitly.</summary>
public static class Cia404Codec
{
    // .NET Standard 2.0 lacks BinaryPrimitives.Read/WriteSingleLittleEndian.
    // Reinterpret the IEEE 754 bits in native order, then let BinaryPrimitives handle the wire order.
    [StructLayout(LayoutKind.Explicit)]
    private struct Real32Bits
    {
        [FieldOffset(0)] internal float Value;
        [FieldOffset(0)] internal int Bits;
    }

    /// <summary>Encodes a finite value without integer truncation or wraparound.</summary>
    public static byte[] Encode(OdDataType type, double value)
    {
        if (type == OdDataType.Real32)
        {
            if (!(value >= -float.MaxValue && value <= float.MaxValue)) throw new ArgumentOutOfRangeException(nameof(value));
            var bytes = new byte[sizeof(float)];
            var sample = new Real32Bits { Value = (float)value };
            BinaryPrimitives.WriteInt32LittleEndian(bytes, sample.Bits);
            return bytes;
        }
        CheckNumeric(type);
        // Every supported integer fits exactly in a double. Reject any lossy conversion.
        long integer = unchecked((long)value);
        if (!value.Equals((double)integer) || !CanOpenValueCodec.IsInRange(type, integer)
            || (type == OdDataType.Boolean && integer > 1)) throw new ArgumentOutOfRangeException(nameof(value));
        return CanOpenValueCodec.Encode(type, integer);
    }

    /// <summary>Decodes exactly one value. A non-finite value from a remote sensor is preserved.</summary>
    public static double Decode(OdDataType type, byte[] raw)
    {
        if (raw is null) throw new ArgumentNullException(nameof(raw));
        CheckNumeric(type);
        if (type != OdDataType.Real32) return CanOpenValueCodec.Decode(type, raw);
        if (raw.Length != 4) throw new InvalidDataException("A REAL32 needs four bytes.");
        return new Real32Bits { Bits = BinaryPrimitives.ReadInt32LittleEndian(raw) }.Value;
    }

    internal static void CheckNumeric(OdDataType type)
    {
        if (OdEntryLayout.FixedSize(type) is < 1 or > 6)
            throw new NotSupportedException($"Use raw access for {type}.");
    }

    internal static (int Bank, double Min, double Max) Layout(OdDataType type) => type switch
    {
        OdDataType.Real32 => (0x6000, -(double)float.MaxValue, (double)float.MaxValue),
        OdDataType.Integer16 => (0x7000, short.MinValue, short.MaxValue),
        OdDataType.Integer24 => (0x8000, -8388608, 8388607),
        OdDataType.Integer32 => (0x9000, int.MinValue, int.MaxValue),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
