using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Cia406;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using CanKit.Pro.Tests.TestCases.CANopen.Cia510;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia406;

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
}
