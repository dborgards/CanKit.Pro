using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Cia410;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Tests.TestCases.CANopen.Cia510;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410J1939ServicesTests
{
    [Fact]
    public async Task J1939ToolConfiguresPresetsAndReceivesEmergencyAndRecovery()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Address = 42, Other = tool }; tool.Other = ecu;
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939 }, vendorId: 123);
        device.Attach(ecu);
        using var peer = new Cia410J1939Peer(tool, 42);
        var emergencies = new List<EmcyMessage>(); peer.EmergencyReceived += (_, message) => emergencies.Add(message);
        device.SetMeasurement(Cia410Axis.Longitudinal, 12345);
        Assert.Equal(12.345, await peer.ReadDegreesAsync(Cia410Axis.Longitudinal), 3);
        Assert.Equal(new byte[] { 123, 0, 0, 0 }, await peer.ReadParameterAsync(0x1018, 1));
        await peer.SetOperatingParameterAsync(Cia410Axis.Longitudinal, Cia410OperatingParameter.Scaling);
        await peer.PresetAsync(Cia410Axis.Longitudinal, -10);
        Assert.Equal(-10, await peer.ReadAsync(Cia410Objects.SlopeLong16));
        var refusal = await Assert.ThrowsAsync<SdoAbortException>(() => peer.WriteAsync(Cia410Objects.Resolution, 2));
        Assert.Equal((uint)SdoAbortCode.ValueRangeExceeded, refusal.AbortCode);
        device.SetSensorDefect(Cia410Axis.Longitudinal, true);
        device.SetSensorDefect(Cia410Axis.Longitudinal, true);
        device.SetSensorDefect(Cia410Axis.Longitudinal, false);
        Assert.Equal(2, emergencies.Count);
        Assert.Equal(0xFF01, emergencies[0].ErrorCode);
        Assert.Equal(0x21, emergencies[0].ErrorRegister);
        Assert.Equal(42, emergencies[0].ProducerNodeId);
        Assert.Equal(0, emergencies[1].ErrorCode);
        Assert.Equal(0, emergencies[1].ErrorRegister);
    }
}
