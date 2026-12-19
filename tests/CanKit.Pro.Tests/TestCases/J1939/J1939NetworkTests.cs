using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.Addressing;
using CanKit.Pro.J1939;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

/// <summary>Network discovery (#678) across address claiming, Cannot Claim and global
/// Request-PGN (FR-J1939-003, FR-J1939-004 and FR-J1939-005).</summary>
public class J1939NetworkTests : IClassFixture<VirtualAdapterFixture>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(700);
    private static readonly J1939Name Local = J1939Name.Decompose(100);
    private static readonly J1939Name A = J1939Name.Decompose(0x8112233445566701);
    private static readonly J1939Name B = J1939Name.Decompose(2);
    private static readonly J1939Name C = J1939Name.Decompose(3);

    private static string Session() => VirtualAdapterFixture.NewSession("j1939-discovery");

    private static CanFrame Claim(J1939Name name, byte address, byte destination = 0xFF)
        => CanFrame.Classic((int)J1939Id.ComposePgn(6, J1939Pgn.AddressClaimed, address, destination),
            name.ToBytes(), isExtendedFrame: true);

    private static async Task ClaimAsync(J1939NodeImpl node, byte address, VirtualClock clock, ProtocolActor actor)
    {
        var claim = node.ClaimAddressAsync(address);
        await clock.WaitUntilTimerArmedAsync(actor, node.Options.ClaimAnnounceTimeout, Timeout);
        await clock.AdvanceAsync(node.Options.ClaimAnnounceTimeout);
        await claim.WithTimeout(Timeout);
    }

    [Fact]
    public async Task Passive_listener_tracks_names_and_conflicts_without_sending_or_retaining_old_addresses()
    {
        using var bus = ControllableBus.Plain(Session());
        using var service = new CanBusService(bus);
        using var network = J1939Network.Listen(service);
        var changes = new List<J1939DeviceChangedEventArgs>();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        network.DeviceChanged += (_, e) =>
        {
            changes.Add(e);
            if (e.Device.Name == B && e.Device.Address == 0x82) done.TrySetResult(true);
        };

        bus.RaiseObserved(CanFrame.Classic(0x18EAFF40, new byte[] { 0, 0xEE, 0 }, true), false);
        bus.RaiseObserved(Claim(A, 0x80), false);
        var first = network.GetSnapshot().Single();
        bus.RaiseObserved(CanFrame.Classic(0x18FEF080, new byte[8], true), false);
        network.GetSnapshot().Single().Should().BeSameAs(first);
        bus.RaiseObserved(Claim(A, 0x80), false);
        var repeated = network.GetSnapshot().Single();
        repeated.Should().NotBeSameAs(first);
        repeated.LastSeen.Should().BeOnOrAfter(first.LastSeen);
        repeated.LastSeen.Offset.Should().Be(TimeSpan.Zero);

        bus.RaiseObserved(Claim(B, 0x80), false);
        bus.RaiseObserved(Claim(A, 0x81), false);
        bus.RaiseObserved(Claim(B, 0xFE), false);
        bus.RaiseObserved(Claim(C, 0xFE), false);
        bus.RaiseObserved(Claim(C, 0x80), false);
        bus.RaiseObserved(Claim(B, 0x82), false);
        await done.Task.WithTimeout(Timeout);

        changes.Should().HaveCount(7);
        changes[0].Previous.Should().BeNull();
        changes[1].Device.Name.Should().Be(B);
        changes[1].ConflictingNames.Should().Equal(A);
        changes[2].Previous.Should().BeSameAs(repeated);
        changes[2].Device.Address.Should().Be(0x81);
        changes[3].Device.Address.Should().BeNull();
        changes[4].ConflictingNames.Should().BeEmpty();
        changes[5].ConflictingNames.Should().BeEmpty("both NAMEs have vacated 0x80");
        changes[6].Previous!.Address.Should().BeNull();
        first.Address.Should().Be(0x80, "an older snapshot stays unchanged");
        network.GetSnapshot().Select(d => (d.Name, d.Address)).Should().Equal(
            (B, (byte?)0x82), (C, (byte?)0x80), (A, (byte?)0x81));
        await Assert.ThrowsAsync<InvalidOperationException>(() => network.DiscoverAsync(Window));
        bus.TransmitCount.Should().Be(0);
        network.Dispose();
        service.SubscriptionCount.Should().Be(0);
    }

    [Fact]
    public async Task Address_zero_conflicts_only_with_another_claim_for_zero()
    {
        using var bus = ControllableBus.Plain(Session());
        using var service = new CanBusService(bus);
        using var network = J1939Network.Listen(service);
        var claim = new TaskCompletionSource<J1939DeviceChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        network.DeviceChanged += (_, e) =>
        {
            if (e.Device.Name == C) claim.TrySetResult(e);
        };

        bus.RaiseObserved(Claim(A, 0xFE), false); // Cannot Claim
        bus.RaiseObserved(Claim(B, 0x00), false);
        bus.RaiseObserved(Claim(C, 0x00), false);

        (await claim.Task.AsTaskWithTimeout(Timeout)).ConflictingNames.Should().Equal(B);
    }

    [Fact]
    public void Opening_requires_a_service_or_a_node_with_access_to_its_bus()
    {
        Assert.Throws<ArgumentNullException>(() => J1939Network.Listen(null!));
        Assert.Throws<ArgumentNullException>(() => J1939Network.Observe(null!));
        using var external = new CANopen.Cia510.Cia510TestNode();
        Assert.Throws<NotSupportedException>(() => J1939Network.Observe(external));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_or_closed_subscription_ends_observation(bool fault)
    {
        var error = new InvalidOperationException();
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new StarvedReaderBusService
        {
            ReaderFault = fault ? error : null,
            EndSubscriptionOnWake = !fault,
            OnSubscriptionDisposed = () => closed.TrySetResult(true),
        };
        using var network = J1939Network.Listen(service);
        network.BackgroundExceptionOccurred += (_, ex) => report.TrySetResult(ex);
        service.WakeReader();
        await closed.Task.WithTimeout(Timeout);
        if (fault) (await report.Task.AsTaskWithTimeout(Timeout)).Should().BeSameAs(error);
        Assert.Throws<ObjectDisposedException>(() => network.GetSnapshot());
        service.IsDisposed.Should().BeFalse();
    }

    [Fact]
    public async Task A_reader_that_wakes_after_disposal_does_not_drain_claims()
    {
        int disposed = 0;
        using var service = new StarvedReaderBusService
        {
            AllowWakeAfterCancellation = true,
            OnSubscriptionDisposed = () => Interlocked.Increment(ref disposed),
        };
        using var network = J1939Network.Listen(service);
        network.ReaderCompletion.IsCompleted.Should().BeFalse();
        network.Dispose();
        service.WakeReader();
        await network.ReaderCompletion.WithTimeout(Timeout);

        service.PumpDrained.IsCompleted.Should().BeFalse("the disposed observer must not read the subscription");
        disposed.Should().Be(1);
        service.IsDisposed.Should().BeFalse();
    }

    [Fact]
    public void Process_fatal_exceptions_are_not_classified_as_background_failures()
    {
        J1939Network.IsFatal(new OutOfMemoryException()).Should().BeTrue();
        J1939Network.IsFatal(new StackOverflowException()).Should().BeTrue();
        J1939Network.IsFatal(new AccessViolationException()).Should().BeTrue();
        J1939Network.IsFatal(new InvalidOperationException()).Should().BeFalse();
    }

    [Fact]
    public async Task A_throwing_handler_cannot_hide_a_claim_from_other_handlers()
    {
        using var bus = ControllableBus.Plain(Session());
        using var service = new CanBusService(bus);
        using var network = J1939Network.Listen(service);
        var error = new InvalidOperationException();
        var report = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var heard = new TaskCompletionSource<J1939Name>(TaskCreationOptions.RunContinuationsAsynchronously);
        network.BackgroundExceptionOccurred += (_, ex) => report.TrySetResult(ex);
        network.DeviceChanged += (_, _) => throw error;
        network.DeviceChanged += (_, e) => heard.TrySetResult(e.Device.Name);
        bus.RaiseObserved(Claim(A, 0x80), false);
        (await heard.Task.AsTaskWithTimeout(Timeout)).Should().Be(A);
        (await report.Task.AsTaskWithTimeout(Timeout)).Should().BeSameAs(error);
    }

    [Theory]
    [InlineData(typeof(OutOfMemoryException))]
    [InlineData(typeof(StackOverflowException))]
    [InlineData(typeof(AccessViolationException))]
    public async Task A_fatal_handler_failure_stops_only_the_current_notification(Type exceptionType)
    {
        using var bus = ControllableBus.Plain(Session());
        using var service = new CanBusService(bus);
        using var network = J1939Network.Listen(service);
        var failure = (Exception)Activator.CreateInstance(exceptionType)!;
        var heard = new TaskCompletionSource<J1939Name>(TaskCreationOptions.RunContinuationsAsynchronously);
        network.DeviceChanged += (_, e) =>
        {
            if (e.Device.Name == A) throw failure;
        };
        network.DeviceChanged += (_, e) => heard.TrySetResult(e.Device.Name);

        bus.RaiseObserved(Claim(A, 0x80), false);
        bus.RaiseObserved(Claim(B, 0x81), false);

        (await heard.Task.AsTaskWithTimeout(Timeout)).Should().Be(B);
    }

    [Fact]
    public void Invalid_claims_are_ignored()
    {
        using var bus = ControllableBus.Plain(Session());
        using var service = new CanBusService(bus);
        using var network = J1939Network.Listen(service);
        bus.RaiseObserved(Claim(A, 0xFF), false);
        bus.RaiseObserved(Claim(A, 0x81, 0x33), false);
        bus.RaiseObserved(Claim(A, 0xFE, 0x33), false);
        bus.RaiseObserved(CanFrame.Classic(0x18EEFF81, new byte[7], true), false);
        bus.RaiseObserved(CanFrame.Classic(0x18EEFF81, A.ToBytes(), true, isErrorFrame: true), false);
        bus.RaiseObserved(CanFrame.Classic(0x18EEFF81, Array.Empty<byte>(), true, isRemoteFrame: true), false);
        bus.RaiseObserved(CanFrame.Fd(0x18EEFF81, A.ToBytes(), isExtendedFrame: true), false);
        bus.RaiseObserved(CanFrame.Classic(0x781, A.ToBytes()), false);
        network.GetSnapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task Global_scan_reaches_two_virtual_peers_and_their_request_handlers()
    {
        using var clock = new VirtualClock();
        string session = Session();
        using var localBus = VirtualAdapterFixture.Open(session, 0);
        using var busA = VirtualAdapterFixture.Open(session, 1);
        using var busB = VirtualAdapterFixture.Open(session, 2);
        var actor = clock.NewActor();
        var actorA = clock.NewActor();
        var actorB = clock.NewActor();
        using var service = new ClockedCanBusService(localBus, clock.NewActor());
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        using var peerA = new J1939NodeImpl(new CanBusService(busA), new J1939NodeOptions(A), true, actorA);
        using var peerB = new J1939NodeImpl(new CanBusService(busB), new J1939NodeOptions(B), true, actorB);
        await ClaimAsync(node, 0x30, clock, actor);
        await ClaimAsync(peerA, 0x80, clock, actorA);
        await ClaimAsync(peerB, 0x81, clock, actorB);

        var request = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        peerA.MessageReceived += (_, message) => request.TrySetResult(message);
        using var network = J1939Network.Observe(node);
        var both = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        network.DeviceChanged += (_, _) =>
        {
            if (network.GetSnapshot().Count == 2) both.TrySetResult(true);
        };
        var scan = network.DiscoverAsync(Window);
        var message = await request.Task.AsTaskWithTimeout(Timeout);
        message.Pgn.Should().Be(59904);
        message.SourceAddress.Should().Be(0x30);
        message.DestinationAddress.Should().Be(0xFF);
        message.Payload.ToArray().Should().Equal(0, 0xEE, 0);
        await both.Task.WithTimeout(Timeout);
        await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        await clock.AdvanceAsync(Window);
        var devices = await scan.AsTaskWithTimeout(Timeout);
        devices.Select(d => (d.Name, d.Address)).Should().Equal((B, (byte?)0x81), (A, (byte?)0x80));
    }

    [Fact]
    public async Task Scan_includes_inline_answers_and_repeats_but_excludes_older_and_late_claims()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(Session());
        using var service = new ClockedCanBusService(bus, clock.NewActor());
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        using var network = J1939Network.Observe(node);
        await ClaimAsync(node, 0x30, clock, actor);
        network.GetSnapshot().Should().BeEmpty("the node's own echo is not a participant");
        bus.RaiseObserved(Claim(A, 0x80), false);
        bus.RaiseObserved(Claim(B, 0xFE), false);
        node.AfterSendGate = () =>
        {
            bus.RaiseObserved(Claim(C, 0x82), false);
            clock.Advance(TimeSpan.FromTicks(1));
        };
        bus.OnTransmitting = _ =>
        {
            bus.RaiseObserved(Claim(A, 0x80), true); // sibling sharing the host
            bus.RaiseObserved(Claim(B, 0xFE), false);
        };
        bus.EchoMode = EchoDelivery.Deferred;
        var scan = network.DiscoverAsync(Window);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, Timeout);
        network.GetSnapshot().Should().HaveCount(3);
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        await clock.AdvanceAsync(Window - TimeSpan.FromTicks(1));
        scan.IsCompleted.Should().BeFalse();
        bus.RaiseObserved(Claim(A, 0x81), false);
        clock.Advance(TimeSpan.FromTicks(2));
        bus.RaiseObserved(Claim(A, 0x83), false);
        await clock.SettleAsync();
        var result = await scan.AsTaskWithTimeout(Timeout);
        result.Select(d => (d.Name, d.Address)).Should().Equal((B, null), (A, (byte?)0x81));

        node.AfterSendGate = null;
        bus.OnTransmitting = null;
        bus.EchoMode = EchoDelivery.Synchronous;
        var empty = network.DiscoverAsync(Window);
        await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        await clock.AdvanceAsync(Window);
        (await empty.AsTaskWithTimeout(Timeout)).Should().BeEmpty();
        network.GetSnapshot().Single(d => d.Name == A).Address.Should().Be(0x83);
        bus.TransmitCount.Should().Be(3, "one local claim and two requests");
    }

    [Fact]
    public async Task A_service_without_host_timestamps_uses_the_local_clock()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(Session());
        using var service = new CanBusService(bus, () => 0);
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        await ClaimAsync(node, 0x30, clock, actor);
        using var network = J1939Network.Observe(node);
        var scan = network.DiscoverAsync(Window);
        await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        bus.RaiseObserved(Claim(A, 0x80), false);
        network.GetSnapshot().Single().Name.Should().Be(A);
        await clock.AdvanceAsync(Window);
        (await scan.AsTaskWithTimeout(Timeout)).Single().Name.Should().Be(A);
    }

    [Fact]
    public async Task A_delayed_TX_echo_cannot_extend_the_window_or_replace_a_timely_claim()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(Session());
        using var service = new ClockedCanBusService(bus, clock.NewActor());
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        await ClaimAsync(node, 0x30, clock, actor);
        using var network = J1939Network.Observe(node);
        bus.EchoMode = EchoDelivery.Deferred;
        var scan = network.DiscoverAsync(Window);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, Timeout);
        await clock.AdvanceAsync(Window - TimeSpan.FromTicks(1));
        bus.RaiseObserved(Claim(A, 0x80), false);
        await clock.AdvanceAsync(TimeSpan.FromTicks(2));
        bus.RaiseObserved(Claim(A, 0x81), false);
        bus.RaiseObserved(Claim(B, 0x82), false);
        // Force all three claims through the reader before the send can return its stamps.
        network.GetSnapshot().Single(d => d.Name == A).Address.Should().Be(0x81);
        scan.IsCompleted.Should().BeFalse();
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        var result = await scan.AsTaskWithTimeout(Timeout); // no further advance
        result.Select(d => (d.Name, d.Address)).Should().Equal((A, (byte?)0x80));
        (await actor.NextTimerDelayAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Discovery_does_not_consume_a_contest_or_forward_claims_as_messages()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(Session());
        using var service = new ClockedCanBusService(bus, clock.NewActor());
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        using var network = J1939Network.Observe(node);
        var messages = new List<uint>();
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.MessageReceived += (_, m) =>
        {
            messages.Add(m.Pgn);
            if (m.Pgn == 0xFEF0) received.TrySetResult(true);
        };
        await ClaimAsync(node, 0x30, clock, actor);
        bus.RaiseObserved(Claim(B, 0x30), false);
        bus.RaiseObserved(CanFrame.Classic(0x18FEF080, new byte[8], true), false);
        await received.Task.WithTimeout(Timeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        messages.Should().Equal(0xFEF0u);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        network.GetSnapshot().Single().Name.Should().Be(B);
    }

    [Fact]
    public async Task Caller_can_cancel_while_the_request_is_waiting_for_its_echo()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(Session());
        using var service = new ClockedCanBusService(bus, clock.NewActor());
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        await ClaimAsync(node, 0x30, clock, actor);
        using var network = J1939Network.Observe(node);
        using var cancel = new CancellationTokenSource();
        bus.EchoMode = EchoDelivery.Deferred;
        var scan = network.DiscoverAsync(Window, cancel.Token);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, Timeout);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WithTimeout(Timeout));
        (await actor.NextTimerDelayAsync()).Should().BeNull();
        bus.RaiseObserved(Claim(A, 0x80), false);
        network.GetSnapshot().Single().Name.Should().Be(A);
    }

    [Fact]
    public async Task Preflight_send_failure_and_cancellation_leave_the_observer_reusable()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(Session());
        using var service = new ClockedCanBusService(bus, clock.NewActor());
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        int subscriptions = service.SubscriptionCount;
        using var network = J1939Network.Observe(node);
        await Assert.ThrowsAsync<J1939NoAddressException>(() => network.DiscoverAsync(Window));
        await ClaimAsync(node, 0x30, clock, actor);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => network.DiscoverAsync(TimeSpan.Zero));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => network.DiscoverAsync(Window, new CancellationToken(true)));
        bus.TransmitCount.Should().Be(1);
        bus.AcceptTransmit = false;
        await Assert.ThrowsAsync<J1939NodeException>(() => network.DiscoverAsync(Window));
        bus.AcceptTransmit = true;
        using var cancel = new CancellationTokenSource();
        var scan = network.DiscoverAsync(Window, cancel.Token);
        await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => network.DiscoverAsync(Window));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WithTimeout(Timeout));
        (await actor.NextTimerDelayAsync()).Should().BeNull();
        var retry = network.DiscoverAsync(Window);
        await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        await clock.AdvanceAsync(Window);
        (await retry.AsTaskWithTimeout(Timeout)).Should().BeEmpty();
        network.Dispose();
        service.SubscriptionCount.Should().Be(subscriptions);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => network.DiscoverAsync(Window));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Disposal_ends_a_pending_request_or_window(bool disposeNode, bool duringSend)
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(Session());
        using var service = new ClockedCanBusService(bus, clock.NewActor());
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Local), false, actor);
        await ClaimAsync(node, 0x30, clock, actor);
        int subscriptions = service.SubscriptionCount;
        using var network = J1939Network.Observe(node);
        if (duringSend) bus.EchoMode = EchoDelivery.Deferred;
        var scan = network.DiscoverAsync(Window);
        if (duringSend) await bus.DeferredEchoes.WaitForEnqueuedAsync(1, Timeout);
        else await clock.WaitUntilTimerArmedAsync(actor, Window, Timeout);
        if (disposeNode) node.Dispose();
        else network.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => scan.WithTimeout(Timeout));
        (await actor.NextTimerDelayAsync()).Should().BeNull();
        service.SubscriptionCount.Should().Be(disposeNode ? 0 : subscriptions);
    }
}
