using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia510;

/// <summary>CiA 510 expedited, segmented and block SDO server and CEM producer.
/// Each source address has an independent bounded transfer. Disposing detaches services, not the shared node.</summary>
public sealed partial class Cia510Server : IDisposable
{
    private readonly IJ1939Node _node;
    private readonly ICia510DataDictionary _dictionary;
    private readonly Cia510Options _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<byte, Channel> _channels = new();
    private readonly Queue<J1939Message> _incoming = new();
    private bool _processing;
    private int _disposed;
    /// <summary>Serves the supplied CANopen dictionary, preserving validation callbacks.</summary>
    public Cia510Server(IJ1939Node node, ObjectDictionary dictionary) : this(node, new Cia510ObjectDictionary(dictionary)) { }
    /// <summary>Serves an application-owned data dictionary with default transfer settings.</summary>
    public Cia510Server(IJ1939Node node, ICia510DataDictionary dictionary) : this(node, dictionary, new Cia510Options()) { }
    /// <summary>Serves a CANopen dictionary with explicit transfer bounds and negotiation settings.</summary>
    public Cia510Server(IJ1939Node node, ObjectDictionary dictionary, Cia510Options options) : this(node, new Cia510ObjectDictionary(dictionary), options) { }
    /// <summary>Serves an application-owned dictionary with explicit transfer settings.</summary>
    public Cia510Server(IJ1939Node node, ICia510DataDictionary dictionary, Cia510Options options)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _dictionary = dictionary ?? throw new ArgumentNullException(nameof(dictionary));
        _options = options ?? throw new ArgumentNullException(nameof(options)); options.Validate();
        _node.MessageReceived += OnMessage;
        _node.AddressClaimChanged += OnAddressChanged;
    }
    /// <summary>Failures from automatic responses or queued emergency sends; handlers must return promptly.</summary>
    public event EventHandler<Exception>? BackgroundExceptionOccurred;
    /// <summary>Sends one CEM, returning transport failures to the caller.</summary>
    public async Task SendEmergencyAsync(EmcyMessage emergency, CancellationToken cancellationToken = default)
    {
        CheckDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await _node.SendAsync(Cia510Protocol.EmergencyMessage(emergency), linked.Token).ConfigureAwait(false);
    }
    /// <summary>Queues a CEM from a synchronous application callback; failures raise BackgroundExceptionOccurred.</summary>
    public void PublishEmergency(EmcyMessage emergency)
    { CheckDisposed(); _ = SendBackgroundAsync(Cia510Protocol.EmergencyMessage(emergency)); }

    private void OnMessage(object? sender, J1939Message message)
    {
        if (Volatile.Read(ref _disposed) != 0 || message.Pgn != Cia510Protocol.Cam11 || message.Payload.Length != 8
            || message.SourceAddress >= 254 || _node.Address is not { } address || address >= 254 || message.DestinationAddress != address) return;
        var wake = new List<Channel>();
        var failures = new List<Exception>();
        lock (_gate)
        {
            if (_disposed != 0) return;
            _incoming.Enqueue(new J1939Message(message.Pgn, message.Payload.ToArray(), message.Priority, message.SourceAddress, message.DestinationAddress));
            if (_processing) return;
            _processing = true;
            try
            {
                while (_incoming.Count != 0 && _disposed == 0)
                {
                    var next = _incoming.Dequeue();
                    if (_node.Address != next.DestinationAddress) continue;
                    var channel = Process(next, failures);
                    if (channel != null) wake.Add(channel);
                }
            }
            finally { _processing = false; }
        }
        foreach (var failure in failures) Report(failure);
        foreach (var channel in wake) Drain(channel);
    }
    private Channel? Process(J1939Message message, List<Exception> failures)
    {
        byte peer = message.SourceAddress;
        byte local = message.DestinationAddress;
        var frame = message.Payload.ToArray();
        if (!_channels.TryGetValue(peer, out var channel))
        {
            if (frame[0] == 0x80) return null;
            channel = new Channel(peer, local); _channels.Add(peer, channel);
        }
        if (channel.Local != local) { Reset(channel); channel.Local = local; }
        var state = channel.Session;
        if (frame[0] == 0x80)
        {
            if (state != null && SdoFrames.ReadIndex(frame) == (state.Index, state.Subindex)) Reset(channel);
            return null;
        }
        ushort index = state?.Index ?? SdoFrames.ReadIndex(frame).Index;
        byte subindex = state?.Subindex ?? frame[3];
        try
        {
            IReadOnlyList<byte[]> responses;
            if (state == null || (!state.ReceivingBlock && Session.IsInitiate(frame[0])))
            {
                Reset(channel);
                (index, subindex) = SdoFrames.ReadIndex(frame);
                state = new Session(index, subindex, _options, _dictionary);
                responses = state.Initiate(frame);
                if (!state.Complete && _channels.Values.Count(c => c.Session != null) >= _options.MaxConcurrentTransfers)
                    throw state.Abort(SdoAbortCode.OutOfMemory);
                channel.Session = state;
            }
            else responses = state.Receive(frame);
            if (state.Complete) channel.Session = null;
            if (_disposed != 0) return null;
            if (channel.Outgoing.Count + responses.Count > 256) throw state.Abort(SdoAbortCode.OutOfMemory);
            foreach (var response in responses) channel.Outgoing.Enqueue(response);
            Arm(channel);
        }
        catch (SdoAbortException ex) { Reset(channel); channel.Outgoing.Enqueue(SdoFrames.BuildAbort(index, subindex, ex.AbortCode)); }
        catch (Exception ex)
        {
            failures.Add(ex); Reset(channel);
            channel.Outgoing.Enqueue(SdoFrames.BuildAbort(index, subindex, (uint)SdoAbortCode.General));
        }
        return channel;
    }
    private void Arm(Channel channel)
    {
        channel.Timer?.Dispose(); channel.Timer = null;
        int version = ++channel.DeadlineVersion;
        if (channel.Session == null) return;
        channel.Timer = new Timer(_ => Expire(channel, version), null, _options.Timeout, System.Threading.Timeout.InfiniteTimeSpan);
    }
    private void Expire(Channel channel, int version)
    {
        lock (_gate)
        {
            if (_disposed != 0 || version != channel.DeadlineVersion || channel.Session is not { } state) return;
            Reset(channel);
            channel.Outgoing.Enqueue(SdoFrames.BuildAbort(state.Index, state.Subindex, (uint)SdoAbortCode.SdoProtocolTimedOut));
        }
        Drain(channel);
    }
    private static void Reset(Channel channel)
    {
        channel.Session = null;
        channel.Timer?.Dispose(); channel.Timer = null; channel.DeadlineVersion++;
        channel.Outgoing.Clear();
        channel.Lifetime.Cancel();
        // A send may still register its captured token. Cancellation sources have no owned timer/handle.
        channel.Lifetime = new CancellationTokenSource();
    }
    private void Drain(Channel channel)
    {
        lock (_gate)
        {
            if (_disposed != 0 || channel.Sending || channel.Outgoing.Count == 0) return;
            channel.Sending = true;
        }
        _ = DrainAsync(channel);
    }
    private async Task DrainAsync(Channel channel)
    {
        while (true)
        {
            byte[] frame;
            byte local;
            CancellationToken generation;
            lock (_gate)
            {
                if (_disposed != 0 || channel.Outgoing.Count == 0 || _node.Address != channel.Local)
                { channel.Sending = false; return; }
                frame = channel.Outgoing.Dequeue(); local = channel.Local; generation = channel.Lifetime.Token;
            }
            using var timeout = new CancellationTokenSource(_options.Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, generation, timeout.Token);
            try
            {
                if (_node.Address != local) continue;
                await _node.SendAsync(Cia510Protocol.ServerMessage(channel.Peer, frame), linked.Token).ConfigureAwait(false);
                lock (_gate) { if (!generation.IsCancellationRequested && _disposed == 0) Arm(channel); }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested || generation.IsCancellationRequested) { continue; }
            catch (Exception ex)
            {
                lock (_gate) { if (!generation.IsCancellationRequested) Reset(channel); }
                Report(ex);
            }
        }
    }
    private void OnAddressChanged(object? sender, J1939ClaimEventArgs args)
    {
        lock (_gate)
            foreach (var channel in _channels.Values.ToArray().Where(c => _node.Address != c.Local))
                Reset(channel);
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
            try { handler(this, exception); } catch { /* Isolate error observers from protocol progress. */ }
    }
    private void CheckDisposed() { if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(Cia510Server)); }
    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _node.MessageReceived -= OnMessage;
        _node.AddressClaimChanged -= OnAddressChanged;
        lock (_gate)
        {
            foreach (var channel in _channels.Values.ToArray()) Reset(channel);
            _channels.Clear(); _incoming.Clear();
        }
        _stop.Cancel();
    }
    private sealed class Channel
    {
        internal Channel(byte peer, byte local) { Peer = peer; Local = local; }
        internal byte Peer { get; }
        internal byte Local;
        internal Session? Session;
        internal readonly Queue<byte[]> Outgoing = new();
        internal CancellationTokenSource Lifetime = new();
        internal Timer? Timer;
        internal int DeadlineVersion;
        internal bool Sending;
    }
}
