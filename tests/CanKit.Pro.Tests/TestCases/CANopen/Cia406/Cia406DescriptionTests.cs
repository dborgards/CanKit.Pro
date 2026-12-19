using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia406;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Reliability;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia406;

[Trait("Requirement", "FR-CO-085")]
public sealed class Cia406DescriptionTests
{
    // Attach against a stand-alone dictionary so tests can model partially populated
    // descriptions and check the profile's own validation independently of the EDS parser.
    private sealed class Host : ICanOpenApplicationHost
    {
        public ObjectDictionary ObjectDictionary { get; } = new();
        public bool IsOnActor => true;
        public NmtState State => NmtState.PreOperational;
        public TimeSpan Now => TimeSpan.Zero;
        public bool CommunicationFailureActive => false;
        public void Post(Action action) => action();
        public void WriteOwn(ushort index, byte subindex, byte[] value) => ObjectDictionary.WriteRaw(index, subindex, value);
        public void SetDeviceType(int logicalDevice, CanOpenDeviceType deviceType) => ObjectDictionary.AddU32(
            (ushort)(0x67FF + 0x800 * logicalDevice), 0, deviceType.Value, OdAccess.ReadOnly, false);
        public void SetDefaultTpdo(int pdoNumber, PdoMapping mapping, bool enabled = true) { }
        public void RequestTransmission(IReadOnlyList<CanOpenObjectAddress> entries, int? answeringRpdo = null) { }
        public void RaiseError(ushort errorCode, byte errorRegisterBits, ReadOnlySpan<byte> manufacturerSpecific = default)
            => Error = errorCode;
        public void ClearError(ushort errorCode) => Error = 0;
        internal ushort Error { get; private set; }
        public NmtState? ErrorBehaviorTarget(byte subindex) => null;
        public void RequestNmtState(NmtState target) => throw new InvalidOperationException();
        public IDeadline Arm(TimeSpan delay, Action onExpired) => throw new NotSupportedException();
        public IDisposable ArmPeriodic(TimeSpan period, Action onTick) => throw new NotSupportedException();
        public void SetDefaultRpdo(int pdoNumber, PdoMapping mapping) => throw new NotSupportedException();
        public void RequestTransmissionOfTpdo(int pdoNumber) => throw new NotSupportedException();
        public void SendWarning(ushort errorCode, ReadOnlySpan<byte> manufacturerSpecific = default) => throw new NotSupportedException();
    }

    private static Host Generated(Cia406Configuration config)
    {
        var host = new Host();
        new Cia406Device(config).Attach(host);
        return host;
    }

    [Fact]
    public void Attachment_is_exclusive_and_a_failed_attach_can_be_retried()
    {
        var config = new Cia406Configuration();
        var encoder = new Cia406Device(config);
        Assert.Throws<ArgumentNullException>(() => new Cia406Device(null!));
        Assert.Throws<ArgumentNullException>(() => Cia406Device.AddTo(null!, encoder));
        Assert.Throws<ArgumentNullException>(() => Cia406Device.AddTo(new CanOpenNodeOptions(), null!));
        Assert.Throws<ArgumentNullException>(() => encoder.Attach(null!));
        Assert.Throws<InvalidOperationException>(() => encoder.ValidateWrite(0x6000, 0, new byte[2], false));
        Assert.Empty(encoder.CommandEntries);
        Assert.Equal("CiA 406", encoder.Name);
        Assert.Null(encoder.OperationalTransmissionEntries);
        Assert.Throws<ArgumentException>(() => encoder.Attach(Generated(config)));
        var host = new Host();
        encoder.Attach(host);
        Assert.Throws<InvalidOperationException>(() => encoder.Attach(new Host()));
        Assert.True(encoder.ValidateWrite(0x6004, 0, new byte[4], true).Store);
        foreach (ushort index in new ushort[] { 0x6004, 0x6009, 0x6060 })
            Assert.Equal(SdoAbortCode.AttemptWriteReadOnly, encoder.ValidateWrite(index, 0, new byte[4], false).Abort);
        encoder.SetMeasurement(17);
        encoder.OnRpdoReceived(1);
        encoder.OnCommunicationFailureChanged(true);
        encoder.OnCommunicationFailureChanged(false);
        Assert.Equal(17u, host.ObjectDictionary.ReadUnsigned(0x6004, 0));
        encoder.SetSensorDefect(true);
        Assert.Equal(0x5050, host.Error);
        encoder.SetSensorDefect(false);
        Assert.Equal(0, host.Error);
    }

