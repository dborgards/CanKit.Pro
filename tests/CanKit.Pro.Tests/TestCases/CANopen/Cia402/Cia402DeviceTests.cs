using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia402;
using CanKit.Pro.CANopen.Cia408;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia402;

public class Cia402DeviceTests
{
    [Fact]
    public async Task Generic_PDOs_use_their_own_transmission_types_and_enter_operational_once()
    {
        using var rig = new Cia402Rig();
        rig.Od.ReadUnsigned(0x1000, 0).Should().Be(0x00020192);
        rig.Od.ReadUnsigned(0x6502, 0).Should().Be(0x3AF);
        rig.Od.ReadUnsigned(0x67FE, 0).Should().Be(0x40100);
        rig.Od.ReadUnsigned(0x1029, 1).Should().Be(0);
        rig.Od.ReadUnsigned(0x1029, 2).Should().Be(1);

        rig.Od.ReadUnsigned(0x1800, 1).Should().Be(0x40000180 + DeviceId);
        rig.Od.ReadUnsigned(0x1804, 1).Should().Be(0xC0000000);
        rig.Od.ReadUnsigned(0x1807, 1).Should().Be(0x80000000);
        uint[] targets = { 0x60600008, 0x607A0020, 0x60FF0020, 0x60710010, 0x60420010, 0x60FE0120, 0x60600008 };
        uint[] actuals = { 0x60610008, 0x60640020, 0x606C0020, 0x60770010, 0x60440010, 0x60FD0020 };
        for (int i = 0; i < 8; i++)
        {
            rig.Od.ReadUnsigned((ushort)(0x1400 + i), 2).Should().Be(255);
            rig.Od.ReadUnsigned((ushort)(0x1800 + i), 2).Should().Be(i is 0 or 1 or 6 ? 255u : 1u);
            rig.Od.ReadUnsigned((ushort)(0x1600 + i), 1).Should().Be(0x60400010);
            rig.Od.ReadUnsigned((ushort)(0x1A00 + i), 1).Should().Be(i == 7 ? 0x61120040u : 0x60410010u);
            if (i > 0) rig.Od.ReadUnsigned((ushort)(0x1600 + i), 2).Should().Be(targets[i - 1]);
            if (i is > 0 and < 7) rig.Od.ReadUnsigned((ushort)(0x1A00 + i), 2).Should().Be(actuals[i - 1]);
        }
        await rig.StartAsync();
        await rig.DrainAsync();
        rig.Payloads(Tpdo1).Should().ContainSingle().Which.Should().Equal(0x40, 2);
        rig.Payloads(Tpdo2).Should().ContainSingle().Which.Should().Equal(0x40, 2, 1);
        rig.Count(0x380 + DeviceId).Should().Be(0);
        await rig.SendRpdo1Async(6, 0);
        await rig.SendRpdo1Async(15, 0);
        rig.Status.State.Should().Be(Cia402State.OperationEnabled);
        rig.Status.VoltageEnabled.Should().BeTrue();
        rig.Drive.SetFeedback(new Cia402Feedback(-123, -42, -7));
        rig.Settle();
        rig.Transmit(0x80, Array.Empty<byte>());
        await rig.WaitForCountAsync(0x380 + DeviceId, 1);
        rig.Payloads(0x380 + DeviceId).Last().Skip(2).Should().Equal(0x85, 0xFF, 0xFF, 0xFF);
    }

