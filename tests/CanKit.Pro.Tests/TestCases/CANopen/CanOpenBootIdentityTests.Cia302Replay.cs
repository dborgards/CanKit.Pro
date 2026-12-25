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

// FR-CO-067..069. See Conformance/cia302-boot-replay.md for checkpoints and scope.
public partial class CanOpenBootIdentityTests
{
    public enum VersionCase { Match, DateMismatch, TimeMismatch, NoDate, NoTime, Neither, DateAbort, TimeAbort }

    public static TheoryData<VersionCase, bool, byte, bool> BootReplayCases()
    {
        var cases = new TheoryData<VersionCase, bool, byte, bool>();
        foreach (VersionCase version in Enum.GetValues(typeof(VersionCase)))
            foreach (bool restore in new[] { false, true })
                foreach (byte sub in new byte[] { 0, 1 })
                {
                    cases.Add(version, restore, sub, false);
                    if (version is VersionCase.DateMismatch or VersionCase.TimeMismatch or VersionCase.NoDate or VersionCase.NoTime or VersionCase.Neither)
                        cases.Add(version, restore, sub, true);
                }
        return cases;
    }

    [Theory]
    [MemberData(nameof(BootReplayCases))]
    public async Task Cia302_Boot_Replay(VersionCase version, bool restore, byte sub, bool abortSecondWrite)
    {
        using var rig = OpenMaster(DownloadOptions());
        using var peer = rig.OpenPeerNode(Slave);
        peer.ObjectDictionary.AddDomain(0x2001, 0, new byte[] { 1 });
        if (!abortSecondWrite) peer.ObjectDictionary.AddDomain(0x2000, 0, new byte[] { 2 });
        if (version != VersionCase.DateAbort)
            SetRemote(peer, 0x1020, 1, version == VersionCase.DateMismatch ? 1u : ConfigurationDate);
        if (version != VersionCase.TimeAbort)
            SetRemote(peer, 0x1020, 2, version == VersionCase.TimeMismatch ? 2u : ConfigurationTime);

        ConfigureDownload(rig, restore: restore, restoreSub: sub,
            date: version is VersionCase.NoDate or VersionCase.Neither ? 0 : ConfigurationDate,
            time: version is VersionCase.NoTime or VersionCase.Neither ? 0 : ConfigurationTime);
        SetReplayPlan(rig);

        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.Zero);
        await ElectActive(rig);
        TransmitHeartbeat(rig.Peer, Slave, 0x7F);
        await UntilAsync(rig.Clock, rig.Witness, null, () => Started(rig, Slave) || Started(rig, 0)
            || Result(rig).Status is SlaveBootStatus.ConfigurationReadFailed or SlaveBootStatus.ConfigurationDownloadFailed,
            500, "boot reaches Start or a configuration error");
        await AdvanceAsync(rig.Clock, rig.Witness, null, TimeSpan.Zero);

        AssertBootTrace(rig, BootTrace(version, restore, sub, abortSecondWrite));

        bool readFailed = version is VersionCase.DateAbort or VersionCase.TimeAbort;
        bool updated = !readFailed && version != VersionCase.Match;
        peer.ObjectDictionary.ReadRaw(0x2001, 0).Should().Equal(updated ? (byte)42 : (byte)1);
        if (!abortSecondWrite)
            peer.ObjectDictionary.ReadRaw(0x2000, 0).Should().Equal(updated ? (byte)99 : (byte)2);

