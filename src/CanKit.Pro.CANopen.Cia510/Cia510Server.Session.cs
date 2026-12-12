using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia510;

public sealed partial class Cia510Server
{
    private enum Phase { Complete, DownloadSegments, UploadSegments, DownloadBlock, DownloadEnd, UploadStart, UploadAck, UploadEndAck }

    private sealed class Session : Cia510Transfer
    {
        private readonly ICia510DataDictionary _dictionary;
        private Phase _phase;
        private Cia510ReceiveBuffer? _download;
        private Cia510BlockReceiver? _receiver;
        private Cia510BlockSender? _sender;
        private byte[] _upload = Array.Empty<byte>();
        private int _offset;
        private bool _toggle;
        private bool _crc;
        private byte _blockSize;
        internal bool Complete => _phase == Phase.Complete;
        internal bool ReceivingBlock => _phase == Phase.DownloadBlock;
        internal Session(ushort index, byte subindex, Cia510Options options, ICia510DataDictionary dictionary)
            : base(index, subindex, options) => _dictionary = dictionary;

        internal IReadOnlyList<byte[]> Initiate(byte[] request)
        {
            switch (request[0])
            {
                case 0x40:
                    return BeginUpload();
                case 0x22:
                case 0x23:
                case 0x27:
                case 0x2B:
                case 0x2F:
                    var value = SdoFrames.ReadExpeditedPayload(request);
                    CheckSize(value.Length);
                    _dictionary.Download(Index, Subindex, value, (request[0] & 1) != 0);
                    return One(InitiateResponse(0x60));
                case 0x20:
                case 0x21:
                    uint? length = request[0] == 0x21 ? SdoFrames.ReadSegmentedTotalLength(request) : null;
                    ValidateDownload(length);
                    _download = new(Index, Subindex, Options, length);
                    _phase = Phase.DownloadSegments;
                    return One(InitiateResponse(0x60));
                case 0xC0:
                case 0xC2:
                case 0xC4:
                case 0xC6:
                    uint? blockLength = (request[0] & 2) != 0 ? SdoBlockFrames.ReadUploadTotalSize(request) : null;
                    ValidateDownload(blockLength);
                    _crc = Options.BlockCrcSupported && (request[0] & 4) != 0;
                    _receiver = new(Index, Subindex, Options, blockLength);
                    _phase = Phase.DownloadBlock;
                    return One(SdoBlockFrames.BuildBlockDownloadInitResponse(Index, Subindex, Options.BlockCrcSupported, Options.BlockSize));
                case 0xA0:
                case 0xA4:
                    _blockSize = request[4]; CheckBlockSize(_blockSize);
                    _upload = _dictionary.Upload(Index, Subindex); CheckSize(_upload.Length);
                    if (request[5] != 0 && _upload.Length <= request[5]) return BeginUpload(_upload);
                    _crc = Options.BlockCrcSupported && (request[0] & 4) != 0;
                    _sender = new(Index, Subindex, Options, _upload, _crc);
                    _phase = Phase.UploadStart;
                    return One(SdoBlockFrames.BuildBlockUploadInitResponse(Index, Subindex, Options.BlockCrcSupported, true, (uint)_upload.Length));
                default:
                    throw Abort(SdoAbortCode.CommandSpecifierInvalid);
            }
        }
        private void ValidateDownload(uint? length)
        {
            if (length is { } size) CheckSize(size);
            if (_dictionary is ICia510DownloadValidator validator) validator.ValidateDownload(Index, Subindex, length);
        }
        private IReadOnlyList<byte[]> BeginUpload(byte[]? snapshot = null)
        {
            _upload = snapshot ?? _dictionary.Upload(Index, Subindex); CheckSize(_upload.Length);
            var response = SdoFrames.BuildDownloadInit(Index, Subindex, _upload);
            response[0] = (byte)((response[0] | 0x40) & ~0x20);
            if (_upload.Length is < 1 or > 4) _phase = Phase.UploadSegments;
            return One(response);
        }
        internal IReadOnlyList<byte[]> Receive(byte[] frame)
        {
            switch (_phase)
            {
                case Phase.DownloadSegments:
                    return DownloadSegment(frame);
                case Phase.UploadSegments:
                    if (frame[0] is not 0x60 and not 0x70) throw Abort(SdoAbortCode.CommandSpecifierInvalid);
                    if (((frame[0] & 16) != 0) != _toggle) throw Abort(SdoAbortCode.ToggleBitNotAlternated);
                    int count = Math.Min(7, _upload.Length - _offset);
                    bool last = _offset + count == _upload.Length;
                    var response = SdoFrames.BuildSegment(0, _toggle, last, _upload.AsSpan(_offset, count));
                    _offset += count; _toggle = !_toggle;
                    if (last) _phase = Phase.Complete;
                    return One(response);
                case Phase.DownloadBlock:
                    var ack = _receiver!.Receive(frame);
                    if (_receiver.Complete) _phase = Phase.DownloadEnd;
                    return ack == null ? Array.Empty<byte[]>() : One(ack);
                case Phase.DownloadEnd:
                    _dictionary.Download(Index, Subindex, _receiver!.Finish(frame, _crc), true);
                    _phase = Phase.Complete;
                    return One(SdoBlockFrames.BuildEndResponse(0xA1));
                case Phase.UploadStart:
                    if (frame[0] != 0xA3) throw Abort(SdoAbortCode.CommandSpecifierInvalid);
                    _phase = Phase.UploadAck;
                    return _sender!.Start(_blockSize);
                case Phase.UploadAck:
                    var frames = _sender!.Acknowledge(frame);
                    if (_sender.Complete) _phase = Phase.UploadEndAck;
                    return frames;
                case Phase.UploadEndAck:
                    if (frame[0] != 0xA1) throw Abort(SdoAbortCode.CommandSpecifierInvalid);
                    _phase = Phase.Complete;
                    return Array.Empty<byte[]>();
                default:
                    throw Abort(SdoAbortCode.CommandSpecifierInvalid);
            }
        }
        private IReadOnlyList<byte[]> DownloadSegment(byte[] frame)
        {
            if ((frame[0] & 0xE0) != 0 || ((frame[0] & 1) == 0 && (frame[0] & 14) != 0)) throw Abort(SdoAbortCode.CommandSpecifierInvalid);
            var segment = SdoFrames.ReadSegment(frame);
            if (segment.Toggle != _toggle) throw Abort(SdoAbortCode.ToggleBitNotAlternated);
            _download!.Append(segment.Data);
            if (segment.LastSegment)
            {
                // The assembled length is exact even when the initiate omitted its size.
                _dictionary.Download(Index, Subindex, _download.Finish(), true);
                _phase = Phase.Complete;
            }
            var ack = SdoBlockFrames.BuildEndResponse(_toggle ? (byte)0x30 : (byte)0x20);
            _toggle = !_toggle;
            return One(ack);
        }
        private byte[] InitiateResponse(byte command)
        { var response = SdoFrames.BuildUploadInit(Index, Subindex); response[0] = command; return response; }
        private static IReadOnlyList<byte[]> One(byte[] frame) => new[] { frame };
        internal static bool IsInitiate(byte command)
            => command is 0x40 or 0x20 or 0x21 or 0x22 or 0x23 or 0x27 or 0x2B or 0x2F or 0xC0 or 0xC2 or 0xC4 or 0xC6 or 0xA0 or 0xA4;
    }
}
