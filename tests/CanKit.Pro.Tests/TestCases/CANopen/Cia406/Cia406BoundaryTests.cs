using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia406;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia406;

[Trait("Requirement", "FR-CO-085")]
public sealed class Cia406BoundaryTests
{
    [Fact]
    public void Configuration_rejects_impossible_channels_ranges_and_widths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { EncoderType = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Class = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { LogicalDevice = 8 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Resolution = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Channels = 2 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Revolutions = 2 }.Validate());
        Assert.Throws<ArgumentException>(() => new Cia406Configuration { HighResolutionLinear = true }.Validate());
        Assert.Throws<ArgumentException>(() => new Cia406Configuration { EncoderType = Cia406EncoderType.MultiTurnHighResolution }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration
        {
            EncoderType = Cia406EncoderType.MultiTurnHighResolution,
            Class = Cia406Class.C3,
            Resolution = int.MaxValue,
            Revolutions = 1L << 39,
        }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Channels = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Channels = 255 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Resolution = uint.MaxValue }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Revolutions = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Revolutions = 1L << 32 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration
        {
            EncoderType = Cia406EncoderType.AbsoluteLinear,
            Revolutions = 2,
        }.Validate());
        Assert.Throws<ArgumentException>(() => new Cia406Configuration
        {
            EncoderType = Cia406EncoderType.MultiSensor,
            Class = Cia406Class.C3,
            HighResolutionLinear = true,
        }.Validate());
        var encoder = new Cia406Device(new Cia406Configuration());
        Assert.Throws<InvalidOperationException>(() => encoder.SetMeasurement(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.SetMeasurement(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.SetMeasurement(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.SetMeasurement(4096));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.SetMeasurement(0, highResolution: 0));
    }

    [Fact]
    public void Catalogue_keeps_array_bounds_signedness_and_mapping_rights_separate()
    {
        Assert.Equal(OdDataType.Integer32, Cia406Objects.Get(0x6004, linear: true).DataType);
        Assert.Equal(OdDataType.Unsigned32, Cia406Objects.Get(0x6004).DataType);
        Assert.Equal(OdDataType.Unsigned40, Cia406Objects.Get(0x6510).DataType);
        Assert.Equal(OdDataType.Unsigned32, Cia406Objects.Get(0x6502).DataType);
        Assert.Equal(OdDataType.Unsigned64, Cia406Objects.Get(0x600A).DataType);
        Assert.Equal(OdDataType.Integer64, Cia406Objects.Get(0x6357, 254).DataType);
        Assert.Equal(OdDataType.Unsigned16, Cia406Objects.Get(0x6367, 254).DataType);
        Assert.Equal(OdAccess.ReadOnly, Cia406Objects.Get(0x6030).Access);
        Assert.Equal(OdDataType.Integer16, Cia406Objects.Get(0x6030, 1).DataType);
        Assert.True(Cia406Objects.Get(0x6031, 4).PdoMappable);
        Assert.False(Cia406Objects.Get(0x6031, 1).PdoMappable);
        Assert.True(Cia406Objects.Get(0x6122, 8).SrdoMappable);
        Assert.False(Cia406Objects.Get(0x6122, 8).PdoMappable);
        Assert.Null(Cia406Objects.Find(0x6122, 9));
        Assert.Null(Cia406Objects.Find(0x6008, 1));
        Assert.Null(Cia406Objects.Find(0x6318, 1));
        Assert.Null(Cia406Objects.Find(0x6020, 255));
        Assert.Null(Cia406Objects.Find(0x6800));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406Objects.Get(0x6005, 5));
    }

    [Fact]
    public void Logical_devices_shift_profile_and_pdo_addresses_and_leave_unknown_signals_untyped()
    {
        var config = new Cia406Configuration { LogicalDevice = 2, EncoderType = Cia406EncoderType.AbsoluteLinear };
        Assert.Equal(new Cia406DefaultPdo(129, 0x7004, 0, 32, 254), config.DefaultPdos[0]);
        Assert.Equal(new Cia406DefaultPdo(130, 0x7004, 0, 32, 1), config.DefaultPdos[1]);
        using var rig = new Cia406Rig(new Cia406Configuration());
        var profile = new Cia406Profile();
        var peer = profile.CreatePeer(rig.Node, DeviceId, new CanOpenLogicalDevice(2, config.DeviceType));
        ForeignPdoSignal Signal(ushort index, byte id = DeviceId)
            => new(id, ForeignPdoKind.Tpdo, 129, 0x191, index, 0, new byte[] { 0xFF, 0x0F }, ForeignPdoMappingOrigin.LiveMapping, 12);
        var values = peer.Interpret(new[] { Signal(0x7004), Signal(0x6004) });
        Assert.Equal(-1, values[0].Value);
        Assert.Equal(4095, values[1].Value);
        Assert.Null(values[1].Definition);
        Assert.Throws<ArgumentException>(() => peer.Interpret(new[] { Signal(0x7004, 42) }));
        Assert.Throws<ArgumentException>(() => profile.CreatePeer(rig.Node, 1, new CanOpenLogicalDevice(0, new CanOpenDeviceType(410))));
        Assert.Throws<InvalidOperationException>(() => { _ = peer.WriteAsync(0x61FE, 0xA5); });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Safety_decode_requires_a_valid_pair_and_matching_separate_inverse_objects(bool high, bool multi)
    {
        var map = Cia406Safety.PositionMapping(1, high, multi ? (byte)2 : null);
        Assert.Equal(high ? 8 : 4, map.TotalBytes);
        Assert.Equal(map.Entries[0].Index + 1, map.InvertedEntries[0].Index);
        Assert.Equal(multi ? 0x6928 : high ? 0x6922 : 0x6920, map.Entries[0].Index);
        var config = ForeignSrdoConfiguration.Create(DeviceId, 1, 0x101, 0x102, map, TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(25), "encoder test");
        var signals = map.Entries.Select(e => new ForeignSrdoSignal(e.Index, e.Subindex,
            Enumerable.Repeat((byte)255, e.ByteLength).ToArray())).ToArray();
        ForeignSrdoObservation Observe(ForeignSrdoStatus status) => new("CAN", status, 1, null, null, config,
            Guid.Empty, ForeignSrdoCaptureQuality.Contiguous, true, signals);
        Assert.Equal(-1, Cia406Safety.Decode(Observe(ForeignSrdoStatus.Valid), config, linear: true));
        Assert.Null(Cia406Safety.Decode(Observe(ForeignSrdoStatus.Mismatch), config, linear: true));
        var other = ForeignSrdoConfiguration.Create(3, 1, 0x103, 0x104, map, TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(25), "another encoder");
        Assert.Null(Cia406Safety.Decode(Observe(ForeignSrdoStatus.Valid), other, linear: true));
        var replacement = ForeignSrdoConfiguration.Create(DeviceId, 1, 0x101, 0x102, map, TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(25), "new acquisition");
        Assert.Null(Cia406Safety.Decode(Observe(ForeignSrdoStatus.Valid), replacement, linear: true));
        if (!multi) Assert.Null(Cia406Safety.Decode(Observe(ForeignSrdoStatus.Valid), config));
    }

    [Fact]
    public async Task Scaling_and_preset_commands_replay_in_commit_order_even_in_one_actor_round()
    {
        using var rig = new Cia406Rig(new Cia406Configuration { Resolution = 100 });
        rig.Measure(20);
        await rig.WhileActorHeldAsync(() =>
        {
            rig.Od.WriteUnsigned(0x6001, 0, 50);
            rig.Od.WriteUnsigned(0x6000, 0, 4);
            rig.Od.WriteUnsigned(0x6003, 0, 23);
            rig.Od.WriteUnsigned(0x6000, 0, 0);
            return Task.CompletedTask;
        });
        rig.Settle();
        Assert.Equal(13, rig.Value(0x6509));
        Assert.Equal(33, rig.Value(0x6004));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU32Async(0x6002, 0, 0)));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU16Async(0x6000, 0, 8)));
        Assert.Equal(100, rig.Value(0x6002));
    }

    [Fact]
    public async Task Motion_source_multiplier_warning_and_recovery()
    {
        using var rig = new Cia406Rig(new Cia406Configuration { Class = Cia406Class.C3 });
        await rig.WriteU8Async(0x6031, 1, 2);
        await rig.WriteU16Async(0x6031, 2, 10);
        await rig.WriteU16Async(0x6031, 3, 3);
        await rig.WriteU16Async(0x6031, 4, 2);
        rig.Measure(1000);
        Assert.Equal(short.MaxValue, rig.Value(0x6030, 1));
        Assert.Equal(0x1C0, rig.Value(0x6505));
        rig.Measure(1001);
        Assert.Equal(150, rig.Value(0x6030, 1));
        Assert.Equal(0, rig.Value(0x6505));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU8Async(0x6031, 1, 3)));
    }

    [Fact]
    public void Safety_parameter_records_have_distinct_lengths_and_no_process_mapping()
    {
        var entries = new[]
        {
            OdDataType.Unsigned8, OdDataType.Unsigned16, OdDataType.Unsigned32, OdDataType.Unsigned64,
            OdDataType.Unsigned8, OdDataType.Unsigned16, OdDataType.Unsigned16, OdDataType.Unsigned16,
        };
        foreach (ushort index in new ushort[] { 0x6100, 0x6101 })
        {
            int length = index == 0x6100 ? 4 : 8;
            for (byte sub = 0; sub < length; sub++)
            {
                var field = Cia406Objects.Get(index, sub);
                Assert.Equal(entries[sub], field.DataType);
                Assert.Equal(sub == 0 ? OdAccess.ReadOnly : OdAccess.ReadWrite, field.Access);
                Assert.False(field.PdoMappable);
                Assert.False(field.SrdoMappable);
            }
            Assert.Null(Cia406Objects.Find(index, (byte)length));
        }
        Assert.Equal(OdDataType.Integer32, Cia406Objects.Get(0x6102, 254).DataType);
        Assert.Equal(OdDataType.Unsigned16, Cia406Objects.Get(0x61FF, 2).DataType);
        Assert.Null(Cia406Objects.Find(0x61FF, 3));
        var timer = Cia406Objects.Get(0x6200);
        Assert.Equal("DS406 cyclic timer", timer.Name);
        Assert.Equal(OdDataType.Unsigned16, timer.DataType);
        Assert.Equal(OdAccess.ReadOnly, Cia406Objects.Get(0x67FF).Access);
        Assert.Null(Cia406Objects.Find(0x6051, 5));
    }

    [Theory]
    [InlineData(0x6120, 4, OdDataType.Unsigned8)]
    [InlineData(0x6122, 8, OdDataType.Unsigned8)]
    [InlineData(0x6124, 2, OdDataType.Integer8)]
    [InlineData(0x6126, 254, OdDataType.Integer16)]
    [InlineData(0x6128, 254, OdDataType.Integer32)]
    [InlineData(0x612A, 254, OdDataType.Integer8)]
    [InlineData(0x612C, 254, OdDataType.Integer8)]
    public void Both_halves_of_each_safety_array_are_SRDO_only(int first, int last, OdDataType type)
    {
        for (ushort index = (ushort)first; index <= first + 1; index++)
        {
            var count = Cia406Objects.Get(index);
            Assert.Equal(OdDataType.Unsigned8, count.DataType);
            Assert.False(count.SrdoMappable);
            var field = Cia406Objects.Get(index, (byte)last);
            Assert.Equal(type, field.DataType);
            Assert.Equal(OdAccess.ReadOnly, field.Access);
            Assert.True(field.SrdoMappable);
            Assert.False(field.PdoMappable);
            Assert.Null(Cia406Objects.Find(index, (byte)(last + 1)));
        }
    }

    [Fact]
    public void Safety_rejects_noncanonical_mappings_and_mismatched_signal_metadata()
    {
        static ForeignSrdoConfiguration Config(SrdoMapping map) => ForeignSrdoConfiguration.Create(DeviceId, 1,
            0x101, 0x102, map, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(25), "encoder");
        static ForeignSrdoObservation Observe(ForeignSrdoConfiguration? config, params ForeignSrdoSignal[] signals)
            => new("CAN", ForeignSrdoStatus.Valid, 1, null, null, config, Guid.Empty, ForeignSrdoCaptureQuality.Contiguous, true, signals);

        var valid = Config(Cia406Safety.PositionMapping(sensor: 2));
        Assert.Throws<ArgumentNullException>(() => Cia406Safety.Decode(null!, valid));
        Assert.Throws<ArgumentNullException>(() => Cia406Safety.Decode(Observe(valid), null!));
        Assert.Null(Cia406Safety.Decode(Observe(null), valid));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406Safety.PositionMapping(sensor: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406Safety.PositionMapping(sensor: 255));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406Safety.SpeedMapping(sensor: 0));
        var empty = Config(new SrdoMapping());
        Assert.Null(Cia406Safety.Decode(Observe(empty), empty));

        void Reject(ushort index, byte sub, byte bits)
        {
            var other = Config(new SrdoMapping().Add(index, sub, bits));
            var signal = new ForeignSrdoSignal(index, sub, new byte[bits / 8]);
            Assert.Null(Cia406Safety.Decode(Observe(other, signal), other));
        }
        Reject(0x5000, 1, 8);
        Reject(0xA000, 1, 8);
        Reject(0x6128, 0, 32);
        Reject(0x6128, 255, 32);
        Reject(0x612A, 1, 8);
        Reject(0x6128, 2, 16);
        Reject(0x6128, 2, 32); // The inverted object must be 6129h.

        foreach (var signal in new[]
        {
            new ForeignSrdoSignal(0x6129, 2, new byte[4]),
            new ForeignSrdoSignal(0x6128, 1, new byte[4]),
            new ForeignSrdoSignal(0x6128, 2, new byte[3]),
        })
            Assert.Null(Cia406Safety.Decode(Observe(valid, signal), valid));
    }

    [Fact]
    public void Profile_checks_both_mapping_fields_and_exposes_the_selected_device()
    {
        using var rig = new Cia406Rig(new Cia406Configuration());
        var profile = new Cia406Profile();
        static CanOpenLogicalDevice Device(uint mapping) => new(0, new CanOpenDeviceType(0x00010196u | (mapping << 24)));
        Assert.Throws<ArgumentNullException>(() => profile.CreatePeer(null!, DeviceId, Device(0)));
        Assert.Throws<ArgumentNullException>(() => profile.CreatePeer(rig.Node, DeviceId, null!));
        Assert.Throws<ArgumentException>(() => profile.CreatePeer(rig.Node, DeviceId, Device(1)));
        Assert.Throws<ArgumentException>(() => profile.CreatePeer(rig.Node, DeviceId, Device(8)));
        foreach (uint bits in new uint[] { 0, 7, 0x30, 0x3F })
        {
            var device = Device(bits);
            var peer = profile.CreatePeer(rig.Node, DeviceId, device);
            Assert.Same(profile, peer.Profile);
            Assert.Equal("CiA 406", peer.Profile.Name);
            Assert.Same(device, peer.LogicalDevice);
            Assert.Equal(DeviceId, peer.PeerNodeId);
            Assert.Equal(bits >= 0x30, peer.SupportsSafety);
            Assert.Throws<ArgumentNullException>(() => peer.Interpret(null!));
        }
    }

    [Fact]
    public void Rotary_width_limits_apply_to_turn_count_and_total_travel_independently()
    {
        static void Validate(Cia406EncoderType type, uint counts, long turns) => new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = type,
            Resolution = counts,
            Revolutions = turns,
        }.Validate();

        Validate(Cia406EncoderType.MultiTurnAbsolute, 1u << 30, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => Validate(Cia406EncoderType.MultiTurnAbsolute, 1u << 30, 3));
        Validate(Cia406EncoderType.MultiTurnHighResolution, 1, (1L << 40) - 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => Validate(Cia406EncoderType.MultiTurnHighResolution, 1, 1L << 40));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { Class = (Cia406Class)4 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { EncoderType = (Cia406EncoderType)12 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406Configuration { LogicalDevice = -1 }.Validate());
    }

    [Fact]
    public void Remapped_rotary_signals_keep_unsigned_bits_and_do_not_claim_adjacent_profiles()
    {
        using var rig = new Cia406Rig(new Cia406Configuration());
        var logical = new CanOpenLogicalDevice(0, new CanOpenDeviceType(0x00010196));
        var peer = new Cia406Profile().CreatePeer(rig.Node, DeviceId, logical);
        static ForeignPdoSignal Signal(ushort index) => new(DeviceId, ForeignPdoKind.Tpdo, 1, Tpdo1,
            index, 0, new byte[] { 0xFF, 0xFF }, ForeignPdoMappingOrigin.LiveMapping, 16);
        var values = peer.Interpret(new[] { Signal(0x6004), Signal(0x6060), Signal(0x6804) });
        Assert.Equal("Position", values[0].Definition?.Name);
        Assert.Null(values[1].Definition);
        Assert.Null(values[2].Definition);
        Assert.All(values, value => Assert.Equal(65535, value.Value));
    }
}
