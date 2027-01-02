using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd.Usdo;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.CANopenFd;

// USDO, CiA 1301 §8.5, as USDO client (FR-COFD-006): the expedited and the segmented transfers
// in unicast and the abort. The server is in CanOpenFdNode.UsdoServer.cs.
internal sealed partial class CanOpenFdNode
{
    // Actor only. The transfers the device requested as client and that have not ended, by
    // server and session-ID.
    private readonly Dictionary<int, UsdoExchange> _exchanges = new();

    // Actor only. The session-ID of the request before this one.
    private byte _session;

    // Actor only. How many transfers wait under each session-ID, with whatever server.
    private readonly int[] _sessionsInUse = new int[256];

    /// <inheritdoc />
    public ObjectDictionary ObjectDictionary { get; } = new();

    // §5.4.5 Table 5: USDO in pre-operational and operational.
    private bool UsdoAvailable => State is NmtState.PreOperational or NmtState.Operational;

    // ---- Client ----

    /// <inheritdoc />
    public Task<UsdoData> UsdoUploadAsync(byte nodeId, ushort index, byte subIndex, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        // One request for both protocols: the server says by its response which one carries
        // the data (§8.5.3.3.2, §8.5.3.3.6).
        var exchange = new UsdoExchange(Server(nodeId), index, subIndex, ResponseTimeout(timeout)) { Upload = true };
        return ExchangeAsync(exchange, UsdoFrame.Request(nodeId, UsdoFrame.UploadRequest, 0, index, subIndex), cancellationToken);
    }

