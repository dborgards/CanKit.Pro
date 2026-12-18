using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Sdo;
using static CanKit.Pro.CANopen.Cia402.Cia402Objects;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>A signal decoded from the peer's mapping. Unknown signals retain their raw bits.</summary>
public readonly record struct Cia402PdoValue(ushort Index, byte Subindex, Cia402ObjectDefinition? Definition, long Value);

/// <summary>Core observation diagnostics and decoded signals in mapping order.</summary>
public readonly record struct Cia402Observation(ForeignPdoObserveResult Result, IReadOnlyList<Cia402PdoValue> Values);

/// <summary>Access to one remote axis. Bind its EDS or DCF to the tool node before SDO access.
/// Serialize commands on the peer. Enable never clears a fault or resumes a quick stop.</summary>
public sealed class Cia402Peer : ICanOpenProfilePeer
{
    private readonly ICanOpenNode _node;
    private readonly Cia402Profile _profile;

    internal Cia402Peer(Cia402Profile profile, ICanOpenNode node, byte peerNodeId, CanOpenLogicalDevice logicalDevice)
    {
        _profile = profile;
        _node = node;
        PeerNodeId = peerNodeId;
        LogicalDevice = logicalDevice;
    }

    /// <inheritdoc />
    public ICanOpenProfile Profile => _profile;
    /// <inheritdoc />
    public byte PeerNodeId { get; }
    /// <inheritdoc />
    public CanOpenLogicalDevice LogicalDevice { get; }

    /// <summary>Drive type when the individual device type identifies one.</summary>
    public Cia402DriveType? DriveType => (LogicalDevice.DeviceType.AdditionalInformation & 0xBF) switch
    {
        1 => Cia402DriveType.FrequencyConverter,
        2 => Cia402DriveType.ServoDrive,
        4 => Cia402DriveType.StepperMotor,
        _ => null,
    };

    /// <summary>True for the type-specific PDO set, false for generic, null for a module marker.</summary>
    public bool? TypeSpecificMapping => LogicalDevice.DeviceType.AdditionalInformation is 0xFFFF or 0x0FFF
        ? null : (LogicalDevice.DeviceType.AdditionalInformation & 0x40) != 0;

    private ushort Shift(ushort index) => CanOpenLogicalDeviceAddressing.Index(LogicalDevice.Index, index);

    /// <summary>Uploads the raw field, including variable-length identification strings.</summary>
    public Task<byte[]> ReadRawAsync(Cia402ObjectDefinition definition, byte subindex = 0, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        if (definition.Entry(subindex).Access == OdAccess.WriteOnly) throw new ArgumentException("Write-only field.", nameof(definition));
        return _node.SdoUploadAsync(PeerNodeId, Shift(definition.Index), subindex, SdoTransferMode.Auto, cancellationToken);
    }

    /// <summary>Reads an integer field with exact width and sign extension.</summary>
    public async Task<long> ReadAsync(Cia402ObjectDefinition definition, byte subindex = 0, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        var entry = definition.Entry(subindex);
        if (entry.DataType == OdDataType.VisibleString) throw new NotSupportedException("Use ReadRawAsync for a string.");
        var raw = await ReadRawAsync(definition, subindex, cancellationToken).ConfigureAwait(false);
        return CanOpenValueCodec.Decode(entry.DataType, raw);
    }

