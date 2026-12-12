using System;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>Synchronous data-dictionary boundary of a CiA 510 server. Implementations serialize
/// their state and throw SdoAbortException to refuse a transfer. Callbacks run on the node's receive thread.</summary>
public interface ICia510DataDictionary
{
    /// <summary>Returns a copy of a readable entry. Expedited services support one through four bytes.</summary>
    byte[] Upload(ushort index, byte subindex);
    /// <summary>Validates and applies a writable entry. When sizeIndicated is false, all four
    /// data bytes are supplied and the entry's declared width determines which are significant.</summary>
    void Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated);
}

/// <summary>CiA 510 access adapter for a CANopen object dictionary. Enforces access and width
/// and preserves its write validator, command callbacks and SDO abort codes.</summary>
public sealed class Cia510ObjectDictionary : ICia510DataDictionary
{
    private readonly ObjectDictionary _dictionary;
    /// <summary>Adapts the supplied dictionary without taking ownership.</summary>
    public Cia510ObjectDictionary(ObjectDictionary dictionary) => _dictionary = dictionary ?? throw new ArgumentNullException(nameof(dictionary));
    /// <inheritdoc />
    public byte[] Upload(ushort index, byte subindex)
    {
        var entry = Get(index, subindex);
        if ((entry.Access & OdAccess.ReadOnly) == 0) throw new SdoAbortException(index, subindex, SdoAbortCode.AttemptReadWriteOnly);
        return _dictionary.ReadRaw(index, subindex);
    }
    /// <inheritdoc />
    public void Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated)
    {
        var entry = Get(index, subindex);
        if ((entry.Access & OdAccess.WriteOnly) == 0) throw new SdoAbortException(index, subindex, SdoAbortCode.AttemptWriteReadOnly);
        int size = OdEntryLayout.FixedSize(entry.DataType);
        if (!sizeIndicated && size is > 0 and <= 4) value = value.Slice(0, Math.Min(size, value.Length));
        if (!_dictionary.TryWriteRaw(index, subindex, value.ToArray(), out var abort, new CanOpenWriteSource(CanOpenWriteKind.Sdo)))
            throw new SdoAbortException(index, subindex, abort ?? SdoAbortCode.General);
    }
    private OdEntry Get(ushort index, byte subindex)
        => _dictionary.TryGet(index, subindex, out var entry) ? entry
            : throw new SdoAbortException(index, subindex, _dictionary.ContainsIndex(index) ? SdoAbortCode.SubIndexDoesNotExist : SdoAbortCode.ObjectDoesNotExist);
}
