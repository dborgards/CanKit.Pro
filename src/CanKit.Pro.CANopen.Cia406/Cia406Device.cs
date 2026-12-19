using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;

namespace CanKit.Pro.CANopen.Cia406;

/// <summary>One local CiA 406-B encoder on a CANopen CC node.</summary>
public sealed class Cia406Device : ICanOpenApplication
{
    private readonly Cia406Configuration _config;
    private readonly bool _adopt;
    private ICanOpenApplicationHost? _host;
    private Cia406Process? _process;
    private int _attached;
    private bool _fault;

    /// <summary>Creates a device with a generated dictionary and 406-C default TPDOs.</summary>
    public Cia406Device(Cia406Configuration configuration) : this(configuration, false) { }

    private Cia406Device(Cia406Configuration configuration, bool adopt)
    {
        _config = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _adopt = adopt;
        var pdos = configuration.DefaultPdos;
        ClaimedRanges = Array.AsReadOnly(new[] { CanOpenIndexRange.ForLogicalDevice(configuration.LogicalDevice) });
        Requirements = new CanOpenApplicationRequirements
        {
            PdoCount = pdos.Max(p => p.Number),
            TpdoDefaults = pdos.ToDictionary(p => p.Number, p => new CanOpenTpdoDefault(p.TransmissionType, false)),
            ErrorBehavior = configuration.UseNodeErrorBehavior ? null : new CanOpenErrorBehaviorLayout
            {
                CommunicationErrorDefault = 1,
                AdditionalClasses = new[] { new CanOpenErrorClass("CiA406.InternalDeviceError", 0) },
            },
        };
    }

    /// <summary>Adopts matching EDS/DCF entries, including their initial values and PDO configuration.
    /// A local device cannot advertise SRDO mapping. Use <see cref="Cia406Profile"/> to observe a Safety peer.</summary>
    public static Cia406Device FromDescription(Cia406Configuration configuration) => new(configuration, true);

