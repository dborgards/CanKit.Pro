using System;
using System.Collections.Generic;

namespace CanKit.Pro.CANopen;

/// <summary>Whether a decoded foreign PDO is one the peer transmits or one the peer receives.</summary>
public enum ForeignPdoKind
{
    /// <summary>The peer's TPDO. Its mapping record is <c>1A00h</c> + <c>n</c> − 1.</summary>
    Tpdo = 0,

    /// <summary>The peer's RPDO. Its mapping record is <c>1600h</c> + <c>n</c> − 1.</summary>
    Rpdo = 1,

    /// <summary>An SRDO (CiA DSP 304), decoded by ObserveForeignSrdoAsync; PdoNumber is the SRDO number.</summary>
    Srdo = 2,
}

/// <summary>Where the mapping that split a foreign PDO came from.</summary>
public enum ForeignPdoMappingOrigin
{
    /// <summary>The peer's live mapping record, read over SDO.</summary>
    LiveMapping = 0,

    /// <summary>The mapping declared in the peer EDS or DCF. Used when the live record could not be read.</summary>
    DeviceDescription = 1,
}

/// <summary>
/// One mapped object taken out of a foreign PDO payload. The bytes are the slice the mapping
/// assigns to <see cref="Index"/>:<see cref="SubIndex"/>, little-endian, the same order a PDO
/// carries. A dummy mapping (<c>0001h</c>–<c>0007h</c>) occupies its bits in the payload and is
/// not delivered.
/// </summary>
public readonly struct ForeignPdoSignal
{
    /// <summary>Constructs a signal. <paramref name="value"/> is kept as given; the observe path
    /// copies the slice out of the payload before it calls the sink.</summary>
    public ForeignPdoSignal(byte peerNodeId, ForeignPdoKind kind, int pdoNumber, uint cobId,
        ushort index, byte subIndex, byte[] value, ForeignPdoMappingOrigin origin)
        : this(peerNodeId, kind, pdoNumber, cobId, index, subIndex, value, origin, value?.Length * 8 ?? 0) { }

    /// <summary>Constructs a signal with its exact mapped bit width. Bits are right-aligned
    /// in little-endian byte order; unused high bits in the final byte are zero.</summary>
    public ForeignPdoSignal(byte peerNodeId, ForeignPdoKind kind, int pdoNumber, uint cobId,
        ushort index, byte subIndex, byte[] value, ForeignPdoMappingOrigin origin, int bitLength)
    {
        PeerNodeId = peerNodeId;
        Kind = kind;
        PdoNumber = pdoNumber;
        CobId = cobId;
        Index = index;
        SubIndex = subIndex;
        Value = value ?? throw new ArgumentNullException(nameof(value));
        Origin = origin;
        BitLength = bitLength;
    }

    /// <summary>Node-id of the peer whose PDO this signal came from.</summary>
    public byte PeerNodeId { get; }

    /// <summary>Whether the PDO is a TPDO or an RPDO of <see cref="PeerNodeId"/>.</summary>
    public ForeignPdoKind Kind { get; }

    /// <summary>PDO number, 1..512.</summary>
    public int PdoNumber { get; }

    /// <summary>COB-ID (bit 29 set for an extended frame) the payload was observed on.</summary>
    public uint CobId { get; }

    /// <summary>Object index the mapping entry names.</summary>
    public ushort Index { get; }

    /// <summary>Object sub-index the mapping entry names.</summary>
    public byte SubIndex { get; }

    /// <summary>The mapped bytes, little-endian.</summary>
    public byte[] Value { get; }

    /// <summary>The exact mapped width, without final byte padding.</summary>
    public int BitLength { get; }

    /// <summary>Whether <see cref="Value"/> was split with the live mapping record or the peer file.</summary>
    public ForeignPdoMappingOrigin Origin { get; }
}

/// <summary>
/// Receives the objects decoded from a foreign PDO. The observe path writes here and nowhere
/// else: the local object dictionary is not a sink.
/// </summary>
public interface IForeignPdoSink
{
    /// <summary>Accepts one mapped object. Called in mapping order, on the thread that is
    /// finishing <c>ObserveForeignPdoAsync</c> or calling <see cref="ForeignPdoConfiguration.Decode(uint, ReadOnlySpan{byte}, IForeignPdoSink)"/>,
    /// once the whole payload has been checked against the mapping — a payload that is shorter
    /// than the mapping writes nothing.</summary>
    void Write(ForeignPdoSignal signal);
}

/// <summary>What one peer PDO (one mapping record) did with an observed payload.</summary>
public sealed class ForeignPdoObservation
{
    internal ForeignPdoObservation(ForeignPdoKind kind, int pdoNumber, bool decoded,
        ForeignPdoMappingOrigin? origin, int signalsWritten, string? reason)
    {
        Kind = kind;
        PdoNumber = pdoNumber;
        Decoded = decoded;
        Origin = origin;
        SignalsWritten = signalsWritten;
        Reason = reason;
    }

    /// <summary>Whether the PDO is a TPDO or an RPDO of the peer.</summary>
    public ForeignPdoKind Kind { get; }

    /// <summary>PDO number, 1..512.</summary>
    public int PdoNumber { get; }

    /// <summary>Whether the payload was split. A short payload, and a mapping that could not be
    /// read from the device or from the peer file, are not decoded, and the sink is not called
    /// for them.</summary>
    public bool Decoded { get; }

    /// <summary>Where the mapping came from, when <see cref="Decoded"/> is true.</summary>
    public ForeignPdoMappingOrigin? Origin { get; }

    /// <summary>How many signals were written. Dummy entries are not counted. Zero when the
    /// mapping itself is empty.</summary>
    public int SignalsWritten { get; }

    /// <summary>Why the payload was not decoded, when <see cref="Decoded"/> is false.</summary>
    public string? Reason { get; }
}

/// <summary>
/// The outcome of <c>ObserveForeignPdoAsync</c>, or of <see cref="ForeignPdoConfiguration.Decode(uint, ReadOnlySpan{byte}, IForeignPdoSink)"/>
/// against the records it read, for one COB-ID. A COB-ID that no live
/// communication record assigns — and that the peer file does not assign either, when that live
/// read failed — has no <see cref="Observations"/> and a <see cref="Reason"/>. A COB-ID assigned
/// to more than one PDO has one observation per PDO, in transmit-record order and
/// then receive-record order.
/// </summary>
public sealed class ForeignPdoObserveResult
{
    internal ForeignPdoObserveResult(uint cobId, IReadOnlyList<ForeignPdoObservation> observations, string? reason)
    {
        CobId = cobId;
        Observations = observations;
        Reason = reason;
    }

    /// <summary>The COB-ID (bit 29 set for an extended frame) that was observed.</summary>
    public uint CobId { get; }

    /// <summary>One entry per PDO whose COB-ID is <see cref="CobId"/>, live record first and the
    /// peer file when that read failed. Empty when none match.</summary>
    public IReadOnlyList<ForeignPdoObservation> Observations { get; }

    /// <summary>Why nothing was decoded, when <see cref="Observations"/> is empty.</summary>
    public string? Reason { get; }

    /// <summary>Whether at least one PDO was decoded into the sink.</summary>
    public bool Decoded
    {
        get
        {
            foreach (var observation in Observations)
            {
                if (observation.Decoded) return true;
            }
            return false;
        }
    }
}
