using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Addressing;
using CanKit.Pro.CANopen.Cia410;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410J1939TransportTests
{
    [Fact]
    public async Task StartSendsImmediatelyAndCancellationStopsLoop()
    {
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939 });
        using var stop = new CancellationTokenSource();
        using var node = new Node { OnSend = () => stop.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1), stop.Token));
        Assert.Single(node.Sent);
        Assert.Equal(0xFC64u, node.Sent[0].Pgn);
        using var retryStop = new CancellationTokenSource();
        node.OnSend = retryStop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1), retryStop.Token));
        Assert.Equal(2, node.Sent.Count);
    }

    [Fact]
    public async Task DisposingStopsLoopAndFreshSamplesAreSent()
    {
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939, Class = Cia410Class.C4 });
        using var node = new Node();
        device.SetMeasurement(Cia410Axis.Longitudinal, 123);
        await device.SendAsync(node);
        Assert.Equal(123, Cia410J1939.Decode(node.Sent[0]).Value);
        device.SetMeasurement(Cia410Axis.Longitudinal, 456);
        await device.SendAsync(node);
        Assert.Equal(456, Cia410J1939.Decode(node.Sent[2]).Value);
        node.OnSend = device.Dispose;
        await device.StartAsync(node, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void PeerFiltersSourceAndMalformedFramesAndDetaches()
    {
        using var node = new Node();
        using var peer = new Cia410J1939Peer(node, 42);
        var values = new List<int>();
        peer.ValueReceived += (_, value) => values.Add(value.Value);
        var message = Cia410J1939.Encode(Cia410Objects.SlopeLong16, -100);
        node.Receive(new J1939Message(message.Pgn, message.Payload, sourceAddress: 41));
        node.Receive(new J1939Message(0xFC64, new byte[7], sourceAddress: 42));
        node.Receive(new J1939Message(0xF000, new byte[8], sourceAddress: 42));
        node.Receive(new J1939Message(message.Pgn, message.Payload, sourceAddress: 42));
        peer.Dispose();
        node.Receive(new J1939Message(message.Pgn, message.Payload, sourceAddress: 42));
        Assert.Equal(new[] { -100 }, values);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia410J1939Peer(node, 255));
    }

    [Fact]
    public async Task FailedFirstSendCanBeRetried()
    {
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939 });
        using var node = new Node { OnSend = () => throw new J1939NoAddressException() };
        await Assert.ThrowsAsync<J1939NoAddressException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1)));
        using var stop = new CancellationTokenSource();
        node.OnSend = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1), stop.Token));
        Assert.Equal(2, node.Sent.Count);
    }

    [Fact]
    public async Task ConcurrentStartIsRejectedWhileOriginalLoopKeepsRunning()
    {
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939 });
        using var node = new Node();
        using var stop = new CancellationTokenSource();
        var running = device.StartAsync(node, TimeSpan.FromSeconds(30), stop.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StartAsync(node, TimeSpan.FromSeconds(1)));
        Assert.False(running.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    private sealed class Node : IJ1939Node
    {
        public List<J1939Message> Sent { get; } = new();
        public Action? OnSend { get; set; }
        public byte? Address => 42;
        public J1939Name Name => default;
        public J1939ClaimState ClaimState => default;
        public J1939NodeOptions Options => new(default);
        public event EventHandler<J1939Message>? MessageReceived;
        public event EventHandler<J1939ClaimEventArgs>? AddressClaimChanged { add { } remove { } }
        public event EventHandler<Exception>? BackgroundExceptionOccurred { add { } remove { } }
        public void Receive(J1939Message message) => MessageReceived?.Invoke(this, message);
        public Task ClaimAddressAsync(byte address, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendAsync(J1939Message message, CancellationToken cancellationToken = default)
        { Sent.Add(message); OnSend?.Invoke(); return Task.CompletedTask; }
        public Task RequestPgnAsync(uint pgn, byte destinationAddress = 255, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IDisposable StartPeriodicSend(J1939Message message, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => default;
    }
}
