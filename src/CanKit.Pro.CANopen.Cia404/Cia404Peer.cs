using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>One mapped field. Raw bits are retained for unknown and partial-width fields.</summary>
public readonly record struct Cia404PdoValue(ForeignPdoSignal Signal, Cia404ObjectDefinition? Definition, double? Value);

/// <summary>Core observation diagnostics and decoded fields in wire order.</summary>
public readonly record struct Cia404Observation(ForeignPdoObserveResult Result, IReadOnlyList<Cia404PdoValue> Values);

/// <summary>Tool view of a measuring device. Bind its EDS or DCF before using SDO access.</summary>
public sealed class Cia404Peer : ICanOpenProfilePeer
{
    private readonly ICanOpenNode _node;

    internal Cia404Peer(Cia404Profile profile, ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
    {
        Profile = profile;
        _node = node;
        PeerNodeId = peerNodeId;
        LogicalDevice = logicalDevice;
    }

    /// <inheritdoc />
    public ICanOpenProfile Profile { get; }
    /// <inheritdoc />
    public byte PeerNodeId { get; }
    /// <inheritdoc />
    public CanOpenLogicalDevice LogicalDevice { get; }

    /// <summary>Implemented function blocks.</summary>
    public Cia404Blocks Blocks => (Cia404Blocks)(LogicalDevice.DeviceType.AdditionalInformation & 127);
    /// <summary>Generic or EUROMAP function.</summary>
    public Cia404Function Function => (Cia404Function)((LogicalDevice.DeviceType.AdditionalInformation >> 7) & 15);
    /// <summary>Bit 31 of object 1000h.</summary>
    public bool ManufacturerSpecificMapping => (LogicalDevice.DeviceType.Value & 0x80000000) != 0;

    /// <summary>Uploads the unmodified payload, including TEDS, strings and domains.</summary>
    public Task<byte[]> ReadRawAsync(ushort index, byte subindex, CancellationToken cancellationToken = default)
    {
        var obj = Cia404Objects.Get(index);
        _ = obj.EntryType(subindex);
        if (obj.Access == OdAccess.WriteOnly && (!obj.IsArray || subindex != 0))
            throw new ArgumentException("Write-only object.", nameof(index));
        return _node.SdoUploadAsync(PeerNodeId, index, subindex, SdoTransferMode.Auto, cancellationToken);
    }

    /// <summary>Uploads a numeric value, including a count at array subindex zero.</summary>
    public async Task<double> ReadAsync(ushort index, byte subindex, CancellationToken cancellationToken = default)
    {
        var type = Cia404Objects.Get(index).EntryType(subindex);
        Cia404Codec.CheckNumeric(type);
        var bytes = await ReadRawAsync(index, subindex, cancellationToken).ConfigureAwait(false);
        return Cia404Codec.Decode(type, bytes);
    }

    /// <summary>Downloads a fixed or variable length value with catalogue and core access checks.</summary>
    public Task WriteRawAsync(ushort index, byte subindex, byte[] raw, CancellationToken cancellationToken = default)
    {
        if (raw is null) throw new ArgumentNullException(nameof(raw));
        var obj = Cia404Objects.Get(index);
        int size = OdEntryLayout.FixedSize(obj.EntryType(subindex));
        if (obj.Access == OdAccess.ReadOnly || (obj.IsArray && subindex == 0))
            throw new ArgumentException("Read-only entry.", nameof(index));
        if (size > 0 && raw.Length != size) throw new ArgumentException("Incorrect entry width.", nameof(raw));
        return _node.SdoDownloadAsync(PeerNodeId, index, subindex, raw, SdoTransferMode.Auto, cancellationToken);
    }

    /// <summary>Downloads a numeric value. Controller percentages use raw UNSIGNED16 carriers.</summary>
    public Task WriteAsync(ushort index, byte subindex, double value, CancellationToken cancellationToken = default)
        => WriteRawAsync(index, subindex, Cia404Codec.Encode(Cia404Objects.Get(index).EntryType(subindex), value), cancellationToken);

    private static byte Channel(byte channel) => channel is >= 1 and <= Cia404Objects.MaxChannels
        ? channel : throw new ArgumentOutOfRangeException(nameof(channel));

    /// <summary>Reads x130h, with the bank selected by the caller.</summary>
    public Task<double> ReadProcessValueAsync(byte channel, OdDataType type, CancellationToken cancellationToken = default)
        => ReadAsync(Cia404Objects.Numeric(0x130, type), Channel(channel), cancellationToken);

    /// <summary>Reads x140h.</summary>
    public Task<double> ReadNetValueAsync(byte channel, OdDataType type, CancellationToken cancellationToken = default)
        => ReadAsync(Cia404Objects.Numeric(0x140, type), Channel(channel), cancellationToken);

    /// <summary>Reads status at 6150h independently of the numeric bank.</summary>
    public async Task<Cia404InputStatus> ReadStatusAsync(byte channel, CancellationToken cancellationToken = default)
        => (Cia404InputStatus)await ReadAsync(0x6150, Channel(channel), cancellationToken).ConfigureAwait(false);

    /// <summary>Makes the current process value zero.</summary>
    public Task ZeroAsync(byte channel, CancellationToken cancellationToken = default)
        => WriteAsync(0x6125, Channel(channel), Cia404Signatures.Zero, cancellationToken);

    /// <summary>Makes the current net value zero.</summary>
    public Task TareAsync(byte channel, CancellationToken cancellationToken = default)
        => WriteAsync(0x6139, Channel(channel), Cia404Signatures.Tare, cancellationToken);

    /// <summary>Writes W at x402h.</summary>
    public Task WriteSetPointAsync(byte channel, OdDataType type, double value, CancellationToken cancellationToken = default)
        => WriteAsync(Cia404Objects.Numeric(0x402, type), Channel(channel), value, cancellationToken);

    /// <summary>Reads 6410h as a signed percentage.</summary>
    public async Task<double> ReadControllerOutputAsync(byte channel, CancellationToken cancellationToken = default)
        => unchecked((short)(ushort)await ReadAsync(0x6410, Channel(channel), cancellationToken).ConfigureAwait(false)) / 10.0;

    /// <summary>Reads the requested alarm flag at 65nDh.</summary>
    public async Task<bool> ReadAlarmAsync(byte channel, int alarm, CancellationToken cancellationToken = default)
    {
        var index = Cia404Objects.Alarm(0x650D, alarm);
        byte flag = (byte)await ReadAsync(index, Channel(channel), cancellationToken).ConfigureAwait(false);
        return flag != 0;
    }

    /// <summary>Reads and validates an EUROMAP 75 identity.</summary>
    public async Task<Cia404EuromapIdentity> ReadEuromapIdentityAsync(CancellationToken cancellationToken = default)
        => Cia404EuromapIdentity.Parse((uint)await ReadAsync(0x6E00, 0, cancellationToken).ConfigureAwait(false));

    /// <summary>Uploads the measuring ranges for one EUROMAP channel.</summary>
    public async Task<IReadOnlyList<Cia404RangeGroup>> ReadRangesAsync(byte channel, CancellationToken cancellationToken = default)
        => Cia404Euromap.DecodeRanges(await ReadRawAsync(0x61E4, Channel(channel), cancellationToken).ConfigureAwait(false));

    /// <summary>Only assigns a numeric value to a complete, known mapped field.</summary>
    public Cia404PdoValue[] Interpret(IReadOnlyList<ForeignPdoSignal> signals)
    {
        if (signals is null) throw new ArgumentNullException(nameof(signals));
        var values = new Cia404PdoValue[signals.Count];
        for (int i = 0; i < signals.Count; i++)
        {
            var s = signals[i];
            if (s.PeerNodeId != PeerNodeId) throw new ArgumentException("Wrong peer.", nameof(signals));
            values[i] = new(s, null, null);
            if (!Cia404Objects.TryGet(s.Index, out var obj) || !obj.PdoMappable
                || (obj.IsArray ? s.SubIndex is 0 or > Cia404Objects.MaxChannels : s.SubIndex != 0)) continue;
            var type = obj.DataType;
            if (type == OdDataType.Boolean && s.BitLength == 1)
                values[i] = new(s, obj, CanOpenValueCodec.DecodeBits(s.Value, 1, false));
            else if (OdEntryLayout.FixedSize(type) * 8 == s.BitLength)
                values[i] = new(s, obj, Cia404Codec.Decode(type, s.Value));
        }
        return values;
    }

    /// <summary>Uses the core live mapping with its device description fallback.</summary>
    public async Task<Cia404Observation> ObserveAsync(uint cobId, ReadOnlyMemory<byte> payload,
        CanOpenDeviceDescription description, CancellationToken cancellationToken = default)
    {
        var sink = new Sink();
        var result = await _node.ObserveForeignPdoAsync(PeerNodeId, cobId, payload, description, sink, cancellationToken).ConfigureAwait(false);
        return new(result, Interpret(sink.Signals));
    }

    private sealed class Sink : IForeignPdoSink
    {
        internal List<ForeignPdoSignal> Signals { get; } = new();
        public void Write(ForeignPdoSignal signal) => Signals.Add(signal);
    }
}
