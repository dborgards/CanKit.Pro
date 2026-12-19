using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia406;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia406;

internal sealed class Cia406Rig : CanOpenProfileRig
{
    internal Cia406Rig(Cia406Configuration config, CanOpenDeviceDescription? description = null)
        : this(description == null ? new Cia406Device(config) : Cia406Device.FromDescription(config), description) { }

    private Cia406Rig(Cia406Device encoder, CanOpenDeviceDescription? description)
        : base("cia406", Cia406Device.AddTo(WritablePdoRecords, encoder), description)
    {
        Encoder = encoder;
        Settle();
    }

    internal Cia406Device Encoder { get; }
    internal long Value(ushort index, byte sub = 0)
    {
        Assert.True(Od.TryGet(index, sub, out var entry));
        return CanOpenValueCodec.Decode(entry.DataType, Od.ReadRaw(index, sub));
    }

    internal void Measure(int raw, byte channel = 1, long? high = null)
    {
        Encoder.SetMeasurement(raw, channel, high);
        Settle();
    }
}

public sealed class Cia406DeviceTests
{
    [Fact]
    public async Task Single_turn_encoder_transmits_changes_and_sync_separately()
    {
        using var rig = new Cia406Rig(new Cia406Configuration { Class = Cia406Class.C1 });
        Assert.Equal(0x00010196, rig.Value(0x1000));
        Assert.False(rig.Od.ContainsIndex(0x6003));
        Assert.Equal(0x60040020, rig.Value(0x1A00, 1));
        Assert.Equal(0x60040020, rig.Value(0x1A01, 1));
        Assert.Equal(254, rig.Value(0x1800, 2));
        Assert.Equal(1, rig.Value(0x1801, 2));
        Assert.Equal(1, rig.Value(0x1029, 1));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU16Async(0x6000, 0, 4)));
        await rig.StartAsync();
        await rig.DrainAsync();
        int baseline = rig.Count(Tpdo1);
        rig.Measure(0xABC);
        rig.Measure(0xABC);
        await rig.DrainAsync();
        Assert.Equal(baseline + 1, rig.Count(Tpdo1));
        Assert.Equal(new byte[] { 0xBC, 10, 0, 0 }, rig.Payloads(Tpdo1).Last());
        Assert.Equal(0, rig.Count(Tpdo2));
        rig.Transmit(0x80, Array.Empty<byte>());
        await rig.WaitForCountAsync(Tpdo2, 1);
        Assert.Equal(rig.Payloads(Tpdo1).Last(), rig.Payloads(Tpdo2).Last());
        await rig.WriteU16Async(0x6000, 0, 1);
        rig.Settle();
        Assert.Equal(4096 - 0xABC, rig.Value(0x6004));
        Assert.Equal(1, rig.Value(0x6500));
    }

    [Fact]
    public async Task Rotary_scaling_preset_and_stored_offset_survive_resets()
    {
        using var rig = new Cia406Rig(new Cia406Configuration { Resolution = 1000 });
        rig.Measure(750);
        await rig.WriteU32Async(0x6001, 0, 360);
        await rig.WriteU32Async(0x6002, 0, 360);
        await rig.WriteU16Async(0x6000, 0, 4);
        rig.Settle();
        Assert.Equal(270, rig.Value(0x6004));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU32Async(0x6003, 0, 360)));
        await rig.WriteU32Async(0x6003, 0, 10);
        rig.Settle();
        Assert.Equal(-260, rig.Value(0x6509));
        Assert.Equal(10, rig.Value(0x6004));
        await rig.SaveAsync();
        rig.Measure(700);
        Assert.Equal(352, rig.Value(0x6004));
        await rig.WriteU32Async(0x6003, 0, 0);
        rig.Settle();
        await rig.ResetAsync(NmtCommand.ResetCommunication);
        Assert.Equal(0, rig.Value(0x6004));
        await rig.ResetAsync(NmtCommand.ResetNode);
        Assert.Equal(352, rig.Value(0x6004));
        Assert.Equal(700, rig.Value(0x600C));
    }

    [Fact]
    public async Task High_resolution_has_a_separate_preset_and_an_eight_byte_synchronous_PDO()
    {
        using var rig = new Cia406Rig(new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.MultiTurnHighResolution,
            Resolution = 65536,
            Revolutions = 1L << 32,
        });
        Assert.Equal(0x000B0196, rig.Value(0x1000));
        Assert.Equal(11, rig.Value(0x650E));
        Assert.Equal(4, rig.Value(0x1018));
        Assert.Equal(0, rig.Value(0x6502));
        Assert.Equal(1L << 32, rig.Value(0x6510));
        Assert.Equal(0x60080040, rig.Value(0x1A02, 1));
        await rig.StartAsync();
        rig.Measure(45, high: 0x1234_5678_9ABC);
        rig.Transmit(0x80, Array.Empty<byte>());
        await rig.WaitForCountAsync(0x380 + DeviceId, 1);
        Assert.Equal(new byte[] { 0xBC, 0x9A, 0x78, 0x56, 0x34, 0x12, 0, 0 }, rig.Payloads(0x380 + DeviceId).Last());
        rig.Od.WriteRaw(0x6009, 0, new byte[8]);
        rig.Settle();
        rig.Measure(47, high: 0x1234_5678_9ABF);
        Assert.Equal(3, rig.Value(0x6008));
        Assert.Equal(-0x1234_5678_9ABC, rig.Value(0x650F, 1));
        Assert.Equal(47, rig.Value(0x6004));
    }

    [Fact]
    public async Task Linear_eds_discovery_SDO_gate_and_live_PDO_keep_signed_values()
    {
        var eds = CanOpenFixtures.ValidatedEds("cia406-encoder.eds");
        using var rig = new Cia406Rig(new Cia406Configuration { EncoderType = Cia406EncoderType.AbsoluteLinear, Resolution = 1000 }, eds);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), ownsService: true, new ManualTimeSource());
        var devices = await CanOpenLogicalDevices.ReadAsync(tool, DeviceId).WithTimeoutAsync(TimeSpan.FromSeconds(5));
        var catalog = new CanOpenProfileCatalog(new Cia406Profile());
        var peer = Assert.IsType<Cia406Peer>(Assert.Single(catalog.CreatePeers(tool, DeviceId, devices)));
        Assert.True(peer.IsLinear);
        Assert.False(peer.SupportsSafety);
        await Assert.ThrowsAsync<PeerSdoAccessException>(() => peer.ReadPositionAsync());
        tool.BindPeerDeviceDescription(DeviceId, eds);
        await rig.StartAsync();
        rig.Measure(-21);
        Assert.Equal(-21, await peer.ReadPositionAsync());
        await peer.WriteAsync(0x6005, 500, 1);
        await peer.SetOperatingParametersAsync(Cia406OperatingParameters.Scaling | Cia406OperatingParameters.Backward);
        rig.Settle();
        Assert.Equal(42, await peer.ReadPositionAsync());
        await peer.PresetAsync(-120);
        rig.Settle();
        Assert.Equal(-162, await peer.ReadAsync(0x6509));
        await rig.DrainAsync();
        var result = await peer.ObserveAsync(Tpdo1, rig.Payloads(Tpdo1).Last(), eds);
        Assert.True(result.Result.Decoded);
        var signal = Assert.Single(result.Values);
        Assert.Equal(0x6004, signal.Index);
        Assert.Equal(-120, signal.Value);
        Assert.Throws<InvalidOperationException>(() => { _ = peer.WriteAsync(0x6004, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = peer.ReadPositionAsync(2); });
    }

    [Fact]
    public async Task Multi_sensor_offsets_and_motion_are_independent()
    {
        using var rig = new Cia406Rig(new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.MultiSensor,
            Channels = 2,
        });
        Assert.Equal(0x60200120, rig.Value(0x1A00, 1));
        Assert.Equal(2, rig.Value(0x6020));
        rig.Measure(10);
        rig.Measure(-8, 2);
        Assert.Equal(-80, rig.Value(0x6030, 2));
        await rig.WriteI32Async(0x6010, 2, 40);
        rig.Settle();
        rig.Measure(-5, 2);
        Assert.Equal(48, rig.Value(0x650C, 2));
        Assert.Equal(43, rig.Value(0x6020, 2));
        Assert.Equal(10, rig.Value(0x6020, 1));
        Assert.Equal(30, rig.Value(0x6030, 2));
        Assert.Equal(300, rig.Value(0x6040, 2));
        Assert.Equal(3000, rig.Value(0x6050, 2));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, AbortCode(await rig.DownloadU16Async(0x6031, 4, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Measure(0, 3));
    }

    [Fact]
    public async Task Cam_hysteresis_polarity_and_channel_enable_control_the_output()
    {
        using var rig = new Cia406Rig(new Cia406Configuration { Cams = true });
        await rig.WriteI32Async(0x6310, 1, 10);
        await rig.WriteI32Async(0x6320, 1, 20);
        await rig.WriteU16Async(0x6330, 1, 2);
        await rig.WriteU8Async(0x6301, 1, 1);
        rig.Measure(11);
        Assert.Equal(1, rig.Value(0x6300, 1));
        rig.Measure(22);
        Assert.Equal(1, rig.Value(0x6300, 1));
        rig.Measure(23);
        Assert.Equal(0, rig.Value(0x6300, 1));
        await rig.WriteU8Async(0x6302, 1, 1);
        rig.Settle();
        Assert.Equal(1, rig.Value(0x6300, 1));
        await rig.WriteU8Async(0x6301, 1, 0);
        rig.Settle();
        Assert.Equal(0, rig.Value(0x6300, 1));
    }

    [Fact]
    public async Task Linear_overflow_holds_position_and_sets_profile_error_until_recovery()
    {
        using var rig = new Cia406Rig(new Cia406Configuration { EncoderType = Cia406EncoderType.AbsoluteLinear });
        await rig.WriteU16Async(0x6000, 0, 8);
        await rig.StartAsync();
        rig.Measure(123);
        rig.Measure(int.MinValue);
        await rig.DrainEmcyAsync();
        Assert.Equal(-123, rig.Value(0x6004));
        Assert.Equal(1, rig.Value(0x6503));
        Assert.Equal(0x21, rig.Value(0x1001));
        Assert.Equal(new byte[] { 0x60, 0x50, 0x21 }, rig.Payloads(Emcy).Last().Take(3).ToArray());
        await rig.WaitForStateAsync(NmtState.PreOperational);
        rig.Measure(1);
        Assert.Equal(0, rig.Value(0x6503));
        Assert.Equal(0, rig.Value(0x1001));
        rig.Encoder.SetSensorDefect(true, commissioning: true);
        await rig.WriteU16Async(0x6000, 0, 2);
        rig.Settle();
        Assert.Equal(2, rig.Value(0x6503));
    }
}