        var result = Result(rig);
        result.Status.Should().Be(readFailed ? SlaveBootStatus.ConfigurationReadFailed
            : abortSecondWrite ? SlaveBootStatus.ConfigurationDownloadFailed : SlaveBootStatus.StartRequested);
        if (readFailed || abortSecondWrite)
        {
            result.Index.Should().Be(readFailed ? (ushort)0x1020 : (ushort)0x2000);
            result.Subindex.Should().Be(version == VersionCase.DateAbort ? (byte)1 : readFailed ? (byte)2 : (byte)0);
            result.Error.Should().BeOfType<SdoAbortException>().Which.AbortCode.Should().Be(readFailed ? 0x06090011u : 0x06020000u);
        }
    }

    private static void SetReplayPlan(MasterRig rig)
    {
        // Literal concise DCF in descending index order. Sorting the entries changes the retained prefix.
        CanOpenNodeExtensions.SetSlaveBootConfiguration(rig.Node, Slave, new byte[]
        {
            2, 0, 0, 0,
            1, 0x20, 0, 1, 0, 0, 0, 42,
            0, 0x20, 0, 1, 0, 0, 0, 99
        });
    }

    private static void AssertBootTrace(MasterRig rig, IEnumerable<string> trace)
    {
        var observed = rig.Log.Snapshot()
            .Where(f => f.Id is 0x605 or 0x585 || (f.Id == 0 && f.Data.Length >= 2 && f.Data[1] is 0 or Slave)
                || (f.Id == 0x705 && f.Data.Length == 1 && f.Data[0] == 0))
            .Select(f => $"{f.Id:X3} {BitConverter.ToString(f.Data)}").ToArray();
        var expected = trace.ToArray();
        for (int step = 0; step < Math.Max(observed.Length, expected.Length); step++)
            observed.ElementAtOrDefault(step).Should().Be(expected.ElementAtOrDefault(step),
                "frame {0} must match the boot replay", step + 1);
    }

    // Fixed wire oracle for node 5. No production frame builders, DCF parser or boot decisions.
    private static IEnumerable<string> BootTrace(VersionCase version, bool restore, byte sub, bool abortSecondWrite)
    {
        yield return "705 00"; // Peer opened before the election.
        yield return "000 82-00"; // Cold master resets communication.
        yield return "705 00";
        foreach (var frame in VersionTrace(version))
            yield return frame;
        if (version is not (VersionCase.DateAbort or VersionCase.TimeAbort))
            foreach (var frame in ConfigurationTrace(version, restore, sub, abortSecondWrite))
                yield return frame;
        if (version is VersionCase.DateAbort or VersionCase.TimeAbort || abortSecondWrite)
        {
            yield return "000 81-05"; // Default error reaction for a mandatory node.
            yield return "705 00";
        }
    }

    private static IEnumerable<string> VersionTrace(VersionCase version)
    {
        yield return "605 40-00-10-00-00-00-00-00";
        yield return "585 43-00-10-00-00-00-00-00";
        if (version is not (VersionCase.NoDate or VersionCase.NoTime or VersionCase.Neither))
        {
            yield return "605 40-20-10-01-00-00-00-00";
            if (version == VersionCase.DateAbort)
            {
                yield return "585 80-20-10-01-11-00-09-06";
                yield break;
            }
            if (version == VersionCase.DateMismatch)
                yield return "585 43-20-10-01-01-00-00-00";
            else
            {
                yield return "585 43-20-10-01-78-56-34-12";
                yield return "605 40-20-10-02-00-00-00-00";
                if (version == VersionCase.TimeAbort)
                {
                    yield return "585 80-20-10-02-11-00-09-06";
                    yield break;
                }
                yield return version == VersionCase.Match
                    ? "585 43-20-10-02-F0-DE-BC-9A" : "585 43-20-10-02-02-00-00-00";
            }
        }
    }

    private static IEnumerable<string> ConfigurationTrace(VersionCase version, bool restore, byte sub, bool abortSecondWrite)
    {
        if (version != VersionCase.Match)
        {
            yield return "000 80-05";
            if (restore && sub == 1)
            {
                yield return "605 23-11-10-01-6C-6F-61-64";
                yield return "585 60-11-10-01-00-00-00-00";
                yield return "000 81-05";
                yield return "705 00";
            }
            yield return "605 2F-01-20-00-2A-00-00-00";
            yield return "585 60-01-20-00-00-00-00-00";
            yield return "605 2F-00-20-00-63-00-00-00";
            if (abortSecondWrite)
            {
                yield return "585 80-00-20-00-00-00-02-06";
                yield break;
            }
            yield return "585 60-00-20-00-00-00-00-00";
        }
        yield return "000 01-05";
    }
}
