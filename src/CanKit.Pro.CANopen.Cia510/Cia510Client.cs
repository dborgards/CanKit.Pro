using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>CiA 510 expedited SDO client and CEM observer. Serializes confirmed exchanges,
/// checks source/destination/multiplexer, and aborts timed-out or malformed transfers.
/// Use one client per J1939 node so independent clients do not share the same SDO channel.</summary>
public sealed class Cia510Client : IDisposable
{
    private readonly IJ1939Node _node;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _exchange = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Pending? _pending;
    private int _disposed;
    /// <summary>Creates a client; the default response timeout is one second.</summary>
    public Cia510Client(IJ1939Node node, TimeSpan? timeout = null)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _timeout = timeout ?? TimeSpan.FromSeconds(1);
        if (_timeout <= TimeSpan.Zero || _timeout.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(timeout));
        _node.MessageReceived += OnMessage;
    }
    /// <summary>CEM events from claimed source addresses. ProducerNodeId is the J1939 SA.</summary>
    public event EventHandler<EmcyMessage>? EmergencyReceived;
    /// <summary>Uploads an expedited dictionary entry from a specific ECU.</summary>
    public Task<byte[]> UploadAsync(byte serverAddress, ushort index, byte subindex = 0, CancellationToken cancellationToken = default)
        => ExchangeAsync(serverAddress, index, subindex, SdoFrames.BuildUploadInit(index, subindex), true, 0, cancellationToken);
    /// <summary>Uploads a known-width entry. An unspecified wire size uses expectedSize;
    /// an explicitly indicated, different size is refused with a local SDO abort.</summary>
    public Task<byte[]> UploadAsync(byte serverAddress, ushort index, byte subindex, int expectedSize, CancellationToken cancellationToken = default)
    {
        if (expectedSize is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(expectedSize));
        return ExchangeAsync(serverAddress, index, subindex, SdoFrames.BuildUploadInit(index, subindex), true, expectedSize, cancellationToken);
    }
    /// <summary>Downloads one through four bytes to a specific ECU.</summary>
    public async Task DownloadAsync(byte serverAddress, ushort index, byte subindex, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        if (value.Length is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(value), "Expedited downloads contain one through four bytes.");
        await ExchangeAsync(serverAddress, index, subindex, SdoFrames.BuildDownloadInit(index, subindex, value.Span), false, 0, cancellationToken).ConfigureAwait(false);
    }
    private async Task<byte[]> ExchangeAsync(byte peer, ushort index, byte subindex, byte[] request, bool upload, int expectedSize, CancellationToken cancellationToken)
    {
        CheckDisposed(); Cia510Protocol.ValidateAddress(peer);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        bool entered = false;
        Pending? pending = null;
        try
        {
            await _exchange.WaitAsync(lifetime.Token).ConfigureAwait(false); entered = true;
            CheckDisposed();
            if (_node.Address is not { } address || address >= 254) throw new J1939NoAddressException();
            pending = new Pending(peer, address, index, subindex, upload, expectedSize);
            lock (_gate) _pending = pending;
            using var timeout = new CancellationTokenSource(_timeout);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timeout.Token);
            using var registration = deadline.Token.Register(() => pending.Completion.TrySetCanceled());
            try
            {
                await _node.SendAsync(Cia510Protocol.ClientMessage(peer, request), deadline.Token).ConfigureAwait(false);
                return await pending.Completion.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                await AbortAsync(pending, SdoAbortCode.SdoProtocolTimedOut).ConfigureAwait(false);
                throw new SdoAbortException(index, subindex, SdoAbortCode.SdoProtocolTimedOut, SdoAbortOrigin.Local);
            }
            catch (OperationCanceledException)
            {
                if (!_stop.IsCancellationRequested) await AbortAsync(pending, SdoAbortCode.General).ConfigureAwait(false);
                throw;
            }
            catch (SdoAbortException ex) when (ex.Origin == SdoAbortOrigin.Local)
            {
                await AbortAsync(pending, (SdoAbortCode)ex.AbortCode).ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        { throw new ObjectDisposedException(nameof(Cia510Client)); }
        finally
        {
            if (pending != null) lock (_gate) { if (ReferenceEquals(_pending, pending)) _pending = null; }
            if (entered) _exchange.Release();
        }
    }
    private async Task AbortAsync(Pending pending, SdoAbortCode code)
    {
        if (_node.Address != pending.Local) return;
        using var timeout = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _stop.Token);
        try
        {
            await _node.SendAsync(Cia510Protocol.ClientMessage(pending.Peer, SdoFrames.BuildAbort(pending.Index, pending.Subindex, (uint)code)), linked.Token).ConfigureAwait(false);
        }
        catch (Exception) { return; /* Preserve the original transfer failure if its abort cannot reach the peer. */ }
    }
    private void OnMessage(object? sender, J1939Message message)
    {
        if (Volatile.Read(ref _disposed) != 0 || message.Payload.Length != 8 || message.SourceAddress >= 254) return;
        if (message.Pgn == Cia510Protocol.Cem)
        { EmergencyReceived?.Invoke(this, Cia510Protocol.DecodeEmergency(message)); return; }
        if (message.Pgn != Cia510Protocol.Cam21) return;
        lock (_gate)
        {
            var p = _pending;
            if (p is null || message.SourceAddress != p.Peer || message.DestinationAddress != p.Local || _node.Address != p.Local) return;
            var frame = message.Payload.Span;
            var (index, subindex) = SdoFrames.ReadIndex(frame);
            if (index != p.Index || subindex != p.Subindex) return;
            if (frame[0] == 0x80)
                p.Completion.TrySetException(new SdoAbortException(index, subindex, SdoFrames.ReadAbortCode(frame), "Peer aborted the CiA 510 transfer."));
            else if (p.Upload && frame[0] is 0x42 or 0x43 or 0x47 or 0x4B or 0x4F)
            {
                var value = SdoFrames.ReadExpeditedPayload(frame);
                if (frame[0] == 0x42 && p.ExpectedSize != 0) value = value.AsSpan(0, p.ExpectedSize).ToArray();
                if (p.ExpectedSize != 0 && value.Length != p.ExpectedSize)
                    p.Completion.TrySetException(new SdoAbortException(index, subindex,
                        value.Length > p.ExpectedSize ? SdoAbortCode.LengthTooHigh : SdoAbortCode.LengthTooLow, SdoAbortOrigin.Local));
                else p.Completion.TrySetResult(value);
            }
            else if (!p.Upload && frame[0] == 0x60) p.Completion.TrySetResult(Array.Empty<byte>());
            else p.Completion.TrySetException(new SdoAbortException(index, subindex, SdoAbortCode.CommandSpecifierInvalid, SdoAbortOrigin.Local));
        }
    }
    private void CheckDisposed() { if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(Cia510Client)); }
    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _node.MessageReceived -= OnMessage;
        _stop.Cancel();
    }
    private sealed class Pending
    {
        internal Pending(byte peer, byte local, ushort index, byte subindex, bool upload, int expectedSize)
        { Peer = peer; Local = local; Index = index; Subindex = subindex; Upload = upload; ExpectedSize = expectedSize; }
        internal byte Peer { get; }
        internal byte Local { get; }
        internal ushort Index { get; }
        internal byte Subindex { get; }
        internal bool Upload { get; }
        internal int ExpectedSize { get; }
        internal TaskCompletionSource<byte[]> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
