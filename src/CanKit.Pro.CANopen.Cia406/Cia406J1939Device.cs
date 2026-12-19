using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>Single-sensor encoder sharing the 406-B application with CANopen. The caller
/// supplies a J1939 node with a claimed address and selects the transmission interval.</summary>
public sealed class Cia406J1939Device : IDisposable, ICia510DataDictionary, ICia510DownloadValidator
{
    private readonly object _gate = new();
    private readonly ObjectDictionary _od = new();
    private readonly Cia510ObjectDictionary _adapter;
    private readonly Cia406Process _process;
    private readonly Cia406Configuration _config;
    private readonly CancellationTokenSource _stop = new();
    private Cia510Server? _server;
    private IJ1939Node? _node;
    private bool _fault;
    private volatile bool _disposed;
    private bool _running;

    /// <summary>Builds 1000h, 1001h, 1018h and the encoder application dictionary.</summary>
    public Cia406J1939Device(Cia406Configuration configuration, uint vendorId = 0, uint productCode = 0,
        uint revision = 0, uint serialNumber = 0)
    {
        _config = configuration ?? throw new ArgumentNullException(nameof(configuration));
        configuration.Validate();
        if (configuration.LogicalDevice != 0 || configuration.Multi)
            throw new ArgumentException("406-J EPOS requires a single sensor at 6004h:00.", nameof(configuration));
        _od.AddU32(0x1000, 0, configuration.DeviceType.Value, OdAccess.ReadOnly, false);
        _od.AddU8(0x1001, 0, 0, OdAccess.ReadOnly, false);
        _od.AddU8(0x1018, 0, 4, OdAccess.ReadOnly, false);
        var identity = new[] { vendorId, productCode, revision, serialNumber };
        for (byte sub = 1; sub <= 4; sub++) _od.AddU32(0x1018, sub, identity[sub - 1], OdAccess.ReadOnly, false);
        _adapter = new Cia510ObjectDictionary(_od);
        _process = new Cia406Process(configuration, _od, _od.WriteRaw, false);
        _process.Refresh();
    }

    /// <summary>Failures of automatic CAM replies and CEM transmissions.</summary>
    public event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>Enables CAM and CEM on one node. Calling this again for the same node is harmless.</summary>
    public void Attach(IJ1939Node node)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        lock (_gate)
        {
            CheckDisposed();
            if (ReferenceEquals(_node, node)) return;
            if (_node != null) throw new InvalidOperationException("The encoder is already attached to another node.");
            _server = new Cia510Server(node, this);
            _server.BackgroundExceptionOccurred += (_, error) => BackgroundExceptionOccurred?.Invoke(this, error);
            _node = node;
        }
    }

    /// <summary>Supplies a physical sample, optionally with its independent high-resolution count.</summary>
    public void SetMeasurement(int raw, long? highResolution = null)
    {
        Cia406Process.CheckSample(_config, raw, 1, highResolution);
        lock (_gate)
        {
            CheckDisposed();
            _process.Measure(raw, 1, highResolution);
            ReportFault();
        }
    }

    /// <summary>Reports a sensor fault or recovery through the error register and CEM.</summary>
    public void SetSensorDefect(bool active, bool commissioning = false)
    {
        lock (_gate)
        {
            CheckDisposed();
            _process.SetDefect(active, commissioning);
            ReportFault();
        }
    }

    private void ReportFault()
    {
        if (_fault == _process.Fault) return;
        _fault = _process.Fault;
        byte register = _fault ? (byte)0x21 : (byte)0;
        _od.WriteRaw(0x1001, 0, new[] { register });
        _server?.PublishEmergency(new EmcyMessage(0, _fault ? _config.ErrorCode : (ushort)0, register));
    }

    /// <summary>Returns a copy of the requested parameter.</summary>
    public byte[] ReadParameter(ushort index, byte subindex = 0)
    {
        lock (_gate) { CheckDisposed(); return _adapter.Upload(index, subindex); }
    }

    byte[] ICia510DataDictionary.Upload(ushort index, byte subindex) => ReadParameter(index, subindex);

    void ICia510DownloadValidator.ValidateDownload(ushort index, byte subindex, uint? length)
    {
        lock (_gate) { CheckDisposed(); _adapter.ValidateDownload(index, subindex, length); }
    }

    void ICia510DataDictionary.Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated)
    {
        lock (_gate)
        {
            CheckDisposed();
            _adapter.ValidateDownload(index, subindex, sizeIndicated ? (uint)value.Length : null);
            int size = _od.ReadRaw(index, subindex).Length;
            if (value.Length < size) throw new SdoAbortException(index, subindex, SdoAbortCode.LengthTooLow);
            var bytes = value.Slice(0, size).ToArray();
            if (_process.Validate(index, subindex, bytes).Abort is { } abort) throw new SdoAbortException(index, subindex, abort);
            _adapter.Download(index, subindex, bytes, true);
            _process.Apply(new CanOpenObjectAddress(index, subindex), bytes);
            ReportFault();
        }
    }

    /// <summary>Snapshots EPOS and the PGs for the supported optional measurements.</summary>
    public IReadOnlyList<J1939Message> CreateMessages()
    {
        lock (_gate)
        {
            CheckDisposed();
            return Snapshot();
        }
    }

    private IReadOnlyList<J1939Message> Snapshot()
    {
        long Read(ushort index, byte sub = 0) => Cia406Objects.Get(index, sub, _config.IsLinear).Decode(_od.ReadRaw(index, sub));
        var result = new List<J1939Message>();
        void Add(Cia406J1939Value value) => result.Add(Cia406J1939.Encode(value, _config.IsLinear));
        long position = Read(0x6004);
        Add(new(Cia406Pgn.Position, position));
        if (_config.HighResolution) Add(new(Cia406Pgn.HighResolutionPosition, Read(0x6008)));
        if (_config.Class == Cia406Class.C3)
        {
            short speed = (short)Read(0x6030, 1);
            short acceleration = (short)Read(0x6040, 1);
            Add(new(Cia406Pgn.Speed, Speed: speed));
            Add(new(Cia406Pgn.Acceleration, Acceleration: acceleration));
            Add(new(Cia406Pgn.PositionSpeedAcceleration, position, speed, acceleration));
        }
        return result.AsReadOnly();
    }

    /// <summary>Attaches parameter services and sends immediately, then periodically until cancellation or disposal.</summary>
    public async Task StartAsync(IJ1939Node node, TimeSpan period, CancellationToken cancellationToken = default)
    {
        if (period.TotalMilliseconds < 1 || period.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(period));
        using var linked = BeginSending(node, cancellationToken);
        var token = linked.Token;
        try
        {
            while (true)
            {
                // Snapshot reads only the device-owned dictionary. No transport call runs under the lock.
                IReadOnlyList<J1939Message> messages;
                lock (_gate) messages = Snapshot();
                foreach (var message in messages)
                {
                    // Check each frame, including when a send callback disposes the device
                    // partway through a group. Caller cancellation takes precedence.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed) return;
                    await node.SendAsync(message, token).ConfigureAwait(false);
                }
                await Task.Delay(period, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Device shutdown completes normally. Caller cancellation still propagates.
            return;
        }
        finally
        {
            lock (_gate) _running = false;
        }
    }

    private CancellationTokenSource BeginSending(IJ1939Node node, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Attach(node);
            if (_running) throw new InvalidOperationException("The encoder is already running.");
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            _running = true;
            return linked;
        }
    }

    private void CheckDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Cia406J1939Device));
    }

    /// <summary>Stops the sender and removes the server, leaving the shared node open.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _server?.Dispose();
        _stop.Dispose();
    }
}
