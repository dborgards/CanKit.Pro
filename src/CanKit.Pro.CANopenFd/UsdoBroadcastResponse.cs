namespace CanKit.Pro.CANopenFd;

/// <summary>
/// What one USDO server answered to a request to all servers (CiA 1301 §8.5.2.1.3): the data of
/// an upload, the confirmation of a download, or an abort.
/// </summary>
public sealed class UsdoBroadcastResponse
{
    internal UsdoBroadcastResponse(byte nodeId, UsdoData? data, UsdoAbortCode? abortCode, bool abortedByServer)
    {
        NodeId = nodeId;
        Data = data;
        AbortCode = abortCode;
        AbortedByServer = abortedByServer;
    }

    /// <summary>The node-ID of the USDO server.</summary>
    public byte NodeId { get; }

    /// <summary>
    /// The data and the data type the server indicated, for an upload it answered.
    /// <see langword="null"/> for a download and for a transfer that was aborted.
    /// </summary>
    public UsdoData? Data { get; }

    /// <summary>The abort code, or <see langword="null"/> when the server carried the request out.</summary>
    public UsdoAbortCode? AbortCode { get; }

    /// <summary>
    /// Who aborted, where <see cref="AbortCode"/> is set: the server, or this device, which could
    /// not take the server's response and told it so.
    /// </summary>
    public bool AbortedByServer { get; }

    /// <summary>Whether the server carried the request out.</summary>
    public bool Succeeded => AbortCode is null;
}
