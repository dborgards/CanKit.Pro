using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia401;
using CanKit.Pro.CANopen.Cia408;
using CanKit.Pro.Tests.TestCases.CANopen.Cia401;
using CanKit.Pro.Tests.TestCases.CANopen.Cia408;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// DS312-2-LOGICAL, revision 1. The test declares the population before talking to the node.
// Never use the first device's function bits to select cases for another slot.
public class LogicalDeviceMappingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Eight_Devices_Expose_Independent_Profile_And_Pdo_Ranges()
    {
        var devices = new Cia401Configuration[8];
        for (int i = 0; i < devices.Length; i++)
            devices[i] = new Cia401Configuration { LogicalDevice = i, DigitalInputs = 8 };
        using var rig = new Cia401Rig(devices);
        var probe = new DefaultMappingProbe(rig, output);

        (await probe.CheckAsync(0x1000, 0xFFFF_0191)).Should().BeNull();
        // CiA 312-2 Table 1. The type and input indices advance by 800h, the PDO by 40h.
        var slots = new (ushort Type, ushort Input, ushort Mapping, uint Entry)[]
        {
            (0x67FF, 0x6000, 0x1A00, 0x6000_0108),
            (0x6FFF, 0x6800, 0x1A40, 0x6800_0108),
            (0x77FF, 0x7000, 0x1A80, 0x7000_0108),
            (0x7FFF, 0x7800, 0x1AC0, 0x7800_0108),
            (0x87FF, 0x8000, 0x1B00, 0x8000_0108),
            (0x8FFF, 0x8800, 0x1B40, 0x8800_0108),
            (0x97FF, 0x9000, 0x1B80, 0x9000_0108),
            (0x9FFF, 0x9800, 0x1BC0, 0x9800_0108),
        };
        foreach (var slot in slots)
        {
            var input = new IoBlock(slot.Input, 1, new DefaultPdo(slot.Mapping, slot.Entry));
            (await probe.CheckAsync(slot.Type, 0x0001_0191, input)).Should().BeNull();
        }
    }

    [Theory]
    [InlineData(false, 0x2080_0198u, 0x6040_0010u, 0x6041_0010u)]
    [InlineData(true, 0x4002_0198u, 0x6044_0020u, 0x6045_0020u)]
    public async Task A_Fluid_Power_Device_And_An_Io_Device_Keep_Their_Own_Word_Widths(
        bool drive, uint deviceType, uint controlWord, uint statusWord)
    {
        var fluidPower = new Cia408Device(drive ? Cia408Rig.Drive : Cia408Rig.Valve);
        var options = Cia408Device.AddTo(new CanOpenNodeOptions(), fluidPower);
        using var rig = new Cia401Rig(new Cia401Configuration { LogicalDevice = 1, DigitalOutputs = 9 }, options);
        var probe = new DefaultMappingProbe(rig, output);

        (await probe.CheckAsync(0x1000, 0xFFFF_0198)).Should().BeNull();
        // Project cases derived from CiA 408 v2.2.0 Tables 53, 34 and 15.
        (await probe.CheckAsync(0x67FF, deviceType)).Should().BeNull();
        (await probe.CheckPdosAsync(new DefaultPdo(0x1600, controlWord),
            new DefaultPdo(0x1A00, statusWord))).Should().BeNull();
        (await probe.CheckAsync(0x6FFF, 0x0002_0191,
            new IoBlock(0x6A00, 2, new DefaultPdo(0x1640, 0x6A00_0108, 0x6A00_0208)))).Should().BeNull();
    }
}
