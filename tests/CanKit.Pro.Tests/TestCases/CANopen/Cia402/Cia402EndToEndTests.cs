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

#if NET
    [Fact]
    public async Task Peer_polls_an_external_node_without_the_internal_clock()
    {
        var node = System.Reflection.DispatchProxy.Create<ICanOpenNode, StatusServer>();
        var peer = new Cia402Profile(2, TimeSpan.FromMilliseconds(1)).CreatePeer(
            node, DeviceId, new CanOpenLogicalDevice(0, Configuration.DeviceType));
        await peer.EnableAsync().WithTimeoutAsync(Guard);
        ((StatusServer)node).Reads.Should().Be(2);
    }

    private class StatusServer : System.Reflection.DispatchProxy
    {
        public int Reads { get; private set; }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ICanOpenNode.SdoUploadAsync)) throw new NotSupportedException();
            return Task.FromResult(Words(Reads++ == 0 ? (short)0 : (short)0x227));
        }
    }
#endif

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
    public async Task Peer_writes_signed_targets_and_confirms_mode_and_stop_on_the_wire()
    {
        using var rig = new Cia402Rig();
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), ownsService: true, new ManualTimeSource());
        tool.BindPeerDeviceDescription(DeviceId, Description);
        var peer = new Cia402Profile(4, TimeSpan.Zero).CreatePeer(tool, DeviceId, new CanOpenLogicalDevice(0, Configuration.DeviceType));
        await peer.WriteModeAsync(Cia402Mode.ProfileTorque).WithTimeoutAsync(Guard);
        await peer.WriteModeAsync(Cia402Mode.None).WithTimeoutAsync(Guard);
        (await peer.ReadModeAsync().WithTimeoutAsync(Guard)).Should().Be(Cia402Mode.ProfileTorque);
        await peer.WriteTargetPositionAsync(int.MinValue).WithTimeoutAsync(Guard);
        await peer.WriteTargetTorqueAsync(short.MinValue).WithTimeoutAsync(Guard);
        rig.Od.ReadSigned(0x607A, 0).Should().Be(int.MinValue);
        rig.Od.ReadSigned(0x6071, 0).Should().Be(short.MinValue);
        await peer.EnableAsync().WithTimeoutAsync(Guard);
        await peer.QuickStopAsync().WithTimeoutAsync(Guard);
        rig.Status.State.Should().Be(Cia402State.SwitchOnDisabled);
    }

    // A plain SDO server lets the test supply states the simulated remote drive never publishes.
    private sealed class StatusRig : CanOpenProfileRig
    {
        internal StatusRig() : base("cia402-status", WritablePdoRecords, Description) { }
    }

    [Fact]
    public async Task Peer_rejects_local_control_and_waits_for_readiness_on_the_tool_clock()
    {
        using var rig = new StatusRig();
        using var bus = VirtualAdapterFixture.Open(rig.Session, 2);
        var clock = new ManualTimeSource();
        using var tool = new CanOpenNode(new CanBusService(bus), 1, new CanOpenNodeOptions(), ownsService: true, clock);
        tool.BindPeerDeviceDescription(DeviceId, Description);
        var pause = TimeSpan.FromMilliseconds(20);
        var peer = new Cia402Profile(2, pause).CreatePeer(tool, DeviceId, new CanOpenLogicalDevice(0, Configuration.DeviceType));
        rig.Od.WriteRawUnchecked(0x6041, 0, Words(0x40));
        var local = await Assert.ThrowsAsync<InvalidOperationException>(() => peer.EnableAsync().WithTimeoutAsync(Guard));
        local.Message.Should().Contain("local control");
        rig.Od.ReadUnsigned(0x6040, 0).Should().Be(0);

        rig.Od.WriteRawUnchecked(0x6041, 0, Words(0));
        var enabling = peer.EnableAsync();
        await WaitUntilAsync(() => tool.ActorForTests.NextTimerDelayAsync().GetAwaiter().GetResult() == pause,
            "the drive status poll on the tool clock");
        rig.Od.WriteUnsigned(0x6040, 0, Cia402ControlWord.EnableOperation);
        rig.Od.WriteRawUnchecked(0x6041, 0, Words(0x227));
        clock.Advance(pause);
        await enabling.WithTimeoutAsync(Guard);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.ResetFaultAsync().WithTimeoutAsync(Guard));
        rig.Od.ReadUnsigned(0x6040, 0).Should().Be(Cia402ControlWord.EnableOperation);

        rig.Od.WriteRawUnchecked(0x6041, 0, Words(0x208));
        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => peer.DisableAsync().WithTimeoutAsync(Guard));
        fault.Message.Should().Contain("Fault");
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
        await Assert.ThrowsAsync<ArgumentException>(() => peer.ReadRawAsync(Cia402Objects.Get(0x60C4), 5));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => peer.WriteModeAsync((Cia402Mode)5));
        var manufacturer = Cia402Objects.Get(0x6404);
        manufacturer.Name.Should().Be("Motor manufacturer");
        await Assert.ThrowsAsync<NotSupportedException>(() => peer.ReadAsync(manufacturer));
        await Assert.ThrowsAsync<NotSupportedException>(() => peer.WriteAsync(manufacturer, 1));
        Assert.Throws<ArgumentException>(() => peer.Interpret(new ForeignPdoSignal[]
        {
            new(4, default, 65, 0x184, 0x686C, 0, new byte[] { 0xFE }, default),
        }));
        var signals = peer.Interpret(new ForeignPdoSignal[]
        {
            new(3, default, 65, 0x183, 0x686C, 0, new byte[] { 0xFE, 0x0F }, default, 12),
            new(3, default, 65, 0x183, 0x606C, 0, new byte[] { 0xFE }, default),
            new(3, default, 65, 0x183, 0x686C, 1, new byte[] { 0xFE }, default),
            new(3, default, 65, 0x183, 0x6FFD, 0, new byte[] { 0xFE }, default),
        });
        signals[0].Definition.Should().BeSameAs(Cia402Objects.VelocityActual);
        signals[0].Value.Should().Be(-2);
        signals.Skip(1).Should().OnlyContain(s => s.Definition == null && s.Value == 254);
    }

    [Theory]
    [InlineData("1000", "0x00040192", "Drive type")]
    [InlineData("6502", "1", "6502h")]
    [InlineData("6040", "15", "controlword")]
    [InlineData("6060", "5", "Invalid drive mode")]
    [InlineData("6060", "11", "Invalid drive mode")]
    [InlineData("6007", "4", "reaction option")]
    [InlineData("6007", "-1", "reaction option")]
    [InlineData("605A", "9", "reaction option")]
    [InlineData("605A", "-1", "reaction option")]
    public void Inconsistent_EDS_defaults_are_rejected_at_attachment(string index, string value, string reason)
    {
        var description = WithDefault(index, value);
        Action open = () => new Cia402Rig(Cia402Device.FromDescription(Configuration), description).Dispose();
        open.Should().Throw<ArgumentException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void A_zero_mode_default_selects_the_first_configured_mode()
    {
        using var rig = new Cia402Rig(Cia402Device.FromDescription(Configuration), WithDefault("6060", "0"));
        rig.Drive.CurrentMode.Should().Be(Cia402Mode.ProfileVelocity);
        rig.Od.ReadSigned(0x6061, 0).Should().Be(3);
    }

    private static CanOpenDeviceDescription WithDefault(string index, string value)
    {
        var text = CanOpenFixtures.Text("cia402-drive.eds");
        int section = text.IndexOf($"[{index}]", StringComparison.Ordinal);
        const string key = "DefaultValue=";
        int start = text.IndexOf(key, section, StringComparison.Ordinal) + key.Length;
        int end = text.IndexOf('\n', start);
        return CanOpenDeviceDescription.ParseEds(text.Remove(start, end - start).Insert(start, value));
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
        var missing = CanOpenFixtures.Text("cia402-drive.eds").Replace("0x60FF", "0x60F0").Replace("[60FF]", "[60F0]");
        Action absent = () => new Cia402Rig(Cia402Device.FromDescription(Configuration), CanOpenDeviceDescription.ParseEds(missing)).Dispose();
        absent.Should().Throw<ArgumentException>().WithMessage("*Missing 60FFh*");
    }
}