    [Fact]
    public void Description_rejects_missing_required_objects_and_inconsistent_metadata()
    {
        var config = new Cia406Configuration { EncoderType = Cia406EncoderType.AbsoluteLinear, Class = Cia406Class.C3 };
        var incomplete = new Host();
        incomplete.ObjectDictionary.AddU32(0x1000, 0, 0);
        Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(incomplete));

        void Reject(Action<ObjectDictionary> modify)
        {
            var host = Generated(config);
            modify(host.ObjectDictionary);
            Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(host));
        }
        Reject(od => od.AddU16(0x6000, 0, 0, OdAccess.ReadOnly));
        Reject(od => od.AddU8(0x6005, 0, 0, OdAccess.ReadOnly));
        Reject(od => od.AddU8(0x6005, 0, 5, OdAccess.ReadOnly));
        Reject(od => od.AddU8(0x6030, 0, 2, OdAccess.ReadOnly));
        Reject(od => od.AddU8(0x6031, 0, 1, OdAccess.ReadOnly));
        Reject(od => od.AddU8(0x6031, 0, 5, OdAccess.ReadOnly));
        Reject(od => od.AddU16(0x650E, 0, 1, OdAccess.ReadOnly));
        Reject(od => od.AddU32(0x6501, 0, 10, OdAccess.ReadOnly));
        Reject(od => od.AddU32(0x67FF, 0, 0x01080196, OdAccess.ReadOnly));
        Reject(od => od.AddU32(0x6005, 1, 0));
    }

    [Theory]
    [InlineData(Cia406Class.C2)]
    [InlineData(Cia406Class.C3)]
    public void Rotary_descriptions_validate_the_turn_count_in_the_declared_width(Cia406Class deviceClass)
    {
        var config = new Cia406Configuration
        {
            Class = deviceClass,
            EncoderType = Cia406EncoderType.MultiTurnAbsolute,
            Revolutions = 8,
        };
        var host = Generated(config);
        var encoder = Cia406Device.FromDescription(config);
        encoder.Attach(host);
        encoder.SetMeasurement(8193);
        Assert.Equal(8193u, host.ObjectDictionary.ReadUnsigned(0x6004, 0));
        host.ObjectDictionary.AddU32(0x6502, 0, 4, OdAccess.ReadOnly);
        Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(host));
    }

    [Fact]
    public void Short_motion_records_default_to_unit_factors_and_area_limits_apply_per_channel()
    {
        var config = new Cia406Configuration { Class = Cia406Class.C3, EncoderType = Cia406EncoderType.AbsoluteLinear };
        var host = Generated(config);
        var od = host.ObjectDictionary;
        od.AddU8(0x6031, 0, 2, OdAccess.ReadOnly);
        od.AddU8(0x6041, 0, 3, OdAccess.ReadOnly);
        od.AddU16(0x6041, 3, 2);
        od.AddI32(0x6401, 1, -2, OdAccess.ReadOnly);
        od.AddI32(0x6402, 1, 2, OdAccess.ReadOnly);
        var encoder = Cia406Device.FromDescription(config);
        encoder.Attach(host);
        encoder.SetMeasurement(3);
        Assert.Equal(30, od.ReadSigned(0x6030, 1));
        Assert.Equal(600, od.ReadSigned(0x6040, 1));
        Assert.Equal(2u, od.ReadUnsigned(0x6400, 1));
        encoder.SetMeasurement(-3);
        Assert.Equal(4u, od.ReadUnsigned(0x6400, 1));
        encoder.SetMeasurement(0);
        Assert.Equal(0u, od.ReadUnsigned(0x6400, 1));
    }
}
