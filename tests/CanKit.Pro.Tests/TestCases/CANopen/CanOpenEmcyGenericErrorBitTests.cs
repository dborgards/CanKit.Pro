using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// FR-CO-011, #748: the generic error, bit 0 of the error register, "shall be signaled at any error
// situation" (CiA 301 v4.2.0 §7.5.2.2, Table 54). The node adds it to the application's part of the
// register on both routes it arrives by, SendEmcyAsync and a write of 1001h through the dictionary:
// whenever that part names an error, and when an error code outside the class 00xxh is reported
// with an empty register. It changes nothing else: the error code, the number of EMCYs, bit 6
// (#566) and what another node sends are as they were.
public partial class CanOpenPdoEngineTests
{
    [Theory]
    [InlineData(0x10, 0x11)] // communication
    [InlineData(0x02, 0x03)] // current
    [InlineData(0x80, 0x81)] // manufacturer-specific
    [InlineData(0x3E, 0x3F)] // every specific bit below the reserved one
    [InlineData(0x01, 0x01)]
    [InlineData(0x11, 0x11)]
    public async Task SendEmcyAsync_Signals_The_Generic_Error_With_Every_Specific_One(int passed, int expected)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync(0x8100, (byte)passed).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, 0x8100, (byte)expected);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be((uint)expected);
        rig.Wire.Count(EmcyId).Should().Be(1, "the bit is added to the EMCY the application ordered, not sent in one of its own");
    }

    [Theory]
    [InlineData(0x1000)]
    [InlineData(0x8100)]
    [InlineData(0x0100)] // the lowest code outside the class 00xxh
    [InlineData(0xFF00)]
    public async Task A_Specific_Error_Code_With_An_Empty_Register_Is_An_Error_Situation(int code)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync((ushort)code, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, (ushort)code, 0x01);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x01);
    }

    [Theory]
    [InlineData(0x0000)]
    [InlineData(0x0001)]
    [InlineData(0x00FF)] // the highest code of the class "error reset or no error"
    public async Task A_Code_Of_The_Class_Error_Reset_Or_No_Error_With_An_Empty_Register_Signals_None(int code)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync((ushort)code, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, (ushort)code, 0x00);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00);
    }

    [Theory]
    [InlineData(0x40, 0x01)] // nothing but the reserved bit, beside an error code
    [InlineData(0x50, 0x11)]
    [InlineData(0xC0, 0x81)]
    public async Task The_Reserved_Bit_6_Stays_Masked_Beside_The_Generic_Error(int passed, int expected)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync(0x1000, (byte)passed).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, 0x1000, (byte)expected);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be((uint)expected);
    }

    [Fact]
    public async Task Error_Code_And_Manufacturer_Field_Are_Transmitted_As_Passed()
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync(0x8130, 0x10, new byte[] { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5 }).WaitAsync(ShortTimeout);
        await rig.Wire.WaitForCountAsync(EmcyId, 1);
        rig.Wire.Payloads(EmcyId)[0].Should().Equal(0x30, 0x81, 0x11, 0xA1, 0xB2, 0xC3, 0xD4, 0xE5);
        rig.Wire.Count(EmcyId).Should().Be(1);
    }

    [Fact]
    public async Task An_Error_Reset_Keeps_The_Generic_Error_With_The_Errors_That_Remain()
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync(0x2310, 0x06).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, 0x2310, 0x07);

        // Figure 37, transition 2: the voltage error is gone, the current error remains.
        await rig.Node.SendEmcyAsync(ErrorReset, 0x02).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 2, ErrorReset, 0x03);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x03);

        // Transition 4: all errors are repaired.
        await rig.Node.SendEmcyAsync(ErrorReset, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 3, ErrorReset, 0x00);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00);
        rig.Wire.Count(EmcyId).Should().Be(3);
    }

    // The application's errors and the node's own are independent: each stands until its own reset
    // and is ended by nothing else, whichever of the two was raised first and whichever is reset
    // first. The application's register is 00h (an error code alone), 04h, or 10h, the very bit the
    // node's communication error sets too. The node's error is a controller overrun, 8110h.
    private static async Task<EmcyInhibitRig> WithBothErrorsAsync(int passed, int applications, bool nodeErrorFirst)
    {
        var rig = new EmcyInhibitRig(new CanOpenNodeOptions { EmitControllerOverrunEmcy = true });
        try
        {
            if (nodeErrorFirst)
            {
                rig.Bus.RaiseErrorFrame(new StubErrorInfo { ControllerStatus = CanControllerStatus.RxOverflow });
                await ExpectEmcyAsync(rig.Wire, 1, 0x8110, Communication);
                await rig.Node.SendEmcyAsync(0x3000, (byte)passed).WaitAsync(ShortTimeout);
                await ExpectEmcyAsync(rig.Wire, 2, 0x3000, (byte)(applications | Communication));
            }
            else
            {
                await rig.Node.SendEmcyAsync(0x3000, (byte)passed).WaitAsync(ShortTimeout);
                await ExpectEmcyAsync(rig.Wire, 1, 0x3000, (byte)applications);
                rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be((uint)applications);
                rig.Bus.RaiseErrorFrame(new StubErrorInfo { ControllerStatus = CanControllerStatus.RxOverflow });
                await ExpectEmcyAsync(rig.Wire, 2, 0x8110, (byte)(applications | Communication));
            }
            rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be((uint)(applications | Communication));
            return rig;
        }
        catch
        {
            rig.Dispose();
            throw;
        }
    }

    [Theory]
    [InlineData(0x00, 0x01, false)]
    [InlineData(0x00, 0x01, true)]
    [InlineData(0x04, 0x05, false)]
    [InlineData(0x04, 0x05, true)]
    [InlineData(0x10, 0x11, false)]
    [InlineData(0x10, 0x11, true)]
    public async Task The_Applications_Reset_Leaves_The_Nodes_Error_And_The_Nodes_Reset_Then_Clears_The_Register(
        int passed, int applications, bool nodeErrorFirst)
    {
        using var rig = await WithBothErrorsAsync(passed, applications, nodeErrorFirst);

        // The application's error is gone. The overrun is not: Figure 37, transition 2.
        await rig.Node.SendEmcyAsync(ErrorReset, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 3, ErrorReset, Communication);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(Communication);

        // Now the node's: transition 4.
        rig.Node.AcknowledgeControllerOverrun();
        await ExpectEmcyAsync(rig.Wire, 4, ErrorReset, 0x00);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00);
        rig.Wire.Count(EmcyId).Should().Be(4);
    }

    [Theory]
    [InlineData(0x00, 0x01, false)]
    [InlineData(0x00, 0x01, true)]
    [InlineData(0x04, 0x05, false)]
    [InlineData(0x04, 0x05, true)]
    [InlineData(0x10, 0x11, false)]
    [InlineData(0x10, 0x11, true)]
    public async Task The_Nodes_Reset_Leaves_The_Applications_Error_And_The_Applications_Reset_Then_Clears_The_Register(
        int passed, int applications, bool nodeErrorFirst)
    {
        using var rig = await WithBothErrorsAsync(passed, applications, nodeErrorFirst);

        // The node's error ends while the application's still stands: transition 2, with the
        // application's part as it was reported, the generic error included.
        rig.Node.AcknowledgeControllerOverrun();
        await ExpectEmcyAsync(rig.Wire, 3, ErrorReset, (byte)applications);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be((uint)applications);

        // Only the application ends its own error: transition 4.
        await rig.Node.SendEmcyAsync(ErrorReset, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 4, ErrorReset, 0x00);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00);
        rig.Wire.Count(EmcyId).Should().Be(4);
    }

    [Theory]
    [InlineData(NmtCommand.ResetNode)]
    [InlineData(NmtCommand.ResetCommunication)]
    public async Task An_Application_Error_Stands_Across_An_Nmt_Reset_Until_The_Application_Resets_It(NmtCommand reset)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await rig.Node.SendEmcyAsync(0x3000, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, 0x3000, 0x01);

        await Inject(rig.Node, CanOpenCobId.NmtCommand, (byte)reset, Device);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x01, "the reset does not know that the application's error has ended");
        rig.Wire.Count(EmcyId).Should().Be(1, "and it reports nothing");

        await rig.Node.SendEmcyAsync(ErrorReset, 0x00).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 2, ErrorReset, 0x00);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00);
    }

    [Fact]
    public async Task An_Emcy_Held_In_Stopped_Leaves_With_The_Generic_Error()
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        await Inject(rig.Node, CanOpenCobId.NmtCommand, (byte)NmtCommand.Stop, Device);
        await rig.Node.SendEmcyAsync(0x8100, 0x10).WaitAsync(ShortTimeout);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00, "nothing has been transmitted yet");
        await Inject(rig.Node, CanOpenCobId.NmtCommand, (byte)NmtCommand.Start, Device);
        await ExpectEmcyAsync(rig.Wire, 1, 0x8100, 0x11);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x11);
    }

    [Theory]
    [InlineData(0x10, 0x11)]
    [InlineData(0x80, 0x81)]
    [InlineData(0x50, 0x11)] // bit 6 cleared first, then the generic error beside what is left
    [InlineData(0x40, 0x00)] // nothing but the reserved bit names no error
    [InlineData(0x00, 0x00)]
    [InlineData(0x01, 0x01)]
    public async Task A_Local_Write_Of_1001h_Is_Stored_With_The_Generic_Error(int written, int expected)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions { EmitControllerOverrunEmcy = true });
        rig.Node.ObjectDictionary.WriteUnsigned(0x1001, 0, (uint)written);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be((uint)expected);
        rig.Wire.Count(EmcyId).Should().Be(0, "a write of the register is no error event");
        // The stored value is the application's part, which the node's own next EMCY carries.
        rig.Bus.RaiseErrorFrame(new StubErrorInfo { ControllerStatus = CanControllerStatus.RxOverflow });
        await ExpectEmcyAsync(rig.Wire, 1, 0x8110, (byte)(expected | Communication));
    }

    [Fact]
    public void A_Write_Of_1001h_Without_The_Generic_Error_Is_Reported_Once_With_The_Stored_Value()
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        var seen = new System.Collections.Generic.List<uint>();
        var od = rig.Node.ObjectDictionary;
        Action<ushort, byte> observe = (index, _) => { if (index == 0x1001) seen.Add(od.ReadUnsigned(0x1001, 0)); };
        od.EntryWritten += observe;
        try
        {
            var written = new byte[] { 0x10 };
            od.WriteRaw(0x1001, 0, written);
            written[0].Should().Be(0x10, "the caller's array is not changed");
        }
        finally { od.EntryWritten -= observe; }
        seen.Should().Equal(0x11u);
    }

    [Fact]
    public void A_Described_1001h_Default_Without_The_Generic_Error_Is_Completed_And_Reported()
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions(), ErrorRegisterDescription("rw", "0x10"));
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x11);
        var finding = rig.Node.DeviceDescription!.Findings.Should().ContainSingle(f => f.Index == 0x1001).Which;
        finding.Outcome.Should().Be(DeviceDescriptionOutcome.Corrected);
        finding.Reason.Should().Contain("bit 0").And.Contain("11h");
    }

    [Fact]
    public void A_Described_1001h_Default_With_The_Reserved_Bit_Names_That_Bit_In_Its_Finding()
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions(), ErrorRegisterDescription("rw", "0x50"));
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x11);
        var finding = rig.Node.DeviceDescription!.Findings.Should().ContainSingle(f => f.Index == 0x1001).Which;
        finding.Reason.Should().Contain("bit 6").And.Contain("11h");
    }

    [Theory]
    [InlineData("0x11")]
    [InlineData("0")]
    public void A_Described_1001h_Default_That_Is_A_Register_Of_Table_54_Raises_No_Finding(string value)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions(), ErrorRegisterDescription("rw", value));
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(Convert.ToUInt32(value, value.StartsWith("0x", StringComparison.Ordinal) ? 16 : 10));
        rig.Node.DeviceDescription!.Findings.Should().NotContain(f => f.Index == 0x1001);
    }

    [Theory]
    [InlineData(0x10)] // a specific error without the generic one: what the sender put on the bus
    [InlineData(0x40)] // the reserved bit
    [InlineData(0x00)]
    public async Task A_Received_Emcy_Of_Another_Node_Is_Passed_On_Unchanged(int register)
    {
        using var rig = new EmcyInhibitRig(new CanOpenNodeOptions());
        // The event is delivered behind the frame's handling, not within it: wait for it.
        var arrived = new TaskCompletionSource<EmcyMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Node.EmcyReceived += (_, e) => arrived.TrySetResult(e.Message);
        byte[] frame = { 0x00, 0x81, (byte)register, 0xA1, 0xB2, 0xC3, 0xD4, 0xE5 };
        await Inject(rig.Node, CanOpenCobId.Emcy(0x22), frame);

        var received = await arrived.Task.WaitAsync(ShortTimeout);
        received.ProducerNodeId.Should().Be(0x22);
        received.ErrorCode.Should().Be(0x8100);
        received.ErrorRegister.Should().Be((byte)register);
        received.ManufacturerSpecific.Should().Equal(0xA1, 0xB2, 0xC3, 0xD4, 0xE5);
        rig.Node.ObjectDictionary.ReadUnsigned(0x1001, 0).Should().Be(0x00, "another node's error is not this node's");
        rig.Wire.Count(EmcyId).Should().Be(0);
    }
}
