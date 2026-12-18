using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Nmt;
using static CanKit.Pro.CANopen.Cia402.Cia402Objects;

namespace CanKit.Pro.CANopen.Cia402;

public sealed partial class Cia402Device
{
    private Cia402Feedback _feedback;
    private TimeSpan _lastStep;
    private long _position;
    private long _requestedPosition;
    private bool _acknowledged;
    private bool _modeChanged;
    private bool _homingStarted;

    /// <summary>Provides actual values from the application on the node actor.</summary>
    public void SetFeedback(Cia402Feedback feedback) => Host.Post(() => UpdateFeedback(feedback));

    private void UpdateFeedback(Cia402Feedback feedback)
    {
        _feedback = feedback;
        if (_machine.State == Cia402State.QuickStopActive && feedback.Velocity == 0)
            _machine.CompleteReaction(_quickStopOption);
        Publish();
    }

    /// <summary>Raises an internal drive error, records its code and requests an EMCY.
    /// The device-profile bit is set in addition to the supplied error categories.</summary>
    public void ReportFault(ushort errorCode, byte errorRegisterBits = 0)
    {
        if (errorCode == 0) throw new ArgumentOutOfRangeException(nameof(errorCode));
        if ((errorRegisterBits & 0x40) != 0) throw new ArgumentOutOfRangeException(nameof(errorRegisterBits));
        Host.Post(() =>
        {
            if (_faults.ContainsKey(errorCode)) return;
            var bits = (byte)(errorRegisterBits | 0x20);
            _faults.Add(errorCode, bits);
            _lastError = errorCode;
            Host.RaiseError(errorCode, bits);
            EnterFault();
        });
    }

    /// <summary>Ends one active cause. A separate rising edge on bit 7 is needed to leave Fault.</summary>
    public void ClearFaultCause(ushort errorCode) => Host.Post(() =>
    {
        if (_faults.Remove(errorCode)) Host.ClearError(errorCode);
    });

    private void EnterFault()
    {
        _machine.BeginFault();
        ResetMotion();
        Publish();
        _machine.CompleteReaction(_quickStopOption);
        Publish();
        ApplyErrorBehavior();
    }

    private void ApplyErrorBehavior()
    {
        if (_configuration.UseNodeErrorBehavior) return;
        _pendingErrorBehavior = Host.State == NmtState.Initializing;
        if (!_pendingErrorBehavior && Host.ErrorBehaviorTarget(2) is { } target) Host.RequestNmtState(target);
    }

    /// <inheritdoc />
    public void OnCommandWritten(CanOpenObjectAddress entry, byte[] value, CanOpenWriteSource source)
    {
        if (entry.Index == Index(ControlWord))
        {
            // The command queue can drain after a stop and even after a subsequent start.
            // Only 6007h option zero leaves the earlier controlword effective.
            if (source.TriggerOvertaken && _discardOvertakenCommands) return;
            // The RPDO trigger commits last. Never read a later frame's target from the dictionary.
            Apply((ushort)CanOpenValueCodec.Decode(OdDataType.Unsigned16, value));
            return;
        }
        if (entry.Index == Index(TargetPosition))
        {
            _requestedPosition = CanOpenValueCodec.Decode(OdDataType.Integer32, value);
            return;
        }
        if (entry.Index == Index(Mode))
        {
            if (value[0] == 0 || value[0] == (byte)_mode) return;
            _mode = (Cia402Mode)value[0];
            ResetMotion();
            _modeChanged = true;
            Publish();
            return;
        }
        if (entry.Index == Index(QuickStopOption))
            _quickStopOption = (int)CanOpenValueCodec.Decode(OdDataType.Integer16, value);
    }

