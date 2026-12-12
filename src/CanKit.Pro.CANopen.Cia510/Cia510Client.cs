using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>CiA 510 expedited, segmented and block SDO client and CEM observer.
/// Serializes transfers; use one client per J1939 node to own its CAM channel.</summary>
public sealed partial class Cia510Client : IDisposable
{
    private readonly IJ1939Node _node;
    private readonly TimeSpan _timeout;
    private readonly Cia510Options _options;
    private readonly SemaphoreSlim _exchange = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Pending? _pending;
    private int _disposed;

    /// <summary>Creates a client with default transfer bounds and a one-second response timeout.</summary>
    public Cia510Client(IJ1939Node node, TimeSpan? timeout = null) : this(node, timeout, new Cia510Options()) { }
    /// <summary>Creates a client with explicit transfer settings; a non-null timeout overrides options.Timeout.</summary>
    public Cia510Client(IJ1939Node node, TimeSpan? timeout, Cia510Options options)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        options.Validate();
        _timeout = timeout ?? options.Timeout; Cia510Options.ValidateTimeout(_timeout);
        _node.MessageReceived += OnMessage;
        _node.AddressClaimChanged += OnAddressChanged;
    }
    /// <summary>CEM events from claimed source addresses. ProducerNodeId denotes the J1939 SA.</summary>
    public event EventHandler<EmcyMessage>? EmergencyReceived;
    /// <summary>Uploads an entry, accepting either expedited or segmented responses.</summary>
    public Task<byte[]> UploadAsync(byte serverAddress, ushort index, byte subindex = 0, CancellationToken cancellationToken = default)
        => UploadAsync(serverAddress, index, subindex, SdoTransferMode.Auto, cancellationToken);
    /// <summary>Uploads an entry using classic SDO or explicitly negotiated block transfer.</summary>
    public Task<byte[]> UploadAsync(byte serverAddress, ushort index, byte subindex, SdoTransferMode mode, CancellationToken cancellationToken = default)
        => ExchangeAsync(serverAddress, index, subindex, mode, (p, token) => UploadCoreAsync(p, mode, 0, token), cancellationToken);
    /// <summary>Uploads a known-width entry (1..4 bytes). Unspecified expedited size uses expectedSize;
    /// explicitly different sizes, including segmented values, are refused.</summary>
    public Task<byte[]> UploadAsync(byte serverAddress, ushort index, byte subindex, int expectedSize, CancellationToken cancellationToken = default)
    {
        if (expectedSize is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(expectedSize));
        return ExchangeAsync(serverAddress, index, subindex, SdoTransferMode.Auto,
            (p, token) => UploadCoreAsync(p, SdoTransferMode.Auto, expectedSize, token), cancellationToken);
    }
    /// <summary>Downloads a snapshot of the value. Auto selects expedited, segmented or block transfer by length.</summary>
    public Task DownloadAsync(byte serverAddress, ushort index, byte subindex, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
        => DownloadAsync(serverAddress, index, subindex, value, SdoTransferMode.Auto, cancellationToken);
    /// <summary>Downloads a value using automatic selection or explicitly negotiated block transfer.</summary>
    public async Task DownloadAsync(byte serverAddress, ushort index, byte subindex, ReadOnlyMemory<byte> value, SdoTransferMode mode, CancellationToken cancellationToken = default)
    {
        if (value.Length > _options.MaxTransferBytes) throw new SdoAbortException(index, subindex, SdoAbortCode.OutOfMemory, SdoAbortOrigin.Local);
        var snapshot = value.ToArray();
        await ExchangeAsync(serverAddress, index, subindex, mode, (p, token) => DownloadCoreAsync(p, snapshot, mode, token), cancellationToken).ConfigureAwait(false);
    }
    private async Task<byte[]> ExchangeAsync(byte peer, ushort index, byte subindex, SdoTransferMode mode,
        Func<Pending, CancellationToken, Task<byte[]>> transfer, CancellationToken cancellationToken)
    {
        CheckDisposed(); Cia510Protocol.ValidateAddress(peer);
        if (mode is not SdoTransferMode.Auto and not SdoTransferMode.Block) throw new ArgumentOutOfRangeException(nameof(mode));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        bool entered = false;
        Pending? pending = null;
        try
        {
            await _exchange.WaitAsync(lifetime.Token).ConfigureAwait(false); entered = true;
            CheckDisposed();
            if (_node.Address is not { } address || address >= 254) throw new J1939NoAddressException();
            pending = new Pending(peer, address, index, subindex, _options);
            lock (_gate) _pending = pending;
            try { return await transfer(pending, lifetime.Token).ConfigureAwait(false); }
            catch (SdoAbortException ex) when (ex.Origin == SdoAbortOrigin.Local)
            { await AbortAsync(pending, (SdoAbortCode)ex.AbortCode).ConfigureAwait(false); throw; }
            catch (OperationCanceledException)
            {
                if (!_stop.IsCancellationRequested) await AbortAsync(pending, SdoAbortCode.General).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not SdoAbortException)
            { await AbortAsync(pending, SdoAbortCode.General).ConfigureAwait(false); throw; }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        { throw new ObjectDisposedException(nameof(Cia510Client)); }
        finally
        {
            if (pending != null) lock (_gate) { if (ReferenceEquals(_pending, pending)) _pending = null; }
            if (entered) _exchange.Release();
        }
    }
    private async Task SendAsync(Pending pending, byte[] payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (payload[0] != 0x80) pending.ThrowIfFailed();
        if (_node.Address != pending.Local) throw new J1939NoAddressException();
        using var timeout = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try { await _node.SendAsync(Cia510Protocol.ClientMessage(pending.Peer, payload), linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw pending.Abort(SdoAbortCode.SdoProtocolTimedOut); }
    }
    private async Task<byte[]> ReceiveAsync(Pending pending, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try { return await pending.TakeAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw pending.Abort(SdoAbortCode.SdoProtocolTimedOut); }
    }
    private async Task AbortAsync(Pending pending, SdoAbortCode code)
    {
        if (_node.Address != pending.Local) return;
        try { await SendAsync(pending, SdoFrames.BuildAbort(pending.Index, pending.Subindex, (uint)code), _stop.Token).ConfigureAwait(false); }
        catch (Exception) { return; /* Keep the original transfer failure when its abort cannot reach the peer. */ }
    }
    private void OnAddressChanged(object? sender, J1939ClaimEventArgs args)
    {
        lock (_gate)
            if (_pending is { } p && _node.Address != p.Local) p.Fail(new J1939NoAddressException());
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
            if (p.AwaitingInitiate || frame[0] == 0x80)
            {
                var (index, subindex) = SdoFrames.ReadIndex(frame);
                if (index != p.Index || subindex != p.Subindex) return;
            }
            if (frame[0] == 0x80)
                p.Fail(new SdoAbortException(p.Index, p.Subindex, SdoFrames.ReadAbortCode(frame), "Peer aborted the CiA 510 transfer."));
            else p.Enqueue(frame.ToArray());
        }
    }
    private void CheckDisposed() { if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(Cia510Client)); }
    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _node.MessageReceived -= OnMessage;
        _node.AddressClaimChanged -= OnAddressChanged;
        _stop.Cancel();
    }
    private sealed class Pending : Cia510Transfer
    {
        private readonly object _inboxGate = new();
        private readonly Queue<byte[]> _frames = new();
        private TaskCompletionSource<bool> _ready = NewSignal();
        private Exception? _failure;
        internal Pending(byte peer, byte local, ushort index, byte subindex, Cia510Options options) : base(index, subindex, options)
        { Peer = peer; Local = local; }
        internal byte Peer { get; }
        internal byte Local { get; }
        internal volatile bool AwaitingInitiate = true;
        internal void Fail(Exception error) { lock (_inboxGate) { _failure ??= error; _ready.TrySetResult(true); } }
        internal void ThrowIfFailed() { lock (_inboxGate) { if (_failure is { } error) throw error; } }
        internal void Enqueue(byte[] frame)
        {
            lock (_inboxGate)
            {
                if (_frames.Count == 256) _failure ??= Abort(SdoAbortCode.OutOfMemory);
                else _frames.Enqueue(frame);
                _ready.TrySetResult(true);
            }
        }
        internal async Task<byte[]> TakeAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task signal;
                lock (_inboxGate)
                {
                    if (_failure is { } error) throw error;
                    if (_frames.Count != 0) return _frames.Dequeue();
                    if (_ready.Task.IsCompleted) _ready = NewSignal();
                    signal = _ready.Task;
                }
                var cancelled = NewSignal();
                using var registration = token.Register(() => cancelled.TrySetCanceled());
                await (await Task.WhenAny(signal, cancelled.Task).ConfigureAwait(false)).ConfigureAwait(false);
            }
        }
        private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
