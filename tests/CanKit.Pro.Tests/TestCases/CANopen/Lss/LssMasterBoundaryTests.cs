using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.RawCan;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Lss;

public class LssMasterBoundaryTests
{
    [Theory]
    [InlineData(0, -1)]
    [InlineData(0, 3)]
    [InlineData(1, -1)]
    [InlineData(1, 3)]
    [InlineData(2, -1)]
    [InlineData(2, 3)]
    [InlineData(3, -1)]
    [InlineData(3, 3)]
    public async Task Fastscan_Rejects_An_Undefined_Mode_In_Every_Field_Before_Transmission(int field, int mode)
    {
        using var rig = new ClockedLssRig();
        rig.Service.Send = _ => throw new InvalidOperationException("Invalid Fastscan input reached the wire.");
        var fields = new[] { new LssFastscanField(), new(), new(), new() };
        fields[field] = new LssFastscanField { Mode = (LssFastscanFieldMode)mode };
        var scan = async () => await rig.Master.FastscanAsync(new LssFastscanRequest
        {
            VendorId = fields[0],
            ProductCode = fields[1],
            RevisionNumber = fields[2],
            SerialNumber = fields[3],
        }).WaitAsync(LssTestTiming.SchedulingBudget);

        var failure = await scan.Should().ThrowAsync<ArgumentOutOfRangeException>();
        failure.Which.ParamName.Should().Be(nameof(LssFastscanField.Mode));
        failure.Which.ActualValue.Should().Be((LssFastscanFieldMode)mode);
        rig.Service.Commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CanFrameType.Can20, FrameFlags.None, 0x7F)]
    [InlineData(CanFrameType.CanFd, FrameFlags.None, 0x42)]
    [InlineData(CanFrameType.Can20, FrameFlags.Error, 0x42)]
    [InlineData(CanFrameType.Can20, FrameFlags.Rtr, 0x42)]
    public async Task The_Response_ID_Accepts_Only_Classical_Data_Frames(
        CanFrameType kind, FrameFlags flags, byte expectedNodeId)
    {
        using var rig = new ClockedLssRig();
        rig.Service.Send = async frame =>
        {
            var candidate = LssFrames.Command(LssCommand.InquireNodeId);
            candidate[1] = 0x7F;
            await rig.Service.Subscription.Enqueue(new CanFrameEvent(
                new CanFrameView(kind, (int)CanOpenCobId.LssSlaveMessage, candidate, flags),
                false, TimeSpan.Zero, rig.Clock.Elapsed.Ticks)).WaitAsync(LssTestTiming.SchedulingBudget);
            var valid = LssFrames.Command(LssCommand.InquireNodeId);
            valid[1] = 0x42;
            await rig.InjectAsync(valid).WaitAsync(LssTestTiming.SchedulingBudget);
            // Both frames have been handled by the subscription before confirmation returns.
            return new TxConfirmation { Confirmed = true };
        };

        (await rig.Master.InquireNodeIdAsync().WaitAsync(LssTestTiming.SchedulingBudget)).Should().Be(expectedNodeId);
    }

    [Theory]
    [InlineData(499, false, false)] // Before handoff.
    [InlineData(500, false, true)] // At handoff.
    [InlineData(1000, false, true)] // At transmit completion.
    [InlineData(0, false, true)] // Missing timestamps do not mean stale frames.
    [InlineData(-1, false, true)]
    [InlineData(0, true, true)] // At the deadline.
    [InlineData(1, true, false)] // Immediately after the deadline.
    public async Task Inquire_Filters_Queued_Replies_By_Their_Arrival_Timestamp(
        long timestamp, bool relativeToDeadline, bool accepted)
    {
        using var service = new LssTestService();
        var timeout = TimeSpan.FromSeconds(1);
        long deadline = 1000 + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        long arrival = relativeToDeadline ? deadline + timestamp : timestamp;
        service.Send = async frame =>
        {
            var reply = new byte[LssFrames.Length];
            reply[0] = frame.Data.Span[0];
            reply[1] = 0x42;
            await service.Subscription.Enqueue(new CanFrameEvent(
                new CanFrameView(CanFrameType.Can20, (int)CanOpenCobId.LssSlaveMessage, reply, FrameFlags.None),
                isEcho: false, receiveTimestamp: TimeSpan.Zero, hostArrivalTimestamp: arrival)).WaitAsync(LssTestTiming.SchedulingBudget);
            // Resume the sender only after the master has buffered the reply. The absolute
            // deadline is already past, so neither acceptance nor rejection needs a timer.
            return new TxConfirmation
            {
                Confirmed = true,
                HostHandoffTimestamp = 500,
                HostTransmitTimestamp = 1000,
            };
        };
        using var master = CanOpenLss.OpenMaster(service, new LssMasterOptions { ResponseTimeout = timeout });

        if (accepted)
            (await master.InquireNodeIdAsync()).Should().Be(0x42);
        else
        {
            var inquire = async () => await master.InquireNodeIdAsync();
            await inquire.Should().ThrowAsync<LssTimeoutException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_Leaves_A_Parked_Readers_Cancellation_Source_Alive(bool asyncDispose)
    {
        using var service = new LssTestService();
        service.Subscription.ParkReader = true;
        using var master = CanOpenLss.OpenMaster(service, leaveOpen: false);
        try
        {
            await service.Subscription.Started.Task.WaitAsync(LssTestTiming.SchedulingBudget);

            if (asyncDispose) await master.DisposeAsync().AsTask().WaitAsync(LssTestTiming.SchedulingBudget);
            else master.Dispose();

            service.Disposals.Should().Be(1);
            service.Subscription.Disposed.Should().BeTrue();
            service.Subscription.Finished.Task.IsCompleted.Should().BeFalse();
            service.Subscription.Release.TrySetResult(true);
            // Accessing WaitHandle throws if Dispose tore down the source while this reader
            // was still using its token. The reader is held by a signal, not a scheduling delay.
            (await service.Subscription.CancellationObserved.Task.WaitAsync(LssTestTiming.SchedulingBudget))
                .Should().BeTrue();
        }
        finally
        {
            service.Subscription.Release.TrySetResult(true);
            await service.Subscription.Finished.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_Zero_Delay_Return_To_Waiting_Requires_A_Rate_And_A_Switch(bool rate, bool callback)
    {
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = callback ? (_, _) => Task.CompletedTask : null,
        });
        var activate = async () => await rig.Master.ActivateBitTimingAsync(0,
            bitsPerSecond: rate ? 250_000 : null, returnToWaiting: true);

        await activate.Should().ThrowAsync<ArgumentException>();
        rig.Service.Commands.Should().BeEmpty("validation must happen before the slave changes rate");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(100, false)]
    [InlineData(100, true)]
    public async Task A_Supplied_Bit_Rate_Requires_A_Callback_Before_Any_Activation(int delay, bool returnToWaiting)
    {
        using var rig = new ClockedLssRig();
        var activate = async () => await rig.Master.ActivateBitTimingAsync((ushort)delay, 500_000, returnToWaiting)
            .WaitAsync(LssTestTiming.SchedulingBudget);

        var error = await activate.Should().ThrowAsync<ArgumentException>();
        error.Which.ParamName.Should().Be("bitsPerSecond");
        rig.Service.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Submillisecond_Response_Window_Ends_Only_When_The_Clock_Reaches_It()
    {
        using var rig = new ClockedLssRig(new LssMasterOptions { ResponseTimeout = TimeSpan.FromTicks(1) });
        var inquire = rig.Master.InquireNodeIdAsync();
        await rig.ArmedAsync(TimeSpan.FromTicks(1));
        inquire.IsCompleted.Should().BeFalse();

        await rig.Clock.AdvanceAsync(TimeSpan.FromTicks(1));

        var result = async () => await inquire.WaitAsync(LssTestTiming.SchedulingBudget);
        await result.Should().ThrowAsync<LssTimeoutException>();
    }

    [Fact]
    public async Task A_Deadline_Near_The_Counter_Limit_Saturates_Instead_Of_Wrapping()
    {
        using var service = new LssTestService();
        service.Send = async frame =>
        {
            var payload = new byte[LssFrames.Length];
            payload[0] = frame.Data.Span[0];
            payload[1] = 0x42;
            await service.Subscription.Enqueue(new CanFrameEvent(
                new CanFrameView(CanFrameType.Can20, (int)CanOpenCobId.LssSlaveMessage, payload, FrameFlags.None),
                false, TimeSpan.Zero, long.MaxValue)).WaitAsync(LssTestTiming.SchedulingBudget);
            return new TxConfirmation
            {
                Confirmed = true,
                HostHandoffTimestamp = long.MaxValue - 1,
                HostTransmitTimestamp = long.MaxValue - 1,
            };
        };
        using var master = CanOpenLss.OpenMaster(service);

        (await master.InquireNodeIdAsync()).Should().Be(0x42);
    }

    [Fact]
    public async Task Caller_Cancellation_Wins_Over_Disposal_For_A_Queued_Command()
    {
        using var rig = new ClockedLssRig();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.Send = async frame =>
        {
            entered.TrySetResult(true);
            await release.Task;
            return new TxConfirmation { Confirmed = true };
        };
        var first = rig.Master.InquireVendorIdAsync();
        await entered.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        using var caller = new CancellationTokenSource();
        var queued = rig.Master.InquireProductCodeAsync(caller.Token);
        try
        {
            // Disposal runs in the caller's cancellation notification, with the active gate
            // still held. The caller token is already cancelled before its queued wait ends.
            using var dispose = caller.Token.Register(rig.Master.Dispose);
            caller.Cancel();
            var queuedResult = async () => await queued.WaitAsync(LssTestTiming.SchedulingBudget);
            await queuedResult.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            release.TrySetResult(true);
            var firstResult = async () => await first.WaitAsync(LssTestTiming.SchedulingBudget);
            await firstResult.Should().ThrowAsync<ObjectDisposedException>();
        }
    }

    [Fact]
    public async Task Async_Disposal_Does_Not_Take_An_Injected_Timer_Actor()
    {
        using var rig = new ClockedLssRig();
        await rig.Master.DisposeAsync();

        (await rig.Timers.PostAsync(() => true)).Should().BeTrue();
    }

    [Fact]
    public async Task Fastscan_Does_Not_Send_The_Next_Probe_Before_The_Cycle_Gap_Ends()
    {
        var window = TimeSpan.FromMilliseconds(100);
        var gap = TimeSpan.FromMilliseconds(1);
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            FastscanTimeout = window,
            FastscanCycleTime = gap,
        });
        rig.Add(new LssAddress(1, 0, 0, 0));
        var scan = rig.Master.FastscanAsync(new LssFastscanRequest
        {
            VendorId = new LssFastscanField { Mode = LssFastscanFieldMode.Match, Value = 1 },
            ProductCode = new LssFastscanField { Mode = LssFastscanFieldMode.Skip },
            RevisionNumber = new LssFastscanField { Mode = LssFastscanFieldMode.Skip },
            SerialNumber = new LssFastscanField { Mode = LssFastscanFieldMode.Match, Value = 0 },
        });
        await rig.ArmedAsync(window);
        rig.Service.Commands.Count.Should().Be(1);
        await rig.Clock.AdvanceAsync(window);
        await rig.ArmedAsync(gap);
        rig.Service.Commands.Count.Should().Be(1);
        await rig.Clock.AdvanceAsync(gap - TimeSpan.FromTicks(1));
        rig.Service.Commands.Count.Should().Be(1);
        await rig.Clock.AdvanceAsync(TimeSpan.FromTicks(1));

        (await rig.RunAsync(scan)).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fastscan_Returns_Without_A_Terminal_Gap_And_The_Next_Scan_Still_Waits(bool found)
    {
        var window = TimeSpan.FromMilliseconds(100);
        var gap = TimeSpan.FromSeconds(1);
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            FastscanTimeout = window,
            FastscanCycleTime = gap,
        });
        if (found) rig.Add(new LssAddress(1, 0, 0, 0));
        var request = new LssFastscanRequest
        {
            VendorId = new LssFastscanField { Mode = LssFastscanFieldMode.Match, Value = 1 },
            ProductCode = new LssFastscanField { Mode = LssFastscanFieldMode.Skip },
            RevisionNumber = new LssFastscanField { Mode = LssFastscanFieldMode.Skip },
            SerialNumber = new LssFastscanField { Mode = LssFastscanFieldMode.Match, Value = 0 },
        };

        var result = await rig.RunAsync(rig.Master.FastscanAsync(request));
        result.Succeeded.Should().Be(found);
        int probes = found ? 3 : 1;
        var expected = TimeSpan.FromTicks(window.Ticks * probes + gap.Ticks * (probes - 1));
        (rig.Clock.Elapsed - TimeSpan.FromSeconds(1)).Should().Be(expected);

        // The post-scan service is not a Fastscan probe and must not pay that gap.
        await rig.Master.SwitchStateGlobalAsync(LssState.Waiting).WaitAsync(LssTestTiming.SchedulingBudget);
        int commands = rig.Service.Commands.Count;
        using var cancel = new CancellationTokenSource();
        var next = rig.Master.FastscanAsync(request, cancel.Token);
        await rig.ArmedAsync(gap);
        rig.Service.Commands.Count.Should().Be(commands);
        await rig.Clock.AdvanceAsync(gap - TimeSpan.FromTicks(1));
        rig.Service.Commands.Count.Should().Be(commands);
        await rig.Clock.AdvanceAsync(TimeSpan.FromTicks(1));
        await rig.ArmedAsync(window);
        rig.Service.Commands.Count.Should().Be(commands + 1);
        cancel.Cancel();
        var cancelled = async () => await next.WaitAsync(LssTestTiming.SchedulingBudget);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activation_And_Waiting_Confirmations_Do_Not_Restart_The_Switch_Delay(bool hostSwitch)
    {
        // The activation confirms 60 ms late and the waiting frame 30 ms late. Neither moves the
        // two periods, which are measured from the activation's transmit stamp.
        var switched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingAt = new System.Collections.Generic.List<TimeSpan>();
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = hostSwitch ? (_, _) => { switched.TrySetResult(true); return Task.CompletedTask; } : null,
        });
        var send = rig.Service.Send;
        rig.Service.Send = async frame =>
        {
            bool isWaiting = frame.Data.Span[0] == LssCommand.SwitchStateGlobal;
            if (isWaiting) waitingAt.Add(rig.Clock.Elapsed - TimeSpan.FromSeconds(1));
            var confirmation = await send(frame);
            rig.Clock.Advance(TimeSpan.FromMilliseconds(isWaiting ? 30 : 60));
            return confirmation;
        };

        var activating = rig.Master.ActivateBitTimingAsync(100, hostSwitch ? 250_000 : null, returnToWaiting: true);
        if (hostSwitch)
        {
            // CiA 305 §6.4.4, Figure 15: the master stays silent through both periods and sends
            // waiting after them, on the rate it switched to after the first.
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(40));
            waitingAt.Should().BeEmpty("nothing is sent during the first period");
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(39));
            switched.Task.IsCompleted.Should().BeFalse();
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await switched.Task.WaitAsync(LssTestTiming.SchedulingBudget);
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
            waitingAt.Should().BeEmpty("nothing is sent during the second period");
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
            await activating.WaitAsync(LssTestTiming.SchedulingBudget);
            waitingAt.Should().Equal(TimeSpan.FromMilliseconds(200));
            (rig.Clock.Elapsed - TimeSpan.FromSeconds(1)).Should().Be(TimeSpan.FromMilliseconds(230));
        }
        else
        {
            // Without a host switch, waiting still goes out on the old rate before the switch.
            waitingAt.Should().Equal(TimeSpan.FromMilliseconds(60));
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(10));
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(10));
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
            await activating.WaitAsync(LssTestTiming.SchedulingBudget);
            waitingAt.Should().ContainSingle();
            (rig.Clock.Elapsed - TimeSpan.FromSeconds(1)).Should().Be(TimeSpan.FromMilliseconds(200));
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(150)]
    [InlineData(250)]
    public async Task A_Late_Old_Rate_Waiting_Confirmation_Fails_Despite_An_Early_Transmit_Stamp(int latency)
    {
        // No host switch: the waiting frame goes out on the old rate before the first deadline.
        // A confirmation that returns at or after that deadline cannot show the frame was on the
        // wire in time, whatever the driver stamped, and there is no new rate to resend it on.
        var waiting = new System.Collections.Generic.List<TimeSpan>();
        using var rig = new ClockedLssRig();
        var send = rig.Service.Send;
        rig.Service.Send = async frame =>
        {
            bool isWaiting = frame.Data.Span[0] == LssCommand.SwitchStateGlobal;
            if (isWaiting) waiting.Add(rig.Clock.Elapsed - TimeSpan.FromSeconds(1));
            var confirmation = await send(frame);
            // The driver's early stamp remains unchanged while confirmation arrives later.
            if (isWaiting && waiting.Count == 1)
                rig.Clock.Advance(TimeSpan.FromMilliseconds(latency));
            return confirmation;
        };

        var activating = rig.Master.ActivateBitTimingAsync(100, returnToWaiting: true);
        if (latency < 200)
        {
            var remaining = TimeSpan.FromMilliseconds(200 - latency);
            await rig.ArmedAsync(remaining);
            activating.IsCompleted.Should().BeFalse("both periods are waited out first");
            await rig.Clock.AdvanceAsync(remaining);
        }
        var activate = async () => await activating.WaitAsync(LssTestTiming.SchedulingBudget);
        await activate.Should().ThrowAsync<CanOpenTransportException>();
        waiting.Should().Equal(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(250)]
    public async Task A_Late_Activation_Confirmation_Waits_Only_The_Remaining_Absolute_Period(int latency)
    {
        bool switched = false;
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = (_, _) => { switched = true; return Task.CompletedTask; },
        });
        var send = rig.Service.Send;
        rig.Service.Send = async frame =>
        {
            var confirmation = await send(frame);
            rig.Clock.Advance(TimeSpan.FromMilliseconds(latency));
            return confirmation;
        };

        var activating = rig.Master.ActivateBitTimingAsync(100, 250_000);
        switched.Should().BeTrue("the first deadline already passed before confirmation");
        if (latency < 200)
        {
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(200 - latency));
            activating.IsCompleted.Should().BeFalse();
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(200 - latency));
        }
        await activating.WaitAsync(LssTestTiming.SchedulingBudget);
        (rig.Clock.Elapsed - TimeSpan.FromSeconds(1)).Should().Be(TimeSpan.FromMilliseconds(Math.Max(200, latency)));
        rig.Service.Send = send;
        await rig.Master.SwitchStateGlobalAsync(LssState.Waiting).WaitAsync(LssTestTiming.SchedulingBudget);
    }

    [Fact]
    public async Task An_Unstamped_Activation_Uses_The_Current_Clock_As_Its_Fallback()
    {
        using var rig = new ClockedLssRig();
        var send = rig.Service.Send;
        rig.Service.Send = async frame => (await send(frame)) with { HostTransmitTimestamp = 0 };

        var activating = rig.Master.ActivateBitTimingAsync(100);
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await activating.WaitAsync(LssTestTiming.SchedulingBudget);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task The_Deadline_Drains_Stamped_Replies_While_The_Background_Reader_Is_Parked(int offset, bool accepted)
    {
        using var service = new LssTestService();
        service.Subscription.ParkReader = true;
        Task? forwarded = null;
        service.Send = frame =>
        {
            var payload = new byte[LssFrames.Length];
            payload[0] = frame.Data.Span[0];
            payload[1] = 0x42;
            // Queue the frame before confirmation, without waiting for the parked reader.
            long arrival = 1000 + Stopwatch.Frequency + offset;
            forwarded = service.Subscription.Enqueue(new CanFrameEvent(
                new CanFrameView(CanFrameType.Can20, (int)CanOpenCobId.LssSlaveMessage, payload, FrameFlags.None),
                false, TimeSpan.Zero, arrival));
            return Task.FromResult(new TxConfirmation
            {
                Confirmed = true,
                HostHandoffTimestamp = 500,
                HostTransmitTimestamp = 1000,
            });
        };
        using var master = CanOpenLss.OpenMaster(service);
        try
        {
            await service.Subscription.Started.Task.WaitAsync(LssTestTiming.SchedulingBudget);
            if (accepted)
                (await master.InquireNodeIdAsync()).Should().Be(0x42);
            else
            {
                var inquire = async () => await master.InquireNodeIdAsync();
                await inquire.Should().ThrowAsync<LssTimeoutException>();
            }
            await forwarded!.WaitAsync(LssTestTiming.SchedulingBudget);
            service.Subscription.Finished.Task.IsCompleted.Should().BeFalse();
        }
        finally
        {
            service.Subscription.Release.TrySetResult(true);
            await service.Subscription.Finished.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Background_Read_Error_Is_Wrapped_Only_When_Needed(bool transport)
    {
        using var service = new LssTestService();
        Exception failure = transport ? new CanOpenTransportException("reader transport failed")
            : new InvalidOperationException("reader failed");
        service.Subscription.WaitFailure = failure;
        service.Send = _ => Task.FromResult(new TxConfirmation { Confirmed = true });
        using var master = CanOpenLss.OpenMaster(service);
        await service.Subscription.Started.Task.WaitAsync(LssTestTiming.SchedulingBudget);

        var inquire = async () => await master.InquireNodeIdAsync().WaitAsync(LssTestTiming.SchedulingBudget);
        var error = await inquire.Should().ThrowAsync<CanOpenTransportException>();
        if (transport) error.Which.Should().BeSameAs(failure);
        else error.Which.InnerException.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task A_Subscription_Pull_Failure_Is_Reported_As_A_Transport_Error()
    {
        using var service = new LssTestService();
        var failure = new InvalidOperationException("pull failed");
        service.Subscription.ReadFailure = failure;
        service.Send = _ => Task.FromResult(new TxConfirmation { Confirmed = true });
        using var master = CanOpenLss.OpenMaster(service);

        var inquire = async () => await master.InquireNodeIdAsync();
        var error = await inquire.Should().ThrowAsync<CanOpenTransportException>();
        error.Which.InnerException.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task A_Drained_Match_Survives_A_Subsequent_Subscription_Pull_Failure()
    {
        using var service = new LssTestService();
        service.Subscription.ReadFailure = new InvalidOperationException("pull failed after response");
        service.Subscription.FailAfterFirstRead = true;
        service.Send = frame =>
        {
            _ = service.Subscription.Enqueue(new CanFrameEvent(new CanFrameView(CanFrameType.Can20,
                (int)CanOpenCobId.LssSlaveMessage, LssFrames.Command(LssCommand.IdentifyNonConfiguredSlave),
                FrameFlags.None), false, TimeSpan.Zero));
            return Task.FromResult(new TxConfirmation { Confirmed = true });
        };
        using var master = CanOpenLss.OpenMaster(service);

        (await master.IdentifyNonConfiguredSlavesAsync().WaitAsync(LssTestTiming.SchedulingBudget)).Should().BeTrue();
    }

    // #802. The master drains the subscription and reads the clock, and a response can arrive
    // between the two while the window ends in the same instant. Here it does, exactly: the
    // response is queued right behind a drain that found nothing, stamped inside the window, and
    // the clock passes the deadline before the master does anything else. The background reader
    // is parked, so the only one who reads is the service under test. One service that ends with
    // the first response, and one that occupies its whole window.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Response_Queued_Right_Behind_A_Drain_As_The_Window_Ends_Is_Taken(bool wholeWindow)
    {
        using var rig = new ClockedLssRig(parkReader: true);
        byte request = wholeWindow ? LssCommand.IdentifyNonConfiguredRemote : LssCommand.InquireNodeId;
        var window = wholeWindow ? rig.Master.Options.IdentificationTimeout : rig.Master.Options.ResponseTimeout;
        var queued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int once = 0;
        rig.Service.Subscription.AfterEmptyRead = () =>
        {
            // The first drain behind the request, and no other.
            if (!rig.Service.Commands.Contains(request) || Interlocked.Exchange(ref once, 1) != 0) return;
            var response = LssFrames.Command(wholeWindow ? LssCommand.IdentifyNonConfiguredSlave : LssCommand.InquireNodeId);
            response[1] = 0x42;
            _ = rig.InjectAsync(response);
            rig.Clock.Advance(window);
            queued.TrySetResult(true);
        };
        try
        {
            var identified = wholeWindow ? rig.Master.IdentifyNonConfiguredSlavesAsync() : null;
            var inquired = wholeWindow ? null : rig.Master.InquireNodeIdAsync();
            await queued.Task.WaitAsync(LssTestTiming.SchedulingBudget);
            // The time-out of the window is due by now; the timers only have to be told.
            await rig.Clock.SettleAsync();

            if (identified is not null) (await identified.WaitAsync(LssTestTiming.SchedulingBudget)).Should().BeTrue();
            if (inquired is not null) (await inquired.WaitAsync(LssTestTiming.SchedulingBudget)).Should().Be(0x42);
        }
        finally
        {
            rig.Service.Subscription.Release.TrySetResult(true);
            await rig.Service.Subscription.Finished.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        }
    }

    [Fact]
    public async Task A_Subscription_Failure_After_An_Unrelated_Reply_Preserves_The_Cause()
    {
        using var rig = new ClockedLssRig(parkReader: true);
        var failure = new InvalidOperationException("pull failed after unrelated reply");
        rig.Service.Subscription.ReadFailure = failure;
        rig.Service.Subscription.FailAfterFirstRead = true;
        rig.Service.Send = frame =>
        {
            _ = rig.Service.Subscription.Enqueue(new CanFrameEvent(new CanFrameView(CanFrameType.Can20,
                (int)CanOpenCobId.LssSlaveMessage, LssFrames.InquireNodeId(4), FrameFlags.None), false, TimeSpan.Zero));
            return Task.FromResult(new TxConfirmation { Confirmed = true });
        };
        try
        {
            var identify = async () => await rig.RunAsync(rig.Master.IdentifyNonConfiguredSlavesAsync());
            var error = await identify.Should().ThrowAsync<CanOpenTransportException>();
            error.Which.InnerException.Should().BeSameAs(failure);
        }
        finally
        {
            rig.Service.Subscription.Release.TrySetResult(true);
            await rig.Service.Subscription.Finished.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        }
    }

    [Fact]
    public async Task An_Unstamped_Reply_Drained_At_Expiry_Does_Not_Answer_The_Next_Identify()
    {
        var window = TimeSpan.FromMilliseconds(100);
        using var rig = new ClockedLssRig(new LssMasterOptions { IdentificationTimeout = window }, parkReader: true);
        try
        {
            await rig.Service.Subscription.Started.Task.WaitAsync(LssTestTiming.SchedulingBudget);
            var first = rig.Master.IdentifyNonConfiguredSlavesAsync();
            await rig.ArmedAsync(window);
            var forwarded = rig.Service.Subscription.Enqueue(new CanFrameEvent(new CanFrameView(CanFrameType.Can20,
                (int)CanOpenCobId.LssSlaveMessage, LssFrames.Command(LssCommand.IdentifyNonConfiguredSlave),
                FrameFlags.None), false, TimeSpan.Zero));
            await rig.Clock.AdvanceAsync(window);
            (await first.WaitAsync(LssTestTiming.SchedulingBudget)).Should().BeTrue();
            await forwarded.WaitAsync(LssTestTiming.SchedulingBudget);

            var next = rig.Master.IdentifyNonConfiguredSlavesAsync();
            await rig.ArmedAsync(window);
            await rig.Clock.AdvanceAsync(window);
            (await next.WaitAsync(LssTestTiming.SchedulingBudget)).Should().BeFalse();
        }
        finally
        {
            rig.Service.Subscription.Release.TrySetResult(true);
            await rig.Service.Subscription.Finished.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_Unstamped_Reply_Buffered_Before_A_Request_Does_Not_Answer_It(bool selective, bool parkReader)
    {
        using var rig = new ClockedLssRig(parkReader: parkReader);
        try
        {
            Func<Task<bool>> request = selective
                ? () => rig.Master.SwitchStateSelectiveAsync(new LssAddress(1, 2, 3, 4))
                : () => rig.Master.IdentifyNonConfiguredSlavesAsync();
            (await rig.RunAsync(request())).Should().BeFalse();
            byte command = selective ? LssCommand.SwitchSelectiveAcknowledge : LssCommand.IdentifyNonConfiguredSlave;
            CanFrameEvent Reply() => new(new CanFrameView(CanFrameType.Can20,
                (int)CanOpenCobId.LssSlaveMessage, LssFrames.Command(command), FrameFlags.None), false, TimeSpan.Zero);
            var stale = rig.Service.Subscription.Enqueue(Reply());
            if (!parkReader) await stale.WaitAsync(LssTestTiming.SchedulingBudget);

            (await rig.RunAsync(request())).Should().BeFalse("the queued frame predates the request");
            await stale.WaitAsync(LssTestTiming.SchedulingBudget);

            // Missing timestamps remain supported for a fresh reply produced during the send.
            Task? delivered = null;
            rig.Service.Send = frame =>
            {
                if (frame.Data.Span[0] == (selective ? LssCommand.SwitchSelectiveSerial : LssCommand.IdentifyNonConfiguredRemote))
                    delivered = rig.Service.Subscription.Enqueue(Reply());
                return Task.FromResult(new TxConfirmation { Confirmed = true });
            };
            (await rig.RunAsync(request())).Should().BeTrue();
            await delivered!.WaitAsync(LssTestTiming.SchedulingBudget);
        }
        finally
        {
            if (parkReader)
            {
                rig.Service.Subscription.Release.TrySetResult(true);
                await rig.Service.Subscription.Finished.Task.WaitAsync(LssTestTiming.SchedulingBudget);
            }
        }
    }

    /// <summary>
    /// Passes every call through to the master and hands the test the task of the first
    /// activation, the moment it is started, so the test can tell when the caller's wait has ended
    /// without moving the clock.
    /// </summary>
    private sealed class ActivationWatch : ILssMaster
    {
        private readonly ILssMaster _inner;

        public ActivationWatch(ILssMaster inner) => _inner = inner;

        public TaskCompletionSource<Task> Activation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LssMasterOptions Options => _inner.Options;

        public Task ActivateBitTimingAsync(ushort switchDelayMilliseconds, int? bitsPerSecond = null,
            bool returnToWaiting = false, CancellationToken cancellationToken = default)
        {
            var activation = _inner.ActivateBitTimingAsync(switchDelayMilliseconds, bitsPerSecond, returnToWaiting,
                cancellationToken);
            Activation.TrySetResult(activation);
            return activation;
        }

        public Task SwitchStateGlobalAsync(LssState state, CancellationToken cancellationToken = default)
            => _inner.SwitchStateGlobalAsync(state, cancellationToken);

        public Task<bool> SwitchStateSelectiveAsync(LssAddress address, CancellationToken cancellationToken = default)
            => _inner.SwitchStateSelectiveAsync(address, cancellationToken);

        public Task<LssServiceResult> ConfigureNodeIdAsync(byte nodeId, CancellationToken cancellationToken = default)
            => _inner.ConfigureNodeIdAsync(nodeId, cancellationToken);

        public Task<LssServiceResult> ConfigureBitTimingAsync(byte tableSelector, byte tableIndex,
            CancellationToken cancellationToken = default)
            => _inner.ConfigureBitTimingAsync(tableSelector, tableIndex, cancellationToken);

        public Task<LssServiceResult> StoreConfigurationAsync(CancellationToken cancellationToken = default)
            => _inner.StoreConfigurationAsync(cancellationToken);

        public Task<uint> InquireVendorIdAsync(CancellationToken cancellationToken = default)
            => _inner.InquireVendorIdAsync(cancellationToken);

        public Task<uint> InquireProductCodeAsync(CancellationToken cancellationToken = default)
            => _inner.InquireProductCodeAsync(cancellationToken);

        public Task<uint> InquireRevisionNumberAsync(CancellationToken cancellationToken = default)
            => _inner.InquireRevisionNumberAsync(cancellationToken);

        public Task<uint> InquireSerialNumberAsync(CancellationToken cancellationToken = default)
            => _inner.InquireSerialNumberAsync(cancellationToken);

        public Task<LssAddress> InquireAddressAsync(CancellationToken cancellationToken = default)
            => _inner.InquireAddressAsync(cancellationToken);

        public Task<byte> InquireNodeIdAsync(CancellationToken cancellationToken = default)
            => _inner.InquireNodeIdAsync(cancellationToken);

        public Task<bool> IdentifyRemoteSlavesAsync(LssIdentityRange range, CancellationToken cancellationToken = default)
            => _inner.IdentifyRemoteSlavesAsync(range, cancellationToken);

        public Task<bool> IdentifyNonConfiguredSlavesAsync(CancellationToken cancellationToken = default)
            => _inner.IdentifyNonConfiguredSlavesAsync(cancellationToken);

        public Task<LssFastscanResult> FastscanAsync(LssFastscanRequest? request = null,
            CancellationToken cancellationToken = default)
            => _inner.FastscanAsync(request, cancellationToken);

        public Task<byte[]?> TransceiveManufacturerAsync(byte commandSpecifier, ReadOnlyMemory<byte> parameters,
            CancellationToken cancellationToken = default)
            => _inner.TransceiveManufacturerAsync(commandSpecifier, parameters, cancellationToken);

        // The rig owns the master.
        public void Dispose() { }

        public ValueTask DisposeAsync() => default;
    }

    /// <summary>
    /// Records every frame the master sends and every host switch, by command specifier and the
    /// virtual millisecond, and cancels <paramref name="cancelAfterActivation"/> once the
    /// activation's confirmation has returned.
    /// </summary>
    private static System.Collections.Generic.List<string> RecordWire(ClockedLssRig rig,
        CancellationTokenSource cancelAfterActivation, out Func<int, CancellationToken, Task> retune)
    {
        var events = new System.Collections.Generic.List<string>();
        string Now() => "@" + (rig.Clock.Elapsed - TimeSpan.FromSeconds(1)).TotalMilliseconds
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        retune = (_, _) =>
        {
            lock (events) events.Add("retune" + Now());
            return Task.CompletedTask;
        };
        var send = rig.Service.Send;
        rig.Service.Send = async frame =>
        {
            byte command = frame.Data.Span[0];
            lock (events) events.Add($"{command:X2}" + Now());
            var confirmation = await send(frame);
            if (command == LssCommand.ActivateBitTiming) cancelAfterActivation.Cancel();
            return confirmation;
        };
        return events;
    }

    [Fact]
    public async Task A_Caller_Cancelling_After_The_Activation_Still_Has_The_Host_Follow_The_Switch()
    {
        // Review of #393: the slaves switch after the first period whatever this call does. A
        // caller that gives up after the activation went out must not leave the host on the old
        // rate with nobody returning the slaves to waiting (CiA 305 §6.4.4).
        using var cancel = new CancellationTokenSource();
        Func<int, CancellationToken, Task>? retune = null;
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = (rate, token) => retune!(rate, token),
        });
        var events = RecordWire(rig, cancel, out retune);
        var slave = rig.Add(new LssAddress(1, 1, 1, 1), nodeId: 5);
        await rig.Master.SwitchStateGlobalAsync(LssState.Configuration);

        var activating = rig.Master.ActivateBitTimingAsync(100, 250_000, returnToWaiting: true, cancel.Token);
        var abandoned = async () => await activating.WaitAsync(LssTestTiming.SchedulingBudget);
        await abandoned.Should().ThrowAsync<OperationCanceledException>("the caller's wait returns promptly");

        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        // A later command waits for the follow-through, so its frame comes after that one.
        await rig.Master.SwitchStateGlobalAsync(LssState.Waiting).WaitAsync(LssTestTiming.SchedulingBudget);

        string waiting = $"{LssCommand.SwitchStateGlobal:X2}";
        events.Should().Equal(
            $"{waiting}@0", $"{LssCommand.ActivateBitTiming:X2}@0", "retune@100", $"{waiting}@200", $"{waiting}@200");
        slave.State.Should().Be(LssState.Waiting);
    }

    [Fact]
    public async Task A_Later_Command_Waits_For_A_Slow_Host_Switch_The_Abandoned_Activation_Started()
    {
        // The reservation ends after the second period, but a host switch still running then has
        // not retuned the channel: a frame sent now would go out at the old rate.
        using var cancel = new CancellationTokenSource();
        var retuning = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retuned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int, CancellationToken, Task>? record = null;
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = async (rate, token) =>
            {
                retuning.TrySetResult(true);
                await retuned.Task;
                await record!(rate, token);
            },
        });
        var events = RecordWire(rig, cancel, out record);

        var activating = rig.Master.ActivateBitTimingAsync(100, 250_000, returnToWaiting: true, cancel.Token);
        var abandoned = async () => await activating.WaitAsync(LssTestTiming.SchedulingBudget);
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await retuning.Task.WaitAsync(LssTestTiming.SchedulingBudget);

        var next = rig.Master.SwitchStateGlobalAsync(LssState.Waiting);
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        // Nothing can complete this call before the switch returns. The wall clock only bounds how
        // long a send that should not happen is given to show up; it cannot make the test fail.
        (await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(200)))).Should().NotBeSameAs(next);
        events.Should().ContainSingle(e => e.StartsWith($"{LssCommand.ActivateBitTiming:X2}@", StringComparison.Ordinal))
            .And.HaveCount(1, "no frame may go out while the host is still switching");

        retuned.TrySetResult(true);
        await next.WaitAsync(LssTestTiming.SchedulingBudget);
        string waiting = $"{LssCommand.SwitchStateGlobal:X2}@200";
        events.Should().Equal($"{LssCommand.ActivateBitTiming:X2}@0", "retune@200", waiting, waiting);
    }

    [Fact]
    public async Task An_Indeterminate_Waiting_Send_Of_A_Followed_Through_Activation_Locks_Out_A_Queued_Command()
    {
        // Review of #393: the follow-through sends without holding the gate. A command already
        // queued behind it must still see the lockout an indeterminate send of it sets.
        using var cancel = new CancellationTokenSource();
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = (_, _) => Task.CompletedTask,
        });
        var send = rig.Service.Send;
        int sentAfterActivation = 0;
        rig.Service.Send = async frame =>
        {
            byte command = frame.Data.Span[0];
            if (command == LssCommand.SwitchStateGlobal)
            {
                Interlocked.Increment(ref sentAfterActivation);
                return new TxConfirmation { Confirmed = false, FailureReason = TxConfirmFailureReason.Timeout };
            }
            var confirmation = await send(frame);
            if (command == LssCommand.ActivateBitTiming) cancel.Cancel();
            return confirmation;
        };

        var activating = rig.Master.ActivateBitTimingAsync(100, 250_000, returnToWaiting: true, cancel.Token);
        var abandoned = async () => await activating.WaitAsync(LssTestTiming.SchedulingBudget);
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
        var queued = rig.Master.InquireNodeIdAsync();
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));

        var locked = async () => await queued.WaitAsync(LssTestTiming.SchedulingBudget);
        (await locked.Should().ThrowAsync<CanOpenTransportException>()).WithMessage("*indeterminate transmission*");
        sentAfterActivation.Should().Be(1, "only the follow-through's waiting frame was attempted");
        rig.Service.Commands.Should().NotContain(LssCommand.InquireNodeId);
    }

    [Fact]
    public async Task A_Cancelled_Commissioning_Releases_The_Slave_Only_After_The_Host_Followed_The_Switch()
    {
        // The review's scenario: LssCommissioning's release after a cancelled activation waits out
        // the reservation. It must then go out on the rate the slave switched to.
        //
        // The clock is moved by hand, one period at a time, and only once what the period's end
        // depends on has happened (#406). Driven by rig.RunAsync it moved whenever the master had a
        // timer armed, with the master's continuations still in flight: past the first period
        // before the follow-through had retuned (retune@200), or through both periods before the
        // abandoned activation had looked at its token, so it returned as completed and nothing
        // was cancelled.
        using var cancel = new CancellationTokenSource();
        var retuned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int, CancellationToken, Task>? retune = null;
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = async (rate, token) =>
            {
                await retune!(rate, token);
                retuned.TrySetResult(true);
            },
        });
        var address = new LssAddress(1, 1, 1, 1);
        var slave = rig.Add(address, nodeId: 5);
        var events = RecordWire(rig, cancel, out retune);
        var watched = new ActivationWatch(rig.Master);

        var configure = new LssCommissioning(watched).ConfigureSlaveAsync(address, new LssSlaveConfiguration
        {
            BitTimingSelector = LssBitTiming.Cia301Table,
            BitTimingIndex = 3,
            ActivateDelayMilliseconds = 100,
            ActivateBitRate = 250_000,
        }, cancel.Token);

        // Selection and configure bit timing are answered at once, so the activation is reached on
        // a clock that has not moved; with the clock still there, the follow-through cannot have
        // finished, and the caller's wait ends on its token.
        var activation = await watched.Activation.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        var abandoned = async () => await activation.WaitAsync(LssTestTiming.SchedulingBudget);
        await abandoned.Should().ThrowAsync<OperationCanceledException>("the premise: the caller gave up after the activation");

        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        // The follow-through retunes on the master's continuation, off the timer actor.
        await retuned.Task.WaitAsync(LssTestTiming.SchedulingBudget);
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(100));
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        var cancelled = async () => await configure.WaitAsync(LssTestTiming.SchedulingBudget);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        string activate = $"{LssCommand.ActivateBitTiming:X2}@0";
        string waiting = $"{LssCommand.SwitchStateGlobal:X2}@200";
        string[] recorded;
        lock (events) recorded = events.ToArray();
        recorded.Should().Contain(activate);
        recorded.SkipWhile(e => e != activate).Skip(1).Should().Equal(new[] { "retune@100", waiting, waiting },
            "the host follows the slaves' switch at the end of the first period, and both waiting frames, "
            + "the follow-through's and the release's, go out once the second period has ended");
        slave.State.Should().Be(LssState.Waiting);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(150)]
    [InlineData(250)]
    public async Task With_A_Host_Switch_Waiting_Is_Sent_Once_After_Both_Periods_On_The_New_Rate(int activationLatency)
    {
        // CiA 305 §6.4.4, Figure 15. A late activation confirmation does not move the periods;
        // when it returns after both, waiting goes out at once.
        bool retuned = false;
        var waiting = new System.Collections.Generic.List<(TimeSpan At, bool Retuned)>();
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = (_, _) => { retuned = true; return Task.CompletedTask; },
        });
        var send = rig.Service.Send;
        rig.Service.Send = async frame =>
        {
            bool isWaiting = frame.Data.Span[0] == LssCommand.SwitchStateGlobal;
            if (isWaiting)
                waiting.Add((rig.Clock.Elapsed - TimeSpan.FromSeconds(1), retuned));
            var confirmation = await send(frame);
            if (!isWaiting)
                rig.Clock.Advance(TimeSpan.FromMilliseconds(activationLatency));
            return confirmation;
        };

        var activating = rig.Master.ActivateBitTimingAsync(100, 250_000, returnToWaiting: true);
        if (activationLatency < 100)
        {
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(100 - activationLatency));
            waiting.Should().BeEmpty("nothing is sent during the first period");
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(100 - activationLatency));
        }
        int remaining = 200 - Math.Max(100, activationLatency);
        if (remaining > 0)
        {
            // The switch callback runs on the master's continuation, before it arms the second
            // period, so it has run once that timer is armed.
            await rig.ArmedAsync(TimeSpan.FromMilliseconds(remaining));
            retuned.Should().BeTrue();
            waiting.Should().BeEmpty("nothing is sent during the second period");
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(remaining));
        }
        await activating.WaitAsync(LssTestTiming.SchedulingBudget);

        waiting.Should().ContainSingle();
        waiting[0].Retuned.Should().BeTrue();
        waiting[0].At.Should().Be(TimeSpan.FromMilliseconds(Math.Max(200, activationLatency)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_Missed_Waiting_Window_Without_A_Host_Switch_Is_A_Transport_Error(
        bool callback, bool lateWaiting)
    {
        using var rig = new ClockedLssRig(new LssMasterOptions
        {
            BitRateSwitch = callback ? (_, _) => Task.CompletedTask : null,
        });
        var send = rig.Service.Send;
        rig.Service.Send = async frame =>
        {
            if (lateWaiting && frame.Data.Span[0] == LssCommand.SwitchStateGlobal)
                rig.Clock.Advance(TimeSpan.FromMilliseconds(150));
            var confirmation = await send(frame);
            if (!lateWaiting)
                rig.Clock.Advance(TimeSpan.FromMilliseconds(150));
            return confirmation;
        };

        var activating = rig.Master.ActivateBitTimingAsync(100,
            returnToWaiting: true);
        activating.IsCompleted.Should().BeFalse("the slaves are still in their silent period");
        await rig.ArmedAsync(TimeSpan.FromMilliseconds(50));
        var following = rig.Master.SwitchStateGlobalAsync(LssState.Waiting);
        int sent = rig.Service.Commands.Count;
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50) - TimeSpan.FromTicks(1));
        rig.Service.Commands.Count.Should().Be(sent, "the gate must stay held during the silent period");
        activating.IsCompleted.Should().BeFalse();
        await rig.Clock.AdvanceAsync(TimeSpan.FromTicks(1));
        var activate = async () => await activating.WaitAsync(LssTestTiming.SchedulingBudget);
        await activate.Should().ThrowAsync<CanOpenTransportException>();
        await following.WaitAsync(LssTestTiming.SchedulingBudget);
        rig.Service.Commands.Count.Should().Be(sent + 1);
    }

    [Theory]
    [InlineData(typeof(OutOfMemoryException))]
    [InlineData(typeof(StackOverflowException))]
    [InlineData(typeof(AccessViolationException))]
    public async Task Fatal_Subscription_Failures_Are_Not_Converted_To_Transport_Errors(Type errorType)
    {
        using var service = new LssTestService();
        var failure = (Exception)Activator.CreateInstance(errorType)!;
        service.Subscription.ReadFailure = failure;
        service.Send = _ => Task.FromResult(new TxConfirmation { Confirmed = true });
        using var master = CanOpenLss.OpenMaster(service);

        var inquire = async () => await master.InquireNodeIdAsync();
        var thrown = await inquire.Should().ThrowAsync<Exception>();
        thrown.Which.Should().BeSameAs(failure);
    }

    [Theory]
    [InlineData(typeof(OutOfMemoryException))]
    [InlineData(typeof(StackOverflowException))]
    [InlineData(typeof(AccessViolationException))]
    public async Task Fatal_Background_Read_Failures_Keep_Their_Original_Exception(Type errorType)
    {
        using var service = new LssTestService();
        var failure = (Exception)Activator.CreateInstance(errorType)!;
        service.Subscription.WaitFailure = failure;
        service.Send = _ => Task.FromResult(new TxConfirmation { Confirmed = true });
        using var master = CanOpenLss.OpenMaster(service);
        await service.Subscription.Started.Task.WaitAsync(LssTestTiming.SchedulingBudget);

        var inquire = async () => await master.InquireNodeIdAsync();
        var thrown = await inquire.Should().ThrowAsync<Exception>();
        thrown.Which.Should().BeSameAs(failure);
    }

}
