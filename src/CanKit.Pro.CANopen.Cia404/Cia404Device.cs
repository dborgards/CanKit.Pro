using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using static CanKit.Pro.CANopen.Cia404.Cia404Blocks;

namespace CanKit.Pro.CANopen.Cia404;

/// <summary>CiA 404 measuring device. Attach one instance to a node. Inputs and
/// controller samples are applied on the node actor in submission order.</summary>
public sealed partial class Cia404Device : ICanOpenApplication
{
    private readonly Cia404Configuration _config;
    private readonly int _bank;
    private readonly double _minimum;
    private readonly double _maximum;
    private readonly ChannelState[] _channels;
    private readonly List<CanOpenObjectAddress> _changed = new();
    private readonly Dictionary<ushort, (byte ErrorClass, HashSet<int> Causes)> _errors = new();
    private ICanOpenApplicationHost? _host;
    private bool _fromDescription;
    private bool _fault;
    private int _attached;

    private sealed class ChannelState
    {
        internal double Field;
        internal bool SensorFault;
        internal bool Changed;
        internal byte Digital;
        internal volatile byte Output;
        internal double AnalogOutput;
        internal double Integral;
        internal double? PreviousError;
        internal byte Control;
        internal readonly AlarmState[] Alarms;
        internal TimeSpan? Snapshot;
        internal int Active, Groups, Members, Inactive;
        internal readonly double[] LastEvent = new double[3];
        internal readonly int[] LimitState = new int[3];

        internal ChannelState(int alarms) => Alarms = new AlarmState[alarms];
    }

    /// <summary>Configures a simulated measuring device.</summary>
    public Cia404Device(Cia404Configuration configuration)
    {
        _config = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _config.Validate();
        (_bank, _minimum, _maximum) = Cia404Codec.Layout(_config.ValueType);
        _channels = Enumerable.Range(0, _config.Channels + 1)
            .Select(_ => new ChannelState(_config.Has(Alarm) ? _config.AlarmsPerChannel : 0)).ToArray();
    }

    /// <summary>Use the EDS/DCF entries and mappings instead of generating them.</summary>
    public static Cia404Device FromDescription(Cia404Configuration configuration)
        => new(configuration) { _fromDescription = true };

