using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia404;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.CANopen.Cia404.Cia404Blocks;
using static CanKit.Pro.Tests.TestCases.CANopen.CanOpenProfileRig;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia404;

// FR-CO-086. Local blocks, wire formats, commands and communication behaviour.
public class Cia404DeviceTests
{
    [Theory]
    [InlineData(OdDataType.Real32, 0x6130, 32)]
    [InlineData(OdDataType.Integer16, 0x7130, 16)]
    [InlineData(OdDataType.Integer24, 0x8130, 24)]
    [InlineData(OdDataType.Integer32, 0x9130, 32)]
    public async Task Disabled_PDOs_and_scaling_follow_the_selected_bank(OdDataType type, ushort pv, int bits)
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Channels = 2,
            ValueType = type,
            Blocks = AnalogInput | Alarm,
        });
        rig.Od.ReadUnsigned(0x1000, 0).Should().Be(0x80220194);
        rig.Od.ReadUnsigned(0x1029, 0).Should().Be(7);
        rig.Od.ReadUnsigned(pv, 0).Should().Be(2);
        rig.Od.ReadUnsigned(0x1A00, 1).Should().Be(((uint)pv << 16) + 256 + (uint)bits);
        rig.Od.ReadUnsigned(0x1A00, 2).Should().Be(0x61500108);
        rig.Od.ReadUnsigned(0x1A00, 3).Should().Be(0x66000108);
        rig.Read(0x6150).Should().Be(1);
        await rig.StartAsync();
        rig.Write(0x6112, 1, 2);
        rig.Write(0x6126, 2.5, 2);
        rig.Write(0x6127, 1, 2);
        rig.Sample(-10, 2);
        rig.Read(pv, 2).Should().Be(-24);
        rig.Read(pv).Should().Be(0);
        rig.Read(0x6150, 2).Should().Be(64);
        rig.Write(0x6139, Cia404Signatures.Tare, 2);
        rig.Sample(-12, 2);
        rig.Read((ushort)(pv + 16), 2).Should().Be(-5);
        rig.Write(0x6125, Cia404Signatures.Zero, 2);
        rig.Read(pv, 2).Should().Be(0);
        rig.Write(0x6160, 8, 2);
        rig.Read(0x6150, 2).Should().Be(64);
        rig.Write(0x6161, 8, 2);
        rig.Write(0x6160, 8, 2);
        rig.Read(0x6150, 2).Should().Be(0);
        await rig.DrainAsync();
        rig.Count(Tpdo1).Should().Be(0);
    }

    [Fact]
    public async Task Delta_is_cumulative_and_all_default_mappings_require_enabling()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = (Cia404Blocks)127, EnableOnBoot = true });
        for (int i = 0; i < 5; i++)
        {
            (rig.Od.ReadUnsigned((ushort)(0x1400 + i), 1) & 0x80000000).Should().NotBe(0);
            (rig.Od.ReadUnsigned((ushort)(0x1800 + i), 1) & 0x80000000).Should().NotBe(0);
        }
        rig.Write(0x9133, 10);
        await rig.WriteU32Async(0x1800, 1, Tpdo1);
        await rig.WriteU32Async(0x1400, 1, Rpdo1);
        await rig.StartAsync();
        rig.Sample(6);
        await rig.DrainAsync();
        rig.Count(Tpdo1).Should().Be(0);
        rig.Sample(10);
        await rig.DrainAsync();
        rig.Payloads(Tpdo1).Single().Should().Equal(10, 0, 0, 0, 0, 0);
        await rig.SendRpdo1Async(0xFE, 0xFF, 0xFF, 0xFF, 4);
        rig.Read(0x9F50).Should().Be(-2);
        rig.Read(0x6F52).Should().Be(4);
        rig.Read(0x6F20).Should().Be(2);
    }

    [Fact]
    public async Task Two_point_calibration_and_tare_survive_communication_reset()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { TwoPointScaling = true, EnableOnBoot = true });
        rig.Write(0x9120, 4);
        rig.Write(0x9121, 0);
        rig.Write(0x9122, 20);
        rig.Write(0x9123, 100);
        rig.Sample(12);
        rig.Read(0x9130).Should().Be(50);
        rig.Write(0x6161, 6);
        rig.Write(0x6160, 4);
        rig.Read(0x9138).Should().Be(50);
        await rig.ResetAsync(NmtCommand.ResetCommunication);
        rig.Sample(16);
        rig.Read(0x9140).Should().Be(25);
        rig.Write(0x6160, 2);
        rig.Read(0x9124).Should().Be(-75);
        rig.Read(0x9130).Should().Be(0);
        await rig.ResetAsync(NmtCommand.ResetNode);
        rig.Read(0x9130).Should().Be(16);
        rig.Read(0x9140).Should().Be(16);
    }

    [Fact]
    public async Task SDO_rejects_bad_signatures_ranges_links_and_read_only_entries()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = AnalogInput | Alarm | Controller, TwoPointScaling = true });
        uint range = (uint)SdoAbortCode.ValueRangeExceeded;
        AbortCode(await rig.DownloadU32Async(0x6125, 1, 1)).Should().Be((uint)SdoAbortCode.DataCannotBeTransferred);
        AbortCode(await rig.DownloadU32Async(0x6139, 1, 0x65726174)).Should().Be((uint)SdoAbortCode.DataCannotBeTransferred);
        AbortCode(await rig.DownloadU32Async(0x9120, 1, 2)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x9122, 1, 1)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6112, 1, 2)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6132, 1, 10)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6150, 1, 0)).Should().Be((uint)SdoAbortCode.AttemptWriteReadOnly);
        AbortCode(await rig.DownloadU8Async(0x6508, 1, 8)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x6503, 1, 0x91300220)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x6503, 1, 0x65000120)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x6503, 1, 0x91300110)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x9450, 1, 0)).Should().Be(range);
        AbortCode(await rig.DownloadU16Async(0x6412, 1, 1001)).Should().Be(range);
        AbortCode(await rig.DownloadU16Async(0x6412, 1, unchecked((ushort)-1001))).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6421, 1, 2)).Should().Be(range);
        AbortCode(await rig.DownloadU8Async(0x6423, 1, 0)).Should().Be(range);
        rig.Write(0x9404, -10);
        rig.Write(0x9405, 10);
        AbortCode(await rig.DownloadU32Async(0x9402, 1, 11)).Should().Be(range);
        AbortCode(await rig.DownloadU32Async(0x9403, 1, unchecked((uint)-11))).Should().Be(range);
        rig.Read(0x9120).Should().Be(1);
    }

    [Fact]
    public async Task Sensor_error_reports_the_channel_and_remains_until_the_last_recovery()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Channels = 2, EnableOnBoot = true });
        await rig.StartAsync();
        rig.Sample(11, 2);
        rig.Sample(99, 2, true);
        await rig.DrainEmcyAsync();
        rig.Payloads(Emcy).Last().Should().Equal(0x30, 0x50, 1, 2, 0, 0, 0, 0);
        rig.Node.State.Should().Be(NmtState.PreOperational);
        rig.Read(0x9130, 2).Should().Be(11);
        rig.Read(0x6150, 2).Should().Be(1);
        rig.Sample(99, 1, true);
        rig.Sample(12, 2);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(1);
        rig.Sample(12);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0);
        rig.Write(0x9148, -20);
        rig.Write(0x9149, 20);
        rig.Sample(-21);
        rig.Read(0x6150).Should().Be(4);
        rig.Sample(21);
        rig.Read(0x6150).Should().Be(2);
        rig.Sample(20);
        rig.Read(0x6150).Should().Be(0);
    }

    [Fact]
    public async Task Outputs_apply_polarity_scaling_and_fault_modes()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Blocks = DigitalInput | DigitalOutput | AnalogOutput,
            EnableOnBoot = true,
        });
        rig.Device.SetDigitalInputs(1, 0x0F);
        rig.Write(0x6002, 0xF0);
        rig.Read(0x6000).Should().Be(255);
        rig.Write(0x6202, 1);
        rig.Write(0x6200, 0x55);
        rig.Device.ReadDigitalOutputs(1).Should().Be(0x54);
        rig.Write(0x6206, 0x0F);
        rig.Write(0x6207, 7);
        rig.Write(0x9320, 0);
        rig.Write(0x9321, 4);
        rig.Write(0x9322, 100);
        rig.Write(0x9323, 20);
        rig.Write(0x9300, 50);
        rig.Read(0x9330).Should().Be(12);
        rig.Write(0x6325, Cia404Signatures.Zero);
        rig.Device.ReadAnalogOutput(1).Should().Be(4);
        rig.Write(0x9341, -3);
        await rig.StartAsync();
        await rig.StopAsync();
        rig.Device.ReadDigitalOutputs(1).Should().Be(0x56);
        rig.Device.ReadAnalogOutput(1).Should().Be(-3);
        await rig.StartAsync();
        rig.Device.ReadAnalogOutput(1).Should().Be(4);
        rig.Write(0x6340, 0);
        await rig.StopAsync();
        rig.Device.ReadAnalogOutput(1).Should().Be(4);
    }

    [Fact]
    public async Task Continuous_PID_switches_set_points_and_limits_signed_manual_output()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = Controller });
        rig.Write(0x9402, 20);
        rig.Write(0x9403, -10);
        rig.Write(0x9452, 2);
        rig.Write(0x9454, 1);
        rig.Write(0x6422, 1);
        rig.Device.StepController(1, 10, TimeSpan.FromSeconds(1));
        rig.Settle();
        rig.Read(0x6410).Should().Be(150);
        rig.Device.StepController(1, 15, TimeSpan.FromSeconds(1));
        rig.Settle();
        rig.Read(0x6410).Should().Be(75);
        rig.Write(0x6420, 1);
        rig.Read(0x9401).Should().Be(-10);
        rig.Write(0x6421, 1);
        rig.Write(0x6413, unchecked((ushort)-250));
        rig.Write(0x6414, 250);
        rig.Write(0x6412, unchecked((ushort)-500));
        rig.Read(0x6410).Should().Be(checked((ushort)(65536 - 250)));
        rig.Read(0x6427).Should().Be(13);
        rig.Write(0x6426, 1);
        rig.Write(0x6425, 0);
        rig.Read(0x6425).Should().Be(12);
        rig.Read(0x6410).Should().Be(0);
        await rig.WriteU32Async(0x1401, 1, Rpdo2);
        await rig.StartAsync();
        await rig.SendRpdo2Async(5, 0, 0, 0, 100, 0, 1);
        rig.Read(0x9402).Should().Be(5);
        rig.Read(0x6410).Should().Be(100);
    }

    [Fact]
    public async Task Interrupt_limit_hysteresis_uses_both_edges()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { EnableOnBoot = true });
        rig.Write(0x9134, -10);
        rig.Write(0x9135, 10);
        rig.Write(0x9136, 3);
        await rig.WriteU32Async(0x1800, 1, Tpdo1);
        await rig.StartAsync();
        foreach (int value in new[] { 9, 10, 9, 8, 7, -9, -10, -9, -8, -7 })
        {
            rig.Sample(value);
            // Each TPDO is sent on a separate task, so a later edge can overtake an earlier one.
            await rig.DrainAsync();
        }

        rig.Payloads(Tpdo1).Select(frame => (sbyte)frame[0]).Should().Equal(10, 7, -10, -7);
    }

    [Fact]
    public void A_failed_zero_leaves_the_calibration_intact_and_can_be_retried()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            ValueType = OdDataType.Integer16,
            TwoPointScaling = true,
            EnableOnBoot = true,
        });
        rig.Sample(short.MinValue);
        rig.Write(0x6125, Cia404Signatures.Zero);
        rig.Read(0x7124).Should().Be(0);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(1);
        rig.Sample(10);
        rig.Write(0x6125, Cia404Signatures.Zero);
        rig.Read(0x7124).Should().Be(-10);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0);
    }

    [Fact]
    public async Task Direct_field_writes_respect_output_enable_and_stop()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = AnalogOutput });
        rig.Write(0x9330, 33);
        rig.Device.ReadAnalogOutput(1).Should().Be(0);
        rig.Write(0x6312, 1);
        rig.Write(0x9330, -11);
        rig.Device.ReadAnalogOutput(1).Should().Be(-11);
        rig.Write(0x9300, 20);
        rig.Device.ReadAnalogOutput(1).Should().Be(20);
        await rig.StartAsync();
        await rig.StopAsync();
        rig.Write(0x9330, 10);
        rig.Device.ReadAnalogOutput(1).Should().Be(0);
        rig.Read(0x9330).Should().Be(0);
    }

    [Fact]
    public async Task Heartbeat_timeout_suspends_control_and_applies_output_fault_values_until_recovery()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = Controller | DigitalOutput });
        rig.Write(0x9402, 15);
        rig.Write(0x6422, 1);
        rig.Write(0x6200, 0x33);
        rig.Write(0x6207, 0x0F);
        await rig.StartAsync();
        rig.Node.AddHeartbeatConsumer(2, TimeSpan.FromMilliseconds(100));
        rig.Transmit(0x702, new[] { (byte)NmtState.Operational });
        await rig.FenceAsync();
        rig.Read(0x6410).Should().Be(150);
        rig.Advance(TimeSpan.FromMilliseconds(150));
        rig.Read(0x6410).Should().Be(0);
        rig.Read(0x6427).Should().Be(0);
        rig.Device.ReadDigitalOutputs(1).Should().Be(0x0F);
        rig.Transmit(0x702, new[] { (byte)NmtState.Operational });
        await rig.FenceAsync();
        rig.Read(0x6410).Should().Be(150);
        rig.Read(0x6427).Should().Be(1);
        rig.Device.ReadDigitalOutputs(1).Should().Be(0x33);
    }

    [Fact]
    public async Task Controller_sample_triggers_TPDO_even_if_the_output_stays_constant()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = Controller });
        await rig.WriteU32Async(0x1801, 1, Tpdo2);
        await rig.StartAsync();
        rig.Device.StepController(1, -3, TimeSpan.FromSeconds(1));
        await rig.DrainAsync();
        rig.Payloads(Tpdo2).Single().Should().Equal(0, 0, 253, 255, 255, 255, 0, 0);
    }

    [Fact]
    public void Validator_checks_width_access_and_finite_values_and_accepts_text()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Function = Cia404Function.Euromap75 });
        rig.Read(0x6E00, 0).Should().Be(0x0100014B);
        SdoAbortCode? Check(ushort index, params byte[] bytes) => rig.Device.ValidateWrite(index, 1, bytes, false).Abort;
        Check(0x6150, 1).Should().Be(SdoAbortCode.AttemptWriteReadOnly);
        Check(0x6126, 0, 0).Should().Be(SdoAbortCode.DataTypeLengthMismatch);
        Check(0x6126, 0, 0, 128, 127).Should().Be(SdoAbortCode.ValueRangeExceeded);
        Check(0x6126, 0, 0, 192, 127).Should().Be(SdoAbortCode.ValueRangeExceeded);
        rig.Od.AddRaw(0x61B0, 1, OdDataType.VisibleString, new byte[] { 65 }, OdAccess.ReadWrite, false);
        Check(0x61B0, 66, 67).Should().BeNull();
        rig.Od.AddU8(0x6199, 1, 0, OdAccess.ReadWrite, false);
        Check(0x6199, 42).Should().BeNull();
    }

    [Fact]
    public void Output_overflow_saturates_both_directions_and_recovers()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Blocks = AnalogOutput,
            ValueType = OdDataType.Integer16,
            EnableOnBoot = true,
        });
        rig.Write(0x7323, 3);
        rig.Write(0x7300, short.MaxValue);
        rig.Device.ReadAnalogOutput(1).Should().Be(short.MaxValue);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(1);
        rig.Write(0x7300, short.MinValue);
        rig.Device.ReadAnalogOutput(1).Should().Be(short.MinValue);
        rig.Write(0x7300, 0);
        rig.Device.ReadAnalogOutput(1).Should().Be(-1);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0);
    }

    [Fact]
    public void Unrepresentable_float_zero_does_not_store_infinity()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { ValueType = OdDataType.Real32, EnableOnBoot = true });
        rig.Write(0x6126, 2);
        rig.Sample(float.MaxValue);
        rig.Write(0x6125, Cia404Signatures.Zero);
        rig.Read(0x6127).Should().Be(0);
        rig.Read(0x6130).Should().Be(float.MaxValue);
        rig.Sample(10);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(1);
        rig.Write(0x6125, Cia404Signatures.Zero);
        rig.Read(0x6127).Should().Be(-20);
        rig.Od.ReadUnsigned(0x1001, 0).Should().Be(0);
    }

    [Fact]
    public void Digital_writes_preserve_the_direct_analog_field_until_a_new_process_value_arrives()
    {
        using var rig = new Cia404Rig(new Cia404Configuration
        {
            Blocks = DigitalOutput | AnalogOutput,
            EnableOnBoot = true,
        });
        rig.Write(0x9330, 33);
        rig.Write(0x6200, 1);
        rig.Device.ReadDigitalOutputs(1).Should().Be(1);
        rig.Device.ReadAnalogOutput(1).Should().Be(33);
        rig.Write(0x6202, 0x80);
        rig.Device.ReadDigitalOutputs(1).Should().Be(0x81);
        rig.Read(0x9330).Should().Be(33);
        rig.Read(0x9300).Should().Be(0);
        rig.Write(0x9300, 12);
        rig.Device.ReadAnalogOutput(1).Should().Be(12);
        rig.Device.ReadDigitalOutputs(1).Should().Be(0x81);
    }

    [Fact]
    public void Filter_and_signal_edits_latch_dictionary_changed_until_acknowledged()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { EnableOnBoot = true });
        rig.Od.AddU8(0x61A0, 1, 0, OdAccess.ReadWrite, false);
        rig.Od.AddRaw(0x61B0, 1, OdDataType.VisibleString, new byte[] { 65 }, OdAccess.ReadWrite, false);
        rig.Write(0x6161, 8);
        rig.Write(0x61A0, 1);
        rig.Read(0x6150).Should().Be((byte)Cia404InputStatus.DictionaryChanged);
        rig.Write(0x6160, 8);
        rig.Read(0x6150).Should().Be(0);
        rig.Od.WriteRaw(0x61B0, 1, new byte[] { 66 });
        rig.Settle();
        rig.Read(0x6150).Should().Be((byte)Cia404InputStatus.DictionaryChanged);
    }

    [Fact]
    public void Reset_flags_accept_only_boolean_bytes()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = Alarm });
        SdoAbortCode? Check(byte value) => rig.Device.ValidateWrite(0x6610, 0, new[] { value }, false).Abort;
        Check(0).Should().BeNull();
        Check(1).Should().BeNull();
        Check(2).Should().Be(SdoAbortCode.ValueRangeExceeded);
    }

    [Fact]
    public async Task Real32_calibration_distinguishes_adjacent_points_but_rejects_signed_zero_pairs()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { ValueType = OdDataType.Real32, TwoPointScaling = true });
        rig.Write(0x6120, 0);
        AbortCode(await rig.DownloadU32Async(0x6122, 1, 0x80000000)).Should().Be((uint)SdoAbortCode.ValueRangeExceeded);
        rig.Write(0x6122, float.Epsilon);
        rig.Read(0x6122).Should().Be(float.Epsilon);
    }

    [Fact]
    public void Sensor_fault_blocks_zero_and_tare_for_both_command_paths()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { EnableOnBoot = true });
        rig.Write(0x6127, 3);
        rig.Write(0x9138, 4);
        rig.Write(0x6161, 14);
        rig.Sample(10);
        rig.Sample(999, fault: true);
        rig.Write(0x6125, Cia404Signatures.Zero);
        rig.Write(0x6139, Cia404Signatures.Tare);
        rig.Write(0x6160, 14);
        rig.Read(0x6127).Should().Be(3);
        rig.Read(0x9138).Should().Be(4);
        rig.Read(0x6150).Should().Be((byte)Cia404InputStatus.Invalid);
        rig.Sample(15);
        rig.Read(0x9130).Should().Be(18);
        rig.Read(0x9140).Should().Be(14);
        rig.Write(0x6160, 4);
        rig.Read(0x9140).Should().Be(0);
    }

    [Fact]
    public void Writes_in_other_numeric_banks_do_not_recalculate_the_selected_bank()
    {
        using var rig = new Cia404Rig(new Cia404Configuration { Blocks = AnalogInput | AnalogOutput, EnableOnBoot = true });
        rig.Od.AddRaw(0x7300, 1, OdDataType.Integer16, new byte[2], OdAccess.ReadWrite, false);
        rig.Od.AddRaw(0x6138, 1, OdDataType.Real32, new byte[4], OdAccess.ReadWrite, false);
        rig.Write(0x9330, 33);
        rig.Write(0x7300, 10);
        rig.Device.ReadAnalogOutput(1).Should().Be(33);
        rig.Write(0x6138, 3.5);
        rig.Read(0x6150).Should().Be(0);
        rig.Write(0x9138, 7);
        rig.Read(0x6150).Should().Be((byte)Cia404InputStatus.DictionaryChanged);
    }
}
