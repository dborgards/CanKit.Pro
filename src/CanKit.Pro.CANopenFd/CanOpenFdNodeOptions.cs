using System;

namespace CanKit.Pro.CANopenFd;

/// <summary>Settings of a <see cref="CanOpenFdNode"/>.</summary>
public sealed class CanOpenFdNodeOptions
{
    /// <summary>
    /// The network-ID of the device, 00h to 7Fh (CiA 1301 §5.4.3.2.3.3). 00h, the default, is a
    /// device that does not know its network-ID.
    /// </summary>
    public byte NetworkId { get; init; }

    /// <summary>
    /// Whether the device sends its frames with bit rate switching. CiA 1301 §7.2 allows both, and
    /// a device takes frames of either kind whatever this says. Defaults to <see langword="false"/>.
    /// </summary>
    public bool BitRateSwitch { get; init; }

    /// <summary>
    /// How long the device waits before it requests the boot-up message again when its
    /// transmission was not confirmed. It stays in NMT state initialization until the message has
    /// been transmitted (§5.4.3.2.3.3); the specification leaves the pause to the implementation.
    /// A transmission the bus did not confirm in time may still reach the bus later, so more than
    /// one boot-up message can follow each other. Defaults to 1 second.
    /// </summary>
    public TimeSpan BootUpRetryInterval { get; init; } = TimeSpan.FromSeconds(1);

    internal void Validate()
    {
        if (NetworkId > 0x7F)
            throw new ArgumentOutOfRangeException(nameof(NetworkId), NetworkId, "A network-ID is 00h to 7Fh.");
        if (BootUpRetryInterval <= TimeSpan.Zero || BootUpRetryInterval > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(BootUpRetryInterval), BootUpRetryInterval,
                "Must be positive and no longer than 2147483647 milliseconds.");
    }
}