    /// <summary>Adds the application and reserves the profile's communication resources.</summary>
    public static CanOpenNodeOptions AddTo(CanOpenNodeOptions options, Cia404Device device)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (device is null) throw new ArgumentNullException(nameof(device));
        var configured = options.WithApplication(device).WithErrorBehavior(true);
        return configured.PdoCount >= device.Requirements.PdoCount ? configured : configured.With(pdoCount: device.Requirements.PdoCount);
    }

    /// <inheritdoc />
    public string Name => "CiA 404";
    /// <inheritdoc />
    public IReadOnlyList<CanOpenIndexRange> ClaimedRanges { get; } =
        Array.AsReadOnly(new[] { new CanOpenIndexRange(0x6000, 0x9FFF) });
    /// <inheritdoc />
    public CanOpenApplicationRequirements Requirements { get; } = new()
    {
        PdoCount = 5,
        DisableDefaultRpdos = true,
        CommunicationFailureMonitoring = true,
        ErrorBehavior = new CanOpenErrorBehaviorLayout
        {
            AdditionalClasses = new CanOpenErrorClass[]
            {
                new("CiA404.DigitalInput", 0), new("CiA404.AnalogInput", 0),
                new("CiA404.DigitalOutput", 0), new("CiA404.AnalogOutput", 0),
                new("CiA404.Controller", 0), new("CiA404.Alarm", 0),
            },
        },
    };

    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress>? OperationalTransmissionEntries => null;
    /// <inheritdoc />
    public IReadOnlyList<CanOpenObjectAddress> CommandEntries { get; private set; } = Array.Empty<CanOpenObjectAddress>();

    private ICanOpenApplicationHost Host => Volatile.Read(ref _host) ?? throw new InvalidOperationException("Attach the device first.");
    private ushort X(int offset) => (ushort)(_bank + offset);

    private ChannelState Channel(byte channel, Cia404Blocks block)
    {
        if (channel == 0 || channel > _config.Channels) throw new ArgumentOutOfRangeException(nameof(channel));
        if (!_config.Has(block)) throw new InvalidOperationException($"Block {block} is not configured.");
        return _channels[channel];
    }

    /// <inheritdoc />
    public IDisposable? Attach(ICanOpenApplicationHost host)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (Interlocked.CompareExchange(ref _attached, 1, 0) != 0) throw new InvalidOperationException("Device is already attached.");
        try
        {
            var od = host.ObjectDictionary;
            if (!_fromDescription && od.GetAddresses().Any(a => ClaimedRanges[0].Contains(a.Index)))
                throw new ArgumentException("Use FromDescription with an existing dictionary.", "options");
            if (_fromDescription && od.TryReadUnsigned(0x1000, 0, out uint word)
                && (word & 0x7FFFFFFF) != (_config.DeviceType.Value & 0x7FFFFFFF))
                throw new ArgumentException("The device type conflicts with the configured blocks or function.", "options");
            Declare(od);
            host.SetDeviceType(0, _config.DeviceType);
            if (!_fromDescription) MapPdos(host);
            Volatile.Write(ref _host, host);
            host.Post(Initialize);
            return null;
        }
        catch
        {
            Volatile.Write(ref _host, null);
            Volatile.Write(ref _attached, 0);
            throw;
        }
    }

    private void MapPdos(ICanOpenApplicationHost host)
    {
        void Map(int number, bool transmit, params ushort[] indices)
        {
            var map = new PdoMapping();
            foreach (ushort index in indices)
            {
                var obj = Cia404Objects.Get(index);
                byte sub = obj.IsArray ? (byte)1 : (byte)0;
                if (!host.ObjectDictionary.TryGet(index, sub, out var entry)) continue;
                map.Add(index, sub, (byte)(entry.Size * 8));
            }
            if (map.TotalBits == 0) return;
            if (transmit) host.SetDefaultTpdo(number, map, enabled: false);
            else host.SetDefaultRpdo(number, map);
        }

        if (_config.Has(AnalogInput)) Map(1, true, X(0x130), 0x6150, 0x6600);
        Map(2, true, 0x6410, X(0x400), 0x6427);
        Map(3, true, 0x6600, 0x6601, 0x6603);
        Map(4, true, 0x6000);
        Map(1, false, X(0xF50), 0x6F52);
        Map(2, false, X(0x402), 0x6412, 0x6425);
        Map(3, false, X(0xF51), 0x6F53);
        Map(4, false, 0x6200, X(0x300));
        Map(5, false, 0x6160, 0x6425);
    }

    private double Read(ushort index, byte sub, double fallback = 0)
        => Read(Host.ObjectDictionary, index, sub, fallback);

    private static double Read(ObjectDictionary od, ushort index, byte sub, double fallback = 0)
        => od.TryGet(index, sub, out var entry)
            ? Cia404Codec.Decode(entry.DataType, entry.GetRawValue()) : fallback;

    private bool ReadFlag(ushort index, byte sub, bool fallback = false)
        => Host.ObjectDictionary.TryGet(index, sub, out var entry) ? entry.GetRawValue()[0] != 0 : fallback;

    private void Put(ushort index, byte sub, double value, bool trigger = true)
    {
        if (!Host.ObjectDictionary.TryGet(index, sub, out var entry)) return;
        var raw = Cia404Codec.Encode(entry.DataType, value);
        if (entry.GetRawValue().AsSpan().SequenceEqual(raw)) return;
        Host.WriteOwn(index, sub, raw);
        if (trigger && entry.PdoMappable) _changed.Add(new(index, sub));
    }

    private void Flush()
    {
        if (_changed.Count == 0) return;
        Host.RequestTransmission(_changed);
        _changed.Clear();
    }

    private void Initialize()
    {
        for (byte c = 1; c <= _config.Channels; c++)
        {
            var state = _channels[c];
            if (_config.Has(Controller)) state.Control = ControlBits(c);
            if (_config.Has(AnalogInput)) Measure(c);
            if (_config.Has(DigitalInput)) UpdateDigitalInput(c);
            if (_config.Has(Controller)) Regulate(c);
            if (_config.Has(Alarm)) Evaluate(c);
            ApplyOutputs(c);
        }
        Flush();
    }

    /// <inheritdoc />
    public void OnEntriesWritten(IReadOnlyList<CanOpenWrittenEntry> entries)
    {
        foreach (var group in entries.Where(e => UsesIndex(e.Address.Index)).GroupBy(e => e.Address.Subindex))
        {
            byte c = group.Key;
            if (c == 0 || c > _config.Channels) continue;
            bool input = false, controller = false, alarm = false;
            var outputs = None;
            foreach (int offset in group.Select(e => e.Address.Index & 0xFFF))
            {
                switch (offset >> 8)
                {
                    case 0:
                        if (_config.Has(DigitalInput)) UpdateDigitalInput(c);
                        break;
                    case 1:
                        input = true;
                        if (offset is >= 0x110 and <= 0x127 or 0x138 or >= 0x1A0 and <= 0x1A2 or 0x1B0 or 0x1B1)
                            _channels[c].Changed = true;
                        break;
                    case 2: outputs |= DigitalOutput; break;
                    case 3: outputs |= AnalogOutput; break;
                    case 4: controller = true; break;
                    case 5:
                    case 6:
                    case 15: alarm = true; break;
                }
            }
            if (input && _config.Has(AnalogInput)) Measure(c);
            if (controller && _config.Has(Controller)) Regulate(c);
            if ((input || alarm || controller) && _config.Has(Alarm)) Evaluate(c);
            if (outputs != None) ApplyOutputs(c, outputs);
        }
        Flush();
    }

    /// <inheritdoc />
    public void OnCommandWritten(CanOpenObjectAddress entry, byte[] value, CanOpenWriteSource source)
    {
        byte c = entry.Subindex;
        ushort index = entry.Index;
        if (index is 0x6125 or 0x6139 or 0x6160) InputCommand(c, index, value[0]);
        else if (index == 0x6325) ZeroOutput(c);
        else if (index == X(0x330))
        {
            if (_fault || !ReadFlag(0x6312, c, fallback: true)) Put(index, c, _channels[c].AnalogOutput);
            else SetOutput(c, Cia404Codec.Decode(_config.ValueType, value));
        }
        else if (index is 0x6420 or 0x6421 or 0x6422 or 0x6425) ControllerCommand(c, index, value[0]);
        else if (value[0] != 0) AlarmCommand(c, index, value[0]);
        Flush();
    }

    /// <inheritdoc />
    public void OnRpdoReceived(int pdoNumber) { }

    /// <inheritdoc />
    public void OnNmtStateChanged(NmtState previous, NmtState current)
    {
        UpdateFault();
        // The host ignores state requests during OnReset. Reapply 1029h for causes
        // still present after boot-up, without raising a second EMCY.
        if (previous != NmtState.Initializing) return;
        foreach (var error in _errors.Values.Where(e => e.Causes.Count > 0))
            ApplyErrorBehavior(error.ErrorClass);
    }

    /// <inheritdoc />
    public void OnCommunicationFailureChanged(bool active) => UpdateFault();

    private void UpdateFault()
    {
        bool fault = Host.CommunicationFailureActive || Host.State == NmtState.Stopped;
        if (_fault == fault) return;
        _fault = fault;
        for (byte c = 1; c <= _config.Channels; c++)
        {
            ApplyOutputs(c);
            if (_config.Has(Controller)) Regulate(c);
        }
        Flush();
    }

    /// <inheritdoc />
    public void OnReset(NmtCommand command)
    {
        _errors.Clear();
        _changed.Clear();
        for (byte c = 1; c <= _config.Channels; c++)
        {
            var state = _channels[c];
            if (command == NmtCommand.ResetNode)
            {
                state.Changed = false;
                state.Integral = 0;
                state.PreviousError = null;
                state.Snapshot = null;
                Array.Clear(state.Alarms, 0, state.Alarms.Length);
                Array.Clear(state.LimitState, 0, 3);
                Array.Clear(state.LastEvent, 0, 3);
            }
        }
        Initialize();
    }

    // The host tracks one active error per code. A second channel must not clear the first.
    private void Error(ushort code, byte c, bool active, byte errorClass, byte detail = 0)
    {
        if (!_errors.TryGetValue(code, out var error)) _errors[code] = error = (errorClass, new HashSet<int>());
        var causes = error.Causes;
        int key = c * 256 + detail;
        if (!active)
        {
            if (causes.Remove(key) && causes.Count == 0) Host.ClearError(code);
            return;
        }
        if (!causes.Add(key)) return;
        Host.RaiseError(code, 1, new byte[] { c, detail });
        ApplyErrorBehavior(errorClass);
    }

    private void ApplyErrorBehavior(byte errorClass)
    {
        if (errorClass != 0 && Host.ErrorBehaviorTarget(errorClass) is { } target) Host.RequestNmtState(target);
    }
}
