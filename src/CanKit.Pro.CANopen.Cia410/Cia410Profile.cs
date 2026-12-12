using System;
using CanKit.Pro.CANopen.Application;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>Profile descriptor for registration in CanOpenProfileCatalog.</summary>
public sealed class Cia410Profile : ICanOpenProfile
{
    /// <summary>CiA profile number 410.</summary>
    public ushort ProfileNumber => 410;
    /// <summary>Display name of the profile.</summary>
    public string Name => "CiA 410";
    /// <summary>Creates a tool view for a peer advertising profile 410.</summary>
    public Cia410Peer CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        if (logicalDevice is null) throw new ArgumentNullException(nameof(logicalDevice));
        CanOpenCobId.ValidateNodeId(peerNodeId);
        if (logicalDevice.DeviceType.ProfileNumber != 410) throw new ArgumentException("The peer is not CiA 410.", nameof(logicalDevice));
        return new Cia410Peer(this, node, peerNodeId, logicalDevice);
    }
    ICanOpenProfilePeer ICanOpenProfile.CreatePeer(ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
        => CreatePeer(node, peerNodeId, logicalDevice);
}
