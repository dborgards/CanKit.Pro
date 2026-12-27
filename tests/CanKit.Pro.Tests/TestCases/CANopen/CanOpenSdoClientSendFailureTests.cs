using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// A client SDO request the bus does not send fails its transfer at once with
/// <see cref="CanOpenTransportException"/>, rather than by the SDO timeout (#197, FR-CO-034). The
/// failure is still raised on <see cref="ICanOpenNode.BackgroundExceptionOccurred"/> as well.
/// </summary>
/// <remarks>
/// The SDO timeout is set far past the test's own bound, so a transfer that is left to time out
/// fails the test instead of passing it late.
/// </remarks>
public class CanOpenSdoClientSendFailureTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);

    public static TheoryData<string> Transfers => new() { "upload", "download", "block upload" };

    [Theory]
    [MemberData(nameof(Transfers))]
    public async Task A_Rejected_Request_Fails_The_Transfer_With_The_Transport_Error(string transfer)
    {
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-send-fail-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        var reported = new BackgroundReports();
        client.BackgroundExceptionOccurred += reported.Add;
        bus.AcceptTransmit = false;

        Func<Task> act = transfer switch
        {
            "upload" => () => client.SdoUploadAsync(0x11, 0x1000, 0x00),
            "download" => () => client.SdoDownloadAsync(0x11, 0x1000, 0x00, new byte[] { 1, 2, 3, 4 }),
            _ => () => client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block),
        };

        await FluentActions.Awaiting(() => act().WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>();
        await reported.WaitForAsync(ex => ex is CanOpenTransportException);
    }

    public static TheoryData<string> BlockDownloadEndings => new() { "the server aborts", "the caller cancels" };

    // A block download sends a whole sub-block as one ordered batch. When the transfer ends while
    // the batch is still going -- the server aborted, or the caller cancelled -- the segments still
    // to go must not be sent: the server has no session for them any more and reads each as a
    // command specifier, a seqno of 0x20..0x3F being a classic download initiate.
    [Theory]
    [MemberData(nameof(BlockDownloadEndings))]
    public async Task A_Block_Download_That_Ends_Mid_SubBlock_Sends_No_More_Segments(string ending)
    {
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-block-end-{Guid.NewGuid():N}");
        var toServer = new List<byte[]>();
        bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID == CanOpenCobId.SdoRx(0x11)) lock (toServer) toServer.Add(frame.Data.ToArray());
        };
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        var payload = Enumerable.Range(0, 70).Select(i => (byte)(0x30 + i)).ToArray(); // ten segments
        using var cts = new CancellationTokenSource();
        var download = client.SdoDownloadAsync(0x11, 0x1000, 0x00, payload, SdoTransferMode.Block, cts.Token);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout); // the initiate
        bus.DeferredEchoes.ReleaseNext();
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
            SdoBlockFrames.BuildBlockDownloadInitResponse(0x1000, 0x00, serverCrcSupported: false, blockSize: 10)),
            isEcho: false);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(3, ShortTimeout); // segment 1, its confirmation held

        if (ending == "the server aborts")
        {
            bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
                SdoFrames.BuildAbort(0x1000, 0x00, (uint)SdoAbortCode.General)), isEcho: false);
            await FluentActions.Awaiting(() => download.WithTimeoutAsync(ShortTimeout))
                .Should().ThrowAsync<SdoAbortException>();
        }
        else
        {
            cts.Cancel();
            await FluentActions.Awaiting(() => download.WithTimeoutAsync(ShortTimeout))
                .Should().ThrowAsync<OperationCanceledException>();
        }

        // The transfer is over; let the batch carry on. A batch that ignores that sends nine more.
        bus.DeferredEchoes.ReleaseAll();
        // No signal says "nothing more is coming", so this is a negative window: it can only pass
        // falsely on a slow host, never fail falsely.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        bus.DeferredEchoes.ReleaseAll();

        byte[][] sent;
        lock (toServer) sent = toServer.ToArray();
        sent.Length.Should().Be(ending == "the server aborts" ? 2 : 3,
            "the initiate and segment 1 -- and, after a cancel, the abort -- and nothing after");
    }

    public static TheoryData<string> Uploads => new() { "upload", "block upload" };

    [Theory]
    [MemberData(nameof(Uploads))]
    public async Task A_Confirmation_That_Fails_After_The_Sdo_Timeout_Still_Ends_The_Transfer(string transfer)
    {
        // The confirmation window (CanBusService.DefaultConfirmTimeout) is longer than this SDO
        // timeout, and the echo is never delivered: the timeout elapses first, then the send
        // fails. Nothing reached the server, so the transfer must end with the send failure.
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-late-fail-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(50) });
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        Func<Task> act = transfer == "upload"
            ? () => client.SdoUploadAsync(0x11, 0x1000, 0x00)
            : () => client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block);

        await FluentActions.Awaiting(() => act().WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>();
    }

    [Theory]
    [MemberData(nameof(Uploads))]
    public async Task A_Confirmation_That_Arrives_After_The_Sdo_Timeout_Leaves_The_Timeout_Standing(string transfer)
    {
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-late-ok-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(50) });
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        var upload = transfer == "upload"
            ? client.SdoUploadAsync(0x11, 0x1000, 0x00)
            : client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout);
        // Whether or not the SDO timeout has elapsed by now, a confirmed request that nobody
        // answers ends in the timeout: the send outcome only overrides it when the send failed.
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        bus.DeferredEchoes.ReleaseAll();

        var abort = (await FluentActions.Awaiting(() => upload.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<SdoAbortException>()).Which;
        abort.AbortCode.Should().Be((uint)SdoAbortCode.SdoProtocolTimedOut);
        abort.Origin.Should().Be(SdoAbortOrigin.Local);
    }

    [Fact]
    public async Task An_Answer_After_The_Sdo_Timeout_Does_Not_Revive_The_Transfer()
    {
        // The SDO timeout has elapsed with the request unconfirmed. An answer arriving then is
        // not taken: the transfer is waiting only for its send's outcome.
        //
        // No wall clock decides anything here (#362). The SDO timeout is measured on a clock the
        // test moves -- on the wall clock the test assumed a 50 ms timer had fired within a
        // 200 ms sleep -- and the request's confirmation is the test's to complete, not a held
        // echo, which CanBusService would have failed after its own one-second confirm timeout.
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-late-answer-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        var clock = new ManualTimeSource();
        var sdoTimeout = TimeSpan.FromMilliseconds(50);
        using var client = new CanOpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = sdoTimeout }, ownsService: false, clock);
        var requestConfirmation = new TaskCompletionSource<TxConfirmation>();
        var requestSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Hold = frame =>
        {
            if ((uint)frame.ID == CanOpenCobId.SdoTx(0x7F))
            {
                probeAnswered.TrySetResult(true);
                return null;
            }

            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11) || frame.Data.Span[0] != SdoFrames.CcsUploadInit) return null;
            requestSent.TrySetResult(true);
            return requestConfirmation.Task;
        };

        var upload = client.SdoUploadAsync(0x11, 0x1000, 0x00);
        await requestSent.Task.WithTimeoutAsync(ShortTimeout); // the request, unconfirmed
        _ = client.State; // two actor round-trips: the deadline armed with the request is armed
        _ = client.State;
        clock.Advance(sdoTimeout + TimeSpan.FromMilliseconds(1));
        _ = client.State; // ... and, past it, has fired
        _ = client.State;
        upload.IsCompleted.Should().BeFalse("the timeout waits for the unconfirmed request's outcome");
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
            new byte[] { 0x43, 0x00, 0x10, 0x00, 0x91, 0x01, 0x0F, 0x00 }), isEcho: false);
        // A request to the node's own SDO server, raised after the answer: it is answered only
        // once the node has handled the answer, so the answer met the timed-out session.
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoRx(0x7F)),
            new byte[] { 0x40, 0x00, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00 }), isEcho: false);
        await probeAnswered.Task.WithTimeoutAsync(ShortTimeout);
        upload.IsCompleted.Should().BeFalse("the answer was not taken");
        requestConfirmation.SetResult(new TxConfirmation { Confirmed = true, Timestamp = DateTime.UtcNow });

        var abort = (await FluentActions.Awaiting(() => upload.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<SdoAbortException>()).Which;
        abort.AbortCode.Should().Be((uint)SdoAbortCode.SdoProtocolTimedOut);
    }

    [Fact]
    public async Task A_Transmit_That_Throws_Fails_The_Transfer_With_A_Transport_Error()
    {
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-send-throws-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        var reported = new BackgroundReports();
        client.BackgroundExceptionOccurred += reported.Add;
        bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID == CanOpenCobId.SdoRx(0x11)) throw new InvalidOperationException("adapter fault");
        };

        var failure = (await FluentActions.Awaiting(() => client.SdoUploadAsync(0x11, 0x1000, 0x00).WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>()).Which;
        failure.InnerException.Should().BeOfType<InvalidOperationException>();
        // The event carries that same failure; delivered on the thread pool, so awaited (#356, T-2).
        await reported.WaitForAsync(ex => ReferenceEquals(ex, failure));
    }

    [Fact]
    public async Task A_Block_Segment_Whose_Transmit_Throws_Fails_The_Transfer()
    {
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-seg-throws-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        var accepted = 0;
        bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return;
            if ((frame.Data.Span[0] & 0xE1) == SdoBlockFrames.CcsBlockDownloadInitBase && Interlocked.Exchange(ref accepted, 1) == 0)
            {
                _ = Task.Run(() => bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
                    SdoBlockFrames.BuildBlockDownloadInitResponse(0x1000, 0x00, serverCrcSupported: false, blockSize: 127)),
                    isEcho: false));
                return;
            }

            throw new InvalidOperationException("adapter fault");
        };

        await FluentActions.Awaiting(() => client.SdoDownloadAsync(0x11, 0x1000, 0x00, new byte[20], SdoTransferMode.Block)
                .WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>();
    }

    [Fact]
    public async Task A_Send_Outcome_After_Dispose_Is_Dropped()
    {
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-outcome-dispose-{Guid.NewGuid():N}");
        // `using` as well as the explicit Dispose below: that one is the state under test, and
        // `using` still disposes if a wait before it throws.
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        var upload = client.SdoUploadAsync(0x11, 0x1000, 0x00);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout);
        client.Dispose();
        bus.DeferredEchoes.ReleaseAll(); // the confirmation now lands on a disposed node

        await FluentActions.Awaiting(() => upload.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<ObjectDisposedException>("disposal completed the transfer, and nothing else reports it");
    }

    [Fact]
    public async Task A_Service_Disposed_Under_A_Pending_Send_Fails_The_Transfer()
    {
        // Disposing the shared service cancels the pending send: the frame was not confirmed,
        // and the transfer must hear that rather than wait for its SDO timeout.
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-service-dispose-{Guid.NewGuid():N}");
        // `using` as well as the explicit Dispose below, which is the event under test.
        using var service = new CanBusService(bus);
        using var client = CanOpen.OpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) }, leaveOpen: true);
        var reported = new BackgroundReports();
        client.BackgroundExceptionOccurred += reported.Add;
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        var upload = client.SdoUploadAsync(0x11, 0x1000, 0x00);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout);
        service.Dispose();

        var failure = (await FluentActions.Awaiting(() => upload.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>()).Which;
        // The outage is reported on the background event as well; delivered on the thread pool,
        // so awaited (#356, T-2).
        await reported.WaitForAsync(ex => ReferenceEquals(ex, failure));
    }

    [Fact]
    public async Task A_Lost_Echo_Of_An_Answered_Send_Does_Not_Fail_The_Upload()
    {
        // The server answers the last sub-block ack with its end frame, so the ack reached it.
        // The ack's confirmation then fails -- a lost echo -- while the end acknowledgement is
        // still being sent. That failure must not fail an upload the server has completed. The
        // test decides both confirmations itself, in that order, so no clock is involved.
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-lost-echo-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        using var client = CanOpen.OpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) }, leaveOpen: true);
        var server = unchecked((int)CanOpenCobId.SdoTx(0x11));
        var ackConfirmation = new TaskCompletionSource<TxConfirmation>();
        var endAckConfirmation = new TaskCompletionSource<TxConfirmation>();
        var endAckSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Hold = frame =>
        {
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return null;
            var cs = frame.Data.Span[0];
            if ((cs & 0xE3) == SdoBlockFrames.CcsBlockUploadInitBase)
            {
                Answer(bus, server, SdoBlockFrames.BuildBlockUploadInitResponse(
                    0x1000, 0x00, serverCrcSupported: false, sizeIndicated: true, totalSize: 4));
                return null;
            }

            if (cs == SdoBlockFrames.CcsBlockUploadStart)
            {
                Answer(bus, server, SdoBlockFrames.BuildSegment(seqno: 1, isLastSegment: true, new byte[] { 1, 2, 3, 4 }));
                return null;
            }

            if (cs == SdoBlockFrames.CcsBlockUploadSubBlockAck)
            {
                Answer(bus, server, SdoBlockFrames.BuildEnd(
                    SdoBlockFrames.ScsBlockUploadEndBase, unusedBytesInLastSegment: 3, crc: 0));
                return ackConfirmation.Task;
            }

            if (cs == SdoBlockFrames.CcsBlockUploadEndResponse)
            {
                endAckSent.TrySetResult(true);
                return endAckConfirmation.Task;
            }

            return null;
        };

        var upload = client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block);
        await endAckSent.Task.WithTimeoutAsync(ShortTimeout);
        // Without RunContinuationsAsynchronously the node's continuation runs inside SetResult,
        // so the ack's outcome is posted to the node before the end acknowledgement's is.
        ackConfirmation.SetResult(new TxConfirmation
        {
            Confirmed = false,
            FailureReason = TxConfirmFailureReason.Timeout,
            Timestamp = DateTime.UtcNow,
        });
        endAckConfirmation.SetResult(new TxConfirmation { Confirmed = true, Timestamp = DateTime.UtcNow });

        var data = await upload.WithTimeoutAsync(ShortTimeout);
        data.Should().Equal(1, 2, 3, 4);
    }

    // #730: pause the third segment after its generation check but before the
    // service forwards it. A partial ACK starts a competing batch on the same node.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_Block_Retry_Cannot_Overtake_An_In_Progress_Handoff(bool upload, bool asyncDriver)
    {
        var session = VirtualAdapterFixture.NewSession("sdo-handoff");
        using var bus = !asyncDriver ? ControllableBus.EchoCapable(session)
            : upload ? ControllableBus.Plain(session) : ControllableBus.FlaggedEchoInNormalMode(session);
        using var inner = new CanBusService(bus);
        using var service = new HeldConfirmationService(inner);
        using var node = new CanOpenNode(service, 0x7F, new CanOpenNodeOptions(),
            ownsService: false, timeSource: new ManualTimeSource());
        int tx = upload ? 0x5FF : 0x611;
        int rx = upload ? 0x67F : 0x591;
        var sent = new ConcurrentQueue<byte[]>();
        using var resume = new ManualResetEventSlim();
        var original = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var accept = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Resume()
        {
            resume.Set();
            accept.TrySetResult(true);
        }

        // Release the original only once the retry meets the occupied gate.
        // Without serialization the retry reaches OnTransmitting first instead.
        node.OrderedFrameTurnForTests = turn =>
        {
            if (!turn.IsCompleted) Resume();
        };
        void PartialAck() => Answer(bus, rx, new byte[] { 0xA2, 1, 3, 0, 0, 0, 0, 0 });
        bool Third(CanFrame frame) => frame.ID == tx && frame.Data.Span[0] == 3;
        if (asyncDriver)
        {
            // In normal mode only segment 3 returns an incomplete TransmitAsync.
            // Issue the ACK when the service has begun waiting for acceptance.
            inner.ArmConfirmTimeout = (source, _) => source.CancelAfter(ShortTimeout + ShortTimeout);
            node.OrderedFrameSendForTests = send =>
            {
                if (!send.IsCompleted) PartialAck();
            };
            bus.TransmitAsyncOverride = frame => Third(frame) ? AcceptLater(frame) : null;

            async Task<int> AcceptLater(CanFrame frame)
            {
                await accept.Task.WithTimeoutAsync(ShortTimeout);
                return bus.Transmit(frame);
            }
        }
        else
        {
            service.Hold = frame =>
            {
                if (Third(frame))
                {
                    PartialAck();
                    if (!resume.Wait(ShortTimeout)) throw new TimeoutException("Retry did not start.");
                }
                return null;
            };
        }
        bus.OnTransmitting = frame =>
        {
            if (frame.ID != tx) return;
            var data = frame.Data.ToArray();
            if (data[0] == 0xC6)
            {
                Answer(bus, rx, upload
                    ? new byte[] { 0xA3, 0, 0, 0, 0, 0, 0, 0 }
                    : new byte[] { 0xA0, 0, 0x10, 0, 4, 0, 0, 0 });
                return;
            }
            if (data[0] == 0xC1)
            {
                Answer(bus, rx, new byte[] { 0xA1, 0, 0, 0, 0, 0, 0, 0 });
                end.TrySetResult(true);
                return;
            }
            sent.Enqueue(data);
            if (data[0] == 3) original.TrySetResult(true);
            if (data[0] == 1 && data[1] == 8) Resume(); // fallback if the retry overtakes
            if (data[0] == 0x83) Answer(bus, rx, new byte[] { 0xA2, 3, 3, 0, 0, 0, 0, 0 });
        };

        var value = Enumerable.Range(1, 28).Select(i => (byte)i).ToArray();
        if (upload)
        {
            node.ObjectDictionary.AddDomain(0x2100, 0, value, OdAccess.ReadOnly);
            Answer(bus, rx, SdoBlockFrames.BuildBlockUploadInit(0x2100, 0, clientCrcSupported: false, blockSize: 4, pst: 0));
            await end.Task.WithTimeoutAsync(ShortTimeout);
        }
        else
        {
            await node.SdoDownloadAsync(0x11, 0x1000, 0, value, SdoTransferMode.Block).WithTimeoutAsync(ShortTimeout);
        }
        await original.Task.WithTimeoutAsync(ShortTimeout);
        sent.Select(f => f[0]).Should().Equal(1, 2, 3, 1, 2, 0x83);
        sent.Skip(3).SelectMany(f => f.Skip(1)).Should().Equal(value.Skip(7));
    }

    // #730: a receiver can report a gap as soon as it sees segment 3 without
    // segment 2. Hold 3's local confirmation until the new block is on the bus.
    [Fact]
    public async Task A_Partial_Ack_Stops_The_Previous_Download_Batch()
    {
        using var bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("sdo-early-ack"));
        using var inner = new CanBusService(bus);
        using var service = new HeldConfirmationService(inner);
        using var client = new CanOpenNode(service, 0x7F, new CanOpenNodeOptions(),
            ownsService: false, timeSource: new ManualTimeSource());
        var original = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retrySeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new ConcurrentQueue<byte[]>();
        int outcomes = 0;
        client.AfterSdoClientSendOutcomeForTests = () =>
        {
            // Initiate, three segment confirmations, and batch completion.
            // A stale fourth segment would reach the wire before the fifth outcome.
            if (++outcomes == 5) settled.TrySetResult(true);
        };
        service.Hold = frame =>
        {
            if ((uint)frame.ID != 0x611) return null;
            var data = frame.Data.ToArray();
            if (data[0] == 0xC6)
            {
                Answer(bus, 0x591, new byte[] { 0xA0, 0, 0x10, 0, 4, 0, 0, 0 });
                return null;
            }
            if (data[0] == 0xC1)
            {
                Answer(bus, 0x591, new byte[] { 0xA1, 0, 0, 0, 0, 0, 0, 0 });
                return null;
            }

            sent.Enqueue(data);
            if (data[0] == 3)
            {
                Answer(bus, 0x591, new byte[] { 0xA2, 1, 3, 0, 0, 0, 0, 0 });
                return original.Task;
            }
            if (data[0] == 1 && data[1] == 8)
            {
                retrySeen.TrySetResult(true);
                return retry.Task;
            }
            if (data[0] == 0x83) Answer(bus, 0x591, new byte[] { 0xA2, 3, 3, 0, 0, 0, 0, 0 });
            return null;
        };

        var value = Enumerable.Range(1, 28).Select(i => (byte)i).ToArray();
        var put = client.SdoDownloadAsync(0x11, 0x1000, 0, value, SdoTransferMode.Block);
        await retrySeen.Task.WithTimeoutAsync(ShortTimeout);
        original.SetResult(new TxConfirmation { Confirmed = true, Timestamp = DateTime.UtcNow });
        await settled.Task.WithTimeoutAsync(ShortTimeout);
        sent.Select(f => f[0]).Should().Equal(1, 2, 3, 1);
        retry.SetResult(new TxConfirmation { Confirmed = true, Timestamp = DateTime.UtcNow });
        await put.WithTimeoutAsync(ShortTimeout);
        sent.Select(f => f[0]).Should().Equal(1, 2, 3, 1, 2, 0x83);
        sent.Take(1).Concat(sent.Skip(3)).SelectMany(f => f.Skip(1)).Should().Equal(value);
    }

    // C12: the request timer measures how long the server has been silent, and during a sub-block
    // the server has nothing to answer yet. A sub-block that takes longer to send than SdoTimeout
    // (127 segments at 10 kbit/s) used to use the timer up before the ACK could even be asked
    // for, and the timeout that fired during the batch discarded the healthy server's ACK. On a
    // clock the test drives: three segments, each confirmed 600 ms after the one before, against
    // a 1 s timeout. No single gap reaches the timeout; the sum of them does.
    [Fact]
    public async Task A_SubBlock_Longer_Than_The_Sdo_Timeout_Does_Not_Time_Out_Before_Its_Ack()
    {
        using var clock = new VirtualClock();
        var confirmationActor = clock.NewActor();
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-block-long-{Guid.NewGuid():N}");
        var toServer = new List<byte[]>();
        bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID == CanOpenCobId.SdoRx(0x11)) lock (toServer) toServer.Add(frame.Data.ToArray());
        };
        using var service = new ClockedCanBusService(bus, confirmationActor);
        using var client = new CanOpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(1) }, ownsService: false,
            timeSource: confirmationActor.TimeSource);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        var payload = Enumerable.Range(0, 21).Select(i => (byte)(0x30 + i)).ToArray(); // three segments
        var download = client.SdoDownloadAsync(0x11, 0x1000, 0x00, payload, SdoTransferMode.Block);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout); // the initiate
        bus.DeferredEchoes.ReleaseNext();
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
            SdoBlockFrames.BuildBlockDownloadInitResponse(0x1000, 0x00, serverCrcSupported: false, blockSize: 3)),
            isEcho: false);

        for (var segment = 1; segment <= 3; segment++)
        {
            await bus.DeferredEchoes.WaitForEnqueuedAsync(2 + segment, ShortTimeout);
            _ = client.State; // two actor round-trips: every timer the last step armed is armed
            _ = client.State;
            await clock.WaitUntilTimerArmedAsync(confirmationActor, TimeSpan.FromSeconds(1), ShortTimeout);
            await clock.AdvanceAsync(TimeSpan.FromMilliseconds(600));
            await clock.WaitUntilTimerArmedAsync(confirmationActor, TimeSpan.FromMilliseconds(400), ShortTimeout);
            _ = client.State;
            _ = client.State;
            bus.DeferredEchoes.ReleaseNext();
        }

        // 1.8 s of the virtual clock have passed since the initiate response, 1 s being the timeout.
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
            SdoBlockFrames.BuildSubBlockAck(SdoBlockFrames.ScsBlockDownloadSubBlockAck, lastAckedSeq: 3, nextBlockSize: 3)),
            isEcho: false);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(6, ShortTimeout); // the end request

        download.IsCompleted.Should().BeFalse("the transfer is waiting for the end response, not timed out");
        byte[] last;
        lock (toServer) last = toServer[^1];
        last[0].Should().Be(SdoBlockFrames.CcsBlockDownloadEndBase, "three full segments leave no unused byte");
    }

    // The other side of C12: a segment whose confirmation takes longer than the timeout alone is
    // a send that is stuck, and the timeout stands. The confirmation arriving late does not
    // restart a timer that has already decided; the transfer ends in the timeout abort once the
    // batch is over.
    [Fact]
    public async Task A_Segment_Confirmed_After_The_Timeout_Does_Not_Revive_The_Block_Download()
    {
        using var clock = new VirtualClock();
        var confirmationActor = clock.NewActor();
        using var bus = ControllableBus.DeferredEchoCapable($"canopen-sdo-block-late-{Guid.NewGuid():N}");
        using var service = new ClockedCanBusService(bus, confirmationActor);
        // Let the protocol timeout decide before RawCan's unchanged one-second deadline:
        // a late but still transport-valid confirmation must not revive the transfer.
        var sdoTimeout = TimeSpan.FromMilliseconds(500);
        using var client = new CanOpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = sdoTimeout }, ownsService: false,
            timeSource: confirmationActor.TimeSource);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout); // the boot-up
        bus.DeferredEchoes.ReleaseAll();

        var payload = Enumerable.Range(0, 14).Select(i => (byte)(0x30 + i)).ToArray(); // two segments
        var download = client.SdoDownloadAsync(0x11, 0x1000, 0x00, payload, SdoTransferMode.Block);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout); // the initiate
        bus.DeferredEchoes.ReleaseNext();
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoTx(0x11)),
            SdoBlockFrames.BuildBlockDownloadInitResponse(0x1000, 0x00, serverCrcSupported: false, blockSize: 2)),
            isEcho: false);

        await bus.DeferredEchoes.WaitForEnqueuedAsync(3, ShortTimeout); // segment 1, unconfirmed
        _ = client.State;
        _ = client.State;
        await clock.WaitUntilTimerArmedAsync(confirmationActor, TimeSpan.FromSeconds(1), ShortTimeout);
        await clock.AdvanceAsync(sdoTimeout + TimeSpan.FromTicks(sdoTimeout.Ticks / 2));
        await clock.WaitUntilTimerArmedAsync(confirmationActor, TimeSpan.FromMilliseconds(250), ShortTimeout);
        _ = client.State;
        _ = client.State;
        bus.DeferredEchoes.ReleaseNext();
        await bus.DeferredEchoes.WaitForEnqueuedAsync(4, ShortTimeout); // segment 2
        bus.DeferredEchoes.ReleaseNext();

        var abort = (await FluentActions.Awaiting(() => download.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<SdoAbortException>()).Which;
        abort.AbortCode.Should().Be((uint)SdoAbortCode.SdoProtocolTimedOut);
    }

    [Fact]
    public async Task A_Block_Timeout_With_Its_Send_Confirmed_Ends_In_The_Timeout_Abort()
    {
        // Nobody answers; the request is confirmed at once, so the timeout decides as before.
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-timeout-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(200) });

        var abort = (await FluentActions.Awaiting(() => client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block)
                .WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<SdoAbortException>()).Which;
        abort.AbortCode.Should().Be((uint)SdoAbortCode.SdoProtocolTimedOut);
        abort.Origin.Should().Be(SdoAbortOrigin.Local);
    }

    [Fact]
    public async Task A_Server_Frame_While_The_End_Acknowledgement_Is_Pending_Is_Ignored()
    {
        // The upload is decided once its end frame is taken. A frame that would otherwise abort
        // it -- an unknown command specifier -- arrives while the end acknowledgement is still
        // unconfirmed and must be ignored. A request to the node's own SDO server, sent after it
        // on the same bus, is answered only once the node has handled that frame, so its answer
        // marks the point from which the acknowledgement may be confirmed.
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-decided-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        using var client = CanOpen.OpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) }, leaveOpen: true);
        var server = unchecked((int)CanOpenCobId.SdoTx(0x11));
        var endAckConfirmation = new TaskCompletionSource<TxConfirmation>();
        var endAckSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Hold = frame =>
        {
            if ((uint)frame.ID == CanOpenCobId.SdoTx(0x7F))
            {
                probeAnswered.TrySetResult(true);
                return null;
            }

            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return null;
            var cs = frame.Data.Span[0];
            if ((cs & 0xE3) == SdoBlockFrames.CcsBlockUploadInitBase)
            {
                Answer(bus, server, SdoBlockFrames.BuildBlockUploadInitResponse(
                    0x1000, 0x00, serverCrcSupported: false, sizeIndicated: true, totalSize: 4));
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadStart)
            {
                Answer(bus, server, SdoBlockFrames.BuildSegment(seqno: 1, isLastSegment: true, new byte[] { 1, 2, 3, 4 }));
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadSubBlockAck)
            {
                Answer(bus, server, SdoBlockFrames.BuildEnd(
                    SdoBlockFrames.ScsBlockUploadEndBase, unusedBytesInLastSegment: 3, crc: 0));
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadEndResponse)
            {
                endAckSent.TrySetResult(true);
                return endAckConfirmation.Task;
            }

            return null;
        };

        var upload = client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block);
        await endAckSent.Task.WithTimeoutAsync(ShortTimeout);
        bus.RaiseObserved(CanFrame.Classic(server, new byte[] { 0xE5, 0, 0, 0, 0, 0, 0, 0 }), isEcho: false);
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoRx(0x7F)),
            new byte[] { 0x40, 0x00, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00 }), isEcho: false);
        await probeAnswered.Task.WithTimeoutAsync(ShortTimeout);
        endAckConfirmation.SetResult(new TxConfirmation { Confirmed = true, Timestamp = DateTime.UtcNow });

        var data = await upload.WithTimeoutAsync(ShortTimeout);
        data.Should().Equal(1, 2, 3, 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Send_Outcome_Of_A_Cancelled_Block_Transfer_Touches_Nothing(bool nextTransferStarted)
    {
        // The block initiate is still unconfirmed when the caller cancels. Its outcome, failed,
        // arrives after the session is gone -- with no transfer to that server, or with the next
        // one already running -- and must fail neither.
        //
        // Wait until the first initiate actually reaches the service before cancelling it.
        // Sends run on the pool: cancelling earlier can prevent that initiate entirely, or
        // let the next transfer's initiate overtake it. Holding the first observed initiate
        // would then inject this failure into the next transfer itself (#505).
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-stale-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        using var client = new CanOpenNode(service, 0x7F,
            new CanOpenNodeOptions(), ownsService: false, new ManualTimeSource());
        var firstInitConfirmation = new TaskCompletionSource<TxConfirmation>();
        var firstInitSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextInitConfirmation = new TaskCompletionSource<TxConfirmation>();
        var nextInitSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcomeHandled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = unchecked((int)CanOpenCobId.SdoTx(0x11));
        var inits = 0;
        service.Hold = frame =>
        {
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return null;
            var cs = frame.Data.Span[0];
            if ((cs & 0xE3) == SdoBlockFrames.CcsBlockUploadInitBase)
            {
                if (Interlocked.Increment(ref inits) == 1)
                {
                    firstInitSent.TrySetResult(true);
                    return firstInitConfirmation.Task;
                }
                nextInitSent.TrySetResult(true);
                return nextInitConfirmation.Task;
            }
            if (cs == SdoBlockFrames.CcsBlockUploadStart)
                Answer(bus, server, SdoBlockFrames.BuildSegment(1, true, new byte[] { 1, 2, 3, 4 }));
            else if (cs == SdoBlockFrames.CcsBlockUploadSubBlockAck)
                Answer(bus, server, SdoBlockFrames.BuildEnd(SdoBlockFrames.ScsBlockUploadEndBase, 3, 0));
            return null;
        };

        using var cancel = new CancellationTokenSource();
        var first = client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block, cancel.Token);
        await firstInitSent.Task.WithTimeoutAsync(ShortTimeout);
        cancel.Cancel();
        await FluentActions.Awaiting(() => first.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<OperationCanceledException>();

        using var cancelNext = new CancellationTokenSource();
        var next = nextTransferStarted
            ? client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block, cancelNext.Token)
            : Task.FromResult(Array.Empty<byte>());
        if (nextTransferStarted) await nextInitSent.Task.WithTimeoutAsync(ShortTimeout);
        // Both initiates are held: only the old send can now post a send outcome. Observing
        // its actor reaction avoids assuming that SetResult ran every await continuation inline.
        client.AfterSdoClientSendOutcomeForTests = () => outcomeHandled.TrySetResult(true);
        firstInitConfirmation.SetResult(new TxConfirmation
        {
            Confirmed = false,
            FailureReason = TxConfirmFailureReason.Timeout,
            Timestamp = DateTime.UtcNow,
        });

        await outcomeHandled.Task.WithTimeoutAsync(ShortTimeout);
        client.AfterSdoClientSendOutcomeForTests = null;
        next.IsCompleted.Should().Be(!nextTransferStarted, "the stale outcome did not fail the next transfer");
        if (nextTransferStarted)
        {
            // A stale reaction must not silently remove the next session either. Its request
            // is still unconfirmed, but an answer proves delivery and lets it complete normally.
            bus.RaiseObserved(CanFrame.Classic(server, SdoBlockFrames.BuildBlockUploadInitResponse(
                0x1000, 0x00, false, true, 4)), isEcho: false);
            (await next.WithTimeoutAsync(ShortTimeout)).Should().Equal(1, 2, 3, 4);
            nextInitConfirmation.SetResult(new TxConfirmation { Confirmed = true });
        }
        cancelNext.Cancel();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_End_Acknowledgement_Outcome_After_Cancellation_Touches_Nothing(bool nextTransferStarted)
    {
        // The upload is cancelled while its end acknowledgement is unconfirmed. That outcome
        // then arrives with no transfer to the server, or with the next one running, and must
        // complete neither. The next transfer's SDO timeout is beyond any stall, as above (#311).
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-end-stale-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        using var client = CanOpen.OpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMinutes(10) }, leaveOpen: true);
        var server = unchecked((int)CanOpenCobId.SdoTx(0x11));
        var endAckConfirmation = new TaskCompletionSource<TxConfirmation>();
        var endAckSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inits = 0;
        service.Hold = frame =>
        {
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return null;
            var cs = frame.Data.Span[0];
            if ((cs & 0xE3) == SdoBlockFrames.CcsBlockUploadInitBase)
            {
                // Only the first transfer is served; the next one stays waiting.
                if (Interlocked.Increment(ref inits) == 1)
                {
                    Answer(bus, server, SdoBlockFrames.BuildBlockUploadInitResponse(
                        0x1000, 0x00, serverCrcSupported: false, sizeIndicated: true, totalSize: 4));
                }
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadStart)
            {
                Answer(bus, server, SdoBlockFrames.BuildSegment(seqno: 1, isLastSegment: true, new byte[] { 1, 2, 3, 4 }));
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadSubBlockAck)
            {
                Answer(bus, server, SdoBlockFrames.BuildEnd(
                    SdoBlockFrames.ScsBlockUploadEndBase, unusedBytesInLastSegment: 3, crc: 0));
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadEndResponse)
            {
                endAckSent.TrySetResult(true);
                return endAckConfirmation.Task;
            }

            return null;
        };

        using var cancel = new CancellationTokenSource();
        var first = client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block, cancel.Token);
        await endAckSent.Task.WithTimeoutAsync(ShortTimeout);
        cancel.Cancel();
        await FluentActions.Awaiting(() => first.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<OperationCanceledException>();

        using var cancelNext = new CancellationTokenSource();
        var next = nextTransferStarted
            ? client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block, cancelNext.Token)
            : Task.FromResult(Array.Empty<byte>());
        endAckConfirmation.SetResult(new TxConfirmation { Confirmed = true, Timestamp = DateTime.UtcNow });

        // As in the initiate case: the node's own SDO server answers only after that outcome.
        var probe = client.SdoUploadAsync(0x7F, 0x1000, 0x00);
        await FluentActions.Awaiting(() => probe.WithTimeoutAsync(ShortTimeout)).Should().NotThrowAsync();
        next.IsCompleted.Should().Be(!nextTransferStarted, "the stale outcome did not complete the next transfer");
        cancelNext.Cancel();
    }

    [Fact]
    public async Task A_Failed_Confirmation_Of_An_Answered_Request_Is_Ignored()
    {
        // Segmented upload: the server answers the initiate, and the client sends its segment
        // request. Only then does the initiate's confirmation fail -- a lost echo of a request
        // the server has answered -- and the upload must still complete.
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-answered-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        using var client = CanOpen.OpenNode(service, 0x7F,
            new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) }, leaveOpen: true);
        var server = unchecked((int)CanOpenCobId.SdoTx(0x11));
        var initiateConfirmation = new TaskCompletionSource<TxConfirmation>();
        var segmentRequested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Hold = frame =>
        {
            if ((uint)frame.ID == CanOpenCobId.SdoTx(0x7F)) probeAnswered.TrySetResult(true);
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return null;
            var cs = frame.Data.Span[0];
            if (cs == 0x40)
            {
                // Segmented upload response, 4 bytes indicated.
                Answer(bus, server, new byte[] { 0x41, 0x00, 0x10, 0x00, 0x04, 0x00, 0x00, 0x00 });
                return initiateConfirmation.Task;
            }

            if ((cs & 0xEF) == 0x60) segmentRequested.TrySetResult(true);
            return null;
        };

        var upload = client.SdoUploadAsync(0x11, 0x1000, 0x00);
        await segmentRequested.Task.WithTimeoutAsync(ShortTimeout);
        // Without RunContinuationsAsynchronously the outcome is posted inside SetResult, before
        // the probe below; the probe's reply therefore marks it handled while the upload is live.
        initiateConfirmation.SetResult(new TxConfirmation
        {
            Confirmed = false,
            FailureReason = TxConfirmFailureReason.Timeout,
            Timestamp = DateTime.UtcNow,
        });
        bus.RaiseObserved(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoRx(0x7F)),
            new byte[] { 0x40, 0x00, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00 }), isEcho: false);
        await probeAnswered.Task.WithTimeoutAsync(ShortTimeout);
        // Last segment, toggle 0, three unused bytes: 1, 2, 3, 4.
        bus.RaiseObserved(CanFrame.Classic(server, new byte[] { 0x07, 1, 2, 3, 4, 0, 0, 0 }), isEcho: false);

        var data = await upload.WithTimeoutAsync(ShortTimeout);
        data.Should().Equal(1, 2, 3, 4);
    }

    private static void Answer(ControllableBus bus, int cobId, byte[] payload)
        => _ = Task.Run(() => bus.RaiseObserved(CanFrame.Classic(cobId, payload), isEcho: false));

    /// <summary>
    /// Delegates to a real service, except that <see cref="Hold"/> may hand back the
    /// confirmation of a frame for the test to complete.
    /// </summary>
    private sealed class HeldConfirmationService : ICanBusService
    {
        private readonly ICanBusService _inner;

        public HeldConfirmationService(ICanBusService inner) => _inner = inner;

        public Func<CanFrame, Task<TxConfirmation>?>? Hold { get; set; }

        public CanKit.Abstractions.API.Can.ICanBus Bus => _inner.Bus;

        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => _inner.BackgroundExceptionOccurred += value;
            remove => _inner.BackgroundExceptionOccurred -= value;
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null,
            bool includeEcho = false) => _inner.Subscribe(predicate, bufferCapacity, includeEcho);

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(filter, bufferCapacity, includeEcho);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
            => _inner.FindOverlappingFilterSubscriptions();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var held = Hold?.Invoke(frame);
            if (held is null) return _inner.SendConfirmedAsync(frame, timeout, cancellationToken);
            _inner.SendConfirmedAsync(frame, timeout, cancellationToken); // the frame still goes out
            return held;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_Block_Upload_Whose_End_Acknowledgement_Is_Rejected_Does_Not_Succeed()
    {
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-end-fail-{Guid.NewGuid():N}");
        using var client = CanOpen.OpenNode(bus, 0x7F, new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromSeconds(30) });
        var server = unchecked((int)CanOpenCobId.SdoTx(0x11));
        bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return;
            var cs = frame.Data.Span[0];
            // A server that runs the upload to its end, answering on its own thread.
            Action? answer = null;
            if ((cs & 0xE3) == SdoBlockFrames.CcsBlockUploadInitBase)
            {
                answer = () => bus.RaiseObserved(CanFrame.Classic(server, SdoBlockFrames.BuildBlockUploadInitResponse(
                    0x1000, 0x00, serverCrcSupported: false, sizeIndicated: true, totalSize: 4)), isEcho: false);
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadStart)
            {
                answer = () => bus.RaiseObserved(CanFrame.Classic(server,
                    SdoBlockFrames.BuildSegment(seqno: 1, isLastSegment: true, new byte[] { 1, 2, 3, 4 })), isEcho: false);
            }
            else if (cs == SdoBlockFrames.CcsBlockUploadSubBlockAck)
            {
                answer = () =>
                {
                    // Everything the client sends from here on is rejected: that is only the end
                    // acknowledgement.
                    bus.AcceptTransmit = false;
                    bus.RaiseObserved(CanFrame.Classic(server, SdoBlockFrames.BuildEnd(
                        SdoBlockFrames.ScsBlockUploadEndBase, unusedBytesInLastSegment: 3, crc: 0)), isEcho: false);
                };
            }

            if (answer is not null) _ = Task.Run(answer);
        };

        await FluentActions.Awaiting(() => client.SdoUploadAsync(0x11, 0x1000, 0x00, SdoTransferMode.Block)
                .WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>();
    }

    [Fact]
    public async Task A_Rejected_Block_Segment_Stops_The_Sub_Block()
    {
        // The server accepts the block download; the bus then rejects the first segment, so the
        // transfer fails and no segment after it may be attempted.
        //
        // That is a negative about the sending task, which has no event of its own (#362: it
        // used to be a 500 ms sleep). The test decides each segment's confirmation instead, and
        // completes the first one's without RunContinuationsAsynchronously, so the sending task
        // continues inside SetResult: a sender that carries on asks for the next segment before
        // SetResult returns -- and is then held there, on a confirmation nobody completes. The
        // SDO timeout is on a clock nobody moves, so it plays no part either.
        using var bus = ControllableBus.EchoCapable($"canopen-sdo-block-seg-fail-{Guid.NewGuid():N}");
        using var inner = new CanBusService(bus);
        var service = new HeldConfirmationService(inner);
        using var client = new CanOpenNode(service, 0x7F, new CanOpenNodeOptions(), ownsService: false,
            new ManualTimeSource());
        var segments = new ConcurrentQueue<TaskCompletionSource<TxConfirmation>>();
        var firstSegment = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Hold = frame =>
        {
            if ((uint)frame.ID != CanOpenCobId.SdoRx(0x11)) return null;
            if ((frame.Data.Span[0] & 0xE1) == SdoBlockFrames.CcsBlockDownloadInitBase)
            {
                Answer(bus, unchecked((int)CanOpenCobId.SdoTx(0x11)),
                    SdoBlockFrames.BuildBlockDownloadInitResponse(0x1000, 0x00, serverCrcSupported: false, blockSize: 127));
                return null;
            }

            var confirmation = new TaskCompletionSource<TxConfirmation>();
            segments.Enqueue(confirmation);
            firstSegment.TrySetResult(true);
            return confirmation.Task;
        };

        // 20 bytes are three segments in one sub-block.
        var download = client.SdoDownloadAsync(0x11, 0x1000, 0x00, new byte[20], SdoTransferMode.Block);
        await firstSegment.Task.WithTimeoutAsync(ShortTimeout);
        segments.TryPeek(out var first).Should().BeTrue();
        first!.SetResult(new TxConfirmation
        {
            Confirmed = false,
            FailureReason = TxConfirmFailureReason.Rejected,
            Timestamp = DateTime.UtcNow,
        });
        segments.Count.Should().Be(1, "the send loop stops at the first segment the bus rejects");

        await FluentActions.Awaiting(() => download.WithTimeoutAsync(ShortTimeout))
            .Should().ThrowAsync<CanOpenTransportException>();
        segments.Count.Should().Be(1, "the failed transfer sent nothing further either");
    }
}
