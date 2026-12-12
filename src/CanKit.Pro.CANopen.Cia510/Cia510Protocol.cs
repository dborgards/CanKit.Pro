using System;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>CiA 510 v1.1.1 tables 1–3: eight-byte CANopen services in J1939 PGs.</summary>
public static class Cia510Protocol
{
    /// <summary>Destination-specific SDO client requests, priority 7.</summary>
    public const uint Cam11 = 0x0500;
    /// <summary>Destination-specific SDO server responses, priority 7.</summary>
    public const uint Cam21 = 0x0600;
    /// <summary>Global EMCY notifications, priority 1.</summary>
    public const uint Cem = 0xFC68;
    /// <summary>Wraps a classic eight-byte SDO request for a J1939 server address.</summary>
    public static J1939Message ClientMessage(byte destination, ReadOnlyMemory<byte> payload) => Cam(Cam11, destination, payload);
    /// <summary>Wraps a classic eight-byte SDO response for a J1939 client address.</summary>
    public static J1939Message ServerMessage(byte destination, ReadOnlyMemory<byte> payload) => Cam(Cam21, destination, payload);
    /// <summary>Encodes an EMCY using the existing CANopen codec; the J1939 node supplies its SA.</summary>
    public static J1939Message EmergencyMessage(EmcyMessage emergency)
        => new(Cem, (emergency ?? throw new ArgumentNullException(nameof(emergency))).Encode(), priority: 1);
    /// <summary>Decodes a CEM. ProducerNodeId denotes the J1939 source address here.</summary>
    public static EmcyMessage DecodeEmergency(J1939Message message)
    {
        if (message.Pgn != Cem || message.Payload.Length != 8 || message.SourceAddress >= 254)
            throw new ArgumentException("Expected an eight-byte CEM from a claimed source address.", nameof(message));
        return EmcyMessage.Decode(message.SourceAddress, message.Payload.Span);
    }
    private static J1939Message Cam(uint pgn, byte destination, ReadOnlyMemory<byte> payload)
    {
        ValidateAddress(destination);
        if (payload.Length != 8) throw new ArgumentException("CAM payloads contain exactly eight bytes.", nameof(payload));
        return new J1939Message(pgn, payload.ToArray(), priority: 7, destinationAddress: destination);
    }
    internal static void ValidateAddress(byte address)
    {
        if (address >= 254) throw new ArgumentOutOfRangeException(nameof(address), "A CAM destination must be a specific address from 0 to 253.");
    }
}
