using System;
using System.Linq;
using CanKit.Pro.CANopen.Cia410;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410BoundaryTests
{
    [Theory]
    [InlineData(0x6010, -32768, 0xFC64u)]
    [InlineData(0x6020, 32767, 0xFC66u)]
    [InlineData(0x6110, int.MinValue, 0xFC65u)]
    [InlineData(0x6120, int.MaxValue, 0xFC67u)]
    public void J1939LimitsAreSignedValues(int index, int value, uint pgn)
    {
        var message = Cia410J1939.Encode(Cia410Objects.Get((ushort)index), value);
        Assert.Equal(pgn, message.Pgn);
        Assert.Equal(value, Cia410J1939.Decode(message).Value);
    }

    [Fact]
    public void MalformedFramesAndUnsupportedParametersAreRejected()
    {
        Assert.Throws<ArgumentException>(() => Cia410J1939.Decode(new J1939Message(0xFC64, new byte[7])));
        Assert.Throws<ArgumentException>(() => Cia410J1939.Decode(new J1939Message(0xF000, new byte[8])));
        Assert.Throws<ArgumentException>(() => Cia410J1939.Encode(Cia410Objects.Resolution, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia410J1939.Encode(Cia410Objects.SlopeLong16, 32768));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia410Objects.Get(0x6666));
    }

    [Fact]
    public void ConfigurationRejectsReservedClassesMappingsAndLogicalDevices()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia410Configuration { Class = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia410Configuration { Transport = (Cia410Transport)2 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia410Configuration { LogicalDevice = 8 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia410Configuration { PdoMapping = (Cia410PdoMapping)7 }.Validate());
        Assert.Throws<ArgumentException>(() => new Cia410Configuration { Class = Cia410Class.C4, PdoMapping = Cia410PdoMapping.Special1 }.Validate());
        Assert.Throws<ArgumentException>(() => new Cia410Configuration { PdoMapping = Cia410PdoMapping.Special2 }.Validate());
        Assert.Empty(new Cia410Configuration { Transport = Cia410Transport.J1939 }.DefaultPdos);
        Assert.Equal(0x3204019Au, new Cia410Configuration { Class = Cia410Class.C4, Safety = true, PdoMapping = Cia410PdoMapping.Special2 }.DeviceType.Value);
        Assert.Equal(2, new Cia410Configuration { IncludeOtherWidth = true }.DefaultPdos.Count);
        Assert.Equal(1, Assert.Single(new Cia410Configuration { Class = Cia410Class.C4, PdoMapping = Cia410PdoMapping.Special2 }.DefaultPdos).Number);
    }

    [Theory]
    [InlineData(Cia410Class.C1, 2)]
    [InlineData(Cia410Class.C2, 4)]
    [InlineData(Cia410Class.C3, 4)]
    [InlineData(Cia410Class.C4, 8)]
    public void SafetyMappingsContainAlternatingNormalAndInverseBytes(Cia410Class kind, int bytes)
    {
        var mapping = Cia410Safety.DefaultMapping(kind, 1);
        Assert.Equal(bytes, mapping.Entries.Count);
        Assert.All(mapping.Entries, e => Assert.Equal(8, e.BitLength));
        Assert.True(mapping.HasSeparateInvertedObjects);
        Assert.Equal(mapping.Entries[0].Index + 1, mapping.InvertedEntries[0].Index);
    }

    [Fact]
    public void J1939IdentityErrorsAndDisposal()
    {
        var c = new Cia410Configuration { Transport = Cia410Transport.J1939, IncludeOtherWidth = true };
        using var device = new Cia410J1939Device(c, vendorId: 42);
        Assert.Equal(new byte[] { 42, 0, 0, 0 }, device.ReadParameter(0x1018, 1));
        device.SetTemperature(30);
        Assert.Equal(30, device.Read(Cia410Objects.Temperature));
        device.SetSensorDefect(Cia410Axis.Longitudinal, true);
        Assert.Equal((byte)0x21, device.ReadParameter(0x1001)[0]);
        device.SetSensorDefect(Cia410Axis.Longitudinal, false);
        Assert.Equal((byte)0, device.ReadParameter(0x1001)[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetMeasurement(Cia410Axis.Lateral, 1));
        Assert.Throws<ArgumentException>(() => device.Write(Cia410Objects.Resolution, 2));
        Assert.Throws<ArgumentException>(() => device.Write(Cia410Objects.SlopeLong16, 2));
        Assert.Throws<ArgumentException>(() => device.Write(Cia410Objects.Get(0x6021), 2));
        Assert.Equal(2, device.CreateMessages().Count);
        device.Dispose();
        Assert.Throws<ObjectDisposedException>(() => device.CreateMessages());
    }
}
