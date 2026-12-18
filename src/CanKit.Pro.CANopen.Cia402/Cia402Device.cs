using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;
using static CanKit.Pro.CANopen.Cia402.Cia402Objects;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>A simulated CiA 402 axis. Attach one instance per logical device using
/// <see cref="AddTo"/>. The node serializes commands, faults and feedback on its actor.</summary>
public sealed partial class Cia402Device : ICanOpenApplication
{
    private readonly Cia402Configuration _configuration;
    private readonly uint _supported;
    private readonly Cia402Mode _initialMode;
    private readonly ICia402Process? _process;
    private readonly Cia402StateMachine _machine = new();
    private readonly Dictionary<ushort, byte> _faults = new();
    private readonly List<CanOpenObjectAddress> _changed = new();
    private readonly int _axis;
    private bool _fromDescription;
    private int _attaching;
    private ICanOpenApplicationHost? _host;
    private volatile Cia402State _state;
    private volatile Cia402Mode _mode;
    private volatile ushort _control;
    private ulong _consecutiveNoActionEvents;
    private int _quickStopOption;
    private bool _communicationFault;
    private bool _pendingErrorBehavior;
    private ushort _lastError;

    /// <summary>Creates a drive with optional application feedback.</summary>
    public Cia402Device(Cia402Configuration configuration, ICia402Process? process = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _supported = configuration.Validate();
        _initialMode = configuration.Modes[0];
        _process = process;
        _axis = configuration.LogicalDevice;
        ClaimedRanges = Array.AsReadOnly(new[] { CanOpenIndexRange.ForLogicalDevice(_axis) });
        Name = $"CiA 402 axis {_axis}";
        Requirements = new CanOpenApplicationRequirements
        {
            PdoCount = configuration.RequiredPdoCount,
            TpdoDefaults = TpdoDefaults(),
            RpdoTrigger = ControlWord.Entry().Address(_axis),
            CommunicationFailureMonitoring = true,
            ErrorBehavior = configuration.UseNodeErrorBehavior ? null : new CanOpenErrorBehaviorLayout
            {
                CommunicationErrorDefault = 0,
                AdditionalClasses = new[] { new CanOpenErrorClass("CiA402.InternalDeviceError", 1) },
            },
        };
    }

    /// <summary>Use the node's EDS/DCF entries and PDOs. The configured modes must match 6502h
    /// and the description must contain their required entries.</summary>
    public static Cia402Device FromDescription(Cia402Configuration configuration, ICia402Process? process = null)
        => new(configuration, process) { _fromDescription = true };

