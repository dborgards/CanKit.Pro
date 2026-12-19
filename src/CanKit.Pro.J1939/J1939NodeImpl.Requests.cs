using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Actor;
using CanKit.Pro.Addressing;
using CanKit.Pro.RawCan;
using CanKit.Pro.Reliability;

namespace CanKit.Pro.J1939;

internal sealed partial class J1939NodeImpl
{
    // Actor-owned, including registration, delivery and removal. A global collector
    // excludes all directed ones for its PGN, so a message has at most one owner.
    private readonly Dictionary<(uint Pgn, byte Destination), PendingRequest> _requests = new();

    // A test can withdraw the request or stop a borrowed actor between admission
    // and arming the timer, without depending on the thread scheduler.
    internal Action? BeforeRequestRegistration;

    private sealed class PendingRequest(uint pgn, byte destination, long start, long end, CancellationToken token)
    {
        internal readonly uint Pgn = pgn;
        internal readonly byte Destination = destination;
        private long _start = start;
        internal readonly long End = end;
        internal readonly CancellationToken Token = token;
        internal readonly CancellationTokenSource StopSend = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal readonly TaskCompletionSource<IReadOnlyList<J1939Response>> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<J1939Response> Responses = new();
        private readonly HashSet<byte> _sources = new();
        private List<(long Arrival, J1939Response Reply)>? _early;
        internal Task? Send;
        internal Task<TxConfirmation>? Transmission;
        internal bool Confirmed { get; private set; }
        internal IDeadline? Deadline;
        internal CancellationTokenRegistration Registration;
        internal bool Global => Destination == J1939Pgn.GlobalAddress;

        internal void Record(long arrival, J1939Response reply)
        {
            if (arrival < _start || arrival >= End) return;
            if (!Confirmed)
            {
                // A buffered frame may predate the driver call. The send returns its
                // handoff timestamp only after confirmation, so defer deduplication.
                (_early ??= new()).Add((arrival, reply));
            }
            else if (_sources.Add(reply.SourceAddress))
                Responses.Add(reply);
        }

        internal void Confirm(long handoff)
        {
            Confirmed = true;
            if (handoff != 0) _start = handoff;
            if (_early == null) return;
            foreach (var item in _early) Record(item.Arrival, item.Reply);
            _early = null;
        }
    }

