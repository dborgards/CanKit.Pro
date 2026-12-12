using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen.Cia410;

/// <summary>CiA 410-B application with CiA 410-C communication, attached to a CANopen node.
/// Physical samples are supplied in millidegrees; object values use 6000h's resolution.</summary>
public sealed partial class Cia410Device : ICanOpenApplication, ICanOpenSafetyApplication
{
    private readonly Cia410Configuration _configuration;
    private readonly int[] _physical = new int[2];
    private readonly bool[] _defect = new bool[2];
    private readonly long[] _safetyOffset = new long[2];
    private readonly bool[] _safetyCalibrationRequired = new bool[2];
    private ushort _safetyResolution;
    private ICanOpenApplicationHost? _host;
    private int _attached;
    private bool _fromDescription;
    private volatile bool _measurementValid = true;

    /// <summary>Creates a CANopen inclinometer; attach it to a node through AddTo.</summary>
    public Cia410Device(Cia410Configuration configuration)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        configuration.Validate();
        if (configuration.Transport != Cia410Transport.CanOpen) throw new ArgumentException("Use Cia410J1939Device for 410-J.", nameof(configuration));
        ClaimedRanges = Array.AsReadOnly(new[] { new CanOpenIndexRange(Shift(0x6000), Shift(0x67FF)) });
        Requirements = new CanOpenApplicationRequirements
        {
            PdoCount = configuration.RequiredPdoCount,
            DefaultTpdoTransmissionType = 1,
            ErrorBehavior = new CanOpenErrorBehaviorLayout
            {
                CommunicationErrorDefault = 1,
                AdditionalClasses = new[] { new CanOpenErrorClass("CiA410.SyncError", 0), new CanOpenErrorClass("CiA410.InternalDeviceError", 0) },
            },
        };
    }

    /// <summary>Adopts matching EDS/DCF entries rather than replacing them. The configuration
    /// describes the class and optional width; declared access, values and PDO records win.</summary>
    public static Cia410Device FromDescription(Cia410Configuration configuration)
        => new(configuration) { _fromDescription = true };

    /// <inheritdoc />
    public string Name => "CiA 410";
    /// <inheritdoc />
    public IReadOnlyList<CanOpenIndexRange> ClaimedRanges { get; }
    /// <inheritdoc />
    public CanOpenApplicationRequirements Requirements { get; }
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress>? OperationalTransmissionEntries => null;
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress> CommandEntries { get; private set; } = Array.Empty<CanOpenObjectAddress>();

    /// <summary>Adds the application and its required PDO, SRDO and error-behavior resources.</summary>
    public static CanOpenNodeOptions AddTo(CanOpenNodeOptions options, Cia410Device device)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (device is null) throw new ArgumentNullException(nameof(device));
        var c = device._configuration;
        return options.WithApplication(device).WithErrorBehavior(true).With(
            pdoCount: Math.Max(options.PdoCount, c.RequiredPdoCount),
            srdoCount: Math.Max(options.SrdoCount, c.Safety ? c.LogicalDevice + 1 : 0));
    }

    /// <inheritdoc />
    public IDisposable? Attach(ICanOpenApplicationHost host)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (Interlocked.Exchange(ref _attached, 1) != 0) throw new InvalidOperationException("A device attaches once.");
        var od = host.ObjectDictionary;
        // 410-C requires the complete identity record, while the generic node starts with
        // only the vendor ID. Keep every identity value already supplied by an EDS/DCF.
        for (byte subindex = 1; subindex <= 4; subindex++)
            if (!od.TryGet(0x1018, subindex, out _)) od.AddU32(0x1018, subindex, 0, OdAccess.ReadOnly, false);
        od.AddU8(0x1018, 0, 4, OdAccess.ReadOnly, false);
        var commands = new List<CanOpenObjectAddress>();
        foreach (var d in Cia410Objects.All.Where(d => _configuration.Supports(d.Index)))
        {
            var index = Shift(d.Index);
            if (_fromDescription)
            {
                if (!od.TryGet(index, d.Subindex, out var existing)) continue;
                if (existing.DataType != d.DataType) throw new ArgumentException($"Wrong data type at {index:X4}:{d.Subindex:X2}.");
                if (d.SrdoMappable && !existing.SrdoMappable) throw new ArgumentException($"Safety entry {index:X4}:{d.Subindex:X2} requires SRDOMapping=1.");
            }
            else
            {
                if (od.TryGet(index, d.Subindex, out _)) throw new ArgumentException("Use FromDescription to adopt declared profile objects.");
                long initial = d.Index == 0x6000 ? _configuration.Resolution : d.InitialValue;
                if (d.Index == 0x6200 && d.Subindex > 0 && !ActiveSafetySubindex(d.Subindex))
                    initial = d.Subindex <= 2 ? short.MinValue : d.Subindex <= 4 ? int.MinValue : 0x80;
                var raw = Cia410Codec.Encode(d.DataType, initial);
                if (d.SrdoMappable) od.AddSafetyRaw(index, d.Subindex, d.DataType, raw);
                else od.AddRaw(index, d.Subindex, d.DataType, raw, d.Access, d.PdoMappable);
            }
            if (d.Access == OdAccess.ReadWrite && (IsPreset(d.Index) || d.Index is 0x6200 or 0x63FF or 0x63FE || (_configuration.Safety && d.Index == 0x6000)))
                commands.Add(new CanOpenObjectAddress(index, d.Subindex));
        }
        foreach (var index in RequiredObjects())
            if (!od.TryGet(Shift(index), 0, out _)) throw new ArgumentException($"Required CiA 410 object {Shift(index):X4}:00 is missing.");
        if (_fromDescription)
        {
            foreach (var slope in SlopeIndices())
                if (od.ContainsIndex(Shift((ushort)(slope + 2))) && !od.ContainsIndex(Shift((ushort)(slope + 3))))
                    throw new ArgumentException("A preset requires its corresponding offset object.");
            if (_configuration.Safety)
                foreach (var d in Cia410Objects.All.Where(d => d.Index >= 0x6200 && d.Index <= 0x63FF && _configuration.Supports(d.Index)))
                    if (!od.TryGet(Shift(d.Index), d.Subindex, out _))
                        throw new ArgumentException($"Required Safety entry {Shift(d.Index):X4}:{d.Subindex:X2} is missing.");
            var typeIndex = od.ContainsIndex(Shift(0x67FF)) ? Shift(0x67FF) : (ushort)0x1000;
            if (od.TryReadUnsigned(typeIndex, 0, out var type) && (type >> 16) != 0xFFFF)
            {
                if ((type & 0xFFFF) != 410 || ((type >> 16) & 255) != (uint)_configuration.Class)
                    throw new ArgumentException("The description's device class differs from the configuration.");
                if ((((type >> 27) & 7) is 6 or 7) != _configuration.Safety)
                    throw new ArgumentException("The description's Safety capability differs from the configuration.");
            }
        }
        if (!od.TryReadUnsigned(Shift(0x6000), 0, out var resolution) || !Cia410Configuration.ValidResolution(resolution))
            throw new ArgumentException("Invalid resolution in device description.");
        _safetyResolution = (ushort)resolution;
        if (_fromDescription && _configuration.Safety)
        {
            // Presets in the file carry no runtime calibration against a physical sample.
            InvalidateSafetyCalibration();
            host.WriteOwn(Shift(0x63FE), 0, new byte[] { 0 });
        }
        CommandEntries = commands.AsReadOnly();
        host.SetDeviceType(_configuration.LogicalDevice, _configuration.DeviceType);
        if (!_fromDescription)
            foreach (var pdo in _configuration.DefaultPdos)
            {
                var mapping = new PdoMapping();
                foreach (var e in pdo.Entries) mapping.Add(e.Index, e.Subindex, e.Bits);
                host.SetDefaultTpdo(pdo.Number, mapping);
            }
        Volatile.Write(ref _host, host);
        return null;
    }

    private IEnumerable<ushort> RequiredObjects()
    {
        yield return 0x6000;
        foreach (var i in SlopeIndices()) { yield return i; yield return (ushort)(i + 1); }
        if (_configuration.Safety) { yield return 0x6200; yield return 0x63FE; yield return 0x63FF; }
    }

    /// <summary>Changes one physical sensor sample; processed on the node actor.</summary>
    public void SetMeasurement(Cia410Axis axis, int millidegrees)
    {
        int a = CheckAxis(axis);
        Host.Post(() => { _physical[a] = millidegrees; Refresh(); });
    }
    /// <summary>Updates 6511h and requests transmission of PDOs containing it.</summary>
    public void SetTemperature(short degreesCelsius) => Host.Post(() =>
    {
        Write(0x6511, degreesCelsius);
        Host.RequestTransmission(new[] { new CanOpenObjectAddress(Shift(0x6511), 0) });
    });
    /// <summary>Reports or clears a sensor defect independently for each supported axis.</summary>
    public void SetSensorDefect(Cia410Axis axis, bool active)
    {
        int a = CheckAxis(axis);
        Host.Post(() => { _defect[a] = active; Refresh(); });
    }

    /// <summary>Reports a SYNC timeout detected by the integrating application. Raises 8240h
    /// and applies 1029h:02 independently of sensor errors. Clearing it clears only this cause.</summary>
    public void SetSyncError(bool active) => Host.Post(() =>
    {
        if (active)
        {
            Host.RaiseError(0x8240, 0x10);
            if (Host.ErrorBehaviorTarget(2) is { } state) Host.RequestNmtState(state);
        }
        else Host.ClearError(0x8240);
    });

    /// <inheritdoc />
    public OdWriteDecision ValidateWrite(ushort index, byte subindex, byte[] value, bool isOwnWrite)
    {
        if (isOwnWrite) return OdWriteDecision.Accept;
        ushort local = (ushort)(index - _configuration.LogicalDevice * 0x800);
        if (local == 0x6000 && !Cia410Configuration.ValidResolution(CanOpenValueCodec.Decode(OdDataType.Unsigned16, value)))
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        if (local is >= 0x6200 and <= 0x63FF || (_configuration.Safety && local == 0x6000))
        {
            if (Host.State != NmtState.PreOperational) return OdWriteDecision.Reject(SdoAbortCode.DataCannotBeTransferredDeviceState);
            if (local == 0x6200 && !ActiveSafetySubindex(subindex)) return OdWriteDecision.Reject(SdoAbortCode.AttemptWriteReadOnly);
            if (local == 0x63FE && value[0] == 0xA5 && (SafetyCalibrationRequired() || Read(0x63FF, 1) != ApplicationSignature()))
                return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        }
        if ((IsOperating(local) || (local == 0x6200 && subindex >= 5)) && (value[0] & 0xFC) != 0)
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        if (IsPreset(local) && !CanOpenValueCodec.IsInRange(Cia410Objects.Get(local).DataType, PresetOffset(local, value)))
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        return OdWriteDecision.Accept;
    }

    /// <inheritdoc />
    public void OnCommandWritten(CanOpenObjectAddress entry, byte[] value, CanOpenWriteSource source)
    {
        ushort local = (ushort)(entry.Index - _configuration.LogicalDevice * 0x800);
        if (IsPreset(local))
        {
            Write((ushort)(local + 1), PresetOffset(local, value));
        }
        else if (local == 0x6200)
        {
            Write(0x63FE, 0);
            if (entry.Subindex <= 4)
            {
                int axis = (entry.Subindex - 1) % 2;
                _safetyCalibrationRequired[axis] = false;
                _safetyOffset[axis] = CanOpenValueCodec.Decode(Cia410Objects.Get(0x6200, entry.Subindex).DataType, value)
                    - OrientedPhysical(axis, Read(0x6200, (byte)(entry.Subindex + 4)));
            }
        }
        else if (local == 0x6000)
        {
            var resolution = (ushort)Read(0x6000);
            if (resolution != _safetyResolution) InvalidateSafetyCalibration();
            _safetyResolution = resolution;
            Write(0x63FE, 0);
        }
        else if (local == 0x63FF) Write(0x63FE, 0);
        Refresh();
    }
    /// <inheritdoc />
    public void OnEntriesWritten(IReadOnlyList<CanOpenWrittenEntry> entries) => Refresh();
    /// <inheritdoc />
    public void OnRpdoReceived(int pdoNumber) { }
    /// <inheritdoc />
    public void OnNmtStateChanged(NmtState previous, NmtState current) { }
    /// <inheritdoc />
    public void OnCommunicationFailureChanged(bool active) { }
    /// <inheritdoc />
    public void OnReset(NmtCommand command)
    {
        if (command == NmtCommand.ResetNode)
        {
            InvalidateSafetyCalibration();
            _safetyResolution = (ushort)Read(0x6000);
            // The calibrated sensor offsets are runtime state, not part of an OD snapshot.
            // A saved acknowledgement must never validate a calibration lost on reset.
            Write(0x63FE, 0);
        }
        Refresh();
    }

    private void Refresh()
    {
        bool valid = true;
        var changed = new List<CanOpenObjectAddress>();
        for (int axis = 0; axis < (_configuration.HasLateral ? 2 : 1); axis++)
        {
            bool range = false;
            foreach (var index in SlopeIndices().Where(i => ((i & 0xF0) == 0x20 ? 1 : 0) == axis))
            {
                var op = Read((ushort)(index + 1));
                long result = OrientedPhysical(axis, op);
                if ((op & 2) != 0) result += Read((ushort)(index + 3)) + Read((ushort)(index + 4));
                if (!CanOpenValueCodec.IsInRange(Cia410Objects.Get(index).DataType, result)) range = true;
                else { Write(index, result); changed.Add(new CanOpenObjectAddress(Shift(index), 0)); }
            }
            if (_configuration.Safety) range |= !RefreshSafety(axis);
            SetError((ushort)(0x5010 + axis * 0x10), range);
            SetError((ushort)(0xFF01 + axis), _defect[axis]);
            valid &= !range && !_defect[axis];
        }
        _measurementValid = valid;
        Host.RequestTransmission(changed);
    }
    private long OrientedPhysical(int axis, long op)
    {
        var value = _physical[axis] / Read(0x6000);
        return (op & 1) != 0 ? -value : value;
    }
    private long PresetOffset(ushort index, byte[] value)
    {
        int axis = (index & 0xF0) == 0x20 ? 1 : 0;
        return CanOpenValueCodec.Decode(Cia410Objects.Get(index).DataType, value)
            - OrientedPhysical(axis, Read((ushort)(index - 1))) - Read((ushort)(index + 2));
    }
    private void SetError(ushort code, bool active)
    {
        if (active)
        {
            Host.RaiseError(code, 0x20);
            if (Host.ErrorBehaviorTarget(3) is { } state) Host.RequestNmtState(state);
        }
        else Host.ClearError(code);
    }
    private IEnumerable<ushort> SlopeIndices()
        => new ushort[] { 0x6010, 0x6020, 0x6110, 0x6120 }.Where(_configuration.Supports);
    private int CheckAxis(Cia410Axis axis)
    {
        if (axis != Cia410Axis.Longitudinal && (axis != Cia410Axis.Lateral || !_configuration.HasLateral)) throw new ArgumentOutOfRangeException(nameof(axis));
        return (int)axis;
    }
    private static bool IsPreset(ushort i) => i is 0x6012 or 0x6022 or 0x6112 or 0x6122;
    private static bool IsOperating(ushort i) => i is 0x6011 or 0x6021 or 0x6111 or 0x6121;
    private ushort Shift(ushort index) => CanOpenLogicalDeviceAddressing.Index(_configuration.LogicalDevice, index);
    private ICanOpenApplicationHost Host => Volatile.Read(ref _host) ?? throw new InvalidOperationException("Attach the device first.");
    private long Read(ushort index, byte sub = 0)
        => Host.ObjectDictionary.TryReadRaw(Shift(index), sub, out var raw) ? CanOpenValueCodec.Decode(Cia410Objects.Get(index, sub).DataType, raw) : 0;
    private void Write(ushort index, long value, byte sub = 0)
    {
        if (Host.ObjectDictionary.TryGet(Shift(index), sub, out _)) Host.WriteOwn(Shift(index), sub, Cia410Codec.Encode(Cia410Objects.Get(index, sub).DataType, value));
    }
}
