using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.Addressing;
using CanKit.Pro.J1939;
using CanKit.Pro.J1939.Diagnostics;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

/// <summary>FR-J1939-073 across the node's direct, BAM and connection-mode receive paths.</summary>
public class J1939DiagnosticsIntegrationTests : IClassFixture<VirtualAdapterFixture>
{
    [Fact]
    public async Task MonitorAttributesActiveAndPreviouslyActiveFaultsToTheirSenders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var session = VirtualAdapterFixture.NewSession("dm");
        using var monitorBus = VirtualAdapterFixture.Open(session, 0);
        using var engineBus = VirtualAdapterFixture.Open(session, 1);
        using var brakeBus = VirtualAdapterFixture.Open(session, 2);
        using var monitor = J1939Node.Open(monitorBus, new J1939NodeOptions(J1939Name.Decompose(1)));
        using var engine = J1939Node.Open(engineBus, new J1939NodeOptions(J1939Name.Decompose(2)));
        using var brakes = J1939Node.Open(brakeBus, new J1939NodeOptions(J1939Name.Decompose(3)));
        await Task.WhenAll(monitor.ClaimAddressAsync(0xF9, ct), engine.ClaimAddressAsync(0, ct),
            brakes.ClaimAddressAsync(0x0B, ct));

        var reports = Channel.CreateUnbounded<J1939DiagnosticReport>();
        monitor.MessageReceived += (_, message) =>
        {
            if (J1939Diagnostics.TryDecode(message, out var report))
                reports.Writer.TryWrite(report);
        };

        // Same PGN, different ECUs and transports. Do not rely on delivery order.
        byte[] direct = { 0x40, 0xFF, 0xBE, 0, 3, 5, 0xFF, 0xFF };
        byte[] bam = { 0x10, 0xFF, 0x8E, 1, 7, 1, 0x8F, 1, 7, 2 };
        await Task.WhenAll(engine.SendAsync(new J1939Message(0xFECA, direct), ct),
            brakes.SendAsync(new J1939Message(0xFECA, bam), ct));

        var first = await reports.Reader.ReadAsync(ct);
        var second = await reports.Reader.ReadAsync(ct);
        var active = new[] { first, second };
        active.Should().OnlyContain(r => r.MessageType == J1939DiagnosticMessageType.Dm1);
        var fromEngine = Assert.Single(active, r => r.SourceAddress == 0);
        Assert.Single(fromEngine.TroubleCodes).Spn.Should().Be(190u);
        var fromBrakes = Assert.Single(active, r => r.SourceAddress == 0x0B);
        fromBrakes.TroubleCodes.Should().HaveCount(2);
        fromBrakes.TroubleCodes[0].Spn.Should().Be(398u);
        fromBrakes.TroubleCodes[1].Spn.Should().Be(399u);

        // A directed request goes to the engine. Return DM2 over RTS/CTS to the monitor.
        var request = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.MessageReceived += (_, message) =>
        {
            if (message.Pgn == 0xEA00) request.TrySetResult(message);
        };
        var response = monitor.RequestAsync(0xFECB, destinationAddress: 0, TimeSpan.FromSeconds(3), ct);
        var received = await request.Task.WaitAsync(ct);
        received.Payload.ToArray().Should().Equal(0xCB, 0xFE, 0);
        received.DestinationAddress.Should().Be(0);
        byte[] history = { 0, 0xFF, 0x64, 0, 1, 2, 0x6E, 0, 0, 3 };
        await engine.SendAsync(new J1939Message(0xFECB, history, destinationAddress: received.SourceAddress), ct);

        var reply = await response;
        reply.Kind.Should().Be(J1939ResponseKind.Data);
        reply.SourceAddress.Should().Be(0);
        reply.Message.DestinationAddress.Should().Be(0xF9);
        reply.Message.Payload.ToArray().Should().Equal(history);

        var previous = await reports.Reader.ReadAsync(ct);
        previous.SourceAddress.Should().Be(0);
        previous.MessageType.Should().Be(J1939DiagnosticMessageType.Dm2);
        previous.RawPayload.ToArray().Should().Equal(history);
        previous.TroubleCodes[0].Spn.Should().Be(100u);
        previous.TroubleCodes[1].Spn.Should().Be(110u);

        // A broadcast BAM from the requested ECU also answers a directed request.
        request = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        response = monitor.RequestAsync(0xFECB, destinationAddress: 0, TimeSpan.FromSeconds(3), ct);
        await request.Task.WaitAsync(ct);
        await engine.SendAsync(new J1939Message(0xFECB, history), ct);
        var broadcast = await response;
        broadcast.Kind.Should().Be(J1939ResponseKind.Data);
        broadcast.Message.DestinationAddress.Should().Be(0xFF);
        broadcast.Message.Payload.ToArray().Should().Equal(history);
        (await reports.Reader.ReadAsync(ct)).RawPayload.ToArray().Should().Equal(history);
    }
}
