using System;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>Descriptor for standard profile 402 (0192h) in a <see cref="CanOpenProfileCatalog"/>.</summary>
public sealed class Cia402Profile : ICanOpenProfile
{
    internal const ushort Number = 402;

    /// <summary>Creates a descriptor with a bounded status poll per command. By default the
    /// peer reads up to 50 times at 20 ms intervals on the node clock.</summary>
    public Cia402Profile(int statusReads = 50, TimeSpan? statusPause = null)
    {
        if (statusReads < 1) throw new ArgumentOutOfRangeException(nameof(statusReads));
        StatusReads = statusReads;
        StatusPause = statusPause ?? TimeSpan.FromMilliseconds(20);
        if (StatusPause < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(statusPause));
    }

    internal int StatusReads { get; }
    internal TimeSpan StatusPause { get; }

    /// <inheritdoc />
    public ushort ProfileNumber => Number;

    /// <inheritdoc />
    public string Name => "CiA 402";

    /// <summary>Creates a peer without bus traffic. Profile knowledge grants no SDO access.</summary>
    public Cia402Peer CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        CanOpenCobId.ValidateNodeId(peerNodeId);
        if (logicalDevice is null) throw new ArgumentNullException(nameof(logicalDevice));
        if (logicalDevice.DeviceType.ProfileNumber != Number)
            throw new ArgumentException("The logical device does not advertise CiA 402.", nameof(logicalDevice));
        return new Cia402Peer(this, node, peerNodeId, logicalDevice);
    }

    ICanOpenProfilePeer ICanOpenProfile.CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
        => CreatePeer(node, peerNodeId, logicalDevice);
}
