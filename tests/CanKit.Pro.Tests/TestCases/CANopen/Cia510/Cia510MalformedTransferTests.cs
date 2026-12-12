using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510MalformedTransferTests
{
    [Theory]
    [InlineData(false, false, 0x60, 0x40, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(false, false, 0x20, 0x21, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(false, false, 0x20, 0x30, SdoAbortCode.ToggleBitNotAlternated)]
    [InlineData(true, false, 0x00, 0x20, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(true, false, 0x00, 0x02, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(true, false, 0x00, 0x10, SdoAbortCode.ToggleBitNotAlternated)]
    [InlineData(false, true, 0xA4, 0xA5, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(false, true, 0xA1, 0xA3, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(true, true, 0xC6, 0x41, SdoAbortCode.CommandSpecifierInvalid)]
    public async Task ClientAbortsMalformedPeerResponses(bool upload, bool block, byte original, byte replacement, SdoAbortCode expected)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[8]);
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        ecu.Transform = message =>
        {
            if (message.Payload.Span[0] != original) return message;
            var frame = message.Payload.ToArray(); frame[0] = replacement;
            return Replace(message, frame);
        };
        var error = await Assert.ThrowsAsync<SdoAbortException>(async () =>
        {
            if (upload) await client.UploadAsync(42, 0x2000, 0, block ? SdoTransferMode.Block : SdoTransferMode.Auto);
            else await client.DownloadAsync(42, 0x2000, 0, new byte[8], block ? SdoTransferMode.Block : SdoTransferMode.Auto);
        });
        Assert.Equal(SdoAbortOrigin.Local, error.Origin);
        Assert.Equal((uint)expected, error.AbortCode);
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
    }

    [Fact]
    public async Task ProtocolSwitchCannotExceedTheAdvertisedThreshold()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[8]);
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool, null, new Cia510Options { BlockUploadSwitchThreshold = 3 });
        tool.Transform = message =>
        {
            if (message.Payload.Span[0] != 0xA4) return message;
            var frame = message.Payload.ToArray(); frame[0] = 0x40;
            return Replace(message, frame);
        };
        var error = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2000, 0, SdoTransferMode.Block));
        Assert.Equal((uint)SdoAbortCode.LengthTooHigh, error.AbortCode);
    }

    [Theory]
    [InlineData(false, 0x71, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(false, 0x70, SdoAbortCode.ToggleBitNotAlternated)]
    [InlineData(true, 0xA5, SdoAbortCode.CommandSpecifierInvalid)]
    public void ServerRejectsInvalidUploadContinuation(bool block, byte command, SdoAbortCode expected)
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[8]);
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { block ? (byte)0xA4 : (byte)0x40, 0, 0x20, 0, 3, 0, 0, 0 });
        Receive(ecu, new byte[] { command, 0, 0, 0, 0, 0, 0, 0 });
        AssertAbort(ecu, expected);
    }

    [Theory]
    [InlineData(0, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(1, SdoAbortCode.CommandSpecifierInvalid)]
    [InlineData(2, SdoAbortCode.InvalidSequenceNumber)]
    [InlineData(3, SdoAbortCode.InvalidSequenceNumber)]
    public void ServerValidatesBlockAckCommandHistoryAndRetryLimit(int invalid, SdoAbortCode expected)
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[8]);
        using var server = new Cia510Server(ecu, od, new Cia510Options { MaxBlockRetries = 1 });
        Receive(ecu, new byte[] { 0xA4, 0, 0x20, 0, 3, 0, 0, 0 });
        Receive(ecu, new byte[] { 0xA3, 0, 0, 0, 0, 0, 0, 0 });
        if (invalid == 0) Receive(ecu, new byte[] { 0xA3, 0, 0, 0, 0, 0, 0, 0 });
        else if (invalid == 1)
        {
            Receive(ecu, new byte[] { 0xA2, 2, 3, 0, 0, 0, 0, 0 });
            Receive(ecu, new byte[] { 0xA7, 0, 0, 0, 0, 0, 0, 0 });
        }
        else
        {
            Receive(ecu, new byte[] { 0xA2, invalid == 2 ? (byte)1 : (byte)0, 3, 0, 0, 0, 0, 0 });
            Receive(ecu, new byte[] { 0xA2, 0, 3, 0, 0, 0, 0, 0 });
        }
        AssertAbort(ecu, expected);
    }

    [Theory]
    [InlineData(6, 0xC1, SdoAbortCode.LengthTooHigh)]
    [InlineData(8, 0xC1, SdoAbortCode.LengthTooLow)]
    [InlineData(7, 0xCF, SdoAbortCode.CommandSpecifierInvalid)]
    public void InvalidBlockEndNeverCommits(byte declared, byte command, SdoAbortCode expected)
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[] { 99 });
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { 0xC2, 0, 0x20, 0, declared, 0, 0, 0 });
        Receive(ecu, new byte[] { 0x81, 1, 2, 3, 4, 5, 6, 7 });
        Receive(ecu, new byte[] { command, 0, 0, 0, 0, 0, 0, 0 });
        AssertAbort(ecu, expected);
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
    }

    [Theory]
    [InlineData(0x21, 1, SdoAbortCode.LengthTooLow)]
    [InlineData(0x21, 3, SdoAbortCode.LengthTooHigh)]
    [InlineData(0xC2, 1, SdoAbortCode.LengthTooLow)]
    [InlineData(0xC2, 3, SdoAbortCode.LengthTooHigh)]
    public void FixedWidthsAreValidatedBeforeLongDownloads(byte command, byte length, SdoAbortCode expected)
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddU16(0x2000, 0, 7);
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { command, 0, 0x20, 0, length, 0, 0, 0 });
        AssertAbort(ecu, expected);
        Assert.Equal(7u, od.ReadUnsigned(0x2000, 0));
    }

    private static void Receive(Cia510TestNode ecu, byte[] bytes) => Cia510SegmentedTests.Receive(ecu, bytes);
    private static J1939Message Replace(J1939Message original, byte[] bytes)
        => new(original.Pgn, bytes, original.Priority, original.SourceAddress, original.DestinationAddress);
    private static void AssertAbort(Cia510TestNode ecu, SdoAbortCode code)
    {
        var bytes = ecu.Sent.Last().Payload.ToArray();
        Assert.Equal(0x80, bytes[0]); Assert.Equal((uint)code, BitConverter.ToUInt32(bytes, 4));
    }
}
