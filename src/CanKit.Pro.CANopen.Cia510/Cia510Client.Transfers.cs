using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia510;

public sealed partial class Cia510Client
{
    private async Task<byte[]> UploadCoreAsync(Pending p, SdoTransferMode mode, int expectedSize, CancellationToken token)
    {
        var request = mode == SdoTransferMode.Block
            ? SdoBlockFrames.BuildBlockUploadInit(p.Index, p.Subindex, _options.BlockCrcSupported, _options.BlockSize, _options.BlockUploadSwitchThreshold)
            : SdoFrames.BuildUploadInit(p.Index, p.Subindex);
        await SendAsync(p, request, token).ConfigureAwait(false);
        var response = await ReceiveAsync(p, token).ConfigureAwait(false);
        p.AwaitingInitiate = false;
        byte[] result;
        if (mode == SdoTransferMode.Block && response[0] is 0xC0 or 0xC2 or 0xC4 or 0xC6)
            result = await UploadBlockAsync(p, response, token).ConfigureAwait(false);
        else
        {
            if (mode == SdoTransferMode.Block && _options.BlockUploadSwitchThreshold == 0) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
            result = await UploadClassicAsync(p, response, expectedSize, token).ConfigureAwait(false);
            if (mode == SdoTransferMode.Block && result.Length > _options.BlockUploadSwitchThreshold) throw p.Abort(SdoAbortCode.LengthTooHigh);
        }
        if (expectedSize != 0 && result.Length != expectedSize)
            throw p.Abort(result.Length > expectedSize ? SdoAbortCode.LengthTooHigh : SdoAbortCode.LengthTooLow);
        return result;
    }
    private async Task<byte[]> UploadClassicAsync(Pending p, byte[] response, int expectedSize, CancellationToken token)
    {
        if (response[0] is 0x42 or 0x43 or 0x47 or 0x4B or 0x4F)
        {
            var expedited = SdoFrames.ReadExpeditedPayload(response);
            if (response[0] == 0x42 && expectedSize != 0) expedited = expedited.AsSpan(0, expectedSize).ToArray();
            p.CheckSize(expedited.Length);
            return expedited;
        }
        if (response[0] is not 0x40 and not 0x41) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
        var buffer = new Cia510ReceiveBuffer(p.Index, p.Subindex, _options,
            response[0] == 0x41 ? SdoFrames.ReadSegmentedTotalLength(response) : null);
        bool toggle = false;
        while (true)
        {
            await SendAsync(p, new byte[] { toggle ? (byte)0x70 : (byte)0x60, 0, 0, 0, 0, 0, 0, 0 }, token).ConfigureAwait(false);
            var frame = await ReceiveAsync(p, token).ConfigureAwait(false);
            if ((frame[0] & 0xE0) != 0 || ((frame[0] & 1) == 0 && (frame[0] & 14) != 0)) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
            var segment = SdoFrames.ReadSegment(frame);
            if (segment.Toggle != toggle) throw p.Abort(SdoAbortCode.ToggleBitNotAlternated);
            buffer.Append(segment.Data);
            if (segment.LastSegment) return buffer.Finish();
            toggle = !toggle;
        }
    }
    private async Task<byte[]> UploadBlockAsync(Pending p, byte[] response, CancellationToken token)
    {
        var receiver = new Cia510BlockReceiver(p.Index, p.Subindex, _options,
            (response[0] & 2) != 0 ? SdoBlockFrames.ReadUploadTotalSize(response) : null);
        bool crc = _options.BlockCrcSupported && (response[0] & 4) != 0;
        await SendAsync(p, SdoBlockFrames.BuildEndResponse(0xA3), token).ConfigureAwait(false);
        while (!receiver.Complete)
        {
            var ack = receiver.Receive(await ReceiveAsync(p, token).ConfigureAwait(false));
            if (ack != null) await SendAsync(p, ack, token).ConfigureAwait(false);
        }
        var value = receiver.Finish(await ReceiveAsync(p, token).ConfigureAwait(false), crc);
        await SendAsync(p, SdoBlockFrames.BuildEndResponse(0xA1), token).ConfigureAwait(false);
        return value;
    }
    private async Task<byte[]> DownloadCoreAsync(Pending p, byte[] value, SdoTransferMode mode, CancellationToken token)
    {
        bool block = mode == SdoTransferMode.Block || value.Length >= _options.BlockThresholdBytes;
        var request = block
            ? SdoBlockFrames.BuildBlockDownloadInit(p.Index, p.Subindex, _options.BlockCrcSupported, true, (uint)value.Length)
            : SdoFrames.BuildDownloadInit(p.Index, p.Subindex, value);
        await SendAsync(p, request, token).ConfigureAwait(false);
        var response = await ReceiveAsync(p, token).ConfigureAwait(false);
        p.AwaitingInitiate = false;
        if (block) await DownloadBlockAsync(p, value, response, token).ConfigureAwait(false);
        else
        {
            if (response[0] != 0x60) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
            if (value.Length is < 1 or > 4) await DownloadSegmentsAsync(p, value, token).ConfigureAwait(false);
        }
        return Array.Empty<byte>();
    }
    private async Task DownloadSegmentsAsync(Pending p, byte[] value, CancellationToken token)
    {
        int offset = 0;
        bool toggle = false;
        do
        {
            int size = Math.Min(7, value.Length - offset);
            await SendAsync(p, SdoFrames.BuildSegment(0, toggle, offset + size == value.Length, value.AsSpan(offset, size)), token).ConfigureAwait(false);
            var ack = await ReceiveAsync(p, token).ConfigureAwait(false);
            if ((ack[0] & 0xEF) != 0x20) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
            if (((ack[0] & 16) != 0) != toggle) throw p.Abort(SdoAbortCode.ToggleBitNotAlternated);
            offset += size; toggle = !toggle;
        } while (offset < value.Length);
    }
    private async Task DownloadBlockAsync(Pending p, byte[] value, byte[] response, CancellationToken token)
    {
        if (response[0] is not 0xA0 and not 0xA4) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
        var sender = new Cia510BlockSender(p.Index, p.Subindex, _options, value, _options.BlockCrcSupported && (response[0] & 4) != 0);
        var frames = sender.Start(response[4]);
        while (true)
        {
            foreach (var frame in frames) await SendAsync(p, frame, token).ConfigureAwait(false);
            var ack = await ReceiveAsync(p, token).ConfigureAwait(false);
            if (sender.Complete)
            {
                if (ack[0] != 0xA1) throw p.Abort(SdoAbortCode.CommandSpecifierInvalid);
                return;
            }
            frames = sender.Acknowledge(ack);
        }
    }
}
