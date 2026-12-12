using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>Live tool view of the four 410-J PGs from one source address. Disposal detaches
/// the handler; address claiming remains the J1939 node's responsibility.</summary>
public sealed class Cia410J1939Peer : IDisposable
{
    private readonly IJ1939Node _node;
    private readonly Cia510Client _client;
    /// <summary>Subscribes to slope PGs from one source address (0 through 253).</summary>
    public Cia410J1939Peer(IJ1939Node node, byte sourceAddress)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        if (sourceAddress >= 254) throw new ArgumentOutOfRangeException(nameof(sourceAddress));
        SourceAddress = sourceAddress;
        _client = new Cia510Client(node);
        _client.EmergencyReceived += OnEmergency;
        _node.MessageReceived += OnMessage;
    }
    /// <summary>Source address selected for this observation.</summary>
    public byte SourceAddress { get; }
    /// <summary>Raw signed value; the source's resolution is needed to convert to degrees.</summary>
    public event EventHandler<Cia410J1939Value>? ValueReceived;
    private void OnMessage(object? sender, J1939Message message)
    {
        if (message.SourceAddress != SourceAddress || message.Pgn is < 0xFC64 or > 0xFC67 || message.Payload.Length != 8) return;
        ValueReceived?.Invoke(this, Cia410J1939.Decode(message));
    }
    /// <summary>Detaches the receive handler; does not dispose the shared node.</summary>
    public void Dispose()
    {
        _node.MessageReceived -= OnMessage;
        _client.EmergencyReceived -= OnEmergency;
        _client.Dispose();
    }
    /// <summary>CEM diagnostics from this peer; ProducerNodeId denotes its J1939 source address.</summary>
    public event EventHandler<EmcyMessage>? EmergencyReceived;
    private void OnEmergency(object? sender, EmcyMessage message)
    { if (message.ProducerNodeId == SourceAddress) EmergencyReceived?.Invoke(this, message); }
    /// <summary>Reads any expedited parameter, including device type, error register and identity.</summary>
    public Task<byte[]> ReadParameterAsync(ushort index, byte subindex = 0, CancellationToken cancellationToken = default)
        => _client.UploadAsync(SourceAddress, index, subindex, cancellationToken);
    /// <summary>Reads a profile entry through CiA 510 CAM services.</summary>
    public async Task<long> ReadAsync(Cia410ObjectDefinition definition, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        return CanOpenValueCodec.Decode(definition.DataType,
            await _client.UploadAsync(SourceAddress, definition.Index, definition.Subindex, OdEntryLayout.FixedSize(definition.DataType), cancellationToken).ConfigureAwait(false));
    }
    /// <summary>Writes a writable profile entry through CiA 510 CAM services.</summary>
    public Task WriteAsync(Cia410ObjectDefinition definition, long value, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        if (definition.Access != OdAccess.ReadWrite) throw new ArgumentException("The entry is read-only.", nameof(definition));
        return _client.DownloadAsync(SourceAddress, definition.Index, definition.Subindex,
            Cia410Codec.Encode(definition.DataType, value), cancellationToken);
    }
    /// <summary>Reads resolution and the selected slope and returns degrees.</summary>
    public async Task<double> ReadDegreesAsync(Cia410Axis axis, bool wide = false, CancellationToken cancellationToken = default)
    {
        var resolution = await ReadAsync(Cia410Objects.Resolution, cancellationToken).ConfigureAwait(false);
        if (!Cia410Configuration.ValidResolution(resolution)) throw new InvalidOperationException("Peer reports a reserved resolution.");
        return await ReadAsync(Cia410Objects.Get(SlopeIndex(axis, wide)), cancellationToken).ConfigureAwait(false) * (resolution / 1000.0);
    }
    /// <summary>Sets the selected preset in object units.</summary>
    public Task PresetAsync(Cia410Axis axis, int value, bool wide = false, CancellationToken cancellationToken = default)
        => WriteAsync(Cia410Objects.Get((ushort)(SlopeIndex(axis, wide) + 2)), value, cancellationToken);
    /// <summary>Sets inversion and scaling for the selected slope.</summary>
    public Task SetOperatingParameterAsync(Cia410Axis axis, Cia410OperatingParameter parameter, bool wide = false, CancellationToken cancellationToken = default)
        => WriteAsync(Cia410Objects.Get((ushort)(SlopeIndex(axis, wide) + 1)), (byte)parameter, cancellationToken);
    private static ushort SlopeIndex(Cia410Axis axis, bool wide)
    {
        if (axis != Cia410Axis.Longitudinal && axis != Cia410Axis.Lateral) throw new ArgumentOutOfRangeException(nameof(axis));
        return (ushort)((wide ? 0x6110 : 0x6010) + (int)axis * 0x10);
    }
}
