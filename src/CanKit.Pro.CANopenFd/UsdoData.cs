using System;
using CanKit.Pro.CANopen;

namespace CanKit.Pro.CANopenFd;

/// <summary>What a USDO upload brought back (CiA 1301 §8.5.2.3.2).</summary>
public sealed class UsdoData
{
    // What a download brings back: nothing.
    internal static readonly UsdoData None = new(0, []);

    internal UsdoData(byte dataType, byte[] data)
    {
        RawDataType = dataType;
        Data = data;
    }

    /// <summary>
    /// The data type the server indicated: the low byte of the index of its DEFTYPE (§9.5,
    /// Table 63). Zero when the server indicated none.
    /// </summary>
    public byte RawDataType { get; }

    /// <summary>
    /// <see cref="RawDataType"/> as a data type of the object dictionary, or
    /// <see langword="null"/> when the server indicated none. A value the enumeration does not
    /// name is passed on as it came.
    /// </summary>
    public OdDataType? DataType => RawDataType == 0 ? null : (OdDataType)RawDataType;

    /// <summary>The data, as many bytes as the server said, in the order of the bus.</summary>
    public ReadOnlyMemory<byte> Data { get; }
}