    /// <summary>Downloads a writable integer field after checking its range.</summary>
    public Task WriteAsync(Cia402ObjectDefinition definition, long value, byte subindex = 0, CancellationToken cancellationToken = default)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        var entry = definition.Entry(subindex);
        if (entry.Access == OdAccess.ReadOnly) throw new ArgumentException("Read-only field.", nameof(definition));
        return _node.SdoDownloadAsync(PeerNodeId, Shift(entry.Index), subindex, entry.Encode(value), SdoTransferMode.Auto, cancellationToken);
    }

    /// <summary>Reads 6041h.</summary>
    public async Task<Cia402Status> ReadStatusAsync(CancellationToken cancellationToken = default)
        => new((ushort)await ReadAsync(StatusWord, 0, cancellationToken).ConfigureAwait(false));

    /// <summary>Writes 6040h, including mode-specific flags.</summary>
    public Task WriteControlWordAsync(ushort word, CancellationToken cancellationToken = default)
        => WriteAsync(ControlWord, word, 0, cancellationToken);

    /// <summary>Reads the active mode from 6061h.</summary>
    public async Task<Cia402Mode> ReadModeAsync(CancellationToken cancellationToken = default)
        => (Cia402Mode)await ReadAsync(ModeDisplay, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>Requests a standard mode. Read the display to confirm the change.</summary>
    public Task WriteModeAsync(Cia402Mode mode, CancellationToken cancellationToken = default)
    {
        if (mode != Cia402Mode.None) _ = Cia402Configuration.ModeBit(mode);
        return WriteAsync(Mode, (sbyte)mode, 0, cancellationToken);
    }

    /// <summary>Reads the drive capabilities from 6502h.</summary>
    public async Task<uint> ReadSupportedModesAsync(CancellationToken cancellationToken = default)
        => (uint)await ReadAsync(SupportedDriveModes, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>Reads the last drive error code from 603Fh.</summary>
    public async Task<ushort> ReadErrorCodeAsync(CancellationToken cancellationToken = default)
        => (ushort)await ReadAsync(ErrorCode, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>Writes the target position. Profile position also requires a new set-point edge.</summary>
    public Task WriteTargetPositionAsync(int position, CancellationToken cancellationToken = default)
        => WriteAsync(TargetPosition, position, 0, cancellationToken);

    /// <summary>Writes the target velocity for pv or csv.</summary>
    public Task WriteTargetVelocityAsync(int velocity, CancellationToken cancellationToken = default)
        => WriteAsync(TargetVelocity, velocity, 0, cancellationToken);

    /// <summary>Writes the target torque.</summary>
    public Task WriteTargetTorqueAsync(short torque, CancellationToken cancellationToken = default)
        => WriteAsync(TargetTorque, torque, 0, cancellationToken);

    /// <summary>Reads 6064h.</summary>
    public async Task<int> ReadPositionAsync(CancellationToken cancellationToken = default)
        => (int)await ReadAsync(PositionActual, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>Reads 606Ch.</summary>
    public async Task<int> ReadVelocityAsync(CancellationToken cancellationToken = default)
        => (int)await ReadAsync(VelocityActual, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>Reads 6077h.</summary>
    public async Task<short> ReadTorqueAsync(CancellationToken cancellationToken = default)
        => (short)await ReadAsync(TorqueActual, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>Walks through shutdown, switch on and enable operation, confirming each step.</summary>
    public async Task EnableAsync(CancellationToken cancellationToken = default)
    {
        var state = await WaitAsync(s => s != Cia402State.NotReadyToSwitchOn, cancellationToken).ConfigureAwait(false);
        if (state == Cia402State.SwitchOnDisabled)
            state = await CommandAsync(Cia402ControlWord.Shutdown, Cia402State.ReadyToSwitchOn, cancellationToken).ConfigureAwait(false);
        if (state == Cia402State.ReadyToSwitchOn)
            state = await CommandAsync(Cia402ControlWord.SwitchOn, Cia402State.SwitchedOn, cancellationToken).ConfigureAwait(false);
        if (state == Cia402State.SwitchedOn)
            state = await CommandAsync(Cia402ControlWord.EnableOperation, Cia402State.OperationEnabled, cancellationToken).ConfigureAwait(false);
        if (state != Cia402State.OperationEnabled) throw new InvalidOperationException($"Cannot enable drive from {state}.");
    }

    /// <summary>Disables voltage and waits for switch on disabled.</summary>
    public async Task DisableAsync(CancellationToken cancellationToken = default)
        => await CommandAsync(Cia402ControlWord.DisableVoltage, Cia402State.SwitchOnDisabled, cancellationToken).ConfigureAwait(false);

    /// <summary>Requests quick stop. Depending on 605Ah the drive may remain in quick stop active.</summary>
    public async Task QuickStopAsync(CancellationToken cancellationToken = default)
    {
        await WriteControlWordAsync(Cia402ControlWord.QuickStop, cancellationToken).ConfigureAwait(false);
        await WaitAsync(s => s is Cia402State.QuickStopActive or Cia402State.SwitchOnDisabled, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Issues a deliberate low-high-low reset pulse only in Fault, then checks the result.</summary>
    public async Task ResetFaultAsync(CancellationToken cancellationToken = default)
    {
        var state = await WaitAsync(s => s != Cia402State.FaultReactionActive, cancellationToken).ConfigureAwait(false);
        if (state != Cia402State.Fault) throw new InvalidOperationException($"Cannot reset a drive in {state}.");
        await WriteControlWordAsync(0, cancellationToken).ConfigureAwait(false);
        await WriteControlWordAsync(Cia402ControlWord.FaultReset, cancellationToken).ConfigureAwait(false);
        await WriteControlWordAsync(0, cancellationToken).ConfigureAwait(false);
        await WaitAsync(s => s == Cia402State.SwitchOnDisabled, cancellationToken, resetting: true).ConfigureAwait(false);
    }

    private async Task<Cia402State> CommandAsync(ushort word, Cia402State target, CancellationToken token)
    {
        await WriteControlWordAsync(word, token).ConfigureAwait(false);
        return await WaitAsync(s => s == target, token).ConfigureAwait(false);
    }

    private async Task<Cia402State> WaitAsync(Func<Cia402State, bool> done, CancellationToken token, bool resetting = false)
    {
        Cia402State state = default;
        for (int i = 0; i < _profile.StatusReads; i++)
        {
            token.ThrowIfCancellationRequested();
            if (i > 0 && _profile.StatusPause > TimeSpan.Zero)
            {
                var delay = _node is ICanOpenPeerClock clock
                    ? clock.DelayAsync(_profile.StatusPause, token) : Task.Delay(_profile.StatusPause, token);
                await delay.ConfigureAwait(false);
            }
            var status = await ReadStatusAsync(token).ConfigureAwait(false);
            state = status.State;
            if (!status.Remote && state != Cia402State.NotReadyToSwitchOn)
                throw new InvalidOperationException("The drive is under local control.");
            if (done(state)) return state;
            if (!resetting && state == Cia402State.Fault) throw new InvalidOperationException("The drive entered Fault.");
        }
        throw new TimeoutException($"Drive {PeerNodeId}, axis {LogicalDevice.Index} still reports {state} after {_profile.StatusReads} reads.");
    }

    /// <summary>Interprets the actual PDO mapping, retaining unrecognised and other-axis fields.</summary>
    public Cia402PdoValue[] Interpret(IReadOnlyList<ForeignPdoSignal> signals)
    {
        if (signals is null) throw new ArgumentNullException(nameof(signals));
        var result = new Cia402PdoValue[signals.Count];
        var range = CanOpenIndexRange.ForLogicalDevice(LogicalDevice.Index);
        for (int i = 0; i < result.Length; i++)
        {
            var signal = signals[i];
            if (signal.PeerNodeId != PeerNodeId) throw new ArgumentException("Wrong peer.", nameof(signals));
            Cia402ObjectDefinition? definition = null;
            bool signed = false;
            if (range.Contains(signal.Index) && TryGet((ushort)(signal.Index - range.First + 0x6000), out var known)
                && signal.SubIndex <= known.HighestSubindex)
            {
                definition = known;
                signed = CanOpenValueCodec.IsSigned(known.Entry(signal.SubIndex).DataType);
            }
            result[i] = new(signal.Index, signal.SubIndex, definition, CanOpenValueCodec.DecodeBits(signal.Value, signal.BitLength, signed));
        }
        return result;
    }

    /// <summary>Resolves the live mapping through the core observer with its usual description fallback.</summary>
    public async Task<Cia402Observation> ObserveAsync(uint cobId, ReadOnlyMemory<byte> payload,
        CanOpenDeviceDescription description, CancellationToken cancellationToken = default)
    {
        var sink = new Sink();
        var result = await _node.ObserveForeignPdoAsync(PeerNodeId, cobId, payload, description, sink, cancellationToken).ConfigureAwait(false);
        return new Cia402Observation(result, Interpret(sink.Signals));
    }

    private sealed class Sink : IForeignPdoSink
    {
        internal List<ForeignPdoSignal> Signals { get; } = new();
        public void Write(ForeignPdoSignal signal) => Signals.Add(signal);
    }
}
