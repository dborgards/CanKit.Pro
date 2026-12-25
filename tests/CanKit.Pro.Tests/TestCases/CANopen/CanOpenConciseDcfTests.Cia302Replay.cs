using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Sdo;
using EdsDcfNet.Models;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.FlyingMasterRig;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-068, FR-CO-075..077. See Conformance/cia302-dcf-replay.md for the two client roles.
public partial class CanOpenConciseDcfTests
{
    // CiA 302-3 §3.3, Figure 1. Deliberately unsorted, with an empty value and a repeated pair.
    private static byte[] ReplayPlan() => new byte[]
    {
        4, 0, 0, 0,
        0x45, 0x23, 0, 1, 0, 0, 0, 0xA1,
        0x00, 0x20, 0, 0, 0, 0, 0,
        0x45, 0x23, 0, 2, 0, 0, 0, 0xC1, 0xC2,
        0x10, 0x20, 7, 1, 0, 0, 0, 0xD1
    };

    private static void BindReplayTarget(MasterRig rig, byte target)
    {
        var description = Description(0x2345, 0x2000, 0x2010);
        var array = description.Objects.Objects[0x2010];
        array.ObjectType = 8;
        array.SubObjects[7] = new CanOpenSubObject
        {
            SubIndex = 7,
            DataType = (ushort)OdDataType.Domain,
            AccessType = AccessType.ReadWrite
        };
        rig.Node.BindPeerDeviceDescription(target, description);
    }

