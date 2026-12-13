using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Cia401;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.Tests.TestCases.CANopen.Cia401;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// CiA 310-1 v1.1.0 §6.2.1.2.2 Table 24, selected writable mapping steps.
// Only disposable, uncommissioned virtual nodes. No writes to an external DUT.
public class Cia310MappingTests(ITestOutputHelper output)
{
    private const uint Invalid = 0x8000_0000;

    [Theory]
    [InlineData(0x1800, 0x1A00, 0x6000_0108u, 0x6000_0208u)]
    [InlineData(0x1400, 0x1600, 0x6200_0108u, 0x6200_0208u)]
    public async Task Reordering_Requires_Both_Disable_Steps_And_Changes_The_Wire_Order(
        ushort communication, ushort mapping, uint first, uint second)
    {
        using var rig = new Cia401Rig(new Cia401Configuration { DigitalInputs = 16, DigitalOutputs = 16 },
            CanOpenProfileRig.WritablePdoRecords);
        var probe = new DefaultMappingProbe(rig, output);
        var original = new DefaultPdo(mapping, first, second);
        await rig.WaitForStateAsync(NmtState.PreOperational);
        (await probe.CheckPdoAsync(original)).Should().BeNull();
        uint cobId = await rig.ReadU32Async(communication, 1);
        (cobId & Invalid).Should().Be(0);

        try
        {
            // CiA 301 §§7.5.2.36 and 7.5.2.38. Isolate each missing step.
            CanOpenProfileRig.AbortCode(await rig.DownloadU8Async(mapping, 0, 0))
                .Should().BeOneOf(0x0601_0000u, 0x0800_0000u);
            (await rig.ReadU8Async(mapping, 0)).Should().Be(2);

            await rig.WriteU32Async(communication, 1, cobId | Invalid);
            CanOpenProfileRig.AbortCode(await rig.DownloadU32Async(mapping, 1, second))
                .Should().BeOneOf(0x0601_0000u, 0x0800_0000u);
            (await rig.ReadU32Async(mapping, 1)).Should().Be(first);

            await WritePairAsync(rig, mapping, second, first);
            await rig.WriteU32Async(communication, 1, cobId);
            (await probe.CheckPdoAsync(new DefaultPdo(mapping, second, first))).Should().BeNull();

            // Application witness beyond the OD readback in Table 24.
            rig.Device.SetDigitalInputs(1, 0x12);
            rig.Device.SetDigitalInputs(2, 0x34);
            await rig.StartAndTakeFirstTpdoAsync();
            if (mapping == 0x1A00)
                rig.Payloads(CanOpenProfileRig.Tpdo1)[0].Should().Equal(0x34, 0x12);
            else
            {
                await rig.SendRpdo1Async(0x56, 0x78);
                rig.Device.ReadDigitalOutputs(1).Should().Be(0x78);
                rig.Device.ReadDigitalOutputs(2).Should().Be(0x56);
            }
        }
        finally
        {
            await rig.EnterPreOperationalAsync();
            await rig.WriteU32Async(communication, 1, cobId | Invalid);
            await WritePairAsync(rig, mapping, first, second);
            await rig.WriteU32Async(communication, 1, cobId);
            (await rig.ReadU32Async(communication, 1)).Should().Be(cobId);
            (await probe.CheckPdoAsync(original)).Should().BeNull();
        }
    }

    private static async Task WritePairAsync(Cia401Rig rig, ushort mapping, uint first, uint second)
    {
        await rig.WriteU8Async(mapping, 0, 0);
        await rig.WriteU32Async(mapping, 1, first);
        await rig.WriteU32Async(mapping, 2, second);
        await rig.WriteU8Async(mapping, 0, 2);
    }

    [Theory]
    [InlineData(0x1400, 0x1600, 0x6200_0908u)]
    [InlineData(0x1800, 0x1A00, 0x6000_0908u)]
    public async Task A_Ninth_Valid_Byte_Cannot_Be_Enabled_In_A_Classic_Pdo(
        ushort communication, ushort mapping, uint ninthGroup)
    {
        using var rig = new Cia401Rig(new Cia401Configuration { DigitalInputs = 72, DigitalOutputs = 72 },
            CanOpenProfileRig.WritablePdoRecords);
        await rig.WaitForStateAsync(NmtState.PreOperational);
        uint cobId = await rig.ReadU32Async(communication, 1);
        (await rig.ReadU8Async(mapping, 0)).Should().Be(8);
        await rig.WriteU32Async(communication, 1, cobId | Invalid);
        await rig.WriteU8Async(mapping, 0, 0);
        await rig.WriteU32Async(mapping, 9, ninthGroup);

        var reply = await rig.DownloadU8Async(mapping, 0, 9);

        // The individual mapping is valid. Only step 4 exceeds the payload limit.
        CanOpenProfileRig.AbortCode(reply).Should().BeOneOf(0x0602_0000u, 0x0604_0042u);
        (await rig.ReadU8Async(mapping, 0)).Should().Be(0);
        await rig.WriteU8Async(mapping, 0, 8);
        await rig.WriteU32Async(communication, 1, cobId);
        (await rig.ReadU8Async(mapping, 0)).Should().Be(8);
    }

    [Theory]
    [InlineData(0x1400, 0x1600, 0x6000_0108u)] // read-only input in a receive PDO
    [InlineData(0x1400, 0x1600, 0x1000_0020u)] // non-mappable device type
    [InlineData(0x1800, 0x1A00, 0x1000_0020u)]
    [InlineData(0x1400, 0x1600, 0x6200_0110u)] // wrong width for an 8-bit group
    [InlineData(0x1800, 0x1A00, 0x6000_0110u)]
    public async Task Invalid_Target_Is_Refused_Without_Overwriting_The_Entry(
        ushort communication, ushort mapping, uint invalidEntry)
    {
        using var rig = new Cia401Rig(new Cia401Configuration { DigitalInputs = 8, DigitalOutputs = 8 },
            CanOpenProfileRig.WritablePdoRecords);
        await rig.WaitForStateAsync(NmtState.PreOperational);
        uint cobId = await rig.ReadU32Async(communication, 1);
        uint original = await rig.ReadU32Async(mapping, 1);
        await rig.WriteU32Async(communication, 1, cobId | Invalid);
        await rig.WriteU8Async(mapping, 0, 0);

        var reply = await rig.DownloadU32Async(mapping, 1, invalidEntry);

        CanOpenProfileRig.AbortCode(reply).Should().BeOneOf(0x0602_0000u, 0x0604_0041u);
        (await rig.ReadU32Async(mapping, 1)).Should().Be(original);
        (await rig.ReadU8Async(mapping, 0)).Should().Be(0);
    }
}
