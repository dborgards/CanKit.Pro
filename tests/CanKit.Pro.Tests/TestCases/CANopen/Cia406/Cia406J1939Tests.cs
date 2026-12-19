using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia406;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using CanKit.Pro.Tests.TestCases.CANopen.Cia510;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia406;

[Trait("Requirement", "FR-CO-085")]
public sealed class Cia406J1939Tests
{
    private static Cia406Configuration Linear => new()
    {
        EncoderType = Cia406EncoderType.AbsoluteLinear,
        Class = Cia406Class.C3,
        HighResolutionLinear = true,
    };

    [Fact]
    public void All_five_groups_use_the_fixed_406J_wire_layout()
    {
        using var device = new Cia406J1939Device(Linear);
        device.SetMeasurement(-2, 0x0102_0304_0506_0708);
        var messages = device.CreateMessages();
        Assert.Equal(new uint[] { 0xFC5F, 0xFC60, 0xFC61, 0xFC62, 0xFC63 }, messages.Select(m => m.Pgn));
        Assert.All(messages, m => Assert.Equal(3, m.Priority));
        Assert.Equal(new byte[] { 254, 255, 255, 255, 255, 255, 255, 255 }, messages[0].Payload.ToArray());
        Assert.Equal(new byte[] { 8, 7, 6, 5, 4, 3, 2, 1 }, messages[1].Payload.ToArray());
        Assert.Equal(new byte[] { 236, 255, 255, 255, 255, 255, 255, 255 }, messages[2].Payload.ToArray());
        Assert.Equal(new byte[] { 56, 255, 255, 255, 255, 255, 255, 255 }, messages[3].Payload.ToArray());
        Assert.Equal(new byte[] { 254, 255, 255, 255, 236, 255, 56, 255 }, messages[4].Payload.ToArray());
        foreach (var message in messages)
        {
            var value = Cia406J1939.Decode(message, linear: true);
            Assert.Equal(message, Cia406J1939.Encode(value, linear: true));
        }
        Assert.Equal(new Cia406J1939Value(Cia406Pgn.PositionSpeedAcceleration, -2, -20, -200),
            Cia406J1939.Decode(messages[4], true));
        Assert.Throws<InvalidDataException>(() => Cia406J1939.Decode(messages[0]));
        Assert.Throws<ArgumentException>(() => Cia406J1939.Decode(new J1939Message(0xFC5F, new byte[7])));
        Assert.Throws<ArgumentException>(() => Cia406J1939.Decode(new J1939Message(0xFC64, new byte[8])));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new(Cia406Pgn.Position, -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new(Cia406Pgn.PositionSpeedAcceleration, 1, 2)));
    }

    [Fact]
    public async Task Cam_services_transfer_segmented_presets_and_signal_fault_and_recovery()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var sensor = new Cia510TestNode { Address = 42, Other = tool };
        tool.Other = sensor;
        using var device = new Cia406J1939Device(Linear, serialNumber: 123);
        device.Attach(sensor);
        using var peer = new Cia406J1939Peer(tool, 42, Linear.EncoderType);
        var errors = new List<EmcyMessage>();
        peer.EmergencyReceived += (_, error) => errors.Add(error);
        Assert.Equal(new byte[] { 123, 0, 0, 0 }, await peer.ReadParameterAsync(0x1018, 4));
        Assert.Equal(123, await peer.ReadAsync(0x650B));
        device.SetMeasurement(20, 1L << 45);
        Assert.Equal(1L << 45, await peer.ReadPositionAsync(highResolution: true));
        await peer.PresetAsync(-123456789012, highResolution: true);
        device.SetMeasurement(21, (1L << 45) + 10);
        Assert.Equal(-123456789002, await peer.ReadPositionAsync(highResolution: true));
        Assert.Equal(21, await peer.ReadPositionAsync());
        await peer.PresetAsync(-30);
        Assert.Equal(-30, await peer.ReadPositionAsync());
        var invalid = await Assert.ThrowsAsync<SdoAbortException>(() => peer.WriteAsync(0x6005, 0, 1));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, invalid.AbortCode);
        Assert.Equal(4096, await peer.ReadAsync(0x6005, 1));
        device.SetSensorDefect(true);
        device.SetSensorDefect(true);
        Assert.Equal(1, await peer.ReadAsync(0x6503));
        device.SetSensorDefect(false);
        Assert.Equal(new ushort[] { 0x5060, 0 }, errors.Select(e => e.ErrorCode));
        Assert.Equal(new byte[] { 0x21, 0 }, errors.Select(e => e.ErrorRegister));
    }

    [Fact]
    public async Task Periodic_sender_samples_immediately_and_observer_filters_source_and_payload()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var sensor = new Cia510TestNode { Address = 42, Other = tool };
        using var device = new Cia406J1939Device(new Cia406Configuration());
        using var peer = new Cia406J1939Peer(tool, 42, Cia406EncoderType.SingleTurnAbsolute);
        var values = new List<Cia406J1939Value>();
        peer.ValueReceived += (_, value) => values.Add(value);
        tool.Receive(new J1939Message(0xFC5F, new byte[8], sourceAddress: 41));
        tool.Receive(new J1939Message(0xFC5F, new byte[7], sourceAddress: 42));
        tool.Receive(new J1939Message(0xFC5F, new byte[] { 0, 0, 0, 128, 0, 0, 0, 0 }, sourceAddress: 42));
        tool.Receive(new J1939Message(0xFC64, new byte[8], sourceAddress: 42));
        Assert.Empty(values);
        device.SetMeasurement(200);
        using var cancellation = new CancellationTokenSource();
        var running = device.StartAsync(sensor, TimeSpan.FromMinutes(1), cancellation.Token);
        Assert.Equal(200, Assert.Single(values).Position);
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StartAsync(sensor, TimeSpan.FromSeconds(1)));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        peer.Dispose();
        device.SetMeasurement(300);
        var second = device.StartAsync(sensor, TimeSpan.FromMinutes(1));
        device.Dispose();
        await second;
        Assert.Single(values);
        Assert.Equal(300, Cia406J1939.Decode(sensor.Sent.Last()).Position);
        Assert.Throws<ObjectDisposedException>(() => device.CreateMessages());
    }

    [Fact]
    public void Dictionary_rejects_bad_transfers_before_modifying_parameters()
    {
        using var device = new Cia406J1939Device(new Cia406Configuration());
        ICia510DataDictionary service = device;
        Assert.Equal((uint)SdoAbortCode.AttemptWriteReadOnly,
            Assert.Throws<SdoAbortException>(() => service.Download(0x6004, 0, new byte[4], true)).AbortCode);
        Assert.Equal((uint)SdoAbortCode.LengthTooHigh,
            Assert.Throws<SdoAbortException>(() => service.Download(0x6000, 0, new byte[4], true)).AbortCode);
        Assert.Equal((uint)SdoAbortCode.LengthTooLow,
            Assert.Throws<SdoAbortException>(() => service.Download(0x6000, 0, new byte[1], false)).AbortCode);
        service.Download(0x6000, 0, new byte[] { 1, 0, 77, 99 }, false);
        Assert.Equal(new byte[] { 1, 0 }, device.ReadParameter(0x6500));
        Assert.Throws<ArgumentException>(() => new Cia406J1939Device(new Cia406Configuration { LogicalDevice = 1 }));
        Assert.Throws<ArgumentException>(() => new Cia406J1939Device(new Cia406Configuration { EncoderType = Cia406EncoderType.MultiSensor }));
    }

    [Fact]
    public async Task Sender_does_not_swallow_a_transport_failure_during_shutdown()
    {
        using var node = new Cia510TestNode();
        using var device = new Cia406J1939Device(Linear);
        var failure = new ObjectDisposedException("transport");
        node.SendHandler = (_, _) =>
        {
            device.Dispose();
            return Task.FromException(failure);
        };

        var error = await Assert.ThrowsAsync<ObjectDisposedException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1)));
        Assert.Same(failure, error);
        Assert.Single(node.Sent);
    }

    [Fact]
    public async Task Invalid_period_and_cancelled_start_do_not_leave_a_sender_running()
    {
        using var node = new Cia510TestNode();
        using var other = new Cia510TestNode();
        using var device = new Cia406J1939Device(Linear);
        Assert.Throws<ArgumentNullException>(() => device.Attach(null!));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.StartAsync(other, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.StartAsync(other, TimeSpan.FromDays(30)));
        var period = TimeSpan.FromSeconds(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.StartAsync(node, period, new CancellationToken(true)));
        Assert.Throws<InvalidOperationException>(() => device.Attach(other));
        Assert.Empty(node.Sent);

        node.SendHandler = (_, _) =>
        {
            device.Dispose();
            return Task.CompletedTask;
        };
        await device.StartAsync(node, period);
        Assert.Equal((uint)Cia406Pgn.Position, Assert.Single(node.Sent).Pgn);
        Assert.Throws<ObjectDisposedException>(() => device.Attach(node));
    }

    [Fact]
    public void Cem_failures_reach_the_device_observer_and_other_sources_are_ignored()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var node = new Cia510TestNode { Other = tool, Address = 41 };
        using var device = new Cia406J1939Device(new Cia406Configuration());
        using var peer = new Cia406J1939Peer(tool, 42, Cia406EncoderType.SingleTurnAbsolute);
        var emergencies = new List<EmcyMessage>();
        var errors = new List<Exception>();
        peer.EmergencyReceived += (_, error) => emergencies.Add(error);
        device.BackgroundExceptionOccurred += (_, error) => errors.Add(error);
        device.Attach(node);
        device.SetSensorDefect(true);
        Assert.Empty(emergencies);
        node.Address = 42;
        var failure = new InvalidOperationException("send failed");
        node.SendHandler = (_, _) => Task.FromException(failure);
        device.SetSensorDefect(false);
        Assert.Equal(0, Assert.Single(emergencies).ErrorCode);
        Assert.Same(failure, Assert.Single(errors));
    }

    [Fact]
    public void Rotary_wire_values_reserve_the_sign_bit_in_both_position_widths()
    {
        var wide = new Cia406J1939Value(Cia406Pgn.HighResolutionPosition, long.MaxValue);
        Assert.Equal(wide, Cia406J1939.Decode(Cia406J1939.Encode(wide)));
        Assert.Throws<InvalidDataException>(() => Cia406J1939.Decode(Cia406J1939.Encode(wide with { Position = -1 }, true)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(wide with { Position = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new(Cia406Pgn.Position, 1L << 31)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new(Cia406Pgn.Position, 1L << 31), true));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new(Cia406Pgn.Speed)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new(Cia406Pgn.Acceleration)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(new((Cia406Pgn)0xFC64)));
    }

    [Fact]
    public void Invalid_peers_and_writes_are_rejected_before_any_transfer()
    {
        using var node = new Cia510TestNode();
        const Cia406EncoderType type = Cia406EncoderType.SingleTurnAbsolute;
        Assert.Throws<ArgumentNullException>(() => new Cia406J1939Device(null!));
        Assert.Throws<ArgumentNullException>(() => new Cia406J1939Peer(null!, 42, type));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406J1939Peer(node, 254, type));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406J1939Peer(node, 42, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia406J1939Peer(node, 42, (Cia406EncoderType)12));
        using var peer = new Cia406J1939Peer(node, 42, type);
        Assert.Equal(42, peer.SourceAddress);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = peer.PresetAsync(-1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = peer.PresetAsync(1L << 31); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = peer.WriteAsync(0x6000, 65536); });
        Assert.Throws<InvalidOperationException>(() => { _ = peer.WriteAsync(0x6101, 1, 5); });
        Assert.Throws<InvalidOperationException>(() => { _ = peer.WriteAsync(0x61FF, 1, 1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = peer.ReadPositionAsync(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = peer.PresetAsync(0, 255); });
        Assert.Empty(node.Sent);
    }

    [Fact]
    public async Task Cam_parameter_access_selects_the_requested_sensor_subindex()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var node = new Cia510TestNode { Address = 42, Other = tool };
        tool.Other = node;
        var dictionary = new ObjectDictionary();
        dictionary.AddI32(0x6020, 1, 21, OdAccess.ReadOnly);
        dictionary.AddI32(0x6020, 254, -37, OdAccess.ReadOnly);
        dictionary.AddI32(0x6010, 254, 0);
        using var server = new Cia510Server(node, dictionary);
        using var peer = new Cia406J1939Peer(tool, 42, Cia406EncoderType.MultiSensor);
        Assert.Equal(21, await peer.ReadPositionAsync());
        Assert.Equal(-37, await peer.ReadPositionAsync(254));
        await peer.PresetAsync(-81, 254);
        Assert.Equal(-81, dictionary.ReadSigned(0x6010, 254));
        Assert.Throws<ArgumentException>(() => { _ = peer.ReadPositionAsync(1, highResolution: true); });
    }

    [Fact]
    public void Parameter_preflight_and_fault_register_work_before_a_node_is_attached()
    {
        using var device = new Cia406J1939Device(Linear);
        ICia510DownloadValidator validator = device;
        validator.ValidateDownload(0x6009, 0, 8);
        var error = Assert.Throws<SdoAbortException>(() => validator.ValidateDownload(0x6009, 0, 4));
        Assert.Equal((uint)SdoAbortCode.LengthTooLow, error.AbortCode);
        device.SetSensorDefect(true);
        Assert.Equal(new byte[] { 0x21 }, device.ReadParameter(0x1001));
        device.SetSensorDefect(false);
        Assert.Equal(new byte[] { 0 }, device.ReadParameter(0x1001));
        device.Dispose();
        Assert.Throws<ObjectDisposedException>(() => validator.ValidateDownload(0x6009, 0, 8));
    }

    [Fact]
    public void Missing_observers_do_not_interrupt_incoming_values_or_fault_recovery()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var node = new Cia510TestNode { Other = tool };
        using var device = new Cia406J1939Device(new Cia406Configuration());
        using var peer = new Cia406J1939Peer(tool, 42, Cia406EncoderType.SingleTurnAbsolute);
        device.Attach(node);
        tool.Receive(new J1939Message(0xFC5E, new byte[8], sourceAddress: 42));
        tool.Receive(new J1939Message(0xFC5F, new byte[8], sourceAddress: 42));
        node.SendHandler = (_, _) => Task.FromException(new InvalidOperationException("offline"));
        device.SetSensorDefect(true);
        node.SendHandler = null;
        var errors = new List<EmcyMessage>();
        peer.EmergencyReceived += (_, error) => errors.Add(error);
        device.SetSensorDefect(false);
        Assert.Equal(0, Assert.Single(errors).ErrorRegister);
    }

    [Fact]
    public async Task Caller_cancellation_is_preserved_when_disposal_occurs_in_the_same_send()
    {
        using var node = new Cia510TestNode();
        using var device = new Cia406J1939Device(Linear);
        using var caller = new CancellationTokenSource();
        node.SendHandler = (_, token) =>
        {
            caller.Cancel();
            device.Dispose();
            return Task.FromCanceled(token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1), caller.Token));
        Assert.Single(node.Sent);
    }

    [Fact]
    public void Combined_rotary_group_preserves_both_signed_motion_extremes()
    {
        var value = new Cia406J1939Value(Cia406Pgn.PositionSpeedAcceleration, int.MaxValue, short.MinValue, short.MaxValue);
        Assert.Equal(value, Cia406J1939.Decode(Cia406J1939.Encode(value)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(value with { Speed = null }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(value with { Position = null }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Cia406J1939.Encode(value with { Group = 0 }));
        Assert.Throws<ArgumentException>(() => Cia406J1939.Decode(new J1939Message(0xFC5E, new byte[8])));
    }

    [Fact]
    public async Task Periodic_sender_takes_a_fresh_snapshot_after_an_asynchronous_send()
    {
        using var node = new Cia510TestNode();
        using var device = new Cia406J1939Device(new Cia406Configuration());
        var firstSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        node.SendHandler = (_, _) =>
        {
            if (node.Sent.Count == 1) return firstSend.Task;
            device.Dispose();
            return Task.CompletedTask;
        };

        device.SetMeasurement(17);
        var running = device.StartAsync(node, TimeSpan.FromMilliseconds(10), guard.Token);
        device.SetMeasurement(31);
        firstSend.SetResult(true);
        await running;
        Assert.Equal(new long?[] { 17, 31 }, node.Sent.Select(message => Cia406J1939.Decode(message).Position));
    }

    [Fact]
    public async Task High_resolution_span_round_trips_all_unsigned_bits_and_centres_linear_travel()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var sensor = new Cia510TestNode { Address = 42, Other = tool };
        tool.Other = sensor;
        using var device = new Cia406J1939Device(Linear);
        device.Attach(sensor);
        using var peer = new Cia406J1939Peer(tool, 42, Linear.EncoderType);
        foreach (ulong span in new[] { (ulong)long.MaxValue, 1UL << 63, ulong.MaxValue })
        {
            await peer.WriteAsync(0x600A, unchecked((long)span));
            Assert.Equal(span, unchecked((ulong)await peer.ReadAsync(0x600A)));
        }
        await peer.SetOperatingParametersAsync(Cia406OperatingParameters.HighResolutionScaling);
        device.SetMeasurement(1, long.MaxValue);
        Assert.Equal(long.MaxValue, await peer.ReadPositionAsync(highResolution: true));
        device.SetMeasurement(2, long.MinValue);
        Assert.Equal(1, await peer.ReadAsync(0x6503));
        Assert.Equal(long.MaxValue, await peer.ReadPositionAsync(highResolution: true));
        device.SetMeasurement(3, -long.MaxValue);
        Assert.Equal(0, await peer.ReadAsync(0x6503));
        Assert.Equal(-long.MaxValue, await peer.ReadPositionAsync(highResolution: true));
    }
}
