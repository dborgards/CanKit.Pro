using System;
using System.Linq;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

public class J1939SpnWriteTests
{
    private static J1939SpnDefinition Field(int width, bool signed = false) =>
        new(1, "Test", 0xFE01, ByteOffset: 1, StartBit: 5, BitLength: width,
            Resolution: 1, Offset: 0, Unit: "", IsSigned: signed);

    [Fact]
    public void Eec1_Engine_Speed_At_1500_Rpm()
    {
        Assert.True(J1939SpnCatalog.Default.TryGet(190, out var speed));
        var buffer = Enumerable.Repeat((byte)0xFF, 8).ToArray();
        speed!.Write(buffer, 1500);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xE0, 0x2E, 0xFF, 0xFF, 0xFF }, buffer);
        Assert.Equal(1500, speed.Extract(buffer).Value);
    }

    [Theory]
    [InlineData(-0.25, 0xB5, 0xBF, -0.5)] // raw -2.5 -> -3
    [InlineData(2.25, 0x75, 0x80, 2.5)]   // raw +2.5 -> +3
    [InlineData(2.24, 0x55, 0x80, 2.0)]
    public void Signed_Cross_Byte_Field_Rounds_And_Preserves_Both_Neighbours(
        double input, byte low, byte high, double expected)
    {
        var field = Field(9, signed: true) with { Resolution = 0.5, Offset = 1 };
        var buffer = new byte[] { 0x22, 0x55, 0x80, 0x11 };
        field.Write(buffer, input);
        Assert.Equal(new byte[] { 0x22, low, high, 0x11 }, buffer);
        Assert.Equal(expected, field.Extract(buffer).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_Small_Field_Measurement_Round_Trips_And_Indicators_Are_Excluded(bool signed)
    {
        var buffer = new byte[4];
        for (int width = 1; width <= 10; width++)
        {
            var field = Field(width, signed) with { Resolution = -0.25, Offset = 12 };
            int limit = 1 << width;
            for (int raw = 0; raw < limit; raw++)
            {
                int integer = signed && raw >= limit / 2 ? raw - limit : raw;
                double value = integer * field.Resolution + field.Offset;
                if (J1939Spn.Classify((ulong)raw, width, signed) == J1939SpnValueKind.Valid)
                {
                    field.Write(buffer, value);
                    var decoded = field.Extract(buffer);
                    Assert.Equal((ulong)raw, decoded.Raw);
                    Assert.Equal(value, decoded.Value);
                }
                else
                {
                    Reject(bytes => field.Write(bytes, value));
                }
            }
        }
    }

    [Theory]
    [InlineData(2, false, J1939SpnValueKind.Error, 2UL)]
    [InlineData(3, false, J1939SpnValueKind.NotAvailable, 7UL)]
    [InlineData(4, false, J1939SpnValueKind.ParameterSpecific, 11UL)]
    [InlineData(5, false, J1939SpnValueKind.Reserved, 29UL)]
    [InlineData(9, true, J1939SpnValueKind.NotAvailable, 0xFFUL)]
    [InlineData(16, true, J1939SpnValueKind.Error, 0x7EFFUL)]
    [InlineData(16, false, J1939SpnValueKind.NotAvailable, 0xFFFFUL)]
    [InlineData(64, false, J1939SpnValueKind.Error, 0xFEFFFFFFFFFFFFFFUL)]
    [InlineData(64, true, J1939SpnValueKind.Reserved, 0x7DFFFFFFFFFFFFFFUL)]
    public void Indicators_Use_The_Highest_Code_In_Their_Band(
        int width, bool signed, J1939SpnValueKind kind, ulong raw)
    {
        var field = Field(width, signed) with { Resolution = 0 };
        var buffer = new byte[10];
        field.WriteIndicator(buffer, kind);
        var decoded = field.Extract(buffer);
        Assert.Equal(kind, decoded.Kind);
        Assert.Equal(raw, decoded.Raw);
    }

    [Theory]
    [InlineData(1, false, J1939SpnValueKind.NotAvailable)]
    [InlineData(2, false, J1939SpnValueKind.Reserved)]
    [InlineData(3, false, J1939SpnValueKind.ParameterSpecific)]
    [InlineData(7, true, J1939SpnValueKind.Error)]
    [InlineData(16, false, J1939SpnValueKind.Valid)]
    [InlineData(64, true, (J1939SpnValueKind)99)]
    public void Unsupported_Indicators_Leave_The_Field_Alone(int width, bool signed, J1939SpnValueKind kind)
        => Reject(bytes => Field(width, signed).WriteIndicator(bytes, kind));

    [Fact]
    public void Wide_Fields_Check_Exclusive_Upper_Bounds_And_Keep_Exact_Raw_Bits()
    {
        var buffer = new byte[10];
        var signed = Field(64, true);
        var unsigned = Field(64);
        signed.Write(buffer, long.MinValue);
        Assert.Equal(1UL << 63, signed.Extract(buffer).Raw);
        unsigned.Write(buffer, Math.Pow(2, 63));
        Assert.Equal(1UL << 63, unsigned.Extract(buffer).Raw);
        Reject(bytes => signed.Write(bytes, Math.Pow(2, 63)));
        Reject(bytes => signed.Write(bytes, -Math.Pow(2, 63) - 2048));
        Reject(bytes => unsigned.Write(bytes, Math.Pow(2, 64)));
        Reject(bytes => unsigned.Write(bytes, -1));

        const ulong exact = 0xFEDCBA9876543211UL;
        signed.WriteRaw(buffer, exact);
        Assert.Equal(exact, signed.Extract(buffer).Raw);
        unsigned.WriteRaw(buffer, ulong.MaxValue);
        Assert.Equal(ulong.MaxValue, unsigned.Extract(buffer).Raw);
        Reject(bytes => Field(63).WriteRaw(bytes, 1UL << 63));
    }

    [Theory]
    [InlineData(double.NaN, 1, 0)]
    [InlineData(double.PositiveInfinity, 1, 0)]
    [InlineData(double.NegativeInfinity, 1, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(1, double.NaN, 0)]
    [InlineData(1, double.PositiveInfinity, 0)]
    [InlineData(1, 1, double.NegativeInfinity)]
    [InlineData(1, 1, double.NaN)]
    [InlineData(1, double.Epsilon, 0)]
    [InlineData(double.MaxValue, 1, -double.MaxValue)]
    [InlineData(double.MaxValue, 1.1e308, 0)] // rounded raw 2 would decode to infinity
    [InlineData(0xFAFF + 0.5, 1, 0)] // rounds into the parameter-specific band
    [InlineData(0xFF00, 1, 0)]
    [InlineData(65536, 1, 0)]
    [InlineData(-0.5, 1, 0)]
    public void Invalid_Measurements_And_Scaling_Leave_The_Buffer_Unchanged(
        double value, double resolution, double offset)
        => Reject(bytes => (Field(16) with { Resolution = resolution, Offset = offset }).Write(bytes, value));

    [Fact]
    public void Resolution_Rejects_Both_Zeros_But_Accepts_The_Smallest_Signed_Scales()
    {
        foreach (double sign in new[] { -1d, 1d })
        {
            var zero = Field(8) with { Resolution = sign * 0d };
            Reject(bytes => zero.Write(bytes, 0));

            var tiny = Field(8) with { Resolution = sign * double.Epsilon };
            var buffer = new byte[3];
            tiny.Write(buffer, tiny.Resolution);
            Assert.Equal(1UL, tiny.Extract(buffer).Raw);
        }
    }

    [Fact]
    public void Field_Validation_Precedes_Writing()
    {
        Reject(bytes => Field(0).Write(bytes, 0));
        Reject(bytes => Field(65).WriteIndicator(bytes, J1939SpnValueKind.Error));
        Reject(bytes => (Field(8) with { StartBit = 8 }).Write(bytes, 1));
        Reject(bytes => (Field(16) with { ByteOffset = int.MaxValue }).Write(bytes, 1));
        Reject(bytes => Field(64).Write(bytes.AsSpan(0, 9), 1));
        Reject(bytes => Field(64).WriteIndicator(bytes.AsSpan(0, 9), J1939SpnValueKind.Error));
        Reject(bytes => Field(64).WriteRaw(bytes.AsSpan(0, 9), 0));
    }

    private static void Reject(Action<byte[]> write)
    {
        var original = Enumerable.Repeat((byte)0xA5, 10).ToArray();
        var buffer = original.ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => write(buffer));
        Assert.Equal(original, buffer);
    }
}
