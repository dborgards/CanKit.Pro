using System;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Safety;

namespace CanKit.Pro.CANopen.Cia410;

public sealed partial class Cia410Device
{
    /// <summary>Application CRC, acknowledgement and sensor validity. Communication validity
    /// is checked independently by the CANopen SRDO engine.</summary>
    public bool IsSafetyValid => _configuration.Safety && _measurementValid && !SafetyCalibrationRequired() && Read(0x63FE) == 0xA5 && Read(0x63FF, 1) == ApplicationSignature();

    /// <summary>Installs the 410-C default SRDO after opening the node. The caller must then
    /// configure and acknowledge application parameters and commit the communication signature.
    /// Explicit COB-IDs are required for node IDs above 64 and further logical devices.</summary>
    public void ConfigureSafety(ICanOpenNode node, uint? cobId1 = null, uint? cobId2 = null)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        if (!_configuration.Safety) throw new InvalidOperationException("Safety is disabled.");
        if (!ReferenceEquals(node.ObjectDictionary, Host.ObjectDictionary)) throw new ArgumentException("This device belongs to another node.", nameof(node));
        node.Safety().ConfigureSrdoProducer(_configuration.LogicalDevice + 1,
            Cia410Safety.DefaultMapping(_configuration.Class, _configuration.LogicalDevice), TimeSpan.FromMilliseconds(25), cobId1, cobId2);
    }

    private void InvalidateSafetyCalibration()
    {
        Array.Clear(_safetyOffset, 0, _safetyOffset.Length);
        for (int axis = 0; axis < _safetyCalibrationRequired.Length; axis++) _safetyCalibrationRequired[axis] = true;
    }

    private bool SafetyCalibrationRequired()
    {
        byte first = _configuration.Is32Bit ? (byte)7 : (byte)5;
        for (int axis = 0; axis < (_configuration.HasLateral ? 2 : 1); axis++)
            if (_safetyCalibrationRequired[axis] && (Read(0x6200, (byte)(first + axis)) & 2) != 0) return true;
        return false;
    }

    private bool ActiveSafetySubindex(byte sub)
    {
        int first = _configuration.Is32Bit ? 3 : 1;
        return sub == first || sub == first + 4 || (_configuration.HasLateral && (sub == first + 1 || sub == first + 5));
    }
    private ushort ApplicationSignature()
    {
        byte first = _configuration.Is32Bit ? (byte)3 : (byte)1;
        return Cia410Safety.ComputeSignature(_configuration.Class, (int)Read(0x6200, first),
            _configuration.HasLateral ? (int)Read(0x6200, (byte)(first + 1)) : 0,
            (byte)Read(0x6200, (byte)(first + 4)), _configuration.HasLateral ? (byte)Read(0x6200, (byte)(first + 5)) : (byte)0);
    }
    private bool RefreshSafety(int axis)
    {
        byte first = (byte)((_configuration.Is32Bit ? 3 : 1) + axis);
        long op = Read(0x6200, (byte)(first + 4));
        long value = OrientedPhysical(axis, op) + ((op & 2) != 0 ? _safetyOffset[axis] : 0);
        var type = _configuration.Is32Bit ? OdDataType.Integer32 : OdDataType.Integer16;
        if (!CanOpenValueCodec.IsInRange(type, value)) return false;
        var bytes = Cia410Codec.Encode(type, value);
        ushort index = (ushort)((_configuration.Is32Bit ? 0x6310 : 0x6210) + axis * 0x10);
        for (byte b = 0; b < bytes.Length; b++)
        {
            Write(index, unchecked((sbyte)bytes[b]), (byte)(b + 1));
            Write((ushort)(index + 1), unchecked((sbyte)~bytes[b]), (byte)(b + 1));
        }
        return true;
    }
}
