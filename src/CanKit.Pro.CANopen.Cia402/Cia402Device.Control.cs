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
    private long _targetVelocity;
    private long _targetTorque;
    private long _vlTargetVelocity;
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
            // Every interruption since this write must have selected no action. A later
            // 6007h = 0 cannot revive a controlword rejected by an earlier reaction.
            if (source.TriggerInterruptionCount > _consecutiveNoActionEvents) return;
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
        else if (entry.Index == Index(TargetVelocity))
            SetTarget(Cia402Mode.ProfileVelocity, ref _targetVelocity, CanOpenValueCodec.Decode(OdDataType.Integer32, value));
        else if (entry.Index == Index(TargetTorque))
            SetTarget(Cia402Mode.ProfileTorque, ref _targetTorque, CanOpenValueCodec.Decode(OdDataType.Integer16, value));
        else if (entry.Index == Index(VlTargetVelocity))
            SetTarget(Cia402Mode.Velocity, ref _vlTargetVelocity, CanOpenValueCodec.Decode(OdDataType.Integer16, value));
    }

    private void SetTarget(Cia402Mode mode, ref long target, long next)
    {
        if (target == next) return;
        target = next;
        if (_mode != mode) return;
        _modeChanged = false;
        Publish();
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
    public void OnEntriesWritten(IReadOnlyList<CanOpenWrittenEntry> entries) => Publish();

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
        var option = (int)Read(Host.ObjectDictionary, AbortConnectionOption, 1);
        _consecutiveNoActionEvents = option == 0 ? _consecutiveNoActionEvents + 1 : 0;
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
            _consecutiveNoActionEvents = 0;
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
            _mode == Cia402Mode.ProfilePosition ? _position : _requestedPosition,
            (int)(_mode == Cia402Mode.Velocity ? _vlTargetVelocity : _targetVelocity),
            (short)_targetTorque, (uint)(Read(od, DigitalOutputs, 0, 1) & Read(od, DigitalOutputs, uint.MaxValue, 2)),
            _feedback, elapsed);
        UpdateFeedback(_process!.Step(sample));
    }

    // Bit 10 has no target-reached meaning in the cyclic synchronous modes.
    private bool? TargetReached()
    {
        if (_mode == Cia402Mode.ProfilePosition) return _feedback.Position == _position;
        if (_mode == Cia402Mode.ProfileVelocity) return _feedback.Velocity == _targetVelocity;
        if (_mode == Cia402Mode.ProfileTorque) return _feedback.Torque == _targetTorque;
        if (_mode == Cia402Mode.Velocity) return _feedback.Velocity == _vlTargetVelocity;
        if (_mode == Cia402Mode.Homing) return !_homingStarted || _feedback.HomingAttained || (_feedback.ModeError && _feedback.Velocity == 0);
        return null;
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

        if (TargetReached() is not { } reached)
        {
            if (_mode == Cia402Mode.CyclicSyncPosition && _feedback.ModeError) word |= 0x2000;
            return (ushort)(word | 0x1000);
        }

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
            ? _vlTargetVelocity : 0);
        Update(StatusWord, ComposeStatus());
        _state = _machine.State;
        if (_changed.Count > 0) host.RequestTransmission(_changed);
    }
}
