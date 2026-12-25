using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.FlyingMasterRig;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-032, FR-CO-064..066. See Conformance/cia302-identity-replay.md.
public partial class CanOpenBootIdentityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Cia302_Identity_Replaced_Boot_Cancels_Queued_Start(bool broadcast, bool inhibit)
    {
        using var rig = OpenUnlistedResetMaster(out var gate, inhibit);
        using var peer = new SilentBootPeer(rig.Peer, Slave, request => BootReply(request, 1));
        Configure(rig, simultaneous: broadcast);
        var od = rig.Node.ObjectDictionary;
        if (!broadcast) od.WriteUnsigned(0x1F85, Slave, 1);
        await BeginWarmStartupAsync(rig);
        try
        {
            gate.Entered.IsCompleted.Should().BeTrue();
            TransmitHeartbeat(rig.Peer, Slave, 0x7F);
            await QuiesceAsync(rig.Witness, null);
            Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
            Started(rig, Slave).Should().BeFalse();
            Started(rig, 0).Should().BeFalse();

            // Replace the boot while its Start is still queued behind the reset of node 1.
            od.WriteUnsigned(0x1F85, Slave, 2);
            TransmitHeartbeat(rig.Peer, Slave, 0x7F);
            await QuiesceAsync(rig.Witness, null);
            Result(rig).Status.Should().Be(SlaveBootStatus.IdentityMismatch);
        }
        finally
        {
            gate.Release();
        }

        await rig.Node.NmtQueueForTests.WaitAsync(ShortTimeout);
        await QuiesceAsync(rig.Witness, null);
        Started(rig, Slave).Should().BeFalse();
        Started(rig, 0).Should().BeFalse();
        rig.Log.Snapshot().Should().ContainSingle(f => IsNmt(f, NmtCommand.ResetNode, Slave));
    }

    [Theory]
    [InlineData(false, true, true, "81-06")]
    [InlineData(false, true, false, "01-05 01-06")]
    [InlineData(false, false, true, "01-05")]
    [InlineData(true, true, true, "81-06")]
    [InlineData(true, true, false, "01-05 01-06")]
    [InlineData(true, false, true, "01-05")]
    public async Task Cia302_Identity_Queued_Start_When_Another_Slave_Completes(
        bool inhibit, bool mandatory, bool mismatch, string expectedNmt)
    {
        using var rig = OpenUnlistedResetMaster(out var gate, inhibit);
        using var first = new SilentBootPeer(rig.Peer, Slave, r => BootReply(r, 1));
        using var second = new SilentBootPeer(rig.Peer, 6, r => BootReply(r, mismatch ? 3u : 2u));
        Configure(rig);
        var od = rig.Node.ObjectDictionary;
        od.WriteUnsigned(0x1F81, 6, Assigned | BootSlave | 0x10u | (mandatory ? MandatorySlave : 0u));
        od.WriteUnsigned(0x1F85, Slave, 1);
        od.WriteUnsigned(0x1F85, 6, 2);
        await BeginWarmStartupAsync(rig);
        try
        {
            // Hold node 1's reset so node 5's approved Start is still queued when node 6 reports.
            gate.Entered.IsCompleted.Should().BeTrue();
            TransmitHeartbeat(rig.Peer, Slave, 0x7F);
            await QuiesceAsync(rig.Witness, null);
            first.Requests.Should().Be(1);
            Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
            Started(rig, Slave).Should().BeFalse();

            TransmitHeartbeat(rig.Peer, 6, 0x7F);
            await QuiesceAsync(rig.Witness, null);
            second.Requests.Should().Be(1);
            rig.Node.GetSlaveBootResults().Single(r => r.NodeId == 6).Status.Should().Be(
                mismatch ? SlaveBootStatus.IdentityMismatch : SlaveBootStatus.StartRequested);
        }
        finally
        {
            gate.Release();
        }

        await rig.Node.NmtQueueForTests.WaitAsync(ShortTimeout);
        await QuiesceAsync(rig.Witness, null);
        // StartRequested records queue admission. Only the bus trace proves what was sent.
        Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
        var commands = rig.Log.Snapshot()
            .Where(f => f.Id == 0 && f.Data.Length >= 2 && f.Data[1] is 0 or Slave or 6)
            .Select(f => BitConverter.ToString(f.Data));
        commands.Should().Equal(expectedNmt.Split(' '));
    }

    public enum IdentityFault { Mismatch, Missing, Timeout }

    public static TheoryData<bool, bool, byte, IdentityFault> IdentityFailures()
    {
        var cases = new TheoryData<bool, bool, byte, IdentityFault>();
        foreach (bool active in new[] { false, true })
            foreach (bool mandatory in new[] { false, true })
                for (byte field = 0; field <= 4; field++)
                    foreach (IdentityFault fault in Enum.GetValues(typeof(IdentityFault)))
                        cases.Add(active, mandatory, field, fault);
        return cases;
    }

    // Literal requests in the required order, independent of the production SDO codec.
    private static readonly string[] IdentityRequests =
    {
        "40-00-10-00-00-00-00-00",
        "40-18-10-01-00-00-00-00",
        "40-18-10-02-00-00-00-00",
        "40-18-10-03-00-00-00-00",
        "40-18-10-04-00-00-00-00"
    };

    private static readonly uint[] IdentityValues = { 0x401, 0x11223344, 0x55667788, 0x00020003, 0x89ABCDEF };

    private static void CheckIdentityTrace(MasterRig rig, IEnumerable<string> expected)
    {
        // Timeout abort and NMT error reaction can be dispatched concurrently. Check the abort separately.
        var observed = rig.Log.Snapshot()
            .Where(f => (f.Id == 0x605 && f.Data.FirstOrDefault() != 0x80)
                || (f.Id == 0 && f.Data.Length >= 2 && f.Data[1] is 0 or Slave))
            .Select(f => BitConverter.ToString(f.Data)).ToArray();
        var trace = expected.ToArray();
        for (int step = 0; step < Math.Max(observed.Length, trace.Length); step++)
            observed.ElementAtOrDefault(step).Should().Be(trace.ElementAtOrDefault(step),
                "node 5 must see the expected SDO or NMT request at step {0}", step + 1);
    }

    [Theory]
    [MemberData(nameof(IdentityFailures))]
    public async Task Cia302_Identity_Failure_And_Fresh_Boot(bool active, bool mandatory, byte field, IdentityFault fault)
    {
        using var rig = OpenMaster(active ? ActiveBootOptions()
            : new CanOpenNodeOptions { SdoTimeout = TimeSpan.FromMilliseconds(50) });
        bool repaired = false;
        uint missing = field == 0 ? 0x06020000u : 0x06090011u;
        using var peer = new SilentBootPeer(rig.Peer, Slave, request =>
        {
            byte sub = request[3];
            if (sub >= IdentityValues.Length) return BootReply(request, 0x06090011u, abort: true);
            if (repaired || sub != field) return BootReply(request, IdentityValues[sub]);
            return fault switch
            {
                IdentityFault.Mismatch => BootReply(request, 0xDEADBEEF),
                IdentityFault.Missing => BootReply(request, missing, abort: true),
                _ => null
            };
        });
        Configure(rig, mandatory, simultaneous: mandatory);
        for (int i = 0; i < IdentityValues.Length; i++)
            rig.Node.ObjectDictionary.WriteUnsigned((ushort)(0x1F84 + i), Slave, IdentityValues[i]);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F89, 0, 500);
        await ElectActive(rig);
        if (!active)
        {
            CheckIdentityTrace(rig, new[] { "82-00" });
            TransmitHeartbeat(rig.Peer, Slave, 0x7F);
        }

        var prefix = new List<string> { "82-00" };
        prefix.AddRange(IdentityRequests.Take(field + 1));
        await QuiesceAsync(rig.Witness, null);
        if (fault == IdentityFault.Timeout)
        {
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(49));
            CheckIdentityTrace(rig, prefix);
            Result(rig).Status.Should().Be(SlaveBootStatus.VerifyingIdentity);
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(1));
        }

        bool retry = active && (!mandatory || (field == 0 && fault == IdentityFault.Timeout));
        if (mandatory && !retry) prefix.Add("81-05");
        CheckIdentityTrace(rig, prefix);
        var failure = Result(rig);
        failure.Index.Should().Be(field == 0 ? (ushort)0x1000 : (ushort)0x1018);
        failure.Subindex.Should().Be(field);
        failure.ExpectedValue.Should().Be(IdentityValues[field]);
        var aborts = rig.Log.Snapshot().Where(f => f.Id == 0x605 && f.Data.FirstOrDefault() == 0x80)
            .Select(f => BitConverter.ToString(f.Data)).ToArray();
        if (fault == IdentityFault.Timeout)
            aborts.Should().Equal($"80-{IdentityRequests[field].Substring(3, 8)}-00-00-04-05");
        else aborts.Should().BeEmpty();
        if (fault == IdentityFault.Mismatch)
        {
            failure.Status.Should().Be(SlaveBootStatus.IdentityMismatch);
            failure.ActualValue.Should().Be(0xDEADBEEF);
            failure.Error.Should().BeNull();
        }
        else
        {
            failure.Status.Should().Be(SlaveBootStatus.IdentityReadFailed);
            failure.ActualValue.Should().BeNull();
            var abort = failure.Error.Should().BeOfType<SdoAbortException>().Which;
            abort.Origin.Should().Be(fault == IdentityFault.Timeout ? SdoAbortOrigin.Local : SdoAbortOrigin.Peer);
            abort.AbortCode.Should().Be(fault == IdentityFault.Timeout ? 0x05040000u : missing);
        }

        rig.Node.State.Should().Be(mandatory ? NmtState.PreOperational : NmtState.Operational);
        repaired = true;
        if (retry)
        {
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(99));
            CheckIdentityTrace(rig, prefix);
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(1));
        }
        else
        {
            await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(100));
            CheckIdentityTrace(rig, prefix);
            rig.Node.StopFlyingMaster();
            await ElectActive(rig);
            prefix.Add("82-00");
            if (!active) TransmitHeartbeat(rig.Peer, Slave, 0x7F);
        }
        await QuiesceAsync(rig.Witness, null);
        CheckIdentityTrace(rig, prefix.Concat(IdentityRequests).Append("01-05"));
        Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
        rig.Node.State.Should().Be(NmtState.Operational);
    }

    [Theory]
    [InlineData(false, 0x14u, false)] // Boot bit without assignment.
    [InlineData(true, 0x14u, false)]
    [InlineData(false, 0x11u, true)] // Assigned but application-managed.
    [InlineData(true, 0x11u, true)]
    public async Task Cia302_Identity_Excluded(bool active, uint assignment, bool tracked)
    {
        using var rig = OpenMaster(active ? ActiveBootOptions() : ReachabilityOptions());
        Configure(rig, simultaneous: true);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F81, Slave, assignment);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F85, Slave, 123);
        await ElectActive(rig);
        TransmitHeartbeat(rig.Peer, Slave, 0x7F);
        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.FromMilliseconds(200));
        CheckIdentityTrace(rig, new[] { "82-00" });
        if (tracked) Result(rig).Status.Should().Be(SlaveBootStatus.Announced);
        else rig.Node.GetSlaveBootResults().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false, false, "01-00")]
    [InlineData(false, true, false, "01-05")]
    [InlineData(true, false, false, "01-05")]
    [InlineData(false, false, true, "01-05")]
    [InlineData(false, true, true, "01-05")]
    [InlineData(true, false, true, "01-05")]
    public async Task Cia302_Identity_Zero_Device_Type(bool active, bool requireUpload, bool checkRevision, string start)
    {
        using var rig = OpenMaster(active ? ActiveBootOptions()
            : new CanOpenNodeOptions { RequireBootDeviceTypeUpload = requireUpload });
        using var peer = new SilentBootPeer(rig.Peer, Slave,
            request => BootReply(request, request[3] == 3 ? 0x00020004u : 0x401u));
        Configure(rig, simultaneous: true);
        if (checkRevision) rig.Node.ObjectDictionary.WriteUnsigned(0x1F87, Slave, 0x00020003);
        await ElectActive(rig);
        var trace = new List<string> { "82-00" };
        if (!active)
        {
            CheckIdentityTrace(rig, trace);
            TransmitHeartbeat(rig.Peer, Slave, 0x7F);
        }
        await QuiesceAsync(rig.Witness, null);
        if (active || requireUpload) trace.Add(IdentityRequests[0]);
        if (checkRevision) trace.Add(IdentityRequests[3]);
        trace.Add(start);
        CheckIdentityTrace(rig, trace);
        Result(rig).Status.Should().Be(SlaveBootStatus.StartRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cia302_Identity_Queued_Active_Reset(bool stop)
    {
        using var rig = OpenActiveResetMaster(out var gate);
        using var first = new SilentBootPeer(rig.Peer, Slave, r => BootReply(r, 1));
        using var second = new SilentBootPeer(rig.Peer, 6, r => BootReply(r, 2));
        Configure(rig);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F81, Slave, Assigned | BootSlave | MandatorySlave);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F81, 6, Assigned | BootSlave | MandatorySlave);
        rig.Node.ObjectDictionary.WriteUnsigned(0x1F84, 6, 2);
        try
        {
            using var waitFirst = rig.Witness.AllowPeerVerificationWait(Slave);
            using var waitSecond = rig.Witness.AllowPeerVerificationWait(6);
            await ElectActive(rig);
            gate.Entered.IsCompleted.Should().BeTrue();
            second.Requests.Should().Be(0);
            if (stop) rig.Node.StopFlyingMaster();
        }
        finally
        {
            gate.Release();
        }

        await QuiesceAsync(rig.Witness, null);
        var frames = rig.Log.Snapshot();
        if (stop)
        {
            frames.Should().NotContain(f => IsNmt(f, NmtCommand.ResetCommunication, 6));
            second.Requests.Should().Be(0);
            Started(rig, 6).Should().BeFalse();
            Started(rig, 0).Should().BeFalse();
        }
        else
        {
            frames.Should().ContainSingle(f => IsNmt(f, NmtCommand.ResetCommunication, 6));
            second.Requests.Should().Be(1);
            Started(rig, 6).Should().BeTrue();
            Started(rig, 0).Should().BeFalse();
        }
    }
}
