using System;
using System.Linq;
using CanKit.Pro.CANopen.Cia410;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

// FR-CO-082, ADR-14.
public sealed class Cia410Tests
{
    [Theory]
    [InlineData(Cia410Class.C1, 0x0001019Au, 1, 0x6010, 16, 1)]
    [InlineData(Cia410Class.C2, 0x0002019Au, 1, 0x6010, 16, 2)]
    [InlineData(Cia410Class.C3, 0x0003019Au, 2, 0x6110, 32, 1)]
    [InlineData(Cia410Class.C4, 0x0004019Au, 2, 0x6110, 32, 2)]
    public void ClassDeterminesDeviceTypeAndDefaultPdo(Cia410Class kind, uint word, int number, int index, int bits, int count)
    {
        var c = new Cia410Configuration { Class = kind };
        Assert.Equal(word, c.DeviceType.Value);
        var pdo = Assert.Single(c.DefaultPdos);
        Assert.Equal(number, pdo.Number);
        Assert.Equal(count, pdo.Entries.Count);
        Assert.Equal(index, pdo.Entries[0].Index);
        Assert.Equal(bits, pdo.Entries[0].Bits);
    }

    [Fact]
    public void SpecialMappingOnePlacesTemperatureFirstAndShiftsLogicalDevice()
    {
        var c = new Cia410Configuration { Class = Cia410Class.C2, PdoMapping = Cia410PdoMapping.Special1, LogicalDevice = 2 };
        var pdo = Assert.Single(c.DefaultPdos);
        Assert.Equal(129, pdo.Number);
        Assert.Equal(new ushort[] { 0x7511, 0x7010, 0x7020 }, pdo.Entries.Select(e => e.Index));
    }

    [Fact]
    public void J1939RefusesSafetyAndCanOpenMappingOptions()
    {
        Assert.Throws<ArgumentException>(() => new Cia410Configuration { Transport = Cia410Transport.J1939, Safety = true }.Validate());
        Assert.Throws<ArgumentException>(() => new Cia410Configuration { Transport = Cia410Transport.J1939, PdoMapping = Cia410PdoMapping.Special1 }.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(999)]
    public void ReservedResolutionIsRejected(ushort resolution)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new Cia410Configuration { Resolution = resolution }.Validate());

    [Fact]
    public void J1939UsesSignedLittleEndianAndReservedFiller()
    {
        var message = Cia410J1939.Encode(Cia410Objects.SlopeLong16, -1234);
        Assert.Equal(0xFC64u, message.Pgn);
        Assert.Equal((byte)3, message.Priority);
        Assert.Equal(new byte[] { 0x2E, 0xFB, 255, 255, 255, 255, 255, 255 }, message.Payload.ToArray());
        Assert.Equal(-1234, Cia410J1939.Decode(message).Value);
    }

    [Fact]
    public void SafetyCrcUsesOnlyClassTermsInSpecifiedOrder()
    {
        // Independent CRC-16/XMODEM oracle for B tables 70-73.
        var expected = Crc(new byte[] { 8, 3, 0x78, 0x56, 0x34, 0x12, 4, 0xFF, 0xFF, 0xFF, 0xFF, 7, 2, 8, 1 });
        Assert.Equal(expected, Cia410Safety.ComputeSignature(Cia410Class.C4, 0x12345678, -1, 2, 1));
    }

    private static ushort Crc(byte[] bytes)
    {
        uint crc = 0;
        foreach (var b in bytes)
        {
            crc ^= (uint)b << 8;
            for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1;
        }
        return (ushort)crc;
    }
}
