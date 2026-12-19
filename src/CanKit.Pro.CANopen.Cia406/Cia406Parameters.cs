using System;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Typed parameters common to CANopen SDO and CiA 510 CAM services.</summary>
public abstract class Cia406Parameters
{
    private protected Cia406Parameters(Cia406EncoderType type)
    {
        if (type is < Cia406EncoderType.SingleTurnAbsolute or > Cia406EncoderType.MultiTurnHighResolution)
            throw new ArgumentOutOfRangeException(nameof(type), "Reserved encoder type.");
        EncoderType = type;
    }

    /// <summary>Determines channel addressing and position signedness.</summary>
    public Cia406EncoderType EncoderType { get; }
    /// <summary>Whether the position is signed.</summary>
    public bool IsLinear => Cia406Configuration.IsLinearType(EncoderType);
    private protected abstract Task<byte[]> UploadAsync(Cia406ObjectDefinition entry, CancellationToken token);
    private protected abstract Task DownloadAsync(Cia406ObjectDefinition entry, byte[] bytes, CancellationToken token);

    /// <summary>Reads an unshifted profile entry and checks the response width.
    /// For the UNSIGNED64 span at 600Ah, interpret the returned bits as <c>unchecked((ulong)result)</c>.</summary>
    public async Task<long> ReadAsync(ushort index, byte subindex = 0, CancellationToken cancellationToken = default)
    {
        var entry = Cia406Objects.Get(index, subindex, IsLinear);
        return entry.Decode(await UploadAsync(entry, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Writes an ordinary writable profile parameter in object units.
    /// Pass the UNSIGNED64 span at 600Ah as <c>unchecked((long)span)</c> to preserve all bits.</summary>
    public Task WriteAsync(ushort index, long value, byte subindex = 0, CancellationToken cancellationToken = default)
    {
        var entry = Cia406Objects.Get(index, subindex, IsLinear);
        return DownloadAsync(entry, entry.ForDownload(value), cancellationToken);
    }

    /// <summary>Reads a position in measuring units. Sensor numbers start at one.</summary>
    public Task<long> ReadPositionAsync(byte channel = 1, bool highResolution = false, CancellationToken cancellationToken = default)
    {
        CheckChannel(channel, highResolution);
        if (EncoderType == Cia406EncoderType.MultiSensor) return ReadAsync(0x6020, channel, cancellationToken);
        return ReadAsync(highResolution ? (ushort)0x6008 : (ushort)0x6004, 0, cancellationToken);
    }

    /// <summary>Sets the current mechanical position to the given value.</summary>
    public Task PresetAsync(long value, byte channel = 1, bool highResolution = false, CancellationToken cancellationToken = default)
    {
        CheckChannel(channel, highResolution);
        if (EncoderType == Cia406EncoderType.MultiSensor) return WriteAsync(0x6010, value, channel, cancellationToken);
        return WriteAsync(highResolution ? (ushort)0x6009 : (ushort)0x6003, value, 0, cancellationToken);
    }

    /// <summary>Updates the operating parameters in one write.</summary>
    public Task SetOperatingParametersAsync(Cia406OperatingParameters parameters, CancellationToken cancellationToken = default)
        => WriteAsync(0x6000, (ushort)parameters, 0, cancellationToken);

    private void CheckChannel(byte channel, bool highResolution)
    {
        if (channel is 0 or 255 || (channel != 1 && EncoderType != Cia406EncoderType.MultiSensor))
            throw new ArgumentOutOfRangeException(nameof(channel));
        if (highResolution && EncoderType == Cia406EncoderType.MultiSensor)
            throw new ArgumentException("Multi-sensor positions are 32-bit.", nameof(highResolution));
    }
}
