using System;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Profile descriptor for registration in CanOpenProfileCatalog.</summary>
public sealed class Cia406Profile : ICanOpenProfile
{
    /// <summary>CiA profile number 406.</summary>
    public ushort ProfileNumber => 406;
    /// <summary>Display name of the profile.</summary>
    public string Name => "CiA 406";
    /// <summary>Creates a tool view for a peer advertising profile 406.</summary>
    public Cia406Peer CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        if (logicalDevice is null) throw new ArgumentNullException(nameof(logicalDevice));
        CanOpenCobId.ValidateNodeId(peerNodeId);
        if (logicalDevice.DeviceType.ProfileNumber != 406) throw new ArgumentException("The peer is not CiA 406.", nameof(logicalDevice));
        if (!ValidMapping(logicalDevice.DeviceType.Value >> 24))
            throw new ArgumentException("Reserved encoder mapping bits.", nameof(logicalDevice));
        return new Cia406Peer(this, node, peerNodeId, logicalDevice);
    }
    // CiA 406-C Table 2. A valid peer type can still require services unavailable locally.
    internal static bool ValidMapping(uint mapping) => (mapping & 7) is 0 or 7 && (mapping >> 3) is 0 or 6 or 7;

    ICanOpenProfilePeer ICanOpenProfile.CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
        => CreatePeer(node, peerNodeId, logicalDevice);
}
