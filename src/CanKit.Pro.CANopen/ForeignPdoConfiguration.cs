using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CanKit.Pro.CANopen.Pdo;

namespace CanKit.Pro.CANopen;

/// <summary>Where an entry of a foreign PDO's communication record came from.</summary>
public enum ForeignPdoParameterOrigin
{
    /// <summary>From neither source: the origin of a <c>default</c>
    /// <see cref="ForeignPdoParameter"/>, which no <see cref="ForeignPdoRecord"/> holds.</summary>
    None = 0,

    /// <summary>Read from the peer over SDO.</summary>
    Device = 1,

    /// <summary>Taken from the peer EDS or DCF, because the live read did not yield a value.</summary>
    DeviceDescription = 2,
}

/// <summary>One entry of a foreign PDO's communication record, and where it came from. A
/// <c>default</c> instance, which no <see cref="ForeignPdoRecord"/> holds, has the value 0 and
/// the origin <see cref="ForeignPdoParameterOrigin.None"/>.</summary>
public readonly struct ForeignPdoParameter
{
    internal ForeignPdoParameter(uint value, ForeignPdoParameterOrigin origin)
    {
        Value = value;
        Origin = origin;
    }

    /// <summary>The value, zero-extended from the width of the entry.</summary>
    public uint Value { get; }

    /// <summary>Whether <see cref="Value"/> was read from the device or taken from the peer file;
    /// <see cref="ForeignPdoParameterOrigin.None"/> only for a <c>default</c> instance.</summary>
    public ForeignPdoParameterOrigin Origin { get; }
}

/// <summary>Which PDOs <see cref="ForeignPdoConfiguration.Decode(uint, ReadOnlySpan{byte}, IForeignPdoSink, ForeignPdoMatch)"/>
/// matches a COB-ID against.</summary>
public enum ForeignPdoMatch
{
    /// <summary>Only a PDO whose COB-ID word marks it valid (bit 31 clear), as
    /// <c>ObserveForeignPdoAsync</c> matches.</summary>
    ValidOnly = 0,

    /// <summary>Also a PDO whose COB-ID word marks it invalid (bit 31 set), for a device that
    /// reports bit 31 set for a PDO it does send. A match is a candidate mapping from the
    /// snapshot, not proof that the peer sent the frame: <c>Decode</c> compares only the COB-ID,
    /// and another node may transmit on it.</summary>
    IncludeMarkedInvalid = 1,
}

/// <summary>
/// One PDO of another node, as <see cref="CanOpenNodeExtensions.ReadForeignPdoConfigurationAsync"/>
/// found it: the communication record (<c>1400h</c>/<c>1800h</c> + <c>n</c> − 1, CiA 301 v4.2.0
/// §7.5.2.35 and §7.5.2.37) and the mapping record (<c>1600h</c>/<c>1A00h</c> + <c>n</c> − 1).
/// Each value is the device's where the live read yielded one, else the peer file's.
/// </summary>
public sealed class ForeignPdoRecord
{
    private readonly PdoMappingEntry[]? _mapping;
    private readonly byte _mode;

    internal ForeignPdoRecord(ForeignPdoKind kind, int number, ushort communicationIndex, ushort mappingIndex,
        ForeignPdoParameter cobIdWord, ForeignPdoParameter? transmissionType, ForeignPdoParameter? inhibitTime,
        ForeignPdoParameter? eventTimer, PdoMappingEntry[]? mapping, ForeignPdoMappingOrigin mappingOrigin,
        byte mode, string? mappingFailure)
    {
        Kind = kind;
        Number = number;
        CommunicationIndex = communicationIndex;
        MappingIndex = mappingIndex;
        CobIdWord = cobIdWord;
        CobId = CanOpenNode.PdoFrameKeyOf(cobIdWord.Value);
        TransmissionType = transmissionType;
        InhibitTime = inhibitTime;
        EventTimer = eventTimer;
        _mapping = mapping;
        _mode = mode;
        if (mapping is null)
        {
            MappingFailure = mappingFailure;
            return;
        }
        Mapping = new ReadOnlyCollection<PdoMappingEntry>(mapping);
        MappingOrigin = mappingOrigin;
        if (mode >= 0xFE) MultiplexedMode = (MpdoAddressMode)mode;
    }

    /// <summary>Whether the PDO is a TPDO or an RPDO of the peer.</summary>
    public ForeignPdoKind Kind { get; }

    /// <summary>PDO number, 1..512.</summary>
    public int Number { get; }

    /// <summary>The communication record: <c>1800h</c> + <see cref="Number"/> − 1 for a TPDO,
    /// <c>1400h</c> + <see cref="Number"/> − 1 for an RPDO.</summary>
    public ushort CommunicationIndex { get; }

    /// <summary>The mapping record: <c>1A00h</c> + <see cref="Number"/> − 1 for a TPDO,
    /// <c>1600h</c> + <see cref="Number"/> − 1 for an RPDO.</summary>
    public ushort MappingIndex { get; }

