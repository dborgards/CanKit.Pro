using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia404;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia404;

internal sealed class Cia404Rig : CanOpenProfileRig
{
    internal Cia404Rig(Cia404Configuration configuration, CanOpenDeviceDescription? description = null)
        : this(description == null ? new Cia404Device(configuration) : Cia404Device.FromDescription(configuration), description) { }

    internal Cia404Rig(Cia404Device device, CanOpenDeviceDescription? description = null)
        : base("cia404", Cia404Device.AddTo(WritablePdoRecords, device), description)
    {
        Device = device;
        Settle();
    }

    internal Cia404Device Device { get; }

    internal double Read(ushort index, byte sub = 1)
        => Cia404Codec.Decode(Cia404Objects.Get(index).EntryType(sub), Od.ReadRaw(index, sub));

    internal void Write(ushort index, double value, byte sub = 1)
    {
        Od.WriteRaw(index, sub, Cia404Codec.Encode(Cia404Objects.Get(index).EntryType(sub), value));
        Settle();
    }

    internal void Sample(double value, byte channel = 1, bool fault = false)
    {
        Device.SetMeasurement(channel, value, fault);
        Settle();
    }
}
