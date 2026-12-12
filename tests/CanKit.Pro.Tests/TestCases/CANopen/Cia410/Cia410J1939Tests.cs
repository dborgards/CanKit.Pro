using CanKit.Pro.CANopen.Cia410;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410J1939Tests
{
    [Fact]
    public void J1939DeviceUsesSamePresetAndScalingAsCanOpen()
    {
        using var device = new Cia410J1939Device(new Cia410Configuration { Transport = Cia410Transport.J1939, Class = Cia410Class.C4 });
        device.SetMeasurement(Cia410Axis.Lateral, -1500);
        device.Write(Cia410Objects.Get(0x6121), 2);
        device.Write(Cia410Objects.Get(0x6122), 42);
        Assert.Equal(42, device.Read(Cia410Objects.SlopeLateral32));
        device.SetMeasurement(Cia410Axis.Lateral, -1490);
        Assert.Equal(52, device.Read(Cia410Objects.SlopeLateral32));
        var messages = device.CreateMessages();
        Assert.Equal(2, messages.Count);
        Assert.Equal(0xFC67u, messages[1].Pgn);
        Assert.Equal(52, Cia410J1939.Decode(messages[1]).Value);
    }
}
