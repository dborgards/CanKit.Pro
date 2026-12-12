using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510SegmentedTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(21)]
    public async Task SegmentedTransfersRoundTripAndUseAlternatingToggleBits(int length)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Address = 42, Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, Array.Empty<byte>());
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        var value = Enumerable.Range(0, length).Select(x => (byte)(x * 19)).ToArray();
        await client.DownloadAsync(42, 0x2000, 0, value);
        Assert.Equal(value, od.ReadRaw(0x2000, 0));
        Assert.Equal(0x21, tool.Sent[0].Payload.Span[0]);
        var segments = tool.Sent.Skip(1).ToArray();
        Assert.Equal(Math.Max(1, (length + 6) / 7), segments.Length);
        for (int i = 0; i < segments.Length; i++)
        {
            Assert.Equal((i % 2) * 0x10, segments[i].Payload.Span[0] & 0x10);
            Assert.Equal(i == segments.Length - 1 ? 1 : 0, segments[i].Payload.Span[0] & 1);
        }
        Assert.Equal(value, await client.UploadAsync(42, 0x2000));
    }

    [Fact]
    public void ServerCommitsUnspecifiedLengthOnlyAfterFinalSegment()
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[] { 99 });
        using var server = new Cia510Server(ecu, od);
        Receive(ecu, new byte[] { 0x20, 0, 0x20, 0, 0, 0, 0, 0 });
        Assert.Equal(0x60, ecu.Sent.Last().Payload.Span[0]);
        Receive(ecu, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 });
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
        Receive(ecu, new byte[] { 0x1B, 8, 9, 0, 0, 0, 0, 0 });
        Assert.Equal(0x30, ecu.Sent.Last().Payload.Span[0]);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, od.ReadRaw(0x2000, 0));
    }

    internal static void Receive(Cia510TestNode node, byte[] payload, byte source = 200)
        => node.Receive(new J1939Message(Cia510Protocol.Cam11, payload, sourceAddress: source, destinationAddress: node.Address ?? 254));
}