    private void Apply(ushort word)
    {
        bool cause = _faults.Count != 0 || _communicationFault;
        bool rising = (_control & 0x10) == 0 && (word & 0x10) != 0;
        var before = _machine.State;
        _machine.Apply(word, cause, _quickStopOption);
        _control = word;
        if (_machine.State != before) ResetMotion();
        if (_machine.State == Cia402State.QuickStopActive && before != Cia402State.QuickStopActive)
        {
            Publish();
            if (_quickStopOption == 0 || _feedback.Velocity == 0) _machine.CompleteReaction(_quickStopOption);
        }
        if (_machine.State == Cia402State.OperationEnabled)
        {
            if ((word & 0x10) == 0) _acknowledged = false;
            if (rising && _mode == Cia402Mode.ProfilePosition)
            {
                _position = (word & 0x40) == 0 ? _requestedPosition : _position + _requestedPosition;
                _acknowledged = true;
                _modeChanged = false;
            }
            if (_mode == Cia402Mode.Homing)
            {
                _homingStarted = (word & 0x110) == 0x10;
                if (_homingStarted) _modeChanged = false;
            }
        }
        Publish();
    }

    private void ResetMotion()
    {
        _position = _feedback.Position;
        _acknowledged = false;
        _modeChanged = false;
        _homingStarted = false;
    }

    /// <inheritdoc />
    public void OnEntriesWritten(IReadOnlyList<CanOpenWrittenEntry> entries)
    {
        for (int i = 0; _modeChanged && i < entries.Count; i++)
        {
            var index = entries[i].Address.Index;
            if (index == Index(TargetVelocity) || index == Index(TargetTorque) || index == Index(VlTargetVelocity))
                _modeChanged = false;
        }
        Publish();
    }

    /// <inheritdoc />
    public void OnRpdoReceived(int pdoNumber)
    {
        // Generic drives transmit changes and synchronous samples, not RPDO echoes.
    }

    /// <inheritdoc />
    public void OnNmtStateChanged(NmtState previous, NmtState current)
    {
        if (current == NmtState.Stopped) AbortConnection();
        if (previous == NmtState.Initializing && _pendingErrorBehavior) ApplyErrorBehavior();
    }

    /// <inheritdoc />
    public void OnCommunicationFailureChanged(bool active)
    {
        if (active) AbortConnection(communicationFailure: true);
        else _communicationFault = false;
    }

    private void AbortConnection(bool communicationFailure = false)
    {
        // Sample 6007h at the event. An earlier SDO may be committed but still awaiting its
        // callback. A later change of policy cannot withdraw an existing fault cause.
        var option = Read(Host.ObjectDictionary, AbortConnectionOption, 1);
        _discardOvertakenCommands = option != 0;
        if (communicationFailure) _communicationFault = option == 1;
        switch (option)
        {
            case 1:
                if (_machine.State != Cia402State.Fault) EnterFault();
                break;
            case 2:
                Apply(Cia402ControlWord.DisableVoltage);
                break;
            case 3:
                _quickStopOption = (int)Read(Host.ObjectDictionary, QuickStopOption, 2);
                Apply(Cia402ControlWord.QuickStop);
                break;
        }
    }

    /// <inheritdoc />
    public void OnReset(NmtCommand command)
    {
        _pendingErrorBehavior = false;
        if (command == NmtCommand.ResetNode)
        {
            _machine.Start();
            _control = 0;
            Host.WriteOwn(Index(ControlWord), 0, ControlWord.Entry().Encode(0));
            ReadConfiguration(Host.ObjectDictionary);
            ResetMotion();
            if (_faults.Count == 0) _lastError = 0;
        }
        foreach (var fault in _faults) Host.RaiseError(fault.Key, fault.Value);
        if (_faults.Count != 0)
        {
            _discardOvertakenCommands = true;
            EnterFault();
        }
        else AbortConnection();
        Publish();
    }

    private void Step()
    {
        var host = Host;
        var od = host.ObjectDictionary;
        var now = host.Now;
        var elapsed = now - _lastStep;
        _lastStep = now;
        var sample = new Cia402ProcessData(_machine.State, _mode, _control,
            _mode == Cia402Mode.ProfilePosition ? _position : Read(od, TargetPosition),
            (int)Read(od, _mode == Cia402Mode.Velocity ? VlTargetVelocity : TargetVelocity),
            (short)Read(od, TargetTorque), (uint)(Read(od, DigitalOutputs, 0, 1) & Read(od, DigitalOutputs, uint.MaxValue, 2)),
            _feedback, elapsed);
        UpdateFeedback(_process!.Step(sample));
    }

