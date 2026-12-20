using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Exceptions;

namespace CanKit.Pro.RawCan
{
    /// <summary>
    /// Default <see cref="ICanBusService"/>: attaches once to <see cref="ICanBus.FrameObserved"/>
    /// and fans each observed <see cref="CanFrameView"/> out to every registered
    /// <see cref="Subscription"/> (arc42 §5.3 "Multi-Protokoll-Demux", ADR-5), and implements
    /// <see cref="SendConfirmedAsync"/> (arc42 §6.3, ADR-7; FR-RAW-030..034) on the same single
    /// <see cref="ICanBus.FrameObserved"/> subscription.
    /// </summary>
    public sealed class CanBusService : ICanBusService
    {
        /// <summary>
        /// Default per-subscription bounded buffer capacity when none is specified.
        /// </summary>
        public const int DefaultBufferCapacity = 1024;

        /// <summary>
        /// Default <see cref="SendConfirmedAsync"/> echo-wait timeout when none is specified
        /// (FR-RAW-034).
        /// </summary>
        public static readonly TimeSpan DefaultConfirmTimeout = TimeSpan.FromSeconds(1);

        // The longest delay CancellationTokenSource.CancelAfter accepts on every target framework.
        private static readonly TimeSpan MaxConfirmTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

        private readonly ICanBus _bus;

        // Guards the mutable registry and the rebuild of _snapshot; only entered on
        // subscribe/dispose (setup/teardown), never on the per-frame dispatch path. Mirrors the
        // registry-lock discipline of VirtualBusHub.Join/Detach.
        private readonly object _gate = new();
        private readonly List<Subscription> _subscriptions = new();

        // Copy-on-write snapshot read lock-free by OnFrameObserved, so the dispatch hot path takes
        // no lock and allocates nothing per frame — same reasoning as VirtualBusHub.Broadcast not
        // holding _hubsGate while delivering.
        private volatile Subscription[] _snapshot = Array.Empty<Subscription>();

        // Pending SendConfirmedAsync calls awaiting an echo match, keyed by everything that identifies
        // the frame on the wire (see PendingKey) so multiple concurrent identical sends are matched
        // FIFO instead of crashing/cross-matching, and two sends that merely *look* alike -- a
        // standard and an extended 0x100 with the same payload -- do not share one FIFO at all
        // (FR-RAW-031). Guarded by its own lock, separate from _gate, so TX-confirm churn never
        // contends with subscription registry churn (and vice versa).
        private readonly object _pendingGate = new();
        private readonly Dictionary<PendingKey, LinkedList<PendingSend>> _pending = new();

        // Written under _pendingGate; set once by Dispose so a racing SendConfirmedAsync call can never
        // register a pending entry after Dispose's final sweep has already canceled everything.
        // The approximated path reads it without the lock, paired with _handoffsInFlight (#430).
        private bool _pendingDisposed;

        // Approximated sends whose driver transmit is still pending, guarded by _pendingGate like
        // the echo path's pending list, so Dispose can end them as it ends those (#352, R-2).
        // Only a bus whose TransmitAsync is genuinely asynchronous ever puts an entry here.
        private readonly HashSet<InFlightTransmit> _inFlightTransmits = new();

        // Cheap lock-free fast path: skip the _pendingGate lock (and the PendingKey hashing) in
        // OnFrameObserved entirely for services where nobody has ever called SendConfirmedAsync. Same
        // "no cost for callers who don't use the feature" discipline as the subscription snapshot.
        private int _pendingCount;

        private int _disposed;

        // Approximated sends between their disposed check and the return of their driver call
        // (#430). Dispose waits for this to drain, so once it has returned no such send hands a
        // frame to the driver; nothing else waits for it, so concurrent sends never serialize
        // behind one another's driver call (#439's stalled delivery is exactly such a call).
        // Incremented before the check and read by Dispose after it sets _pendingDisposed, both
        // with a full fence, so a send either sees the flag or is counted by Dispose.
        private int _handoffsInFlight;

        // What Dispose waits on while _handoffsInFlight drains; pulsed by the last hand-off out.
        private readonly object _handoffDrain = new();

        // The services whose driver call this thread is inside of, innermost last: an
        // approximated hand-off, or the echo path's Transmit under its gate. A Dispose reached
        // from inside any such call on the same thread -- a driver disposing a service on a
        // fault, say, this one or another -- must not wait for that call or for the hand-offs
        // that may be queued behind it; see WaitForHandoffs. One list per thread, reused, so a
        // send allocates nothing for it.
        [ThreadStatic]
        private static List<CanBusService>? t_handoffs;

        private static List<CanBusService> HandoffsOnThisThread() => t_handoffs ??= new List<CanBusService>();

        // Host arrival and transmit stamps. Production reads Stopwatch; a test passes the same
        // counter the protocol window is measured on, so a frame and the deadline that admits it
        // are not two clocks (#171).
        private readonly Func<long> _hostTimestamp;

        /// <summary>
        /// Creates a service that demultiplexes <paramref name="bus"/>. Attaches to the bus's
        /// <see cref="ICanBus.FrameObserved"/> event immediately.
        /// </summary>
        public CanBusService(ICanBus bus)
            : this(bus, hostTimestamp: null)
        {
        }

        /// <summary>
        /// As the public constructor, but <paramref name="hostTimestamp"/> supplies the host
        /// arrival and transmit stamps. Null keeps <see cref="Stopwatch.GetTimestamp"/>.
        /// </summary>
        /// <remarks>
        /// Internal on purpose. The stamps are facts about one clock, and the only caller that
        /// needs to choose which clock is a test driving a functional window by hand (#171).
        /// </remarks>
        internal CanBusService(ICanBus bus, Func<long>? hostTimestamp)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _hostTimestamp = hostTimestamp ?? Stopwatch.GetTimestamp;
            _bus.FrameObserved += OnFrameObserved;
            _bus.FaultOccurred += OnFaultOccurred;
        }

