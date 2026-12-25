using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.FlyingMasterRig;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-070..073. Each checkpoint compares the complete NMT history since election.
public partial class CanOpenBootIdentityTests
{
    private static CanOpenNodeOptions SupervisionOptions(bool runtime = true) => new()
    {
        EnableBootKeepAlive = true,
        EnableNmtBootupHandler = true,
        EnableNmtErrorHandler = runtime,
        SdoTimeout = TimeSpan.FromMilliseconds(100)
    };

    private static async Task AnnounceAsync(MasterRig rig, byte state)
    {
        TransmitHeartbeat(rig.Peer, Slave, state);
        await QuiesceAsync(rig.Witness, null);
    }

    private static Task ElapseAsync(MasterRig rig, int milliseconds)
        => AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(milliseconds));

    private static void CheckSupervision(MasterRig rig, SlaveBootStatus status, params string[] commands)
    {
        var frames = rig.Log.Snapshot();
        frames.Where(f => f.Id == 0).Select(f => BitConverter.ToString(f.Data)).Should().Equal(commands);
        frames.Should().NotContain(f => f.Id == 0x605, "these paths require no SDO transfer");
        Result(rig).Status.Should().Be(status);
    }

    [Theory]
    [InlineData(true, 0x10u, "81-05")]
    [InlineData(true, 0x50u, "02-05")]
    [InlineData(false, 0x50u, null)]
    public async Task Cia302_Supervision_Initial_Timeout(bool mandatory, uint startup, string? action)
    {
        using var rig = OpenMaster(SupervisionOptions());
        ConfigureErrorControl(rig, mandatory: mandatory);
        rig.Node.ObjectDictionary.WriteUnsigned(Startup, 0, startup);
        await Elect(rig);

        await AnnounceAsync(rig, 5);
        await ElapseAsync(rig, 99);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl);
        await ElapseAsync(rig, 1);
        var expected = action is null ? Array.Empty<string>() : new[] { action };
        CheckSupervision(rig, SlaveBootStatus.ErrorControlFailed, expected);
        await AnnounceAsync(rig, 5);
        await ElapseAsync(rig, 100);
        CheckSupervision(rig, SlaveBootStatus.ErrorControlFailed, expected);
    }

    [Theory]
    [InlineData(true, 0x10u, "81-00")]
    [InlineData(true, 0x40u, "02-00")]
    [InlineData(true, 0x50u, "02-00")]
    [InlineData(false, 0x50u, "81-05")]
    [InlineData(true, 0u, "81-05")]
    public async Task Cia302_Supervision_Loss_After_Keep_Alive(bool mandatory, uint startup, string action)
    {
        using var rig = OpenMaster(SupervisionOptions());
        using var probe = new BootGuardProbe(rig.Peer);
        ConfigureErrorControl(rig, mandatory: mandatory, guardMs: 20, retries: 1);
        rig.Node.ObjectDictionary.WriteUnsigned(Startup, 0, startup);
        await Elect(rig);

        await AnnounceAsync(rig, 5);
        await ElapseAsync(rig, 99);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl);
        await AnnounceAsync(rig, 5);
        await ElapseAsync(rig, 99);
        CheckSupervision(rig, SlaveBootStatus.InitiallyOperational);
        probe.Requests.Should().Be(0, "1016h takes precedence over guarding");
        await ElapseAsync(rig, 1);
        CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, action);

        await AnnounceAsync(rig, 5);
        CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, action);
        await AnnounceAsync(rig, 0);
        if (action != "81-05")
        {
            await AnnounceAsync(rig, 0x7F);
            await ElapseAsync(rig, 100);
            CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, action);
            return;
        }

        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl, action);
        await AnnounceAsync(rig, 0x7F);
        await ElapseAsync(rig, 99);
        CheckSupervision(rig, SlaveBootStatus.StartRequested, action, "01-05");
        await ElapseAsync(rig, 1);
        CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, action, "01-05", action);
    }

    [Theory]
    [InlineData(0x04, true)]
    [InlineData(0x7F, true)]
    [InlineData(0x7F, false)]
    public async Task Cia302_Supervision_Repeated_Bootup(byte initial, bool runtime)
    {
        using var rig = OpenMaster(SupervisionOptions(runtime));
        ConfigureErrorControl(rig);
        await Elect(rig);

        await AnnounceAsync(rig, initial);
        await AnnounceAsync(rig, 5);
        CheckSupervision(rig, SlaveBootStatus.CheckingKeepAlive, "82-05");
        await AnnounceAsync(rig, 0);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl, "82-05");
        await AnnounceAsync(rig, 0x7F);
        CheckSupervision(rig, SlaveBootStatus.StartRequested, "82-05", "01-05");

        await AnnounceAsync(rig, 0);
        await ElapseAsync(rig, 60);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl, "82-05", "01-05");
        await AnnounceAsync(rig, 0);
        await ElapseAsync(rig, 99);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl, "82-05", "01-05");
        await AnnounceAsync(rig, 5);
        CheckSupervision(rig, SlaveBootStatus.StartRequested, "82-05", "01-05", "01-05");
        await ElapseAsync(rig, 100);
        if (runtime)
            CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, "82-05", "01-05", "01-05", "81-05");
        else
            CheckSupervision(rig, SlaveBootStatus.StartRequested, "82-05", "01-05", "01-05");
    }

    [Theory]
    [InlineData(0x05)]
    [InlineData(0x85)]
    public async Task Cia302_Supervision_Guard_Retry_And_Recovery(byte operational)
    {
        using var rig = OpenMaster(SupervisionOptions());
        using var probe = new BootGuardProbe(rig.Peer);
        ConfigureErrorControl(rig, heartbeatMs: 0, guardMs: 20, retries: 1);
        await Elect(rig);

        await AnnounceAsync(rig, 0x7F);
        await probe.FirstPoll.Task.WaitAsync(ShortTimeout);
        await ElapseAsync(rig, 99);
        CheckSupervision(rig, SlaveBootStatus.CheckingKeepAlive);
        await AnnounceAsync(rig, operational);
        CheckSupervision(rig, SlaveBootStatus.InitiallyOperational);
        await ElapseAsync(rig, 20);
        probe.Requests.Should().BeGreaterThan(1, "monitoring continues after the keep-alive probe");
        byte reply = (byte)(operational ^ 0x80);
        await AnnounceAsync(rig, reply);
        await ElapseAsync(rig, 20);
        await AnnounceAsync(rig, reply); // A repeated toggle cannot buy another interval.
        await ElapseAsync(rig, 19);
        CheckSupervision(rig, SlaveBootStatus.InitiallyOperational);
        await ElapseAsync(rig, 1);
        CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, "81-05");

        await AnnounceAsync(rig, 0);
        CheckSupervision(rig, SlaveBootStatus.StartRequested, "81-05", "01-05");
        await ElapseAsync(rig, 20);
        await ElapseAsync(rig, 19);
        CheckSupervision(rig, SlaveBootStatus.StartRequested, "81-05", "01-05");
        await ElapseAsync(rig, 1);
        CheckSupervision(rig, SlaveBootStatus.ErrorControlReactionRequested, "81-05", "01-05", "81-05");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cia302_Supervision_Reannouncements_And_Boot_Time(bool running)
    {
        using var rig = OpenMaster(SupervisionOptions());
        ConfigureErrorControl(rig);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F89, 0, 80);
        await Elect(rig);

        await AnnounceAsync(rig, 5);
        if (running)
        {
            await AnnounceAsync(rig, 5);
            CheckSupervision(rig, SlaveBootStatus.InitiallyOperational);
        }

        await AnnounceAsync(rig, 0);
        await ElapseAsync(rig, 40);
        await AnnounceAsync(rig, 0);
        await ElapseAsync(rig, 39);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl);
        await ElapseAsync(rig, 1);
        if (!running)
        {
            CheckSupervision(rig, SlaveBootStatus.BootTimeout, "81-05");
            return;
        }

        // A runtime reboot gets its own 80 ms. The superseded deadline must stay silent.
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl);
        await ElapseAsync(rig, 39);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl);
        await ElapseAsync(rig, 1);
        CheckSupervision(rig, SlaveBootStatus.ErrorRecoveryFailed);
        await AnnounceAsync(rig, 0x7F);
        CheckSupervision(rig, SlaveBootStatus.ErrorRecoveryFailed);
        await AnnounceAsync(rig, 0);
        CheckSupervision(rig, SlaveBootStatus.WaitingForErrorControl);
        await AnnounceAsync(rig, 0x7F);
        CheckSupervision(rig, SlaveBootStatus.StartRequested, "01-05");
    }
}
