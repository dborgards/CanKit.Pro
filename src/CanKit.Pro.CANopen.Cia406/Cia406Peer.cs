using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>One observed PDO signal. Unknown entries have no definition.</summary>
public readonly record struct Cia406PdoValue(ushort Index, byte Subindex, Cia406ObjectDefinition? Definition, long Value);
/// <summary>Live mapping diagnostics and decoded encoder values.</summary>
public readonly record struct Cia406Observation(ForeignPdoObserveResult Result, IReadOnlyList<Cia406PdoValue> Values);

/// <summary>CANopen encoder tool view. The node's bound peer description controls SDO access.</summary>
public sealed class Cia406Peer : Cia406Parameters, ICanOpenProfilePeer
{
    private readonly ICanOpenNode _node;
    internal Cia406Peer(Cia406Profile profile, ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice device)
        : base((Cia406EncoderType)((device.DeviceType.Value >> 16) & 255))
    {
        Profile = profile;
        _node = node;
        PeerNodeId = peerNodeId;
        LogicalDevice = device;
    }

    /// <inheritdoc />
    public ICanOpenProfile Profile { get; }
    /// <inheritdoc />
    public byte PeerNodeId { get; }
    /// <inheritdoc />
    public CanOpenLogicalDevice LogicalDevice { get; }
    /// <summary>Default or manufacturer-specific SRDO mapping advertised by the device.</summary>
    public bool SupportsSafety => ((LogicalDevice.DeviceType.Value >> 27) & 7) is 6 or 7;
    private ushort Shift(ushort index) => CanOpenLogicalDeviceAddressing.Index(LogicalDevice.Index, index);

    private protected override Task<byte[]> UploadAsync(Cia406ObjectDefinition entry, CancellationToken token)
        => _node.SdoUploadAsync(PeerNodeId, Shift(entry.Index), entry.Subindex, SdoTransferMode.Auto, token);
    private protected override Task DownloadAsync(Cia406ObjectDefinition entry, byte[] bytes, CancellationToken token)
        => _node.SdoDownloadAsync(PeerNodeId, Shift(entry.Index), entry.Subindex, bytes, SdoTransferMode.Auto, token);

    /// <summary>Applies signedness to the actual signals of a live PDO, including remapped positions.</summary>
    public Cia406PdoValue[] Interpret(IReadOnlyList<ForeignPdoSignal> signals)
    {
        if (signals is null) throw new ArgumentNullException(nameof(signals));
        int offset = Shift(0x6000) - 0x6000;
        return signals.Select(signal =>
        {
            if (signal.PeerNodeId != PeerNodeId) throw new ArgumentException("Signal belongs to another node.", nameof(signals));
            int index = signal.Index - offset;
            var entry = index is >= 0x6000 and <= 0x67FF ? Cia406Objects.Find((ushort)index, signal.SubIndex, IsLinear) : null;
            bool signed = entry != null && CanOpenValueCodec.IsSigned(entry.DataType);
            long value = entry != null && signal.BitLength == OdEntryLayout.FixedSize(entry.DataType) * 8
                ? entry.Decode(signal.Value) : CanOpenValueCodec.DecodeBits(signal.Value, signal.BitLength, signed);
            return new Cia406PdoValue(signal.Index, signal.SubIndex, entry, value);
        }).ToArray();
    }

    /// <summary>Uses the core foreign PDO observer with the peer's current mapping.</summary>
    public async Task<Cia406Observation> ObserveAsync(uint cobId, ReadOnlyMemory<byte> payload,
        CanOpenDeviceDescription description, CancellationToken cancellationToken = default)
    {
        var sink = new Sink();
        var result = await _node.ObserveForeignPdoAsync(PeerNodeId, cobId, payload, description, sink, cancellationToken).ConfigureAwait(false);
        return new Cia406Observation(result, Interpret(sink.Signals));
    }

    private sealed class Sink : IForeignPdoSink
    {
        internal List<ForeignPdoSignal> Signals { get; } = new();
        public void Write(ForeignPdoSignal signal) => Signals.Add(signal);
    }
}