    private static async Task CheckDcfTrace(MasterRig rig, IEnumerable<string> expected)
    {
        await QuiesceAsync(rig.Witness, null);
        var actual = rig.Log.Snapshot()
            .Where(f => f.Id == 0 || f.Id is >= 0x581 and <= 0x67F)
            .Select(f => $"{f.Id:X3} {BitConverter.ToString(f.Data)}");
        actual.Should().Equal(expected, "all SDO requests and replies must match in order with no NMT traffic");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Cia302_Dcf_Apply_In_File_Order(int failAt)
    {
        using var rig = OpenMaster(new CanOpenNodeOptions { MaxSdoTransferBytes = 2 });
        using var peer = rig.OpenPeerNode(Peer);
        BindReplayTarget(rig, Peer);
        var od = peer.ObjectDictionary;
        // A one-byte destination accepts the first value but rejects the repeated pair.
        if (failAt == 3) od.AddU8(0x2345, 0, 42);
        else od.AddDomain(0x2345, 0, new byte[] { 42 }, failAt == 1 ? OdAccess.ReadOnly : OdAccess.ReadWrite);
        od.AddDomain(0x2000, 0, new byte[] { 42 }, failAt == 2 ? OdAccess.ReadOnly : OdAccess.ReadWrite);
        od.AddDomain(0x2010, 7, new byte[] { 42 }, failAt == 4 ? OdAccess.ReadOnly : OdAccess.ReadWrite);

        var operation = Complete(rig, rig.Node.DownloadConciseDcfAsync(Peer, ReplayPlan()));
        if (failAt == 0) await operation;
        else
        {
            var error = await Assert.ThrowsAsync<SdoAbortException>(() => operation);
            error.Origin.Should().Be(SdoAbortOrigin.Peer);
            ushort expectedIndex = failAt switch { 2 => 0x2000, 4 => 0x2010, _ => 0x2345 };
            error.Index.Should().Be(expectedIndex);
            error.Subindex.Should().Be(failAt == 4 ? (byte)7 : (byte)0);
            error.AbortCode.Should().Be(failAt == 3 ? 0x06070012u : 0x06010002u);
        }

        await CheckDcfTrace(rig, ApplyTrace(failAt));
        od.ReadRaw(0x2345, 0).Should().Equal(failAt switch
        {
            1 => new byte[] { 42 },
            2 or 3 => new byte[] { 0xA1 },
            _ => new byte[] { 0xC1, 0xC2 }
        });
        od.ReadRaw(0x2000, 0).Should().Equal(failAt is 1 or 2 ? new byte[] { 42 } : Array.Empty<byte>());
        od.ReadRaw(0x2010, 7).Should().Equal(failAt == 0 ? (byte)0xD1 : (byte)42);
        rig.Node.PeerSdoChannelIsFreeForTests(Peer).Should().BeTrue();
    }

    private static IEnumerable<string> ApplyTrace(int failAt)
    {
        yield return "605 2F-45-23-00-A1-00-00-00";
        if (failAt == 1)
        {
            yield return "585 80-45-23-00-02-00-01-06";
            yield break;
        }
        yield return "585 60-45-23-00-00-00-00-00";
        yield return "605 21-00-20-00-00-00-00-00";
        if (failAt == 2)
        {
            yield return "585 80-00-20-00-02-00-01-06";
            yield break;
        }
        yield return "585 60-00-20-00-00-00-00-00";
        yield return "605 0F-00-00-00-00-00-00-00";
        yield return "585 20-00-00-00-00-00-00-00";
        yield return "605 2B-45-23-00-C1-C2-00-00";
        if (failAt == 3)
        {
            yield return "585 80-45-23-00-12-00-07-06";
            yield break;
        }
        yield return "585 60-45-23-00-00-00-00-00";
        yield return "605 2F-10-20-07-D1-00-00-00";
        yield return failAt == 4 ? "585 80-10-20-07-02-00-01-06" : "585 60-10-20-07-00-00-00-00";
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(127, false)]
    [InlineData(1, true)]
    [InlineData(127, true)]
    public async Task Cia302_Dcf_Store_Read_Then_Request(byte target, bool zeroEntries)
    {
        var plan = zeroEntries ? new byte[4] : ReplayPlan();
        using var rig = OpenMaster(new CanOpenNodeOptions { MaxSdoTransferBytes = plan.Length });
        using var manager = rig.OpenPeerNode(Peer);
        BindStorageManager(rig, target);
        var od = manager.ObjectDictionary;
        od.AddDomain(0x1F22, target, Array.Empty<byte>(), pdoMappable: false);
        od.AddU32(0x1F25, target, 0, OdAccess.WriteOnly, pdoMappable: false);
        var expected = new List<string>();
        if (zeroEntries)
        {
            await Complete(rig, rig.Node.DownloadConciseDcfAsync(target, plan));
            await CheckDcfTrace(rig, expected);
        }

        await Complete(rig, rig.Node.StoreConciseDcfAsync(Peer, target, plan.ToArray()));
        expected.AddRange(SlotTrace(target, zeroEntries, upload: false));
        await CheckDcfTrace(rig, expected);
        od.ReadRaw(0x1F22, target).Should().Equal(plan);

        var read = rig.Node.ReadStoredConciseDcfAsync(Peer, target);
        await Complete(rig, read);
        expected.AddRange(SlotTrace(target, zeroEntries, upload: true));
        await CheckDcfTrace(rig, expected);
        (await read).Should().Equal(plan);
        od.ReadUnsigned(0x1F25, target).Should().Be(0u);

        await Complete(rig, rig.Node.RequestConfigurationAsync(Peer, target));
        expected.Add($"605 23-25-1F-{target:X2}-63-6F-6E-66");
        expected.Add($"585 60-25-1F-{target:X2}-00-00-00-00");
        await CheckDcfTrace(rig, expected);
        od.ReadUnsigned(0x1F25, target).Should().Be(0x666E6F63u);
    }

    // Fixed 1F22h exchanges for the four-byte count and the 36-byte plan above.
    private static IEnumerable<string> SlotTrace(byte target, bool zeroEntries, bool upload)
    {
        string slot = $"22-1F-{target:X2}";
        if (upload)
        {
            yield return $"605 40-{slot}-00-00-00-00";
            yield return zeroEntries ? $"585 43-{slot}-00-00-00-00" : $"585 41-{slot}-24-00-00-00";
        }
        else
        {
            yield return zeroEntries ? $"605 23-{slot}-00-00-00-00" : $"605 21-{slot}-24-00-00-00";
            yield return $"585 60-{slot}-00-00-00-00";
        }
        if (zeroEntries) yield break;

        string[] segments =
        {
            "00-04-00-00-00-45-23-00", "10-01-00-00-00-A1-00-20",
            "00-00-00-00-00-00-45-23", "10-00-02-00-00-00-C1-C2",
            "00-10-20-07-01-00-00-00", "1D-D1-00-00-00-00-00-00"
        };
        for (int i = 0; i < segments.Length; i++)
        {
            string request = i % 2 == 0 ? "60" : "70";
            string acknowledgement = i % 2 == 0 ? "20" : "30";
            yield return upload ? $"605 {request}-00-00-00-00-00-00-00" : $"605 {segments[i]}";
            yield return upload ? $"585 {segments[i]}" : $"585 {acknowledgement}-00-00-00-00-00-00-00";
        }
    }

    public static TheoryData<byte[]> InvalidReplayPlans()
    {
        var plan = ReplayPlan();
        var cases = new TheoryData<byte[]>();
        for (int length = 0; length < plan.Length; length++)
            cases.Add(plan.Take(length).ToArray());
        // Count too small or large, then a short or oversized final value in a complete stream.
        foreach (var (offset, value) in new[] { (0, 3), (0, 5), (31, 0), (31, 2), (34, 128) })
        {
            var invalid = plan.ToArray();
            invalid[offset] = (byte)value;
            cases.Add(invalid);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(InvalidReplayPlans))]
    public async Task Cia302_Dcf_Reject_Before_First_Frame(byte[] invalid)
    {
        using var rig = OpenMaster();
        BindReplayTarget(rig, 1);
        BindStorageManager(rig, 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => Complete(rig,
            rig.Node.DownloadConciseDcfAsync(1, invalid)));
        await CheckDcfTrace(rig, Array.Empty<string>());
        await Assert.ThrowsAsync<InvalidDataException>(() => Complete(rig,
            rig.Node.StoreConciseDcfAsync(Peer, 1, invalid)));
        await CheckDcfTrace(rig, Array.Empty<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    [InlineData(255)]
    public async Task Cia302_Dcf_All_Is_An_Explicit_Request_Only(byte invalid)
    {
        using var rig = OpenMaster();
        using var manager = rig.OpenPeerNode(Peer);
        manager.ObjectDictionary.AddU32(0x1F25, 0x80, 0, OdAccess.WriteOnly, pdoMappable: false);
        BindStorageManager(rig, 127, requestAll: true);
        var plan = ReplayPlan();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.DownloadConciseDcfAsync(invalid, plan));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.StoreConciseDcfAsync(Peer, invalid, plan));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.ReadStoredConciseDcfAsync(Peer, invalid));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Node.RequestConfigurationAsync(Peer, invalid));
        await CheckDcfTrace(rig, Array.Empty<string>());

