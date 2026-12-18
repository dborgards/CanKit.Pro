using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia402;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia402;

internal sealed class Cia402Rig : CanOpenProfileRig
{
    internal Cia402Rig(Cia402Device? drive = null, CanOpenDeviceDescription? description = null)
        : this(drive ?? new Cia402Device(new Cia402Configuration()), WritablePdoRecords, description) { }

    internal Cia402Rig(Cia402Device drive, CanOpenNodeOptions options, CanOpenDeviceDescription? description = null)
        : base("cia402", Cia402Device.AddTo(options, drive), description)
    {
        Drive = drive;
        Settle();
    }

    internal Cia402Device Drive { get; }

    internal Cia402Status Status => new((ushort)Od.ReadUnsigned(0x6041, 0));

    internal void Control(ushort word)
    {
        Od.WriteUnsigned(0x6040, 0, word);
        Settle();
    }
}
