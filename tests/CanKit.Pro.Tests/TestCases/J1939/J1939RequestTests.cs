using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.Addressing;
using CanKit.Pro.J1939;
using CanKit.Pro.J1939Tp;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

/// <summary>FR-J1939-005. Virtual time bounds requests, wall time only guards against a hung test.</summary>
public class J1939RequestTests : IClassFixture<VirtualAdapterFixture>
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(700);
    private const byte Local = 0x30, A = 0x40, B = 0x41;

    // Only the request send is scripted. Claiming and all receive traffic still
    // use the actual service so a failure cannot bypass node initialization.
    private sealed class RequestService(ICanBusService inner, Func<CancellationToken, Task<TxConfirmation>> transmit)
        : ICanBusService
    {
        public ICanBus Bus => inner.Bus;
        public int SubscriptionCount => inner.SubscriptionCount;
        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => inner.BackgroundExceptionOccurred += value;
            remove => inner.BackgroundExceptionOccurred -= value;
        }
        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null,
            bool includeEcho = false) => inner.Subscribe(predicate, bufferCapacity, includeEcho);
        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => inner.Subscribe(filter, bufferCapacity, includeEcho);
        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
            => inner.FindOverlappingFilterSubscriptions();
        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => J1939Id.Decompose((uint)frame.ID).Pgn == J1939Pgn.Request
                ? transmit(cancellationToken) : inner.SendConfirmedAsync(frame, timeout, cancellationToken);
        public void Dispose() => inner.Dispose();
    }

    private sealed class Rig : IDisposable
    {
        internal readonly VirtualClock Clock = new();
        internal readonly ControllableBus Bus;
        private readonly ICanBusService _service;
        internal readonly ProtocolActor Actor;
        internal readonly J1939NodeImpl Node;

        internal Rig(bool echo = false, Func<VirtualClock, long>? timestamp = null, ProtocolActor? transportActor = null,
            Func<CancellationToken, Task<TxConfirmation>>? transmit = null)
        {
            string session = VirtualAdapterFixture.NewSession("j1939-request");
            Bus = echo ? ControllableBus.EchoCapable(session) : ControllableBus.Plain(session);
            _service = timestamp == null
                ? new ClockedCanBusService(Bus, Clock.NewActor())
                : new CanBusService(Bus, () => timestamp(Clock));
            if (transmit != null) _service = new RequestService(_service, transmit);
            Actor = Clock.NewActor();
            var options = new J1939NodeOptions(J1939Name.Decompose(100));
            Node = new J1939NodeImpl(_service, options, false, Actor, openTransport: transportActor == null
                ? null : sa => new J1939TpChannel(_service, sa, options.TransportOptions, false, transportActor));
        }

        internal async Task ClaimAsync()
        {
            var claim = Node.ClaimAddressAsync(Local);
            await Clock.WaitUntilTimerArmedAsync(Actor, Node.Options.ClaimAnnounceTimeout, Guard);
            await Clock.AdvanceAsync(Node.Options.ClaimAnnounceTimeout);
            await claim.WithTimeout(Guard);
        }

        internal Task ArmedAsync() => Clock.WaitUntilTimerArmedAsync(Actor, Window, Guard);

        internal void Receive(uint pgn, byte source, byte destination, params byte[] data)
        {
            using var frame = CanFrame.Classic((int)J1939Id.ComposePgn(6, pgn, source, destination),
                data, isExtendedFrame: true);
            Bus.RaiseObserved(frame, isEcho: false);
        }

        // A sentinel on the same subscription proves the actor has processed all earlier frames.
        internal async Task DrainAsync()
        {
            var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnMessage(object? sender, J1939Message message)
            {
                if (message.Pgn == 0xFEF1) seen.TrySetResult(true);
            }
            Node.MessageReceived += OnMessage;
            try
            {
                Receive(0xFEF1, B, 0xFF, 0);
                await seen.Task.WaitAsync(Guard);
            }
            finally { Node.MessageReceived -= OnMessage; }
        }

        public void Dispose()
        {
            Node.Dispose();
            _service.Dispose();
            Bus.Dispose();
            Clock.Dispose();
        }
    }

    [Fact]
    public async Task Directed_request_normalizes_PDU1_and_keeps_the_first_inline_reply_until_TX_confirmation()
    {
        using var rig = new Rig(echo: true);
        await rig.ClaimAsync();
        int id = 0;
        byte[]? sent = null;
        rig.Node.AfterSendGate = () =>
        {
            // Demuxed before handoff, delivered by the node only after the send starts.
            rig.Receive(0xEF00, A, Local, 0);
            rig.Clock.Advance(TimeSpan.FromTicks(1));
        };
        rig.Bus.EchoMode = EchoDelivery.Deferred;
        rig.Bus.OnTransmitting = frame =>
        {
            id = frame.ID;
            sent = frame.Data.ToArray();
            rig.Receive(0xEF00, B, Local, 1);
            rig.Receive(0xEF00, A, B, 2);
            rig.Receive(0xF0FF, A, 0xFF, 3);
            rig.Receive(0xEF00, A, Local, 4);
            rig.Receive(0xEF00, A, 0xFF, 5);
        };
        var reply = rig.Node.RequestAsync(0xEFAB, A, Window);
        await rig.Bus.DeferredEchoes.WaitForEnqueuedAsync(1, Guard);
        await rig.DrainAsync();
        reply.IsCompleted.Should().BeFalse();
        id.Should().Be((int)J1939Id.ComposePgn(6, J1939Pgn.Request, Local, A));
        sent.Should().Equal(0, 0xEF, 0);
        rig.Bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        var result = await reply.WaitAsync(Guard);
        result.Kind.Should().Be(J1939ResponseKind.Data);
        result.SourceAddress.Should().Be(A);
        result.Message.Pgn.Should().Be(0xEF00);
        result.Message.DestinationAddress.Should().Be(Local);
        result.Message.Payload.ToArray().Should().Equal(4);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(0, J1939ResponseKind.Ack)]
    [InlineData(1, J1939ResponseKind.Nack)]
    [InlineData(2, J1939ResponseKind.AccessDenied)]
    [InlineData(3, J1939ResponseKind.CannotRespond)]
    public async Task Acknowledgement_requires_valid_control_sender_destination_recipient_and_full_PGN(
        byte control, J1939ResponseKind kind)
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        var reply = rig.Node.RequestAsync(0x1EF00, A, Window);
        await rig.ArmedAsync();
        rig.Receive(0xE800, B, 0xFF, 1, 255, 255, 255, Local, 0, 0xEF, 1);
        rig.Receive(0xE800, A, B, 1, 255, 255, 255, Local, 0, 0xEF, 1);
        rig.Receive(0xE800, A, Local, 1, 255, 255, 255, B, 0, 0xEF, 1);
        rig.Receive(0xE800, A, 0xFF, 1, 255, 255, 255, Local, 0, 0xEF, 0);
        rig.Receive(0xE800, A, 0xFF, 1, 255, 255, 255, Local, 0, 0xEF, 5);
        rig.Receive(0xE800, A, 0xFF, 1, 255, 255, 255, Local, 0, 0xEF);
        rig.Receive(0xE800, A, 0xFF, 4, 255, 255, 255, Local, 0, 0xEF, 1);
        rig.Receive(0xE800, A, 0xFF, control, 255, 255, 255, Local, 0xAB, 0xEF, 1);
        var result = await reply.WaitAsync(Guard);
        result.Kind.Should().Be(kind);
        result.SourceAddress.Should().Be(A);
        result.Message.Pgn.Should().Be(0xE800);
        result.Message.Payload.ToArray().Should().Equal(control, 255, 255, 255, Local, 0xAB, 0xEF, 1);
    }

    [Fact]
    public async Task Global_collects_first_reply_per_remote_source_including_NACK_and_stops_at_the_window()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        int id = 0;
        rig.Bus.OnTransmitting = frame => id = frame.ID;
        var replies = rig.Node.RequestAllAsync(0xEF00, Window);
        await rig.ArmedAsync();
        id.Should().Be((int)J1939Id.ComposePgn(6, J1939Pgn.Request, Local, 0xFF));
        rig.Receive(0xEF00, Local, Local, 1); // visible to MessageReceived as loopback
        rig.Receive(0xEF00, 0xFE, 0xFF, 2);
        rig.Receive(0xE800, B, Local, 1, 255, 255, 255, Local, 0, 0xEF, 0);
        rig.Receive(0xEF00, B, 0xFF, 3);
        await rig.DrainAsync();
        await rig.Clock.AdvanceAsync(Window - TimeSpan.FromTicks(1));
        replies.IsCompleted.Should().BeFalse();
        rig.Receive(0xEF00, A, 0xFF, 4);
        rig.Receive(0xEF00, A, Local, 5);
        await rig.DrainAsync();
        await rig.Clock.AdvanceAsync(TimeSpan.FromTicks(1));
        var result = await replies.WaitAsync(Guard);
        rig.Receive(0xEF00, 0x42, 0xFF, 6);
        await rig.DrainAsync();
        result.Select(r => (r.SourceAddress, r.Kind)).Should().Equal(
            (B, J1939ResponseKind.Nack), (A, J1939ResponseKind.Data));
        result[1].Message.Payload.ToArray().Should().Equal(4);

        var empty = rig.Node.RequestAllAsync(0xEF00, Window);
        await rig.ArmedAsync();
        await rig.Clock.AdvanceAsync(Window);
        (await empty.WaitAsync(Guard)).Should().BeEmpty();
    }

    [Fact]
    public async Task Only_overlapping_criteria_are_rejected_without_transmitting()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        var first = rig.Node.RequestAsync(0xEF00, A, Window);
        var second = rig.Node.RequestAsync(0xEF00, B, Window);
        var third = rig.Node.RequestAsync(0xFEEE, A, Window);
        var global = rig.Node.RequestAllAsync(0xFECB, Window);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Node.RequestAsync(0xEF23, A, Window));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Node.RequestAllAsync(0xEF00, Window));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Node.RequestAsync(0xFECB, B, Window));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Node.RequestAllAsync(0xFECB, Window));
        rig.Bus.TransmitCount.Should().Be(5);
        rig.Receive(0xEF00, B, Local, 2);
        rig.Receive(0xFEEE, A, 0xFF, 3);
        rig.Receive(0xEF00, A, 0xFF, 1);
        (await first.WaitAsync(Guard)).Message.Payload.ToArray().Should().Equal(1);
        (await second.WaitAsync(Guard)).Message.Payload.ToArray().Should().Equal(2);
        (await third.WaitAsync(Guard)).Message.Payload.ToArray().Should().Equal(3);
        await rig.Clock.AdvanceAsync(Window);
        (await global.WaitAsync(Guard)).Should().BeEmpty();
    }

    [Fact]
    public async Task Timeout_cancellation_and_failed_send_each_release_the_same_criteria()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        var timeout = rig.Node.RequestAsync(0xFECB, A, Window);
        await rig.ArmedAsync();
        await rig.Clock.AdvanceAsync(Window);
        var failure = await Assert.ThrowsAsync<J1939RequestTimeoutException>(() => timeout.WaitAsync(Guard));
        failure.ErrorCode.Should().Be(ProtocolErrorCodes.ProtocolTimeout);
        rig.Receive(0xFECB, A, 0xFF, 1);
        await rig.DrainAsync();

        using var cancel = new CancellationTokenSource();
        var cancelled = rig.Node.RequestAsync(0xFECB, A, Window, cancel.Token);
        await rig.ArmedAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Guard));
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Node.RequestAllAsync(0xFECB, Window, cancel.Token));
        rig.Bus.TransmitCount.Should().Be(3);

        rig.Bus.AcceptTransmit = false;
        await Assert.ThrowsAsync<J1939NodeException>(() => rig.Node.RequestAsync(0xFECB, A, Window).WaitAsync(Guard));
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
        rig.Bus.AcceptTransmit = true;
        var retry = rig.Node.RequestAsync(0xFECB, A, Window);
        await rig.ArmedAsync();
        rig.Receive(0xFECB, A, 0xFF, 2);
        (await retry.WaitAsync(Guard)).Message.Payload.ToArray().Should().Equal(2);
    }

    [Fact]
    public async Task A_reply_cannot_mask_a_later_TX_failure()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        rig.Bus.StallTransmitAsync = true;
        var reply = rig.Node.RequestAsync(0xFEEE, A, Window);
        await rig.ArmedAsync();
        rig.Receive(0xFEEE, A, 0xFF, 1);
        await rig.DrainAsync();
        var failure = new InvalidOperationException("driver failure");
        rig.Bus.FaultStalledTransmits(failure);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => reply.WaitAsync(Guard));
        actual.Should().BeSameAs(failure);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Cancelled_collection_discards_partial_results_and_allows_an_immediate_retry()
    {
        using var rig = new Rig(echo: true);
        await rig.ClaimAsync();
        rig.Bus.EchoMode = EchoDelivery.Deferred;
        using var cancel = new CancellationTokenSource();
        var cancelled = rig.Node.RequestAllAsync(0xFECB, Window, cancel.Token);
        await rig.Bus.DeferredEchoes.WaitForEnqueuedAsync(1, Guard);
        rig.Receive(0xFECB, A, 0xFF, 1);
        await rig.DrainAsync();
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Guard));
        error.CancellationToken.Should().Be(cancel.Token);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();

        rig.Bus.EchoMode = EchoDelivery.Synchronous;
        var retry = rig.Node.RequestAsync(0xFECB, A, Window);
        await rig.ArmedAsync();
        rig.Bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        rig.Receive(0xFECB, A, 0xFF, 2);
        (await retry.WaitAsync(Guard)).Message.Payload.ToArray().Should().Equal(2);
    }

    [Fact]
    public async Task Losing_the_address_aborts_all_waiters_before_the_next_claim()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        var one = rig.Node.RequestAsync(0xFEEE, A, Window);
        var many = rig.Node.RequestAllAsync(0xFECB, Window);
        await rig.Actor.PostAsync(() => { });
        rig.Receive(J1939Pgn.AddressClaimed, Local, 0xFF, J1939Name.Decompose(1).ToBytes());
        await Assert.ThrowsAsync<J1939NoAddressException>(() => one.WaitAsync(Guard));
        await Assert.ThrowsAsync<J1939NoAddressException>(() => many.WaitAsync(Guard));
        await Assert.ThrowsAsync<J1939NoAddressException>(() => rig.Node.RequestAsync(0xFEEE, A, Window));
    }

    [Fact]
    public async Task A_driver_returning_at_the_deadline_cannot_turn_a_timeout_into_an_empty_collection()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        // Keep the actor inside the synchronous driver call until its own timer is due.
        rig.Bus.OnTransmitting = _ => rig.Clock.Advance(Window);
        var replies = rig.Node.RequestAllAsync(0xFECB, Window);
        await Assert.ThrowsAsync<J1939RequestTimeoutException>(() => replies.WaitAsync(Guard));
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmation_before_the_deadline_survives_a_delayed_continuation(bool echo)
    {
        int stampsLeft = 0;
        using var rig = new Rig(echo, clock =>
        {
            long stamp = clock.Elapsed.Ticks;
            // Keep the actual driver acceptance timestamp, but delay the return
            // to the sender until its timer is due. An inline echo precedes acceptance.
            if (stampsLeft > 0 && --stampsLeft == 0) clock.Advance(Window);
            return stamp;
        });
        await rig.ClaimAsync();
        rig.Bus.OnTransmitting = _ => stampsLeft = echo ? 2 : 1;
        var replies = await rig.Node.RequestAllAsync(0xFECB, Window).WaitAsync(Guard);
        replies.Should().BeEmpty();
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Disposal_and_expiry_end_requests_even_with_TX_confirmation_outstanding()
    {
        using var rig = new Rig(echo: true);
        await rig.ClaimAsync();
        rig.Bus.EchoMode = EchoDelivery.Deferred;
        var global = rig.Node.RequestAllAsync(0xFECB, Window);
        await rig.Bus.DeferredEchoes.WaitForEnqueuedAsync(1, Guard);
        await rig.Clock.AdvanceAsync(Window);
        await Assert.ThrowsAsync<J1939RequestTimeoutException>(() => global.WaitAsync(Guard));
        var one = rig.Node.RequestAsync(0xFEEE, A, Window);
        await rig.Bus.DeferredEchoes.WaitForEnqueuedAsync(2, Guard);
        rig.Receive(0xFEEE, A, 0xFF, 1);
        await rig.DrainAsync();
        rig.Node.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => one.WaitAsync(Guard));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rig.Node.RequestAllAsync(0xFECB, Window));
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_BAM_completed_before_the_request_stays_visible_but_cannot_answer_it()
    {
        using var transportClock = new VirtualClock();
        var transportActor = transportClock.NewActor();
        using var release = new ManualResetEventSlim();
        using var rig = new Rig(transportActor: transportActor);
        await rig.ClaimAsync();
        var forwarded = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Node.MessageReceived += (_, message) =>
        {
            if (message.WasMultiFrame) forwarded.TrySetResult(message);
        };

        // Hold the transport actor so both packets arrive before the request, while
        // their reassembly and delivery to the application happen after it.
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        transportActor.Post(() =>
        {
            held.TrySetResult(true);
            release.Wait(Guard);
        });
        await held.Task.WaitAsync(Guard);
        Task<J1939Response> reply;
        byte[] old = { 0, 255, 100, 0, 1, 2, 110, 0, 0, 3 };
        try
        {
            rig.Receive(J1939Pgn.TpCm, A, 0xFF, J1939TpFrames.BuildBam(old.Length, 2, 0xFECB));
            rig.Receive(J1939Pgn.TpDt, A, 0xFF, J1939TpFrames.BuildDt(1, old, 0));
            rig.Receive(J1939Pgn.TpDt, A, 0xFF, J1939TpFrames.BuildDt(2, old, 7));
            rig.Clock.Advance(TimeSpan.FromTicks(1));
            reply = rig.Node.RequestAsync(0xFECB, A, Window);
            await rig.ArmedAsync();
        }
        finally { release.Set(); }

        (await forwarded.Task.WaitAsync(Guard)).Payload.ToArray().Should().Equal(old);
        byte[] current = { 0, 255, 0, 0, 0, 0, 255, 255 };
        rig.Receive(0xFECB, A, 0xFF, current);
        (await reply.WaitAsync(Guard)).Message.Payload.ToArray().Should().Equal(current);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_service_without_host_timestamps_uses_the_node_clock(bool echo)
    {
        using var rig = new Rig(echo, timestamp: _ => 0);
        await rig.ClaimAsync();
        rig.Bus.OnTransmitting = _ => rig.Receive(0xFECB, A, 0xFF, 1);
        var reply = await rig.Node.RequestAsync(0xFECB, A, Window).WaitAsync(Guard);
        reply.SourceAddress.Should().Be(A);
        reply.Message.Payload.ToArray().Should().Equal(1);
    }

    [Fact]
    public async Task The_extensions_require_a_local_node_without_changing_the_existing_interface()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => J1939Requests.RequestAsync(null!, 0xFECB, A, Window));
        using IJ1939Node other = new CANopen.Cia510.Cia510TestNode();
        await other.RequestPgnAsync(0xFECB, A);
        await Assert.ThrowsAsync<NotSupportedException>(() => other.RequestAsync(0xFECB, A, Window));
    }

    [Fact]
    public void The_classifier_rejects_missing_local_identity_foreign_destinations_and_out_of_range_PGNs()
    {
        var data = new J1939Message(0xEF00, new byte[] { 1 }, sourceAddress: A, destinationAddress: B);
        J1939Requests.TryClassify(data, null, out _, out _).Should().BeFalse();
        J1939Requests.TryClassify(data, Local, out _, out _).Should().BeFalse();
        var invalid = new J1939Message(0x40000, new byte[] { 1 }, sourceAddress: A);
        J1939Requests.TryClassify(invalid, Local, out _, out _).Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_during_registration_prevents_transmission_and_removes_the_timer()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        using var cancel = new CancellationTokenSource();
        rig.Node.BeforeRequestRegistration = cancel.Cancel;
        var reply = rig.Node.RequestAsync(0xFECB, A, Window, cancel.Token);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply.WaitAsync(Guard));
        error.CancellationToken.Should().Be(cancel.Token);
        rig.Bus.TransmitCount.Should().Be(1);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Actor_shutdown_during_registration_fails_before_the_driver_is_called()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        rig.Node.BeforeRequestRegistration = rig.Actor.Dispose;
        var reply = rig.Node.RequestAllAsync(0xFECB, Window);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reply.WaitAsync(Guard));
        rig.Bus.TransmitCount.Should().Be(1);
    }

    [Fact]
    public async Task Disposal_inside_the_driver_wins_over_confirmation()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        rig.Bus.OnTransmitting = _ => rig.Node.Dispose();
        var reply = rig.Node.RequestAllAsync(0xFECB, Window);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reply.WaitAsync(Guard));
        await rig.Node.DisposeAsync();
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Synchronous_service_failure_and_cancelled_service_task_leave_no_waiter()
    {
        var failure = new InvalidOperationException("driver offline");
        int calls = 0;
        using var rig = new Rig(transmit: _ => ++calls == 1
            ? throw failure : Task.FromCanceled<TxConfirmation>(new CancellationToken(true)));
        await rig.ClaimAsync();
        var rejected = rig.Node.RequestAsync(0xFECB, A, Window);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => rejected.WaitAsync(Guard));
        actual.Should().BeSameAs(failure);
        var cancelled = rig.Node.RequestAsync(0xFECB, A, Window);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Guard));
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_throwing_cancellation_callback_cannot_hide_timeout_or_reopen_a_disposed_node()
    {
        var send = new TaskCompletionSource<TxConfirmation>();
        var failure = new InvalidOperationException("driver cancellation failed");
        var background = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig(transmit: token =>
        {
            token.Register(() => throw failure);
            return send.Task;
        });
        await rig.ClaimAsync();
        rig.Node.BackgroundExceptionOccurred += (_, error) => background.TrySetResult(error);
        var reply = rig.Node.RequestAsync(0xFECB, A, Window);
        await rig.ArmedAsync();
        await rig.Clock.AdvanceAsync(Window);
        await Assert.ThrowsAsync<J1939RequestTimeoutException>(() => reply.WaitAsync(Guard));
        (await background.Task.WaitAsync(Guard)).GetBaseException().Should().BeSameAs(failure);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();

        rig.Node.Dispose();
        rig.Actor.Dispose();
        // Synchronous continuations force the late notification through the closed actor.
        send.SetResult(new TxConfirmation { Confirmed = true });
        await Assert.ThrowsAsync<J1939RequestTimeoutException>(() => reply);
    }

    [Fact]
    public async Task Invalid_requests_never_transmit()
    {
        using var rig = new Rig();
        await rig.ClaimAsync();
        foreach (byte destination in new byte[] { Local, 0xFE, 0xFF })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.RequestAsync(0xFECB, destination, Window));
        foreach (uint pgn in new uint[] { 0x40000, 0xE800, 0xEA00, 0xEB00, 0xEC00, 0xEE00 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.RequestAsync(pgn, A, Window));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.RequestAsync(0xFECB, A, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.RequestAllAsync(0xFECB, TimeSpan.Zero));
        rig.Bus.TransmitCount.Should().Be(1);
    }
}
