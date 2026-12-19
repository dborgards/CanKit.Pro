using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.Addressing;
using CanKit.Pro.RawCan;
using CanKit.Pro.Reliability;

namespace CanKit.Pro.J1939Tp;

/// <summary>
/// Actor-driven <see cref="IJ1939TpChannel"/> that composes on top of the CanKit.Pro L2
/// services: <see cref="ICanBusService"/> for RX demux and TX confirmation,
/// <see cref="IProtocolActor"/> for single-writer per-session state, and
/// <see cref="DeadlineScheduler"/> for the J1939-21 §5.10.2.4 timers T1..T4 and the BAM packet spacing (SRS
/// FR-TP-032/034).
///
/// <para>
/// Session keying follows what the wire can actually distinguish, not just what an initiator
/// might wish for. J1939-21 §5.10.3 explicitly restricts a receiver to a single active TP.CM
/// connection per (source, destination) pair and treats BAM as a per-source broadcast: a
/// second concurrent connection of the same kind from the same peer is a protocol error to be
/// refused (RTS → Abort, code 1/7), and a new BAM from the same source aborts the previous
/// one per §5.10.3 and faults a blocked receive before the replacement is installed.
/// TP.DT frames carry no PGN, so we
/// literally cannot demultiplex two overlapping RX sessions from one source even if we wanted
/// to -- the DT frame's only routing keys are (SA, DA), and DA==0xFF vs SA distinguishes
/// broadcast (BAM) from directed (CM). We therefore key <see cref="_rxSessions"/> on
/// <c>(source address, kind)</c>: at most one BAM and one CM RX session per peer at any time.
/// </para>
/// <para>
/// TX sessions are keyed by <c>(destination address, PGN)</c>, and at most one runs per
/// destination at a time: TP.DT carries no PGN, so a receiver could not tell two sessions from us
/// apart, and §5.10.3 allows one CM connection per (SA, DA) pair and one BAM per source (#32).
/// A send to a busy destination waits in <see cref="_txQueues"/>; a second send for a key already
/// pending is refused. Sessions to different destinations -- and with them TP.CM to several
/// peers alongside one BAM -- run in parallel without interfering (FR-TP-034/035).
/// </para>
/// </summary>
internal sealed class J1939TpChannel : IJ1939TpChannel
{
    private readonly ICanBusService _service;
    private readonly bool _ownsService;
    private readonly byte _sourceAddress;
    private readonly J1939TpOptions _options;

    private readonly ProtocolActor _actor;
    private readonly bool _ownsActor;
    private readonly DeadlineScheduler _deadlines;
    private readonly ISubscription _subscription;
    private readonly Task _readerTask;
    private readonly CancellationTokenSource _readerCts = new();

    // Bounded receive inbox for consumers. Drop-oldest so a stalled reader never stalls the RX
    // state machine (mirrors the L2 subscription policy). Items are either a fully reassembled
    // datagram or a reassembly-abort fault (bad DT SN / T1·T2 timeout / peer Abort /
    // a new BAM replacing the previous one per J1939-21 §5.10.3) so a blocked
    // ReceiveAsync completes instead of hanging — the FailTx analogue on the RX side (mirrors
    // IsoTpChannel.AbortRx).
    private readonly Channel<RxInboxItem> _pduInbox;

    // BackgroundExceptionOccurred goes out through this, on the thread pool and in order, never
    // on the actor's loop (#356, T-2).
    private readonly BackgroundExceptionDispatcher _backgroundReports = new();

    // Per-session state -- keyed differently for TX and RX because the two directions have
    // different identifiers on the wire (TX is per-destination, RX is per-source). Both maps are
    // only ever touched from the actor loop, so no lock is needed.
    private readonly Dictionary<TxSessionKey, TxSession> _txSessions = new();
    // Sends waiting for a destination whose session slot is busy (#32). TP.DT carries no PGN, so
    // two sessions to one destination would interleave frames a receiver cannot tell apart --
    // J1939-21 has one BAM per source at a time and one CM connection per (SA, DA) pair. The
    // queue is what makes IJ1939TpChannel's "one PDU at a time per destination" true.
    private readonly Dictionary<byte, LinkedList<PendingTx>> _txQueues = new();
    // The queued entry of each waiting send, so a cancelled one is unlinked in O(1) and the head
    // leaves in O(1): a list would shift every remaining entry per send drained (#204).
    private readonly Dictionary<TxCompletion, LinkedListNode<PendingTx>> _queuedNodes = new();
    private readonly Dictionary<RxSessionKey, RxSession> _rxSessions = new();
    // Cancelled CM sends, by destination. Their Connection Abort waits for the RTS to settle
    // if necessary, and the destination stays taken until that abort has been handed to the
    // service. This also orders a successor's RTS behind the abort when the cancelled RTS
    // was already confirmed or answered by the peer (#356, T-7). Actor-loop state.
    private readonly Dictionary<byte, TxSession> _abortsAwaitingRts = new();

    // Sends admitted per destination and not yet completed: posted to the actor and not yet run,
    // waiting in _txQueues, or on the wire. Unlike the maps above this is touched from callers'
    // threads, under _admissionLock, because the limit has to hold before a send is posted (#204):
    // the mailbox is unbounded and holds each pending send's whole PDU.
    private readonly object _admissionLock = new();
    private readonly Dictionary<byte, int> _admitted = new();
    // The (destination, PGN) of every admitted send, so a duplicate is told from a full
    // destination at the call: one send per key is pending at a time, as before the limit.
    private readonly HashSet<TxSessionKey> _admittedKeys = new();

    private int _disposed;

    // Null unless a J1939 node owns the channel; see the constructor.
    private readonly Func<bool>? _sourceAddressHeld;

    /// <summary>
    /// How long <see cref="Dispose"/> waits for a borrowed actor to run the session cleanup
    /// before it returns without it. Two seconds; a test seam, not an option (#362).
    /// </summary>
    /// <remarks>
    /// A test that asserts Dispose <em>waits</em> for a busy borrowed actor needs the actor to
    /// get round to the cleanup inside this budget, and on a loaded runner a fixed two seconds is
    /// a margin the host can eat. Setting it to <see cref="Timeout.InfiniteTimeSpan"/> takes the
    /// budget out of that assertion; the budget's own behaviour keeps its own test.
    /// </remarks>
    internal TimeSpan CleanupBudget { get; init; } = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public byte SourceAddress => _sourceAddress;

    /// <inheritdoc />
    public J1939TpOptions Options => _options;

    /// <inheritdoc />
    public event EventHandler<J1939TpDatagram>? DatagramReceived;

    /// <inheritdoc />
    public event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>
    /// Builds a channel on <paramref name="service"/>. A null <paramref name="actor"/> -- the only
    /// value production passes -- makes the channel create and own its own loop; an injected one
    /// stays the caller's to dispose.
    /// </summary>
    /// <remarks>
    /// A seam for tests, not a feature: substituting a loop built on a hand-driven monotonic
    /// source is what lets T1..T4 and the BAM packet spacing be asserted without measuring
    /// wall-clock gaps on a shared runner (#171). Every one of those intervals is armed through
    /// <see cref="IProtocolActor.Schedule"/> or the <see cref="DeadlineScheduler"/> built on this
    /// actor, and the clock is that actor's time source. The channel does not take one of its
    /// own, so the loop and the timers cannot be given
    /// different clocks -- the same rule <c>J1939NodeImpl</c> follows.
    /// <para>
    /// <paramref name="sourceAddressHeld"/> is how a J1939 node that owns the channel tells it,
    /// on this loop, whether the node still holds <paramref name="sourceAddress"/>. Null -- what
    /// <see cref="J1939Tp.Open(ICanBusService, byte, J1939TpOptions?, bool)"/> passes -- means
    /// the address is the caller's for the channel's lifetime. A node loses its address on its own
    /// loop and retires the channel only after that, so between the two the channel still carries
    /// the lost address and its own <c>Dispose</c> has not happened yet: a session started there
    /// would go out under the address of the peer that won it (#347). The predicate is read where
    /// a session starts, the only point that is ordered with the node's loss: it reads the node's
    /// address before or after the loss cleared it, and either the session began while the address
    /// was held, or it is refused.
    /// </para>
    /// <para>
    /// <paramref name="ownsActor"/> hands an injected <paramref name="actor"/> to the channel to
    /// dispose, as the one it creates for itself: a seam for a test that needs the channel's own
    /// disposal of its actor on a loop with a short shutdown bound (#421).
    /// </para>
    /// </remarks>
    internal J1939TpChannel(ICanBusService service, byte sourceAddress, J1939TpOptions options, bool ownsService,
        ProtocolActor? actor = null, Func<bool>? sourceAddressHeld = null, bool ownsActor = false)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        if (sourceAddress == J1939Pgn.GlobalAddress)
            throw new ArgumentOutOfRangeException(nameof(sourceAddress),
                "J1939 source address 0xFF (global) is not a valid channel identity.");
        _sourceAddress = sourceAddress;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _ownsService = ownsService;
        _sourceAddressHeld = sourceAddressHeld;

        var inboxOptions = new BoundedChannelOptions(Math.Max(1, _options.ReceiveBufferCapacity))
        {
            SingleReader = false,
            SingleWriter = true, // written only from the actor loop
            FullMode = BoundedChannelFullMode.DropOldest,
        };
        _pduInbox = Channel.CreateBounded<RxInboxItem>(inboxOptions);

        _ownsActor = actor is null || ownsActor;
        _actor = actor ?? new ProtocolActor();
        _actor.BackgroundExceptionOccurred += OnActorBackgroundException;
        _deadlines = new DeadlineScheduler(_actor);

        try
        {
            // Subscribe to every 29-bit ID whose PF byte identifies TP.CM (0xEC) or TP.DT (0xEB)
            // -- both PDU1 formats, so PS is the destination address; we filter by destination
            // (global 0xFF or our own SA) at the actor. Two mask filters cover both PFs; anything
            // else on the bus is skipped by the demux without ever reaching us.
            var tpCmFilter = CanIdFilter.Mask(
                accCode: J1939Pgn.TpCm << 8,      // PF = 0xEC in bits 23..16 of the 29-bit ID
                accMask: 0x00FF0000u,
                idType: CanFilterIDType.Extend);
            var tpDtFilter = CanIdFilter.Mask(
                accCode: J1939Pgn.TpDt << 8,      // PF = 0xEB in bits 23..16
                accMask: 0x00FF0000u,
                idType: CanFilterIDType.Extend);
            // Echoes are asked for on purpose. `IsEcho` says "this HOST transmitted it", not
            // "this CHANNEL transmitted it", and J1939Tp.Open documents that several channels
            // with different source addresses may share one service. Filtering on the host bit
            // would therefore drop a sibling channel's BAM and connection-mode traffic, which is
            // genuine peer traffic from this channel's point of view.
            //
            // The instance-level test is the source-address check in RunReaderAsync, which
            // rejects only this channel's own SA. That check is now load-bearing twice over: for
            // adapters that echo without flagging, and for telling a sibling apart from ourselves
            // on adapters that do flag.
            _subscription = _service.Subscribe(
                f => tpCmFilter.Matches(f.Frame) || tpDtFilter.Matches(f.Frame),
                includeEcho: true);
        }
        catch
        {
            // Unsubscribe only after an owned actor's Dispose, as Dispose does (#414, #437): that
            // is where the actor reports a callback that outlived its shutdown bound.
            if (_ownsActor) _actor.Dispose();
            _actor.BackgroundExceptionOccurred -= OnActorBackgroundException;
            throw;
        }

