using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>One PDO value, with its profile definition when known.</summary>
public readonly record struct Cia410PdoValue(ushort Index, byte Subindex, Cia410ObjectDefinition? Definition, long Value);
/// <summary>Core observation diagnostics and the interpreted application values.</summary>
public readonly record struct Cia410Observation(ForeignPdoObserveResult Result, IReadOnlyList<Cia410PdoValue> Values);

/// <summary>Tool view of one inclinometer logical device. All SDO access passes through the
/// node's bound peer description gate. PDO interpretation uses the live mapping.</summary>
public sealed class Cia410Peer : ICanOpenProfilePeer
{
    private readonly ICanOpenNode _node;
    internal Cia410Peer(Cia410Profile profile, ICanOpenNode node, byte id, CanOpenLogicalDevice logicalDevice)
    { Profile = profile; _node = node; PeerNodeId = id; LogicalDevice = logicalDevice; }
    /// <summary>Profile descriptor that created this tool view.</summary>
    public ICanOpenProfile Profile { get; }
    /// <summary>CANopen node ID of the remote inclinometer.</summary>
    public byte PeerNodeId { get; }
    /// <summary>Logical device and its advertised device type.</summary>
    public CanOpenLogicalDevice LogicalDevice { get; }
    /// <summary>Measurement class advertised in the device type.</summary>
    public Cia410Class Class => (Cia410Class)((LogicalDevice.DeviceType.Value >> 16) & 255);
    /// <summary>Whether the device type advertises default or manufacturer-specific SRDO mapping.</summary>
    public bool SupportsSafety => ((LogicalDevice.DeviceType.Value >> 27) & 7) is 6 or 7;
    /// <summary>Uploads an application entry through the bound description gate.</summary>
    public async Task<long> ReadAsync(Cia410ObjectDefinition definition, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        var raw = await _node.SdoUploadAsync(PeerNodeId, Shift(definition.Index), definition.Subindex, SdoTransferMode.Auto, cancellationToken).ConfigureAwait(false);
        return CanOpenValueCodec.Decode(definition.DataType, raw);
    }
    /// <summary>Downloads a writable application entry, rejecting values outside its wire type.</summary>
    public Task WriteAsync(Cia410ObjectDefinition definition, long value, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        if (definition.Access != OdAccess.ReadWrite) throw new ArgumentException("This entry is read-only.", nameof(definition));
        return _node.SdoDownloadAsync(PeerNodeId, Shift(definition.Index), definition.Subindex,
            Cia410Codec.Encode(definition.DataType, value), SdoTransferMode.Auto, cancellationToken);
    }
    /// <summary>Reads the selected slope; set wide for the 32-bit object.</summary>
    public Task<long> ReadSlopeAsync(Cia410Axis axis, bool wide = false, CancellationToken cancellationToken = default)
        => ReadAsync(Cia410Objects.Get(SlopeIndex(axis, wide)), cancellationToken);
    /// <summary>Sets the selected preset in object units; the device calculates the offset.</summary>
    public Task PresetAsync(Cia410Axis axis, int value, bool wide = false, CancellationToken cancellationToken = default)
        => WriteAsync(Cia410Objects.Get((ushort)(SlopeIndex(axis, wide) + 2)), value, cancellationToken);
    /// <summary>Sets inversion and scaling for the selected slope object.</summary>
    public Task SetOperatingParameterAsync(Cia410Axis axis, Cia410OperatingParameter parameter, bool wide = false, CancellationToken cancellationToken = default)
        => WriteAsync(Cia410Objects.Get((ushort)(SlopeIndex(axis, wide) + 1)), (byte)parameter, cancellationToken);
    /// <summary>Reads the current resolution and slope and converts them to degrees.</summary>
    public async Task<double> ReadDegreesAsync(Cia410Axis axis, bool wide = false, CancellationToken cancellationToken = default)
    {
        long resolution = await ReadAsync(Cia410Objects.Resolution, cancellationToken).ConfigureAwait(false);
        if (!Cia410Configuration.ValidResolution(resolution)) throw new InvalidOperationException("Peer reports a reserved resolution.");
        return await ReadSlopeAsync(axis, wide, cancellationToken).ConfigureAwait(false) * (resolution / 1000.0);
    }
    /// <summary>Reads the application parameters back, calculates 63FFh:01, acknowledges 63FEh
    /// and verifies the acknowledgement. The caller configures communication separately using
    /// ICanOpenSafety.ConfigurePeerSafetyAsync and verifies identity using the bound description.</summary>
    public async Task<bool> CommitSafetyApplicationAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsSafety) throw new InvalidOperationException("The peer does not advertise Safety.");
        var c = new Cia410Configuration { Class = Class }; c.Validate();
        byte first = c.Is32Bit ? (byte)3 : (byte)1;
        int a = (int)await ReadAsync(Cia410Objects.Get(0x6200, first), cancellationToken).ConfigureAwait(false);
        int b = c.HasLateral ? (int)await ReadAsync(Cia410Objects.Get(0x6200, (byte)(first + 1)), cancellationToken).ConfigureAwait(false) : 0;
        byte x = (byte)await ReadAsync(Cia410Objects.Get(0x6200, (byte)(first + 4)), cancellationToken).ConfigureAwait(false);
        byte y = c.HasLateral ? (byte)await ReadAsync(Cia410Objects.Get(0x6200, (byte)(first + 5)), cancellationToken).ConfigureAwait(false) : (byte)0;
        await WriteAsync(Cia410Objects.Get(0x63FF, 1), Cia410Safety.ComputeSignature(Class, a, b, x, y), cancellationToken).ConfigureAwait(false);
        await WriteAsync(Cia410Objects.Get(0x63FE), 0xA5, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(Cia410Objects.Get(0x63FE), cancellationToken).ConfigureAwait(false) == 0xA5;
    }
    /// <summary>Interprets decoded signals with profile signedness, retaining unknown objects.</summary>
    public Cia410PdoValue[] Interpret(IReadOnlyList<ForeignPdoSignal> signals)
    {
        if (signals is null) throw new ArgumentNullException(nameof(signals));
        return signals.Select(s =>
        {
            if (s.PeerNodeId != PeerNodeId) throw new ArgumentException("Signal belongs to another peer.", nameof(signals));
            var d = Cia410Objects.All.FirstOrDefault(e => Shift(e.Index) == s.Index && e.Subindex == s.SubIndex);
            return new Cia410PdoValue(s.Index, s.SubIndex, d, CanOpenValueCodec.DecodeBits(s.Value, s.BitLength, d != null && CanOpenValueCodec.IsSigned(d.DataType)));
        }).ToArray();
    }
    /// <summary>Decodes a PDO using the core live-mapping observer and interprets its profile values.</summary>
    public async Task<Cia410Observation> ObserveAsync(uint cobId, ReadOnlyMemory<byte> payload, CanOpenDeviceDescription description, CancellationToken cancellationToken = default)
    {
        var sink = new Sink();
        var result = await _node.ObserveForeignPdoAsync(PeerNodeId, cobId, payload, description, sink, cancellationToken).ConfigureAwait(false);
        return new Cia410Observation(result, Interpret(sink.Signals));
    }
    private ushort Shift(ushort index) => CanOpenLogicalDeviceAddressing.Index(LogicalDevice.Index, index);
    private static ushort SlopeIndex(Cia410Axis axis, bool wide)
    {
        if (axis != Cia410Axis.Longitudinal && axis != Cia410Axis.Lateral) throw new ArgumentOutOfRangeException(nameof(axis));
        return (ushort)((wide ? 0x6110 : 0x6010) + (int)axis * 0x10);
    }
    private sealed class Sink : IForeignPdoSink
    {
        internal List<ForeignPdoSignal> Signals { get; } = new();
        public void Write(ForeignPdoSignal signal) => Signals.Add(signal);
    }
}
