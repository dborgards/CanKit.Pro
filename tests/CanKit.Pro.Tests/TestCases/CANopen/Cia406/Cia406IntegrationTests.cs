using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia406;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia406;

[Trait("Requirement", "FR-CO-085")]
public sealed class Cia406IntegrationTests
{
    private sealed class Composite : CanOpenProfileRig
    {
        internal Composite(Cia406Device first, Cia406Device second)
            : base("cia406-composite", Cia406Device.AddTo(Cia406Device.AddTo(WritablePdoRecords, first), second), null) { }
    }

    [Fact]
    public async Task Two_encoders_have_independent_presets_and_absolute_mapping_records()
    {
        var first = new Cia406Device(new Cia406Configuration());
        var second = new Cia406Device(new Cia406Configuration { EncoderType = Cia406EncoderType.AbsoluteLinear, LogicalDevice = 1 });
        using var rig = new Composite(first, second);
        Assert.Equal(0xFFFF0196u, rig.Od.ReadUnsigned(0x1000, 0));
        Assert.Equal(0x00010196u, rig.Od.ReadUnsigned(0x67FF, 0));
        Assert.Equal(0x00080196u, rig.Od.ReadUnsigned(0x6FFF, 0));
        Assert.Equal(0x68040020u, rig.Od.ReadUnsigned(0x1A40, 1));
        first.SetMeasurement(123);
        second.SetMeasurement(-90);
        rig.Settle();
        await rig.WriteI32Async(0x6803, 0, -40);
        rig.Settle();
        Assert.Equal(123u, rig.Od.ReadUnsigned(0x6004, 0));
        Assert.Equal(-40, rig.Od.ReadSigned(0x6804, 0));
        Assert.Equal(50, rig.Od.ReadSigned(0x6D09, 0));
    }

    [Fact]
    public void Description_must_match_the_encoder_and_its_parameter_types()
    {
        var configuration = new Cia406Configuration { EncoderType = Cia406EncoderType.AbsoluteLinear, Resolution = 1000 };
        string text = CanOpenFixtures.Text("cia406-encoder.eds");
        void Reject(string modified)
        {
            var eds = CanOpenDeviceDescription.ParseEds(modified);
            Assert.ThrowsAny<ArgumentException>(() => new Cia406Rig(configuration, eds));
        }
        Reject(text.Replace("0x00080196", "0x00020196"));
        Reject(text.Replace("DataType=0x0004", "DataType=0x0003"));
        Reject(text.Replace("DefaultValue=1000\n", "DefaultValue=0\n"));
        var carrier = CanOpenDeviceDescription.ParseEds(text.Replace("DataType=0x0004", "DataType=0x0007")
            .Replace("ParameterName=Offset\nObjectType=0x7\nDataType=0x0007", "ParameterName=Offset\nObjectType=0x7\nDataType=0x0004"));
        using var rig = new Cia406Rig(configuration, carrier);
        rig.Measure(-10);
        Assert.Equal(unchecked((uint)-10), rig.Od.ReadUnsigned(0x6004, 0));
    }