    /// <summary>Sub-index <c>01h</c> as found, the control bits included: bit 31 (invalid),
    /// bit 30 (no RTR) and bit 29 (extended frame). A live upload of at least four bytes is a
    /// word, as for <c>ObserveForeignPdoAsync</c>, and the file's word is used only when the
    /// upload yields none.</summary>
    public ForeignPdoParameter CobIdWord { get; }

    /// <summary>The COB-ID the frames of this PDO carry: the 11-bit ID, or the 29-bit ID with
    /// bit 29 set, as <see cref="ForeignPdoSignal.CobId"/> holds it. It is given whatever bit 31
    /// says (see <see cref="IsMarkedInvalid"/>), and is null when <see cref="CobIdWord"/> names
    /// no usable CAN-ID: a base-frame ID that CiA 301 §7.3.5 restricts, or bits 11 to 28 set
    /// without bit 29.</summary>
    public uint? CobId { get; }

    /// <summary>Whether bit 31 of <see cref="CobIdWord"/> marks the PDO invalid. <see cref="ForeignPdoConfiguration.Decode(uint, ReadOnlySpan{byte}, IForeignPdoSink)"/>
    /// skips such a PDO unless asked for <see cref="ForeignPdoMatch.IncludeMarkedInvalid"/>.</summary>
    public bool IsMarkedInvalid => (CobIdWord.Value & CanOpenCobId.InvalidBit) != 0;

    /// <summary>Sub-index <c>02h</c>, the transmission type (CiA 301 v4.2.0 §7.5.2.35 Table 68,
    /// §7.5.2.37 Table 72), or null when neither the device nor the file yields an UNSIGNED8, or
    /// when <see cref="CobId"/> is null and the entry was not read.</summary>
    public ForeignPdoParameter? TransmissionType { get; }

    /// <summary>Sub-index <c>03h</c> of a TPDO, the inhibit time in multiples of 100 µs, or null
    /// when neither source yields an UNSIGNED16 or <see cref="CobId"/> is null. Always null for an
    /// RPDO, which has none and is not asked for it.</summary>
    public ForeignPdoParameter? InhibitTime { get; }

    /// <summary>Sub-index <c>05h</c>, the event timer in milliseconds — for an RPDO the deadline
    /// it is monitored against — or null when neither source yields an UNSIGNED16 or
    /// <see cref="CobId"/> is null. 0 disables it.</summary>
    public ForeignPdoParameter? EventTimer { get; }

    /// <summary>The mapping in mapping order, dummy entries included, or null when neither the live
    /// record nor the file could be used, or when <see cref="CobId"/> is null: no frame can carry
    /// such a PDO, so its mapping is not read (<see cref="MappingFailure"/> says why). Empty for a
    /// mapping count of 0 and for an MPDO (<see cref="MultiplexedMode"/>).</summary>
    public IReadOnlyList<PdoMappingEntry>? Mapping { get; }

    /// <summary>Whether <see cref="Mapping"/> is the live record or the file's; null when there is
    /// no mapping.</summary>
    public ForeignPdoMappingOrigin? MappingOrigin { get; }

    /// <summary>The addressing mode when the mapping count is <c>FEh</c> or <c>FFh</c>, which makes
    /// the PDO an MPDO (CiA 301 §7.2.3); null otherwise.</summary>
    public MpdoAddressMode? MultiplexedMode { get; }

    /// <summary>Why <see cref="Mapping"/> is null, in the words an observation reports when the
    /// mapping could not be used; null when there is a mapping.</summary>
    public string? MappingFailure { get; }

    internal ForeignPdoObservation Decode(byte peerNodeId, uint cobId, ReadOnlySpan<byte> payload, IForeignPdoSink sink)
        => _mapping is null
            ? CanOpenNode.FailedObservation(Kind, Number, MappingFailure!)
            : CanOpenNode.SplitForeignPdo(peerNodeId, cobId, payload, Kind, Number, _mapping, _mode,
                MappingOrigin.GetValueOrDefault(), sink);
}

/// <summary>
/// The PDO configuration of another node, read once by
/// <see cref="CanOpenNodeExtensions.ReadForeignPdoConfigurationAsync"/>. <see cref="Decode(uint, ReadOnlySpan{byte}, IForeignPdoSink)"/>
/// splits a payload against it without any bus access, so a frame costs no SDO transfer; the
/// configuration does not change after it was read. Read it again when the peer may have been
/// reconfigured, for example after its boot-up.
/// </summary>
/// <remarks>Immutable, and safe to use from several threads at once.</remarks>
public sealed class ForeignPdoConfiguration
{
    private readonly Dictionary<uint, ForeignPdoRecord[]> _byCobId = new();

    internal ForeignPdoConfiguration(byte peerNodeId, IList<ForeignPdoRecord> pdos)
    {
        PeerNodeId = peerNodeId;
        Pdos = new ReadOnlyCollection<ForeignPdoRecord>(pdos);
        foreach (var group in pdos.Where(p => p.CobId.HasValue).GroupBy(p => p.CobId.GetValueOrDefault()))
            _byCobId[group.Key] = group.ToArray();
    }

