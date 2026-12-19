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
        var encoder = new Cia406Device(new Cia406Configuration());
        Assert.Throws<InvalidOperationException>(() => encoder.SetMeasurement(0));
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
        Assert.Null(Cia406Safety.Decode(Observe(ForeignSrdoStatus.Valid), other));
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
}