    /// <summary>Adds this encoder and reserves its logical device's TPDO slots.
    /// A generated C3 device enables LSS unless the caller supplied explicit LSS options.</summary>
    public static CanOpenNodeOptions AddTo(CanOpenNodeOptions options, Cia406Device device)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (device is null) throw new ArgumentNullException(nameof(device));
        if (device._config.Class == Cia406Class.C3 && !device._adopt && options.Lss == null)
            options = options.WithLss(new LssSlaveOptions());
        return options.WithApplication(device).WithErrorBehavior(true)
            .With(pdoCount: Math.Max(options.PdoCount, device.Requirements.PdoCount));
    }

    /// <inheritdoc />
    public string Name => "CiA 406";
    /// <inheritdoc />
    public IReadOnlyList<CanOpenIndexRange> ClaimedRanges { get; }
    /// <inheritdoc />
    public CanOpenApplicationRequirements Requirements { get; }
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress>? OperationalTransmissionEntries => null;
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress> CommandEntries => _process?.Commands ?? Array.Empty<CanOpenObjectAddress>();

    private ICanOpenApplicationHost Host => Volatile.Read(ref _host) ?? throw new InvalidOperationException("Attach the encoder first.");
    private Cia406Process Process => _process ?? throw new InvalidOperationException("Attach the encoder first.");

    /// <inheritdoc />
    public IDisposable? Attach(ICanOpenApplicationHost host)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (Interlocked.Exchange(ref _attached, 1) != 0) throw new InvalidOperationException("An encoder attaches once.");
        try
        {
            var od = host.ObjectDictionary;
            var range = ClaimedRanges[0];
            var type = _config.DeviceType;
            if (_adopt)
            {
                uint declared = od.TryReadUnsigned(range.Last, 0, out uint word) ? word
                    : _config.LogicalDevice == 0 ? od.ReadUnsigned(0x1000, 0) : 0;
                if (declared != 0 && (declared >> 16) != 0xFFFF)
                {
                    if ((declared & 0x00FF_FFFF) != type.Value || !Cia406Profile.ValidMapping(declared >> 24))
                        throw new ArgumentException("Encoder type or mapping conflicts with the description.");
                    if ((declared & 0x3800_0000u) != 0)
                        throw new ArgumentException("Local encoders cannot produce SRDOs. Use Cia406Profile to observe a Safety peer.");
                    type = new CanOpenDeviceType(declared);
                }
            }
            else if (od.GetAddresses().Any(a => range.Contains(a.Index) && a.Index != range.Last))
                throw new ArgumentException("Use FromDescription to adopt declared profile entries.");

            if (_config.Class == Cia406Class.C3)
            {
                for (byte sub = 1; sub <= 4; sub++)
                    if (!od.TryGet(0x1018, sub, out _)) od.AddU32(0x1018, sub, 0, OdAccess.ReadOnly, false);
                od.AddU8(0x1018, 0, 4, OdAccess.ReadOnly, false);
            }
            _process = new Cia406Process(_config, od, host.WriteOwn, _adopt);
            host.SetDeviceType(_config.LogicalDevice, type);
            if (!_adopt)
            {
                foreach (var pdo in _config.DefaultPdos)
                {
                    var mapping = new PdoMapping();
                    mapping.Add(pdo.Index, pdo.Subindex, pdo.Bits);
                    host.SetDefaultTpdo(pdo.Number, mapping);
                }
            }
            Volatile.Write(ref _host, host);
            host.Post(() => { Process.Refresh(); Notify(); });
            return null;
        }
        catch
        {
            Volatile.Write(ref _host, null);
            _process = null;
            Volatile.Write(ref _attached, 0);
            throw;
        }
    }

    /// <summary>Posts one physical sample in counts. Channels start at one. A missing wide
    /// sample uses the same count for both resolutions.</summary>
    public void SetMeasurement(int raw, byte channel = 1, long? highResolution = null)
    {
        Cia406Process.CheckSample(_config, raw, channel, highResolution);
        Host.Post(() => { Process.Measure(raw, channel, highResolution); Notify(); });
    }

    /// <summary>Reports a sensor fault or the result of the commissioning self-test.</summary>
    public void SetSensorDefect(bool active, bool commissioning = false)
        => Host.Post(() => { Process.SetDefect(active, commissioning); Notify(); });

    /// <inheritdoc />
    public OdWriteDecision ValidateWrite(ushort index, byte subindex, byte[] value, bool isOwnWrite)
        => isOwnWrite ? OdWriteDecision.Accept : Process.Validate(index, subindex, value);

    /// <inheritdoc />
    public void OnCommandWritten(CanOpenObjectAddress entry, byte[] value, CanOpenWriteSource source)
    {
        Process.Apply(entry, value);
        Notify();
    }

    private void Notify()
    {
        if (Process.Changed.Count > 0) Host.RequestTransmission(Process.Changed);
        if (_fault == Process.Fault) return;
        _fault = Process.Fault;
        ushort code = _config.ErrorCode;
        if (!_fault) Host.ClearError(code);
        else
        {
            Host.RaiseError(code, 0x20);
            if (!_config.UseNodeErrorBehavior && Host.ErrorBehaviorTarget(2) is { } target) Host.RequestNmtState(target);
        }
    }

    /// <inheritdoc />
    public void OnReset(NmtCommand command)
    {
        if (command == NmtCommand.ResetNode) Process.Reset();
        _fault = false;
        Process.Refresh();
        Notify();
    }

    /// <inheritdoc />
    public void OnEntriesWritten(IReadOnlyList<CanOpenWrittenEntry> entries) { }
    /// <inheritdoc />
    public void OnRpdoReceived(int pdoNumber) { }
    /// <inheritdoc />
    public void OnNmtStateChanged(NmtState previous, NmtState current) { }
    /// <inheritdoc />
    public void OnCommunicationFailureChanged(bool active) { }
}
