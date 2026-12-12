using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>CiA 510 CAM11/CAM21 expedited SDO server and CEM producer. Optional segmented and
/// block commands receive CommandSpecifierInvalid. Disposing detaches services, not the shared node.</summary>
public sealed class Cia510Server : IDisposable
{
    private readonly IJ1939Node _node;
    private readonly ICia510DataDictionary _dictionary;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;
    /// <summary>Serves the supplied CANopen dictionary, preserving its validation callbacks.</summary>
    public Cia510Server(IJ1939Node node, ObjectDictionary dictionary) : this(node, new Cia510ObjectDictionary(dictionary)) { }
    /// <summary>Serves an application-owned data dictionary.</summary>
    public Cia510Server(IJ1939Node node, ICia510DataDictionary dictionary)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _dictionary = dictionary ?? throw new ArgumentNullException(nameof(dictionary));
        _node.MessageReceived += OnMessage;
    }
    /// <summary>Failures from automatic responses or queued emergency sends; handlers must return promptly.</summary>
    public event EventHandler<Exception>? BackgroundExceptionOccurred;
    /// <summary>Sends one CEM, with transport failures returned to the caller.</summary>
    public async Task SendEmergencyAsync(EmcyMessage emergency, CancellationToken cancellationToken = default)
    {
        CheckDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await _node.SendAsync(Cia510Protocol.EmergencyMessage(emergency), linked.Token).ConfigureAwait(false);
    }
    /// <summary>Queues a CEM from a synchronous application callback; failures raise BackgroundExceptionOccurred.</summary>
    public void PublishEmergency(EmcyMessage emergency)
    {
        CheckDisposed();
        _ = SendBackgroundAsync(Cia510Protocol.EmergencyMessage(emergency));
    }
    private void OnMessage(object? sender, J1939Message message)
    {
        if (Volatile.Read(ref _disposed) != 0 || message.Pgn != Cia510Protocol.Cam11 || message.Payload.Length != 8
            || message.SourceAddress >= 254 || _node.Address is not { } address || message.DestinationAddress != address) return;
        var request = message.Payload.ToArray();
        if (request[0] == 0x80) return; // A transfer abort is not acknowledged.
        var (index, subindex) = SdoFrames.ReadIndex(request);
        byte[] response;
        try
        {
            if (request[0] == 0x40)
            {
                var value = _dictionary.Upload(index, subindex);
                if (value.Length is < 1 or > 4) throw new SdoAbortException(index, subindex, SdoAbortCode.UnsupportedAccess);
                response = SdoFrames.BuildDownloadInit(index, subindex, value);
                response[0] |= 0x40; response[0] &= 0xDF; // Upload response command (scs=2).
            }
            else if (request[0] is 0x22 or 0x23 or 0x27 or 0x2B or 0x2F)
            {
                _dictionary.Download(index, subindex, SdoFrames.ReadExpeditedPayload(request), (request[0] & 1) != 0);
                response = SdoFrames.BuildUploadInit(index, subindex); response[0] = 0x60;
            }
            else throw new SdoAbortException(index, subindex, SdoAbortCode.CommandSpecifierInvalid);
        }
        catch (SdoAbortException ex) { response = SdoFrames.BuildAbort(index, subindex, ex.AbortCode); }
        catch (Exception ex)
        {
            Report(ex);
            response = SdoFrames.BuildAbort(index, subindex, (uint)SdoAbortCode.General);
        }
        _ = SendBackgroundAsync(Cia510Protocol.ServerMessage(message.SourceAddress, response));
    }
    private async Task SendBackgroundAsync(J1939Message message)
    {
        try { await _node.SendAsync(message, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch (Exception ex) { Report(ex); }
    }
    private void Report(Exception exception)
    {
        if (BackgroundExceptionOccurred is not { } handlers) return;
        foreach (EventHandler<Exception> handler in handlers.GetInvocationList())
            try { handler(this, exception); } catch { /* Subscriber failure must not fault an unobserved callback task. */ }
    }
    private void CheckDisposed() { if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(Cia510Server)); }
    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _node.MessageReceived -= OnMessage;
        _stop.Cancel();
    }
}
