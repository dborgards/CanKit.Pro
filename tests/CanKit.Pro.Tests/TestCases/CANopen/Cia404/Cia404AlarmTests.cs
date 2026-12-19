using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Cia404;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.CANopen.Cia404.Cia404Blocks;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia404;

// FR-CO-086. Comparator types, groups, fault handling and EUROMAP snapshots.
public class Cia404AlarmTests
{
    [Theory]
    [InlineData(Cia404AlarmType.AboveOrEqual, 10, 9, 7)]
    [InlineData(Cia404AlarmType.Below, 9, 11, 12)]
    [InlineData(Cia404AlarmType.DifferenceAbove, 16, 14, 13)]
    [InlineData(Cia404AlarmType.DifferenceBelow, 14, 16, 17)]
    [InlineData(Cia404AlarmType.InWindow, 10, 12, 13)]
    [InlineData(Cia404AlarmType.OutOfWindow, 9, 13, 12)]
    public void Alarm_comparisons_and_hysteresis_use_the_linked_channel(Cia404AlarmType type, int on, int stillOn, int off)
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = AnalogInput | Alarm, EnableOnBoot = true, Channels = 2 });
        rig.Write(0x950A, 10, 2);
        rig.Write(0x950B, 2, 2);
        rig.Write(0x9504, 5, 2);
        rig.Write(0x6508, (byte)type, 2);
        rig.Sample(on, 2);
        rig.Read(0x6600, 2).Should().Be(1);
        rig.Read(0x6600).Should().Be(0);
        rig.Sample(stillOn, 2);
        rig.Read(0x650D, 2).Should().Be(1);
        rig.Sample(off, 2);
        rig.Read(0x6602, 0).Should().Be(0);
    }

    [Fact]
    public async Task Starting_condition_reset_group_interrupt_and_EMCY_for_alarm_sixteen()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = Alarm, AlarmsPerChannel = 16 });
        rig.Write(0x95FA, 10);
        rig.Write(0x95F0, 15);
        rig.Write(0x65F8, 0x12);
        rig.Write(0x65F9, 13);
        rig.Write(0x65FC, 0x81);
        rig.Read(0x6601).Should().Be(0);
        await rig.WriteU32Async(0x1802, 1, 0x380 + DeviceId);
        await rig.StartAsync();
        rig.Write(0x95F0, 8);
        rig.Write(0x95F0, 10);
        await rig.DrainEmcyAsync();
        await rig.DrainAsync();
        rig.Payloads(Emcy).First().Should().Equal(0x11, 0xF0, 1, 1, 16, 0, 0, 0);
        rig.Payloads(0x380 + DeviceId).Single().Should().Equal(0, 128, 129);
        rig.Read(0x6603, 0).Should().Be(129);
        rig.Write(0x6612, 0x80);
        rig.Read(0x6601).Should().Be(0);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0);
        rig.Write(0x95F0, 9);
        rig.Write(0x95F0, 20);
        rig.Read(0x65FD).Should().Be(1);
        rig.Write(0x65FE, 1);
        rig.Read(0x65FD).Should().Be(0);
    }

    [Fact]
    public void Euromap_snapshots_use_signed_microseconds_and_reset_with_general_reset()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Function = Cia404Function.Euromap75,
            Blocks = AnalogInput | Alarm,
            AlarmsPerChannel = 2,
            EnableOnBoot = true,
        });
        rig.Read(0x6E00, 0).Should().Be(0x0100024B);
        rig.Read(0x61E0, 0).Should().Be(1);
        rig.Write(0x950A, 10);
        rig.Write(0x951A, 20);
        rig.Write(0x6508, 2);
        rig.Write(0x6518, 2);
        rig.Write(0x660C, 3);
        rig.Write(0x661C, 3);
        rig.Sample(5);
        rig.Write(0x6630, 1, 0);
        rig.Advance(TimeSpan.FromMilliseconds(2));
        rig.Sample(10);
        rig.Read(0x960A).Should().Be(5);
        rig.Read(0x960B).Should().Be(2000);
        rig.Read(0x6623, 0).Should().Be(0);
        rig.Advance(TimeSpan.FromMilliseconds(1));
        rig.Sample(20);
        rig.Read(0x6622, 0).Should().Be(1);
        rig.Read(0x6623, 0).Should().Be(4);
        rig.Write(0x6630, 1, 0);
        rig.Read(0x960B).Should().Be(-1000);
        rig.Read(0x960A).Should().Be(20);
        rig.Write(0x6610, 1, 0);
        rig.Read(0x960A).Should().Be(0);
        rig.Read(0x960B).Should().Be(0);
    }

    [Fact]
    public void Alarm_links_follow_received_values_and_fault_mode()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Blocks = AnalogInput | Device | Alarm,
            EnableOnBoot = true,
            AlarmsPerChannel = 2,
            Function = Cia404Function.Euromap66,
        });
        rig.Write(0x6503, 0x9F500120);
        rig.Write(0x6505, 0x9F510120);
        rig.Write(0x9F51, 10);
        rig.Write(0x6508, 4);
        rig.Write(0x6518, 1);
        rig.Write(0x9F50, 11);
        rig.Read(0x6600).Should().Be(1);
        rig.Sample(0, fault: true);
        rig.Read(0x6152).Should().Be(0x1001);
        rig.Read(0x6600).Should().Be(2);
        rig.Write(0x6507, 1);
        rig.Read(0x6600).Should().Be(3);
        rig.Sample(0);
        rig.Read(0x6600).Should().Be(1);
    }

    [Fact]
    public async Task Alarm_source_can_be_unlinked_or_held_during_a_sensor_fault()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Blocks = AnalogInput | Alarm,
            AlarmsPerChannel = 9,
            EnableOnBoot = true,
            Function = Cia404Function.Euromap75,
        });
        rig.Write(0x6503, 0);
        rig.Write(0x950A, 10);
        rig.Write(0x6508, 0x12);
        rig.Write(0x9500, 12);
        rig.Sample(0);
        rig.Read(0x6600).Should().Be(1);
        rig.Write(0x6611, 0);
        rig.Read(0x6600).Should().Be(1);
        rig.Write(0x6611, 1);
        rig.Read(0x6600).Should().Be(0);
        rig.Write(0x6503, 0x91300120);
        rig.Write(0x6506, 0);
        rig.Sample(12);
        rig.Sample(0, fault: true);
        rig.Read(0x6600).Should().Be(1);
        rig.Sample(0);
        rig.Read(0x6600).Should().Be(0);
        const uint range = (uint)SdoAbortCode.ValueRangeExceeded;
        AbortCode(await rig.DownloadU32Async(0x6503, 1, 0x95000120)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x6503, 1, 0x61300120)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6506, 1, 2)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6509, 1, 16)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x660C, 1, 9)).Should().Be(range);
    }

    [Fact]
    public void Rewriting_the_same_type_preserves_an_active_after_clear_alarm()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = Alarm });
        rig.Write(0x950A, 10);
        rig.Write(0x6508, (byte)Cia404AlarmType.AboveAfterClear);
        rig.Write(0x9500, 15);
        rig.Read(0x6600).Should().Be(1);
        rig.Write(0x6508, (byte)Cia404AlarmType.AboveAfterClear);
        rig.Read(0x6600).Should().Be(1);
        rig.Write(0x6508, (byte)Cia404AlarmType.DifferenceAboveAfterClear);
        rig.Read(0x6600).Should().Be(0);
        rig.Write(0x9500, 0);
        rig.Write(0x9500, 15);
        rig.Read(0x6600).Should().Be(1);
    }
}