        _readerTask = Task.Run(RunReaderAsync);
    }

    /// <inheritdoc />
    public Task SendBamAsync(uint pgn, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateSendPayload(pgn, payload.Length);

        var key = new TxSessionKey(J1939Pgn.GlobalAddress, pgn);

        return Admit(key, payload, cancellationToken, isCm: false);
    }

    /// <inheritdoc />
    public Task SendCmAsync(uint pgn, byte destinationAddress, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (destinationAddress == J1939Pgn.GlobalAddress)
            throw new ArgumentOutOfRangeException(nameof(destinationAddress),
                "TP.CM requires a specific destination address; use SendBamAsync for broadcasts.");
        // The reader drops every frame from this channel's own source address (RunReaderAsync),
        // so a session with itself could never be answered and would only end on T3 (#356).
        if (destinationAddress == _sourceAddress)
            throw new ArgumentOutOfRangeException(nameof(destinationAddress), destinationAddress,
                $"TP.CM to the channel's own source address 0x{_sourceAddress:X2} can never be answered.");
        ValidateSendPayload(pgn, payload.Length);

        var key = new TxSessionKey(destinationAddress, pgn);

        return Admit(key, payload, cancellationToken, isCm: true);
    }

    /// <summary>
    /// Admits a send: reserves one of the destination's slots (the send on the wire plus
    /// <see cref="J1939TpOptions.MaxQueuedSendsPerDestination"/> waiting ones) before anything is
    /// posted, so a producer outrunning the actor is refused at the call instead of piling up in
    /// the mailbox (#204). The slot is given back when the send's task completes, however it does.
    /// The payload is copied only once the slot is reserved: a rejected send, which is what a
    /// producer outrunning a stalled destination makes in bulk, allocates no PDU.
    /// </summary>
    private Task Admit(TxSessionKey key, ReadOnlyMemory<byte> payload, CancellationToken ct, bool isCm)
    {
        // A token that is already canceled is the caller's answer before there is anything to
        // admit: it must not be reported as a rejection, nor reserve a slot and copy a PDU only
        // to have the actor undo both.
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
        byte destination = key.DestinationAddress;
        long limit = (long)_options.MaxQueuedSendsPerDestination + 1; // int.MaxValue + 1 must not wrap
        int admitted;
        bool duplicate;
        lock (_admissionLock)
        {
            // A duplicate is a caller's programming conflict, not queue pressure, so it is
            // decided first and keeps its established error however full the destination is.
            duplicate = _admittedKeys.Contains(key);
            _admitted.TryGetValue(destination, out admitted);
            if (!duplicate && admitted < limit)
            {
                _admitted[destination] = admitted + 1;
                _admittedKeys.Add(key);
            }
        }
        if (duplicate)
        {
            return Task.FromException(new InvalidOperationException(
                $"A J1939-TP {(isCm ? "TP.CM" : "TP.BAM")} session for destination 0x{destination:X2} PGN 0x{key.Pgn:X} is already in flight."));
        }
        if (admitted >= limit)
        {
            return Task.FromException(new J1939TpSendRejectedException(
                $"J1939-TP send to destination 0x{destination:X2} PGN 0x{key.Pgn:X} rejected: " +
                $"{admitted} sends to it are already pending (on the wire, waiting or not yet started); " +
                $"MaxQueuedSendsPerDestination = {_options.MaxQueuedSendsPerDestination}."));
        }
        var tcs = new TxCompletion(_admissionLock, () => ReleaseSlot(key));
        try
        {
            // Everything from here on can throw (a token whose source is disposed, a disposed
            // actor); the slot is reserved, so any failure gives it back.
            var pdu = payload.ToArray();
            RegisterCancellation(tcs, ct, key);
            _actor.Post(() => BeginTxOnLoop(key, pdu, tcs, isCm));
        }
        catch
        {
            tcs.TrySetCanceled(); // gives the slot back; the caller gets the exception, not a task
            throw;
        }
        return tcs.Task;
    }

    private static void ValidateSendPayload(uint pgn, int payloadLength)
    {
        if (pgn > J1939Pgn.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(pgn), pgn, "PGN must fit in 18 bits.");
        // A PDU1 PGN's low byte is 0 (SAE J1939-21); the destination is the address argument,
        // and a value with the byte set is not a PGN -- as J1939Id.ComposePgn refuses it (#55,
        // #58). Refused here rather than normalised, so the session is keyed on what the peer
        // will name in its CTS and EndOfMsgAck.
        if (((pgn >> 8) & 0xFF) < 240 && (pgn & 0xFF) != 0)
            throw new ArgumentOutOfRangeException(nameof(pgn), pgn,
                "A PDU1 PGN (PDU Format < 240) has a low byte of 0; the destination address is a separate argument.");
        if (payloadLength < J1939TpFrames.MinTpPayloadLength || payloadLength > J1939TpFrames.MaxTpPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payloadLength), payloadLength,
                $"J1939-TP payload length must be in [{J1939TpFrames.MinTpPayloadLength}, {J1939TpFrames.MaxTpPayloadLength}] bytes.");
    }

    private void RegisterCancellation(TxCompletion tcs, CancellationToken ct, TxSessionKey key)
    {
        if (!ct.CanBeCanceled) return;
        // Hop cancellation onto the actor so we clean up the session state under the single-writer
        // discipline (rather than racing the actor from whatever thread cancels the token).
        var registration = ct.Register(static state =>
        {
            var (self, k, t, token) = ((J1939TpChannel, TxSessionKey, TxCompletion, CancellationToken))state!;
            try
            {
                self._actor.Post(() => self.CancelTxOnLoop(k, t, token));
            }
            catch (ObjectDisposedException)
            {
                t.TrySetCanceled(token);
            }
        }, (this, key, tcs, ct));
        // Released when the send completes, whichever way: with an application-wide shutdown
        // token the registration would otherwise outlive every send it was made for, and the
        // token's list would grow by one per multi-frame send for the life of the process
        // (#36). ClaimAddressAsync in CanKit.Pro.J1939 already does this.
        _ = tcs.Task.ContinueWith(static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
            registration, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Actor-loop handler for a caller canceling an in-flight (or not-yet-started) TX. If a CM
    /// session was already opened with the peer (RTS / DTs on the wire), emit a TP.CM Connection
    /// Abort so the peer does not keep waiting on T1/T2/T3. BAM has no abort channel.
    /// </summary>
    private void CancelTxOnLoop(TxSessionKey key, TxCompletion tcs, CancellationToken token)
    {
        if (_txSessions.TryGetValue(key, out var session) && ReferenceEquals(session.Tcs, tcs))
        {
            session.Deadline?.Dispose();
            session.Deadline = null;
            if (session.IsCm)
            {
                // Every control frame goes out from its own pool work item: the Abort must wait
                // for an unsettled RTS, and a successor's RTS must wait for this Abort's hand-off.
                // Keep the destination occupied through that hand-off even when the original
                // RTS was already confirmed or answered. The caller's cancellation completes now.
                tcs.TrySetCanceled(token);
                _txSessions.Remove(key);
                session.AbortAwaitingRts = true;
                _abortsAwaitingRts[key.DestinationAddress] = session;
                if (session.RtsSettled) OnRtsSettled(session);
                return;
            }
            // Complete with the caller's token (do not go through TxSession.Cancel, which would
            // TrySetCanceled() without the token and win the race against this call).
            tcs.TrySetCanceled(token);
            EndTx(key);
            return;
        }
        // Not on the wire yet: still queued behind another session to the same destination, or
        // never started. Either way the caller's token decides. A queued entry is removed on the
        // spot (#204), so it stops holding its PDU and stops counting against
        // MaxQueuedSendsPerDestination; cancel-then-resend cannot pile entries up.
        RemoveQueued(tcs);
        tcs.TrySetCanceled(token);
    }

    private byte[] CancelAbort(TxSessionKey key)
        => J1939TpFrames.BuildAbort(J1939TpAbortReason.NoResourcesAvailable, key.Pgn, SentRole(J1939TpAbortRole.Originator));

    /// <summary>
    /// The RTS of <paramref name="session"/> has been confirmed, or has failed: either way it is
    /// no longer on its way to the driver. An abort that waited for it goes out now, and the
    /// destination goes to the next send queued for it once the abort has been handed to the
    /// service: each frame reaches the service from its own pool work item, so starting that send
    /// in this step could hand its RTS over first (Codex on #390).
    /// </summary>
    private void OnRtsSettled(TxSession session)
    {
        session.RtsSettled = true;
        if (!session.AbortAwaitingRts) return;
        session.AbortAwaitingRts = false;
        SendTpCm(CancelAbort(session.Key), destinationAddress: session.Key.DestinationAddress,
            onHandedOff: () => ReleaseAbortedDestination(session));
    }

    private void ReleaseAbortedDestination(TxSession session)
    {
        byte destination = session.Key.DestinationAddress;
        _abortsAwaitingRts.Remove(destination);
        StartNextQueued(destination);
    }

    /// <inheritdoc />
    public async Task<J1939TpDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (await _pduInbox.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_pduInbox.Reader.TryRead(out var item))
                return UnwrapInboxItem(item);
        }
        throw new InvalidOperationException("Channel is disposed; no more datagrams will arrive.");
    }

    /// <inheritdoc />
    public IAsyncEnumerable<J1939TpDatagram> ReceiveAllAsync(CancellationToken cancellationToken = default)
        => ReadAllAsync(static (datagram, _) => datagram, cancellationToken);

    // Keep timing metadata in the inbox, outside the public datagram's value semantics.
    internal IAsyncEnumerable<(J1939TpDatagram Datagram, long Arrival)> ReceiveWithArrivalAsync(
        CancellationToken cancellationToken)
        => ReadAllAsync(static (datagram, arrival) => (datagram, arrival), cancellationToken);

    private async IAsyncEnumerable<T> ReadAllAsync<T>(Func<J1939TpDatagram, long, T> select,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var reader = _pduInbox.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var item))
                yield return select(UnwrapInboxItem(item), item.Arrival);
        }
    }

    private static J1939TpDatagram UnwrapInboxItem(RxInboxItem item)
    {
        if (item.Error is not null)
            throw item.Error;
        return item.Datagram ?? throw new InvalidOperationException("RX inbox item had neither datagram nor error.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _readerCts.Cancel(); } catch { /* nothing else to do */ }

        // Complete the inbox first so consumers awaiting ReceiveAsync unblock before we tear
        // down the reader task.
        _pduInbox.Writer.TryComplete();

        // The reader is joined and the subscription closed before the sessions are failed: a
        // frame the reader was still handing to the actor is then queued ahead of the cleanup,
        // not behind it where it could open a session nobody fails (Bugbot on #183).
        try { _readerTask.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { /* observed via task; not fatal */ }
        _subscription.Dispose();

        // Cancel every still-in-flight session on the actor so their TCSs get an
        // ObjectDisposedException instead of hanging on the now-disposed inbox. Disposed from
        // the actor's own loop, the sessions are this thread's to fail, and a post would only
        // run after this call returned (Codex on #183).
        var cleanup = Task.CompletedTask;
        if (_actor.IsOnCurrentActor)
        {
            FailSessionsOnDispose();
        }
        else
        {
            try
            {
                cleanup = _actor.PostAsync(FailSessionsOnDispose);
            }
            catch (ObjectDisposedException)
            {
                // An injected actor its owner already disposed took its sessions with it. They
                // are actor state, and its loop may still be draining, so this thread leaves
                // them alone (Bugbot on #183).
            }
        }

        _readerCts.Dispose();

        // An injected actor is not ours to dispose -- the caller may still be running other
        // work on it -- but the handler is, so it comes off either way. For an owned actor only
        // after its Dispose: that is where the actor reports a callback that outlived its
        // shutdown bound, as a TimeoutException through its BackgroundExceptionOccurred, and
        // unsubscribed first the channel's subscribers never heard of it (#421, as #414 for the
        // node).
        if (_ownsActor)
        {
            // Its loop runs the cleanup as it drains.
            _actor.Dispose();
            _actor.BackgroundExceptionOccurred -= OnActorBackgroundException;
            DisposeOwnedService();
            return;
        }

        _actor.BackgroundExceptionOccurred -= OnActorBackgroundException;
        if (cleanup.Wait(CleanupBudget))
        {
            // A borrowed actor keeps running, possibly busy with the caller's other work, so the
            // cleanup is waited for: no session is left using the service (Codex on #183).
            DisposeOwnedService();
        }
        else
        {
            // Still busy past the budget. Dispose does not block on the caller's work any longer,
            // and says so where background faults go, as the actor's own Dispose does; the
            // service outlives the cleanup rather than being torn down under it (Codex on #183).
            RaiseBackgroundException(new TimeoutException(
                $"The injected actor did not run the channel's session cleanup within {CleanupBudget.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s. Dispose returned; the sends still in flight fail, and an owned service is disposed, once the actor gets to it."));
            _ = cleanup.ContinueWith(static (_, state) => ((J1939TpChannel)state!).DisposeOwnedService(), this,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void DisposeOwnedService()
    {
        if (_ownsService)
            _service.Dispose();
    }

    private void FailSessionsOnDispose()
    {
        foreach (var kv in _txSessions)
            kv.Value.Fail(new ObjectDisposedException(nameof(J1939TpChannel)));
        _txSessions.Clear();
        foreach (var kv in _txQueues)
        {
            foreach (var pending in kv.Value)
                pending.Tcs.TrySetException(new ObjectDisposedException(nameof(J1939TpChannel)));
        }
        _txQueues.Clear();
        _queuedNodes.Clear();
        // A cancelled send whose abort still waits for its RTS sends none once the channel is
        // going down, as no session still in flight gets one either.
        foreach (var kv in _abortsAwaitingRts)
            kv.Value.AbortAwaitingRts = false;
        _abortsAwaitingRts.Clear();
        foreach (var kv in _rxSessions)
            kv.Value.Cancel();
        _rxSessions.Clear();
    }

    // -----------------------------------------------------------------------------------------
    // Subscription reader -- one long-lived Task per channel that pushes RX frames onto the actor.
    // -----------------------------------------------------------------------------------------
    private async Task RunReaderAsync()
    {
        try
        {
            await foreach (var frameEvent in _subscription.Frames.WithCancellation(_readerCts.Token)
                .ConfigureAwait(false))
            {
                var frame = frameEvent.Frame;
                if (!frame.IsExtendedFrame) continue; // J1939-TP is 29-bit only
                if (frame.Data.Length < 8) continue; // TP.CM / TP.DT are always 8 bytes on the wire

                var fields = J1939Id.Decompose((uint)frame.ID);
                // TP.CM (0xEC) and TP.DT (0xEB) are PDU1 PFs, so PduSpecific is the destination
                // address (never a group extension).
                byte destination = fields.PduSpecific;
                // Destination filter: BAM/CM directed at us (SA) or globally broadcast (0xFF).
                if (destination != _sourceAddress && destination != J1939Pgn.GlobalAddress)
                    continue;
                // Second line of defence against our own transmissions, behind the
                // subscription's echo gate. #23 gave subscriptions a real IsEcho bit and this
                // check was removed as redundant -- which was wrong, and two review bots caught
                // it: the gate is only as good as the adapter's flag, and an adapter may echo
                // without setting it. The pinned CanKit Virtual adapter is exactly such an
                // adapter. VirtualBusHub.Broadcast (v0.5.6) builds
                //
                //     new CanReceiveData(frame) { ReceiveTimestamp = TimeSpan.Zero }
                //
                // -- IsEcho defaults to false -- and then delivers that same unflagged record
                // back to the sender when it is in ChannelWorkMode.Echo. docs/migration-from-legacy.md
                // records the same fact from the other side: the fork had to patch IsEcho into
                // the Virtual adapter for TxConfirmTests to match anything at all.
                //
                // Without this check, SendBamAsync on such an adapter consumes its own globally
                // addressed BAM and DT frames, opens an RX session against itself, and republishes
                // its outbound payload as an inbound datagram.
                //
                // The cost is the case named when this was deleted: a peer transmitting from our
                // own SA is silently dropped here rather than reaching the session layer. That is
                // an address collision, which J1939 address claim exists to resolve -- a real but
                // strictly better failure than talking to ourselves.
                if (fields.SourceAddress == _sourceAddress)
                    continue;

                var pgn = fields.Pgn;
                var sa = fields.SourceAddress;
                var da = destination;
                // Copied here rather than above the filters (#103). The copy is needed: it is
                // captured into a post that runs later on the actor loop, and HandleIncoming's
                // chain keeps the array in an RxSession across await points. What it is not
                // needed for is a frame this reader rejects, and on a busy J1939 segment the
                // destination and source-address filters above reject most of them -- every
                // non-TP frame, every session addressed elsewhere, and every one of our own.
                var payload = frame.Data.ToArray();
                long arrival = frameEvent.HostArrivalTimestamp != 0
                    ? frameEvent.HostArrivalTimestamp : _actor.TimeSource.GetTimestamp();
                _actor.Post(() => HandleIncoming(pgn, sa, da, payload, arrival));
            }
        }
        catch (OperationCanceledException)
        {
            // expected on Dispose
        }
        catch (Exception ex)
        {
            RaiseBackgroundException(ex);
        }
    }

    private void HandleIncoming(uint pgn, byte sa, byte da, byte[] payload, long arrival)
    {
        // A frame the reader handed over is dropped once Dispose has begun, whenever the actor
        // gets to it: a reader that outlived its join could otherwise post one behind the
        // session cleanup and open a session nobody fails on a borrowed actor (Codex on #183).
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (J1939Pgn.IsTransportCm(pgn))
                HandleRxTpCm(sa, da, payload);
            else if (J1939Pgn.IsTransportDt(pgn))
                HandleRxTpDt(sa, da, payload, arrival);
        }
        catch (Exception ex)
        {
            RaiseBackgroundException(ex);
        }
    }

    // =========================================================================================
    // RX side
    // =========================================================================================
    private void HandleRxTpCm(byte sa, byte da, byte[] payload)
    {
        byte control = payload[0];
        uint dataPgn = J1939TpFrames.ReadDataPgn(payload);

        // The reader lets frames addressed to us or to the global address through; which of the
        // two a control frame may carry depends on the control byte (#30). A BAM is a broadcast
        // and only ever global. Every connection-mode frame -- RTS, CTS, EndOfMsgAck, Abort --
        // addresses one node: an RTS sent to 0xFF would open a session on every node on the bus
        // and each would answer, and a global CTS or Abort would drive or tear down sessions it
        // was never part of. Such frames are not for us and are dropped without a reply; an
        // abort in answer to a global RTS would be one more frame of the same storm.
        bool global = da == J1939Pgn.GlobalAddress;
        if (control == J1939TpFrames.ControlBam ? !global : global)
            return;

        switch (control)
        {
            case J1939TpFrames.ControlBam:
                {
                    // Validate before superseding: a malformed BAM must not cancel an in-progress
                    // session and leave ReceiveAsync hung with no replacement and no inbox fault
                    //. Broadcast has no ack channel to report the drop on.
                    var bamKey = new RxSessionKey(sa, J1939TpKind.Bam);
                    int totalBytes = payload[1] | (payload[2] << 8);
                    int totalPackets = payload[3];
                    if (!IsValidTotals(totalBytes, totalPackets))
                        return;

                    // J1939-21 §5.10.3: at most one BAM per source. A fresh valid BAM from
                    // the same sender aborts any previous (possibly half-built) one. BAM has
                    // no ack channel, so nothing goes on the wire; the old session is faulted
                    // through AbortRx *before* the replacement is installed, the same path a
                    // T1 timeout uses, so a blocked ReceiveAsync sees the abort instead of
                    // waiting on a transfer that will never finish. Reason 2 is the closest
                    // table-7 code for "this session was terminated because another one
                    // needed the slot" (as CancelTxOnLoop); it is local only.
                    if (_rxSessions.TryGetValue(bamKey, out var existing))
                    {
                        uint abortedPgn = existing.Pgn;
                        existing.Cancel();
                        _rxSessions.Remove(bamKey);
                        AbortRx(new J1939TpAbortException(
                            J1939TpAbortReason.NoResourcesAvailable, abortedPgn,
                            $"J1939-TP BAM RX session aborted: a new BAM from 0x{sa:X2} replaced the one for PGN 0x{abortedPgn:X} (J1939-21 §5.10.3)."));
                    }
                    var session = RxSession.NewBam(sa, dataPgn, totalBytes, totalPackets, _deadlines, _options, OnRxT1Expired);
                    _rxSessions[bamKey] = session;
                    break;
                }

            case J1939TpFrames.ControlRts:
                {
                    // §5.10.3: only one CM connection per (SA, DA) pair, so if a CM session with
                    // this source is already in progress -- even for a *different* PGN -- refuse
                    // the new one and leave the ongoing one intact. Emit the abort against the
                    // new RTS's PGN so the peer can correlate the rejection.
                    var cmKey = new RxSessionKey(sa, J1939TpKind.Cm);
                    if (_rxSessions.ContainsKey(cmKey))
                    {
                        SendTpCm(J1939TpFrames.BuildAbort(J1939TpAbortReason.SessionAlreadyOpen, dataPgn, SentRole(J1939TpAbortRole.Responder)),
                            destinationAddress: sa);
                        return;
                    }

                    int totalBytes = payload[1] | (payload[2] << 8);
                    int totalPackets = payload[3];
                    byte maxCts = payload[4];
                    if (!IsValidTotals(totalBytes, totalPackets))
                    {
                        // Table 7 has a code for one of the ways totals go wrong (#33). For
                        // the others -- a byte count under the minimum, a packet count that
                        // does not match it -- it has none, and no session is opened: the RTS
                        // is ignored, and the originator's T3 closes its side.
                        if (totalBytes > J1939TpFrames.MaxTpPayloadLength)
                        {
                            SendTpCm(J1939TpFrames.BuildAbort(J1939TpAbortReason.MessageSizeExceeded, dataPgn, SentRole(J1939TpAbortRole.Responder)),
                                destinationAddress: sa);
                        }
                        return;
                    }

                    // An RTS that allows no packet per CTS can never be served: every CTS this
                    // side may send would be a CTS(0) hold. It is not "no limit" -- that is 0xFF
                    // (§5.10.3.1) -- and no session is opened for it; the originator's T3 closes
                    // its side, as for the other malformed RTS above (#58).
                    if (maxCts == 0)
                        return;

                    // Send CTS for the first block, capping at our advertised max-packets-per-CTS
                    // and at the peer's own RTS cap (0xFF = "no limit" per §5.10.3.1).
                    // Build the CTS *before* registering the RX session so a validation failure
                    // cannot leave a timerless orphan that blocks further CM from this source
                    // (§5.10.3).
                    byte cap = _options.MaxPacketsPerCts;
                    if (maxCts != 0xFF && maxCts < cap) cap = maxCts;
                    byte block = (byte)Math.Min(cap, totalPackets);
                    var cts = J1939TpFrames.BuildCts(block, 1, dataPgn);
                    var session = RxSession.NewCm(sa, dataPgn, totalBytes, totalPackets, cap,
                        _deadlines, _options, OnRxT1Expired, OnRxT2Expired);
                    session.NextExpectedSn = 1;
                    session.BlockRemaining = block;
                    _rxSessions[cmKey] = session;
                    SendTpCm(cts, destinationAddress: sa);
                    // T2 covers the gap from CTS → first DT of the block (§5.10.2.4, #31). Not
                    // Tr: that is the 200 ms a node has to *send* its response, not the 1250 ms
                    // the receiver waits for one. Armed as the CTS is handed to the pool, not on
                    // its TX confirmation, as T3 after an RTS is: a fast originator may answer
                    // before the confirmation continuation runs. The window therefore includes
                    // this side's own transmit latency, which can only shorten it.
                    session.ArmT2();
                    break;
                }

            case J1939TpFrames.ControlAbort:
                {
                    // Aborts are per-CM-session; only cancel a session if the peer aborted the
                    // PGN it is actually about. A stray abort for a different PGN (e.g. a
                    // late-arriving frame from a previous, already-torn-down session) must not
                    // kill the current transfer.
                    //
                    // The same frame can address either direction: the peer as originator
                    // aborts the session we are reassembling, the peer as responder the one we
                    // are sending (while we wait for CTS / send DTs / wait for EOM -- without
                    // this SendCmAsync would hang until T3/T4). With a CM transfer of the same
                    // PGN running both ways at once the PGN alone matches both, and the
                    // Connection Abort Role in byte 3 says which one the peer means. The role
                    // is read as a tie-breaker only: where the PGN matches one direction, that
                    // direction ends whatever the role says, so a peer that sends none (first
                    // edition, 0xFF) or sets it wrong gets the behaviour of before #350; where
                    // it matches both and no role is sent, both end, as before (#350).
                    var cmKey = new RxSessionKey(sa, J1939TpKind.Cm);
                    bool rxMatches = _rxSessions.TryGetValue(cmKey, out var existing) && existing.Pgn == dataPgn;
                    bool txMatches = _txSessions.TryGetValue(new TxSessionKey(sa, dataPgn), out var tx) && tx.IsCm;
                    if (rxMatches && txMatches)
                    {
                        switch (J1939TpFrames.ReadAbortRole(payload))
                        {
                            case J1939TpAbortRole.Originator: txMatches = false; break;
                            case J1939TpAbortRole.Responder: rxMatches = false; break;
                        }
                    }

                    if (rxMatches)
                    {
                        existing!.Cancel();
                        _rxSessions.Remove(cmKey);
                        AbortRx(new J1939TpAbortException(
                            (J1939TpAbortReason)payload[1], dataPgn,
                            $"Peer 0x{sa:X2} aborted TP.CM RX session for PGN 0x{dataPgn:X}."));
                    }
                    if (txMatches)
                        FailTxOnPeerAbort(tx!, sa, payload);
                    break;
                }

            case J1939TpFrames.ControlCts:
            case J1939TpFrames.ControlEomAck:
                {
                    // These are TX-side responses -- handled by the TX session for (peer=sa, pgn).
                    HandleRxTxSideResponse(sa, dataPgn, payload);
                    break;
                }
        }
    }

    private void HandleRxTpDt(byte sa, byte da, byte[] payload, long arrival)
    {
        // TP.DT carries no PGN of its own, so we route strictly by the two identifiers the DT
        // frame *does* carry: source address, and destination (broadcast 0xFF => BAM; our SA
        // => CM). Combined with J1939-21 §5.10.3's "one connection per (SA, DA) pair" rule,
        // this maps 1:1 to a single active RX session, so we can look it up in O(1) with no
        // ambiguity even when concurrent transfers of *different* PGNs from different peers
        // are in flight.
        var kind = da == J1939Pgn.GlobalAddress ? J1939TpKind.Bam : J1939TpKind.Cm;
        var matchKey = new RxSessionKey(sa, kind);
        if (!_rxSessions.TryGetValue(matchKey, out var match)) return;

        byte sn = payload[0];
        if (sn != match.NextExpectedSn)
        {
            // Unexpected SN means the transfer cannot complete. Tear the session down immediately
            // (Cancel() disposes T1/T2) and AbortRx so a blocked ReceiveAsync / ReceiveAllAsync
            // completes with the same exception observers see on BackgroundExceptionOccurred.
            // CM: abort on the wire with table 7's code for it -- 8 when the packet is one
            // already received, 7 otherwise, packet 0 included since no message has one (#33).
            // BAM: no ack channel, so local notify only.
            byte expected = match.NextExpectedSn;
            uint pgn = match.Pgn;
            var snReason = sn > 0 && sn < expected
                ? J1939TpAbortReason.DuplicateSequenceNumber
                : J1939TpAbortReason.BadSequenceNumber;
            if (match.Kind == J1939TpKind.Cm)
            {
                SendTpCm(J1939TpFrames.BuildAbort(snReason, pgn, SentRole(J1939TpAbortRole.Responder)),
                    destinationAddress: sa);
            }
            match.Cancel();
            _rxSessions.Remove(matchKey);
            AbortRx(new J1939TpAbortException(
                snReason, pgn,
                $"J1939-TP {match.Kind} RX session aborted: unexpected TP.DT sequence number {sn} " +
                $"(expected {expected}) from 0x{sa:X2}."));
            return;
        }

        int offset = (sn - 1) * J1939TpFrames.DtDataBytes;
        int remaining = match.Buffer.Length - offset;
        int copy = Math.Min(J1939TpFrames.DtDataBytes, remaining);
        Buffer.BlockCopy(payload, 1, match.Buffer, offset, copy);
        match.NextExpectedSn = (byte)(sn + 1);
        match.PacketsReceived++;
        // First DT of a CTS block clears T2 and switches to T1; subsequent DTs rearm T1.
        match.OnDtReceived();

        if (match.PacketsReceived >= match.TotalPackets)
        {
            // Complete session.
            if (match.Kind == J1939TpKind.Cm)
            {
                // Send EndOfMsgAck; the T3 deadline the peer arms on their side stops when it
                // arrives. §5.10.3.4.
                SendTpCm(J1939TpFrames.BuildEomAck(match.Buffer.Length, match.TotalPackets, match.Pgn),
                    destinationAddress: sa);
            }
            match.Cancel();
            _rxSessions.Remove(matchKey);
            EmitPdu(new J1939TpDatagram(match.Pgn, sa, match.Kind == J1939TpKind.Cm ? _sourceAddress : J1939Pgn.GlobalAddress,
                match.Kind, match.Buffer), arrival);
            return;
        }

        // Not the end -- but for CM, is this the end of the currently CTS'd block? If so, arm
        // the next CTS.
        if (match.Kind == J1939TpKind.Cm)
        {
            match.BlockRemaining--;
            if (match.BlockRemaining <= 0)
            {
                int totalRemaining = match.TotalPackets - match.PacketsReceived;
                byte cap = match.MaxPacketsPerCts;
                byte block = (byte)Math.Min(cap, totalRemaining);
                match.BlockRemaining = block;
                SendTpCm(J1939TpFrames.BuildCts(block, match.NextExpectedSn, match.Pgn),
                    destinationAddress: sa);
                // Fresh T2 for the next block's first DT (T1 only runs inside a block); armed
                // before the CTS is confirmed, as after the RTS above.
                match.ArmT2();
            }
        }
    }

    private void OnRxT1Expired(RxSession session)
        => ExpireRxSession(session, "T1", "waiting for next TP.DT");

    private void OnRxT2Expired(RxSession session)
        => ExpireRxSession(session, "T2", "waiting for first TP.DT after CTS");

    private void ExpireRxSession(RxSession session, string timerName, string waitingFor)
    {
        // Look up in O(1) via the (peer, kind) key; guard against races where the session was
        // already removed (e.g. finished / aborted / superseded) before the timer fired.
        var key = new RxSessionKey(session.PeerAddress, session.Kind);
        if (!_rxSessions.TryGetValue(key, out var current) || !ReferenceEquals(current, session))
            return;
        _rxSessions.Remove(key);
        session.Cancel();
        if (session.Kind == J1939TpKind.Cm)
        {
            SendTpCm(J1939TpFrames.BuildAbort(J1939TpAbortReason.Timeout, session.Pgn, SentRole(J1939TpAbortRole.Responder)),
                destinationAddress: session.PeerAddress);
        }
        // Fault blocked ReceiveAsync as well as BackgroundExceptionOccurred.
        AbortRx(new J1939TpAbortException(J1939TpAbortReason.Timeout, session.Pgn,
            $"J1939-TP {session.Kind} RX session timed out ({timerName}) {waitingFor} from 0x{session.PeerAddress:X2}."));
    }

    private static bool IsValidTotals(int totalBytes, int totalPackets)
        => totalBytes >= J1939TpFrames.MinTpPayloadLength
            && totalBytes <= J1939TpFrames.MaxTpPayloadLength
            && totalPackets >= 1
            && totalPackets <= 255
            && J1939TpFrames.TotalPackets(totalBytes) == totalPackets;

    // =========================================================================================
    // TX side
    // =========================================================================================
    private void BeginTxOnLoop(TxSessionKey key, byte[] pdu, TxCompletion tcs, bool isCm)
    {
        if (_disposed != 0)
        {
            tcs.TrySetException(new ObjectDisposedException(nameof(J1939TpChannel)));
            return;
        }
        // The owning node has lost the address and will retire this channel next: refused as
        // the retirement would refuse it, before anything is registered or put on the wire.
        if (!SourceAddressHeld)
        {
            tcs.TrySetException(new ObjectDisposedException(nameof(J1939TpChannel),
                $"The J1939 node no longer holds source address 0x{_sourceAddress:X2}; no TP session is started under it."));
            return;
        }
        // Cancel may have completed the TCS (via CancelTxOnLoop) before this work item ran —
        // do not register a session or emit TP.CM/TP.DT for an already-canceled send.
        if (tcs.Task.IsCompleted)
            return;
        if (_txSessions.ContainsKey(key) || IsQueued(key))
        {
            tcs.TrySetException(new InvalidOperationException(
                $"A J1939-TP {(isCm ? "TP.CM" : "TP.BAM")} session for destination 0x{key.DestinationAddress:X2} PGN 0x{key.Pgn:X} is already in flight."));
            return;
        }
        if (HasSessionTo(key.DestinationAddress))
        {
            if (!_txQueues.TryGetValue(key.DestinationAddress, out var queue))
                _txQueues[key.DestinationAddress] = queue = new LinkedList<PendingTx>();
            _queuedNodes[tcs] = queue.AddLast(new PendingTx(key, pdu, tcs, isCm));
            return;
        }
        StartTx(key, pdu, tcs, isCm);
    }

    // Read on this loop where a session starts; see the constructor.
    private bool SourceAddressHeld => _sourceAddressHeld?.Invoke() ?? true;

    private bool HasSessionTo(byte destinationAddress)
    {
        foreach (var kv in _txSessions)
        {
            if (kv.Key.DestinationAddress == destinationAddress) return true;
        }
        return _abortsAwaitingRts.ContainsKey(destinationAddress);
    }

    private bool IsQueued(TxSessionKey key)
    {
        if (!_txQueues.TryGetValue(key.DestinationAddress, out var queue)) return false;
        foreach (var pending in queue)
        {
            if (pending.Key.Equals(key) && !pending.Tcs.Task.IsCompleted) return true;
        }
        return false;
    }

    /// <summary>Entries held in the TX queues. Actor-loop state: read it there.</summary>
    internal int QueuedSendCount
    {
        get
        {
            return _queuedNodes.Count;
        }
    }

    /// <summary>
    /// Drops the queued entry that belongs to <paramref name="tcs"/>, if there is one; a send that
    /// is not queued (already started, already gone, not yet run) is left alone. Actor-loop state.
    /// </summary>
    internal void RemoveQueued(TxCompletion tcs)
    {
        if (!_queuedNodes.TryGetValue(tcs, out var node)) return;
        _queuedNodes.Remove(tcs);
        var queue = node.List!;
        queue.Remove(node);
        if (queue.Count == 0) _txQueues.Remove(node.Value.Key.DestinationAddress);
    }

    /// <summary>
    /// Removes a finished TX session and starts the next send queued for its destination, if
    /// any. Every path that ends a session goes through here so the queue cannot stall.
    /// </summary>
    private void EndTx(TxSessionKey key)
    {
        // The spacing timer of a BAM holds the session -- and its payload -- until it fires, which
        // with a long spacing outlives a cancel by that long.
        if (_txSessions.TryGetValue(key, out var ended))
        {
            ended.ReleaseSpacingTimer();
            _txSessions.Remove(key);
        }
        StartNextQueued(key.DestinationAddress);
    }

    private void StartNextQueued(byte destinationAddress)
    {
        // A send queued behind the session that just ended starts here, as late as any: past a
        // loss of the address it stays queued, and the retirement that follows fails it.
        if (_disposed != 0 || !SourceAddressHeld
            || !_txQueues.TryGetValue(destinationAddress, out var queue)) return;
        PendingTx? start = null;
        while (start is null && queue.Count > 0)
        {
            var next = queue.First!.Value;
            queue.RemoveFirst();
            _queuedNodes.Remove(next.Tcs);
            // A cancel that could not be posted to the actor (it was being disposed) completes
            // the waiter without unlinking it, so an entry can still be queued after its caller
            // has seen the cancellation; it must not go on the wire.
            if (!next.Tcs.Task.IsCompleted) start = next;
        }
        if (queue.Count == 0) _txQueues.Remove(destinationAddress);
        if (start is not null) StartTx(start.Key, start.Pdu, start.Tcs, start.IsCm);
    }

    private void StartTx(TxSessionKey key, byte[] pdu, TxCompletion tcs, bool isCm)
    {
        int totalPackets = J1939TpFrames.TotalPackets(pdu.Length);
        var session = new TxSession(key, pdu, totalPackets, tcs, isCm);
        _txSessions[key] = session;

        if (isCm)
        {
            var rts = J1939TpFrames.BuildRts(pdu.Length, totalPackets, _options.MaxPacketsPerCts, key.Pgn);
            // Bind the TX session so an RTS TX rejection/timeout fails the send TCS instead of
            // only raising BackgroundExceptionOccurred while leaving the session registered.
            SendTpCm(rts, destinationAddress: key.DestinationAddress, session,
                onConfirmed: () => OnRtsSettled(session), onFailed: () => OnRtsSettled(session));
            // Now wait for CTS with T3 (initial), per §5.10.2.4. Armed immediately: a fast peer
            // may already have CTS'd before the RTS SendConfirmedAsync continuation runs.
            session.State = TxStage.WaitCts;
            session.Deadline = _deadlines.Arm(_options.T3, () => OnTxT3Expired(session));
        }
        else
        {
            var bam = J1939TpFrames.BuildBam(pdu.Length, totalPackets, key.Pgn);
            // Do not schedule TP.DT until the BAM announce is TX-confirmed. Otherwise a rejected
            // BAM can still complete SendBamAsync after the packet spacing once DTs finish.
            SendTpCm(bam, destinationAddress: J1939TpFrames.GlobalDestinationAddress, session,
                onConfirmed: () => OnBamAnnounceConfirmed(session));
        }
    }

    // A TX chain is driven by timers and send confirmations that outlive a cancel: the caller can
    // cancel and send the same PGN again within the packet spacing, or while a TP.DT is still
    // unconfirmed, and the same key then names a different session. Every step therefore carries
    // the session it belongs to and acts only while that very instance is the registered one --
    // the key alone cannot tell them apart. The BAM path got this in #258; the CM path, where the
    // cancelled session's late DT n confirmation passed the sequence-number check of the new
    // session's own DT n and sent DT n+1 behind an unconfirmed packet, in #350.
    private bool IsCurrentSession(TxSession session)
        => _txSessions.TryGetValue(session.Key, out var current) && ReferenceEquals(current, session);

    /// <summary>
    /// Binds the four TX continuations to the session registered under
    /// (<paramref name="destinationAddress"/>, <paramref name="pgn"/>) the way its timers and
    /// confirmations do, and returns them to run later. Actor-loop state: call it and run what it
    /// returns there. Throws <see cref="KeyNotFoundException"/> when no session is registered.
    /// </summary>
    /// <remarks>
    /// A test seam, not a feature. No public path runs these four after their session ended --
    /// a cancel or abort releases the spacing timer and the deadline first -- so their
    /// <see cref="IsCurrentSession"/> guards, the second line of defence against a stale step
    /// acting on a successor under the same key, are only reachable by holding one back.
    /// </remarks>
    internal (Action NextBamDt, Action NextCmDt, Action T3Expired, Action T4Expired) CaptureTxContinuations(
        byte destinationAddress, uint pgn)
    {
        var session = _txSessions[new TxSessionKey(destinationAddress, pgn)];
        return (() => TrySendNextBamDt(session), () => TrySendNextCmDt(session),
            () => OnTxT3Expired(session), () => OnTxT4Expired(session));
    }

    private void OnBamAnnounceConfirmed(TxSession session)
    {
        if (!IsCurrentSession(session)) return;
        // BAM sender: the packet spacing between BAM and first DT, then between subsequent DTs.
        session.State = TxStage.SendingDt;
        session.NextSn = 1;
        session.SpacingTimer = _actor.Schedule(_options.BamPacketSpacing, () => TrySendNextBamDt(session));
    }

    private void HandleRxTxSideResponse(byte sa, uint dataPgn, byte[] payload)
    {
        var key = new TxSessionKey(sa, dataPgn);
        if (!_txSessions.TryGetValue(key, out var session))
            return; // stray CTS/EOM for a session we don't have -- drop.

        if (!session.IsCm) return; // BAM has no response frames
        // An answer proves the RTS reached the wire, whether or not its confirmation has run yet.
        session.RtsSettled = true;

        byte control = payload[0];
        if (control == J1939TpFrames.ControlCts)
        {
            byte numPackets = payload[1];
            byte nextSn = payload[2];
            // §5.10.3.1 / §5.10.2.4: numPackets=0 is "hold connection open". The originator must
            // abort if no follow-up CTS arrives within T4 (not T2 — T2 is the post-block CTS gap).
            // Stay in WaitCts until a non-zero CTS resumes the transfer.
            if (numPackets == 0)
            {
                // Only a sender waiting for a CTS has anything to hold. After the last DT (T3
                // for the EndOfMsgAck) or mid-block (T3 follows the block) the running timer
                // stays: swapping it for a T4 whose expiry is ignored in those states left the
                // send without any timer at all.
                if (session.State != TxStage.WaitCts)
                {
                    // A fast peer can hold right after the last DT of a block, before our
                    // confirmation of that DT has run -- the same early-response race a
                    // non-zero CTS is stashed for. The hold is remembered and takes effect when
                    // the block ends: T4 then, not T3. After the message's last packet the
                    // confirmation waits for the EndOfMsgAck under T3 and never reads it.
                    if (session.State == TxStage.SendingDt && session.BlockRemaining == 1)
                        session.HoldPending = true;
                    return;
                }
                session.Deadline?.Dispose();
                session.Deadline = _deadlines.Arm(_options.T4, () => OnTxT4Expired(session));
                return;
            }

            session.HoldPending = false; // a CTS that grants packets ends any hold
            // What has gone out: the highest packet ever confirmed (HighestSentSn -- an int, so a
            // 255-packet message's last packet counts, where the byte NextSn wraps to 0), and,
            // while a block drains, the one outstanding (NextSn, unconfirmed). A CTS for a
            // packet at or below that frontier asks for it again; one for the packet right
            // after it is the next block; anything else is a sequence error (table 7, code 7).
            // After a partial retransmit the cursor is below the frontier, and packets between
            // the two were sent -- classified against the frontier, not the cursor (Codex on
            // #152, three times). While a block drains, a fast peer (Virtual loopback) may
            // already have received the outstanding DT and asked for the block after it:
            // accepted, and applied once the block drains.
            bool midBlock = session.State == TxStage.SendingDt && session.BlockRemaining > 0;
            int frontier = midBlock ? Math.Max(session.HighestSentSn, session.NextSn) : session.HighestSentSn;
            int expectedSn = midBlock ? session.NextSn + session.BlockRemaining : session.HighestSentSn + 1;
            bool retransmit = nextSn > 0 && nextSn <= frontier;
            if (nextSn != expectedSn && !retransmit)
            {
                // A CTS for a packet beyond the next, or for packet 0, which no message has,
                // is a sequence number nothing can recover from (table 7, code 7).
                AbortTx(session, J1939TpAbortReason.BadSequenceNumber,
                    $"Peer requested SN {nextSn} but we expected SN {expectedSn}.");
                return;
            }
            if (retransmit)
            {
                // A CTS for a packet already sent asks for it again (§5.10.2.4): served, from
                // that packet on, up to MaxRetransmitRequests times per session; the next one
                // reaches the limit table 7's code 5 names (#58). The whole PDU is in hand, so
                // nothing is lost by starting over from an earlier packet.
                if (session.RetransmitRequests >= _options.MaxRetransmitRequests)
                {
                    AbortTx(session, J1939TpAbortReason.MaximumRetransmitRequestsReached,
                        $"Peer requested SN {nextSn} again after {session.RetransmitRequests} retransmit request(s), the limit.");
                    return;
                }
                session.RetransmitRequests++;
            }

            int packetsBeforeNextBlock = nextSn - 1;
            int totalRemaining = session.TotalPackets - packetsBeforeNextBlock;
            if (numPackets > totalRemaining)
            {
                AbortTx(session, J1939TpAbortReason.BadSequenceNumber,
                    $"Peer requested {numPackets} packets but only {totalRemaining} remain.");
                return;
            }

            // Early CTS while the current block is still draining: stash and apply on block end
            // -- or, for a retransmit request, as soon as the outstanding DT is confirmed: the
            // receiver is missing a packet and every later one it gets meanwhile is out of
            // sequence to it (Codex on #152).
            if (session.State == TxStage.SendingDt && session.BlockRemaining > 0)
            {
                session.PendingCtsNumPackets = numPackets;
                session.PendingCtsNextSn = nextSn;
                session.PendingCtsIsRetransmit = retransmit;
                session.HasPendingCts = true;
                session.Deadline?.Dispose();
                session.Deadline = null;
                return;
            }

            session.State = TxStage.SendingDt;
            session.NextSn = nextSn;
            session.BlockRemaining = numPackets;
            session.HasPendingCts = false;
            session.LastDtQueued = false; // a retransmit re-queues the last packet
            session.Deadline?.Dispose();
            session.Deadline = null;
            TrySendNextCmDt(session);
        }
        else if (control == J1939TpFrames.ControlEomAck)
        {
            // Accept EOM once the last DT has been handed to SendControlFrame. On a fast Virtual
            // loopback the peer can emit EndOfMsgAck before our SendConfirmedAsync callback runs
            // OnCmDtConfirmed (SendingDt → WaitEom). Do NOT treat NextSn >= TotalPackets alone as
            // sufficient: CTS for the final SN sets NextSn to TotalPackets before any DT is queued.
            bool lastDtOnWire = session.State == TxStage.SendingDt && session.LastDtQueued;
            // After a retransmit that did not reach the last packet, the originator waits for
            // a CTS; a receiver that has the rest already sends EndOfMsgAck instead, and every
            // packet having gone out at least once makes that a valid end (Bugbot on #152).
            if (session.State != TxStage.WaitEom && !lastDtOnWire && !session.AllPacketsSent)
            {
                AbortTx(session, J1939TpAbortReason.BadSequenceNumber,
                    $"Peer sent EndOfMsgAck while TX session was in {session.State} (expected WaitEom).");
                return;
            }

            int totalBytes = payload[1] | (payload[2] << 8);
            int totalPackets = payload[3];
            if (totalBytes != session.Pdu.Length || totalPackets != session.TotalPackets)
            {
                AbortTx(session, J1939TpAbortReason.BadSequenceNumber,
                    $"Peer EOM ack size mismatch (expected {session.Pdu.Length}/{session.TotalPackets}, got {totalBytes}/{totalPackets}).");
                return;
            }

            session.Deadline?.Dispose();
            session.Deadline = null;
            session.Tcs.TrySetResult(null);
            EndTx(key);
        }
    }

    /// <summary>
    /// The peer, as responder, aborted <paramref name="session"/>: the send faults with the
    /// peer's reason. Routed from <see cref="HandleRxTpCm"/>, which decides which direction a
    /// Connection Abort addresses (#350).
    /// </summary>
    private void FailTxOnPeerAbort(TxSession session, byte sa, byte[] payload)
    {
        var reason = (J1939TpAbortReason)payload[1];
        session.Deadline?.Dispose();
        session.Deadline = null;
        session.Tcs.TrySetException(new J1939TpAbortException(reason, session.Key.Pgn,
            $"Peer 0x{sa:X2} aborted TP.CM session for PGN 0x{session.Key.Pgn:X}: {reason}."));
        EndTx(session.Key);
    }

    private void TrySendNextBamDt(TxSession session)
    {
        if (!IsCurrentSession(session)) return;
        int offset = (session.NextSn - 1) * J1939TpFrames.DtDataBytes;
        byte sn = session.NextSn;
        var dt = J1939TpFrames.BuildDt(sn, session.Pdu, offset);
        SendControlFrame(J1939Pgn.TpDt, dt, destinationAddress: J1939TpFrames.GlobalDestinationAddress,
            session, onConfirmed: () => OnBamDtConfirmed(session, sn));
    }

    private void OnBamDtConfirmed(TxSession session, byte confirmedSn)
    {
        if (!IsCurrentSession(session)) return;
        if (session.NextSn != confirmedSn) return; // stale confirmation

        // Compute the next SN as an int first: for a maximum-length PDU (TotalPackets=255) the
        // last SN is 255 and incrementing a byte past 255 wraps to 0, which would fool the
        // "sn > TotalPackets" completion check below into looping forever.
        int nextSn = confirmedSn + 1;
        if (nextSn > session.TotalPackets)
        {
            // BAM has no ack -- complete once every DT has been transmitted.
            session.Tcs.TrySetResult(null);
            EndTx(session.Key);
            return;
        }

        session.NextSn = (byte)nextSn;
        // The spacing between two consecutive BAM DTs (J1939-21 §5.10.3, 50..200 ms).
        session.SpacingTimer = _actor.Schedule(_options.BamPacketSpacing, () => TrySendNextBamDt(session));
    }

    private void TrySendNextCmDt(TxSession session)
    {
        if (!IsCurrentSession(session)) return;
        int offset = (session.NextSn - 1) * J1939TpFrames.DtDataBytes;
        byte sn = session.NextSn;
        var dt = J1939TpFrames.BuildDt(sn, session.Pdu, offset);
        if (sn == session.TotalPackets)
            session.LastDtQueued = true;
        SendControlFrame(J1939Pgn.TpDt, dt, destinationAddress: session.Key.DestinationAddress,
            session, onConfirmed: () => OnCmDtConfirmed(session, sn));
    }

    private void OnCmDtConfirmed(TxSession session, byte confirmedSn)
    {
        // The instance check tells a cancelled session's late confirmation from the current
        // session's own (#350); the sequence-number check stays for a confirmation of this very
        // session that a retransmit request has overtaken.
        if (!IsCurrentSession(session)) return;
        if (session.NextSn != confirmedSn) return; // stale confirmation

        // Same overflow discipline as OnBamDtConfirmed: an int keeps the "we finished" test
        // meaningful even when TotalPackets=255.
        int nextSn = confirmedSn + 1;
        session.NextSn = (byte)nextSn;
        session.BlockRemaining--;
        int sentPackets = confirmedSn;
        if (confirmedSn > session.HighestSentSn) session.HighestSentSn = confirmedSn;
        if (session.HighestSentSn >= session.TotalPackets) session.AllPacketsSent = true;

        // A retransmit request stashed while this block was draining takes effect now, with
        // the outstanding DT confirmed, rather than after the block (Codex on #152).
        if (session.HasPendingCts && session.PendingCtsIsRetransmit)
        {
            ApplyPendingCts(session);
            return;
        }

        if (sentPackets >= session.TotalPackets && !session.HasPendingCts)
        {
            // Last packet -- wait for EndOfMsgAck (T3). A CTS stashed meanwhile is a
            // retransmit request, applied below like any block's (#58).
            session.State = TxStage.WaitEom;
            session.Deadline?.Dispose();
            session.Deadline = _deadlines.Arm(_options.T3, () => OnTxT3Expired(session));
            return;
        }

        if (session.BlockRemaining <= 0)
        {
            // Block done. If the peer already cleared the next block (early CTS race on a fast
            // Virtual bus), apply the stashed CTS immediately; otherwise wait for the next CTS
            // under T3 -- the originator's timer after the last packet of a block (§5.10.2.4);
            // T2 is the receiver's (#31).
            if (session.HasPendingCts)
            {
                ApplyPendingCts(session);
                return;
            }

            session.State = TxStage.WaitCts;
            session.Deadline?.Dispose();
            if (session.HoldPending)
            {
                session.HoldPending = false;
                session.Deadline = _deadlines.Arm(_options.T4, () => OnTxT4Expired(session));
            }
            else
            {
                session.Deadline = _deadlines.Arm(_options.T3, () => OnTxT3Expired(session));
            }
            return;
        }

        // Send the next DT in the same block; chained via confirmation so DTs cannot race each
        // other in the underlying Task.Run pool (which would otherwise let SN N+1 hit the wire
        // before SN N when the transport is very fast, as happens on virtual/loopback buses).
        TrySendNextCmDt(session);
    }

    private void ApplyPendingCts(TxSession session)
    {
        session.HasPendingCts = false;
        session.PendingCtsIsRetransmit = false;
        // A hold remembered behind the stashed CTS belonged to the block that just ended; the
        // stashed grant supersedes it, so the block it starts ends under T3 like any other, not
        // under a T4 nobody asked for at that point (#356, T-3).
        session.HoldPending = false;
        session.State = TxStage.SendingDt;
        session.NextSn = session.PendingCtsNextSn;
        session.BlockRemaining = session.PendingCtsNumPackets;
        session.LastDtQueued = false;
        session.Deadline?.Dispose();
        session.Deadline = null;
        TrySendNextCmDt(session);
    }

    private void OnTxT3Expired(TxSession session)
    {
        if (!IsCurrentSession(session)) return;
        if (session.State != TxStage.WaitCts && session.State != TxStage.WaitEom) return;
        var msg = session.State == TxStage.WaitEom
            ? "T3 expired waiting for EndOfMsgAck from peer."
            : "T3 expired waiting for CTS from peer.";
        AbortTx(session, J1939TpAbortReason.Timeout, msg);
    }

    private void OnTxT4Expired(TxSession session)
    {
        if (!IsCurrentSession(session)) return;
        if (session.State != TxStage.WaitCts) return;
        AbortTx(session, J1939TpAbortReason.Timeout,
            "T4 expired: peer held session open (CTS with numPackets=0) too long.");
    }

    private void AbortTx(TxSession session, J1939TpAbortReason reason, string message)
    {
        session.Deadline?.Dispose();
        session.Deadline = null;
        // Notify peer.
        SendTpCm(J1939TpFrames.BuildAbort(reason, session.Key.Pgn, SentRole(J1939TpAbortRole.Originator)),
            destinationAddress: session.Key.DestinationAddress);
        session.Tcs.TrySetException(new J1939TpAbortException(reason, session.Key.Pgn, message));
        EndTx(session.Key);
    }

    // =========================================================================================
    // Wire helpers
    // =========================================================================================

    // The Connection Abort Role goes on the wire only when the options ask for it; otherwise
    // byte 3 of the abort stays the first edition's reserved 0xFF (#350).
    private J1939TpAbortRole SentRole(J1939TpAbortRole role)
        => _options.SendConnectionAbortRole ? role : J1939TpAbortRole.NotAvailable;

    private void SendTpCm(byte[] payload, byte destinationAddress, TxSession? session = null,
        Action? onConfirmed = null, Action? onFailed = null, Action? onHandedOff = null)
        => SendControlFrame(J1939Pgn.TpCm, payload, destinationAddress, session, onConfirmed, onFailed, onHandedOff);

    private void FailOrRaiseTx(TxSession? session, Exception ex)
    {
        if (session is not null && _txSessions.TryGetValue(session.Key, out var current) && ReferenceEquals(current, session))
        {
            session.Deadline?.Dispose();
            session.Deadline = null;
            session.Tcs.TrySetException(ex);
            EndTx(session.Key);
        }
        else
        {
            RaiseBackgroundException(ex);
        }
    }

    // onFailed runs on the actor after FailOrRaiseTx when the frame is not confirmed: a step that
    // must follow the frame whatever became of it. onHandedOff runs on the actor once the service
    // has been handed the frame (or has refused it by throwing): a frame that must reach the
    // service before another one does starts the other from there.
    private void SendControlFrame(uint pgn, byte[] payload, byte destinationAddress,
        TxSession? session, Action? onConfirmed, Action? onFailed = null, Action? onHandedOff = null)
    {
        uint canId = J1939Id.ComposePgn(_options.Priority, pgn, _sourceAddress, destinationAddress);
        var frame = CanFrame.Classic(unchecked((int)canId), payload, isExtendedFrame: true);

        _ = Task.Run(async () =>
        {
            try
            {
                Task<TxConfirmation> sending;
                try
                {
                    sending = _service.SendConfirmedAsync(frame);
                }
                finally
                {
                    if (onHandedOff is not null)
                    {
                        try { _actor.Post(onHandedOff); } catch (ObjectDisposedException) { /* actor gone; nothing to do */ }
                    }
                }
                var confirmation = await sending.ConfigureAwait(false);
                if (!confirmation.Confirmed)
                {
                    // TX rejection / timeout at L2 -- surface via the owning session (if any),
                    // otherwise via the background channel. We do NOT retry: J1939-TP has no
                    // retransmission (§5.10.2.4 "no retry").
                    var ex = confirmation.FailureReason switch
                    {
                        TxConfirmFailureReason.Rejected => new J1939TpSendRejectedException(
                            "CAN driver rejected a J1939-TP frame."),
                        TxConfirmFailureReason.BusOff => new J1939TpException("CAN bus went BusOff during J1939-TP transmission."),
                        _ => new J1939TpException($"J1939-TP frame TX confirmation failed: {confirmation.FailureReason}."),
                    };
                    _actor.Post(() => FailedOnLoop(session, ex, onFailed));
                    return;
                }

                // Success: hop onto the actor and run the caller's continuation there so the
                // next-DT chain stays single-writer-safe alongside the rest of the session state.
                if (onConfirmed is not null)
                {
                    try { _actor.Post(onConfirmed); }
                    catch (ObjectDisposedException) { /* actor gone; nothing to do */ }
                }
            }
            catch (Exception ex)
            {
                try { _actor.Post(() => FailedOnLoop(session, ex, onFailed)); }
                catch (ObjectDisposedException) { /* actor gone; nothing to do */ }
            }
        });
    }

    private void FailedOnLoop(TxSession? session, Exception ex, Action? onFailed)
    {
        FailOrRaiseTx(session, ex);
        onFailed?.Invoke();
    }

    // =========================================================================================
    // Misc
    // =========================================================================================
    private void EmitPdu(J1939TpDatagram datagram, long arrival)
    {
        // Enqueued first, so ReceiveAsync / ReceiveAllAsync see the datagram even if a
        // DatagramReceived handler blocks; raised off the actor's loop, so a handler that
        // waits on this channel -- ReceiveAsync, a send -- cannot deadlock the mailbox. As
        // IsoTpChannel.EmitPdu (#58).
        _pduInbox.Writer.TryWrite(RxInboxItem.FromDatagram(datagram, arrival));

        var handler = DatagramReceived;
        if (handler is null)
            return;
        _ = Task.Run(() =>
        {
            try
            {
                handler.Invoke(this, datagram);
            }
            catch (Exception ex)
            {
                RaiseBackgroundException(ex);
            }
        });
    }

    /// <summary>
    /// Aborts in-flight reassembly notification. Mirrors IsoTpChannel.AbortRx / FailTx on the
    /// receive side: enqueues the fault into the PDU inbox so a blocked
    /// <see cref="ReceiveAsync"/>/<see cref="ReceiveAllAsync"/> completes with the same exception
    /// instead of waiting indefinitely, and then raises <see cref="BackgroundExceptionOccurred"/>.
    /// Successful datagrams already in the inbox are unaffected (FIFO); exactly one waiter
    /// consumes the fault item, preserving multi-receive inbox semantics for subsequent PDUs.
    /// Caller is responsible for cancelling/removing the <see cref="RxSession"/> first.
    /// </summary>
    private void AbortRx(Exception ex)
    {
        // The fault first, then the report: a subscriber that answers it by receiving finds the
        // fault there rather than waiting for an item written only after it returned (#356, T-2).
        _pduInbox.Writer.TryWrite(RxInboxItem.FromError(ex));
        RaiseBackgroundException(ex);
    }

    // Off the actor's loop, as EmitPdu raises DatagramReceived, and one subscriber at a time:
    // see BackgroundExceptionDispatcher (#356 T-2, #381).
    private void RaiseBackgroundException(Exception ex)
        => _backgroundReports.Raise(this, BackgroundExceptionOccurred, ex);

    private void OnActorBackgroundException(object? sender, Exception ex) => RaiseBackgroundException(ex);

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(J1939TpChannel));
    }

    // =========================================================================================
    // Nested types
    // =========================================================================================

    /// <summary>
    /// One inbox delivery: either a reassembled datagram or a reassembly-abort fault.
    /// </summary>
    private readonly struct RxInboxItem
    {
        private RxInboxItem(J1939TpDatagram? datagram, Exception? error, long arrival)
        {
            Datagram = datagram;
            Error = error;
            Arrival = arrival;
        }

        public J1939TpDatagram? Datagram { get; }
        public Exception? Error { get; }

        // The last TP.DT completes either a BAM or an RTS/CTS transfer.
        public long Arrival { get; }

        public static RxInboxItem FromDatagram(J1939TpDatagram datagram, long arrival) => new(datagram, null, arrival);
        public static RxInboxItem FromError(Exception error) => new(null, error, 0);
    }

    private readonly struct TxSessionKey : IEquatable<TxSessionKey>
    {
        public TxSessionKey(byte destinationAddress, uint pgn)
        {
            DestinationAddress = destinationAddress;
            Pgn = pgn;
        }

        public byte DestinationAddress { get; }
        public uint Pgn { get; }

        public bool Equals(TxSessionKey other) => DestinationAddress == other.DestinationAddress && Pgn == other.Pgn;
        public override bool Equals(object? obj) => obj is TxSessionKey k && Equals(k);
        public override int GetHashCode() => unchecked((DestinationAddress * 397) ^ (int)Pgn);
    }

    // (peer SA, kind) uniquely identifies an inbound TP session per J1939-21 §5.10.3: at most
    // one CM connection and one BAM per source. This is the *only* keying TP.DT can honor since
    // DT frames carry no PGN -- see class remarks.
    private readonly struct RxSessionKey : IEquatable<RxSessionKey>
    {
        public RxSessionKey(byte sourceAddress, J1939TpKind kind)
        {
            SourceAddress = sourceAddress;
            Kind = kind;
        }

        public byte SourceAddress { get; }
        public J1939TpKind Kind { get; }

        public bool Equals(RxSessionKey other) => SourceAddress == other.SourceAddress && Kind == other.Kind;
        public override bool Equals(object? obj) => obj is RxSessionKey k && Equals(k);
        public override int GetHashCode() => unchecked((SourceAddress * 397) ^ (int)Kind);
    }

    /// <summary>
    /// The completion of one send. Completing it gives the destination's admission slot back and
    /// publishes the outcome in one step under the admission lock: a caller that awaits a send and
    /// sends again at the limit is never refused by a release still to run, and a concurrent
    /// <see cref="Admit"/> never sees the slot free while the previous send's task is still
    /// pending (which would let a duplicate through and exceed the bound). Continuations run
    /// asynchronously, so no caller code runs under the lock.
    /// </summary>
    internal sealed class TxCompletion
    {
        private readonly TaskCompletionSource<object?> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate;
        private readonly Action _release;
        private int _released;

        /// <summary>Creates the completion of one admitted send.</summary>
        /// <param name="gate">The lock <see cref="Admit"/> takes; release and publish happen under it.</param>
        /// <param name="release">Gives the slot back; runs once, however often the send is completed.</param>
        public TxCompletion(object gate, Action release)
        {
            _gate = gate;
            _release = release;
        }

        /// <summary>Runs under the gate between the release and the publish; a test seam.</summary>
        internal Action? BetweenReleaseAndPublish { get; set; }

        public Task Task => _tcs.Task;

        public bool TrySetResult(object? result) { lock (_gate) { Release(); Announce(); return _tcs.TrySetResult(result); } }
        public bool TrySetException(Exception ex) { lock (_gate) { Release(); Announce(); return _tcs.TrySetException(ex); } }
        public bool TrySetCanceled() { lock (_gate) { Release(); Announce(); return _tcs.TrySetCanceled(); } }
        public bool TrySetCanceled(CancellationToken token) { lock (_gate) { Release(); Announce(); return _tcs.TrySetCanceled(token); } }

        private void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) _release();
        }

        private void Announce() => BetweenReleaseAndPublish?.Invoke();
    }

    private void ReleaseSlot(TxSessionKey key)
    {
        byte destination = key.DestinationAddress;
        lock (_admissionLock)
        {
            _admittedKeys.Remove(key);
            if (_admitted[destination] == 1) _admitted.Remove(destination);
            else _admitted[destination]--;
        }
    }

    private enum TxStage : byte { WaitCts, SendingDt, WaitEom }

    /// <summary>A send waiting for its destination's session slot (see <see cref="_txQueues"/>).</summary>
    private sealed class PendingTx
    {
        public PendingTx(TxSessionKey key, byte[] pdu, TxCompletion tcs, bool isCm)
        {
            Key = key;
            Pdu = pdu;
            Tcs = tcs;
            IsCm = isCm;
        }

        public TxSessionKey Key { get; }
        public byte[] Pdu { get; }
        public TxCompletion Tcs { get; }
        public bool IsCm { get; }
    }

    private sealed class TxSession
    {
        public TxSession(TxSessionKey key, byte[] pdu, int totalPackets, TxCompletion tcs, bool isCm)
        {
            Key = key;
            Pdu = pdu;
            TotalPackets = totalPackets;
            Tcs = tcs;
            IsCm = isCm;
            State = isCm ? TxStage.WaitCts : TxStage.SendingDt;
        }

        public TxSessionKey Key { get; }
        public byte[] Pdu { get; }
        public int TotalPackets { get; }
        public TxCompletion Tcs { get; }
        public bool IsCm { get; }
        public TxStage State { get; set; }
        public byte NextSn { get; set; }
        public int BlockRemaining { get; set; }
        public IDeadline? Deadline { get; set; }
        /// <summary>The armed packet-spacing timer of a BAM; released when the session ends.</summary>
        public IDisposable? SpacingTimer { get; set; }

        /// <summary>
        /// Set when a CTS for the next block arrives before the last DT of the current block has
        /// been confirmed (Virtual-loopback race). Applied in <see cref="OnCmDtConfirmed"/>.
        /// </summary>
        public bool HasPendingCts { get; set; }
        /// <summary>A CTS(0) hold arrived before the last DT of the block was confirmed: T4 starts when it is.</summary>
        public bool HoldPending { get; set; }
        public byte PendingCtsNumPackets { get; set; }
        /// <summary>The stashed CTS asks for a packet already sent: applied as soon as the outstanding DT is confirmed.</summary>
        public bool PendingCtsIsRetransmit { get; set; }
        /// <summary>How many CTS for a packet already sent this session has served (#58).</summary>
        public int RetransmitRequests { get; set; }
        /// <summary>
        /// The highest packet ever confirmed sent -- the frontier a retransmit request is told
        /// from the next block by, which the cursor NextSn is not after a partial retransmit
        ///. An int: the byte NextSn wraps at 255.
        /// </summary>
        public int HighestSentSn { get; set; }
        /// <summary>
        /// Every packet has been confirmed sent at least once: from here on an EndOfMsgAck is a
        /// valid end whatever block a retransmit left the session in.
        /// </summary>
        public bool AllPacketsSent { get; set; }
        /// <summary>
        /// Set when <see cref="TrySendNextCmDt"/> queues the final TP.DT (SN == TotalPackets).
        /// Used to accept an early EndOfMsgAck that races ahead of SendConfirmedAsync → WaitEom.
        /// </summary>
        public bool LastDtQueued { get; set; }
        public byte PendingCtsNextSn { get; set; }
        /// <summary>The RTS has been confirmed or has failed: it is no longer on its way to the driver.</summary>
        public bool RtsSettled { get; set; }
        /// <summary>Cancelled before <see cref="RtsSettled"/>: its Connection Abort goes out when it is.</summary>
        public bool AbortAwaitingRts { get; set; }

        public void ReleaseSpacingTimer()
        {
            SpacingTimer?.Dispose();
            SpacingTimer = null;
        }

        public void Cancel()
        {
            Deadline?.Dispose();
            Deadline = null;
            Tcs.TrySetCanceled();
        }

        public void Fail(Exception ex)
        {
            Deadline?.Dispose();
            Deadline = null;
            ReleaseSpacingTimer();
            Tcs.TrySetException(ex);
        }
    }

    private sealed class RxSession
    {
        private readonly Action<RxSession> _onT1;
        private readonly Action<RxSession>? _onT2;
        private readonly TimeSpan _t1;
        private readonly TimeSpan _t2;
        private readonly DeadlineScheduler _scheduler;
        private bool _awaitingFirstDtOfBlock;

        private RxSession(byte peer, uint pgn, byte[] buffer, int totalPackets, byte maxPacketsPerCts,
            J1939TpKind kind, DeadlineScheduler scheduler, TimeSpan t1, TimeSpan t2,
            Action<RxSession> onT1, Action<RxSession>? onT2, bool armT1Immediately)
        {
            PeerAddress = peer;
            Pgn = pgn;
            Buffer = buffer;
            TotalPackets = totalPackets;
            MaxPacketsPerCts = maxPacketsPerCts;
            Kind = kind;
            _scheduler = scheduler;
            _t1 = t1;
            _t2 = t2;
            _onT1 = onT1;
            _onT2 = onT2;
            if (armT1Immediately)
                Deadline = scheduler.Arm(t1, () => onT1(this));
        }

        public static RxSession NewBam(byte sa, uint pgn, int totalBytes, int totalPackets,
            DeadlineScheduler scheduler, J1939TpOptions options, Action<RxSession> onT1)
            => new(sa, pgn, new byte[totalBytes], totalPackets, options.MaxPacketsPerCts,
                J1939TpKind.Bam, scheduler, options.T1, options.T2, onT1, onT2: null,
                armT1Immediately: true)
            { NextExpectedSn = 1 };

        public static RxSession NewCm(byte sa, uint pgn, int totalBytes, int totalPackets, byte maxPerCts,
            DeadlineScheduler scheduler, J1939TpOptions options,
            Action<RxSession> onT1, Action<RxSession> onT2)
            // CM does not arm T1 here: the caller sends CTS then calls ArmT2() so T2 covers the
            // CTS → first-DT gap (options.T2 / FR-TP-032). T1 takes over inside the block.
            => new(sa, pgn, new byte[totalBytes], totalPackets, maxPerCts,
                J1939TpKind.Cm, scheduler, options.T1, options.T2, onT1, onT2,
                armT1Immediately: false)
            { NextExpectedSn = 1 };

        public byte PeerAddress { get; }
        public uint Pgn { get; }
        public byte[] Buffer { get; }
        public int TotalPackets { get; }
        public byte MaxPacketsPerCts { get; }
        public J1939TpKind Kind { get; }
        public byte NextExpectedSn { get; set; }
        public int BlockRemaining { get; set; }
        public int PacketsReceived { get; set; }
        public IDeadline? Deadline { get; private set; }

        /// <summary>
        /// Arms T2 after emitting a CTS: peer must deliver the first TP.DT of the granted block
        /// before T2 elapses (J1939TpOptions.T2 / §5.10.2.4).
        /// </summary>
        public void ArmT2()
        {
            if (_onT2 is null) return;
            Deadline?.Dispose();
            _awaitingFirstDtOfBlock = true;
            Deadline = _scheduler.Arm(_t2, () => _onT2(this));
        }

        /// <summary>
        /// Called on every accepted TP.DT. For CM, the first DT of a CTS block clears T2 and
        /// switches to T1; subsequent DTs rearm T1. BAM always rearms T1.
        /// </summary>
        public void OnDtReceived()
        {
            if (_awaitingFirstDtOfBlock)
            {
                _awaitingFirstDtOfBlock = false;
                Deadline?.Dispose();
                Deadline = _scheduler.Arm(_t1, () => _onT1(this));
                return;
            }
            RearmT1();
        }

        public void RearmT1()
        {
            var existing = Deadline;
            if (existing is not null && !existing.IsExpired && !existing.IsCancelled && existing.Rearm(_t1)) return;
            existing?.Dispose();
            Deadline = _scheduler.Arm(_t1, () => _onT1(this));
        }

        public void Cancel()
        {
            Deadline?.Dispose();
            Deadline = null;
            _awaitingFirstDtOfBlock = false;
        }
    }
}
