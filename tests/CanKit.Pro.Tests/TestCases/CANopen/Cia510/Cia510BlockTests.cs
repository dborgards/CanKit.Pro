using System;
using System.Linq;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510BlockTests
{
    [Fact]
    public void BlockDownloadNegotiatesCrcAndCommitsOnlyAfterVerifiedEnd()
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[] { 99 });
        using var server = new Cia510Server(ecu, od);
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0xC6, 0, 0x20, 0, 9, 0, 0, 0 });
        Assert.Equal(0xA4, ecu.Sent.Last().Payload.Span[0]);
        Cia510SegmentedTests.Receive(ecu, new byte[] { 1, 49, 50, 51, 52, 53, 54, 55 });
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0x82, 56, 57, 0, 0, 0, 0, 0 });
        Assert.Equal(0xA2, ecu.Sent.Last().Payload.Span[0]);
        Assert.Equal(2, ecu.Sent.Last().Payload.Span[1]);
        Assert.Equal(new byte[] { 99 }, od.ReadRaw(0x2000, 0));
        // Independent CiA 301 CRC-16/XMODEM check vector: "123456789" -> 31C3h.
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0xD5, 0xC3, 0x31, 0, 0, 0, 0, 0 });
        Assert.Equal(0xA1, ecu.Sent.Last().Payload.Span[0]);
        Assert.Equal(System.Text.Encoding.ASCII.GetBytes("123456789"), od.ReadRaw(0x2000, 0));
    }

    [Fact]
    public void BlockUploadWaitsForStartAndAcknowledgementBeforeEnd()
    {
        using var ecu = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, System.Text.Encoding.ASCII.GetBytes("123456789"));
        using var server = new Cia510Server(ecu, od);
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0xA4, 0, 0x20, 0, 2, 0, 0, 0 });
        Assert.Equal(0xC6, Assert.Single(ecu.Sent).Payload.Span[0]);
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0xA3, 0, 0, 0, 0, 0, 0, 0 });
        Assert.Equal(3, ecu.Sent.Count);
        Assert.Equal(1, ecu.Sent[1].Payload.Span[0]);
        Assert.Equal(0x82, ecu.Sent[2].Payload.Span[0]);
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0xA2, 2, 2, 0, 0, 0, 0, 0 });
        Assert.Equal(new byte[] { 0xD5, 0xC3, 0x31, 0, 0, 0, 0, 0 }, ecu.Sent.Last().Payload.ToArray());
        Cia510SegmentedTests.Receive(ecu, new byte[] { 0xA1, 0, 0, 0, 0, 0, 0, 0 });
        Assert.Equal(4, ecu.Sent.Count);
    }
}
