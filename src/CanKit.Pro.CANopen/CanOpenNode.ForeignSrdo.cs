using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen;

/// <summary>Splitting a peer's SRDO pair (CiA DSP 304 V1.0 §8.1; EN 50325-5:2010 §7.1.1 frames,
/// §7.1.3 length) with the rules of
/// <see cref="ObserveForeignPdoAsync"/>: live record before file, nothing written here, and the
/// live reads of one observation run in the peer's SDO channel, held for the whole snapshot.</summary>
internal sealed partial class CanOpenNode
{
    /// <summary>Test seam: awaited between the observer's COB-ID match and its direction and
    /// mapping reads — the gap in which another caller to the peer could otherwise come in.</summary>
    internal Func<Task>? AfterSrdoMatchForTests { get; set; }

    public async Task<ForeignSrdoObserveResult> ObserveForeignSrdoAsync(byte peerNodeId, uint cobId1, ReadOnlyMemory<byte> frame1,
        ReadOnlyMemory<byte> frame2, CanOpenDeviceDescription peerDescription, IForeignPdoSink sink,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (peerDescription is null) throw new ArgumentNullException(nameof(peerDescription));
        if (sink is null) throw new ArgumentNullException(nameof(sink));
        CanOpenCobId.ValidateNodeId(peerNodeId);
        if (!SrdoFrames.IsCobId1(cobId1))
            throw new ArgumentOutOfRangeException(nameof(cobId1), cobId1, "COB-ID 1 of an SRDO is odd, 257..383 (CiA DSP 304 Figure 7).");
        if (frame1.Length > 8)
            throw new ArgumentOutOfRangeException(nameof(frame1), frame1.Length, "A classic CAN frame carries at most 8 bytes.");
        if (frame2.Length > 8)
            throw new ArgumentOutOfRangeException(nameof(frame2), frame2.Length, "A classic CAN frame carries at most 8 bytes.");
        var first = frame1.ToArray();
        var second = frame2.ToArray();
        var gate = _foreignPdoObserve.GetOrAdd(peerNodeId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        // The live snapshot — COB-ID, direction, mapping — is one state of the peer: the peer's
        // SDO channel is taken here, without waiting, and held to the end, so a safety transaction
        // that starts meanwhile waits (as it waits for any call in flight) instead of taking the
        // channel between two of these uploads and turning the rest of the snapshot into file
        // values. A channel busy at the start — a transaction, a call in flight — is the "already
        // in flight" refusal every upload below meets, so the whole snapshot is the file's.
        var channel = PeerSdoChannel(peerNodeId);
        bool held = channel.Wait(0);
        // The refusal of a busy channel asks neither the token nor the node, so every upload asks
        // them first: a cancelled call and a node disposed during it end with their exception and
        // never with the file's values (FR-CO-046), as for a PDO (InForeignPdoSnapshotAsync).
        Task<byte[]> UploadLive(ushort index, byte subindex, CancellationToken ct)
        {
            ThrowIfEnded(ct);
            return SdoUploadCoreAsync(peerNodeId, index, subindex, SdoTransferMode.Auto, ct);
        }
        LiveUpload upload = held ? UploadLive
            : (_, _, ct) =>
            {
                ThrowIfEnded(ct);
                return Task.FromException<byte[]>(InFlightRefusal(peerNodeId));
            };
        try
        {
            return await ObserveAsync().ConfigureAwait(false);
        }
        finally
        {
            if (held) channel.Release();
            gate.Release();
        }

        async Task<ForeignSrdoObserveResult> ObserveAsync()
        {
            int? number = await MatchSrdoAsync(peerDescription, peerNodeId, cobId1, upload, cancellationToken).ConfigureAwait(false);
            bool inverse = SrdoFrames.IsInversePair(first, second);
            if (number is not null && AfterSrdoMatchForTests is { } pause) await pause().ConfigureAwait(false);
            var read = number is { } matched && inverse
                ? await TryReadLiveMappingCoreAsync(SrdoRecords.MapIndex(matched), 2, SrdoRecords.MappingSubindices, upload, cancellationToken)
                    .ConfigureAwait(false)
                : default;
            // The reads are done; this is the last check. From the first signal on the observation
            // is delivered: a token cancelled or a node disposed afterwards, from inside the sink
            // say, does not turn signals already written into an exception (FR-CO-046).
            ThrowIfEnded(cancellationToken);
            if (number is not { } n)
                return new ForeignSrdoObserveResult(cobId1, null, "no SRDO communication record of the peer uses this COB-ID 1");
            if (!inverse)
                return new ForeignSrdoObserveResult(cobId1, new ForeignPdoObservation(ForeignPdoKind.Srdo, n, decoded: false, origin: null, signalsWritten: 0,
                    "the second frame is not the bitwise inverse of the first with the same length (§8.1)"), null);
            PdoMappingEntry[] mapping;
            ForeignPdoMappingOrigin origin;
            // The gate never refuses part of a live SRDO mapping: whenever it lets the count through,
            // it lets all 16 slots through (the implied SRDO records, CanOpenNode.PeerSdo.cs).
            // A live record that was read and breaks the pairing rule is not decoded: live wins, so
            // the file is no fallback for it.
            if (read.Refusal is { } refusal)
                return new ForeignSrdoObserveResult(cobId1, new ForeignPdoObservation(ForeignPdoKind.Srdo, n, false, ForeignPdoMappingOrigin.LiveMapping, 0,
                    "the peer's live mapping " + refusal), null);
            if (read.Entries is { } liveEntries) { mapping = liveEntries; origin = ForeignPdoMappingOrigin.LiveMapping; }
            else if (TryDescribedSrdoMapping(peerDescription, n, peerNodeId, out mapping, out var why)) origin = ForeignPdoMappingOrigin.DeviceDescription;
            else return new ForeignSrdoObserveResult(cobId1, new ForeignPdoObservation(ForeignPdoKind.Srdo, n, false, null, 0,
                "the live mapping record could not be read, and the description's mapping could not be used: " + why), null);
            int total = 0;
            foreach (var e in mapping)
            {
                if (e.IsDummy)
                    return new ForeignSrdoObserveResult(cobId1, new ForeignPdoObservation(ForeignPdoKind.Srdo, n, false, origin, 0,
                        "the mapping contains a dummy entry, which an SRDO mapping does not carry"), null);
                total += e.ByteLength;
            }
            if (first.Length < total)
                return new ForeignSrdoObserveResult(cobId1, new ForeignPdoObservation(ForeignPdoKind.Srdo, n, false, origin, 0,
                    $"the frames have {first.Length} byte(s) and the mapping needs {total}"), null);
            int offset = 0, written = 0;
            foreach (var entry in mapping)
            {
                var chunk = new byte[entry.ByteLength];
                Buffer.BlockCopy(first, offset, chunk, 0, entry.ByteLength);
                sink.Write(new ForeignPdoSignal(peerNodeId, ForeignPdoKind.Srdo, n, cobId1, entry.Index, entry.Subindex, chunk, origin));
                written++;
                offset += entry.ByteLength;
            }
            return new ForeignSrdoObserveResult(cobId1, new ForeignPdoObservation(ForeignPdoKind.Srdo, n, true, origin, written, null), null);
        }
    }

    /// <summary>The existing record n with live 1300h+n:05 == cobId1; the file's value when that
    /// upload fails. A deleted record keeps its COB-IDs and another SRDO may take them over — the
    /// device refuses only the ids of an existing SRDO (§8.4.2.2) — so a record whose direction
    /// (live, or the file's when the upload fails) is not 1 or 2 does not match. The records
    /// searched are those the description implies (<see cref="DescribedSrdoCount"/>): a mapping
    /// record declares its communication record too, as the loader and the peer gate read it.</summary>
    private async Task<int?> MatchSrdoAsync(CanOpenDeviceDescription description, byte peerNodeId, uint cobId1, LiveUpload upload,
        CancellationToken cancellationToken)
    {
        int count = DescribedSrdoCount(description);
        for (int n = 1; n <= count; n++)
        {
            var comm = SrdoRecords.CommIndex(n);
            uint? liveWord = null;
            try
            {
                var raw = await upload(comm, 0x05, cancellationToken).ConfigureAwait(false);
                if (raw.Length == 4) liveWord = ObjectDictionary.DecodeU32(raw); // UNSIGNED32, exactly: another length is not read
            }
            catch (Exception ex) when (IsLiveReadUnavailable(ex)) { }
            // A live word that was read decides, whether it matches or not: the file is only for a record that could not be read.
            if (liveWord is { } live)
            {
                if (SrdoCobId1(live) != cobId1) continue;
            }
            else if (!(TryDescribedObject(description, comm, out var record) && TryDescribedValue(record, 0x05, out var text)
                && ParseDescribedUnsigned(text, peerNodeId) is { } word && SrdoCobId1(word) == cobId1))
                continue;
            if (!await IsExistingSrdoAsync(description, peerNodeId, comm, upload, cancellationToken).ConfigureAwait(false)) continue;
            return n;
        }
        return null;
    }

    /// <summary>Whether the record exists for the match: its direction (sub-index 1, live, or the
    /// file's value when the upload fails) is 1 (tx) or 2 (rx), the values the device's validator
    /// accepts (CiA DSP 304 §8.4.2.2). 0 (deleted) and every reserved value 3..255 are no existing
    /// record. A direction neither yields is not taken for a deletion.</summary>
    private static async Task<bool> IsExistingSrdoAsync(CanOpenDeviceDescription description, byte peerNodeId, ushort comm, LiveUpload upload,
        CancellationToken cancellationToken)
    {
        try
        {
            var raw = await upload(comm, 0x01, cancellationToken).ConfigureAwait(false);
            if (raw.Length == 1) return IsSrdoDirection(raw[0]); // UNSIGNED8, exactly: another length is not read
        }
        catch (Exception ex) when (IsLiveReadUnavailable(ex)) { }
        if (TryDescribedObject(description, comm, out var record) && TryDescribedValue(record, 0x01, out var text)
            && ParseDescribedUnsigned(text, peerNodeId) is { } described)
            return IsSrdoDirection(described);
        return true;
    }

    private static bool IsSrdoDirection(uint direction) => direction is 1 or 2;

    /// <summary>The COB-ID 1 of a 1301h–1340h:05 word: its bits 0–10, and null when any bit above
    /// them is set (bit 31 included) — DSP 304 defines no flags for it. Not
    /// <see cref="UsableCanId"/>, which also rejects 101h–180h, the very range of SRDOs.</summary>
    private static uint? SrdoCobId1(uint word) => (word & ~CanOpenCobId.CanIdMask) == 0 ? word : null;

    private static bool TryDescribedSrdoMapping(CanOpenDeviceDescription description, int n, byte peerNodeId,
        out PdoMappingEntry[] entries, out string reason)
    {
        entries = Array.Empty<PdoMappingEntry>();
        if (!TryDescribedObject(description, SrdoRecords.MapIndex(n), out var record)) { reason = "the file declares no mapping record"; return false; }
        if (!TryDescribedValue(record, 0x00, out var countText) || ParseDescribedUnsigned(countText, peerNodeId) is not { } count)
        { reason = "the file has no readable mapping count"; return false; }
        if ((count & 1) != 0 || count > SrdoRecords.MappingSubindices) { reason = "the file's mapping count is not an even number ≤ 16"; return false; }
        var list = new List<PdoMappingEntry>();
        int total = 0;
        for (byte s = 1; s <= count; s += 2)
        {
            if (!TryDescribedValue(record, s, out var text) || ParseDescribedUnsigned(text, peerNodeId) is not { } word || word == 0)
            { reason = $"the file's mapping entry {s} is missing or unreadable"; return false; }
            // The even slot names the object of the inverted data, the same or one of its own
            // (EN 50325-5:2010 §6.4.1.4, Table 8; #506), as wide as the plain one.
            byte inv = (byte)(s + 1);
            if (!TryDescribedValue(record, inv, out var invText) || ParseDescribedUnsigned(invText, peerNodeId) is not { } inverted || inverted == 0)
            { reason = $"the file's mapping entry {inv} (the inverted object) is missing or unreadable"; return false; }
            if (!SrdoRecords.IsPeerInvertedSlotOf(word, inverted))
            { reason = $"the file's mapping entry {inv} is not an inverted object as wide as entry {s} (EN 50325-5:2010 §6.4.1.4, Table 8; §7.1.1: the second frame is the bitwise inverse of the first)"; return false; }
            try { list.Add(new PdoMappingEntry((ushort)(word >> 16), (byte)(word >> 8), (byte)word)); }
            catch (ArgumentOutOfRangeException) { reason = $"the file's mapping entry {s} is not byte-aligned"; return false; }
            if (list[list.Count - 1].BitLength % 8 != 0)
            { reason = "an SRDO mapping must be byte-aligned"; return false; }
            total += list[list.Count - 1].ByteLength;
            if (total > 8) { reason = "the file's mapping exceeds 8 bytes"; return false; }
        }
        entries = list.ToArray();
        reason = "";
        return true;
    }
}
