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
    [Theory]
    [InlineData(0x42, true)]
    [InlineData(0x43, false)]
    [InlineData(0x4F, false)]
    public async Task TypedUploadDistinguishesUnspecifiedAndExplicitWidths(byte command, bool accepted)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        tool.OnSend = request =>
        {
            if (request.Payload.Span[0] == 0x40)
                tool.Receive(new CanKit.Pro.J1939.J1939Message(0x0600,
                    new byte[] { command, 0x10, 0x60, 0, 0xFE, 0xFF, 0xA5, 0x5A },
                    priority: 7, sourceAddress: 42, destinationAddress: 200));
            return Task.CompletedTask;
        };
        using var peer = new Cia410J1939Peer(tool, 42);
        if (accepted) Assert.Equal(-2, await peer.ReadAsync(Cia410Objects.SlopeLong16));
        else
        {
            var failure = await Assert.ThrowsAsync<SdoAbortException>(() => peer.ReadAsync(Cia410Objects.SlopeLong16));
            Assert.Equal((uint)(command == 0x43 ? SdoAbortCode.LengthTooHigh : SdoAbortCode.LengthTooLow), failure.AbortCode);
            Assert.Equal(SdoAbortOrigin.Local, failure.Origin);
            Assert.Equal(0x80, tool.Sent[1].Payload.Span[0]);
        }
    }

    [Fact]
    public void PartialRecoveryReportsRemainingErrorRegister()
    {
        using var node = new Cia510TestNode();
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939, Class = Cia410Class.C2 });
        device.Attach(node);
        device.SetSensorDefect(Cia410Axis.Longitudinal, true);
        device.SetSensorDefect(Cia410Axis.Lateral, true);
        device.SetSensorDefect(Cia410Axis.Longitudinal, false);
        Assert.Equal(3, node.Sent.Count);
        var partial = CanKit.Pro.CANopen.Cia510.Cia510Protocol.DecodeEmergency(node.Sent[2]);
        Assert.Equal(0, partial.ErrorCode);
        Assert.Equal(0x21, partial.ErrorRegister);
        device.SetSensorDefect(Cia410Axis.Longitudinal, false);
        Assert.Equal(3, node.Sent.Count);
        device.SetSensorDefect(Cia410Axis.Lateral, false);
        Assert.Equal(4, node.Sent.Count);
        Assert.Equal(0, CanKit.Pro.CANopen.Cia510.Cia510Protocol.DecodeEmergency(node.Sent[3]).ErrorRegister);
    }

}