    internal async Task<IReadOnlyList<J1939Response>> CollectResponsesAsync(uint pgn, byte destinationAddress,
        TimeSpan window, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var request = await _actor.PostAsync(() =>
        {
            ThrowIfDisposed();
            if (ClaimState != J1939ClaimState.Claimed || Address is not byte local)
                throw new J1939NoAddressException();
            if (destinationAddress == local)
                throw new ArgumentOutOfRangeException(nameof(destinationAddress), "Expected a remote ECU.");
            foreach (var active in _requests.Values)
                if (active.Pgn == pgn && (active.Global || destinationAddress == J1939Pgn.GlobalAddress
                    || active.Destination == destinationAddress))
                    throw new InvalidOperationException($"An overlapping request for PGN 0x{pgn:X} is already pending.");

            long start = _time.GetTimestamp();
            var pending = new PendingRequest(pgn, destinationAddress, start,
                TickMath.DueAt(start, window, _time.Frequency), cancellationToken);
            _requests.Add((pgn, destinationAddress), pending);
            try
            {
                BeforeRequestRegistration?.Invoke();
                pending.Deadline = _deadlines.Arm(window, () => CheckRequestOnLoop(pending, expired: true));
                pending.Registration = pending.StopSend.Token.Register(() => PostRequestCheck(pending));
                if (!cancellationToken.IsCancellationRequested)
                {
                    pending.Send = SendPgnRequest(pgn, destinationAddress, pending.StopSend.Token, pending);
                    if (pending.Send.IsCompleted)
                        _ = pending.Send.Exception; // The service outcome below can precede this send's cleanup.
                    else
                    {
                        _ = pending.Send.ContinueWith(completed =>
                        {
                            // Observe even a late fault after cancellation or disposal.
                            _ = completed.Exception;
                            PostRequestCheck(pending);
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            catch (ObjectDisposedException ex)
            {
                FinishRequestOnLoop(pending, ex);
                return pending;
            }
            CheckRequestOnLoop(pending);
            return pending;
        }, cancellationToken).ConfigureAwait(false);
        return await request.Completion.Task.ConfigureAwait(false);
    }

    private void PostRequestCheck(PendingRequest request)
    {
        try { _actor.Post(() => CheckRequestOnLoop(request)); }
        catch (ObjectDisposedException) { /* Node teardown ends all outstanding requests. */ }
    }

    private void MatchResponseOnLoop(J1939Message message, long arrivedAt)
    {
        if (!J1939Requests.TryClassify(message, Address, out uint pgn, out var kind)) return;
        if (!_requests.TryGetValue((pgn, message.SourceAddress), out var request)
            && !_requests.TryGetValue((pgn, J1939Pgn.GlobalAddress), out request))
            return;

        request.Record(arrivedAt, new J1939Response(kind, message));
        if (!request.Global && request.Confirmed) CheckRequestOnLoop(request);
    }

    // A reply may beat TX confirmation. Keep it, but a failed send must still fail
    // the request. Consult the task itself even if its continuation is still queued.
    private void CheckRequestOnLoop(PendingRequest request, bool expired = false)
    {
        if (request.Completion.Task.IsCompleted) return;
        if (!request.Confirmed && request.Send is { } send)
        {
            // The service may already have confirmed while SendCoreAsync is still
            // queued to resume. Use the actual confirmation, including the echo
            // where required, before deciding whether the deadline won.
            if (request.Transmission is { Status: TaskStatus.RanToCompletion } transmission)
            {
                var confirmation = transmission.GetAwaiter().GetResult();
                if (!confirmation.Confirmed)
                {
                    FinishRequestOnLoop(request, SendFailure(J1939Pgn.Request, confirmation));
                    return;
                }
                long at = confirmation.HostConfirmationTimestamp;
                if (at == 0) at = _time.GetTimestamp();
                if (at < request.End) request.Confirm(confirmation.HostHandoffTimestamp);
                else expired = true;
            }
            else
            {
                // A synchronous driver exception can precede the service returning
                // a task. In that case the outer send holds the original exception.
                var outcome = request.Transmission ?? send;
                if (outcome.IsFaulted)
                {
                    FinishRequestOnLoop(request, outcome.Exception!.InnerExceptions[0]);
                    return;
                }
                if (outcome.IsCanceled)
                {
                    FinishRequestOnLoop(request, new TaskCanceledException(outcome));
                    return;
                }
            }
        }
        if (request.Token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0
            || (request.Confirmed && (request.Global ? expired : request.Responses.Count != 0)))
            FinishRequestOnLoop(request);
        else if (expired)
            FinishRequestOnLoop(request, new J1939RequestTimeoutException(request.Pgn, request.Destination));
    }

    private void AbortRequestsOnLoop()
    {
        if (_requests.Count == 0) return;
        foreach (var request in new List<PendingRequest>(_requests.Values))
            FinishRequestOnLoop(request, new J1939NoAddressException());
    }

    private void FinishRequestOnLoop(PendingRequest request, Exception? failure = null)
    {
        _requests.Remove((request.Pgn, request.Destination));
        request.Deadline?.Dispose();
        request.Registration.Dispose();
        if (request.Transmission is { IsCompleted: false })
        {
            try { request.StopSend.Cancel(); }
            catch (AggregateException ex) { RaiseBackgroundException(ex); }
        }
        request.StopSend.Dispose();

        if (request.Token.IsCancellationRequested)
            request.Completion.TrySetCanceled(request.Token);
        else if (Volatile.Read(ref _disposed) != 0)
            request.Completion.TrySetException(new ObjectDisposedException(nameof(J1939NodeImpl)));
        else if (failure != null)
            request.Completion.TrySetException(failure);
        else
            request.Completion.TrySetResult(request.Responses.AsReadOnly());
    }
}
