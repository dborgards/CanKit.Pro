using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.J1939;
using CanKit.Pro.Reliability;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>410-J device adapter. Uses the same 410-B application as the CANopen device,
/// with a serialized local host and no NMT or Safety transport. StartAsync sends immediately
/// and then periodically at the application-selected, manufacturer-specific interval.</summary>
public sealed partial class Cia410J1939Device : IDisposable
{
    private readonly LocalHost _host = new();
    private readonly Cia410Device _application;
    private readonly Cia410Configuration _configuration;
    private readonly CancellationTokenSource _stop = new();
    private int _started;
    private bool _disposed;

    /// <summary>Creates a J1939 inclinometer with the supplied identity and profile configuration.</summary>
    public Cia410J1939Device(Cia410Configuration configuration, uint vendorId = 0, uint productCode = 0, uint revision = 0, uint serialNumber = 0)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        configuration.Validate();
        if (configuration.Transport != Cia410Transport.J1939) throw new ArgumentException("Select the J1939 transport.", nameof(configuration));
        _application = new Cia410Device(new Cia410Configuration
        {
            Class = configuration.Class,
            Resolution = configuration.Resolution,
            IncludeOtherWidth = configuration.IncludeOtherWidth,
        });
        _application.Attach(_host);
        _host.ObjectDictionary.AddU8(0x1001, 0, 0, OdAccess.ReadOnly, false);
        _host.ObjectDictionary.AddU8(0x1018, 0, 4, OdAccess.ReadOnly, false);
        var identity = new[] { vendorId, productCode, revision, serialNumber };
        for (byte i = 0; i < identity.Length; i++) _host.ObjectDictionary.AddU32(0x1018, (byte)(i + 1), identity[i], OdAccess.ReadOnly, false);
    }

    /// <summary>Updates one physical sample in millidegrees and recalculates its slope parameters.</summary>
    public void SetMeasurement(Cia410Axis axis, int millidegrees) { lock (_host.Gate) { CheckDisposed(); _application.SetMeasurement(axis, millidegrees); } }
    /// <summary>Updates the temperature parameter in degrees Celsius.</summary>
    public void SetTemperature(short degreesCelsius) { lock (_host.Gate) { CheckDisposed(); _application.SetTemperature(degreesCelsius); } }
    /// <summary>Sets or clears the indicated sensor failure and its error-register contribution.</summary>
    public void SetSensorDefect(Cia410Axis axis, bool active) { lock (_host.Gate) { CheckDisposed(); _application.SetSensorDefect(axis, active); } }

    /// <summary>Reads a supported application entry in object units.</summary>
    public long Read(Cia410ObjectDefinition definition)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        lock (_host.Gate) { CheckDisposed(); return CanOpenValueCodec.Decode(definition.DataType, ReadParameter(definition.Index, definition.Subindex)); }
    }
    /// <summary>Raw parameter read for a CAM adapter, including 1000h, 1001h and 1018h.</summary>
    public byte[] ReadParameter(ushort index, byte subindex = 0)
    { lock (_host.Gate) { CheckDisposed(); return _host.ObjectDictionary.ReadRaw(index, subindex); } }
    /// <summary>Writes a supported application parameter through the shared profile validation.</summary>
    public void Write(Cia410ObjectDefinition definition, long value)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        lock (_host.Gate)
        {
            CheckDisposed();
            if (!_host.ObjectDictionary.TryGet(definition.Index, definition.Subindex, out var entry)) throw new ArgumentException("Object is not supported.", nameof(definition));
            if (entry.Access != OdAccess.ReadWrite) throw new ArgumentException("Object is read-only.", nameof(definition));
            var bytes = Cia410Codec.Encode(entry.DataType, value);
            var decision = _application.ValidateWrite(definition.Index, definition.Subindex, bytes, false);
            if (decision.Abort is { } abort) throw new ArgumentException($"Parameter refused: {abort}.", nameof(value));
            ApplyParameter(definition.Index, definition.Subindex, bytes);
        }
    }
    /// <summary>Snapshots the configured slopes into their fixed parameter groups.</summary>
    public IReadOnlyList<J1939Message> CreateMessages()
    {
        lock (_host.Gate)
        {
            CheckDisposed();
            return new[] { Cia410Objects.SlopeLong16, Cia410Objects.SlopeLong32, Cia410Objects.SlopeLateral16, Cia410Objects.SlopeLateral32 }
                .Where(d => _configuration.Supports(d.Index)).Select(d => Cia410J1939.Encode(d, (int)Read(d))).ToArray();
        }
    }
    /// <summary>Sends one snapshot through the supplied J1939 node.</summary>
    public async Task SendAsync(IJ1939Node node, CancellationToken cancellationToken = default)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        foreach (var message in CreateMessages()) await node.SendAsync(message, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Runs until cancellation or disposal, with a freshly sampled payload each cycle.
    /// Await this task to observe transport failures. After cancellation or a transport failure,
    /// the device can be started again on the same node.</summary>
    public async Task StartAsync(IJ1939Node node, TimeSpan period, CancellationToken cancellationToken = default)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        if (period <= TimeSpan.Zero || period.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(period));
        lock (_host.Gate) CheckDisposed();
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) throw new InvalidOperationException("The device is already running.");
        try
        {
            Attach(node);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                await SendAsync(node, linked.Token).ConfigureAwait(false);
                await Task.Delay(period, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { return; }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { return; }
        finally { Interlocked.Exchange(ref _started, 0); }
    }
    /// <summary>Cancels periodic transmission and refuses further parameter access.</summary>
    public void Dispose()
    {
        lock (_host.Gate)
        {
            if (_disposed) return;
            _disposed = true;
            _host.EmergencyRaised -= OnEmergency;
            _server?.Dispose();
            _stop.Cancel();
        }
    }
    private void CheckDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(Cia410J1939Device)); }

    // Only the transport-neutral 410-B callbacks use this host. No application timer is needed:
    // the adapter owns periodic PG transmission, and does not expose a fictitious CANopen node.
    private sealed class LocalHost : ICanOpenApplicationHost
    {
        internal object Gate { get; } = new();
        private readonly HashSet<ushort> _errors = new();
        internal event Action<EmcyMessage>? EmergencyRaised;
        public ObjectDictionary ObjectDictionary { get; } = new();
        public bool IsOnActor => true;
        public NmtState State => NmtState.PreOperational;
        public TimeSpan Now => TimeSpan.Zero;
        public bool CommunicationFailureActive => false;
        public void Post(Action action) { lock (Gate) action(); }
        public void WriteOwn(ushort index, byte subindex, byte[] value) => ObjectDictionary.WriteRaw(index, subindex, value);
        public void SetDeviceType(int logicalDevice, CanOpenDeviceType deviceType) => ObjectDictionary.AddU32(0x1000, 0, deviceType.Value, OdAccess.ReadOnly, false);
        public void SetDefaultTpdo(int pdoNumber, PdoMapping mapping, bool enabled = true) { }
        public void SetDefaultRpdo(int pdoNumber, PdoMapping mapping) { }
        public void RequestTransmission(IReadOnlyList<CanOpenObjectAddress> entries, int? answeringRpdo = null) { }
        public void RequestTransmissionOfTpdo(int pdoNumber) { }
        public void RaiseError(ushort code, byte bits, ReadOnlySpan<byte> manufacturerSpecific = default)
        {
            bool added = _errors.Add(code);
            ObjectDictionary.WriteRaw(0x1001, 0, new byte[] { 0x21 });
            if (added) EmergencyRaised?.Invoke(new EmcyMessage(0, code, 0x21, manufacturerSpecific));
        }
        public void ClearError(ushort code)
        {
            bool removed = _errors.Remove(code);
            byte register = _errors.Count == 0 ? (byte)0 : (byte)0x21;
            ObjectDictionary.WriteRaw(0x1001, 0, new[] { register });
            if (removed) EmergencyRaised?.Invoke(new EmcyMessage(0, 0, register));
        }
        public void SendWarning(ushort code, ReadOnlySpan<byte> manufacturerSpecific = default) { }
        public NmtState? ErrorBehaviorTarget(byte subindex) => null;
        public void RequestNmtState(NmtState state) { }
        public IDeadline Arm(TimeSpan delay, Action onExpired) => throw new NotSupportedException("410-B uses no deadlines.");
        public IDisposable ArmPeriodic(TimeSpan period, Action onTick) => throw new NotSupportedException("Use the J1939 adapter's transmission loop.");
    }
}
