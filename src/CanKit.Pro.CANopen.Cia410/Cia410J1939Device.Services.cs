using System;
using System.Linq;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;

namespace CanKit.Pro.CANopen.Cia410;

public sealed partial class Cia410J1939Device
{
    private Cia510Server? _server;
    private IJ1939Node? _node;
    /// <summary>Automatic CAM-response and CEM-send failures. Periodic slope send failures
    /// remain observable by awaiting StartAsync.</summary>
    public event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>Attaches CAM11/CAM21 parameter services and CEM diagnostics to a J1939 node.
    /// StartAsync calls this automatically. Repeating it for the same node is harmless.</summary>
    public void Attach(IJ1939Node node)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        lock (_host.Gate)
        {
            CheckDisposed();
            if (_node != null)
            {
                if (!ReferenceEquals(node, _node)) throw new InvalidOperationException("The device already belongs to another J1939 node.");
                return;
            }
            _server = new Cia510Server(node, new DataDictionary(this));
            _server.BackgroundExceptionOccurred += (_, exception) => BackgroundExceptionOccurred?.Invoke(this, exception);
            _host.EmergencyRaised += OnEmergency;
            _node = node;
        }
    }
    private void OnEmergency(EmcyMessage emergency) => _server!.PublishEmergency(emergency);
    private void ApplyParameter(ushort index, byte subindex, byte[] bytes)
    {
        _host.ObjectDictionary.WriteRaw(index, subindex, bytes);
        var address = new CanOpenObjectAddress(index, subindex);
        if (_application.CommandEntries.Contains(address)) _application.OnCommandWritten(address, bytes, new CanOpenWriteSource(CanOpenWriteKind.Sdo));
        else _application.OnEntriesWritten(Array.Empty<CanOpenWrittenEntry>());
    }
    private sealed class DataDictionary : ICia510DataDictionary
    {
        private readonly Cia410J1939Device _device;
        internal DataDictionary(Cia410J1939Device device) => _device = device;
        public byte[] Upload(ushort index, byte subindex)
        {
            lock (_device._host.Gate)
            {
                _device.CheckDisposed();
                Get(index, subindex);
                return _device.ReadParameter(index, subindex);
            }
        }
        public void Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated)
        {
            lock (_device._host.Gate)
            {
                _device.CheckDisposed();
                var entry = Get(index, subindex);
                if (entry.Access != OdAccess.ReadWrite) throw new SdoAbortException(index, subindex, SdoAbortCode.AttemptWriteReadOnly);
                if (!sizeIndicated && value.Length >= entry.Size) value = value.Slice(0, entry.Size);
                if (value.Length != entry.Size) throw new SdoAbortException(index, subindex,
                    value.Length > entry.Size ? SdoAbortCode.LengthTooHigh : SdoAbortCode.LengthTooLow);
                var bytes = value.ToArray();
                var decision = _device._application.ValidateWrite(index, subindex, bytes, false);
                if (decision.Abort is { } abort) throw new SdoAbortException(index, subindex, abort);
                _device.ApplyParameter(index, subindex, bytes);
            }
        }
        private OdEntry Get(ushort index, byte subindex)
            => _device._host.ObjectDictionary.TryGet(index, subindex, out var entry) ? entry
                : throw new SdoAbortException(index, subindex, _device._host.ObjectDictionary.ContainsIndex(index)
                    ? SdoAbortCode.SubIndexDoesNotExist : SdoAbortCode.ObjectDoesNotExist);
    }
}
