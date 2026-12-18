using System;
using System.IO;
using static CanKit.Pro.CANopen.Cia402.Cia402State;

namespace CanKit.Pro.CANopen.Cia402;

/// <summary>Power drive system states. Values are the state bits of 6041h (402-2 Table 31).</summary>
public enum Cia402State : ushort
{
    /// <summary>Self-test in progress.</summary>
    NotReadyToSwitchOn = 0,
    /// <summary>Waiting for shutdown.</summary>
    SwitchOnDisabled = 0x40,
    /// <summary>Waiting for switch on.</summary>
    ReadyToSwitchOn = 0x21,
    /// <summary>Power stage on, drive function disabled.</summary>
    SwitchedOn = 0x23,
    /// <summary>Drive function enabled.</summary>
    OperationEnabled = 0x27,
    /// <summary>Quick stop in progress or latched.</summary>
    QuickStopActive = 0x07,
    /// <summary>Fault reaction in progress.</summary>
    FaultReactionActive = 0x0F,
    /// <summary>A rising fault reset edge is required after the cause clears.</summary>
    Fault = 0x08,
}

/// <summary>Canonical controlword patterns (402-2 Table 28).</summary>
public static class Cia402ControlWord
{
    /// <summary>Remove high-level power.</summary>
    public const ushort DisableVoltage = 0;
    /// <summary>Request quick stop.</summary>
    public const ushort QuickStop = 2;
    /// <summary>Request ready to switch on.</summary>
    public const ushort Shutdown = 6;
    /// <summary>Switch on, or disable operation when already enabled.</summary>
    public const ushort SwitchOn = 7;
    /// <summary>Enable the drive function.</summary>
    public const ushort EnableOperation = 15;
    /// <summary>Reset on the rising edge of bit 7.</summary>
    public const ushort FaultReset = 0x80;
    /// <summary>Halt motion in the current mode.</summary>
    public const ushort Halt = 0x100;
}

/// <summary>Raw drive status with the state decoded independently of other status bits.</summary>
public readonly record struct Cia402Status(ushort Word)
{
    /// <summary>State per Table 31. An undefined combination throws <see cref="InvalidDataException"/>.</summary>
    public Cia402State State => (Word & 0x4F) switch
    {
        0 or 0x40 or 0x0F or 0x08 => (Cia402State)(Word & 0x4F),
        _ => (Word & 0x6F) switch
        {
            0x21 or 0x23 or 0x27 or 0x07 => (Cia402State)(Word & 0x6F),
            _ => throw new InvalidDataException($"Invalid CiA 402 statusword 0x{Word:X4}."),
        },
    };

    /// <summary>High-level power applied.</summary>
    public bool VoltageEnabled => (Word & 0x10) != 0;
    /// <summary>Warning condition present.</summary>
    public bool Warning => (Word & 0x80) != 0;
    /// <summary>The drive processes network controlwords.</summary>
    public bool Remote => (Word & 0x200) != 0;
    /// <summary>Target reached, with mode-specific semantics.</summary>
    public bool TargetReached => (Word & 0x400) != 0;
    /// <summary>Internal limit active.</summary>
    public bool InternalLimitActive => (Word & 0x800) != 0;
    /// <summary>Bits 12 and 13 as a two-bit field.</summary>
    public int ModeBits => (Word >> 12) & 3;
}

// CiA 402-2 §9.2, Tables 27 and 28. The drive supplies the completion of a stop or
// fault reaction. Only the combined switch-on command chains two command transitions.
internal sealed class Cia402StateMachine
{
    private static readonly ControlWordTransition<Cia402State>[] Commands =
    {
        new(2, SwitchOnDisabled, ReadyToSwitchOn, 0x87, 6),
        new(3, ReadyToSwitchOn, SwitchedOn, 0x87, 7),
        new(4, SwitchedOn, OperationEnabled, 0x8F, 15),
        new(5, OperationEnabled, SwitchedOn, 0x8F, 7),
        new(6, SwitchedOn, ReadyToSwitchOn, 0x87, 6),
        new(7, ReadyToSwitchOn, SwitchOnDisabled, 0x82, 0),
        new(7, ReadyToSwitchOn, SwitchOnDisabled, 0x86, 2),
        new(8, OperationEnabled, ReadyToSwitchOn, 0x87, 6),
        new(9, OperationEnabled, SwitchOnDisabled, 0x82, 0),
        new(10, SwitchedOn, SwitchOnDisabled, 0x82, 0),
        new(10, SwitchedOn, SwitchOnDisabled, 0x86, 2),
        new(11, OperationEnabled, QuickStopActive, 0x86, 2),
        new(12, QuickStopActive, SwitchOnDisabled, 0x82, 0),
        new(15, Fault, SwitchOnDisabled, 0x80, 0x80, 0x80),
        new(16, QuickStopActive, OperationEnabled, 0x8F, 15),
    };

    internal Cia402State State { get; private set; }
    internal ushort Word { get; private set; }

    internal void Start()
    {
        Word = 0;
        State = SwitchOnDisabled;
    }

    internal void Apply(ushort word, bool causeActive, int quickStopOption)
    {
        var previous = Word;
        Word = word;
        // Transition 3 can change the source state for row 4 in the same scan.
        // Match against the live state without allocating a query per controlword.
        for (int i = 0; i < Commands.Length; i++)
        {
            var row = Commands[i];
            if (row.From != State || !row.Matches(previous, word)) continue;
            if (row.ResetEdge && causeActive) return;
            if (row.Number == 16 && quickStopOption < 5) return;
            State = row.To;
            if (row.Number != 3) return;
        }
    }

    internal void BeginFault() => State = FaultReactionActive;

    internal void CompleteReaction(int quickStopOption)
    {
        if (State == FaultReactionActive) State = Fault;
        else if (State == QuickStopActive && quickStopOption < 5) State = SwitchOnDisabled;
    }
}
