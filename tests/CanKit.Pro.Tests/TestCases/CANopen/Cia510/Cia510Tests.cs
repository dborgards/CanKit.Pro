using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

// FR-CO-083.
public sealed class Cia510Tests
{
    [Fact]
    public void PgnPriorityDestinationAndEmergencyBytesMatch510()
    {
        var cam = Cia510Protocol.ClientMessage(200, new byte[] { 0x40, 0x10, 0x60, 0, 0, 0, 0, 0 });
        Assert.Equal(0x500u, cam.Pgn);
        Assert.Equal(7, cam.Priority);
        Assert.Equal(200, cam.DestinationAddress);
        Assert.Equal(0x600u, Cia510Protocol.ServerMessage(42, cam.Payload).Pgn);
        var cem = Cia510Protocol.EmergencyMessage(new EmcyMessage(42, 0xFF02, 0x21, new byte[] { 1, 2 }));
        Assert.Equal(0xFC68u, cem.Pgn);
        Assert.Equal(1, cem.Priority);
        Assert.Equal(new byte[] { 2, 255, 0x21, 1, 2, 0, 0, 0 }, cem.Payload.ToArray());
        Assert.Throws<ArgumentException>(() => Cia510Protocol.ClientMessage(42, new byte[7]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia510Protocol.ServerMessage(255, new byte[8]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ExpeditedUploadAndDownloadPreserveEveryPayloadWidth(int width)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Address = 42, Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[width]);
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        var value = Enumerable.Range(1, width).Select(x => (byte)(x * 37)).ToArray();
        await client.DownloadAsync(42, 0x2000, 0, value);
        Assert.Equal(value, await client.UploadAsync(42, 0x2000, 0));
        Assert.All(tool.Sent, x => { Assert.Equal(0x500u, x.Pgn); Assert.Equal(7, x.Priority); Assert.Equal(42, x.DestinationAddress); });
        Assert.All(ecu.Sent, x => { Assert.Equal(0x600u, x.Pgn); Assert.Equal(200, x.DestinationAddress); Assert.Equal(8, x.Payload.Length); });
    }

    [Fact]
    public async Task ServerAccessFailuresAndAbortCodesReachTheTool()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Address = 42, Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddU16(0x2000, 0, 0, OdAccess.ReadOnly);
        od.AddU8(0x2001, 0, 0, OdAccess.WriteOnly);
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        Assert.Equal((uint)SdoAbortCode.AttemptWriteReadOnly, (await Assert.ThrowsAsync<SdoAbortException>(() => client.DownloadAsync(42, 0x2000, 0, new byte[2]))).AbortCode);
        Assert.Equal((uint)SdoAbortCode.AttemptReadWriteOnly, (await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2001, 0))).AbortCode);
        Assert.Equal((uint)SdoAbortCode.SubIndexDoesNotExist, (await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2000, 1))).AbortCode);
        Assert.Equal((uint)SdoAbortCode.ObjectDoesNotExist, (await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2002, 0))).AbortCode);
    }

    [Fact]
    public void ServerIgnoresOtherDestinationsMalformedFramesAndAbort()
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddU8(0x2000, 0, 7);
        using var server = new Cia510Server(ecu, od);
        ecu.Receive(new J1939Message(0x500, new byte[] { 0x40, 0, 0x20, 0, 0, 0, 0, 0 }, sourceAddress: 20, destinationAddress: 41));
        ecu.Receive(new J1939Message(0x500, new byte[7], sourceAddress: 20, destinationAddress: 42));
        ecu.Receive(new J1939Message(0x500, new byte[] { 0x80, 0, 0x20, 0, 0, 0, 0, 0 }, sourceAddress: 20, destinationAddress: 42));
        Assert.Empty(ecu.Sent);
        ecu.Receive(new J1939Message(0x500, new byte[] { 0xFF, 0, 0x20, 0, 10, 0, 0, 0 }, sourceAddress: 20, destinationAddress: 42));
        Assert.Equal(0x80, Assert.Single(ecu.Sent).Payload.Span[0]);
        Assert.Equal((uint)SdoAbortCode.CommandSpecifierInvalid, BitConverter.ToUInt32(ecu.Sent[0].Payload.ToArray(), 4));
    }

    [Fact]
    public async Task TimeoutCancellationAndDisposalReleaseTheExchange()
    {
        using var tool = new Cia510TestNode();
        using var client = new Cia510Client(tool, TimeSpan.FromMilliseconds(20));
        var failure = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(1, 0x2000, 0));
        Assert.Equal(SdoAbortOrigin.Local, failure.Origin);
        Assert.Equal((uint)SdoAbortCode.SdoProtocolTimedOut, failure.AbortCode);
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadAsync(1, 0x2000, 0, stop.Token));
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.UploadAsync(1, 0x2000, 0));
    }
}
