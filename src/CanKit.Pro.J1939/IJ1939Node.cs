using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Addressing;

namespace CanKit.Pro.J1939;

/// <summary>
/// One application-layer SAE J1939 node bound to a single physical bus and a single 64-bit
/// <see cref="J1939Name"/> identity. The node owns the SAE J1939-81 address-claim state
/// (SRS FR-J1939-003/004), routes outbound PGNs through direct 29-bit frames (≤ 8 bytes) or
/// the shared J1939-TP channel (&gt; 8 bytes, SRS FR-J1939-006), and surfaces every inbound
/// application PGN (including Request-PGN, SRS FR-J1939-005) via
/// <see cref="MessageReceived"/>.
/// </summary>
/// <remarks>
/// <para>
/// The node composes on the CanKit.Pro L2 services (<see cref="CanKit.Pro.RawCan.ICanBusService"/>
/// for RX demux and TX confirmation, <see cref="CanKit.Pro.Actor.IProtocolActor"/> for
/// single-writer state, <see cref="CanKit.Pro.Reliability.DeadlineScheduler"/> for the
/// SAE J1939-81 §4.4.3.3 250 ms arbitration window and periodic-send timing) and never
/// touches vendor-specific SDKs directly.
/// </para>
/// <para>
/// <see cref="IDisposable.Dispose"/> is thread-safe and idempotent. It unwinds the underlying
/// subscriptions and transport channel and faults an in-flight <see cref="ClaimAddressAsync"/>
/// with <see cref="ObjectDisposedException"/> -- or, for a claim that has already lost and
/// still owes its Cannot Claim, with <see cref="J1939CannotClaimException"/>. It does not cancel
/// an in-flight <see cref="SendAsync"/>: a single-frame send ends as its confirmation does (a
/// node that owns its bus service disposes that service last, which cancels a confirmation
/// still awaited there), and a multi-frame send fails with
/// <see cref="ObjectDisposedException"/> once the transport channel is torn down.
/// <see cref="ClaimState"/> and <see cref="Address"/> keep the last values they had.
/// </para>
/// <para>
/// Called from a <see cref="MessageReceived"/> or <see cref="AddressClaimChanged"/> handler,
/// which run on the node's actor, neither
/// <see cref="IDisposable.Dispose"/> nor <see cref="IAsyncDisposable.DisposeAsync"/> waits for
/// the teardown: it runs on the actor once that handler's turn has ended, a failure of it is
/// reported through <see cref="BackgroundExceptionOccurred"/>, and a
/// <see cref="IAsyncDisposable.DisposeAsync"/> called from anywhere else completes when it has.
/// </para>
/// </remarks>
public interface IJ1939Node : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// The node's claimed source address, or <c>null</c> when it has none
    /// (<see cref="J1939ClaimState.NotClaimed"/> / <see cref="J1939ClaimState.CannotClaim"/>).
    /// </summary>
    byte? Address { get; }

    /// <summary>The node's immutable 64-bit SAE J1939-81 NAME (from
    /// <see cref="J1939NodeOptions.Name"/>).</summary>
    J1939Name Name { get; }

    /// <summary>Current SAE J1939-81 claim state (SRS FR-J1939-003/004).</summary>
    J1939ClaimState ClaimState { get; }

    /// <summary>Node options captured at construction.</summary>
    J1939NodeOptions Options { get; }

    /// <summary>
    /// Raised on the actor's loop thread for every inbound application PGN — both direct
    /// single-frame PGNs and reassembled J1939-TP payloads (SRS FR-J1939-001/006). Request
    /// PGN (0xEA00) messages are also surfaced here so applications can respond in kind
    /// (SRS FR-J1939-005). Handlers must not throw; a throwing handler is caught and reported
    /// via <see cref="BackgroundExceptionOccurred"/>.
    /// </summary>
    event EventHandler<J1939Message>? MessageReceived;

    /// <summary>
    /// Raised whenever the node's <see cref="ClaimState"/> transitions (a claim starts,
    /// succeeds, is lost, or Cannot Claim is broadcast).
    /// </summary>
    event EventHandler<J1939ClaimEventArgs>? AddressClaimChanged;

    /// <summary>
    /// Raised when a background failure (subscription faulted, actor exception, event-handler
    /// throw, TP channel background error) must be surfaced to the application.
    /// <para>
    /// Raised on a thread-pool thread, never on the node's actor loop, so a handler may wait on
    /// the node -- a send, a claim, <see cref="IDisposable.Dispose"/>, which then waits for the
    /// teardown as any other caller's does -- without deadlocking the actor (#356). Reports are
    /// delivered one at a time, in the order they were made; a handler that blocks holds up the
    /// reports behind it, not the node. Each handler is called on its own, so one that throws
    /// does not keep the report from the handlers after it; its exception is dropped. A report
    /// may reach its handlers after <see cref="IDisposable.Dispose"/> has returned.
    /// </para>
    /// </summary>
    event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>
    /// Runs the SAE J1939-81 address-claim procedure for <paramref name="preferredAddress"/>
    /// (SRS FR-J1939-003):
    /// <list type="number">
    ///   <item><description>Transmit Address Claim (PGN 0xEE00, SA = preferred) carrying the
    ///     node's NAME.</description></item>
    ///   <item><description>Listen for contending claims within
    ///     <see cref="J1939NodeOptions.ClaimAnnounceTimeout"/> (default 250 ms).</description></item>
    ///   <item><description>On a losing contest (peer's NAME numerically lower, or equal —
    ///     SAE J1939-81 §4.4.3.3 gives the address only to the lower NAME), transition
    ///     to <see cref="J1939ClaimState.CannotClaim"/>, broadcast Cannot Claim (SA = 0xFE)
    ///     per SAE J1939-81 §4.4.3.4 and throw
    ///     <see cref="J1939CannotClaimException"/> (SRS FR-J1939-004). An equal NAME does not
    ///     scan for another address.</description></item>
    /// </list>
    /// The Cannot Claim, and an arbitrary-address node's next claim after losing, go out after
    /// the pseudo-random 0..153 ms backoff of SAE J1939-81 §4.4.4.3 -- the low byte of the
    /// NAME's bytes summed, times 0.6 ms -- so two nodes colliding on an address do not answer in
    /// lockstep (#58). The task faults after that Cannot Claim has gone out, in the order step
    /// 3 gives, so disposing the node on the exception cannot suppress the frame; a further
    /// claim started before it drops the Cannot Claim and faults this one at once.
    /// </summary>
    /// <exception cref="J1939CannotClaimException">The preferred address was lost to a
    /// higher-priority NAME and no fallback was available, or to a peer with this node's
    /// own NAME (SAE J1939-81 §4.4.3).</exception>
    /// <exception cref="InvalidOperationException">A claim is still in arbitration: it is
    /// not silently replaced -- await it, or cancel it, before claiming again (#58). The move
    /// an arbitrary-address node makes on its own after losing a claimed address is not such a
    /// claim: nothing awaits it, so this call replaces it -- in its backoff or in its
    /// announcement window -- and the node claims <paramref name="preferredAddress"/> instead of
    /// finishing the move (#355).</exception>
    Task ClaimAddressAsync(byte preferredAddress, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends <paramref name="message"/> on the bus (SRS FR-J1939-001/006). Payloads ≤ 8 bytes
    /// go as one direct 29-bit CAN frame; larger payloads are broken into a TP.BAM (global
    /// destination) or TP.CM (specific destination) session on the shared J1939-TP channel.
    /// The task completes when the last frame of the message has been TX-confirmed (single
    /// frame) or when the TP session finishes (multi-frame).
    /// </summary>
    /// <exception cref="J1939NoAddressException">The node has not yet claimed an address.</exception>
    Task SendAsync(J1939Message message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a Request-PGN (SAE J1939-21 PGN 0xEA00, SRS FR-J1939-005). The 3-byte payload
    /// carries <paramref name="requestedPgn"/> little-endian; the request itself is a direct
    /// single-frame PGN. A destination of 0xFF makes the request global (every node responds
    /// with its usual PGN); any other value targets a specific ECU. This confirms transmission
    /// only. To wait for replies, use <see cref="J1939Requests.RequestAsync"/> or
    /// <see cref="J1939Requests.RequestAllAsync"/> on a node opened by <see cref="J1939Node"/>.
    /// </summary>
    Task RequestPgnAsync(uint requestedPgn, byte destinationAddress = 0xFF,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts sending <paramref name="message"/> periodically at the given <paramref name="period"/>
    /// (SRS FR-J1939-007). Every emission — single-frame and multi-frame alike — is driven by
    /// the node's actor / <c>SendAsync</c> loop on top of the L2
    /// <see cref="CanKit.Pro.Reliability.DeadlineScheduler"/>. Each iteration re-checks the
    /// SAE J1939-81 claim state through <see cref="SendAsync"/>'s pre-flight gate, so a
    /// concurrent address loss stops wire traffic automatically and a subsequent successful
    /// claim (possibly on a different SA) resumes it — the emitted 29-bit ID is composed from
    /// the currently-claimed SA on every tick.
    /// Send failures are surfaced via <see cref="BackgroundExceptionOccurred"/>. Disposing the
    /// returned handle stops the schedule. Multiple concurrent schedules for the same PGN are
    /// allowed (callers may want to send the same PGN to two destinations).
    /// The caller supplies <paramref name="period"/>; mapping application PGNs to their
    /// SAE J1939-71 standard rate is the caller's responsibility.
    /// <para>
    /// <strong>Payload snapshot:</strong> <paramref name="message"/>'s payload is snapshotted
    /// into an owned buffer when this method returns and every emission transmits that
    /// snapshot. In-place mutation of the caller's original buffer after
    /// <c>StartPeriodicSend</c> is NOT observed on the wire — this matches
    /// <see cref="J1939Message"/>'s "payload is copied by the sender" contract.
    /// For changing data, use <see cref="J1939Node.StartUpdatablePeriodicSend"/>.
    /// </para>
    /// </summary>
    /// <exception cref="J1939NoAddressException">The node has not yet claimed an address
    /// (matches <see cref="SendAsync"/>'s pre-flight gate).</exception>
    IDisposable StartPeriodicSend(J1939Message message, TimeSpan period);
}