    [Fact]
    public void Same_controlword_indices_have_distinct_state_and_reset_semantics_on_one_node()
    {
        var valve = new Cia408Device(new Cia408Configuration
        {
            Resolution = Cia408Resolution.Valve16,
            ControlModes = new[] { Cia408ControlMode.PQControl },
        });
        var drive = new Cia402Device(new Cia402Configuration { LogicalDevice = 1, UseNodeErrorBehavior = true });
        using var rig = new Cia402Rig(drive, Cia408Device.AddTo(WritablePdoRecords, valve));
        rig.Od.ReadUnsigned(0x1000, 0).Should().Be(0xFFFF0198);
        rig.Od.ReadUnsigned(0x6FFF, 0).Should().Be(0x00020192);
        rig.Od.ReadUnsigned(0x1640, 1).Should().Be(0x68400010);
        rig.Od.ReadUnsigned(0x1A42, 2).Should().Be(0x68640020);
        (rig.Od.ReadUnsigned(0x1840, 1) & 0x80000000).Should().NotBe(0);
        rig.Od.WriteUnsigned(0x6840, 0, 6);
        rig.Od.WriteUnsigned(0x6840, 0, 7);
        rig.Control(7);
        valve.State.Should().Be(Cia408State.Active);
        drive.State.Should().Be(Cia402State.SwitchedOn);
        drive.ReportFault(0x2310);
        drive.ClearFaultCause(0x2310);
        rig.Settle();
        rig.Od.WriteUnsigned(0x6840, 0, 0);
        rig.Od.WriteUnsigned(0x6840, 0, 8);
        rig.Settle();
        drive.State.Should().Be(Cia402State.Fault);
        rig.Od.WriteUnsigned(0x6840, 0, 0x80);
        rig.Settle();
        drive.State.Should().Be(Cia402State.SwitchOnDisabled);
        valve.State.Should().Be(Cia408State.Active);
        valve.ReportFault(0x2110, Cia408FaultState.FaultHold);
        valve.ClearFaultCause(0x2110);
        rig.Control(0);
        rig.Control(0x80);
        valve.State.Should().Be(Cia408State.FaultHold);
        rig.Control(3);
        rig.Control(11);
        valve.State.Should().Be(Cia408State.Hold);
        drive.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    [Theory]
    [InlineData(0, Cia402State.OperationEnabled)]
    [InlineData(1, Cia402State.Fault)]
    [InlineData(2, Cia402State.SwitchOnDisabled)]
    [InlineData(3, Cia402State.QuickStopActive)]
    public async Task Abort_connection_option_controls_the_reaction_to_NMT_stop(int option, Cia402State expected)
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Od.WriteRaw(0x6007, 0, Words((short)option));
        rig.Od.WriteRaw(0x605A, 0, Words(6));
        rig.Control(6);
        rig.Control(15);
        await rig.StopAsync();
        rig.Drive.State.Should().Be(expected);
    }

