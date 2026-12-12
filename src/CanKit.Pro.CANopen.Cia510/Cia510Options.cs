using System;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>Bounds and negotiation settings for CiA 510 SDO transfers.</summary>
public sealed class Cia510Options
{
    /// <summary>Maximum idle time for a response or an unfinished server transfer. Default: one second.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Maximum assembled value length. Default: one MiB; final block padding does not count.</summary>
    public int MaxTransferBytes { get; init; } = 1024 * 1024;
    /// <summary>Auto downloads use block transfer at this length. Default: 128 bytes.</summary>
    public int BlockThresholdBytes { get; init; } = 128;
    /// <summary>Number of segments accepted per sub-block, 1..127. Default: 127.</summary>
    public byte BlockSize { get; init; } = 127;
    /// <summary>Advertises CRC-16/XMODEM support. CRC is used only when both peers support it.</summary>
    public bool BlockCrcSupported { get; init; } = true;
    /// <summary>Block uploads may switch to classic SDO for values up to this length; zero disables switching.</summary>
    public byte BlockUploadSwitchThreshold { get; init; }
    /// <summary>Maximum partial acknowledgements per sub-block before aborting. Default: three.</summary>
    public int MaxBlockRetries { get; init; } = 3;
    /// <summary>Maximum simultaneous unfinished server transfers from distinct source addresses. Default: 16.</summary>
    public int MaxConcurrentTransfers { get; init; } = 16;

    internal void Validate()
    {
        ValidateTimeout(Timeout);
        if (MaxTransferBytes < 1 || MaxTransferBytes > int.MaxValue - 7) throw new ArgumentOutOfRangeException(nameof(MaxTransferBytes));
        if (BlockThresholdBytes < 1) throw new ArgumentOutOfRangeException(nameof(BlockThresholdBytes));
        if (BlockSize is < 1 or > 127) throw new ArgumentOutOfRangeException(nameof(BlockSize));
        if (MaxBlockRetries < 0) throw new ArgumentOutOfRangeException(nameof(MaxBlockRetries));
        if (MaxConcurrentTransfers is < 1 or > 254) throw new ArgumentOutOfRangeException(nameof(MaxConcurrentTransfers));
    }
    internal static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(timeout));
    }
}
