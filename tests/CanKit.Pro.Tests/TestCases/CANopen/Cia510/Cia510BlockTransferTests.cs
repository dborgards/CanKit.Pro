using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510BlockTransferTests
{
    private sealed class Rig : IDisposable
    {
        internal readonly Cia510TestNode Tool = new() { Address = 200 };
        internal readonly Cia510TestNode Ecu = new() { Address = 42 };
        internal readonly ObjectDictionary Dictionary = new();
        internal readonly Cia510Client Client;
        private readonly Cia510Server _server;
        internal Rig(Cia510Options? client = null, Cia510Options? server = null)
        {
            Tool.Other = Ecu; Ecu.Other = Tool;
            Dictionary.AddRaw(0x2000, 0, OdDataType.Domain, new byte[] { 99 });
            Client = new(Tool, null, client ?? new Cia510Options { BlockSize = 3 });
            _server = new(Ecu, Dictionary, server ?? new Cia510Options { BlockSize = 3 });
        }
        public void Dispose() { Client.Dispose(); _server.Dispose(); Tool.Dispose(); Ecu.Dispose(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(890)]
    public async Task ForcedBlockRoundTripPreservesAllBoundaries(int length)
    {
        using var rig = new Rig();
        var bytes = Payload(length);
        await rig.Client.DownloadAsync(42, 0x2000, 0, bytes, SdoTransferMode.Block);
        Assert.Equal(0xC6, rig.Tool.Sent[0].Payload.Span[0]);
        Assert.Equal(bytes, rig.Dictionary.ReadRaw(0x2000, 0));
        int before = rig.Tool.Sent.Count;
        Assert.Equal(bytes, await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
        Assert.Equal(0xA4, rig.Tool.Sent[before].Payload.Span[0]);
        Assert.Equal(0xA1, rig.Tool.Sent.Last().Payload.Span[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APartialAckRetriesOnlyTheMissingSuffix(bool upload)
    {
        using var rig = new Rig();
        var bytes = Payload(40);
        rig.Dictionary.WriteRaw(0x2000, 0, bytes);
        var sender = upload ? rig.Ecu : rig.Tool;
        bool dropped = false;
        sender.Transform = message =>
        {
            if (!dropped && message.Payload.Span[0] == 2) { dropped = true; return null; }
            return message;
        };
        if (upload) Assert.Equal(bytes, await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
        else
        {
            rig.Dictionary.WriteRaw(0x2000, 0, new byte[] { 99 });
            await rig.Client.DownloadAsync(42, 0x2000, 0, bytes, SdoTransferMode.Block);
            Assert.Equal(bytes, rig.Dictionary.ReadRaw(0x2000, 0));
        }
        Assert.True(dropped);
        var commands = sender.Sent.Select(m => m.Payload.Span[0]).ToArray();
        Assert.Equal(new byte[] { 1, 2, 3, 2, 3 }, commands.Skip(1).Take(5));
        var receiver = upload ? rig.Tool : rig.Ecu;
        Assert.Contains(receiver.Sent, m => m.Payload.Span[0] == 0xA2 && m.Payload.Span[1] == 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptCrcAbortsAndReleasesTheChannel(bool upload)
    {
        using var rig = new Rig();
        var bytes = Payload(40);
        if (upload) rig.Dictionary.WriteRaw(0x2000, 0, bytes);
        var sender = upload ? rig.Ecu : rig.Tool;
        sender.Transform = message =>
        {
            if ((message.Payload.Span[0] & 0xE3) != 0xC1) return message;
            var frame = message.Payload.ToArray(); frame[1] ^= 1;
            return Replace(message, frame);
        };
        var failure = await Assert.ThrowsAsync<SdoAbortException>(async () =>
        {
            if (upload) await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block);
            else await rig.Client.DownloadAsync(42, 0x2000, 0, bytes, SdoTransferMode.Block);
        });
        Assert.Equal((uint)SdoAbortCode.CrcError, failure.AbortCode);
        if (!upload) Assert.Equal(new byte[] { 99 }, rig.Dictionary.ReadRaw(0x2000, 0));
        sender.Transform = null;
        await rig.Client.DownloadAsync(42, 0x2000, 0, bytes, SdoTransferMode.Block);
        Assert.Equal(bytes, await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CrcIsOptionalUnlessBothPeersNegotiateIt(bool clientCrc, bool serverCrc)
    {
        using var rig = new Rig(new Cia510Options { BlockCrcSupported = clientCrc }, new Cia510Options { BlockCrcSupported = serverCrc });
        var value = Payload(17);
        await rig.Client.DownloadAsync(42, 0x2000, 0, value, SdoTransferMode.Block);
        Assert.Equal(value, await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
        Assert.All(rig.Tool.Sent.Concat(rig.Ecu.Sent).Where(m => (m.Payload.Span[0] & 0xE3) == 0xC1),
            m => Assert.Equal(0, BitConverter.ToUInt16(m.Payload.ToArray(), 1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(15)]
    public async Task BlockUploadCanNegotiateClassicProtocolSwitch(int length)
    {
        using var rig = new Rig(new Cia510Options { BlockUploadSwitchThreshold = 20 });
        rig.Dictionary.WriteRaw(0x2000, 0, Payload(length));
        Assert.Equal(Payload(length), await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
        Assert.Equal(0xA4, rig.Tool.Sent[0].Payload.Span[0]);
        Assert.Equal(length is >= 1 and <= 4 ? 0x47 : 0x41, rig.Ecu.Sent[0].Payload.Span[0]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(21)]
    public async Task FinalPaddingDoesNotCountAgainstTheTransferLimit(int length)
    {
        using var rig = new Rig(new Cia510Options { MaxTransferBytes = length }, new Cia510Options { MaxTransferBytes = length });
        var value = Payload(length);
        await rig.Client.DownloadAsync(42, 0x2000, 0, value, SdoTransferMode.Block);
        Assert.Equal(value, await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
    }

    [Theory]
    [InlineData(1, 17)]
    [InlineData(127, 455)] // Last sequence 65 (0xC1) must remain data, not an end command.
    [InlineData(127, 889)]
    [InlineData(127, 890)]
    public async Task NegotiatedBlockSizesPreserveHighSequenceNumbers(byte size, int length)
    {
        using var rig = new Rig(new Cia510Options { BlockSize = size }, new Cia510Options { BlockSize = size });
        var value = Payload(length);
        await rig.Client.DownloadAsync(42, 0x2000, 0, value, SdoTransferMode.Block);
        Assert.Equal(value, await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SizeUnspecifiedInitiatesStillTransferTheExactValue(bool block, bool upload)
    {
        using var rig = new Rig();
        var value = Payload(17);
        if (upload) rig.Dictionary.WriteRaw(0x2000, 0, value);
        var sender = upload ? rig.Ecu : rig.Tool;
        sender.Transform = message =>
        {
            byte expected = block ? (byte)0xC6 : upload ? (byte)0x41 : (byte)0x21;
            if (message.Payload.Span[0] != expected) return message;
            var frame = message.Payload.ToArray(); frame[0] &= block ? (byte)0xFD : (byte)0xFE;
            Array.Clear(frame, 4, 4); return Replace(message, frame);
        };
        if (upload) Assert.Equal(value, await rig.Client.UploadAsync(42, 0x2000, 0, block ? SdoTransferMode.Block : SdoTransferMode.Auto));
        else
        {
            await rig.Client.DownloadAsync(42, 0x2000, 0, value, block ? SdoTransferMode.Block : SdoTransferMode.Auto);
            Assert.Equal(value, rig.Dictionary.ReadRaw(0x2000, 0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedMissingSegmentsAbortAfterTheConfiguredRetryLimit(bool upload)
    {
        using var rig = new Rig(new Cia510Options { BlockSize = 3, MaxBlockRetries = 1 }, new Cia510Options { BlockSize = 3, MaxBlockRetries = 1 });
        var value = Payload(40);
        if (upload) rig.Dictionary.WriteRaw(0x2000, 0, value);
        var sender = upload ? rig.Ecu : rig.Tool;
        sender.Transform = message => message.Payload.Span[0] == 2 ? null : message;
        var failure = await Assert.ThrowsAsync<SdoAbortException>(async () =>
        {
            if (upload) await rig.Client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block);
            else await rig.Client.DownloadAsync(42, 0x2000, 0, value, SdoTransferMode.Block);
        });
        Assert.Equal((uint)SdoAbortCode.InvalidSequenceNumber, failure.AbortCode);
        if (!upload) Assert.Equal(new byte[] { 99 }, rig.Dictionary.ReadRaw(0x2000, 0));
    }

    private static byte[] Payload(int size) => Enumerable.Range(0, size).Select(i => (byte)(i * 13 + 7)).ToArray();
    private static J1939Message Replace(J1939Message original, byte[] payload)
        => new(original.Pgn, payload, original.Priority, original.SourceAddress, original.DestinationAddress);
}