    [Theory]
    [InlineData(1, Cia402State.Fault)]
    [InlineData(2, Cia402State.SwitchOnDisabled)]
    [InlineData(3, Cia402State.QuickStopActive)]
    public async Task A_stop_overtaking_queued_controlwords_cannot_be_undone_by_those_commands(short option, Cia402State expected)
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Od.WriteRaw(0x6007, 0, Words(option));
        rig.Od.WriteRaw(0x605A, 0, Words(6));
        rig.Control(6);
        rig.Control(15);
        await rig.WhileActorHeldAsync(() => rig.QueueFramesAsync(
            (Rpdo1, Words(6)),
            (Rpdo1, Words(15)),
            (Rpdo1, Words(0x80)),
            (0, new byte[] { (byte)NmtCommand.Stop, DeviceId })));
        rig.Settle();
        rig.Node.State.Should().Be(NmtState.Stopped);
        rig.Status.State.Should().Be(expected);
    }

    [Theory]
    [InlineData(NmtCommand.Stop, 0, Cia402State.OperationEnabled)]
    [InlineData(NmtCommand.Stop, 2, Cia402State.SwitchOnDisabled)]
    [InlineData(NmtCommand.ResetCommunication, 0, Cia402State.OperationEnabled)]
    [InlineData(NmtCommand.ResetCommunication, 2, Cia402State.SwitchOnDisabled)]
    public async Task A_fast_restart_distinguishes_old_commands_from_fresh_ones(NmtCommand interruption, short option, Cia402State expected)
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Od.WriteRaw(0x6007, 0, Words(option));
        rig.Settle();
        await rig.WhileActorHeldAsync(() => rig.QueueFramesAsync(
            (Rpdo1, Words(6)), (Rpdo1, Words(15)),
            (0, new byte[] { (byte)interruption, DeviceId }),
            (0, new byte[] { (byte)NmtCommand.Start, DeviceId })));
        rig.Settle();
        rig.Node.State.Should().Be(NmtState.Operational);
        rig.Status.State.Should().Be(expected);
        await rig.SendRpdo1Async(Words(6));
        await rig.SendRpdo1Async(Words(15));
        rig.Status.State.Should().Be(Cia402State.OperationEnabled);
    }

    [Theory]
    [InlineData(2, 0, Cia402State.SwitchOnDisabled, 15)]
    [InlineData(0, 0, Cia402State.OperationEnabled, 15)]
    [InlineData(0, 2, Cia402State.SwitchOnDisabled, 0)]
    [InlineData(2, 2, Cia402State.SwitchOnDisabled, 0)]
    public async Task Each_interruption_rejects_only_commands_that_precede_it(
        short first, byte second, Cia402State expected, ushort lastControlWord)
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Od.WriteRaw(0x6007, 0, Words(first));
        rig.Settle();
        await rig.WhileActorHeldAsync(() => rig.QueueFramesAsync(
            (Rpdo1, Words(6)), (Rpdo1, Words(15)),
            (0, new byte[] { (byte)NmtCommand.Stop, DeviceId }),
            (0, new byte[] { (byte)NmtCommand.Start, DeviceId }),
            (SdoRequest, new byte[] { 0x2B, 7, 0x60, 0, second, 0, 0, 0 }),
            // This enable needs the earlier shutdown to succeed. Its delivery is
            // observable via LastControlWord even if the shutdown was discarded.
            (Rpdo1, Words(15)),
            (0, new byte[] { (byte)NmtCommand.ResetCommunication, DeviceId }),
            (0, new byte[] { (byte)NmtCommand.Start, DeviceId })));
        rig.Settle();
        rig.Od.ReadSigned(0x6007, 0).Should().Be(second);
        rig.Status.State.Should().Be(expected);
        rig.Drive.LastControlWord.Should().Be(lastControlWord);
        await rig.SendRpdo1Async(Words(6));
        await rig.SendRpdo1Async(Words(15));
        rig.Status.State.Should().Be(Cia402State.OperationEnabled);
    }

    [Fact]
    public async Task Stop_uses_the_option_committed_before_the_event_even_when_the_callback_is_pending()
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Control(6);
        rig.Control(15);
        await rig.WhileActorHeldAsync(() => rig.QueueFramesAsync(
            (SdoRequest, new byte[] { 0x2B, 7, 0x60, 0, 2, 0, 0, 0 }),
            (0, new byte[] { (byte)NmtCommand.Stop, DeviceId })));
        rig.Settle();
        rig.Od.ReadSigned(0x6007, 0).Should().Be(2);
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    [Fact]
    public async Task Changing_the_abort_option_cannot_clear_an_active_heartbeat_fault()
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Node.AddHeartbeatConsumer(2, TimeSpan.FromMilliseconds(100));
        rig.Transmit(0x702, new[] { (byte)NmtState.Operational });
        await rig.FenceAsync();
        rig.Advance(TimeSpan.FromMilliseconds(150));
        rig.Status.State.Should().Be(Cia402State.Fault);
        rig.Od.WriteRaw(0x6007, 0, Words(0));
        rig.Control(0x80);
        rig.Status.State.Should().Be(Cia402State.Fault);
        rig.Transmit(0x702, new[] { (byte)NmtState.Operational });
        await rig.FenceAsync();
        rig.Control(0);
        rig.Control(0x80);
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    [Fact]
    public async Task Reset_reapplies_active_causes_and_restores_configuration_only_on_node_reset()
    {
        using var rig = new Cia402Rig();
        rig.Od.WriteRaw(0x6007, 0, Words(0));
        rig.Control(6);
        rig.Control(15);
        await rig.ResetAsync(NmtCommand.ResetCommunication);
        rig.Drive.State.Should().Be(Cia402State.OperationEnabled);
        rig.Drive.ReportFault(0x3210, 4);
        rig.Settle();
        await rig.ResetAsync(NmtCommand.ResetNode);
        rig.Drive.State.Should().Be(Cia402State.Fault);
        rig.Od.ReadSigned(0x6007, 0).Should().Be(1);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0x25);
        rig.Control(0x80);
        rig.Drive.ClearFaultCause(0x3210);
        rig.Control(0x80);
        rig.Drive.State.Should().Be(Cia402State.Fault);
        rig.Control(0);
        rig.Control(0x80);
        rig.Drive.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    [Fact]
    public async Task Invalid_commands_are_aborted_without_changing_the_drive()
    {
        var config = new Cia402Configuration { Modes = new[] { Cia402Mode.ProfileVelocity } };
        using var rig = new Cia402Rig(new Cia402Device(config));
        AbortCode(await rig.DownloadU8Async(0x6060, 0, 1)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        AbortCode(await rig.DownloadU16Async(0x605A, 0, 9)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        AbortCode(await rig.DownloadU16Async(0x6007, 0, 4)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        AbortCode(await rig.DownloadU16Async(0x6040, 0, 0x406)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        AbortCode(await rig.DownloadU16Async(0x6041, 0, 0)).Should().Be((uint)SdoAbortCode.AttemptWriteReadOnly);
        await rig.WriteU8Async(0x6060, 0, 0);
        rig.Settle();
        rig.Drive.CurrentMode.Should().Be(Cia402Mode.ProfileVelocity);
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    private sealed class Model : ICia402Process
    {
        public Cia402ProcessData Sample { get; private set; }

        public Cia402Feedback Step(Cia402ProcessData data)
        {
            Sample = data;
            return data.Actual with { Position = data.Position };
        }
    }

    [Fact]
    public void Profile_position_accepts_new_set_points_on_edges_and_the_model_runs_on_node_time()
    {
        var config = new Cia402Configuration();
        var model = new Model();
        using var rig = new Cia402Rig(new Cia402Device(config, model));
        rig.Control(6);
        rig.Control(15);
        rig.Od.WriteRaw(0x607A, 0, Words(500, 0));
        rig.Control(31);
        rig.Status.ModeBits.Should().Be(1);
        rig.Status.TargetReached.Should().BeFalse();
        rig.Od.WriteRaw(0x607A, 0, Words(100, 0));
        rig.Control(31);
        rig.Advance(config.ProcessInterval);
        model.Sample.Position.Should().Be(500);
        model.Sample.Elapsed.Should().Be(config.ProcessInterval);
        rig.Status.TargetReached.Should().BeTrue();
        rig.Control(15);
        rig.Status.ModeBits.Should().Be(0);
        rig.Control(0x5F);
        rig.Advance(config.ProcessInterval);
        rig.Od.ReadSigned(0x6064, 0).Should().Be(600);
    }

    [Theory]
    [InlineData(Cia402DriveType.ServoDrive, 0x00420192u)]
    [InlineData(Cia402DriveType.StepperMotor, 0x00440192u)]
    public async Task Type_specific_position_is_sampled_by_the_event_timer(Cia402DriveType type, uint expected)
    {
        var config = new Cia402Configuration { DriveType = type, TypeSpecificMapping = true };
        using var rig = new Cia402Rig(new Cia402Device(config));
        rig.Od.ReadUnsigned(0x1000, 0).Should().Be(expected);
        rig.Od.ReadUnsigned(0x1601, 2).Should().Be(0x607A0020);
        rig.Od.ReadUnsigned(0x1602, 2).Should().Be(0x60FF0020);
        rig.Od.ReadUnsigned(0x1A01, 2).Should().Be(0x60640020);
        rig.Od.ReadUnsigned(0x1A02, 2).Should().Be(0x606C0020);
        rig.Od.ReadUnsigned(0x1A04, 1).Should().Be(0x61120040);
        rig.Od.ReadUnsigned(0x1804, 1).Should().Be(0x80000000);
        rig.Od.ReadUnsigned(0x1801, 5).Should().Be(100);
        await rig.StartAsync();
        await rig.DrainAsync();
        rig.Drive.SetFeedback(new Cia402Feedback(42, 0, 0));
        rig.Advance(TimeSpan.FromMilliseconds(99));
        await rig.DrainAsync();
        rig.Count(Tpdo2).Should().Be(1);
        rig.Advance(TimeSpan.FromMilliseconds(1));
        await rig.WaitForCountAsync(Tpdo2, 2);
        rig.Payloads(Tpdo2).Last().Should().Equal(0x40, 2, 42, 0, 0, 0);
    }

    [Fact]
    public async Task Frequency_converter_uses_the_vl_words_and_only_status_changes_trigger_TPDO1()
    {
        var config = new Cia402Configuration
        {
            DriveType = Cia402DriveType.FrequencyConverter,
            TypeSpecificMapping = true,
            Modes = new[] { Cia402Mode.Velocity },
        };
        using var rig = new Cia402Rig(new Cia402Device(config));
        rig.Od.ReadUnsigned(0x1000, 0).Should().Be(0x00410192);
        rig.Od.ReadUnsigned(0x1600, 2).Should().Be(0x60420010);
        rig.Od.ReadUnsigned(0x1A00, 2).Should().Be(0x60440010);
        await rig.StartAsync();
        await rig.DrainAsync();
        rig.Drive.SetFeedback(new Cia402Feedback(0, -222, 0));
        rig.Settle();
        await rig.DrainAsync();
        rig.Count(Tpdo1).Should().Be(1);
        await rig.SendRpdo1Async(Words(6, -300));
        await rig.DrainAsync();
        rig.Payloads(Tpdo1).Last().Should().Equal(Words(0x221, -222));
        rig.Od.ReadSigned(0x6042, 0).Should().Be(-300);
    }

    [Fact]
    public void A_ramped_quick_stop_waits_for_standstill_and_a_latched_stop_requires_an_explicit_command()
    {
        using var rig = new Cia402Rig();
        rig.Control(6);
        rig.Control(15);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 50, 0));
        rig.Control(2);
        rig.Status.State.Should().Be(Cia402State.QuickStopActive);
        rig.Drive.SetFeedback(default);
        rig.Settle();
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
        rig.Od.WriteRaw(0x605A, 0, Words(6));
        rig.Control(6);
        rig.Control(15);
        rig.Control(2);
        rig.Status.State.Should().Be(Cia402State.QuickStopActive);
        rig.Status.TargetReached.Should().BeTrue();
        rig.Control(15);
        rig.Status.State.Should().Be(Cia402State.OperationEnabled);
    }

    [Fact]
    public async Task Mode_display_and_status_track_the_selected_mode_and_feedback()
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        await rig.SendRpdo2Async(6, 0, 3);
        await rig.SendRpdo2Async(15, 0, 0);
        rig.Drive.CurrentMode.Should().Be(Cia402Mode.ProfileVelocity);
        rig.Od.ReadSigned(0x6061, 0).Should().Be(3);
        rig.Status.ModeBits.Should().Be(1);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 1, 0));
        rig.Settle();
        rig.Status.ModeBits.Should().Be(0);
        await rig.SendRpdo2Async(15, 0, 6);
        rig.Control(31);
        rig.Status.TargetReached.Should().BeFalse();
        rig.Drive.SetFeedback(new Cia402Feedback(42, 0, 0, HomingAttained: true));
        rig.Settle();
        rig.Status.ModeBits.Should().Be(1);
        rig.Status.TargetReached.Should().BeTrue();
        await rig.SendRpdo2Async(15, 0, 8);
        rig.Status.ModeBits.Should().Be(1);
        rig.Status.TargetReached.Should().BeFalse();
    }

    [Fact]
    public async Task A_new_set_point_edge_cannot_consume_a_later_dictionary_write()
    {
        var config = new Cia402Configuration();
        var model = new Model();
        using var rig = new Cia402Rig(new Cia402Device(config, model));
        rig.Control(6);
        rig.Control(15);
        await rig.WhileActorHeldAsync(() =>
        {
            rig.Od.WriteRaw(0x607A, 0, Words(10, 0));
            rig.Od.WriteUnsigned(0x6040, 0, 31);
            rig.Od.WriteRaw(0x607A, 0, Words(20, 0));
            return Task.CompletedTask;
        });
        rig.Advance(config.ProcessInterval);
        model.Sample.Position.Should().Be(10);
        rig.Control(15);
        await rig.StartAsync();
        rig.Transmit(0x400 + DeviceId, Words(31, 30, 0));
        await rig.FenceAsync();
        rig.Advance(config.ProcessInterval);
        model.Sample.Position.Should().Be(30);
    }

    [Fact]
    public async Task Queued_position_RPDOs_latch_the_target_from_the_frame_with_the_edge()
    {
        var config = new Cia402Configuration();
        var model = new Model();
        using var rig = new Cia402Rig(new Cia402Device(config, model));
        await rig.StartAsync();
        rig.Control(6);
        rig.Control(15);
        const uint rpdo3 = 0x400 + DeviceId;
        await rig.WhileActorHeldAsync(() => rig.QueueFramesAsync(
            (rpdo3, Words(31, 10, 0)),
            (rpdo3, Words(15, 20, 0))));
        rig.Advance(config.ProcessInterval);
        rig.Od.ReadSigned(0x607A, 0).Should().Be(20);
        model.Sample.Position.Should().Be(10);

        // A controlword-only RPDO uses the preceding target, even with a later RPDO pending.
        await rig.WhileActorHeldAsync(() => rig.QueueFramesAsync(
            (Rpdo1, Words(31)),
            (rpdo3, Words(15, 30, 0))));
        rig.Advance(config.ProcessInterval);
        model.Sample.Position.Should().Be(20);
    }

    [Theory]
    [InlineData(Cia402Mode.ProfileVelocity, 0x60FF)]
    [InlineData(Cia402Mode.ProfileTorque, 0x6071)]
    [InlineData(Cia402Mode.Velocity, 0x6042)]
    public async Task Only_a_changed_target_after_the_mode_command_clears_the_indication(Cia402Mode mode, ushort index)
    {
        using var rig = new Cia402Rig();
        rig.Control(6);
        rig.Control(15);
        void Target(short value) => rig.Od.WriteRaw(index, 0, index == 0x60FF ? Words(value, 0) : Words(value));
        await rig.WhileActorHeldAsync(() =>
        {
            Target(12);
            rig.Od.WriteRaw(0x6060, 0, new byte[] { (byte)mode });
            return Task.CompletedTask;
        });
        rig.Settle();
        rig.Status.TargetReached.Should().BeTrue("the mode change followed the target");
        Target(12);
        rig.Od.WriteRaw(index == 0x6071 ? (ushort)0x6042 : (ushort)0x6071, 0, Words(14));
        rig.Settle();
        rig.Status.TargetReached.Should().BeTrue("the active mode's target is unchanged");
        await rig.WhileActorHeldAsync(() =>
        {
            rig.Od.WriteRaw(0x6060, 0, new byte[] { (byte)Cia402Mode.ProfilePosition });
            rig.Od.WriteRaw(0x6060, 0, new byte[] { (byte)mode });
            Target(15);
            return Task.CompletedTask;
        });
        rig.Settle();
        rig.Status.TargetReached.Should().BeFalse("the new target followed the mode change and differs from the feedback");
    }

    [Fact]
    public void Velocity_command_for_another_axis_cannot_change_the_demand()
    {
        using var rig = new Cia402Rig();
        rig.Control(6);
        rig.Control(15);
        rig.Od.WriteRaw(0x6060, 0, new byte[] { (byte)Cia402Mode.Velocity });
        rig.Od.WriteRaw(0x6042, 0, Words(12));
        rig.Settle();
        rig.Drive.OnCommandWritten(new CanOpenObjectAddress(0x6842, 0), Words(18), default);
        rig.Od.ReadRaw(0x6043, 0).Should().Equal(Words(12));
    }

    [Fact]
    public void Velocity_process_uses_the_vl_target_and_masks_digital_outputs()
    {
        var config = new Cia402Configuration { Modes = new[] { Cia402Mode.Velocity } };
        var model = new Model();
        using var rig = new Cia402Rig(new Cia402Device(config, model));
        rig.Control(6);
        rig.Control(15);
        rig.Od.WriteRaw(0x6042, 0, Words(-321));
        rig.Od.WriteRaw(0x60FF, 0, Words(123, 0));
        rig.Od.WriteRaw(0x607A, 0, Words(300, 0));
        rig.Od.WriteUnsigned(0x60FE, 1, 0x37);
        rig.Od.WriteUnsigned(0x60FE, 2, 0x0F);
        rig.Advance(config.ProcessInterval);
        model.Sample.Velocity.Should().Be(-321);
        model.Sample.Position.Should().Be(300);
        model.Sample.DigitalOutputs.Should().Be(7);
    }

    [Fact]
    public async Task Repeated_stop_preserves_a_latched_fault_and_a_homing_error_suppresses_attained()
    {
        using var rig = new Cia402Rig(new Cia402Device(new Cia402Configuration { Modes = new[] { Cia402Mode.Homing } }));
        await rig.StartAsync();
        rig.Control(6);
        rig.Control(31);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 0, 0, HomingAttained: true, ModeError: true));
        rig.Settle();
        rig.Status.ModeBits.Should().Be(2);
        rig.Drive.ReportFault(0x2310);
        rig.Settle();
        await rig.StopAsync();
        rig.Status.State.Should().Be(Cia402State.Fault);
        rig.Od.ReadUnsigned(0x603F, 0).Should().Be(0x2310);
    }

    [Fact]
    public async Task Internal_device_error_uses_1029_subindex_two_and_keeps_multiple_causes_latched()
    {
        using var rig = new Cia402Rig();
        await rig.StartAsync();
        rig.Od.WriteUnsigned(0x1029, 2, 0);
        rig.Drive.ReportFault(0x2310);
        rig.Drive.ReportFault(0x3210);
        rig.Settle();
        rig.Node.State.Should().Be(NmtState.PreOperational);
        rig.Od.ReadUnsigned(0x603F, 0).Should().Be(0x3210);
        rig.Drive.ClearFaultCause(0x3210);
        rig.Control(0x80);
        rig.Status.State.Should().Be(Cia402State.Fault);
        rig.Drive.ClearFaultCause(0x2310);
        rig.Control(0);
        rig.Control(0x80);
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
    }
}
