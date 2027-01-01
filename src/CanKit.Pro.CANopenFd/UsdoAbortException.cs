using System;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// A USDO transfer this device requested as USDO client was aborted (CiA 1301 §8.5.2.3.4): by the
/// USDO server, or by the client itself because of what the server answered.
/// </summary>
public sealed class UsdoAbortException : Exception
{
    /// <summary>Constructs the exception for one aborted transfer.</summary>
    public UsdoAbortException(byte serverNodeId, ushort index, byte subIndex, UsdoAbortCode code, bool byServer)
        : base($"USDO transfer of {index:X4}h sub-index {subIndex:X2}h with node {serverNodeId:X2}h aborted by the {(byServer ? "server" : "client")}: {(byte)code:X2}h ({code}).")
    {
        ServerNodeId = serverNodeId;
        Index = index;
        SubIndex = subIndex;
        Code = code;
        ByServer = byServer;
    }

    /// <summary>The node-ID of the USDO server the transfer addressed.</summary>
    public byte ServerNodeId { get; }

    /// <summary>The index the transfer accessed.</summary>
    public ushort Index { get; }

    /// <summary>The sub-index the transfer accessed.</summary>
    public byte SubIndex { get; }

    /// <summary>The abort code. A value Table 31 reserves is passed on as it came.</summary>
    public UsdoAbortCode Code { get; }

    /// <summary>
    /// <see langword="true"/> when the server sent the abort; <see langword="false"/> when this
    /// device aborted the transfer and told the server so.
    /// </summary>
    public bool ByServer { get; }
}
