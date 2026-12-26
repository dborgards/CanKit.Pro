using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.FlyingMasterRig;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-032, CiA 302-2 v4.1.0 §6.3. Literal wire values keep the check independent of the validator.
public partial class CanOpenFlyingMasterTests
{
    [Theory]
    [InlineData(0x25)]
    [InlineData(0x45)]
    [InlineData(0x65)]
    public async Task Slave_Assignment_Rejects_Software_Changes_Without_Restarting_Boot(byte requested)
    {
        using var rig = OpenMaster();
        Tighten(rig.Node);
        (await Exchange(0x23, 0x05)).Should().Equal(0x60, 0x81, 0x1F, 5, 0, 0, 0, 0);
        rig.Node.StartFlyingMaster(0, Heartbeat);
        await UntilAsync(rig.Clock, rig.Witness, null,
            () => rig.Node.FlyingMasterRole == FlyingMasterRole.Active, 800, "the master is active");
        rig.Log.Clear();

        (await Exchange(0x23, requested)).Should().Equal(0x80, 0x81, 0x1F, 5, 0x30, 0, 9, 6);
        (await Exchange(0x40, 0)).Should().Equal(0x43, 0x81, 0x1F, 5, 5, 0, 0, 0);
        rig.Log.Snapshot().Should().NotContain(f => f.Id == 0);

        TransmitHeartbeat(rig.Peer, 5, 0x7F);
        await QuiesceAsync(rig.Witness, null);
        rig.Log.Snapshot().Where(f => f.Id == 0).Single().Data.Should().Equal(1, 5);

        // A supported edit still restarts the live boot and can be read back on the same channel.
        rig.Log.Clear();
        (await Exchange(0x23, 0x0D)).Should().Equal(0x60, 0x81, 0x1F, 5, 0, 0, 0, 0);
        (await Exchange(0x40, 0)).Should().Equal(0x43, 0x81, 0x1F, 5, 0x0D, 0, 0, 0);
        rig.Log.Snapshot().Should().Contain(f => IsNmt(f, NmtCommand.ResetCommunication, 5));

        async Task<byte[]> Exchange(byte command, byte low)
        {
            int before = rig.Log.Snapshot().Count;
            Transmit(rig.Peer, 0x610, command, 0x81, 0x1F, 5, low, 0, 0, 0);
            await QuiesceAsync(rig.Witness, null);
            return rig.Log.Snapshot().Skip(before).Single(f => f.Id == 0x590).Data;
        }
    }

    [Fact]
    public void Slave_Assignment_Compares_Only_The_Changed_Software_Bits()
    {
        using var rig = OpenMaster();
        var od = rig.Node.ObjectDictionary;
        // Seed an existing word outside the validated write path to exercise both directions.
        od.Declare(0x1F81, 127, OdDataType.Unsigned32, OdAccess.ReadWrite, new byte[] { 0x65, 0, 0, 0 }, pdoMappable: false);
        od.WriteUnsigned(0x1F81, 127, 0x0065_00F5);
        od.TryWriteRaw(0x1F81, 127, new byte[] { 5, 0, 0, 0 }, out var abort).Should().BeFalse();
        abort.Should().Be(SdoAbortCode.ValueRangeExceeded);
        od.ReadUnsigned(0x1F81, 127).Should().Be(0x0065_00F5);
    }

    [Fact]
    public void Slave_Assignment_Bits_Do_Not_Restrict_Other_Boot_Arrays()
    {
        using var rig = OpenMaster(new CanOpenNodeOptions { EnableBootConfigurationDownload = true });
        var od = rig.Node.ObjectDictionary;
        foreach (ushort index in new ushort[] { 0x1F84, 0x1F85, 0x1F86, 0x1F87, 0x1F88, 0x1F26, 0x1F27, 0x1F8A })
        {
            od.WriteUnsigned(index, 5, 0x65);
            od.ReadUnsigned(index, 5).Should().Be(0x65);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Slave_Assignment_Invalid_Description_Keeps_The_Default_And_Reports_The_Abort(bool dcf)
    {
        string file = NetworkListEds(accepted: true, assignment: 0x65);
        var description = dcf ? CanOpenDeviceDescription.ParseDcf(file) : CanOpenDeviceDescription.ParseEds(file);
        using var bus = Open(NewSession(), 0);
        using var node = OpenClockedNode(bus, LeftId, new ManualTimeSource(),
            out _, description);

        node.ObjectDictionary.ReadUnsigned(0x1F81, 0x22).Should().Be(0u);
        var finding = node.DeviceDescription!.Findings.Single(f => f.Index == 0x1F81 && f.Subindex == 0x22);
        finding.Outcome.Should().Be(DeviceDescriptionOutcome.Corrected);
        finding.AbortCode.Should().Be(SdoAbortCode.ValueRangeExceeded);
    }
}
