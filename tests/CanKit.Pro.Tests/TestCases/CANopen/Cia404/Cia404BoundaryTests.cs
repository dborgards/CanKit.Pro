using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia404;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia404;

public class Cia404BoundaryTests
{
    [Theory]
    [InlineData(OdDataType.Integer16, -32768, 32767)]
    [InlineData(OdDataType.Integer24, -8388608, 8388607)]
    [InlineData(OdDataType.Integer32, -2147483648, 2147483647)]
    public void Integer_limits_are_exact_in_the_codec_and_dictionary(OdDataType type, double min, double max)
    {
        using var rig = new Cia404Rig(new Cia404Configuration { ValueType = type, EnableOnBoot = true });
        rig.Read(Cia404Objects.Numeric(0x148, type)).Should().Be(min);
        rig.Read(Cia404Objects.Numeric(0x149, type)).Should().Be(max);
        foreach (var value in new[] { min, -1, 0, max })
        {
            Cia404Codec.Decode(type, Cia404Codec.Encode(type, value)).Should().Be(value);
            rig.Sample(value);
            rig.Read(Cia404Objects.Numeric(0x130, type)).Should().Be(value);
        }
        foreach (var value in new[] { min - 1, max + 1, 0.1, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => rig.Sample(value));
        rig.Write(0x6126, 2);
        rig.Read(0x6150).Should().Be(67);
        rig.Write(Cia404Objects.Numeric(0x138, type), min);
        rig.Read(Cia404Objects.Numeric(0x140, type)).Should().Be(max);
        rig.Sample(min);
        rig.Read(0x6150).Should().Be(69);
        rig.Write(Cia404Objects.Numeric(0x138, type), max);
        rig.Read(Cia404Objects.Numeric(0x140, type)).Should().Be(min);
    }

    [Fact]
    public void Float_and_signature_payloads_are_little_endian_and_checked()
    {
        Cia404Codec.Encode(OdDataType.Real32, -1.5).Should().Equal(0, 0, 192, 191);
        Cia404Codec.Encode(OdDataType.Integer24, -2).Should().Equal(254, 255, 255);
        Cia404Codec.Encode(OdDataType.Unsigned32, Cia404Signatures.Tare).Should().Equal(0x74, 0x61, 0x72, 0x61);
        Cia404Codec.Encode(OdDataType.Unsigned32, Cia404Signatures.Zero).Should().Equal(0x7A, 0x65, 0x72, 0x6F);
        Assert.Throws<ArgumentNullException>(() => Cia404Codec.Decode(OdDataType.Real32, null!));
        Assert.Throws<InvalidDataException>(() => Cia404Codec.Decode(OdDataType.Real32, new byte[3]));
        Assert.Throws<NotSupportedException>(() => Cia404Codec.Encode(OdDataType.Domain, 1));
        Assert.Throws<NotSupportedException>(() => Cia404Codec.Encode(OdDataType.Unsigned64, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Codec.Encode(OdDataType.Boolean, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Codec.Encode(OdDataType.Real32, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Codec.Encode(OdDataType.Real32, double.MaxValue));
    }

    [Fact]
    public void Only_numeric_objects_repeat_in_all_banks()
    {
        Cia404Objects.All.Select(o => o.Index).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        foreach (var obj in Cia404Objects.All)
        {
            Cia404Objects.Get(obj.Index).Should().BeSameAs(obj);
            if (obj.IsArray)
            {
                obj.EntryType(0).Should().Be(OdDataType.Unsigned8);
                obj.EntryType(199).Should().Be(obj.DataType);
                Assert.Throws<ArgumentOutOfRangeException>(() => obj.EntryType(200));
            }
            else
            {
                obj.EntryType(0).Should().Be(obj.DataType);
                Assert.Throws<ArgumentOutOfRangeException>(() => obj.EntryType(1));
            }
            if (obj.Index >= 0x7000) Cia404Objects.Numeric(obj.Index & 0xFFF, obj.DataType).Should().Be(obj.Index);
        }
        Cia404Objects.Alarm(0x850B, 16).Should().Be(0x85FB);
        Cia404Objects.Get(0x6119).DataType.Should().Be(OdDataType.UnicodeString);
        Cia404Objects.Get(0x667C).DataType.Should().Be(OdDataType.Unsigned8);
        Cia404Objects.Get(0x61E4).DataType.Should().Be(OdDataType.Domain);
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Numeric(-1, OdDataType.Integer16));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Numeric(0x150, OdDataType.Real32));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Numeric(0x6130, OdDataType.Real32));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Alarm(0x6508, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Alarm(0x6518, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Alarm(0x6501, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia404Objects.Get(0x6113));
    }

    [Fact]
    public void Euromap_identity_and_nested_domains_reject_partial_or_invalid_data()
    {
        Cia404EuromapIdentity.Parse(0x0203014B).Should().Be(new Cia404EuromapIdentity(1, 3, 2));
        foreach (uint value in new uint[] { 0x0100004B, 0x0100034B, 0x0000014B, 0x0100014C })
            Assert.Throws<InvalidDataException>(() => Cia404EuromapIdentity.Parse(value));
        byte[] domain = { 2, 1, 0, 0, 0, 1, 255, 255, 255, 255, 1, 0, 0, 0,
            0, 0, 0, 128, 2, 0, 0, 0, 0, 255, 255, 255, 127, 0, 0, 0, 128, 0, 0, 0, 0 };
        var groups = Cia404Euromap.DecodeRanges(domain);
        groups[0].Ranges.Single().Start.Should().Be(-1);
        groups[0].Ranges.Single().End.Should().Be(1);
        groups[1].SensorTypes.Should().Be(0x80000000u);
        groups[1].Ranges.Should().Equal(new Cia404MeasuringRange(0, int.MaxValue), new Cia404MeasuringRange(int.MinValue, 0));
        for (int i = 0; i < domain.Length; i++)
            Assert.Throws<InvalidDataException>(() => Cia404Euromap.DecodeRanges(domain.Take(i).ToArray()));
        Assert.Throws<ArgumentNullException>(() => Cia404Euromap.DecodeRanges(null!));
        Assert.Throws<InvalidDataException>(() => Cia404Euromap.DecodeRanges(new byte[] { 0 }));
        Assert.Throws<InvalidDataException>(() => Cia404Euromap.DecodeRanges(domain.Concat(new byte[] { 0 }).ToArray()));
    }

    [Fact]
    public void Configuration_and_channel_validation_precede_actor_work()
    {
        Assert.Throws<ArgumentNullException>(() => new Cia404Device(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { Channels = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { Channels = 200 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { ValueType = OdDataType.Unsigned16 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { AlarmsPerChannel = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { AlarmsPerChannel = 17 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { Blocks = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { Blocks = (Cia404Blocks)128 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia404Device(new Cia404Configuration { Function = (Cia404Function)3 }));
        Assert.Throws<ArgumentException>(() => new Cia404Device(new Cia404Configuration { Function = Cia404Function.Euromap75, Blocks = Cia404Blocks.Device }));
        var sensor = new Cia404Device(new Cia404Configuration());
        Assert.Throws<ArgumentNullException>(() => Cia404Device.AddTo(null!, sensor));
        Assert.Throws<ArgumentNullException>(() => Cia404Device.AddTo(new CanOpenNodeOptions(), null!));
        Assert.Throws<ArgumentNullException>(() => sensor.Attach(null!));
        Assert.Throws<InvalidOperationException>(() => sensor.SetMeasurement(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sensor.SetMeasurement(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sensor.SetMeasurement(2, 0));
        Assert.Throws<InvalidOperationException>(() => sensor.ReadDigitalOutputs(1));
        using var rig = new Cia404Rig(sensor);
        Assert.Throws<InvalidOperationException>(() => new Cia404Rig(sensor));
        var controller = new Cia404Device(new Cia404Configuration { Blocks = Cia404Blocks.Controller });
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.StepController(1, 0, TimeSpan.Zero));
        Cia404Device.AddTo(new CanOpenNodeOptions { PdoCount = 12 }, controller).PdoCount.Should().Be(12);
    }
}
