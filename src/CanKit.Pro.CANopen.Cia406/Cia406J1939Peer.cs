using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Reads encoder PGs, CEM diagnostics and CiA 510 parameters from one source address.</summary>
public sealed class Cia406J1939Peer : Cia406Parameters, IDisposable
{
    private readonly IJ1939Node _node;
    private readonly Cia510Client _client;

    /// <summary>Subscribes to the specified source. The caller retains ownership of the node.</summary>
    public Cia406J1939Peer(IJ1939Node node, byte sourceAddress, Cia406EncoderType type) : base(type)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        if (sourceAddress >= 254) throw new ArgumentOutOfRangeException(nameof(sourceAddress));
        SourceAddress = sourceAddress;
        _client = new Cia510Client(node);
        _client.EmergencyReceived += OnEmergency;
        node.MessageReceived += OnMessage;
    }

    /// <summary>Remote J1939 source address.</summary>
    public byte SourceAddress { get; }
    /// <summary>One valid process PG from this source.</summary>
    public event EventHandler<Cia406J1939Value>? ValueReceived;
    /// <summary>One CiA 510 emergency from this source.</summary>
    public event EventHandler<EmcyMessage>? EmergencyReceived;

    private void OnEmergency(object? sender, EmcyMessage emergency)
    {
        if (emergency.ProducerNodeId == SourceAddress) EmergencyReceived?.Invoke(this, emergency);
    }

    private void OnMessage(object? sender, J1939Message message)
    {
        if (message.SourceAddress != SourceAddress || message.Pgn is < 0xFC5F or > 0xFC63 || message.Payload.Length != 8) return;
        Cia406J1939Value value;
        try { value = Cia406J1939.Decode(message, IsLinear); }
        catch (InvalidDataException) { return; }
        ValueReceived?.Invoke(this, value);
    }

    /// <summary>Raw upload for identity, device type and manufacturer parameters.</summary>
    public Task<byte[]> ReadParameterAsync(ushort index, byte subindex = 0, CancellationToken cancellationToken = default)
        => _client.UploadAsync(SourceAddress, index, subindex, cancellationToken);

    private protected override Task<byte[]> UploadAsync(Cia406ObjectDefinition entry, CancellationToken token)
    {
        int width = OdEntryLayout.FixedSize(entry.DataType);
        return width <= 4 ? _client.UploadAsync(SourceAddress, entry.Index, entry.Subindex, width, token)
            : ReadParameterAsync(entry.Index, entry.Subindex, token);
    }

    private protected override Task DownloadAsync(Cia406ObjectDefinition entry, byte[] bytes, CancellationToken token)
        => _client.DownloadAsync(SourceAddress, entry.Index, entry.Subindex, bytes, token);

    /// <summary>Stops observation and disposes the parameter client.</summary>
    public void Dispose()
    {
        _node.MessageReceived -= OnMessage;
        _client.EmergencyReceived -= OnEmergency;
        _client.Dispose();
    }
}
