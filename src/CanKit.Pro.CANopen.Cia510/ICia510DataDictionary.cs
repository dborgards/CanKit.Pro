using System;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>Synchronous data-dictionary boundary of a CiA 510 server. Implementations serialize
/// their state and throw SdoAbortException to refuse a transfer. Callbacks run on the node's receive thread.</summary>
public interface ICia510DataDictionary
{
    /// <summary>Returns a snapshot of a readable entry, including empty and variable-length values.</summary>
    byte[] Upload(ushort index, byte subindex);
    /// <summary>Validates and applies a writable entry. When sizeIndicated is false, all four
    /// data bytes of an expedited request are supplied and the declared width determines which are significant.
    /// Completed segmented/block transfers always supply their exact length with sizeIndicated=true.</summary>
    void Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated);
}

/// <summary>Optional preflight validation for segmented/block downloads, without changing application data.</summary>
public interface ICia510DownloadValidator
{
    /// <summary>Refuses an unknown/unwritable object or an incompatible declared size before receiving data.
    /// A null length denotes an unspecified size; final validation remains the dictionary's Download responsibility.</summary>
    void ValidateDownload(ushort index, byte subindex, uint? length);
}

/// <summary>Adapter preserving CANopen object access, widths and validation callbacks.</summary>
public sealed class Cia510ObjectDictionary : ICia510DataDictionary, ICia510DownloadValidator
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
    /// <inheritdoc />
    public void ValidateDownload(ushort index, byte subindex, uint? length)
    {
        var entry = Get(index, subindex);
        if ((entry.Access & OdAccess.WriteOnly) == 0) throw new SdoAbortException(index, subindex, SdoAbortCode.AttemptWriteReadOnly);
        int size = OdEntryLayout.FixedSize(entry.DataType);
        if (size > 0 && length is { } declared && declared != size)
            throw new SdoAbortException(index, subindex, declared > size ? SdoAbortCode.LengthTooHigh : SdoAbortCode.LengthTooLow);
    }
    private OdEntry Get(ushort index, byte subindex)
        => _dictionary.TryGet(index, subindex, out var entry) ? entry
            : throw new SdoAbortException(index, subindex, _dictionary.ContainsIndex(index) ? SdoAbortCode.SubIndexDoesNotExist : SdoAbortCode.ObjectDoesNotExist);
}