    /// <summary>Registers the instance, enables communication error monitoring and reserves PDO slots.</summary>
    public static CanOpenNodeOptions AddTo(CanOpenNodeOptions options, Cia402Device device)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (device is null) throw new ArgumentNullException(nameof(device));
        var configured = options.WithApplication(device).WithErrorBehavior(true);
        return configured.PdoCount >= device.Requirements.PdoCount ? configured : configured.With(pdoCount: device.Requirements.PdoCount);
    }

    /// <inheritdoc />
    public string Name { get; }
    /// <inheritdoc />
    public IReadOnlyList<CanOpenIndexRange> ClaimedRanges { get; }
    /// <inheritdoc />
    public CanOpenApplicationRequirements Requirements { get; }
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress>? OperationalTransmissionEntries => Array.Empty<CanOpenObjectAddress>();
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress> CommandEntries { get; private set; } = Array.Empty<CanOpenObjectAddress>();

    /// <summary>Latest published drive state.</summary>
    public Cia402State State => _state;
    /// <summary>Mode displayed by the drive.</summary>
    public Cia402Mode CurrentMode => _mode;
    /// <summary>Last controlword processed by the drive.</summary>
    public ushort LastControlWord => _control;

    private ICanOpenApplicationHost Host => Volatile.Read(ref _host) ?? throw new InvalidOperationException("Attach the drive first.");
    private ushort Index(Cia402ObjectDefinition obj) => CanOpenLogicalDeviceAddressing.Index(_axis, obj.Index);
    private int Pdo(int number) => CanOpenLogicalDeviceAddressing.PdoNumber(_axis, number);
    private bool Supports(Cia402Mode mode) => (_supported & Cia402Configuration.ModeBit(mode)) != 0;

    /// <inheritdoc />
    public IDisposable? Attach(ICanOpenApplicationHost host)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (Interlocked.CompareExchange(ref _attaching, 1, 0) != 0) throw new InvalidOperationException("Drive is already attached.");
        try
        {
            var od = host.ObjectDictionary;
            if (!_fromDescription && od.GetAddresses().Any(a => ClaimedRanges[0].Contains(a.Index) && a.Index != ClaimedRanges[0].Last))
                throw new ArgumentException("Profile objects already exist. Use Cia402Device.FromDescription.", "options");

            _machine.Start();
            _mode = _initialMode;
            DeclareObjects(od);
            if (Read(od, SupportedDriveModes) != _supported) throw new ArgumentException("6502h differs from the configured modes.", "options");
            if (Read(od, ControlWord) != 0) throw new ArgumentException("Initial controlword must be zero.", "options");
            ReadConfiguration(od);
            if (_fromDescription)
            {
                var type = od.TryReadUnsigned(ClaimedRanges[0].Last, 0, out var declared) ? declared
                    : _axis == 0 ? od.ReadUnsigned(0x1000, 0) : 0;
                if (type != 0 && (type >> 16) is not (0xFFFF or 0x0FFF)
                    && (type & 0x00FF_FFFF) != _configuration.DeviceType.Value)
                    throw new ArgumentException("Drive type or PDO set conflicts with the device description.", "options");
            }
            // All targets must retain their order relative to 6060h, even within one actor round.
            var commands = new[] { ControlWord, Mode, TargetPosition, TargetVelocity, TargetTorque, VlTargetVelocity, QuickStopOption };
            CommandEntries = commands.Where(d => od.ContainsIndex(Index(d))).Select(d => d.Entry().Address(_axis)).ToArray();
            host.SetDeviceType(_axis, _configuration.DeviceType);
            if (!_fromDescription) MapPdos(host);
            _state = _machine.State;
            Volatile.Write(ref _host, host);
            host.Post(() =>
            {
                _lastStep = host.Now;
                Publish();
            });
            return _process is null ? null : host.ArmPeriodic(_configuration.ProcessInterval, Step);
        }
        catch
        {
            Volatile.Write(ref _host, null);
            Volatile.Write(ref _attaching, 0);
            throw;
        }
    }

    private void DeclareObjects(ObjectDictionary od)
    {
        void Declare(Cia402ObjectDefinition obj, long value = 0, bool required = false, byte sub = 0)
        {
            var entry = obj.Entry(sub);
            ushort index = Index(obj);
            if (!_fromDescription)
            {
                od.AddRaw(index, sub, entry.DataType, entry.Encode(value), entry.Access, entry.PdoAccess != Cia402PdoAccess.None);
                return;
            }
            if (!od.TryGet(index, sub, out var existing))
            {
                if (required) throw new ArgumentException($"Missing {index:X4}h:{sub:X2}.", "options");
                return;
            }
            if (existing.DataType != entry.DataType || existing.Access != entry.Access)
                throw new ArgumentException($"Incorrect type or access at {index:X4}h:{sub:X2}.", "options");
        }

        bool pp = Supports(Cia402Mode.ProfilePosition);
        bool pv = Supports(Cia402Mode.ProfileVelocity);
        bool tq = Supports(Cia402Mode.ProfileTorque);
        bool vl = Supports(Cia402Mode.Velocity);
        bool hm = Supports(Cia402Mode.Homing);
        bool csp = Supports(Cia402Mode.CyclicSyncPosition);
        bool csv = Supports(Cia402Mode.CyclicSyncVelocity);
        bool cst = Supports(Cia402Mode.CyclicSyncTorque);
        bool multiple = (_supported & (_supported - 1)) != 0;

        Declare(ControlWord, required: true);
        Declare(StatusWord, (ushort)_machine.State | 0x200, true);
        Declare(ErrorCode);
        Declare(AbortConnectionOption, 1);
        Declare(QuickStopOption, 2);
        Declare(Mode, (sbyte)_initialMode, multiple);
        Declare(ModeDisplay, (sbyte)_initialMode, multiple);
        Declare(SupportedDriveModes, _supported, true);
        Declare(Cia402Objects.Version, 0x00040100); // 402-2 v5.0.0 Table 379 explicitly encodes 4.1.0.
        Declare(TargetPosition, 0, pp || csp);
        // CiA 402-2 v5.0.0, Tables 179 and 201 require both widths for pp, ip and csp.
        // This profile does not implement ip. Homing alone requires neither object.
        Declare(PositionActual, 0, pp || csp);
        Declare(PositionActual64, 0, pp || csp);
        Declare(TargetVelocity, 0, pv || csv);
        Declare(VelocityActual, 0, pv || csv);
        Declare(TargetTorque, 0, tq || cst);
        Declare(TorqueActual, 0, cst); // Table 258 requires 6077h for cst only.
        Declare(ProfileVelocity, 1, pp);
        Declare(ProfileAcceleration, 1, pp || pv);
        Declare(ProfileDeceleration, 1);
        Declare(QuickStopDeceleration, 1);
        Declare(TorqueSlope, 1, tq);
        Declare(HomeOffset);
        Declare(HomingMethod, 37, hm);
        Declare(HomingAcceleration, 1);
        Declare(PositionOffset);
        Declare(VelocityOffset);
        Declare(TorqueOffset);
        Declare(VlTargetVelocity, 0, vl);
        Declare(VlVelocityDemand, 0, vl);
        Declare(VlVelocityActual, 0, vl);
        Declare(DigitalInputs);

        void Pair(Cia402ObjectDefinition obj, long first, long second, bool required)
        {
            Declare(obj, 2, required);
            Declare(obj, first, required, 1);
            Declare(obj, second, required, 2);
        }
        Pair(VlVelocityLimits, 0, 32767, vl);
        Pair(VlAcceleration, 1, 1, vl);
        Pair(HomingSpeeds, 1, 1, hm);
        Pair(InterpolationPeriod, 1, -3, csp || csv || cst);
        Pair(DigitalOutputs, 0, uint.MaxValue, false);
    }

    private Dictionary<int, CanOpenTpdoDefault> TpdoDefaults()
    {
        var settings = new Dictionary<int, CanOpenTpdoDefault> { [Pdo(1)] = new(255, false) };
        if (!_configuration.TypeSpecificMapping)
        {
            for (int n = 2; n <= 8; n++) settings[Pdo(n)] = new(n is 2 or 7 ? (byte)255 : (byte)1, n == 8);
        }
        else if (_configuration.DriveType != Cia402DriveType.FrequencyConverter)
        {
            // §6.4.7-8: event timers are mandatory. TPDO 3 permits a manufacturer choice of type.
            settings[Pdo(2)] = settings[Pdo(3)] = new(255, false, 100);
            settings[Pdo(5)] = new(1, true);
        }
        return settings;
    }

    private void MapPdos(ICanOpenApplicationHost host)
    {
        PdoMapping Map(params Cia402Entry[] entries)
        {
            var mapping = new PdoMapping();
            foreach (var e in entries)
                mapping.Add(e.Address(_axis).Index, e.Subindex, (byte)(e.Encode(0).Length * 8));
            return mapping;
        }

        if (_configuration.TypeSpecificMapping)
        {
            if (_configuration.DriveType == Cia402DriveType.FrequencyConverter)
            {
                host.SetDefaultRpdo(Pdo(1), Map(ControlWord.Entry(), VlTargetVelocity.Entry()));
                host.SetDefaultTpdo(Pdo(1), Map(StatusWord.Entry(), VlVelocityActual.Entry()));
                return;
            }
            host.SetDefaultRpdo(Pdo(1), Map(ControlWord.Entry()));
            host.SetDefaultTpdo(Pdo(1), Map(StatusWord.Entry()));
            if (Supports(Cia402Mode.ProfilePosition))
            {
                host.SetDefaultRpdo(Pdo(2), Map(ControlWord.Entry(), TargetPosition.Entry()));
                host.SetDefaultTpdo(Pdo(2), Map(StatusWord.Entry(), PositionActual.Entry()));
                host.SetDefaultTpdo(Pdo(5), Map(PositionActual64.Entry()));
            }
            if (Supports(Cia402Mode.ProfileVelocity))
            {
                host.SetDefaultRpdo(Pdo(3), Map(ControlWord.Entry(), TargetVelocity.Entry()));
                host.SetDefaultTpdo(Pdo(3), Map(StatusWord.Entry(), VelocityActual.Entry()));
            }
            return;
        }

        // CiA 402-3 §6.2, Tables 6, 7 and 71. PDO 8 carries a broadcast request
        // in one direction and the entire 64-bit position in the other.
        var controls = new[] { Mode, TargetPosition, TargetVelocity, TargetTorque, VlTargetVelocity, DigitalOutputs, Mode };
        var actuals = new[] { ModeDisplay, PositionActual, VelocityActual, TorqueActual, VlVelocityActual, DigitalInputs };
        host.SetDefaultRpdo(Pdo(1), Map(ControlWord.Entry()));
        host.SetDefaultTpdo(Pdo(1), Map(StatusWord.Entry()));
        for (int i = 0; i < controls.Length; i++)
        {
            var obj = controls[i];
            host.SetDefaultRpdo(Pdo(i + 2), Map(ControlWord.Entry(), obj.Entry(obj == DigitalOutputs ? (byte)1 : (byte)0)));
        }
        for (int i = 0; i < actuals.Length; i++)
            host.SetDefaultTpdo(Pdo(i + 2), Map(StatusWord.Entry(), actuals[i].Entry()));
        host.SetDefaultTpdo(Pdo(8), Map(PositionActual64.Entry()));
    }

    private long Read(ObjectDictionary od, Cia402ObjectDefinition obj, long fallback = 0, byte sub = 0)
        => CanOpenProfileParameter.Read(od, Index(obj), sub, obj.Entry(sub).DataType, fallback);

    private bool ValidMode(long value) => value is >= 1 and <= 10 && value != 5 && Supports((Cia402Mode)value);

    private void ReadConfiguration(ObjectDictionary od)
    {
        _requestedPosition = Read(od, TargetPosition);
        _targetVelocity = Read(od, TargetVelocity);
        _targetTorque = Read(od, TargetTorque);
        _vlTargetVelocity = Read(od, VlTargetVelocity);
        var abortOption = Read(od, AbortConnectionOption, 1);
        _quickStopOption = (int)Read(od, QuickStopOption, 2);
        var mode = Read(od, Mode, (sbyte)_initialMode);
        if (mode == 0) mode = (sbyte)_initialMode;
        if (!ValidMode(mode) || abortOption is < 0 or > 3 || _quickStopOption is < 0 or > 8)
            throw new ArgumentException("Invalid drive mode or reaction option.", "options");
        _mode = (Cia402Mode)mode;
    }

    /// <inheritdoc />
    public OdWriteDecision ValidateWrite(ushort index, byte subindex, byte[] value, bool isOwnWrite)
    {
        if (isOwnWrite || Volatile.Read(ref _host) is not { } host) return OdWriteDecision.Accept;
        if (host.ObjectDictionary.TryGet(index, subindex, out var entry) && entry.Access == OdAccess.ReadOnly)
            return OdWriteDecision.Reject(SdoAbortCode.AttemptWriteReadOnly);
        if (subindex != 0) return OdWriteDecision.Accept;
        if (index == Index(Mode) && value.Length == 1 && value[0] != 0 && !ValidMode(value[0]))
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        if (value.Length == 2 && !ValidWord(index, CanOpenValueCodec.Decode(OdDataType.Unsigned16, value)))
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        return OdWriteDecision.Accept;
    }

    private bool ValidWord(ushort index, long word)
    {
        if (index == Index(ControlWord)) return (word & 0x0400) == 0; // Bit 10 is reserved.
        if (index == Index(QuickStopOption)) return word <= 8;
        if (index == Index(AbortConnectionOption)) return word <= 3;
        return true;
    }
}