        /// <inheritdoc />
        public ICanBus Bus => _bus;

        /// <inheritdoc />
        public int SubscriptionCount
        {
            get
            {
                lock (_gate)
                {
                    return _subscriptions.Count;
                }
            }
        }

        /// <inheritdoc />
        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
            => AddSubscription(idFilter: null, predicate: predicate, bufferCapacity, includeEcho);

        /// <inheritdoc />
        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => AddSubscription(idFilter: filter, predicate: null, bufferCapacity, includeEcho);

        /// <inheritdoc />
        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
        {
            // Snapshot read, same lock-free discipline as the dispatch hot path -- this is a
            // diagnostic call, not something exercised per-frame, but there's no reason to take
            // _gate for a read when the existing snapshot already gives a consistent view.
            var subscriptions = _snapshot;
            var overlaps = new List<FilterOverlap>();

            for (var i = 0; i < subscriptions.Length; i++)
            {
                if (subscriptions[i].IsDisposed || subscriptions[i].IdFilter is not { } filterI) continue;
                for (var j = i + 1; j < subscriptions.Length; j++)
                {
                    if (subscriptions[j].IsDisposed || subscriptions[j].IdFilter is not { } filterJ) continue;
                    if (filterI.TryGetSharedIdRange(filterJ, out var lowest, out var highest))
                        overlaps.Add(new FilterOverlap(subscriptions[i], subscriptions[j], lowest, highest));
                }
            }

            return overlaps;
        }

        private ISubscription AddSubscription(CanIdFilter? idFilter, Func<CanFrameEvent, bool>? predicate, int? bufferCapacity, bool includeEcho)
        {
            var capacity = bufferCapacity ?? DefaultBufferCapacity;
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(bufferCapacity), "Buffer capacity must be positive.");

            var subscription = new Subscription(this, idFilter, predicate, capacity, includeEcho);
            lock (_gate)
            {
                if (_disposed != 0)
                    throw new ObjectDisposedException(nameof(CanBusService));

                _subscriptions.Add(subscription);
                _snapshot = _subscriptions.ToArray();
            }

