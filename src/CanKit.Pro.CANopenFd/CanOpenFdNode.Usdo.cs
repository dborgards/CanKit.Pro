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

// USDO, CiA 1301 §8.5: the expedited transfers in unicast and the abort, as USDO server
// (FR-COFD-005) and as USDO client (FR-COFD-006).
internal sealed partial class CanOpenFdNode
{
    // Actor only. The transfers the device requested as client and that have not ended, by
    // server and session-ID.
    private readonly Dictionary<int, UsdoExchange> _exchanges = new();

    // Actor only. The session-ID of the request before this one.
    private byte _session;

    /// <inheritdoc />
    public ObjectDictionary ObjectDictionary { get; } = new();

    // §5.4.5 Table 5: USDO in pre-operational and operational.
    private bool UsdoAvailable => State is NmtState.PreOperational or NmtState.Operational;

    // ---- Server ----

    private void OnUsdoRequest(byte client, byte[] field)
    {
        // A frame on 600h + the device's own node-ID is its own request, handed back by the bus,
        // or another device with its node-ID (§8.5.3.1). Neither is a request to this server.
        if (!UsdoAvailable || client == NodeId || Volatile.Read(ref _disposed) != 0) return;
        // A data field without destination and command specifier is not the protocol. 00h, all
        // servers, is the broadcast, which this device does not serve yet.
        if (field.Length < 2 || field[0] != NodeId) return;
        byte commandSpecifier = field[1];
        // An expedited transfer is over with its response: there is nothing of it left to abort.
        if (commandSpecifier == UsdoFrame.Abort) return;
        byte session = field.Length > 2 ? field[2] : (byte)0;
        // §8.5.3.3.10: index and sub-index 0 where the device cannot tell them.
        bool addressed = field.Length >= UsdoFrame.Header;
        ushort index = addressed ? UsdoFrame.Index(field) : (ushort)0;
        byte subIndex = addressed ? field[3] : (byte)0;
        var refused = commandSpecifier switch
        {
            UsdoFrame.UploadRequest => addressed ? Upload(client, session, index, subIndex) : UsdoAbortCode.UnexpectedLength,
            UsdoFrame.DownloadRequest => addressed ? Download(field, client, session, index, subIndex) : UsdoAbortCode.UnexpectedLength,
            _ => UsdoAbortCode.UnknownCommandSpecifier,
        };
        if (refused is { } code)
            EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.AbortOf(client, session, index, subIndex, code));
    }

    // §8.5.3.3.2. The abort code, or null when the response went out.
    private UsdoAbortCode? Upload(byte client, byte session, ushort index, byte subIndex)
    {
        if (!ObjectDictionary.TryGet(index, subIndex, out var entry)) return Missing(index);
        if ((entry.Access & OdAccess.ReadOnly) == 0) return UsdoAbortCode.ReadOfWriteOnly;
        var data = entry.GetRawValue();
        // More than an expedited transfer carries is a segmented one, which the device does not
        // serve yet.
        if (data.Length > UsdoFrame.MaxExpedited) return UsdoAbortCode.NoTransferToApplication;
        EmitUsdo(UsdoFrame.ServerBase + NodeId,
            UsdoFrame.WithData(client, UsdoFrame.UploadResponse, session, index, subIndex, UsdoFrame.DataType(entry.DataType), data));
        return null;
    }

    // §8.5.3.3.3.
    private UsdoAbortCode? Download(byte[] field, byte client, byte session, ushort index, byte subIndex)
    {
        // The data type, the size, and as many bytes as the size says. What follows is padding.
        if (field.Length < UsdoFrame.DataAt || field.Length < UsdoFrame.DataAt + field[7]) return UsdoAbortCode.UnexpectedLength;
        byte dataType = field[6];
        var value = field.AsSpan(UsdoFrame.DataAt, field[7]).ToArray();
        // One transaction of the dictionary: the data element the request is verified against is
        // the one the value is stored in. The application may replace an element while the
        // device runs, and between a verification and a store of their own the value would go
        // into an element that nobody verified it against (Bugbot and Codex on #805).
        UsdoAbortCode? refused = null;
        ObjectDictionary.Transaction(() => refused = Store(index, subIndex, dataType, value));
        if (refused is null)
            EmitUsdo(UsdoFrame.ServerBase + NodeId, UsdoFrame.Request(client, UsdoFrame.DownloadResponse, session, index, subIndex));
        return refused;
    }

    // What §8.5.2.3.3 has the server verify, and the write. Inside a transaction of the dictionary.
    private UsdoAbortCode? Store(ushort index, byte subIndex, byte dataType, byte[] value)
    {
        if (!ObjectDictionary.TryGet(index, subIndex, out var entry)) return Missing(index);
        if ((entry.Access & OdAccess.WriteOnly) == 0) return UsdoAbortCode.WriteOfReadOnly;
        // 00h indicates no data type, and there is nothing to verify then.
        if (dataType != 0 && dataType != UsdoFrame.DataType(entry.DataType)) return UsdoAbortCode.DataTypeMismatch;
        int fixedSize = OdEntryLayout.FixedSize(entry.DataType);
        if (fixedSize > 0 && value.Length != fixedSize) return UsdoAbortCode.IncorrectDataSize;
        ObjectDictionary.WriteRaw(index, subIndex, value);
        return null;
    }

    private UsdoAbortCode Missing(ushort index) =>
        ObjectDictionary.ContainsIndex(index) ? UsdoAbortCode.SubIndexDoesNotExist : UsdoAbortCode.ObjectDoesNotExist;

    // ---- Client ----

    /// <inheritdoc />
    public Task<UsdoData> UsdoUploadAsync(byte nodeId, ushort index, byte subIndex, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var exchange = new UsdoExchange(Server(nodeId), UsdoFrame.UploadResponse, index, subIndex);
        return ExchangeAsync(exchange, UsdoFrame.Request(nodeId, UsdoFrame.UploadRequest, 0, index, subIndex),
            ResponseTimeout(timeout), cancellationToken);
    }

    /// <inheritdoc />
    public Task UsdoDownloadAsync(byte nodeId, ushort index, byte subIndex, ReadOnlyMemory<byte> data, OdDataType? dataType = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (data.Length > UsdoFrame.MaxExpedited)
            throw new ArgumentException("An expedited transfer carries up to 56 bytes, and the device requests no segmented transfer yet.", nameof(data));
        var exchange = new UsdoExchange(Server(nodeId), UsdoFrame.DownloadResponse, index, subIndex);
        return ExchangeAsync(exchange,
            UsdoFrame.WithData(nodeId, UsdoFrame.DownloadRequest, 0, index, subIndex, dataType is { } type ? UsdoFrame.DataType(type) : (byte)0, data.Span),
            ResponseTimeout(timeout), cancellationToken);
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

    private async Task<UsdoData> ExchangeAsync(UsdoExchange exchange, byte[] request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _actor.PostAsync(() => BeginExchange(exchange, request, timeout), cancellationToken).ConfigureAwait(false);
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
            // The caller gave up. The transfer is not aborted on the bus for it: an expedited
            // transfer is over for the server with its response. The client forgets it, and a
            // response that still comes finds no transfer, as one that came too late.
            _actor.Post(() => Forget(exchange));
            throw;
        }
    }

    private void BeginExchange(UsdoExchange exchange, byte[] request, TimeSpan timeout)
    {
        // Asked here and nowhere before: an actor of the device's own refuses the work once the
        // device is disposed, and one it shares still does it.
        ThrowIfDisposed();
        if (!UsdoAvailable)
            throw new InvalidOperationException("The USDO service is available in NMT states pre-operational and operational only.");
        // §8.5.3.1: the session-ID changes from request to request. One that a transfer with the
        // same server still waits under is left out, so that a response finds its request.
        byte session = _session;
        do
        {
            session++;
            if (session == _session)
                throw new InvalidOperationException($"256 USDO transfers with node {exchange.Server:X2}h are waiting for their response.");
        }
        while (_exchanges.ContainsKey(Key(exchange.Server, session)));
        _session = session;
        exchange.Session = session;
        request[2] = session;
        _exchanges.Add(Key(exchange.Server, session), exchange);
        Interlocked.Increment(ref _pending);
        _ = RequestAsync(exchange, request, timeout);
    }

    private static int Key(byte server, byte session) => server << 8 | session;

    private async Task RequestAsync(UsdoExchange exchange, byte[] request, TimeSpan timeout)
    {
        var sending = SendAsync(UsdoFrame.ClientBase + NodeId, request, _stop);
        await Ended(sending).ConfigureAwait(false);
        try
        {
            await _actor.PostAsync(() => RequestEnded(exchange, sending, timeout), CancellationToken.None).ConfigureAwait(false);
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

    private void RequestEnded(UsdoExchange exchange, Task<TxConfirmation> sending, TimeSpan timeout)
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
            exchange.Deadline = TickMath.DueAt(sent > 0 ? sent : clock.GetTimestamp(), timeout, clock.Frequency);
            // And nothing the bus took before it was handed the request answers that request: it
            // is left over from an earlier transfer with that server that had the session-ID.
            exchange.NotBefore = result.HostHandoffTimestamp;
        }
        // A response can be faster than the answer of the bus. The first that falls into the
        // window ends the transfer, as it would have when it arrived. Where the bus gave no
        // window, because it failed without an instant, a response that is here says by itself
        // that the request was on the bus.
        foreach (var (field, arrival) in exchange.Held)
        {
            if (exchange.Deadline != 0 && !InWindow(exchange, arrival)) continue;
            Take(exchange, field);
            return;
        }
        if (failed is not null)
        {
            End(exchange, failed);
            return;
        }
        exchange.Timer = _actor.ScheduleAt(exchange.Deadline, () => OnUsdoDeadline(exchange, timeout));
    }

    // The time-out of a transfer is due. That ends the time for a response to arrive, and what
    // arrived within it may still be on its way to the device: in the subscription, or with the
    // reader. It is brought in first, and the transfer ends behind it unless it was among it.
    private void OnUsdoDeadline(UsdoExchange exchange, TimeSpan timeout)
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
            // On an actor the device shares, the time-out of a transfer outlives the device, and
            // the device can be disposed while this runs. The subscription is gone then, and so
            // is everybody the transfer could be ended for: its refusal is no failure of anyone.
        }
        finally
        {
            // Whatever else the subscription throws is its failure, and the actor reports it.
            // The transfer times out all the same: nothing was taken for it within its time,
            // and its caller is not left waiting for a device that reads no more. A device that
            // is disposed has ended its transfers itself, and its actor may be gone with it.
            if (Volatile.Read(ref _disposed) == 0)
            {
                _actor.Post(() =>
                {
                    if (Waiting(exchange)) End(exchange, TimedOut(exchange, timeout));
                });
            }
        }
    }

    private static TimeoutException TimedOut(UsdoExchange exchange, TimeSpan timeout) =>
        new($"No USDO response from node {exchange.Server:X2}h within {timeout.TotalMilliseconds} ms.");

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
        if (!_exchanges.TryGetValue(Key(server, field[2]), out var exchange)) return;
        // §8.5.3.3.10 Figure 28: the abort code is the seventh byte. An abort without it is not
        // the protocol, and the transfer goes on waiting.
        if (field[1] == UsdoFrame.Abort && field.Length <= UsdoFrame.Header) return;
        if (exchange.Deadline == 0)
        {
            // The bus has not confirmed the request yet, so it is not known when the request was
            // on the bus and which responses can be its own. They wait for that.
            exchange.Held.Add((field, arrival));
            return;
        }
        // Too late by the instant the bus took it, although the device got to it before it got
        // to the time-out; or from before the request, and so not its response.
        if (!InWindow(exchange, arrival)) return;
        Take(exchange, field);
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
        if (Refused(exchange, commandSpecifier, field) is { } code)
        {
            // The client ends the transfer and tells the server why (§8.5.2.1.2).
            EmitUsdo(UsdoFrame.ClientBase + NodeId, UsdoFrame.AbortOf(exchange.Server, exchange.Session, exchange.Index, exchange.SubIndex, code));
            End(exchange, Aborted(exchange, code, byServer: false));
            return;
        }
        End(exchange, commandSpecifier == UsdoFrame.UploadResponse
            ? new UsdoData(field[6], field.AsSpan(UsdoFrame.DataAt, field[7]).ToArray())
            : UsdoData.None);
    }

    // What is wrong with a response, or null.
    private static UsdoAbortCode? Refused(UsdoExchange exchange, byte commandSpecifier, byte[] field)
    {
        // Another response than the one to this request, a segmented upload among them, which the
        // device does not take yet.
        if (commandSpecifier != exchange.Expected) return UsdoAbortCode.UnknownCommandSpecifier;
        if (field.Length < UsdoFrame.Header) return UsdoAbortCode.UnexpectedLength;
        if (UsdoFrame.Index(field) != exchange.Index || field[3] != exchange.SubIndex) return UsdoAbortCode.UnexpectedMultiplexer;
        if (commandSpecifier == UsdoFrame.DownloadResponse) return null;
        // An upload: the data type, the size, and as many bytes as the size says.
        return field.Length < UsdoFrame.DataAt || field.Length < UsdoFrame.DataAt + field[7] ? UsdoAbortCode.UnexpectedLength : null;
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
    private void Forget(UsdoExchange exchange)
    {
        if (!Waiting(exchange)) return;
        exchange.Timer?.Dispose();
        _exchanges.Remove(Key(exchange.Server, exchange.Session));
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

    private sealed class UsdoExchange(byte server, byte expected, ushort index, byte subIndex)
    {
        public byte Server { get; } = server;

        // The command specifier of the response that ends the transfer.
        public byte Expected { get; } = expected;

        public ushort Index { get; } = index;

        public byte SubIndex { get; } = subIndex;

        public byte Session { get; set; }

        public IDisposable? Timer { get; set; }

        // The window a response has to fall into, on the actor's clock: from the instant the bus
        // was handed the request to the end of the time-out. Known once the bus has confirmed
        // the request; the deadline is zero until then.
        public long NotBefore { get; set; }

        public long Deadline { get; set; }

        // The responses that arrived before that, each with the instant the bus took it.
        public List<(byte[] Field, long Arrival)> Held { get; } = new();

        public TaskCompletionSource<UsdoData> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
