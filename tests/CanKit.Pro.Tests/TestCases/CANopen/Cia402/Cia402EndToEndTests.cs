using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia402;
using CanKit.Pro.CANopen.Cia408;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia402;

// FR-CO-084. A tool with both profiles and a real SDO client on the virtual bus.
public class Cia402EndToEndTests
{
    private static CanOpenDeviceDescription Description => CanOpenFixtures.ValidatedEds("cia402-drive.eds");
    private static Cia402Configuration Configuration => new() { Modes = new[] { Cia402Mode.ProfileVelocity } };
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Discovery_gate_enable_feedback_observation_and_fault_recovery_use_one_axis()
    {
        var description = Description;
        using var rig = new Cia402Rig(Cia402Device.FromDescription(Configuration), description);
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), ownsService: true, new ManualTimeSource());
        var devices = await CanOpenLogicalDevices.ReadAsync(tool, DeviceId).WithTimeoutAsync(Guard);
        var catalog = new CanOpenProfileCatalog(new Cia408Profile(), new Cia402Profile(4, TimeSpan.Zero));
        var peer = catalog.CreatePeers(tool, DeviceId, devices).Single().Should().BeOfType<Cia402Peer>().Which;
        peer.DriveType.Should().Be(Cia402DriveType.ServoDrive);
        peer.TypeSpecificMapping.Should().BeFalse();
        Func<Task> denied = () => peer.ReadStatusAsync();
        await denied.Should().ThrowAsync<PeerSdoAccessException>();
        tool.BindPeerDeviceDescription(DeviceId, description);
        (await peer.ReadSupportedModesAsync().WithTimeoutAsync(Guard)).Should().Be(4);
        (await peer.ReadModeAsync().WithTimeoutAsync(Guard)).Should().Be(Cia402Mode.ProfileVelocity);
        await rig.StartAsync();
        await peer.EnableAsync().WithTimeoutAsync(Guard);
        await peer.WriteTargetVelocityAsync(-123456).WithTimeoutAsync(Guard);
        rig.Od.ReadSigned(0x60FF, 0).Should().Be(-123456);
        rig.Drive.SetFeedback(new Cia402Feedback(-45, -123456, -12, Warning: true));
        rig.Settle();
        var status = await peer.ReadStatusAsync().WithTimeoutAsync(Guard);
        status.State.Should().Be(Cia402State.OperationEnabled);
        status.TargetReached.Should().BeTrue();
        status.Warning.Should().BeTrue();
        (await peer.ReadVelocityAsync().WithTimeoutAsync(Guard)).Should().Be(-123456);
        (await peer.ReadPositionAsync().WithTimeoutAsync(Guard)).Should().Be(-45);
        (await peer.ReadTorqueAsync().WithTimeoutAsync(Guard)).Should().Be(-12);
        await rig.DrainAsync();
        var observed = await peer.ObserveAsync(Tpdo1, rig.Payloads(Tpdo1).Last(), description).WithTimeoutAsync(Guard);
        observed.Result.Decoded.Should().BeTrue();
        observed.Values.Single().Definition.Should().BeSameAs(Cia402Objects.StatusWord);
        observed.Values.Single().Value.Should().Be(status.Word);

        await peer.WriteAsync(Cia402Objects.QuickStopOption, 6).WithTimeoutAsync(Guard);
        await peer.QuickStopAsync().WithTimeoutAsync(Guard);
        rig.Drive.State.Should().Be(Cia402State.QuickStopActive);
        Func<Task> enable = () => peer.EnableAsync();
        await enable.Should().ThrowAsync<InvalidOperationException>();
        await peer.DisableAsync().WithTimeoutAsync(Guard);
        await peer.EnableAsync().WithTimeoutAsync(Guard);
        rig.Drive.ReportFault(0x2310);
        rig.Settle();
        await rig.DrainEmcyAsync();
        rig.Payloads(Emcy).Last().Take(3).Should().Equal(0x10, 0x23, 0x21);
        (await peer.ReadErrorCodeAsync().WithTimeoutAsync(Guard)).Should().Be(0x2310);
        Func<Task> reset = () => peer.ResetFaultAsync();
        await reset.Should().ThrowAsync<TimeoutException>();
        rig.Drive.ClearFaultCause(0x2310);
        rig.Settle();
        await peer.ResetFaultAsync().WithTimeoutAsync(Guard);
        rig.Drive.State.Should().Be(Cia402State.SwitchOnDisabled);
        rig.Od.ReadUnsigned(0x6040, 0).Should().Be(0);
    }

    [Fact]
    public async Task Peer_rejects_bad_access_before_bus_traffic_and_preserves_signed_remapped_values()
    {
        using var rig = new Cia402Rig();
        var profile = new Cia402Profile();
        var peer = profile.CreatePeer(rig.Node, 3, new CanOpenLogicalDevice(1, new CanOpenDeviceType(0x00440192)));
        peer.TypeSpecificMapping.Should().BeTrue();
        peer.DriveType.Should().Be(Cia402DriveType.StepperMotor);
        Action wrong = () => profile.CreatePeer(rig.Node, 3, new CanOpenLogicalDevice(0, new CanOpenDeviceType(408)));
        wrong.Should().Throw<ArgumentException>();
        Func<Task> readOnly = () => peer.WriteAsync(Cia402Objects.StatusWord, 0);
        Func<Task> tooWide = () => peer.WriteAsync(Cia402Objects.TargetTorque, 32768);
        Func<Task> cancelled = () => peer.EnableAsync(new CancellationToken(true));
        await readOnly.Should().ThrowAsync<ArgumentException>();
        await tooWide.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var signals = peer.Interpret(new ForeignPdoSignal[]
        {
            new(3, default, 65, 0x183, 0x686C, 0, new byte[] { 0xFE, 0x0F }, default, 12),
            new(3, default, 65, 0x183, 0x606C, 0, new byte[] { 0xFE }, default),
        });
        signals[0].Definition.Should().BeSameAs(Cia402Objects.VelocityActual);
        signals[0].Value.Should().Be(-2);
        signals[1].Definition.Should().BeNull();
        signals[1].Value.Should().Be(254);
    }

    [Fact]
    public void A_description_must_agree_with_the_required_drive_objects()
    {
        var description = Description;
        Action overwrite = () => new Cia402Rig(new Cia402Device(Configuration), description).Dispose();
        overwrite.Should().Throw<ArgumentException>();
        var altered = CanOpenFixtures.Text("cia402-drive.eds").Replace("ParameterName=Target velocity\nObjectType=0x7\nDataType=0x0004",
            "ParameterName=Target velocity\nObjectType=0x7\nDataType=0x0007");
        Action wrongType = () => new Cia402Rig(Cia402Device.FromDescription(Configuration), CanOpenDeviceDescription.ParseEds(altered)).Dispose();
        wrongType.Should().Throw<ArgumentException>();
    }
}
