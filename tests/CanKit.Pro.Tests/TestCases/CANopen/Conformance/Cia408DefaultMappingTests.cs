using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia408;
using CanKit.Pro.Tests.TestCases.CANopen.Cia408;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// CiA 408 v2.2.0 §§8.4 and 8.5. This pQ valve assigns mappings 1 and 4 to PDOs 1 and 2.
public class Cia408DefaultMappingTests(ITestOutputHelper output)
{
    private const string Fixture = "cia408-pq-valve.eds";

    [Fact]
    public async Task Pq_Valve_Eds_Exposes_Control_Status_And_Both_Process_Values()
    {
        (await CheckValveAsync(CanOpenFixtures.ValidatedEds(Fixture))).Should().BeNull();
    }

    [Theory]
    [InlineData(0x1601, 0x6300_0110u, 0x6380_0110u)]
    [InlineData(0x1A01, 0x6301_0110u, 0x6381_0110u)]
    public async Task Swapping_The_Two_Process_Values_Reports_The_First_Wrong_Entry(
        ushort index, uint first, uint second)
    {
        var changed = Eds.Of(Fixture)
            .Set($"{index:X4}sub2", "DefaultValue", $"0x{second:X8}")
            .Set($"{index:X4}sub3", "DefaultValue", $"0x{first:X8}");

        (await CheckValveAsync(changed.Parse())).Should().Be(new SdoMismatch(index, 2, first, second, null));
    }

    private async Task<SdoMismatch?> CheckValveAsync(CanOpenDeviceDescription description)
    {
        using var rig = new Cia408Rig(new[] { Cia408Device.FromDescription() }, description);
        var probe = new DefaultMappingProbe(rig, output);
        (await probe.CheckAsync(0x1000, 0x2200_0198)).Should().BeNull();
        (await rig.ReadU8Async(0x6043, 0)).Should().Be(5);

        // Tables 34, 15, 40 and 21. The order distinguishes q from pressure at equal widths.
        return await probe.CheckPdosAsync(
            new DefaultPdo(0x1600, 0x6040_0010),
            new DefaultPdo(0x1A00, 0x6041_0010),
            new DefaultPdo(0x1601, 0x6040_0010, 0x6300_0110, 0x6380_0110),
            new DefaultPdo(0x1A01, 0x6041_0010, 0x6301_0110, 0x6381_0110));
    }
}