    private ushort ComposeStatus()
    {
        var state = _machine.State;
        int word = (ushort)state | 0x200;
        if (state is Cia402State.SwitchedOn or Cia402State.OperationEnabled or Cia402State.QuickStopActive or Cia402State.FaultReactionActive)
            word |= 0x10;
        if (_feedback.Warning) word |= 0x80;
        if (_feedback.InternalLimitActive) word |= 0x800;
        if (state == Cia402State.QuickStopActive && _quickStopOption >= 5 && _feedback.Velocity == 0) word |= 0x400;
        if (state != Cia402State.OperationEnabled) return (ushort)word;

        var od = Host.ObjectDictionary;
        if (_mode is Cia402Mode.CyclicSyncPosition or Cia402Mode.CyclicSyncVelocity or Cia402Mode.CyclicSyncTorque)
        {
            if (_mode == Cia402Mode.CyclicSyncPosition && _feedback.ModeError) word |= 0x2000;
            return (ushort)(word | 0x1000);
        }

        bool reached = _mode switch
        {
            Cia402Mode.ProfilePosition => _feedback.Position == _position,
            Cia402Mode.ProfileVelocity => _feedback.Velocity == Read(od, TargetVelocity),
            Cia402Mode.ProfileTorque => _feedback.Torque == Read(od, TargetTorque),
            Cia402Mode.Velocity => _feedback.Velocity == Read(od, VlTargetVelocity),
            Cia402Mode.Homing => !_homingStarted || _feedback.HomingAttained || (_feedback.ModeError && _feedback.Velocity == 0),
            _ => false,
        };
        if ((_control & Cia402ControlWord.Halt) != 0) reached = _feedback.Velocity == 0;
        if (reached || _modeChanged) word |= 0x400;
        if (_acknowledged || (_mode == Cia402Mode.ProfileVelocity && _feedback.Velocity == 0)
            || (_mode == Cia402Mode.Homing && _feedback.HomingAttained && !_feedback.ModeError)) word |= 0x1000;
        if (_feedback.ModeError && _mode is Cia402Mode.Homing or Cia402Mode.ProfilePosition or Cia402Mode.ProfileVelocity)
            word |= 0x2000;
        return (ushort)word;
    }

    private void Publish()
    {
        var host = Host;
        var od = host.ObjectDictionary;
        _changed.Clear();

        void Update(Cia402ObjectDefinition obj, long value)
        {
            ushort index = Index(obj);
            if (!od.TryReadRaw(index, 0, out var raw)) return;
            var entry = obj.Entry();
            if (CanOpenValueCodec.Decode(entry.DataType, raw) == value) return;
            host.WriteOwn(index, 0, entry.Encode(value));
            // §§6.3.1 and 6.4.1 restrict event triggering to changes of the statusword.
            if (!_configuration.TypeSpecificMapping || obj == StatusWord) _changed.Add(new CanOpenObjectAddress(index, 0));
        }

        Update(ModeDisplay, (sbyte)_mode);
        Update(ErrorCode, _lastError);
        Update(PositionActual64, _feedback.Position);
        Update(PositionActual, unchecked((int)_feedback.Position));
        Update(VelocityActual, _feedback.Velocity);
        Update(TorqueActual, _feedback.Torque);
        Update(DigitalInputs, _feedback.DigitalInputs);
        Update(VlVelocityActual, Math.Max(short.MinValue, Math.Min(short.MaxValue, _feedback.Velocity)));
        Update(VlVelocityDemand, _machine.State == Cia402State.OperationEnabled && _mode == Cia402Mode.Velocity
            ? Read(od, VlTargetVelocity) : 0);
        Update(StatusWord, ComposeStatus());
        _state = _machine.State;
        if (_changed.Count > 0) host.RequestTransmission(_changed);
    }
}
