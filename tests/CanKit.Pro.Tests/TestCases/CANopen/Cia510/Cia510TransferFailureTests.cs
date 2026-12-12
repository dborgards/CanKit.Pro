using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510TransferFailureTests
{
    [Theory]
    [InlineData(0x10, SdoAbortCode.ToggleBitNotAlternated)]
    [InlineData(0x02, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(0x0B, SdoAbortCode.LengthTooLow)]
    [InlineData(0x01, SdoAbortCode.LengthTooHigh)]
    public void MalformedSegmentsNeverCommitPartialDownloads(byte command, SdoAbortCode expected)
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 5, 0, 0, 0 });
        Receive(ecu, new byte[] { command, 1, 2, 3, 4, 5, 6, 7 });
        Assert.Equal(expected, AbortCode(ecu));
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclaredOversizeIsAbortedBeforeReceivingPayload(bool block)
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od, new Cia510Options { MaxTransferBytes = 10 });
        Receive(ecu, new byte[] { block ? (byte)0xC6 : (byte)0x21, 0, 0x20, 0, 11, 0, 0, 0 });
        Assert.Equal(SdoAbortCode.OutOfMemory, AbortCode(ecu));
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));

        using var tool = new Cia510TestNode { Address = 200, Other = ecu }; ecu.Other = tool;
        od.WriteRaw(0x2000, 0, new byte[11]);
        using var client = new Cia510Client(tool, null, new Cia510Options { MaxTransferBytes = 10 });
        var failure = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2000, 0, block ? SdoTransferMode.Block : SdoTransferMode.Auto));
        Assert.Equal((uint)SdoAbortCode.OutOfMemory, failure.AbortCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledDownloadDiscardsPartialDataAndAllowsRetry(bool block)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Address = 42, Other = tool }; tool.Other = ecu;
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        using var stop = new CancellationTokenSource();
        tool.OnSend = message =>
        {
            if (message.Payload.Span[0] == (block ? 1 : 0)) stop.Cancel();
            return Task.CompletedTask;
        };
        var value = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync(42, 0x2000, 0, value,
            block ? SdoTransferMode.Block : SdoTransferMode.Auto, stop.Token));
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
        tool.OnSend = null;
        await client.DownloadAsync(42, 0x2000, 0, value, block ? SdoTransferMode.Block : SdoTransferMode.Auto);
        Assert.Equal(value, od.ReadRaw(0x2000, 0));
    }

    [Fact]
    public async Task ClientTimeoutAfterInitiationSendsAnAbort()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        tool.OnSend = message =>
        {
            if (message.Payload.Span[0] == 0x40)
                tool.Receive(new J1939Message(0x600, new byte[] { 0x41, 0, 0x20, 0, 10, 0, 0, 0 }, sourceAddress: 42, destinationAddress: 200));
            return Task.CompletedTask;
        };
        using var client = new Cia510Client(tool, TimeSpan.FromMilliseconds(20));
        var failure = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2000));
        Assert.Equal((uint)SdoAbortCode.SdoProtocolTimedOut, failure.AbortCode);
        Assert.Equal(new byte[] { 0x40, 0x60, 0x80 }, tool.Sent.Select(m => m.Payload.Span[0]));
    }

    [Fact]
    public async Task ServerTimeoutAbortsAndReleasesUnfinishedDownload()
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od, new Cia510Options { Timeout = TimeSpan.FromMilliseconds(20) });
        var abort = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ecu.OnSend = m =>
        {
            if (m.Payload.Span[0] == 0x80) abort.TrySetResult(true);
            return Task.CompletedTask;
        };
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 20, 0, 0, 0 });
        await abort.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SdoAbortCode.SdoProtocolTimedOut, AbortCode(ecu));
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
        Receive(ecu, new byte[] { 0x2F, 0, 0x20, 0, 42, 0, 0, 0 });
        Assert.Equal(new byte[] { 42 }, od.ReadRaw(0x2000, 0));
    }

    [Fact]
    public void SourceAddressesHaveIndependentSessionsAndAbortsMatchMultiplexers()
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary(); od.AddRaw(0x2001, 0, OdDataType.Domain, new byte[] { 88 });
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 8, 0, 0, 0 }, 200);
        Receive(ecu, new byte[] { 0x21, 1, 0x20, 0, 8, 0, 0, 0 }, 201);
        Receive(ecu, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, 200);
        Receive(ecu, new byte[] { 0, 11, 12, 13, 14, 15, 16, 17 }, 201);
        Receive(ecu, new byte[] { 0x80, 1, 0x20, 0, 0, 0, 0, 0 }, 200); // wrong multiplexer
        Receive(ecu, new byte[] { 0x1D, 8, 0, 0, 0, 0, 0, 0 }, 200);
        Receive(ecu, new byte[] { 0x1D, 18, 0, 0, 0, 0, 0, 0 }, 201);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, od.ReadRaw(0x2000, 0));
        Assert.Equal(new byte[] { 11, 12, 13, 14, 15, 16, 17, 18 }, od.ReadRaw(0x2001, 0));
    }

    [Fact]
    public void ANewInitiateReplacesOnlyItsOwnUnfinishedTransfer()
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od, new Cia510Options { MaxConcurrentTransfers = 1 });
        Receive(ecu, new byte[] { 0x20, 0, 0x20, 0, 0, 0, 0, 0 }, 200);
        Receive(ecu, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, 200);
        Receive(ecu, new byte[] { 0x20, 0, 0x20, 0, 0, 0, 0, 0 }, 201);
        Assert.Equal(SdoAbortCode.OutOfMemory, AbortCode(ecu));
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 1, 0, 0, 0 }, 200);
        Receive(ecu, new byte[] { 0x0D, 42, 0, 0, 0, 0, 0, 0 }, 200);
        Assert.Equal(new byte[] { 42 }, od.ReadRaw(0x2000, 0));
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 1, 0, 0, 0 }, 201);
        Assert.Equal(0x60, ecu.Sent.Last().Payload.Span[0]);
    }

    [Fact]
    public async Task ClientAddressChangeEndsTheOldTransferWithoutSendingFromTheNewAddress()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Address = 42, Other = tool }; tool.Other = ecu;
        using var server = new Cia510Server(ecu, Dictionary());
        using var client = new Cia510Client(tool);
        tool.OnSend = m =>
        {
            if (m.Payload.Span[0] == 0) tool.ChangeAddress(201);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<J1939NoAddressException>(() => client.DownloadAsync(42, 0x2000, 0, new byte[20]));
        Assert.All(tool.Sent, m => Assert.Equal(200, m.SourceAddress));
        tool.OnSend = null;
        Assert.Equal(new byte[] { 99 }, await client.UploadAsync(42, 0x2000));
    }

    [Fact]
    public void ServerAddressChangeDiscardsTheOldDownload()
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 8, 0, 0, 0 });
        Receive(ecu, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 });
        ecu.ChangeAddress(43);
        Receive(ecu, new byte[] { 0x1D, 8, 0, 0, 0, 0, 0, 0 });
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
        Receive(ecu, new byte[] { 0x2F, 0, 0x20, 0, 42, 0, 0, 0 });
        Assert.Equal(new byte[] { 42 }, od.ReadRaw(0x2000, 0));
    }

    private static ObjectDictionary Dictionary()
    { var dictionary = new ObjectDictionary(); dictionary.AddRaw(0x2000, 0, OdDataType.Domain, new byte[] { 99 }); return dictionary; }
    private static void Receive(Cia510TestNode node, byte[] payload, byte source = 200) => Cia510SegmentedTests.Receive(node, payload, source);
    private static SdoAbortCode AbortCode(Cia510TestNode node)
    {
        var frame = node.Sent.Last().Payload.ToArray();
        Assert.Equal(0x80, frame[0]);
        return (SdoAbortCode)BitConverter.ToUInt32(frame, 4);
    }
}
