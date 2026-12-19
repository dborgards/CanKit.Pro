using System;
using System.IO;
using System.Linq;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Safety;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Passive interpretation of the 406-C default SRDOs. Pairing, timing, inversion
/// and capture diagnostics remain with the CANopen Safety monitor.</summary>
public static class Cia406Safety
{
    /// <summary>Default mapping for one normal or high-resolution sensor, or a sensor of type 0Ah.</summary>
    public static SrdoMapping PositionMapping(int logicalDevice = 0, bool highResolution = false, byte? sensor = null)
    {
        if (sensor is 0 or 255) throw new ArgumentOutOfRangeException(nameof(sensor));
        if (sensor.HasValue && highResolution) throw new ArgumentException("Multi-sensor positions are 32-bit.");
        return sensor.HasValue ? Map(logicalDevice, 0x6128, 1, sensor.Value, 32)
            : highResolution ? Map(logicalDevice, 0x6122, 8) : Map(logicalDevice, 0x6120, 4);
    }

    /// <summary>Default speed mapping, optionally for a specific sensor of type 0Ah.</summary>
    public static SrdoMapping SpeedMapping(int logicalDevice = 0, byte? sensor = null)
    {
        if (sensor is 0 or 255) throw new ArgumentOutOfRangeException(nameof(sensor));
        return sensor.HasValue ? Map(logicalDevice, 0x6126, 1, sensor.Value, 16) : Map(logicalDevice, 0x6124, 2);
    }

    private static SrdoMapping Map(int logicalDevice, ushort local, int count, byte sub = 1, byte bits = 8)
    {
        ushort index = CanOpenLogicalDeviceAddressing.Index(logicalDevice, local);
        var mapping = new SrdoMapping();
        for (int i = 0; i < count; i++, sub++)
            mapping.Add(new PdoMappingEntry(index, sub, bits), new PdoMappingEntry((ushort)(index + 1), sub, bits));
        return mapping;
    }

    /// <summary>Returns a value only for a valid observation of the exact selected mapping.
    /// This describes a captured pair, without asserting currency or device safety.</summary>
    public static long? Decode(ForeignSrdoObservation observation, ForeignSrdoConfiguration expected, bool linear = false)
    {
        if (observation is null) throw new ArgumentNullException(nameof(observation));
        if (expected is null) throw new ArgumentNullException(nameof(expected));
        var configuration = observation.Configuration;
        if (observation.Status != ForeignSrdoStatus.Valid || configuration == null) return null;
        if (configuration.PeerNodeId != expected.PeerNodeId || configuration.Number != expected.Number) return null;
        // A single snapshot can supply several SRDOs and different observer deadlines.
        if (configuration.ConfigurationId != expected.ConfigurationId ||
            configuration.ValidationTime != expected.ValidationTime ||
            configuration.SafeguardCycleTime != expected.SafeguardCycleTime) return null;
        if (observation.Signals.Count != configuration.Mapping.Count || configuration.Mapping.Count == 0) return null;
        var first = configuration.Mapping[0];
        if (first.Index is < 0x6000 or > 0x9FFF || first.Subindex is 0 or 255) return null;
        int device = (first.Index - 0x6000) / 0x800;
        int local = first.Index - device * 0x800;
        var canonical = local switch
        {
            0x6120 => PositionMapping(device),
            0x6122 => PositionMapping(device, highResolution: true),
            0x6124 => SpeedMapping(device),
            0x6126 => SpeedMapping(device, first.Subindex),
            0x6128 => PositionMapping(device, sensor: first.Subindex),
            _ => null,
        };
        if (canonical == null || !configuration.Mapping.SequenceEqual(canonical.Entries)
            || !configuration.InvertedMapping.SequenceEqual(canonical.InvertedEntries)) return null;
        for (int i = 0; i < observation.Signals.Count; i++)
        {
            var signal = observation.Signals[i];
            var mapping = canonical.Entries[i];
            if (signal.Index != mapping.Index || signal.Subindex != mapping.Subindex || signal.Value.Count != mapping.ByteLength)
                return null;
        }
        var bytes = observation.Signals.SelectMany(s => s.Value).ToArray();
        try
        {
            return local switch
            {
                0x6120 => Cia406Objects.Get(0x6004, linear: linear).Decode(bytes),
                0x6122 => Cia406Objects.Get(0x6008, linear: linear).Decode(bytes),
                0x6124 or 0x6126 => CanOpenValueCodec.Decode(OdDataType.Integer16, bytes),
                _ => CanOpenValueCodec.Decode(OdDataType.Integer32, bytes),
            };
        }
        catch (InvalidDataException) { return null; }
    }
}