    /// <summary>The node-id of the peer, 1..127.</summary>
    public byte PeerNodeId { get; }

    /// <summary>Every PDO the device or the file has a COB-ID for: the TPDOs, then the RPDOs, each
    /// in PDO-number order. A PDO without a COB-ID in either source is not listed.</summary>
    public IReadOnlyList<ForeignPdoRecord> Pdos { get; }

    /// <summary>Splits a payload received on <paramref name="cobId"/> into <paramref name="sink"/>,
    /// matching only valid PDOs (<see cref="ForeignPdoMatch.ValidOnly"/>).</summary>
    /// <param name="cobId">The received ID, with bit 29 set for an extended frame.</param>
    /// <param name="payload">The PDO data, 0..8 bytes.</param>
    /// <param name="sink">Where each decoded object is written.</param>
    /// <returns>One observation per PDO whose COB-ID is <paramref name="cobId"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sink"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cobId"/> is not a valid base
    /// or extended PDO key, or <paramref name="payload"/> is longer than 8 bytes.</exception>
    public ForeignPdoObserveResult Decode(uint cobId, ReadOnlySpan<byte> payload, IForeignPdoSink sink)
        => Decode(cobId, payload, sink, ForeignPdoMatch.ValidOnly);

    /// <summary>
    /// Splits a payload received on <paramref name="cobId"/> into <paramref name="sink"/> with the
    /// configuration as read, and nothing else: no bus access, no wait. The rules are those of
    /// <c>ObserveForeignPdoAsync</c> once its reads are done — fewer bytes than the mapping writes
    /// nothing, extra bytes are ignored, a dummy entry consumes its bits and writes no signal, a
    /// mapping count of <c>FEh</c>/<c>FFh</c> decodes an MPDO — so with
    /// <see cref="ForeignPdoMatch.ValidOnly"/> the result is the one an observation would give
    /// against the same records, except that a COB-ID used only by PDOs marked invalid gets a
    /// <see cref="ForeignPdoObserveResult.Reason"/> that says so. An observation reads its records
    /// anew, and they need not be these: after a timeout partway it takes other entries from the
    /// file than this read did, because it reads every COB-ID before any mapping, and this read
    /// goes PDO by PDO.
    /// </summary>
    /// <param name="cobId">The received ID, with bit 29 set for an extended frame.</param>
    /// <param name="payload">The PDO data, 0..8 bytes.</param>
    /// <param name="sink">Where each decoded object is written, on the calling thread.</param>
    /// <param name="match">Whether a PDO marked invalid in its COB-ID word is matched too.</param>
    /// <returns>One observation per matching PDO, TPDOs before RPDOs; none, with a reason, when
    /// no PDO of the configuration uses <paramref name="cobId"/>, or when with
    /// <see cref="ForeignPdoMatch.ValidOnly"/> each one that does is marked invalid.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sink"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cobId"/> is not a valid base
    /// or extended PDO key, <paramref name="payload"/> is longer than 8 bytes, or
    /// <paramref name="match"/> is not a defined value.</exception>
    public ForeignPdoObserveResult Decode(uint cobId, ReadOnlySpan<byte> payload, IForeignPdoSink sink, ForeignPdoMatch match)
    {
        if (sink is null) throw new ArgumentNullException(nameof(sink));
        if (!CanOpenNode.IsPdoKey(cobId))
            throw new ArgumentOutOfRangeException(nameof(cobId), cobId,
                "A PDO key is an 11-bit ID, or a 29-bit ID with bit 29 set.");
        if (payload.Length > 8)
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length,
                "A classic CAN PDO payload is at most 8 bytes.");
        if (match is not (ForeignPdoMatch.ValidOnly or ForeignPdoMatch.IncludeMarkedInvalid))
            throw new ArgumentOutOfRangeException(nameof(match), match, "Not a defined ForeignPdoMatch value.");

        List<ForeignPdoObservation>? observations = null;
        if (_byCobId.TryGetValue(cobId, out var candidates))
        {
            var matched = match == ForeignPdoMatch.ValidOnly ? candidates.Where(p => !p.IsMarkedInvalid) : candidates;
            foreach (var pdo in matched)
            {
                (observations ??= new List<ForeignPdoObservation>(candidates.Length))
                    .Add(pdo.Decode(PeerNodeId, cobId, payload, sink));
            }
        }
        if (observations is null)
        {
            string reason = candidates is null ? CanOpenNode.NoPdoRecordReason : MarkedInvalidReason;
            return new ForeignPdoObserveResult(cobId, Array.Empty<ForeignPdoObservation>(), reason);
        }
        return new ForeignPdoObserveResult(cobId, observations, reason: null);
    }

    private const string MarkedInvalidReason =
        "every PDO that uses this COB-ID is marked invalid (bit 31); ForeignPdoMatch.IncludeMarkedInvalid matches it";
}
