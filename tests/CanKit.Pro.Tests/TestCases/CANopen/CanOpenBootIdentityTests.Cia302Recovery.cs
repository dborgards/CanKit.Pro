using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.FlyingMasterRig;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-067..069. Preserve the entire wire history across interruption and recovery.
public partial class CanOpenBootIdentityTests
{
    [Theory]
    [InlineData(NmtCommand.EnterPreOperational, false)]
    [InlineData(NmtCommand.EnterPreOperational, true)]
    [InlineData(NmtCommand.ResetNode, false)]
    [InlineData(NmtCommand.ResetNode, true)]
    public async Task Cia302_Delayed_Confirmation(NmtCommand command, bool loseRole)
    {
        using var rig = OpenDownloadGate(command, out var gate);
        using var peer = rig.OpenPeerNode(Slave);
        peer.ObjectDictionary.AddDomain(0x2001, 0, new byte[] { 1 });
        peer.ObjectDictionary.AddDomain(0x2000, 0, new byte[] { 2 });
        ConfigureDownload(rig, restore: true);
        SetReplayPlan(rig);

        gate.HoldAfterTransmit = true;
        IDisposable? held = null;
        gate.BeforeHold = () => held ??= rig.Witness.AllowPeerVerificationWait(Slave);
        var complete = BootTrace(VersionCase.Neither, true, 1, false).ToArray();
        // Pre-operational blocks the restore. A reset on the bus can already elicit boot-up.
        string blocked = command == NmtCommand.EnterPreOperational
            ? "605 23-11-10-01-6C-6F-61-64" : "605 2F-01-20-00-2A-00-00-00";
        int boundary = Array.IndexOf(complete, blocked);
        boundary.Should().BePositive("the reference history must include the first blocked transfer");
        var prefix = complete.Take(boundary).ToArray();
        try
        {
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.Zero);
            rig.Node.StartFlyingMaster(1, Heartbeat);
            await UntilAsync(rig.Clock, rig.Witness, null, () => rig.Node.FlyingMasterRole == FlyingMasterRole.Active,
                800, "the priority-one master wins the initial election");
            TransmitHeartbeat(rig.Peer, Slave, 0x7F);
            await UntilAsync(rig.Clock, rig.Witness, null, () => gate.Entered.IsCompleted
                && rig.Log.Snapshot().Any(f => IsNmt(f, command, Slave)), 300, "the held command reached node 5");
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(150));
            AssertBootTrace(rig, prefix);
            Result(rig).Status.Should().Be(SlaveBootStatus.VerifyingConfiguration);
            peer.ObjectDictionary.ReadRaw(0x2001, 0).Should().Equal(1);
            peer.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(2);
            if (loseRole)
            {
                // Node 34 announces priority zero while our priority-one master awaits confirmation.
                rig.Peer.Transmit(CanFrame.Classic(0x071, new byte[] { 0, 34 }, isExtendedFrame: false));
                await UntilAsync(rig.Clock, rig.Witness, null, () => rig.Node.FlyingMasterRole == FlyingMasterRole.Standby
                    && rig.Node.PeerSdoChannelIsFreeForTests(Slave), 100, "standby releases the channel before confirmation");
            }
        }
        finally
        {
            gate.Release();
            held?.Dispose();
        }

        await rig.Node.NmtQueueForTests.WaitAsync(ShortTimeout);
        await QuiesceAsync(rig.Witness, null);
        if (loseRole)
        {
            rig.Node.ActiveFlyingMasterNodeId.Should().Be(34);
            rig.Node.GetSlaveBootResults().Should().BeEmpty();
            AssertBootTrace(rig, prefix);
            peer.ObjectDictionary.ReadRaw(0x2001, 0).Should().Equal(1);
            peer.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(2);
            return;
        }

        await UntilAsync(rig.Clock, rig.Witness, null, () => Started(rig, Slave), 300, "confirmation releases the plan");
        AssertBootTrace(rig, complete);
        peer.ObjectDictionary.ReadRaw(0x2001, 0).Should().Equal(42);
        peer.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(99);
        Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
    }

    [Theory]
    [InlineData(VersionCase.DateMismatch, false)]
    [InlineData(VersionCase.DateMismatch, true)]
    [InlineData(VersionCase.TimeMismatch, false)]
    [InlineData(VersionCase.TimeMismatch, true)]
    public async Task Cia302_Partial_Dcf_Recovery(VersionCase mismatch, bool restart)
    {
        using var rig = OpenMaster(DownloadOptions(active: true));
        using var peer = rig.OpenPeerNode(Slave);
        bool date = mismatch == VersionCase.DateMismatch;
        peer.ObjectDictionary.AddU32(0x1020, 1, date ? 1u : ConfigurationDate);
        peer.ObjectDictionary.AddU32(0x1020, 2, date ? ConfigurationTime : 2u);
        ConfigureDownload(rig, mandatory: false, date: ConfigurationDate, time: ConfigurationTime);
        // The first entry repairs the signature. Object 2000h is absent on the first attempt.
        CanOpenNodeExtensions.SetSlaveBootConfiguration(rig.Node, Slave, date
            ? new byte[] { 2, 0, 0, 0, 0x20, 0x10, 1, 4, 0, 0, 0, 0x78, 0x56, 0x34, 0x12, 0, 0x20, 0, 1, 0, 0, 0, 42 }
            : new byte[] { 2, 0, 0, 0, 0x20, 0x10, 2, 4, 0, 0, 0, 0xF0, 0xDE, 0xBC, 0x9A, 0, 0x20, 0, 1, 0, 0, 0, 42 });

        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.Zero);
        await ElectActive(rig);
        await UntilAsync(rig.Clock, rig.Witness, null, () => Result(rig).Status == SlaveBootStatus.ConfigurationDownloadFailed,
            300, "the second write aborts on the optional node");
        var prefix = new[] { "705 00", "000 82-00", "705 00" }
            .Concat(VersionTrace(mismatch)).Concat(SignaturePlanTrace(date, abort: true)).ToArray();
        AssertBootTrace(rig, prefix);
        Result(rig).Index.Should().Be(0x2000);
        Result(rig).Error.Should().BeOfType<SdoAbortException>().Which.AbortCode.Should().Be(0x06020000u);
        peer.ObjectDictionary.ReadUnsigned(0x1020, 1).Should().Be(ConfigurationDate);
        peer.ObjectDictionary.ReadUnsigned(0x1020, 2).Should().Be(ConfigurationTime);

        peer.ObjectDictionary.AddDomain(0x2000, 0, new byte[] { 7 });
        if (restart) rig.Node.StopFlyingMaster();
        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(99));
        AssertBootTrace(rig, prefix);
        peer.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(7);
        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(1));
        if (restart)
        {
            AssertBootTrace(rig, prefix);
            await ElectActive(rig);
        }
        else
        {
            ConfigurationRequests(rig).Count(r => r.Item1 == 0x1000).Should().Be(2, "the retry is due at 100 ms");
        }
        await UntilAsync(rig.Clock, rig.Witness, null, () => Started(rig, Slave), 400, "both entries are acknowledged before Start");
        var reset = restart ? new[] { "000 82-00", "705 00" } : Array.Empty<string>();
        AssertBootTrace(rig, prefix.Concat(reset).Concat(VersionTrace(VersionCase.Match))
            .Concat(SignaturePlanTrace(date, abort: false)));
        peer.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(42);
        Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
    }

    private static IEnumerable<string> SignaturePlanTrace(bool date, bool abort)
    {
        yield return "000 80-05";
        yield return date ? "605 23-20-10-01-78-56-34-12" : "605 23-20-10-02-F0-DE-BC-9A";
        yield return date ? "585 60-20-10-01-00-00-00-00" : "585 60-20-10-02-00-00-00-00";
        yield return "605 2F-00-20-00-2A-00-00-00";
        if (abort)
        {
            yield return "585 80-00-20-00-00-00-02-06";
            yield break;
        }
        yield return "585 60-00-20-00-00-00-00-00";
        yield return "000 01-05";
    }
}