    /// <inheritdoc />
    public Task UsdoDownloadAsync(byte nodeId, ushort index, byte subIndex, ReadOnlyMemory<byte> data, OdDataType? dataType = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        byte type = dataType is { } given ? UsdoFrame.DataType(given) : (byte)0;
        var exchange = new UsdoExchange(Server(nodeId), index, subIndex, ResponseTimeout(timeout));
        if (data.Length <= UsdoFrame.MaxExpedited)
        {
            return ExchangeAsync(exchange,
                UsdoFrame.WithData(nodeId, UsdoFrame.DownloadRequest, 0, index, subIndex, type, data.Span), cancellationToken);
        }
        // More than an expedited transfer carries goes in segments (§8.5.3.3.7). The data is the
        // device's own copy from here on: the caller may change its buffer while the transfer runs.
        exchange.Segmented = true;
        exchange.Data = data.ToArray();
        return ExchangeAsync(exchange,
            UsdoFrame.Initiate(nodeId, UsdoFrame.DownloadInitiate, 0, index, subIndex, type, (uint)data.Length), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsdoBroadcastResponse>> UsdoUploadAllAsync(ushort index, byte subIndex, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var exchange = new UsdoExchange(UsdoFrame.AllServers, index, subIndex, ResponseTimeout(timeout)) { Upload = true };
        await ExchangeAsync(exchange, UsdoFrame.Request(UsdoFrame.AllServers, UsdoFrame.UploadRequest, 0, index, subIndex), cancellationToken)
            .ConfigureAwait(false);
        return exchange.Answers.ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsdoBroadcastResponse>> UsdoDownloadAllAsync(ushort index, byte subIndex, ReadOnlyMemory<byte> data,
        OdDataType? dataType = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        // §8.5.3.1 Table 20: in broadcast there is the expedited download, and the bulk transfer,
        // which the device does not have.
        if (data.Length > UsdoFrame.MaxExpedited)
            throw new ArgumentException("A download to all servers is an expedited transfer and carries up to 56 bytes.", nameof(data));
        byte type = dataType is { } given ? UsdoFrame.DataType(given) : (byte)0;
        var exchange = new UsdoExchange(UsdoFrame.AllServers, index, subIndex, ResponseTimeout(timeout));
        await ExchangeAsync(exchange,
            UsdoFrame.WithData(UsdoFrame.AllServers, UsdoFrame.DownloadRequest, 0, index, subIndex, type, data.Span), cancellationToken)
            .ConfigureAwait(false);
        return exchange.Answers.ToArray();
    }

    private byte Server(byte nodeId)
    {
        if (nodeId is < CanOpenCobId.MinNodeId or > CanOpenCobId.MaxNodeId)
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "A USDO server in unicast is a node-ID, 01h to 7Fh.");
        if (nodeId == NodeId)
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "The device's own object dictionary is not accessed over the bus.");
        return nodeId;
    }

    private TimeSpan ResponseTimeout(TimeSpan? timeout)
    {
        if (timeout is not { } given) return Options.UsdoResponseTimeout;
        CanOpenFdNodeOptions.ValidateResponseTimeout(given, nameof(timeout));
        return given;
    }

    private async Task<UsdoData> ExchangeAsync(UsdoExchange exchange, byte[] request, CancellationToken cancellationToken)
    {
        await _actor.PostAsync(() => BeginExchange(exchange, request), cancellationToken).ConfigureAwait(false);
        // Ended by the caller's token or by the disposal of the device, whichever comes first.
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop);
        using var registration = either.Token.Register(
            () => exchange.Done.TrySetCanceled(cancellationToken.IsCancellationRequested ? cancellationToken : _stop));
        try
        {
            return await exchange.Done.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(CanOpenFdNode));
        }
        catch (OperationCanceledException)
        {
            // The caller gave up. The client forgets the transfer, and a response that still
            // comes finds none, as one that came too late. An expedited transfer is not aborted
            // on the bus for it: it is over for the server with its response. A segmented one
            // the server holds until it is told (§8.5.2.1.2).
            _actor.Post(() => GiveUp(exchange, UsdoAbortCode.Unknown));
            throw;
        }
    }

    private void BeginExchange(UsdoExchange exchange, byte[] request)
    {
        // Asked here and nowhere before: an actor of the device's own refuses the work once the
        // device is disposed, and one it shares still does it.
        ThrowIfDisposed();
        if (!UsdoAvailable)
            throw new InvalidOperationException("The USDO service is available in NMT states pre-operational and operational only.");
        // §8.5.3.1: the session-ID changes from request to request. One that a transfer with the
        // same server still waits under is left out, so that a response finds its request. A
        // transfer with all servers is one with each of them: its session-ID is one that no
        // transfer waits under, and none begins under it while it waits.
        //
        // The session-ID of the request before is not among those a request can take, also when
        // nothing waits under it: taking it would not change the session-ID. So there are 255 to
        // choose from, and the refusal says that rather than that 256 are taken.
        byte session = _session;
        do
        {
            session++;
            if (session == _session)
            {
                throw new InvalidOperationException(exchange.Broadcast
                    ? "No session-ID is free for a USDO transfer with all servers: a transfer waits under each one but that of the request before, which a request does not repeat."
                    : $"No session-ID is free for a USDO transfer with node {exchange.Server:X2}h: each one but that of the request before is taken, and a request does not repeat that one.");
            }
        }
        while (exchange.Broadcast
            ? _sessionsInUse[session] != 0
            : _exchanges.ContainsKey(Key(exchange.Server, session)) || _exchanges.ContainsKey(Key(UsdoFrame.AllServers, session)));
        _session = session;
        exchange.Session = session;
        request[2] = session;
        _exchanges.Add(Key(exchange.Server, session), exchange);
        _sessionsInUse[session]++;
        Request(exchange, request);
    }

    // Sends a request of a transfer and begins the wait for its response. Each request has the
    // time-out for itself (§8.5.2.1.5), and what was held for the one before is not for this one.
    private void Request(UsdoExchange exchange, byte[] request)
    {
        exchange.Timer?.Dispose();
        exchange.Timer = null;
        exchange.Deadline = 0;
        exchange.NotBefore = 0;
        exchange.Held.Clear();
        Interlocked.Increment(ref _pending);
        _ = RequestAsync(exchange, request);
    }

    private static int Key(byte server, byte session) => server << 8 | session;

    private async Task RequestAsync(UsdoExchange exchange, byte[] request)
    {
        var sending = SendAsync(UsdoFrame.ClientBase + NodeId, request, _stop);
        await Ended(sending).ConfigureAwait(false);
        try
        {
            await _actor.PostAsync(() => RequestEnded(exchange, sending), CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The device was disposed while the request was on its way.
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private void RequestEnded(UsdoExchange exchange, Task<TxConfirmation> sending)
    {
        // Ended meanwhile, by a change of the NMT state or by its caller, or the device is gone.
        if (!Waiting(exchange) || Volatile.Read(ref _disposed) != 0) return;
        var result = sending.Status == TaskStatus.RanToCompletion ? sending.Result : default;
        var failed = sending.Status != TaskStatus.RanToCompletion ? sending.Exception?.GetBaseException() ?? new TaskCanceledException(sending)
            : result.Confirmed ? null
            : new CanOpenTransportException($"The USDO request was not confirmed: {result.FailureReason}.");
        // §8.5.2.1.5, §8.5.3.1: the time within which the client takes a response. It counts from
        // the instant the bus gives for the transmission, not from now: the answer of the bus
        // gets here some time after the request was on the bus, and a time-out counted from here
        // would take a response that was late for one in time. A confirmation without an instant
        // leaves nothing but now. A bus that did not confirm the request may give the instants
        // all the same, when its driver had taken the frame, and the window is the same then.
        var clock = _actor.TimeSource;
        long sent = result.HostTransmitTimestamp;
        if (sent > 0 || failed is null)
        {
            exchange.Deadline = TickMath.DueAt(sent > 0 ? sent : clock.GetTimestamp(), exchange.Timeout, clock.Frequency);
            // And nothing the bus took before it was handed the request answers that request: it
            // is left over from an earlier transfer with that server that had the session-ID.
            exchange.NotBefore = result.HostHandoffTimestamp;
        }
        // A response can be faster than the answer of the bus. The first that falls into the
        // window ends the transfer, as it would have when it arrived. Where the bus gave no
        // window, because it failed without an instant, a response that is here says by itself
        // that the request was on the bus.
        foreach (var (server, field, arrival) in exchange.Held)
        {
            if (exchange.Deadline != 0 && !InWindow(exchange, arrival)) continue;
            if (exchange.Broadcast)
            {
                // Each server's response counts, and the time for them runs on to its end. A
                // request the bus gave up on ends the transfer below, whatever has come.
                if (failed is null) Note(exchange, server, field);
                continue;
            }
            Take(exchange, field);
            return;
        }
        if (failed is not null)
        {
            End(exchange, failed);
            return;
        }
        // The request this deadline belongs to: one that is due after the transfer has gone on
        // to its next request is not that one's.
        long deadline = exchange.Deadline;
        exchange.Timer = _actor.ScheduleAt(deadline, () => OnUsdoDeadline(exchange, deadline));
    }

    // The time-out of a transfer is due. That ends the time for a response to arrive, and what
    // arrived within it may still be on its way to the device. It is brought in first, and the
    // transfer ends behind it unless it was among it.
    private void OnUsdoDeadline(UsdoExchange exchange, long deadline)
    {
        BringIn(() =>
        {
            if (!Waiting(exchange) || exchange.Deadline != deadline) return;
            if (exchange.Broadcast)
            {
                // §8.5.2.1.3: the client cannot know how many servers answer. The time for them
                // is over, and the transfer ends with what came. Nothing is sent (§8.5.3.1).
                End(exchange, UsdoData.None);
                return;
            }
            // §8.5.3.1 lets the client say so in unicast or be silent. It is silent for an
            // expedited transfer and tells the server of a segmented one, which the server
            // would hold otherwise.
            var failure = TimedOut(exchange);
            GiveUp(exchange, UsdoAbortCode.TimeOut);
            exchange.Done.TrySetException(failure);
        });
    }

    // Hands the actor what the bus holds for the device and has not been read yet: in the
    // subscription, or with the reader. What is to happen once that is handled comes behind it.
    // A time-out of the device uses this, so that it does not pass judgement on a frame that
    // arrived in time and that the device has only not got to.
    private void BringIn(Action then)
    {
        try
        {
            lock (_readGate)
            {
                while (_subscription.TryRead(out var received)) Deliver(received);
            }
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // On an actor the device shares, a time-out outlives the device, and the device can
            // be disposed while this runs. The subscription is gone then, and so is everybody
            // the time-out could matter to: its refusal is no failure of anyone.
        }
        finally
        {
            // Whatever else the subscription throws is its failure, and the actor reports it.
            // The time-out is handled all the same: nothing was taken within its time, and
            // nobody is left waiting for a device that reads no more. A device that is disposed
            // has ended what it had itself, and its actor may be gone with it.
            if (Volatile.Read(ref _disposed) == 0)
            {
                _actor.Post(() =>
                {
                    // Asked again: what was brought in is handled before this, and a handler
                    // of the application may have disposed the device on the way. Nothing is
                    // sent and nothing is ended for a device that is gone.
                    if (Volatile.Read(ref _disposed) == 0) then();
                });
            }
        }
    }

    private static TimeoutException TimedOut(UsdoExchange exchange) =>
        new($"No USDO response from node {exchange.Server:X2}h within {exchange.Timeout.TotalMilliseconds} ms.");

    // Whether a response can be the one to the request, by the instant the bus took it, which is
    // not the instant the device gets to it: not before the bus was handed the request, and not
    // after the time-out. A response without an instant cannot be told to be either.
    private static bool InWindow(UsdoExchange exchange, long arrival) =>
        arrival == 0 || (arrival >= exchange.NotBefore && arrival <= exchange.Deadline);

    private void OnUsdoResponse(byte server, byte[] field, long arrival)
    {
        // Destination, command specifier and session-ID: without them nothing says whose it is.
        // And nothing is taken, or aborted, for a device that was disposed while this was on its
        // way to it.
        if (Volatile.Read(ref _disposed) != 0 || field.Length < 3 || field[0] != NodeId) return;
        // No transfer with this server under this session-ID: a response that came too late, or
        // one to a request that was never made. That is every frame on 580h + the device's own
        // node-ID, its own response handed back by the bus: no transfer is with itself. And every
        // frame outside pre-operational and operational: the transfers ended when the device
        // left these states.
        // Or a transfer with all servers under this session-ID, of which the device itself is
        // none: its own server does not answer its own request (§8.5.3.1).
        if (!_exchanges.TryGetValue(Key(server, field[2]), out var exchange)
            && (server == NodeId || !_exchanges.TryGetValue(Key(UsdoFrame.AllServers, field[2]), out exchange)))
        {
            return;
        }
        // §8.5.3.3.10 Figure 28: the abort code is the seventh byte. An abort without it is not
        // the protocol, and the transfer goes on waiting.
        if (field[1] == UsdoFrame.Abort && field.Length <= UsdoFrame.Header) return;
        if (exchange.Deadline == 0)
        {
            // The bus has not confirmed the request yet, so it is not known when the request was
            // on the bus and which responses can be its own. They wait for that.
            exchange.Held.Add((server, field, arrival));
            return;
        }
        // Too late by the instant the bus took it, although the device got to it before it got
        // to the time-out; or from before the request, and so not its response.
        if (!InWindow(exchange, arrival)) return;
        if (exchange.Broadcast) Note(exchange, server, field);
        else Take(exchange, field);
    }

    // The response of one server to a transfer with all servers, in time. The transfer waits on
    // for the others.
    private void Note(UsdoExchange exchange, byte server, byte[] field)
    {
        // One answer per server: what a server sends under the session-ID after its response is
        // not a second response.
        if (!exchange.Answered.Add(server)) return;
        byte commandSpecifier = field[1];
        if (commandSpecifier == UsdoFrame.Abort)
        {
            // §8.5.2.1.3: a server that cannot carry the request out says so in unicast.
            exchange.Answers.Add(new UsdoBroadcastResponse(server, null, (UsdoAbortCode)field[6], abortedByServer: true));
            return;
        }
        var refused = commandSpecifier != (exchange.Upload ? UsdoFrame.UploadResponse : UsdoFrame.DownloadResponse)
            ? UsdoAbortCode.UnknownCommandSpecifier
            : Multiplexer(exchange, field)
                ?? (exchange.Upload && (field.Length < UsdoFrame.DataAt || field.Length < UsdoFrame.DataAt + field[7])
                    ? UsdoAbortCode.UnexpectedLength
                    : null);
        if (refused is { } code)
        {
            // What the client cannot take it aborts towards the server that sent it, in unicast
            // (§8.5.3.3.10), as it does for a transfer with that server alone.
            EmitUsdo(UsdoFrame.ClientBase + NodeId, UsdoFrame.AbortOf(server, exchange.Session, exchange.Index, exchange.SubIndex, code));
            exchange.Answers.Add(new UsdoBroadcastResponse(server, null, code, abortedByServer: false));
            return;
        }
        exchange.Answers.Add(new UsdoBroadcastResponse(server,
            exchange.Upload ? new UsdoData(field[6], field.AsSpan(UsdoFrame.DataAt, field[7]).ToArray()) : null, null, abortedByServer: false));
    }

    // A response to a transfer that waits, in time. It ends the transfer, one way or another.
    private void Take(UsdoExchange exchange, byte[] field)
    {
        byte commandSpecifier = field[1];
        if (commandSpecifier == UsdoFrame.Abort)
        {
            End(exchange, Aborted(exchange, (UsdoAbortCode)field[6], byServer: true));
            return;
        }
        var refused = exchange.Upload ? TakeUpload(exchange, commandSpecifier, field) : TakeDownload(exchange, commandSpecifier, field);
        if (refused is not { } code) return;
        // What the client cannot take it aborts towards the server (§8.5.3.3.10).
        EmitUsdo(UsdoFrame.ClientBase + NodeId, UsdoFrame.AbortOf(exchange.Server, exchange.Session, exchange.Index, exchange.SubIndex, code));
        End(exchange, Aborted(exchange, code, byServer: false));
    }

    // The response to a request of an upload: it ends the transfer, or the next segment is
    // requested, or the abort code says why the client cannot take it.
    private UsdoAbortCode? TakeUpload(UsdoExchange exchange, byte commandSpecifier, byte[] field)
    {
        if (!exchange.Segmented)
        {
            if (commandSpecifier is not (UsdoFrame.UploadResponse or UsdoFrame.UploadInitiateResponse))
                return UsdoAbortCode.UnknownCommandSpecifier;
            if (Multiplexer(exchange, field) is { } code) return code;
            if (commandSpecifier == UsdoFrame.UploadResponse)
            {
                if (field.Length < UsdoFrame.DataAt || field.Length < UsdoFrame.DataAt + field[7]) return UsdoAbortCode.UnexpectedLength;
                End(exchange, new UsdoData(field[6], field.AsSpan(UsdoFrame.DataAt, field[7]).ToArray()));
                return null;
            }
            // §8.5.3.3.6: the server carries the data in segments, and says first what is to come.
            if (field.Length < UsdoFrame.InitiateLength) return UsdoAbortCode.UnexpectedLength;
            exchange.Segmented = true;
            exchange.DataType = field[6];
            exchange.Size = UsdoFrame.Size(field);
            if (exchange.Size != UsdoFrame.UnknownSize && exchange.Size > (uint)Options.MaxUsdoTransferBytes) return UsdoAbortCode.OutOfMemory;
            Request(exchange, UsdoFrame.Segment(exchange.Server, UsdoFrame.UploadSegment, exchange.Session, exchange.Counter));
            return null;
        }
        switch (commandSpecifier)
        {
            case UsdoFrame.UploadSegmentResponse:
                // A segment that is not the last fills its frame.
                if (field.Length != UsdoFrame.Full) return UsdoAbortCode.UnexpectedLength;
                if (field[3] != exchange.Counter) return UsdoAbortCode.InvalidCounter;
                if (Received(exchange, field.AsSpan(UsdoFrame.SegmentAt)) is { } early) return early;
                exchange.Counter++;
                Request(exchange, UsdoFrame.Segment(exchange.Server, UsdoFrame.UploadSegment, exchange.Session, exchange.Counter));
                return null;
            case UsdoFrame.UploadEndResponse:
                if (field.Length < UsdoFrame.SegmentAt) return UsdoAbortCode.UnexpectedLength;
                if (!UsdoFrame.IsLastSegment(field)) return UsdoAbortCode.ProtocolError;
                if (Received(exchange, field.AsSpan(UsdoFrame.SegmentAt, field[3])) is { } late) return late;
                if (exchange.Size != UsdoFrame.UnknownSize && exchange.Buffer.Count != exchange.Size) return UsdoAbortCode.IncorrectDataSize;
                End(exchange, new UsdoData(exchange.DataType, exchange.Buffer.ToArray()));
                return null;
            default:
                return UsdoAbortCode.UnknownCommandSpecifier;
        }
    }

    private UsdoAbortCode? Received(UsdoExchange exchange, ReadOnlySpan<byte> data)
    {
        long length = (long)exchange.Buffer.Count + data.Length;
        if (exchange.Size != UsdoFrame.UnknownSize && length > exchange.Size) return UsdoAbortCode.IncorrectDataSize;
        if (length > Options.MaxUsdoTransferBytes) return UsdoAbortCode.OutOfMemory;
        exchange.Buffer.AddRange(data.ToArray());
        return null;
    }

    // The response to a request of a download.
    private UsdoAbortCode? TakeDownload(UsdoExchange exchange, byte commandSpecifier, byte[] field)
    {
        if (!exchange.Segmented)
        {
            if (commandSpecifier != UsdoFrame.DownloadResponse) return UsdoAbortCode.UnknownCommandSpecifier;
            if (Multiplexer(exchange, field) is { } code) return code;
            End(exchange, UsdoData.None);
            return null;
        }
        // §8.5.3.3.7: the initial request is confirmed, then each segment with its counter, then
        // the last.
        if (!exchange.Confirmed)
        {
            if (commandSpecifier != UsdoFrame.DownloadInitiateResponse) return UsdoAbortCode.UnknownCommandSpecifier;
            if (Multiplexer(exchange, field) is { } code) return code;
            exchange.Confirmed = true;
        }
        else if (!exchange.Last)
        {
            if (commandSpecifier != UsdoFrame.DownloadSegmentResponse) return UsdoAbortCode.UnknownCommandSpecifier;
            if (field.Length < UsdoFrame.SegmentAt) return UsdoAbortCode.UnexpectedLength;
            if (field[3] != exchange.Counter) return UsdoAbortCode.InvalidCounter;
            exchange.Counter++;
        }
        else
        {
            if (commandSpecifier != UsdoFrame.DownloadEndResponse) return UsdoAbortCode.UnknownCommandSpecifier;
            End(exchange, UsdoData.None);
            return null;
        }
        var next = exchange.Data.AsSpan(exchange.Offset);
        if (next.Length > UsdoFrame.SegmentData)
        {
            exchange.Offset += UsdoFrame.SegmentData;
            Request(exchange, UsdoFrame.Segment(exchange.Server, UsdoFrame.DownloadSegment, exchange.Session, exchange.Counter,
                next.Slice(0, UsdoFrame.SegmentData)));
            return null;
        }
        // The last segment says how many bytes it has instead of its counter.
        exchange.Offset = exchange.Data.Length;
        exchange.Last = true;
        Request(exchange, UsdoFrame.Segment(exchange.Server, UsdoFrame.DownloadEnd, exchange.Session, (byte)next.Length, next));
        return null;
    }

    private static UsdoAbortCode? Multiplexer(UsdoExchange exchange, byte[] field)
    {
        if (field.Length < UsdoFrame.Header) return UsdoAbortCode.UnexpectedLength;
        return UsdoFrame.Index(field) != exchange.Index || field[3] != exchange.SubIndex ? UsdoAbortCode.UnexpectedMultiplexer : null;
    }

    private static UsdoAbortException Aborted(UsdoExchange exchange, UsdoAbortCode code, bool byServer) =>
        new(exchange.Server, exchange.Index, exchange.SubIndex, code, byServer);

    private bool Waiting(UsdoExchange exchange) =>
        _exchanges.TryGetValue(Key(exchange.Server, exchange.Session), out var waiting) && ReferenceEquals(waiting, exchange);

    private void End(UsdoExchange exchange, UsdoData data)
    {
        Forget(exchange);
        exchange.Done.TrySetResult(data);
    }

    // Nothing to set for a transfer whose caller has gone, by its token or with the device.
    private void End(UsdoExchange exchange, Exception failure)
    {
        Forget(exchange);
        exchange.Done.TrySetException(failure);
    }

    // Whatever ended the transfer first has taken it out; whoever comes second changes nothing,
    // least of all for another transfer that has the session-ID by now.
    // The client ends a transfer on its own account. The server of a segmented one is told, so
    // that it does not hold the transfer and its data element until its own time-out.
    private void GiveUp(UsdoExchange exchange, UsdoAbortCode code)
    {
        if (!Waiting(exchange)) return;
        if (exchange.Segmented)
            EmitUsdo(UsdoFrame.ClientBase + NodeId, UsdoFrame.AbortOf(exchange.Server, exchange.Session, exchange.Index, exchange.SubIndex, code));
        Forget(exchange);
    }

    // Of a transfer that waits: whoever ends one has seen to that.
    private void Forget(UsdoExchange exchange)
    {
        exchange.Timer?.Dispose();
        _exchanges.Remove(Key(exchange.Server, exchange.Session));
        _sessionsInUse[exchange.Session]--;
    }

    // Test seam: the transfers that wait for a response.
    internal Task<int> UsdoWaitingForTestsAsync() => _actor.PostAsync(() => _exchanges.Count);

    // §5.4.5 Table 5: with the NMT state the service goes, and with it what waited for a response.
    private void EndExchanges()
    {
        if (_exchanges.Count == 0) return;
        var waiting = new UsdoExchange[_exchanges.Count];
        _exchanges.Values.CopyTo(waiting, 0);
        foreach (var exchange in waiting)
            End(exchange, new InvalidOperationException("The device left the NMT states in which the USDO service is available."));
    }

    // ---- Frames ----

    // A response or an abort: sent once. One the bus did not confirm is not sent again, and the
    // other side's time-out deals with it; what the bus threw instead goes to whoever listens.
    private void EmitUsdo(uint canId, byte[] field)
    {
        Interlocked.Increment(ref _pending);
        _ = UsdoSentAsync(canId, field);
    }

    private async Task UsdoSentAsync(uint canId, byte[] field)
    {
        var sending = SendAsync(canId, field, _stop);
        await Ended(sending).ConfigureAwait(false);
        try
        {
            if (sending.Status != TaskStatus.RanToCompletion)
                Report(sending.Exception?.GetBaseException() ?? new TaskCanceledException(sending));
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private sealed class UsdoExchange(byte server, ushort index, byte subIndex, TimeSpan timeout)
    {
        public byte Server { get; } = server;

        public ushort Index { get; } = index;

        public byte SubIndex { get; } = subIndex;

        // The time the server has for the response to each request of the transfer.
        public TimeSpan Timeout { get; } = timeout;

        public bool Upload { get; init; }

        public byte Session { get; set; }

        public IDisposable? Timer { get; set; }

        // The window of the response to the request that is out, in readings of the actor's
        // clock: not before the bus was handed the request, and not after the deadline. The
        // deadline is 0 until the bus has said when the request was on it.
        public long NotBefore { get; set; }

        public long Deadline { get; set; }

        // Responses that were here before the bus had answered for the request, in their order.
        public List<(byte Server, byte[] Field, long Arrival)> Held { get; } = new();

        // A transfer with all servers: who has answered, and the answers in the order they came.
        public bool Broadcast { get; } = server == UsdoFrame.AllServers;

        public HashSet<byte> Answered { get; } = new();

        public List<UsdoBroadcastResponse> Answers { get; } = new();

        // A segmented transfer: a download of more than an expedited transfer carries, from its
        // first request on, or an upload once the server has said that it answers in segments.
        public bool Segmented { get; set; }

        // The counter of the next segment: 0 for the first, and 0 again after 255.
        public byte Counter { get; set; }

        // A segmented download: the data, of which Offset bytes have gone out, whether the
        // server has confirmed the initial request, and whether the last segment is out.
        public byte[] Data { get; set; } = [];

        public int Offset { get; set; }

        public bool Confirmed { get; set; }

        public bool Last { get; set; }

        // A segmented upload: the data type and the size the server indicated, and what has
        // come in.
        public byte DataType { get; set; }

        public uint Size { get; set; }

        public List<byte> Buffer { get; } = new();

        public TaskCompletionSource<UsdoData> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
