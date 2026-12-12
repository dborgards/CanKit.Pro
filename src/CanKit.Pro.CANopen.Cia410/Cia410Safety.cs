using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Safety;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>CiA 410-B §6.3.31 application CRC and 410-C §6.3 default SRDO mapping.</summary>
public static class Cia410Safety
{
    /// <summary>Computes the class-specific CRC-16/XMODEM over 6200h with highest sub-index 8.</summary>
    public static ushort ComputeSignature(Cia410Class kind, int longitudinalPreset, int lateralPreset, byte longitudinalOperating, byte lateralOperating)
    {
        var c = new Cia410Configuration { Class = kind }; c.Validate();
        var bytes = new List<byte> { 8 };
        byte first = c.Is32Bit ? (byte)3 : (byte)1;
        var type = c.Is32Bit ? OdDataType.Integer32 : OdDataType.Integer16;
        bytes.Add(first); bytes.AddRange(Cia410Codec.Encode(type, longitudinalPreset));
        if (c.HasLateral) { bytes.Add((byte)(first + 1)); bytes.AddRange(Cia410Codec.Encode(type, lateralPreset)); }
        bytes.Add((byte)(first + 4)); bytes.Add(longitudinalOperating);
        if (c.HasLateral) { bytes.Add((byte)(first + 5)); bytes.Add(lateralOperating); }
        return SrdoCrc.Crc16Xmodem(bytes.ToArray());
    }
    /// <summary>Builds the separate normal and inverted byte mappings for one logical device.</summary>
    public static SrdoMapping DefaultMapping(Cia410Class kind, int logicalDevice = 0)
    {
        var c = new Cia410Configuration { Class = kind, LogicalDevice = logicalDevice }; c.Validate();
        var mapping = new SrdoMapping();
        for (var axis = 0; axis < (c.HasLateral ? 2 : 1); axis++)
        {
            ushort index = CanOpenLogicalDeviceAddressing.Index(logicalDevice, (ushort)((c.Is32Bit ? 0x6310 : 0x6210) + axis * 0x10));
            for (byte s = 1; s <= (c.Is32Bit ? 4 : 2); s++)
                mapping.Add(new PdoMappingEntry(index, s, 8), new PdoMappingEntry((ushort)(index + 1), s, 8));
        }
        return mapping;
    }
}