    [Fact]
    public async Task High_resolution_scaling_uses_exact_intermediate_values_and_rejects_reserved_bits()
    {
        using var rig = new Cia406Rig(new Cia406Configuration
        {
            EncoderType = Cia406EncoderType.MultiTurnHighResolution,
            Class = Cia406Class.C3,
            Resolution = 1 << 30,
            Revolutions = 1L << 32,
        });
        await rig.WriteU32Async(0x6001, 0, 1 << 29);
        await rig.WriteU16Async(0x6000, 0, 16);
        rig.Measure(24, high: (1L << 62) - 1);
        Assert.Equal((1L << 61) - 1, rig.Value(0x6008));
        Assert.Equal(24, rig.Value(0x6004));
        Assert.Throws<ArgumentException>(() => rig.Od.WriteRaw(0x600A, 0, new byte[8]));
        rig.Od.WriteRaw(0x600A, 0, CanOpenValueCodec.Encode(OdDataType.Unsigned64, unchecked((long)(1UL << 63))));
        Assert.Equal(1UL << 63, unchecked((ulong)rig.Value(0x600A)));
        Assert.Throws<ArgumentException>(() => rig.Od.WriteRaw(0x6009, 0, Enumerable.Repeat(byte.MaxValue, 8).ToArray()));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU16Async(0x6000, 0, 0x8000)));
        Assert.Equal(16, rig.Value(0x6500));
    }

    [Fact]
    public void C3_supplies_LSS_defaults_but_preserves_explicit_options()
    {
        var encoder = new Cia406Device(new Cia406Configuration { Class = Cia406Class.C3 });
        Assert.True(Cia406Device.AddTo(new CanOpenNodeOptions(), encoder).Lss?.Enabled);
        var lss = new LssSlaveOptions { Enabled = false };
        Assert.Same(lss, Cia406Device.AddTo(new CanOpenNodeOptions { Lss = lss }, encoder).Lss);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Safety_speed_is_signed_and_rejects_incomplete_observations(bool multi)
    {
        var mapping = Cia406Safety.SpeedMapping(sensor: multi ? (byte)3 : null);
        var configuration = ForeignSrdoConfiguration.Create(DeviceId, 2, 0x103, 0x104, mapping,
            TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(50), "speed channel");
        var data = new byte[] { 0xF0, 0xFF };
        var signals = mapping.Entries.Select((e, i) => new ForeignSrdoSignal(e.Index, e.Subindex,
            data.Skip(i).Take(e.ByteLength).ToArray())).ToArray();
        ForeignSrdoObservation Observe(ForeignSrdoSignal[] entries) => new("CAN", ForeignSrdoStatus.Valid,
            1, null, null, configuration, Guid.Empty, ForeignSrdoCaptureQuality.Unknown, true, entries);
        Assert.Equal(-16, Cia406Safety.Decode(Observe(signals), configuration));
        Assert.Null(Cia406Safety.Decode(Observe(Array.Empty<ForeignSrdoSignal>()), configuration));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406Safety.SpeedMapping(sensor: 255));
        Assert.Throws<ArgumentException>(() => Cia406Safety.PositionMapping(highResolution: true, sensor: 1));
    }

    [Fact]
    public void Last_channel_of_a_full_sensor_array_has_an_independent_cam_and_offset()
    {
        using var rig = new Cia406Rig(new Cia406Configuration
        {
            EncoderType = Cia406EncoderType.MultiSensor,
            Channels = 254,
            Cams = true,
        });
        rig.Measure(-1, 254);
        rig.Od.WriteRaw(0x6010, 254, new byte[4]);
        rig.Od.WriteUnsigned(0x6301, 254, 128);
        rig.Settle();
        Assert.Equal(0, rig.Value(0x6020, 254));
        Assert.Equal(1, rig.Value(0x650C, 254));
        Assert.Equal(128, rig.Value(0x6300, 254));
        Assert.Equal(0, rig.Value(0x6300, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Measure(0, 255));
    }

    [Fact]
    public void One_safety_snapshot_can_contain_distinct_channels_and_observer_deadlines()
    {
        var mapping = Cia406Safety.SpeedMapping();
        PeerSafetySrdoSnapshot Record(int number, uint id)
        {
            var parameter = new SrdoCommunicationParameter(SrdoDirection.Transmit, TimeSpan.FromMilliseconds(20),
                TimeSpan.FromMilliseconds(3), id, id + 1);
            return new PeerSafetySrdoSnapshot(number, parameter, mapping.Entries.ToArray(),
                mapping.InvertedEntries.ToArray(), 1, 1, SafetyComparison.Match, true);
        }
        var snapshot = new PeerSafetySnapshot(DeviceId, DateTimeOffset.MinValue, TimeSpan.Zero,
            Array.Empty<PeerSafetyEntry>(), Array.Empty<PeerSafetyEntry>(), new[] { Record(1, 0x101), Record(2, 0x103) },
            Array.Empty<PeerSafetyFinding>(), true, true, SafetyComparison.Match, PeerSafetySnapshotConsistency.Unconfirmed);
        ForeignSrdoConfiguration Config(int number, int validation, int cycle) =>
            ForeignSrdoConfiguration.FromSnapshot(snapshot, number, TimeSpan.FromMilliseconds(validation), TimeSpan.FromMilliseconds(cycle));

        var observed = Config(1, 4, 25);
        var signals = mapping.Entries.Select(e => new ForeignSrdoSignal(e.Index, e.Subindex, new byte[] { 1 })).ToArray();
        var sample = new ForeignSrdoObservation("CAN", ForeignSrdoStatus.Valid, 1, null, null, observed,
            Guid.Empty, ForeignSrdoCaptureQuality.Contiguous, true, signals);
        Assert.Equal(257, Cia406Safety.Decode(sample, Config(1, 4, 25)));
        Assert.Null(Cia406Safety.Decode(sample, Config(2, 4, 25)));
        Assert.Null(Cia406Safety.Decode(sample, Config(1, 3, 25)));
        Assert.Null(Cia406Safety.Decode(sample, Config(1, 4, 24)));
    }
}
