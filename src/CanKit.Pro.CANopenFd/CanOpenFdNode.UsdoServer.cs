using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopenFd.Usdo;

namespace CanKit.Pro.CANopenFd;

// USDO, CiA 1301 §8.5, as USDO server (FR-COFD-005): the expedited and the segmented transfers in
// unicast and the abort.
internal sealed partial class CanOpenFdNode
{
    // Actor only. The segmented transfers the device serves and that have not ended, by client
    // and session-ID.
    private readonly Dictionary<int, UsdoServed> _served = new();

    private void OnUsdoRequest(byte client, byte[] field, long arrival)
    {
        // A frame on 600h + the device's own node-ID is its own request, handed back by the bus,
        // or another device with its node-ID (§8.5.3.1). Neither is a request to this server.
        if (!UsdoAvailable || client == NodeId || Volatile.Read(ref _disposed) != 0) return;
        // A data field without destination and command specifier is not the protocol. 00h is
        // all servers: the broadcast (§8.5.2.1.3), which every server processes but the one of
        // the device that requested it, and that one was left out above.
        if (field.Length < 2) return;
        bool broadcast = field[0] == UsdoFrame.AllServers;
        if (!broadcast && field[0] != NodeId) return;
        byte commandSpecifier = field[1];
        // A frame that ends before its session-ID is answered under 00h, and so it is held to
        // be of that session: what the device aborts under a session-ID is over under it.
        byte session = field.Length > 2 ? field[2] : (byte)0;
        _served.TryGetValue(Key(client, session), out var running);
        switch (commandSpecifier)
        {
            case UsdoFrame.Abort:
                // The client gives a transfer up (§8.5.2.1.2). Nothing is answered, and an
                // expedited transfer has nothing left to give up.
                if (running is not null) Drop(running);
                return;
            // In broadcast there are the expedited transfers and the abort. A part of a
            // segmented transfer that is addressed to all servers is no part of one, and is
            // answered below like any command specifier the broadcast does not have.
            case UsdoFrame.UploadSegment or UsdoFrame.DownloadSegment or UsdoFrame.DownloadEnd when !broadcast:
                OnUsdoSegment(client, session, commandSpecifier, field, arrival, running);
                return;
        }
        // §8.5.3.3.10: index and sub-index 0 where the device cannot tell them.
        bool addressed = field.Length >= UsdoFrame.Header;
        ushort index = addressed ? UsdoFrame.Index(field) : (ushort)0;
        byte subIndex = addressed ? field[3] : (byte)0;
        bool begins = commandSpecifier is UsdoFrame.UploadRequest or UsdoFrame.DownloadRequest
            || (commandSpecifier == UsdoFrame.DownloadInitiate && !broadcast);
        if (running is not null)
        {
            // A request that begins a transfer under a session-ID under which this client still
            // has one: the client has given the old one up, however it came to that, and is told
            // that its session is no longer known. The new request is served as any other
            // (decision on #788; CiA 1310-1 expects the first aborted and the second served).
            // Anything else under that session-ID is no part of the transfer and ends it with
            // the abort below.
            if (begins) Refuse(running, UsdoAbortCode.SessionUnknown);
            else Drop(running);
        }
        var refused = commandSpecifier switch
        {
            UsdoFrame.UploadRequest => addressed ? Upload(client, session, index, subIndex, broadcast) : UsdoAbortCode.UnexpectedLength,
            UsdoFrame.DownloadRequest => addressed ? Download(field, client, session, index, subIndex) : UsdoAbortCode.UnexpectedLength,
            UsdoFrame.DownloadInitiate when !broadcast =>
                addressed ? BeginDownload(field, client, session, index, subIndex) : UsdoAbortCode.UnexpectedLength,
            _ => UsdoAbortCode.UnknownCommandSpecifier,
        };
        if (refused is { } code)
            EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.AbortOf(client, session, index, subIndex, code));
    }

    // §8.5.3.3.2 and §8.5.3.3.6: the client asks for the data, and the server says by its
    // response which of the two protocols carries it. The abort code, or null when the response
    // went out.
    private UsdoAbortCode? Upload(byte client, byte session, ushort index, byte subIndex, bool broadcast)
    {
        if (!ObjectDictionary.TryGet(index, subIndex, out var entry)) return Missing(index);
        if ((entry.Access & OdAccess.ReadOnly) == 0) return UsdoAbortCode.ReadOfWriteOnly;
        if (Accessed(index, subIndex)) return UsdoAbortCode.ParallelAccess;
        var data = entry.GetRawValue();
        byte dataType = UsdoFrame.DataType(entry.DataType);
        if (data.Length <= UsdoFrame.MaxExpedited)
        {
            EmitUsdo(UsdoFrame.ServerBase + NodeId,
                UsdoFrame.WithData(client, UsdoFrame.UploadResponse, session, index, subIndex, dataType, data));
            return null;
        }
        // In broadcast there is the expedited upload and no other (§8.5.3.1 Table 20): what it
        // does not carry cannot be handed over that way.
        if (broadcast) return UsdoAbortCode.NoTransferToApplication;
        if (_served.Count >= Options.MaxUsdoServerTransfers) return UsdoAbortCode.ServerBusy;
        // The data as it is now: what the application writes while the transfer runs is not
        // mixed into it.
        Serve(new UsdoServed(client, session, index, subIndex, data));
        EmitUsdo(UsdoFrame.ServerBase + NodeId,
            UsdoFrame.Initiate(client, UsdoFrame.UploadInitiateResponse, session, index, subIndex, dataType, (uint)data.Length));
        return null;
    }

    // §8.5.3.3.3.
    private UsdoAbortCode? Download(byte[] field, byte client, byte session, ushort index, byte subIndex)
    {
        // The data type, the size, and as many bytes as the size says. What follows is padding.
        if (field.Length < UsdoFrame.DataAt || field.Length < UsdoFrame.DataAt + field[7]) return UsdoAbortCode.UnexpectedLength;
        if (Accessed(index, subIndex)) return UsdoAbortCode.ParallelAccess;
        byte dataType = field[6];
        var value = field.AsSpan(UsdoFrame.DataAt, field[7]).ToArray();
        var refused = Store(index, subIndex, dataType, value);
        if (refused is null)
            EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.Request(client, UsdoFrame.DownloadResponse, session, index, subIndex));
        return refused;
    }

    // §8.5.3.3.7, the initial request. The server processes it also where an expedited transfer
    // would have done (§8.5.3.1). What can be told of the data element now is verified now, so
    // that a transfer that cannot end well does not begin; the value is verified once more
    // against the data element as it is when the value is stored.
    private UsdoAbortCode? BeginDownload(byte[] field, byte client, byte session, ushort index, byte subIndex)
    {
        if (field.Length < UsdoFrame.InitiateLength) return UsdoAbortCode.UnexpectedLength;
        if (Accessed(index, subIndex)) return UsdoAbortCode.ParallelAccess;
        byte dataType = field[6];
        uint size = UsdoFrame.Size(field);
        if (!ObjectDictionary.TryGet(index, subIndex, out var entry)) return Missing(index);
        if (Verify(entry, dataType, size == UsdoFrame.UnknownSize ? null : size) is { } code) return code;
        if (size != UsdoFrame.UnknownSize && size > (uint)Options.MaxUsdoTransferBytes) return UsdoAbortCode.OutOfMemory;
        if (_served.Count >= Options.MaxUsdoServerTransfers) return UsdoAbortCode.ServerBusy;
        Serve(new UsdoServed(client, session, index, subIndex, dataType, size));
        EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.Request(client, UsdoFrame.DownloadInitiateResponse, session, index, subIndex));
        return null;
    }

    // A part of a segmented transfer: the request for a segment of an upload, or a segment of a
    // download, or its last.
    private void OnUsdoSegment(byte client, byte session, byte commandSpecifier, byte[] field, long arrival, UsdoServed? served)
    {
        if (served is null)
        {
            // No transfer of this client under this session-ID, or a frame too short to name
            // one. The device cannot tell index and sub-index then (§8.5.3.3.10).
            EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.AbortOf(client, session, 0, 0,
                field.Length > 2 ? UsdoAbortCode.SessionUnknown : UsdoAbortCode.UnexpectedLength));
            return;
        }
        // A part the bus took after the time for it had passed finds its transfer timed out,
        // also where the device gets to the part before it gets to the time-out. By the instant
        // the bus gives: a part that arrived in time and is read late is taken, and one without
        // an instant cannot be told to be late.
        var refused = arrival > served.Deadline ? UsdoAbortCode.TimeOut
            : served.Upload != (commandSpecifier == UsdoFrame.UploadSegment) ? UsdoAbortCode.UnknownCommandSpecifier
            : field.Length < UsdoFrame.SegmentAt ? UsdoAbortCode.UnexpectedLength
            : commandSpecifier switch
            {
                UsdoFrame.UploadSegment => NextSegment(served, field),
                UsdoFrame.DownloadSegment => TakeSegment(served, field),
                _ => TakeLastSegment(served, field),
            };
        if (refused is { } code) Refuse(served, code);
    }

    // §8.5.3.3.6: the segment the client asks for, by its counter.
    private UsdoAbortCode? NextSegment(UsdoServed served, byte[] field)
    {
        if (field[3] != served.Counter) return UsdoAbortCode.InvalidCounter;
        var rest = served.Data.AsSpan(served.Offset);
        if (rest.Length > UsdoFrame.SegmentData)
        {
            EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.Segment(served.Client, UsdoFrame.UploadSegmentResponse, served.Session,
                served.Counter, rest.Slice(0, UsdoFrame.SegmentData)));
            served.Offset += UsdoFrame.SegmentData;
            served.Counter++;
            Watch(served);
            return null;
        }
        // The last one says how many bytes it has instead of its counter, and ends the transfer.
        Drop(served);
        EmitUsdo(UsdoFrame.ServerBase + NodeId,
            UsdoFrame.Segment(served.Client, UsdoFrame.UploadEndResponse, served.Session, (byte)rest.Length, rest));
        return null;
    }

    // §8.5.3.3.7: a segment that is not the last fills its frame.
    private UsdoAbortCode? TakeSegment(UsdoServed served, byte[] field)
    {
        if (field.Length != UsdoFrame.Full) return UsdoAbortCode.UnexpectedLength;
        if (field[3] != served.Counter) return UsdoAbortCode.InvalidCounter;
        if (Append(served, field.AsSpan(UsdoFrame.SegmentAt)) is { } code) return code;
        EmitUsdo(UsdoFrame.ServerBase + NodeId,
            UsdoFrame.Segment(served.Client, UsdoFrame.DownloadSegmentResponse, served.Session, served.Counter));
        served.Counter++;
        Watch(served);
        return null;
    }

    private UsdoAbortCode? TakeLastSegment(UsdoServed served, byte[] field)
    {
        // CiA 1310-1 expects 11h for a last segment whose size does not agree with its frame.
        if (!UsdoFrame.IsLastSegment(field)) return UsdoAbortCode.ProtocolError;
        if (Append(served, field.AsSpan(UsdoFrame.SegmentAt, field[3])) is { } code) return code;
        if (served.Size != UsdoFrame.UnknownSize && served.Buffer.Count != served.Size) return UsdoAbortCode.IncorrectDataSize;
        if (Store(served.Index, served.SubIndex, served.DataType, served.Buffer.ToArray()) is { } refused) return refused;
        Drop(served);
        EmitUsdo(UsdoFrame.ServerBase + NodeId, [served.Client, UsdoFrame.DownloadEndResponse, served.Session]);
        return null;
    }

    private UsdoAbortCode? Append(UsdoServed served, ReadOnlySpan<byte> data)
    {
        long length = (long)served.Buffer.Count + data.Length;
        if (served.Size != UsdoFrame.UnknownSize && length > served.Size) return UsdoAbortCode.IncorrectDataSize;
        if (length > Options.MaxUsdoTransferBytes) return UsdoAbortCode.OutOfMemory;
        served.Buffer.AddRange(data.ToArray());
        return null;
    }

    // One transaction of the dictionary: the data element the value is verified against is the
    // one it is stored in. The application may replace an element while the device runs, and
    // between a verification and a store of their own the value would go into an element that
    // nobody verified it against (Bugbot and Codex on #805).
    private UsdoAbortCode? Store(ushort index, byte subIndex, byte dataType, byte[] value)
    {
        UsdoAbortCode? refused = null;
        ObjectDictionary.Transaction(() =>
        {
            refused = ObjectDictionary.TryGet(index, subIndex, out var entry) ? Verify(entry, dataType, (uint)value.Length) : Missing(index);
            if (refused is null) ObjectDictionary.WriteRaw(index, subIndex, value);
        });
        return refused;
    }

    // What §8.5.2.3.3 has the server verify of a download. The size is null while it is not known.
    private static UsdoAbortCode? Verify(OdEntry entry, byte dataType, uint? size)
    {
        if ((entry.Access & OdAccess.WriteOnly) == 0) return UsdoAbortCode.WriteOfReadOnly;
        // 00h indicates no data type, and there is nothing to verify then.
        if (dataType != 0 && dataType != UsdoFrame.DataType(entry.DataType)) return UsdoAbortCode.DataTypeMismatch;
        int fixedSize = OdEntryLayout.FixedSize(entry.DataType);
        return fixedSize > 0 && size is { } given && given != (uint)fixedSize ? UsdoAbortCode.IncorrectDataSize : null;
    }

    private UsdoAbortCode Missing(ushort index) =>
        ObjectDictionary.ContainsIndex(index) ? UsdoAbortCode.SubIndexDoesNotExist : UsdoAbortCode.ObjectDoesNotExist;

    // §8.5.3.1 and Table 31, 20h: whoever accesses a sub-index that a transfer accesses at the
    // moment is refused, and that transfer goes on (decision on #788).
    private bool Accessed(ushort index, byte subIndex)
    {
        foreach (var served in _served.Values)
        {
            if (served.Index == index && served.SubIndex == subIndex) return true;
        }
        return false;
    }

    private void Serve(UsdoServed served)
    {
        _served.Add(Key(served.Client, served.Session), served);
        Watch(served);
    }

    // The time the client has for the next part of the transfer, from now.
    private void Watch(UsdoServed served)
    {
        Unwatch(served);
        int wait = served.Wait;
        var clock = _actor.TimeSource;
        served.Deadline = TickMath.DueAt(clock.GetTimestamp(), Options.UsdoServerTimeout, clock.Frequency);
        served.Timer = _actor.ScheduleAt(served.Deadline, () => OnServedDeadline(served, wait));
    }

    // The wait for a part is over: its timer goes, and a time-out that is due for it all the
    // same finds that it is not the wait it was armed for.
    private static void Unwatch(UsdoServed served)
    {
        served.Timer?.Dispose();
        served.Wait++;
    }

    // The next part may have arrived in time and not have been read yet, or the NMT command that
    // ends the service. It is brought in first, and the transfer is aborted behind it if it is
    // then still in the wait this time-out was armed for: a part that was taken has begun the
    // next wait, and the end of the transfer has ended this one.
    private void OnServedDeadline(UsdoServed served, int wait)
    {
        BringIn(() =>
        {
            if (served.Wait == wait) Refuse(served, UsdoAbortCode.TimeOut);
        });
    }

    // The transfer ends, and its client is told why.
    private void Refuse(UsdoServed served, UsdoAbortCode code)
    {
        Drop(served);
        EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.AbortOf(served.Client, served.Session, served.Index, served.SubIndex, code));
    }

    private void Drop(UsdoServed served)
    {
        Unwatch(served);
        _served.Remove(Key(served.Client, served.Session));
    }

    // The device leaves the NMT states with the service: what it served is over, and nothing is
    // sent for it, since the service is not there to send it (§5.4.5).
    private void EndServed()
    {
        if (_served.Count == 0) return;
        var running = new UsdoServed[_served.Count];
        _served.Values.CopyTo(running, 0);
        foreach (var served in running) Drop(served);
    }

    // Test seam: the segmented transfers the device serves at the moment.
    internal Task<int> UsdoServedForTestsAsync() => _actor.PostAsync(() => _served.Count);

    // A segmented transfer the device serves.
    private sealed class UsdoServed
    {
        // An upload: the data, of which Offset bytes have gone out.
        public UsdoServed(byte client, byte session, ushort index, byte subIndex, byte[] data)
            : this(client, session, index, subIndex)
        {
            Upload = true;
            Data = data;
        }

        // A download: the data type and the size the client indicated, and what has come in.
        public UsdoServed(byte client, byte session, ushort index, byte subIndex, byte dataType, uint size)
            : this(client, session, index, subIndex)
        {
            DataType = dataType;
            Size = size;
        }

        private UsdoServed(byte client, byte session, ushort index, byte subIndex)
        {
            Client = client;
            Session = session;
            Index = index;
            SubIndex = subIndex;
        }

        public byte Client { get; }

        public byte Session { get; }

        public ushort Index { get; }

        public byte SubIndex { get; }

        public bool Upload { get; }

        public byte[] Data { get; } = [];

        public int Offset { get; set; }

        public byte DataType { get; }

        public uint Size { get; }

        public List<byte> Buffer { get; } = new();

        // The counter of the next segment: 0 for the first, and 0 again after 255.
        public byte Counter { get; set; }

        public IDisposable? Timer { get; set; }

        // Until when the bus may take the next part, as a reading of the actor's clock.
        public long Deadline { get; set; }

        // Counts the waits for a part of the transfer: the one a time-out was armed for is
        // over when this has moved on.
        public int Wait { get; set; }
    }
}
