using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia402;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia402;

public class Cia402BoundaryTests
{
    [Fact]
    public void Invalid_simulation_settings_fail_before_attachment()
    {
        Assert.Throws<ArgumentNullException>(() => new Cia402Device(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia402Device(new Cia402Configuration { DriveType = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia402Device(new Cia402Configuration { ProcessInterval = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => new Cia402Device(new Cia402Configuration { Modes = null! }));
        Assert.Throws<ArgumentException>(() => new Cia402Device(new Cia402Configuration { Modes = Array.Empty<Cia402Mode>() }));
        Assert.Throws<ArgumentException>(() => new Cia402Device(new Cia402Configuration
        {
            Modes = new[] { Cia402Mode.Velocity, Cia402Mode.Velocity },
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia402Device(new Cia402Configuration
        {
            Modes = new[] { Cia402Mode.InterpolatedPosition },
        }));
        Assert.Throws<ArgumentException>(() => new Cia402Device(new Cia402Configuration
        {
            DriveType = Cia402DriveType.FrequencyConverter,
            TypeSpecificMapping = true,
            Modes = new[] { Cia402Mode.ProfileVelocity },
        }));
    }

    [Fact]
    public void An_axis_must_have_exactly_one_host()
    {
        var drive = new Cia402Device(new Cia402Configuration());
        Assert.Throws<InvalidOperationException>(() => drive.SetFeedback(default));
        Assert.Throws<ArgumentNullException>(() => drive.Attach(null!));
        Assert.Throws<ArgumentNullException>(() => Cia402Device.AddTo(null!, drive));
        Assert.Throws<ArgumentNullException>(() => Cia402Device.AddTo(new CanOpenNodeOptions(), null!));
        using var rig = new Cia402Rig(drive);
        Assert.Throws<InvalidOperationException>(() => new Cia402Rig(drive).Dispose());
        rig.Control(6);
        drive.LastControlWord.Should().Be(6);
    }

    [Fact]
    public void A_module_marker_does_not_identify_a_drive_or_its_PDO_set()
    {
        using var rig = new Cia402Rig();
        var profile = new Cia402Profile();
        Cia402Peer Peer(uint type) => profile.CreatePeer(rig.Node, 3, new CanOpenLogicalDevice(0, new CanOpenDeviceType(type)));
        var converter = Peer(0x00410192);
        converter.Profile.Should().BeSameAs(profile);
        converter.Profile.Name.Should().Be("CiA 402");
        converter.DriveType.Should().Be(Cia402DriveType.FrequencyConverter);
        converter.TypeSpecificMapping.Should().BeTrue();
        foreach (var module in new[] { Peer(0xFFFF0192), Peer(0x0FFF0192) })
        {
            module.DriveType.Should().BeNull();
            module.TypeSpecificMapping.Should().BeNull();
        }
    }

    [Fact]
    public async Task Invalid_peer_inputs_are_rejected_before_an_SDO_upload_or_download()
    {
        using var rig = new Cia402Rig();
        var profile = new Cia402Profile();
        var axis = new CanOpenLogicalDevice(0, new Cia402Configuration().DeviceType);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia402Profile(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia402Profile(statusPause: TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentNullException>(() => profile.CreatePeer(null!, 3, axis));
        Assert.Throws<ArgumentNullException>(() => profile.CreatePeer(rig.Node, 3, null!));
        var peer = profile.CreatePeer(rig.Node, 3, axis);
        Assert.Throws<ArgumentNullException>(() => peer.Interpret(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => peer.ReadAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => peer.ReadRawAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => peer.WriteAsync(null!, 1));
    }

    [Theory]
    [InlineData(Cia402Mode.ProfileVelocity, 0x60FF)]
    [InlineData(Cia402Mode.ProfileTorque, 0x6071)]
    [InlineData(Cia402Mode.Velocity, 0x6042)]
    public void Only_a_target_write_ends_the_mode_change_indication(Cia402Mode mode, ushort target)
    {
        using var rig = new Cia402Rig();
        rig.Control(6);
        rig.Control(15);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 5, 5));
        rig.Od.WriteRaw(0x6060, 0, new[] { (byte)mode });
        rig.Od.WriteUnsigned(0x60FE, 1, 1);
        rig.Settle();
        rig.Status.TargetReached.Should().BeTrue();
        rig.Od.WriteRaw(target, 0, mode == Cia402Mode.ProfileVelocity ? Words(-20, -1) : Words(-20));
        rig.Settle();
        rig.Status.TargetReached.Should().BeFalse();
        rig.Drive.SetFeedback(new Cia402Feedback(0, -20, -20, InternalLimitActive: true));
        rig.Settle();
        rig.Status.TargetReached.Should().BeTrue();
        rig.Status.InternalLimitActive.Should().BeTrue();
        rig.Control(15 | Cia402ControlWord.Halt);
        rig.Status.TargetReached.Should().BeFalse();
        rig.Drive.SetFeedback(default);
        rig.Settle();
        rig.Status.TargetReached.Should().BeTrue();
    }

    [Theory]
    [InlineData(Cia402Mode.ProfilePosition, 2)]
    [InlineData(Cia402Mode.ProfileVelocity, 2)]
    [InlineData(Cia402Mode.Homing, 2)]
    [InlineData(Cia402Mode.CyclicSyncPosition, 3)]
    [InlineData(Cia402Mode.CyclicSyncVelocity, 1)]
    [InlineData(Cia402Mode.CyclicSyncTorque, 1)]
    [InlineData(Cia402Mode.ProfileTorque, 0)]
    public void Status_interprets_feedback_errors_in_the_active_mode(Cia402Mode mode, int expected)
    {
        using var rig = new Cia402Rig(new Cia402Device(new Cia402Configuration { Modes = new[] { mode } }));
        rig.Control(6);
        rig.Control(mode == Cia402Mode.Homing ? (ushort)31 : (ushort)15);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 5, 0, ModeError: true));
        rig.Settle();
        rig.Status.ModeBits.Should().Be(expected);
    }

    [Fact]
    public void Ramped_stop_refuses_enable_until_standstill_and_option_zero_disables_immediately()
    {
        using var rig = new Cia402Rig();
        rig.Control(6);
        rig.Control(15);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 20, 0));
        rig.Control(2);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 10, 0));
        rig.Control(15);
        rig.Status.State.Should().Be(Cia402State.QuickStopActive);
        rig.Drive.SetFeedback(default);
        rig.Settle();
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
        rig.Od.WriteRaw(0x605A, 0, Words(0));
        rig.Control(6);
        rig.Control(15);
        rig.Drive.SetFeedback(new Cia402Feedback(0, 20, 0));
        rig.Control(2);
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    [Fact]
    public async Task Duplicate_and_unknown_faults_leave_the_active_cause_intact()
    {
        using var rig = new Cia402Rig();
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Drive.ReportFault(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Drive.ReportFault(0x2310, 0x40));
        rig.Drive.ReportFault(0x2310, 2);
        rig.Drive.ReportFault(0x2310, 4);
        rig.Drive.ClearFaultCause(0x3210);
        rig.Control(0x80);
        rig.Status.State.Should().Be(Cia402State.Fault);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0x23);
        rig.Drive.ClearFaultCause(0x2310);
        rig.Settle();
        await rig.ResetAsync(NmtCommand.ResetNode);
        rig.Od.ReadUnsigned(0x603F, 0).Should().Be(0);
    }

    [Theory]
    [InlineData(0x605A, 8)]
    [InlineData(0x6007, 3)]
    public async Task Option_bounds_reject_negative_and_reserved_values(ushort index, ushort maximum)
    {
        using var rig = new Cia402Rig();
        await rig.WriteU16Async(index, 0, maximum);
        AbortCode(await rig.DownloadU16Async(index, 0, ushort.MaxValue)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        AbortCode(await rig.DownloadU16Async(index, 0, (ushort)(maximum + 1))).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        rig.Od.ReadSigned(index, 0).Should().Be(maximum);
    }

    [Fact]
    public void Only_the_drive_can_write_its_statusword()
    {
        using var rig = new Cia402Rig();
        rig.Drive.ValidateWrite(0x6041, 0, Words(0), false).Abort.Should().Be(SdoAbortCode.AttemptWriteReadOnly);
        rig.Drive.ValidateWrite(0x6041, 0, Words(0), true).Store.Should().BeTrue();
    }

    [Fact]
    public void A_torque_only_servo_omits_position_and_velocity_mappings()
    {
        var config = new Cia402Configuration { Modes = new[] { Cia402Mode.ProfileTorque }, TypeSpecificMapping = true };
        using var rig = new Cia402Rig(new Cia402Device(config));
        rig.Od.ReadUnsigned(0x1600, 0).Should().Be(1);
        rig.Od.ReadUnsigned(0x1601, 0).Should().Be(0);
        rig.Od.ReadUnsigned(0x1602, 0).Should().Be(0);
        rig.Od.ReadUnsigned(0x1A04, 0).Should().Be(0);
    }
}
