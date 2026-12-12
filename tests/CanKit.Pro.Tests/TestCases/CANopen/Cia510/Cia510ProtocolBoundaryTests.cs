using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510ProtocolBoundaryTests
{
    [Fact]
    public async Task TransportFailureAbortsPartialBlockAndAllowsImmediateRetry()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        var od = Dictionary(1);
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        tool.OnSend = m => m.Payload.Span[0] == 1 ? throw new InvalidOperationException("transport") : Task.CompletedTask;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.DownloadAsync(42, 0x2000, 0, new byte[20], SdoTransferMode.Block));
        Assert.Equal("transport", failure.Message);
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
        tool.OnSend = null;
        await client.DownloadAsync(42, 0x2000, 0, new byte[20], SdoTransferMode.Block);
        Assert.Equal(new byte[20], od.ReadRaw(0x2000, 0));
    }

    [Fact]
    public async Task PeerAbortStopsTheRemainingBlockBurst()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        tool.OnSend = m =>
        {
            if (m.Payload.Span[0] == 0xC6) Reply(tool, new byte[] { 0xA4, 0, 0x20, 0, 127, 0, 0, 0 });
            if (m.Payload.Span[0] == 1) Reply(tool, new byte[] { 0x80, 0, 0x20, 0, 0x20, 0, 0, 8 });
            return Task.CompletedTask;
        };
        using var client = new Cia510Client(tool);
        var failure = await Assert.ThrowsAsync<SdoAbortException>(() => client.DownloadAsync(42, 0x2000, 0, new byte[50], SdoTransferMode.Block));
        Assert.Equal(0x08000020u, failure.AbortCode);
        Assert.Equal(new byte[] { 0xC6, 1 }, tool.Sent.Select(m => m.Payload.Span[0]));
    }

    [Theory]
    [InlineData(0, 1, SdoAbortCode.InvalidBlockSize)]
    [InlineData(128, 1, SdoAbortCode.InvalidBlockSize)]
    [InlineData(3, 4, SdoAbortCode.InvalidSequenceNumber)]
    public void InvalidBlockAcknowledgementsAreRejected(byte nextSize, byte sequence, SdoAbortCode expected)
    {
        using var ecu = new Cia510TestNode();
        using var server = new Cia510Server(ecu, Dictionary(30));
        Receive(ecu, new byte[] { 0xA4, 0, 0x20, 0, 3, 0, 0, 0 });
        Receive(ecu, new byte[] { 0xA3, 0, 0, 0, 0, 0, 0, 0 });
        Receive(ecu, new byte[] { 0xA2, sequence, nextSize, 0, 0, 0, 0, 0 });
        AssertAbort(ecu, expected);
    }

    [Fact]
    public void UploadSenderHonorsChangedBlockSizeOnlyAfterCompleteAcknowledgement()
    {
        using var ecu = new Cia510TestNode();
        using var server = new Cia510Server(ecu, Dictionary(35));
        Receive(ecu, new byte[] { 0xA4, 0, 0x20, 0, 3, 0, 0, 0 });
        Receive(ecu, new byte[] { 0xA3, 0, 0, 0, 0, 0, 0, 0 });
        Receive(ecu, new byte[] { 0xA2, 1, 1, 0, 0, 0, 0, 0 });
        Assert.Equal(new byte[] { 2, 3 }, ecu.Sent.Skip(4).Select(m => m.Payload.Span[0]));
        Receive(ecu, new byte[] { 0xA2, 3, 1, 0, 0, 0, 0, 0 });
        Assert.Equal(1, ecu.Sent.Last().Payload.Span[0]);
        Assert.Equal(21, ecu.Sent.Last().Payload.Span[1]);
        Receive(ecu, new byte[] { 0xA2, 1, 2, 0, 0, 0, 0, 0 });
        Assert.Equal(0x81, ecu.Sent.Last().Payload.Span[0]);
        Assert.Equal(28, ecu.Sent.Last().Payload.Span[1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void InvalidDataSequenceCannotCommit(byte sequence)
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary(1);
        using var server = new Cia510Server(ecu, od, new Cia510Options { BlockSize = 3 });
        Receive(ecu, new byte[] { 0xC0, 0, 0x20, 0, 0, 0, 0, 0 });
        Receive(ecu, new byte[] { sequence, 1, 2, 3, 4, 5, 6, 7 });
        AssertAbort(ecu, SdoAbortCode.InvalidSequenceNumber);
        Assert.Equal(new byte[] { 0 }, od.ReadRaw(0x2000, 0));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClientEnforcesUploadLimitWithOrWithoutSizeIndication(bool block, bool indicated)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        using var server = new Cia510Server(ecu, Dictionary(11));
        if (!indicated) ecu.Transform = m =>
        {
            if (m.Payload.Span[0] is not 0x41 and not 0xC6) return m;
            var bytes = m.Payload.ToArray(); bytes[0] &= block ? (byte)0xFD : (byte)0xFE;
            return new J1939Message(m.Pgn, bytes, m.Priority, m.SourceAddress, m.DestinationAddress);
        };
        using var client = new Cia510Client(tool, null, new Cia510Options { MaxTransferBytes = 10 });
        var error = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2000, 0, block ? SdoTransferMode.Block : SdoTransferMode.Auto));
        Assert.Equal(SdoAbortOrigin.Local, error.Origin);
        Assert.Equal((uint)SdoAbortCode.OutOfMemory, error.AbortCode);
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
    }

    [Theory]
    [InlineData(0x20)]
    [InlineData(0xC0)]
    public void ReadOnlyDownloadsAreRejectedBeforePayload(byte command)
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddU16(0x2000, 0, 7, OdAccess.ReadOnly);
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { command, 0, 0x20, 0, 0, 0, 0, 0 });
        AssertAbort(ecu, SdoAbortCode.AttemptWriteReadOnly);
        Assert.Equal(7u, od.ReadUnsigned(0x2000, 0));
    }

    private static ObjectDictionary Dictionary(int size)
    {
        var od = new ObjectDictionary();
        od.AddRaw(0x2000, 0, OdDataType.Domain, Enumerable.Range(0, size).Select(i => (byte)i).ToArray());
        return od;
    }
    private static void Reply(Cia510TestNode tool, byte[] bytes)
        => tool.Receive(new J1939Message(0x600, bytes, sourceAddress: 42, destinationAddress: 200));
    private static void Receive(Cia510TestNode ecu, byte[] bytes) => Cia510SegmentedTests.Receive(ecu, bytes);
    private static void AssertAbort(Cia510TestNode ecu, SdoAbortCode code)
    {
        var bytes = ecu.Sent.Last().Payload.ToArray();
        Assert.Equal(0x80, bytes[0]); Assert.Equal((uint)code, BitConverter.ToUInt32(bytes, 4));
    }
}