            return subscription;
        }

        /// <summary>
        /// Deregisters <paramref name="subscription"/> so it stops receiving frames. Called from
        /// <see cref="Subscription.Dispose"/>. Held under <see cref="_gate"/> together with
        /// <see cref="AddSubscription"/>, mirroring VirtualBusHub.Detach.
        /// </summary>
        internal void Remove(Subscription subscription)
        {
            lock (_gate)
            {
                if (_subscriptions.Remove(subscription))
                    _snapshot = _subscriptions.ToArray();
            }
        }

        private void OnFrameObserved(object? sender, CanReceiveDataView e)
        {
            // Taken once per frame, here, and not per subscription: every matching subscriber must
            // agree on when the frame arrived. Taken on the very first line for the same reason --
            // everything below it can block. TryMatchEcho takes _pendingGate, which
            // SendWithEchoConfirmAsync deliberately holds across _bus.Transmit (#102), and the
            // per-subscription buffers below can hold a frame while their reader is descheduled.
            // Either would make a punctual frame look late to whoever is enforcing a deadline on
            // it (Codex on #112).
            var hostArrival = _hostTimestamp();

            // Independent of subscription dispatch below: echo frames must be checked against
            // outstanding SendConfirmedAsync calls regardless of whether anyone also has a
            // subscription open. Guarded by the same lock-free fast path as subscriptions.
            if (e.IsEcho && Volatile.Read(ref _pendingCount) > 0)
                TryMatchEcho(e.CanFrame, hostArrival);

            var subscriptions = _snapshot; // volatile read; no lock, no per-frame allocation
            if (subscriptions.Length == 0) return;

            // All three facts travel together from here on. The demux used to forward only
            // e.CanFrame and drop e.IsEcho and e.ReceiveTimestamp on the floor, so no subscriber
            // could see either, however much it wanted to (#23). Reading them costs nothing: the
            // event argument already carries them.
            //
            // This does not make the protocol layers' own self-traffic checks redundant -- the
            // flag is host-scoped and not every adapter sets it. See the remarks on
            // ICanBusService for why they are retained.
            var view = e.CanFrame;
            var isEcho = e.IsEcho;
            var receiveTimestamp = e.ReceiveTimestamp;

            // One owned payload copy per *frame*, created by the first subscription that actually
            // buffers it and reused by every later one, instead of one copy per matching
            // subscription. The copy exists because the view aliases the adapter's RX lease (see
            // Subscription.TryDeliver); nothing about that reason is per-subscriber, and what the
            // subscribers get handed is a ReadOnlyMemory they may only read. A frame nobody
            // matches still allocates nothing at all.
            byte[]? ownedPayload = null;

            foreach (var subscription in subscriptions)
            {
                // A subscription's filter predicate is caller-supplied and may throw. Isolate each
                // delivery so one broken predicate can never suppress delivery to the *other*
                // subscriptions for this frame, nor escape into the bus's FrameObserved multicast
                // (which would abort dispatch to every subscription still pending in this loop) —
                // that would violate the independence every subscription is guaranteed under
                // FR-RAW-010. The fault is surfaced through BackgroundExceptionOccurred instead
                // of being silently swallowed.
                try
                {
                    subscription.TryDeliver(view, isEcho, receiveTimestamp, hostArrival,
                        ref ownedPayload);
                }
                catch (Exception ex)
                {
                    RaiseBackgroundException(ex);
                }
            }
        }

        /// <inheritdoc />
        public event EventHandler<Exception>? BackgroundExceptionOccurred;

        /// <summary>
        /// Routes <paramref name="ex"/> through <see cref="BackgroundExceptionOccurred"/>,
        /// isolating a misbehaving listener from the caller. Internal (not part of
        /// <see cref="ICanBusService"/>) because events can only be raised from their declaring
        /// type; exposed so <see cref="CanBusServiceExtensions.Subscribe"/> can report a failing
        /// callback handler through this same fault channel instead of a second, parallel one.
        /// </summary>
        internal void RaiseBackgroundException(Exception ex)
        {
            var handler = BackgroundExceptionOccurred;
            if (handler is null) return;

            // One listener at a time, as CanOpenNode does: a multicast Invoke stops at the first
            // listener that throws, so a single try around it protected dispatch but hid the
            // exception from every listener registered after the throwing one -- for a relayed
            // bus fault, the only signal that the bus is dead (#381).
            foreach (var listener in handler.GetInvocationList())
            {
                try { ((EventHandler<Exception>)listener)(this, ex); }
                catch { /* a fault listener must not break dispatch either */ }
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return; // idempotent

            // Detach first so no further frames are dispatched into subscriptions we're tearing
            // down (no leaked FrameObserved handler — the exact class of leak the ownership PR
            // fixed for VirtualBusHub._hubs, here for the subscription registry).
            _bus.FrameObserved -= OnFrameObserved;
            _bus.FaultOccurred -= OnFaultOccurred;

            Subscription[] outstanding;
            lock (_gate)
            {
                outstanding = _subscriptions.ToArray();
                _subscriptions.Clear();
                _snapshot = Array.Empty<Subscription>();
            }

            // Complete each channel outside the lock (CompleteFromService does not re-enter the
            // registry), so a slow subscriber can never turn teardown into a lock convoy.
            foreach (var subscription in outstanding)
                subscription.CompleteFromService();

            // Cancel every outstanding SendConfirmedAsync call rather than leaving it to time out on
            // its own -- otherwise disposing the service while sends are in flight would make
            // their tasks hang until each one's individual timeout, not "no leaked resources"
            // (same reasoning as unwinding subscriptions above; standard .NET convention is that
            // disposing an in-flight operation's owner cancels it, hence TrySetCanceled rather
            // than a TxConfirmation result -- there's no SRS-defined FailureReason for "disposed").
            PendingSend[] pending;
            lock (_pendingGate)
            {
                // Set before clearing, under the same lock SendWithEchoConfirmAsync checks before
                // registering: closes the race where a call passes SendConfirmedAsync's eager disposed
                // check but hasn't registered yet -- it now either registers-and-transmits fully
                // before this line runs (and gets swept up below like any other pending entry), or
                // sees _pendingDisposed=true and throws ObjectDisposedException instead of silently
                // leaving an orphaned entry that would otherwise sit unmatched until its own timeout.
                _pendingDisposed = true;
                pending = _pending.Values.SelectMany(list => list).ToArray();
                // Null out Node before clearing: SendWithEchoConfirmAsync's `finally` still calls
                // RemovePending once its WaitForPendingAsync unblocks below, and RemovePending's
                // "already removed" no-op check (Node == null) is what stops it from decrementing
                // _pendingCount a second time for the entries we're resolving right here.
                foreach (var p in pending)
                    p.Node = null;
                _pending.Clear();
                Volatile.Write(ref _pendingCount, 0);

                // The approximated path's in-flight sends end the same way (#352, R-2): each
                // wait is cancelled, and the send ends in OperationCanceledException as an echo
                // wait swept above does. Cancelled inside the lock, because the send removes its
                // entry under it before it disposes the source, so a source reached here is never
                // a disposed one. The only callback on that token is the send's own, which
                // completes a TaskCompletionSource that runs its continuations asynchronously --
                // nothing that could re-enter this lock or run the caller's code on this thread.
                foreach (var inFlight in _inFlightTransmits)
                    inFlight.EndByDispose();
                _inFlightTransmits.Clear();
            }
            foreach (var p in pending)
                p.Tcs.TrySetCanceled();

            WaitForHandoffs();
        }

        // Blocks until every approximated hand-off that passed its disposed check before
        // _pendingDisposed was set has returned from the driver (#430). Outside _pendingGate on
        // purpose: a driver call in progress may need that lock (an echo it raises reaches
        // TryMatchEcho), and nothing here needs it.
        //
        // Not at all when this thread is itself inside a driver call of *any* CanBusService --
        // approximated or echo path, this service or another (a driver disposing on a fault,
        // say). That call cannot return before this one does, and neither can any hand-off that
        // waits for it: a driver that serializes its transmits behind an internal lock holds
        // the others there (Codex on #438), and two services on one physical adapter share that
        // lock, so the hand-off held may well be this service's while the call holding it is
        // another's. Which hand-offs depend on the current call is not knowable from here, so a
        // Dispose reached that way waits for none. The #430 guarantee is given up in exactly
        // that case: a send already past its check may still reach the driver after Dispose
        // returns -- the price of not deadlocking a driver that was mid-call when disposal was
        // asked for (maintainer decision on #438, option C).
        private void WaitForHandoffs()
        {
            if (t_handoffs is { Count: > 0 }) return;

            lock (_handoffDrain)
            {
                // The CompareExchange is the full fence that pairs with the send's increment:
                // _pendingDisposed is already written, so a send not counted here sees it.
                while (Interlocked.CompareExchange(ref _handoffsInFlight, 0, 0) > 0)
                    Monitor.Wait(_handoffDrain);
            }
        }

        // Registers an approximated send whose transmit is pending, or -- when Dispose has already
        // swept -- ends its wait at once, so a send that reaches this point after the sweep is
        // not left to wait out its timeout either.
        private void TrackInFlight(InFlightTransmit inFlight)
        {
            lock (_pendingGate)
            {
                if (_pendingDisposed) inFlight.EndByDispose();
                else _inFlightTransmits.Add(inFlight);
            }
        }

        private void UntrackInFlight(InFlightTransmit inFlight)
        {
            lock (_pendingGate) _inFlightTransmits.Remove(inFlight);
        }

        /// <inheritdoc />
        public async Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CanBusService));

            var effectiveTimeout = timeout ?? DefaultConfirmTimeout;
            if (effectiveTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");
            // Clamped here, before anything reaches the driver (#352, R-4): the timeout is armed
            // with CancellationTokenSource.CancelAfter only after the frame has been handed over,
            // and that throws for a delay above int.MaxValue ms on netstandard2.0/net48 (above
            // uint.MaxValue - 1 on .NET 6+). Unclamped, TimeSpan.MaxValue put the frame on the
            // wire and then told the caller "bad argument". A longer timeout is clamped rather
            // than refused, so a caller -- ISO-TP's N_As among them -- that passes TimeSpan.MaxValue
            // to mean "no limit" gets the longest wait the timer can measure (about 24.8 days)
            // instead of a send that fails. One bound for every target, so the wait does not
            // depend on which runtime the caller happens to be on.
            if (effectiveTimeout > MaxConfirmTimeout)
                effectiveTimeout = MaxConfirmTimeout;

            // FR-RAW-030: one API, two internal strategies, chosen by whether the bus both
            // declares the hardware capability *and* has actually enabled it for this session --
            // CanFeature.Echo alone only means "this adapter type is capable of it", exactly like
            // every other CanFeature flag; WorkMode == Echo is the existing cross-adapter opt-in
            // that turns real echo delivery on for a given bus (see VirtualBusHub.Broadcast).
            var useEcho = _bus.Options.Features.HasFlag(CanFeature.Echo)
                          && _bus.Options.WorkMode == ChannelWorkMode.Echo;

            return useEcho
                ? await SendWithEchoConfirmAsync(frame, effectiveTimeout, cancellationToken).ConfigureAwait(false)
                : await SendApproximatedAsync(frame, effectiveTimeout, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Raised, for tests, when the fault of a transmit the timeout had already abandoned has
        /// been observed -- the only signal that no unobserved-task-exception is left behind.
        /// </summary>
        internal Action<Exception> AbandonedTransmitFaultObserved { get; set; } = static _ => { };

        /// <summary>
        /// Arms a confirmation's timeout on the token source that ends its wait: the runtime's
        /// timer here, a clock the test moves itself in a test (#362). Every timeout this service
        /// enforces goes through it, so "each call waits out its own timeout" is decided on that
        /// clock instead of being measured against a host that can stall between two readings.
        /// </summary>
        internal Action<CancellationTokenSource, TimeSpan> ArmConfirmTimeout { get; set; }
            = static (source, timeout) => source.CancelAfter(timeout);

        private async Task<TxConfirmation> SendApproximatedAsync(CanFrame frame, TimeSpan timeout, CancellationToken cancellationToken)
        {
            // FR-RAW-032: best-effort approximation -- confirmed as soon as the driver accepts the
            // frame, explicitly marked IsApproximated so callers can never mistake this for a real
            // hardware acknowledgment.
            //
            // The hand-off instant is taken by a continuation on the thread that completes the
            // driver's task, not after awaiting it. Resuming this method is a scheduling event:
            // for an adapter whose TransmitAsync completes asynchronously, the driver has
            // accepted the frame -- and the peer may already be answering -- before this method
            // runs again, and a reading taken there starts a caller's response deadline late
            // (Codex on #112). ExecuteSynchronously is what observes completion closest; when the
            // runtime declines to inline it, the continuation is queued and the reading is taken one
            // scheduling hop later -- still no later than resuming this method would take it.
            var stamp = new HandoffStamp(_hostTimestamp);
            //
            // The driver is handed a private copy, never the caller's frame (Codex and Bugbot on
            // #216): the contract lets the caller dispose its TX lease as soon as this call
            // completes, and when the timeout below wins the driver's asynchronous operation may
            // still be running -- reading a buffer that has meanwhile been released or reused. The
            // copy is a few bytes; the echo path is unaffected (its Transmit is synchronous).
            //
            // A remote frame goes through the memory-owner factory, which takes the payload as it
            // is (#352, R-5). The ReadOnlyMemory overload of CanFrame.Classic refuses a remote
            // frame with a payload -- the shape a caller gets from the owner overload for "RTR
            // with DLC 8 over a pooled buffer" -- so this path threw for a frame the echo path,
            // which transmits the caller's frame itself, sends: two answers to one call, keyed on
            // the bus mode. Only that shape needs the owner; every other frame keeps the overload
            // that wraps the copy without one more object per send.
            var copy = frame.Data.ToArray();
            var detached = frame.FrameKind == CanFrameType.CanFd
                ? CanFrame.Fd(frame.ID, copy, BRS: frame.BitRateSwitch, ESI: frame.ErrorStateIndicator,
                    isExtendedFrame: frame.IsExtendedFrame, isErrorFrame: frame.IsErrorFrame)
                : frame.IsRemoteFrame
                    ? CanFrame.Classic(frame.ID, new DetachedPayload(copy), isExtendedFrame: frame.IsExtendedFrame,
                        isRemoteFrame: true, ownMemory: false, isErrorFrame: frame.IsErrorFrame)
                    : CanFrame.Classic(frame.ID, copy, isExtendedFrame: frame.IsExtendedFrame,
                        isErrorFrame: frame.IsErrorFrame);
            //
            // The driver's token is ours, linked to the caller's: when the timeout wins it is
            // cancelled, so a driver that honours cancellation stops the abandoned operation
            // instead of putting a stale frame on the wire behind whatever the caller sends next
            // (Codex on #216). One that does not cannot be stopped from here, and waiting for it
            // would bring back the hang this bound exists to remove (#202); the timed-out result
            // is what tells the caller the frame may or may not have gone out.
            using var transmitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            long handoffStart;
            Task<int> handedOver;
            // The disposed check and the hand-off as one step with respect to Dispose (#430).
            // SendConfirmedAsync's eager check alone leaves a window: a send that passed it and
            // reached the driver only after Dispose had finished still put its frame on the wire.
            // The send is counted in _handoffsInFlight before it checks _pendingDisposed, and
            // Dispose waits for that count to drain after setting the flag, so a send either hands
            // its frame over before Dispose returns or is refused here with
            // ObjectDisposedException -- what the echo path's gate throws. No lock: concurrent
            // sends do not wait for each other's driver call, and a driver call that waits for
            // another send through this service -- a delivery held on the sending thread until
            // the next request goes out (#439) -- does not deadlock it. Only Dispose waits, and
            // not when it is called from inside a driver call of any service (WaitForHandoffs).
            Interlocked.Increment(ref _handoffsInFlight);
            try
            {
                if (Volatile.Read(ref _pendingDisposed))
                    throw new ObjectDisposedException(nameof(CanBusService));

                // No wait of ours sits between this reading and the driver call (Codex on #147).
                handoffStart = stamp.Now();
                // The caller's token, consulted immediately before the driver call (#294): a send
                // cancelled up to here is abandoned and nothing reaches the driver. The v0.5.6
                // adapters ignore the token inside TransmitAsync, so this is the last point at
                // which a cancellation can still stop the frame.
                cancellationToken.ThrowIfCancellationRequested();
                var handoffs = HandoffsOnThisThread();
                handoffs.Add(this);
                try
                {
                    handedOver = _bus.TransmitAsync(detached, transmitCts.Token);
                }
                finally
                {
                    handoffs.RemoveAt(handoffs.Count - 1);
                }
            }
            finally
            {
                // The decrement is a full fence: a Dispose whose flag this read misses reads the
                // drained count itself and needs no pulse.
                Interlocked.Decrement(ref _handoffsInFlight);
                if (Volatile.Read(ref _pendingDisposed))
                {
                    lock (_handoffDrain)
                        Monitor.PulseAll(_handoffDrain);
                }
            }

            var transmit = handedOver
                .ContinueWith(
                    static (completed, state) =>
                    {
                        ((HandoffStamp)state!).Value = ((HandoffStamp)state!).Now();

                        // GetResult rather than .Result: it surfaces a driver fault or a
                        // cancellation as itself instead of wrapping it in an AggregateException,
                        // so this continuation is invisible to callers apart from the stamp.
                        return completed.GetAwaiter().GetResult();
                    },
                    stamp,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

            // FR-RAW-033 / #202: "never hangs" holds on this path too. Every v0.5.6 adapter
            // completes TransmitAsync synchronously, so this bound only ever matters for a custom
            // ICanBus whose TransmitAsync is genuinely asynchronous -- and there it is what stops
            // a task that never completes from wedging the caller (ISO-TP's SendAsync included).
            // The timeout resolves as a timed-out confirmation, exactly as on the echo path. The
            // frame may still reach the wire after that; the caller has no way to know, which is
            // what an unconfirmed send means.
            int accepted;
            if (transmit.IsCompleted)
            {
                accepted = await transmit.ConfigureAwait(false);
            }
            else
            {
                // Ends on the timeout or on the caller's own cancellation, whichever is first: a
                // caller who cancels a stalled send must not have to wait the timeout out and then
                // be told "timed out" (Bugbot on #216).
                //
                // Or on Dispose (#352, R-2): the wait is tracked under _pendingGate, and Dispose
                // ends it as it ends an echo wait. Tracked only here, on the branch a pending
                // transmit takes, so a send that completes synchronously -- every v0.5.6
                // adapter's -- pays no lock and no allocation for it.
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ArmConfirmTimeout(waitCts, timeout);
                var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = waitCts.Token.Register(
                    static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), expired);
                var inFlight = new InFlightTransmit(waitCts);
                TrackInFlight(inFlight);
                try
                {
                    var winner = await Task.WhenAny(transmit, expired.Task).ConfigureAwait(false);
                    if (!ReferenceEquals(winner, transmit))
                    {
                        // Nobody will await the abandoned task; observe its fault so a late driver
                        // failure does not surface as an unobserved task exception.
                        _ = transmit.ContinueWith(
                            t => AbandonedTransmitFaultObserved.Invoke(t.Exception!.GetBaseException()),
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        transmitCts.Cancel();
                        cancellationToken.ThrowIfCancellationRequested();
                        // Disposed: a cancellation, as on the echo path, not a timeout -- the owner of
                        // the operation went away, and no time limit ran out (#352, R-2).
                        if (inFlight.EndedByDispose)
                            throw new OperationCanceledException(
                                "The CanBusService was disposed while the send was waiting for the driver.");
                        return new TxConfirmation { Confirmed = false, IsApproximated = false, Timestamp = DateTime.UtcNow, FailureReason = TxConfirmFailureReason.Timeout };
                    }
                }
                finally
                {
                    // Before waitCts is disposed: Dispose cancels only sources it finds tracked.
                    UntrackInFlight(inFlight);
                }

                accepted = await transmit.ConfigureAwait(false);
            }

            var handoff = stamp.Value;
            return accepted > 0
                ? new TxConfirmation { Confirmed = true, IsApproximated = true, Timestamp = DateTime.UtcNow, FailureReason = TxConfirmFailureReason.None, HostTransmitTimestamp = handoff, HostHandoffTimestamp = handoffStart }
                : new TxConfirmation { Confirmed = false, IsApproximated = false, Timestamp = DateTime.UtcNow, FailureReason = TxConfirmFailureReason.Rejected };
        }

        private async Task<TxConfirmation> SendWithEchoConfirmAsync(CanFrame frame, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var pending = new PendingSend(PendingKey.ForPendingSend(frame.ID, frame.Data, frame.Flags, frame.FrameKind));

            int accepted;
            long handoff = 0, handoffStart = 0;
            try
            {
                // Register and transmit as one atomic step under _pendingGate: this is what makes
                // TryMatchEcho's FIFO order equal actual transmission order rather than mere
                // registration order. Without it, two threads sending byte-identical frames could
                // register in one order but transmit in the other, so the oldest *pending* entry
                // is not necessarily the oldest *sent* one -- an echo could then confirm the wrong
                // caller, or confirm a send before it was even transmitted (FR-RAW-031). A
                // synchronous echo delivered inside Transmit itself (e.g. Virtual's
                // WorkMode=Echo) re-enters this same lock on this same thread -- Monitor is
                // reentrant, so TryMatchEcho can only ever see this thread's own just-registered
                // entry at that point, never a different, unrelated in-flight one. This also
                // closes the dispose race: Dispose sets _pendingDisposed under this same lock, so
                // a call can never register after Dispose has already swept and canceled every
                // pending entry -- it throws ObjectDisposedException instead, matching the eager
                // check at the top of SendConfirmedAsync. The lock is held only across the register +
                // enqueue step (Transmit is expected to be a fast, non-blocking enqueue, same
                // assumption every other caller of ICanBus.Transmit already makes), never across
                // the echo wait, so unrelated sends are not serialized against each other.
                //
                // A review finding (#53) asked for Transmit to move out of this lock, so that a
                // blocking vendor driver cannot stall the adapter's RX thread in TryMatchEcho. It
                // is deliberately not done: the atomicity above is the whole reason the FIFO order
                // means anything, an echo-mode adapter re-enters this lock from inside Transmit
                // anyway, and no driver that blocks in Transmit could be used with this service in
                // any case -- the same call is on the dispatch path of every other consumer of
                // ICanBus. If one ever has to be, the fix is a queue in front of the driver, not a
                // pending list whose order no longer matches the wire.
                lock (_pendingGate)
                {
                    if (_pendingDisposed)
                        throw new ObjectDisposedException(nameof(CanBusService));

                    RegisterPending(pending);
                    // The other end of the driver call, inside the lock: a caller's cutoff for
                    // what can still be a response to this frame (Codex on #147).
                    handoffStart = _hostTimestamp();
                    // The caller's token, consulted inside the gate as the last step before the
                    // driver call (#294): a send that waited for the gate behind another send's
                    // Transmit and was cancelled meanwhile is abandoned here, and nothing reaches
                    // the driver. Nothing of ours runs between this check and Transmit, so a
                    // cancellation that still gets a frame out is one that landed during the
                    // driver call itself. The entry is unlinked here, still inside the gate: the
                    // catch below would do it only after the lock is released, and a
                    // byte-identical send waiting for the gate could meanwhile register behind
                    // this entry, transmit, and have its echo matched to the abandoned entry --
                    // whose Tcs nobody completes -- instead of its own (Cursor on #301).
                    if (cancellationToken.IsCancellationRequested)
                    {
                        RemovePending(pending);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    // Registered as a driver call on this thread, like an approximated hand-off,
                    // so a Dispose of any service reached from inside it does not wait for
                    // hand-offs that may be queued behind it (see WaitForHandoffs).
                    var handoffs = HandoffsOnThisThread();
                    handoffs.Add(this);
                    try
                    {
                        accepted = _bus.Transmit(in frame);
                    }
                    finally
                    {
                        handoffs.RemoveAt(handoffs.Count - 1);
                    }

                    // Taken here, inside the lock and immediately after the driver call returns:
                    // this is the closest observable instant to the frame reaching the wire.
                    // Anything earlier is before the frame was handed over -- including the wait
                    // for this very lock, which another send holds across its own Transmit -- and
                    // would start a caller's response deadline while the request was still
                    // queued behind it (Codex on #112).
                    handoff = _hostTimestamp();
                }
            }
            catch
            {
                RemovePending(pending);
                throw;
            }

            if (accepted <= 0)
            {
                RemovePending(pending);
                return new TxConfirmation { Confirmed = false, IsApproximated = false, Timestamp = DateTime.UtcNow, FailureReason = TxConfirmFailureReason.Rejected };
            }

            try
            {
                var confirmation = await WaitForPendingAsync(pending, timeout, cancellationToken)
                    .ConfigureAwait(false);
                return confirmation with { HostTransmitTimestamp = handoff, HostHandoffTimestamp = handoffStart };
            }
            finally
            {
                // No-op if TryMatchEcho/OnFaultOccurred/Dispose already removed it; defensive
                // cleanup for the timeout/cancellation paths, which don't remove it themselves.
                RemovePending(pending);
            }
        }

        private async Task<TxConfirmation> WaitForPendingAsync(PendingSend pending, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Registration fires on whichever comes first: caller cancellation or our own timeout.
            using var registration = timeoutCts.Token.Register(static state =>
            {
                var (p, ct) = ((PendingSend, CancellationToken))state!;

                // Complete the Tcs *without touching _pendingGate*. An earlier revision of the #24
                // fix unlinked here first, reasoning that an entry must stop being matchable the
                // instant it is resolved. It does -- but taking the lock to achieve that runs on
                // whichever thread trips the token, and SendWithEchoConfirmAsync holds that lock
                // across _bus.Transmit. A caller's own CancellationTokenSource.Cancel() therefore
                // blocked until an unrelated send's driver call returned. Cancelling one send is
                // not something that should wait on another send's adapter.
                //
                // Unlinking here is also unnecessary. What makes the still-linked expired entry
                // harmless is TryMatchEcho skipping (and unlinking) entries whose Tcs is already
                // completed -- see the loop there, which is the mechanism that fixes #24. An echo
                // arriving in the window before the `finally` unlinks walks past this entry to the
                // live one behind it instead of being swallowed.
                //
                // What this does *not* change: the caller's SendConfirmedAsync task still completes only
                // after that `finally`, and the unlink there does take the lock. That coupling is
                // older than this fix and follows from holding _pendingGate across Transmit at all
                // -- see the note on that lock, and #53.
                if (ct.IsCancellationRequested)
                {
                    p.Tcs.TrySetCanceled(ct);
                }
                else
                {
                    p.Tcs.TrySetResult(new TxConfirmation
                    {
                        Confirmed = false,
                        IsApproximated = false,
                        Timestamp = DateTime.UtcNow,
                        FailureReason = TxConfirmFailureReason.Timeout,
                    });
                }
            }, (pending, cancellationToken));

            ArmConfirmTimeout(timeoutCts, timeout);
            return await pending.Tcs.Task.ConfigureAwait(false);
        }

        private void RegisterPending(PendingSend pending)
        {
            lock (_pendingGate)
            {
                if (!_pending.TryGetValue(pending.Key, out var list))
                {
                    list = new LinkedList<PendingSend>();
                    _pending[pending.Key] = list;
                }
                pending.Node = list.AddLast(pending);
                Interlocked.Increment(ref _pendingCount);
            }
        }

        private void RemovePending(PendingSend pending)
        {
            lock (_pendingGate)
            {
                var node = pending.Node;
                if (node is null) return; // already removed by a match, fault, or dispose

                var list = node.List;
                list?.Remove(node);
                pending.Node = null;
                Interlocked.Decrement(ref _pendingCount);

                if (list is { Count: 0 })
                    _pending.Remove(pending.Key);
            }
        }

        private void TryMatchEcho(in CanFrameView echoView, long hostArrival)
        {
            // Aliases the echo frame's payload rather than copying it: this runs for every echo
            // frame the adapter reports, and the key is dropped again before the lock is released.
            var key = PendingKey.ForEchoLookup(echoView.ID, echoView.Data, echoView.Flags, echoView.FrameKind);

            lock (_pendingGate)
            {
                if (_pending.TryGetValue(key, out var list))
                {
                    var confirmation = new TxConfirmation
                    {
                        Confirmed = true,
                        IsApproximated = false,
                        HostEchoTimestamp = hostArrival,
                        Timestamp = DateTime.UtcNow,
                        FailureReason = TxConfirmFailureReason.None,
                    };

                    // FIFO: the oldest pending send for this key gets the echo -- but only if it
                    // is still waiting. An entry already resolved by some other path can no longer
                    // consume anything, and handing it the echo would drop it silently while the
                    // send it actually belonged to waits for one that has already come and gone.
                    //
                    // Walking past such entries is the mechanism that fixes #24, not a redundant
                    // guard. The timeout and cancellation path completes its Tcs without taking
                    // this lock -- deliberately, so a deadline cannot be held up by an unrelated
                    // send sitting in a slow _bus.Transmit -- and the entry it resolved stays
                    // linked until SendWithEchoConfirmAsync's `finally` runs a scheduling turn
                    // later. Inside that window the expired entry is still the FIFO head for its
                    // key, and without this walk it would swallow the next byte-identical send's
                    // echo, turning one timeout into a cascade of them.
                    //
                    // Unlinking what it skips matters as much as skipping it: otherwise the same
                    // dead entry would block the FIFO for every later echo rather than only this
                    // one.
                    for (var node = list.First; node is not null;)
                    {
                        var next = node.Next;
                        var candidate = node.Value;

                        list.Remove(node);
                        candidate.Node = null;
                        Interlocked.Decrement(ref _pendingCount);

                        // Claim by completing, not by asking first. An `IsCompleted` test followed
                        // by a TrySetResult is check-then-act: the timeout and cancellation path
                        // completes without this lock, so it can land between the two, and then
                        // the echo is consumed by an entry that lost the race while a live send
                        // behind it in the FIFO waits for an echo that has already arrived. That
                        // is the same defect as #24 wearing different clothes.
                        //
                        // TrySetResult is the only test that cannot be raced, because it *is* the
                        // transition. A false return means some other path got there first, so
                        // this candidate never owned the echo and the walk continues to the next.
                        //
                        // Safe under the lock precisely because the Tcs is created with
                        // RunContinuationsAsynchronously: completing it queues the awaiting
                        // continuation rather than running it inline, so no caller code executes
                        // while _pendingGate is held.
                        if (candidate.Tcs.TrySetResult(confirmation)) break;

                        node = next;
                    }

                    if (list.Count == 0)
                        _pending.Remove(key);
                }
            }
        }

        private void OnFaultOccurred(object? sender, Exception ex)
        {
            // Scoped strictly to FR-RAW-033's named "Bus-Off" failure mode: FaultOccurred fires for
            // other fault severities too (see CanBusExceptionDispatcher), which aren't necessarily
            // a reason to fail every outstanding confirmation -- BusState is the authoritative
            // signal for whether this specific fault means the bus actually went off. Pinned by
            // TxConfirmTests.A_Fault_While_The_Bus_Is_Not_Off_Leaves_The_Send_Pending (#348).
            //
            // Read before the relay below runs any listener (Codex on #369): a listener may answer
            // "the bus is dead" by disposing the bus, after which the PCAN, Kvaser, SocketCAN and
            // ZLG getters throw CanBusDisposedException (ThrowIfDisposed) and a read placed after the
            // relay would skip the sweep, leaving the outstanding sends to time out instead of
            // resolving as BusOff.
            //
            // The read can fail by itself, too -- this runs on the poll thread that just died. In
            // CanKit 0.5.6 the only throw in any adapter's getter is that ThrowIfDisposed (the
            // driver status calls report failure as Unknown/None instead), so the catch takes
            // CanKit's own exception family, which is also how an adapter maps a driver error, and
            // ObjectDisposedException for a bus that follows .NET's own convention (the virtual
            // adapter's ThrowIfDisposed does). A read that fails so counts as "not off": the sweep
            // is skipped, exactly as it was while the exception escaped into the adapter's
            // raiseFault lambda, and the relay still happens. Anything else is not a failed state
            // read and is not swallowed: it escapes into that lambda as before -- but only after
            // the fault has been relayed, so the README's "relayed either way" holds for a
            // third-party getter that throws something else, too (Codex on #369). Pinned by
            // TxConfirmTests.A_BusState_Read_That_Fails_Skips_The_Sweep_But_Not_The_Relay and
            // A_BusState_Read_That_Throws_Anything_Else_Still_Relays_The_Fault.
            bool busOff;
            try { busOff = _bus.BusState == BusState.BusOff; }
            catch (Exception readFailure) when (readFailure is CanKitException or ObjectDisposedException)
            {
                busOff = false;
            }
            catch
            {
                RaiseBackgroundException(ex);
                throw;
            }

            // Relayed unconditionally, before the bus-off sweep below decides anything. Under the
            // default CanExceptionPolicy the only fault a CanKit 0.5.6 adapter ever raises is its
            // receive loop dying (the six `severity: Fault` reports upstream are all poll-loop
            // catch blocks), after which no frame will ever arrive: pending sends end as Timeout,
            // and every Frames stream stays open because ISubscription promises completion only on
            // dispose. A consumer that only reads subscriptions had no way to learn that the bus was
            // dead (#348); it learns it here, on the service it subscribed on -- an ISubscription
            // still carries no fault signal of its own. The service already has one fault channel,
            // so the bus's fault goes through it rather than a second one; the exception is the
            // adapter's own, unwrapped.
            RaiseBackgroundException(ex);

            if (!busOff) return;

            PendingSend[] pending;
            lock (_pendingGate)
            {
                pending = _pending.Values.SelectMany(list => list).ToArray();
                // See the identical comment in Dispose(): null Node before clearing so the
                // pending SendWithEchoConfirmAsync calls' own `finally`-triggered RemovePending
                // no-ops instead of double-decrementing _pendingCount.
                foreach (var p in pending)
                    p.Node = null;
                _pending.Clear();
                Volatile.Write(ref _pendingCount, 0);
            }

            foreach (var p in pending)
            {
                p.Tcs.TrySetResult(new TxConfirmation
                {
                    Confirmed = false,
                    IsApproximated = false,
                    Timestamp = DateTime.UtcNow,
                    FailureReason = TxConfirmFailureReason.BusOff,
                });
            }
        }

        /// <summary>
        /// The driver's private copy of a remote frame's payload on the approximated path, as the
        /// memory owner the owner-taking <see cref="CanFrame"/> factory wants. Nothing to release: the array is
        /// the driver's for as long as it holds the frame.
        /// </summary>
        private sealed class DetachedPayload : System.Buffers.IMemoryOwner<byte>
        {
            private readonly byte[] _payload;

            public DetachedPayload(byte[] payload) => _payload = payload;

            public Memory<byte> Memory => _payload;

            public void Dispose() { }
        }

        /// <summary>
        /// The stamp taken on the thread that completes the driver's task. A static continuation
        /// cannot close over the service, so the delegate travels with the box.
        /// </summary>
        private sealed class HandoffStamp
        {
            private readonly Func<long> _now;

            public HandoffStamp(Func<long> now) => _now = now;

            public long Value;

            public long Now() => _now();
        }

        /// <summary>
        /// An approximated send waiting for a pending driver transmit, as Dispose reaches it
        /// (#352, R-2). Tracked in <see cref="_inFlightTransmits"/> under <see cref="_pendingGate"/>.
        /// </summary>
        private sealed class InFlightTransmit
        {
            private readonly CancellationTokenSource _wait;
            private volatile bool _endedByDispose;

            public InFlightTransmit(CancellationTokenSource wait) => _wait = wait;

            /// <summary>
            /// Whether Dispose, and not the timeout or the caller, ended the wait. Set before the
            /// cancellation that wakes the send, so the send reads it once it is awake.
            /// </summary>
            public bool EndedByDispose => _endedByDispose;

            /// <summary>
            /// Under <see cref="_pendingGate"/>. Ends the wait unless the timeout or the caller's
            /// token already has, so a send that had timed out still reports the timeout.
            /// </summary>
            public void EndByDispose()
            {
                if (_wait.IsCancellationRequested) return;
                _endedByDispose = true;
                _wait.Cancel();
            }
        }
    }
}
