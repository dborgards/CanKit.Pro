using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen;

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

    /// <summary>
    /// The power-on value of the producer heartbeat time (CiA 1301 §9.6.20, 1017h), in whole
    /// milliseconds up to 65535. Zero, the default: the device sends no heartbeat.
    /// </summary>
    /// <remarks>
    /// The device has this time when it is switched on and again after every reset of the
    /// communication or of the node (§5.4.3.2.3.3), whatever
    /// <see cref="ICanOpenFdNode.StartHeartbeatProducer"/> set meanwhile.
    /// </remarks>
    public TimeSpan ProducerHeartbeatTime { get; init; }

    /// <summary>
    /// The power-on values of the consumer heartbeat times (CiA 1301 §9.6.19, 1016h): for each
    /// node-ID of a heartbeat producer the time within which its next heartbeat is expected, in
    /// whole milliseconds from 1 to 65535. Empty by default: the device watches nobody.
    /// </summary>
    /// <remarks>
    /// The device watches these producers when it is switched on and again after every reset of
    /// the communication or of the node, whatever <see cref="ICanOpenFdNode.AddHeartbeatConsumer"/>
    /// and <see cref="ICanOpenFdNode.RemoveHeartbeatConsumer"/> changed meanwhile. The values are
    /// taken when the device is opened.
    /// </remarks>
    public IReadOnlyDictionary<byte, TimeSpan> HeartbeatConsumers { get; init; } = new Dictionary<byte, TimeSpan>();

    /// <summary>
    /// How long the device waits as USDO client for the response to a request, counted from when
    /// the request was on the bus (CiA 1301 §8.5.2.1.5), unless the call says otherwise. A
    /// response that comes later is ignored. Defaults to 1 second.
    /// </summary>
    public TimeSpan UsdoResponseTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the device waits as USDO server for the next part of a segmented transfer before
    /// it aborts the transfer with 12h. CiA 1301 asks a server for such a time-out for the bulk
    /// transfer (§8.5.3.3.8) and leaves it open for the segmented one; without it a client that
    /// has gone would keep its data element from every other client. It should be longer than
    /// the response time-out of the clients. Defaults to 5 seconds.
    /// </summary>
    public TimeSpan UsdoServerTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many segmented transfers the device serves at once as USDO server. A request for one
    /// more is aborted with 70h (CiA 1301 §8.5.3.1). Defaults to 16.
    /// </summary>
    public int MaxUsdoServerTransfers { get; init; } = 16;

    /// <summary>
    /// The most bytes a segmented transfer may bring to the device: a download to its object
    /// dictionary, or an upload it requested as USDO client. A transfer that announces more, or
    /// brings more, is aborted with 16h. Defaults to 1 MiB.
    /// </summary>
    public int MaxUsdoTransferBytes { get; init; } = 1024 * 1024;

    internal static void ValidateResponseTimeout(TimeSpan value, string parameter)
    {
        if (value <= TimeSpan.Zero || value > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(parameter, value, "Must be positive and no longer than 2147483647 milliseconds.");
    }

    // A heartbeat time as the object holds it: UNSIGNED16 in multiples of 1 ms.
    internal static TimeSpan HeartbeatTime(TimeSpan value, string parameter, bool allowZero)
    {
        double milliseconds = Math.Round(value.TotalMilliseconds);
        if (milliseconds < (allowZero ? 0 : 1) || milliseconds > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(parameter, value,
                allowZero ? "A heartbeat time is 0 to 65535 milliseconds." : "A heartbeat time is 1 to 65535 milliseconds.");
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    internal void Validate()
    {
        _ = HeartbeatTime(ProducerHeartbeatTime, nameof(ProducerHeartbeatTime), allowZero: true);
        if (HeartbeatConsumers is null) throw new ArgumentNullException(nameof(HeartbeatConsumers));
        foreach (var consumer in HeartbeatConsumers)
        {
            if (consumer.Key is < CanOpenCobId.MinNodeId or > CanOpenCobId.MaxNodeId)
                throw new ArgumentOutOfRangeException(nameof(HeartbeatConsumers), consumer.Key, "A node-ID is 01h to 7Fh.");
            _ = HeartbeatTime(consumer.Value, nameof(HeartbeatConsumers), allowZero: false);
        }
        ValidateResponseTimeout(UsdoResponseTimeout, nameof(UsdoResponseTimeout));
        ValidateResponseTimeout(UsdoServerTimeout, nameof(UsdoServerTimeout));
        if (MaxUsdoServerTransfers < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxUsdoServerTransfers), MaxUsdoServerTransfers, "Must be at least 1.");
        if (MaxUsdoTransferBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxUsdoTransferBytes), MaxUsdoTransferBytes, "Must be at least 1.");
        if (NetworkId > 0x7F)
            throw new ArgumentOutOfRangeException(nameof(NetworkId), NetworkId, "A network-ID is 00h to 7Fh.");
        if (BootUpRetryInterval <= TimeSpan.Zero || BootUpRetryInterval > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(BootUpRetryInterval), BootUpRetryInterval,
                "Must be positive and no longer than 2147483647 milliseconds.");
    }
}
