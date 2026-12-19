using System;
using System.Collections.Generic;
using System.Linq;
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
        encoder.OnEntriesWritten(Array.Empty<CanOpenWrittenEntry>());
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

    [Fact]
    public void Rotary_C3_adoption_leaves_optional_motion_groups_absent()
    {
        var config = new Cia406Configuration { Class = Cia406Class.C3 };
        var host = Generated(new Cia406Configuration());
        var od = host.ObjectDictionary;
        od.AddU16(0x650E, 0, 3, OdAccess.ReadOnly);
        od.AddU32(0x67FF, 0, 0xFFFF0196, OdAccess.ReadOnly);
        var encoder = Cia406Device.FromDescription(config);
        var options = new CanOpenNodeOptions();
        Assert.Same(options.Lss, Cia406Device.AddTo(options, encoder).Lss);
        encoder.Attach(host);
        encoder.SetMeasurement(39);
        Assert.Equal(config.DeviceType.Value, od.ReadUnsigned(0x67FF, 0));
        Assert.Equal(39u, od.ReadUnsigned(0x6004, 0));
        Assert.False(od.ContainsIndex(0x6030));
        Assert.False(od.ContainsIndex(0x6040));
        Assert.False(od.ContainsIndex(0x6050));
    }

    [Fact]
    public void Wide_linear_entries_keep_twos_complement_inside_unsigned_carriers()
    {
        var config = new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.AbsoluteLinear,
            HighResolutionLinear = true,
        };
        var host = Generated(config);
        var od = host.ObjectDictionary;
        od.AddRaw(0x6008, 0, OdDataType.Unsigned64, new byte[8], OdAccess.ReadOnly);
        od.AddRaw(0x6009, 0, OdDataType.Unsigned64, new byte[8], OdAccess.ReadWrite);
        var encoder = Cia406Device.FromDescription(config);
        encoder.Attach(host);
        encoder.SetMeasurement(-42, highResolution: -4294967297L);
        Assert.Equal(-4294967297L, CanOpenValueCodec.Decode(OdDataType.Integer64, od.ReadRaw(0x6008, 0)));
        Assert.True(encoder.ValidateWrite(0x6009, 0, CanOpenValueCodec.Encode(OdDataType.Integer64, -1), false).Store);
    }

    [Fact]
    public void Composite_devices_allow_a_reserved_type_slot_but_need_their_own_objects()
    {
        var config = new Cia406Configuration { LogicalDevice = 1 };
        var host = new Host();
        host.ObjectDictionary.AddU32(0x6FFF, 0, 0, OdAccess.ReadOnly);
        new Cia406Device(config).Attach(host);
        Assert.Equal(config.DeviceType.Value, host.ObjectDictionary.ReadUnsigned(0x6FFF, 0));
        Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(new Host()));
    }

    [Fact]
    public void Single_turn_scaling_rejects_reserved_values_before_they_can_affect_the_position()
    {
        var encoder = new Cia406Device(new Cia406Configuration());
        var host = new Host();
        encoder.Attach(host);
        OdWriteDecision Validate(ushort index, uint value)
            => encoder.ValidateWrite(index, 0, CanOpenValueCodec.Encode(OdDataType.Unsigned32, value), false);
        Assert.Equal(SdoAbortCode.ValueRangeExceeded, Validate(0x6001, 0).Abort);
        Assert.Equal(SdoAbortCode.ValueRangeExceeded, Validate(0x6001, 0x80000000).Abort);
        Assert.True(Validate(0x6001, int.MaxValue).Store);
        Assert.True(Validate(0x6002, 0x80000000).Store);
        Assert.Equal(SdoAbortCode.ValueRangeExceeded, Validate(0x6002, 0x80000001).Abort);
        Assert.Equal(4096u, host.ObjectDictionary.ReadUnsigned(0x6002, 0));
    }

    [Fact]
    public void A_C1_sensor_array_has_motion_but_no_preset_or_offset_arrays()
    {
        var encoder = new Cia406Device(new Cia406Configuration
        {
            Class = Cia406Class.C1,
            EncoderType = Cia406EncoderType.MultiSensor,
            Channels = 2,
        });
        var host = new Host();
        encoder.Attach(host);
        encoder.SetMeasurement(-2, 2);
        Assert.False(host.ObjectDictionary.ContainsIndex(0x6010));
        Assert.False(host.ObjectDictionary.ContainsIndex(0x650C));
        Assert.Equal(-2, host.ObjectDictionary.ReadSigned(0x6020, 2));
        Assert.Equal(-20, host.ObjectDictionary.ReadSigned(0x6030, 2));
        Assert.Equal(SdoAbortCode.ValueRangeExceeded, encoder.ValidateWrite(0x6031, 1, new byte[] { 1 }, false).Abort);
    }

    [Fact]
    public void Single_sensor_motion_cannot_be_adopted_without_the_raw_position()
    {
        var config = new Cia406Configuration { Class = Cia406Class.C3 };
        var original = Generated(config).ObjectDictionary;
        var incomplete = new Host();
        foreach (var address in original.GetAddresses().Where(item => item.Index != 0x600C))
        {
            Assert.True(original.TryGet(address.Index, address.Subindex, out var entry));
            incomplete.ObjectDictionary.AddRaw(address.Index, address.Subindex, entry.DataType,
                original.ReadRaw(address.Index, address.Subindex), entry.Access, entry.PdoMappable);
        }
        var error = Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(incomplete));
        Assert.Contains("600Ch", error.Message);
    }

    [Theory]
    [InlineData(0x07)]
    [InlineData(0x30)]
    [InlineData(0x38)]
    [InlineData(0x3F)]
    public void FromDescription_adopts_valid_mapping_identities_including_safety_encoders(int mapping)
    {
        var config = new Cia406Configuration();
        var type = new CanOpenDeviceType(config.DeviceType.Value | ((uint)mapping << 24));
        using var rig = new Cia406Rig(config);
        var peer = new Cia406Profile().CreatePeer(rig.Node, 17, new CanOpenLogicalDevice(0, type));
        Assert.Equal(mapping >= 0x30, peer.SupportsSafety);

        var host = Generated(config);
        host.ObjectDictionary.AddU32(0x67FF, 0, type.Value, OdAccess.ReadOnly);
        var encoder = Cia406Device.FromDescription(config);
        encoder.Attach(host);
        encoder.SetMeasurement(21);
        Assert.Equal(type.Value, host.ObjectDictionary.ReadUnsigned(0x67FF, 0));
        Assert.Equal(21u, host.ObjectDictionary.ReadUnsigned(0x6004, 0));
    }

    [Fact]
    public void FromDescription_still_rejects_reserved_mapping_bits()
    {
        var config = new Cia406Configuration();
        var host = Generated(config);
        host.ObjectDictionary.AddU32(0x67FF, 0, config.DeviceType.Value | (1u << 24), OdAccess.ReadOnly);
        Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(host));
    }

    [Fact]
    public void High_resolution_span_write_accepts_unsigned_values_with_the_top_bit_set()
    {
        var encoder = new Cia406Device(new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.MultiTurnHighResolution,
            Resolution = 16,
            Revolutions = 2,
        });
        var host = new Host();
        encoder.Attach(host);
        byte[] span = CanOpenValueCodec.Encode(OdDataType.Unsigned64, unchecked((long)(1UL << 63)));
        Assert.True(encoder.ValidateWrite(0x600A, 0, span, false).Store);
        Assert.Equal(SdoAbortCode.ValueRangeExceeded, encoder.ValidateWrite(0x600A, 0, new byte[8], false).Abort);
    }

    [Fact]
    public void C3_rotary_keeps_the_revolution_count_in_6502h_when_it_fits_in_32_bits()
    {
        var host = Generated(new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.MultiTurnAbsolute,
            Revolutions = 8,
        });
        Assert.Equal(8u, host.ObjectDictionary.ReadUnsigned(0x6502, 0));
        Assert.Equal(8, CanOpenValueCodec.Decode(OdDataType.Unsigned40, host.ObjectDictionary.ReadRaw(0x6510, 0)));
    }

    [Fact]
    public void C3_rotary_clears_6502h_only_when_the_turn_count_exceeds_32_bits()
    {
        var host = Generated(new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.MultiTurnHighResolution,
            Resolution = 1,
            Revolutions = 1L << 32,
        });
        Assert.Equal(0u, host.ObjectDictionary.ReadUnsigned(0x6502, 0));
        Assert.Equal(1L << 32, CanOpenValueCodec.Decode(OdDataType.Unsigned40, host.ObjectDictionary.ReadRaw(0x6510, 0)));
    }

    [Fact]
    public void C3_adoption_reads_the_extended_turn_count_when_6502h_is_zero()
    {
        var config = new Cia406Configuration
        {
            Class = Cia406Class.C3,
            EncoderType = Cia406EncoderType.MultiTurnHighResolution,
            Resolution = 1,
            Revolutions = 1L << 32,
        };
        var host = Generated(config);
        var encoder = Cia406Device.FromDescription(config);
        encoder.Attach(host);
        encoder.SetMeasurement(0, highResolution: (1L << 32) - 1);
        Assert.Equal((1L << 32) - 1, CanOpenValueCodec.Decode(OdDataType.Unsigned64, host.ObjectDictionary.ReadRaw(0x6008, 0)));

        host.ObjectDictionary.AddRaw(0x6510, 0, OdDataType.Unsigned40,
            CanOpenValueCodec.Encode(OdDataType.Unsigned40, 8), OdAccess.ReadOnly);
        Assert.Throws<ArgumentException>(() => Cia406Device.FromDescription(config).Attach(host));
    }
}
