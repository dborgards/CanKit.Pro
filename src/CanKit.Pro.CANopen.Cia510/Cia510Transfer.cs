using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia510;

// Both directions share exactly the same block numbering, partial-ACK and CRC rules.
internal abstract class Cia510Transfer
{
    protected Cia510Transfer(ushort index, byte subindex, Cia510Options options)
    { Index = index; Subindex = subindex; Options = options; }
    internal ushort Index { get; }
    internal byte Subindex { get; }
    protected Cia510Options Options { get; }
    internal SdoAbortException Abort(SdoAbortCode code) => new(Index, Subindex, code, SdoAbortOrigin.Local);
    internal void CheckSize(long size)
    {
        if (size > Options.MaxTransferBytes) throw Abort(SdoAbortCode.OutOfMemory);
    }
    internal void CheckBlockSize(byte size)
    {
        if (size is < 1 or > 127) throw Abort(SdoAbortCode.InvalidBlockSize);
    }
}

internal sealed class Cia510ReceiveBuffer : Cia510Transfer
{
    private byte[] _bytes = Array.Empty<byte>();
    internal int Length { get; private set; }
    internal uint? Expected { get; }
    internal Cia510ReceiveBuffer(ushort index, byte subindex, Cia510Options options, uint? expected)
        : base(index, subindex, options)
    {
        if (expected is { } size) CheckSize(size);
        Expected = expected;
    }
    internal void Append(ReadOnlySpan<byte> bytes, bool finalBlockPadding = false)
    {
        long length = (long)Length + bytes.Length;
        if (length > (long)Options.MaxTransferBytes + (finalBlockPadding ? 7 : 0)) throw Abort(SdoAbortCode.OutOfMemory);
        if (!finalBlockPadding && Expected is { } expected && length > expected) throw Abort(SdoAbortCode.LengthTooHigh);
        if (_bytes.Length < length)
            Array.Resize(ref _bytes, (int)Math.Min((long)Options.MaxTransferBytes + 7, Math.Max(length, Math.Max(32L, (long)_bytes.Length * 2))));
        bytes.CopyTo(_bytes.AsSpan(Length));
        Length = (int)length;
    }
    internal byte[] Finish(int trim = 0, ushort? crc = null)
    {
        int length = Length - trim;
        if (length < 0) throw Abort(SdoAbortCode.LengthTooLow);
        CheckSize(length);
        if (Expected is { } expected && length != expected)
            throw Abort(length > expected ? SdoAbortCode.LengthTooHigh : SdoAbortCode.LengthTooLow);
        var result = _bytes.AsSpan(0, length).ToArray();
        if (crc is { } check && SdoBlockFrames.ComputeCrc16Xmodem(result) != check) throw Abort(SdoAbortCode.CrcError);
        return result;
    }
}

internal sealed class Cia510BlockReceiver : Cia510Transfer
{
    private readonly Cia510ReceiveBuffer _buffer;
    private readonly byte _blockSize;
    private int _expected = 1;
    private bool _damaged;
    private int _retries;
    internal bool Complete { get; private set; }
    internal Cia510BlockReceiver(ushort index, byte subindex, Cia510Options options, uint? expected)
        : base(index, subindex, options)
    { _buffer = new(index, subindex, options, expected); _blockSize = options.BlockSize; }

    internal byte[]? Receive(byte[] frame)
    {
        byte sequence = (byte)(frame[0] & 127);
        bool last = (frame[0] & 128) != 0;
        if (sequence == 0 || sequence > _blockSize) throw Abort(SdoAbortCode.InvalidSequenceNumber);
        if (!_damaged && sequence == _expected)
        {
            _buffer.Append(frame.AsSpan(1), finalBlockPadding: last);
            _expected++;
        }
        else _damaged = true;
        if (!last && sequence != _blockSize) return null;
        var ack = SdoBlockFrames.BuildSubBlockAck(0xA2, (byte)(_expected - 1), _blockSize);
        if (_damaged)
        {
            if (++_retries > Options.MaxBlockRetries) throw Abort(SdoAbortCode.InvalidSequenceNumber);
            _damaged = false; // retain the contiguous prefix and its original sequence numbers
        }
        else { Complete = last; _expected = 1; _retries = 0; }
        return ack;
    }
    internal byte[] Finish(byte[] end, bool crc)
    {
        if (!Complete || (end[0] & 0xE3) != 0xC1) throw Abort(SdoAbortCode.CommandSpecifierInvalid);
        return _buffer.Finish(SdoBlockFrames.ReadEndUnusedBytes(end[0]), crc ? SdoBlockFrames.ReadEndCrc(end) : null);
    }
}

internal sealed class Cia510BlockSender : Cia510Transfer
{
    private readonly byte[] _payload;
    private readonly bool _crc;
    private int _offset;
    private int _count;
    private int _acked;
    private int _retries;
    internal bool Complete { get; private set; }
    internal Cia510BlockSender(ushort index, byte subindex, Cia510Options options, byte[] payload, bool crc)
        : base(index, subindex, options)
    { CheckSize(payload.Length); _payload = payload; _crc = crc; }

    internal IReadOnlyList<byte[]> Start(byte blockSize)
    {
        CheckBlockSize(blockSize);
        _count = (int)Math.Min(blockSize, Math.Max(1L, ((long)_payload.Length - _offset + 6) / 7));
        _acked = 0; _retries = 0;
        return Segments(1);
    }
    internal IReadOnlyList<byte[]> Acknowledge(byte[] ack)
    {
        if (ack[0] != 0xA2) throw Abort(SdoAbortCode.CommandSpecifierInvalid);
        CheckBlockSize(ack[2]);
        int sequence = ack[1];
        if (sequence < _acked || sequence > _count) throw Abort(SdoAbortCode.InvalidSequenceNumber);
        if (sequence < _count)
        {
            if (++_retries > Options.MaxBlockRetries) throw Abort(SdoAbortCode.InvalidSequenceNumber);
            _acked = sequence;
            return Segments(sequence + 1);
        }
        _offset += Math.Min(_count * 7, _payload.Length - _offset);
        if (_offset < _payload.Length) return Start(ack[2]);
        Complete = true;
        byte unused = _payload.Length == 0 ? (byte)7 : (byte)((7 - _payload.Length % 7) % 7);
        return new[] { SdoBlockFrames.BuildEnd(0xC1, unused, _crc ? SdoBlockFrames.ComputeCrc16Xmodem(_payload) : (ushort)0) };
    }
    private IReadOnlyList<byte[]> Segments(int first)
    {
        var frames = new List<byte[]>(_count - first + 1);
        for (int sequence = first; sequence <= _count; sequence++)
        {
            int start = _offset + (sequence - 1) * 7;
            int length = Math.Min(7, _payload.Length - start);
            frames.Add(SdoBlockFrames.BuildSegment((byte)sequence, start + length == _payload.Length, _payload.AsSpan(start, length)));
        }
        return frames;
    }
}
