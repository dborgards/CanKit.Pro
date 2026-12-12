using System;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia410;

internal static class Cia410Codec
{
    internal static byte[] Encode(OdDataType type, long value)
    {
        if (!CanOpenValueCodec.IsInRange(type, value)) throw new ArgumentOutOfRangeException(nameof(value), value, $"Value does not fit {type}.");
        return CanOpenValueCodec.Encode(type, value);
    }
}
