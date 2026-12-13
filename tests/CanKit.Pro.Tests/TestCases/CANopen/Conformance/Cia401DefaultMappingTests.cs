using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Cia401;
using CanKit.Pro.Tests.TestCases.CANopen.Cia401;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// DS312-2-DEV-TYPE, DS312-2-DEV-DI-MAP and DS312-2-DEV-DO-MAP, revision 1.
// The fixture is a factory image. A commissioned device may legitimately have a different mapping.
public class Cia401DefaultMappingTests(ITestOutputHelper output)
{
    private static Cia401Rig Open(Eds eds) => new(Cia401Device.FromDescription(), eds.Parse());

    private Task<SdoMismatch?> CheckDigitalAsync(Cia401Rig rig)
        => new DefaultMappingProbe(rig, output).CheckAsync(0x1000, 0x0003_0191,
            new IoBlock(0x6000, 2, new DefaultPdo(0x1A00, 0x6000_0108, 0x6000_0208)),
            new IoBlock(0x6200, 2, new DefaultPdo(0x1600, 0x6200_0108, 0x6200_0208)));

    [Fact]
    public async Task Digital_Eds_Exposes_Both_Groups_In_Each_Direction()
    {
        using var rig = OpenFactoryImage("cia401-digital.eds");
        (await CheckDigitalAsync(rig)).Should().BeNull();
    }

    private static Cia401Rig OpenFactoryImage(string name)
        => new(Cia401Device.FromDescription(), CanOpenFixtures.ValidatedEds(name));

    [Fact]
    public async Task Mixed_Eds_Exposes_All_Four_Advertised_Blocks()
    {
        using var rig = OpenFactoryImage("cia401.eds");
        var mismatch = await new DefaultMappingProbe(rig, output).CheckAsync(0x1000, 0x000F_0191,
            new IoBlock(0x6000, 2, new DefaultPdo(0x1A00, 0x6000_0108, 0x6000_0208)),
            new IoBlock(0x6200, 2, new DefaultPdo(0x1600, 0x6200_0108, 0x6200_0208)),
            new IoBlock(0x6401, 2, new DefaultPdo(0x1A01, 0x6401_0110, 0x6401_0210)),
            new IoBlock(0x6411, 2, new DefaultPdo(0x1601, 0x6411_0110, 0x6411_0210)));

        mismatch.Should().BeNull();
    }

    [Fact]
    public async Task One_Digital_Channel_Still_Occupies_A_Whole_Byte()
    {
        using var rig = new Cia401Rig(new Cia401Configuration { DigitalInputs = 1 });
        var mismatch = await new DefaultMappingProbe(rig, output).CheckAsync(0x1000, 0x0001_0191,
            new IoBlock(0x6000, 1, new DefaultPdo(0x1A00, 0x6000_0108)));

        mismatch.Should().BeNull();
    }

    [Theory]
    [InlineData(64, 8, 12)]
    [InlineData(65, 9, 13)]
    public async Task Default_Pdos_Stop_At_Eight_Bytes_And_Twelve_Analog_Channels(
        int digital, byte groups, byte analog)
    {
        using var rig = new Cia401Rig(new Cia401Configuration
        {
            DigitalInputs = digital,
            DigitalOutputs = digital,
            AnalogInputs = analog,
            AnalogOutputs = analog,
        });

        // CiA 401-1 Tables 8, 12, 16, 20, 24, 28, 32 and 36, including each PDO boundary.
        var mismatch = await new DefaultMappingProbe(rig, output).CheckAsync(0x1000, 0x000F_0191,
            new IoBlock(0x6000, groups, new DefaultPdo(0x1A00,
                0x6000_0108, 0x6000_0208, 0x6000_0308, 0x6000_0408,
                0x6000_0508, 0x6000_0608, 0x6000_0708, 0x6000_0808)),
            new IoBlock(0x6200, groups, new DefaultPdo(0x1600,
                0x6200_0108, 0x6200_0208, 0x6200_0308, 0x6200_0408,
                0x6200_0508, 0x6200_0608, 0x6200_0708, 0x6200_0808)),
            new IoBlock(0x6401, analog,
                new DefaultPdo(0x1A01, 0x6401_0110, 0x6401_0210, 0x6401_0310, 0x6401_0410),
                new DefaultPdo(0x1A02, 0x6401_0510, 0x6401_0610, 0x6401_0710, 0x6401_0810),
                new DefaultPdo(0x1A03, 0x6401_0910, 0x6401_0A10, 0x6401_0B10, 0x6401_0C10)),
            new IoBlock(0x6411, analog,
                new DefaultPdo(0x1601, 0x6411_0110, 0x6411_0210, 0x6411_0310, 0x6411_0410),
                new DefaultPdo(0x1602, 0x6411_0510, 0x6411_0610, 0x6411_0710, 0x6411_0810),
                new DefaultPdo(0x1603, 0x6411_0910, 0x6411_0A10, 0x6411_0B10, 0x6411_0C10)));

        mismatch.Should().BeNull();
    }

