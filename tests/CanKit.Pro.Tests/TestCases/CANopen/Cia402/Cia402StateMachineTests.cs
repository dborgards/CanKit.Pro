using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia402;
using Xunit;
using static CanKit.Pro.CANopen.Cia402.Cia402State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia402;

public class Cia402StateMachineTests
{
    // 402-2 Table 31. In particular bit 5 is immaterial in four rows only.
    [Theory]
    [InlineData(0, NotReadyToSwitchOn)]
    [InlineData(0x20, NotReadyToSwitchOn)]
    [InlineData(0x40, SwitchOnDisabled)]
    [InlineData(0x60, SwitchOnDisabled)]
    [InlineData(0x21, ReadyToSwitchOn)]
    [InlineData(0x23, SwitchedOn)]
    [InlineData(0x27, OperationEnabled)]
    [InlineData(0x07, QuickStopActive)]
    [InlineData(0x0F, FaultReactionActive)]
    [InlineData(0x2F, FaultReactionActive)]
    [InlineData(0x08, Fault)]
    [InlineData(0x28, Fault)]
    public void State_decoding_ignores_only_independent_status_flags(int bits, Cia402State expected)
    {
        new Cia402Status((ushort)(0xFF90 | bits)).State.Should().Be(expected);
        new Cia402Status((ushort)bits).State.Should().Be(expected);
    }

    [Fact]
    public void Invalid_state_coding_is_not_interpreted_as_a_fault_or_ready_drive()
    {
        Action decode = () => _ = new Cia402Status(0x41).State;
        decode.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData(0, SwitchOnDisabled)]
    [InlineData(6, ReadyToSwitchOn)]
    [InlineData(7, SwitchedOn)]
    [InlineData(15, OperationEnabled)]
    [InlineData(2, QuickStopActive)]
    public void All_control_patterns_follow_the_command_table(int setup, Cia402State origin)
    {
        for (int current = 0; current < 32; current++)
        {
            var machine = new Cia402StateMachine();
            machine.Start();
            if (setup != 0) machine.Apply(6, false, 6);
            if (setup is 7 or 15 or 2) machine.Apply(7, false, 6);
            if (setup is 15 or 2) machine.Apply(15, false, 6);
            if (setup == 2) machine.Apply(2, false, 6);
            machine.State.Should().Be(origin);
            var expected = (origin, current) switch
            {
                (_, >= 16) => origin, // reset high disables all level commands
                (SwitchOnDisabled, 6 or 14) => ReadyToSwitchOn,
                (ReadyToSwitchOn, 7) or (OperationEnabled, 7) => SwitchedOn,
                (ReadyToSwitchOn or SwitchedOn or QuickStopActive, 15) => OperationEnabled,
                (SwitchedOn or OperationEnabled, 6 or 14) => ReadyToSwitchOn,
                (OperationEnabled, 2 or 3 or 10 or 11) => QuickStopActive,
                (QuickStopActive, 2 or 3 or 10 or 11) => QuickStopActive,
                (_, 0 or 1 or 2 or 3 or 4 or 5 or 8 or 9 or 10 or 11 or 12 or 13) => SwitchOnDisabled,
                _ => origin,
            };
            ushort word = (ushort)(0xFB70 | (current & 15) | ((current & 16) << 3));
            machine.Apply(word, false, 6);
            machine.State.Should().Be(expected, $"command {word:X4} in {origin}");
        }
    }

    [Fact]
    public void Reset_requires_a_fresh_rising_edge_but_no_pattern_in_the_low_nibble()
    {
        var machine = new Cia402StateMachine();
        machine.Start();
        machine.BeginFault();
        machine.State.Should().Be(FaultReactionActive);
        machine.CompleteReaction(2);
        machine.Apply(0x80, true, 2);
        machine.Apply(0x8F, false, 2);
        machine.State.Should().Be(Fault);
        machine.Apply(7, false, 2);
        machine.Apply(0x82, false, 2);
        machine.State.Should().Be(SwitchOnDisabled);
    }

    [Fact]
    public void Late_completion_after_disable_voltage_cannot_interrupt_a_new_enable_sequence()
    {
        var machine = new Cia402StateMachine();
        machine.Start();
        machine.Apply(6, false, 2);
        machine.Apply(15, false, 2);
        machine.Apply(2, false, 2);
        machine.Apply(0, false, 2);
        machine.Apply(6, false, 2);
        machine.CompleteReaction(2);
        machine.State.Should().Be(ReadyToSwitchOn);
    }

    [Fact]
    public void The_catalogue_resolves_subindex_types_directions_and_limits()
    {
        var all = Cia402Objects.All;
        all.Should().HaveCount(170);
        all.Select(d => d.Index).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        foreach (var obj in all)
        {
            Cia402Objects.Get(obj.Index).Should().BeSameAs(obj);
            if (obj.HighestSubindex > 0) obj.Entry().DataType.Should().Be(OdDataType.Unsigned8);
            for (byte sub = 0; sub <= obj.HighestSubindex; sub++)
            {
                var field = obj.Entry(sub);
                if (field.PdoAccess == Cia402PdoAccess.Rpdo) field.Access.Should().NotBe(OdAccess.ReadOnly);
                if (field.PdoAccess == Cia402PdoAccess.Tpdo) field.Access.Should().Be(OdAccess.ReadOnly);
            }
        }
        Cia402Objects.Get(0x60C4).Entry(5).Access.Should().Be(OdAccess.WriteOnly);
        Cia402Objects.Get(0x60C4).Entry(4).DataType.Should().Be(OdDataType.Unsigned16);
        Cia402Objects.Get(0x60C2).Entry(2).DataType.Should().Be(OdDataType.Integer8);
        Cia402Objects.Get(0x60FC).HighestSubindex.Should().Be(0);
        Cia402Objects.Get(0x60FC).Entry().DataType.Should().Be(OdDataType.Integer32);
        Cia402Objects.Get(0x6112).Entry().DataType.Should().Be(OdDataType.Integer64);
        Cia402Objects.Get(0x61E4).Entry(254).DataType.Should().Be(OdDataType.Unsigned16);
        Action invalid = () => Cia402Objects.Get(0x6040).Entry(1);
        invalid.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Feedback_mode_numbers_are_not_their_capability_bit_numbers()
    {
        Cia402Configuration.ModeBit(Cia402Mode.HomingWithFeedback).Should().Be(1u << 4);
        Cia402Configuration.ModeBit(Cia402Mode.CyclicSyncPositionWithFeedback).Should().Be(1u << 13);
        Cia402Configuration.ModeBit(Cia402Mode.CyclicSyncVelocityWithFeedback).Should().Be(1u << 14);
        Action invalid = () => Cia402Configuration.ModeBit((Cia402Mode)5);
        invalid.Should().Throw<ArgumentOutOfRangeException>();
    }
}