        await Complete(rig, rig.Node.RequestAllConfigurationsAsync(Peer));
        await CheckDcfTrace(rig, new[] { "605 23-25-1F-80-63-6F-6E-66", "585 60-25-1F-80-00-00-00-00" });
    }

    [Theory]
    [InlineData(SdoTransferMode.Auto)]
    [InlineData(SdoTransferMode.Block)]
    public async Task Cia302_Dcf_Readback_Rejects_A_Truncated_Value_And_Recovers(SdoTransferMode mode)
    {
        using var rig = OpenMaster();
        using var manager = rig.OpenPeerNode(Peer);
        BindStorageManager(rig, 127);
        var plan = ReplayPlan();
        manager.ObjectDictionary.AddDomain(0x1F22, 127, plan.Take(35).ToArray(), pdoMappable: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => Complete(rig,
            rig.Node.ReadStoredConciseDcfAsync(Peer, 127, mode)));
        await QuiesceAsync(rig.Witness, null);
        rig.Node.PeerSdoChannelIsFreeForTests(Peer).Should().BeTrue();

        manager.ObjectDictionary.WriteRaw(0x1F22, 127, plan);
        var retry = rig.Node.ReadStoredConciseDcfAsync(Peer, 127, mode);
        await Complete(rig, retry);
        (await retry).Should().Equal(plan);
        await QuiesceAsync(rig.Witness, null);
        var frames = rig.Log.Snapshot().Where(f => f.Id == 0 || f.Id is >= 0x581 and <= 0x67F).ToArray();
        frames.Should().OnlyContain(f => f.Id == 0x605 || f.Id == 0x585);
        string initiate = mode == SdoTransferMode.Block ? "A4-22-1F-7F" : "40-22-1F-7F";
        frames.Where(f => f.Id == 0x605 && f.Data[0] is 0x40 or 0xA0 or 0xA4)
            .Select(f => BitConverter.ToString(f.Data, 0, 4)).Should().Equal(initiate, initiate);
    }
}