    [Fact]
    public async Task An_Analog_Pdo_Carries_Only_Its_Implemented_Channels()
    {
        using var rig = new Cia401Rig(new Cia401Configuration { AnalogInputs = 5, AnalogOutputs = 9 });
        var mismatch = await new DefaultMappingProbe(rig, output).CheckAsync(0x1000, 0x000C_0191,
            new IoBlock(0x6401, 5,
                new DefaultPdo(0x1A01, 0x6401_0110, 0x6401_0210, 0x6401_0310, 0x6401_0410),
                new DefaultPdo(0x1A02, 0x6401_0510)),
            new IoBlock(0x6411, 9,
                new DefaultPdo(0x1601, 0x6411_0110, 0x6411_0210, 0x6411_0310, 0x6411_0410),
                new DefaultPdo(0x1602, 0x6411_0510, 0x6411_0610, 0x6411_0710, 0x6411_0810),
                new DefaultPdo(0x1603, 0x6411_0910)));

        mismatch.Should().BeNull();
    }

    [Fact]
    public async Task A_Dangling_Mapping_Reports_The_Missing_Target()
    {
        using var rig = new Cia401Rig(new Cia401Configuration { DigitalInputs = 16, DigitalOutputs = 16 });
        rig.Od.Remove(0x6000, 2).Should().BeTrue();

        (await CheckDigitalAsync(rig)).Should().Be(new SdoMismatch(0x6000, 2, null, null, 0x0609_0011));
    }

    [Theory]
    [InlineData("1000", "0x00020191", 0x1000, 0, 0x0003_0191u, 0x0002_0191u)]
    [InlineData("1A00sub0", "1", 0x1A00, 0, 2u, 1u)]
    [InlineData("1A00sub2", "0x60020108", 0x1A00, 2, 0x6000_0208u, 0x6002_0108u)]
    [InlineData("1600sub1", "0x62020108", 0x1600, 1, 0x6200_0108u, 0x6202_0108u)]
    public async Task A_Different_Factory_Image_Identifies_The_Offending_Sdo(
        string section, string replacement, ushort index, byte sub, uint expected, uint actual)
    {
        using var rig = Open(Eds.Of("cia401-digital.eds").Set(section, "DefaultValue", replacement));
        (await CheckDigitalAsync(rig)).Should().Be(new SdoMismatch(index, sub, expected, actual, null));
    }

    [Fact]
    public async Task An_Advertised_But_Absent_Analog_Input_Reports_The_Remote_Abort()
    {
        using var rig = Open(Eds.Of("cia401-digital.eds").Set("1000", "DefaultValue", "0x00070191"));
        var mismatch = await new DefaultMappingProbe(rig, output).CheckAsync(0x1000, 0x0007_0191,
            new IoBlock(0x6401, 1, new DefaultPdo(0x1A01, 0x6401_0110)));

        mismatch.Should().Be(new SdoMismatch(0x6401, 0, 1, null, 0x0602_0000));
    }
}
