using System;
using System.Collections.Generic;
using System.Text;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia402;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia402;

public class Cia402DescriptionTests
{
    [Fact]
    public void Torque_and_homing_axes_accept_their_own_minimal_feedback_sets()
    {
        var eds = new Description();
        eds.Variable(0x1000, 7, "ro", 0xFFFF0192);
        eds.Variable(0x67FF, 7, "ro", 0x00020192);
        eds.Axis(0, Cia402Mode.ProfileTorque);
        eds.Variable(0x6071, 3, "rw");
        eds.Variable(0x6087, 7, "rw", 1);
        eds.Axis(1, Cia402Mode.Homing);
        eds.Variable(0x6898, 2, "rw", 37);
        eds.HomingSpeeds(0x6899);

        var torque = Drive(Cia402Mode.ProfileTorque);
        var homing = Drive(Cia402Mode.Homing, 1);
        using var rig = new Cia402Rig(homing, Cia402Device.AddTo(WritablePdoRecords, torque), eds.Parse());
        rig.Od.ContainsIndex(0x6077).Should().BeFalse();
        rig.Od.ContainsIndex(0x6864).Should().BeFalse();
        rig.Od.ContainsIndex(0x6912).Should().BeFalse();
        rig.Od.ReadUnsigned(0x6FFF, 0).Should().Be(0x00020192);
        rig.Control(6);
        torque.State.Should().Be(Cia402State.ReadyToSwitchOn);
        homing.State.Should().Be(Cia402State.SwitchOnDisabled);
        rig.Od.WriteUnsigned(0x6840, 0, 6);
        rig.Settle();
        homing.State.Should().Be(Cia402State.ReadyToSwitchOn);
    }

    [Theory]
    [InlineData(Cia402Mode.ProfilePosition, 0x6064)]
    [InlineData(Cia402Mode.ProfilePosition, 0x6112)]
    [InlineData(Cia402Mode.CyclicSyncPosition, 0x6064)]
    [InlineData(Cia402Mode.CyclicSyncPosition, 0x6112)]
    [InlineData(Cia402Mode.CyclicSyncTorque, 0x6077)]
    public void Missing_mandatory_feedback_identifies_the_object(Cia402Mode mode, ushort missing)
    {
        var eds = new Description();
        eds.Variable(0x1000, 7, "ro", 0x00020192);
        eds.Axis(0, mode);
        if (mode == Cia402Mode.CyclicSyncTorque)
            eds.Variable(0x6071, 3, "rw");
        else
        {
            eds.Variable(0x607A, 4, "rw");
            if (missing != 0x6064) eds.Variable(0x6064, 4, "ro");
            if (missing != 0x6112) eds.Variable(0x6112, 0x15, "ro");
        }
        Action open = () => new Cia402Rig(Drive(mode), eds.Parse()).Dispose();
        open.Should().Throw<ArgumentException>().WithMessage($"*Missing {missing:X4}h:00*");
    }

    private static Cia402Device Drive(Cia402Mode mode, int axis = 0)
        => Cia402Device.FromDescription(new Cia402Configuration
        {
            LogicalDevice = axis,
            Modes = new[] { mode },
            UseNodeErrorBehavior = axis != 0,
        });

    // Keep EDS types and access independent of the catalogue under test.
    private sealed class Description
    {
        private readonly List<int> _indices = new();
        private readonly StringBuilder _entries = new();

        public void Axis(int axis, Cia402Mode mode)
        {
            int offset = axis * 0x800;
            Variable(0x6040 + offset, 6, "rw");
            Variable(0x6041 + offset, 6, "ro");
            Variable(0x6502 + offset, 7, "ro", Cia402Configuration.ModeBit(mode));
        }

        public void Variable(int index, int type, string access, uint value = 0)
        {
            _indices.Add(index);
            _entries.Append($"[{index:X4}]\nParameterName=Value\nObjectType=7\nDataType=0x{type:X4}\nAccessType={access}\nDefaultValue={value}\n");
        }

        public void HomingSpeeds(int index)
        {
            _indices.Add(index);
            _entries.Append($"[{index:X4}]\nParameterName=Homing speeds\nObjectType=8\nSubNumber=3\n");
            _entries.Append($"[{index:X4}sub0]\nParameterName=Count\nObjectType=7\nDataType=5\nAccessType=ro\nDefaultValue=2\n");
            for (int i = 1; i <= 2; i++)
                _entries.Append($"[{index:X4}sub{i}]\nParameterName=Speed\nObjectType=7\nDataType=7\nAccessType=rw\nDefaultValue=1\n");
        }

        public CanOpenDeviceDescription Parse()
        {
            var eds = new StringBuilder("[FileInfo]\nEDSVersion=4.0\n[DeviceInfo]\nVendorNumber=1\n[OptionalObjects]\n");
            eds.Append($"SupportedObjects={_indices.Count}\n");
            for (int i = 0; i < _indices.Count; i++) eds.Append($"{i + 1}=0x{_indices[i]:X4}\n");
            return CanOpenDeviceDescription.ParseEds(eds.Append(_entries).ToString());
        }
    }
}
