using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Addressing;
using CanKit.Pro.J1939;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

internal sealed class Cia510TestNode : IJ1939Node
{
    private readonly object _sentGate = new();
    private readonly List<J1939Message> _sent = new();
    public IReadOnlyList<J1939Message> Sent { get { lock (_sentGate) return _sent.ToArray(); } }
    public Func<J1939Message, J1939Message?>? Transform { get; set; }
    public Func<J1939Message, CancellationToken, Task>? SendHandler { get; set; }
    public Cia510TestNode? Other { get; set; }
    public Func<J1939Message, Task>? OnSend { get; set; }
    public byte? Address { get; set; } = 42;
    public J1939Name Name => default;
    public J1939ClaimState ClaimState => default;
    public J1939NodeOptions Options => new(default);
    public event EventHandler<J1939Message>? MessageReceived;
    public event EventHandler<J1939ClaimEventArgs>? AddressClaimChanged;
    public void ChangeAddress(byte? address)
    {
        Address = address;
        AddressClaimChanged?.Invoke(this, new J1939ClaimEventArgs(default, address));
    }
    public event EventHandler<Exception>? BackgroundExceptionOccurred { add { } remove { } }
    public void Receive(J1939Message message) => MessageReceived?.Invoke(this, message);
    public Task ClaimAddressAsync(byte address, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SendAsync(J1939Message message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var wire = new J1939Message(message.Pgn, message.Payload.ToArray(), message.Priority, Address ?? 254, message.DestinationAddress);
        lock (_sentGate) _sent.Add(wire);
        var delivered = Transform == null ? wire : Transform(wire);
        if (delivered is { } actual) Other?.Receive(actual);
        return SendHandler?.Invoke(wire, cancellationToken) ?? OnSend?.Invoke(wire) ?? Task.CompletedTask;
    }
    public Task RequestPgnAsync(uint pgn, byte destinationAddress = 255, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public IDisposable StartPeriodicSend(J1939Message message, TimeSpan period) => throw new NotSupportedException();
    public void Dispose() { }
    public ValueTask DisposeAsync() => default;
}
