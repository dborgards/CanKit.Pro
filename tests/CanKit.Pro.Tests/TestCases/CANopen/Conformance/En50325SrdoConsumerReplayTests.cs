using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplayDevice;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using Told = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.SrdoEvent;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-038, FR-CO-040. Vectors for the en50325-5.srdo.consumer register. The device and the
// application's objects are SrdoReplayDevice's. Unless a vector says otherwise SRDO 1 is the
// one to receive: on 153h and 154h into 2000h:00, with an SCT of 50 ms and an SRVT of 20 ms.
// The frames of the producer are written out from Figure 9 of EN 50325-5:2010.
//
// What reaches the application is seen twice: as the indication of the SRDO with the data of
// its first frame, and in the mapped objects, which are read by SDO.
public class En50325SrdoConsumerReplayTests
{
    private static Task Run(string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SrdoConsumer, rule, vector, Create, steps);

    // SRDO 1 to receive, and the configuration finished.
    private static Step[] Consumer(ushort signature = 0xBAB9, ushort sct = 50, byte srvt = 20, params uint[] objects) =>
        [PowerOn, .. Configure(1, Receive, sct, srvt, 0x153, 0x154, signature, objects.Length == 0 ? [U8] : objects), Finish];

    // The same in operational. The application is told that nothing is received yet.
    private static Step[] Waiting(ushort signature = 0xBAB9, ushort sct = 50, byte srvt = 20, params uint[] objects) =>
        [.. Consumer(signature, sct, srvt, objects), Start(Told(1, Told.NotReceived))];

    // The same with the SRDO received once, with 5Ah.
    private static Step[] Received() => [.. Waiting(), First("5A"), Second("A5", Told(1, Told.Valid), Got("5A"))];

    // The first and the second frame of SRDO 1.
    private static Step First(string data, params NodeReplay.Observation[] seen) => Frame(0x153, data, seen);

    private static Step Second(string data, params NodeReplay.Observation[] seen) => Frame(0x154, data, seen);

    // The reception signalled to the application, with the data of the first frame.
    private static NodeReplay.Observation Got(string data, int srdo = 1) => new NodeReplay.Srdo(srdo, data);

    private static NodeReplay.Observation Emcy(ushort code) => On(0x0AA, $"{code & 0xFF:X2}{code >> 8:X2}11{0:X10}");

    // The emergency that tells that no error is left (CiA 301, error code 0000h).
    private static readonly NodeReplay.Observation NoError = On(0x0AA, "0000000000000000");

    private static Step Is8(byte value) => Rd(0x2000, 0, 1, value);

    private static Step Is16(ushort value) => Rd(0x2001, 0, 2, value);

    [Fact]
    public async Task An_Srdo_Received_Goes_To_The_Mapped_Objects_And_Is_Signalled()
    {
        await Run("RECEIVE", "first-srdo",
            [.. Waiting(), First("5A").Act(), Second("A5", Told(1, Told.Valid), Got("5A")).Act(), Is8(0x5A).Check()]);
        await Run("RECEIVE", "next-srdo",
            [.. Received(), First("C3").Act(), Second("3C", Got("C3")).Act(), Is8(0xC3).Check()]);
        await Run("RECEIVE", "all-zero", [.. Received(), First("00").Act(), Second("FF", Got("00")).Act(), Is8(0x00).Check()]);
        await Run("RECEIVE", "all-ones", [.. Received(), First("FF").Act(), Second("00", Got("FF")).Act(), Is8(0xFF).Check()]);
    }

    [Fact]
    public async Task Each_Mapped_Object_Gets_Its_Bytes()
    {
        // UNSIGNED8 and UNSIGNED16, the latter low byte first.
        await Run("MAPPING", "two-objects",
            [.. Waiting(0x62DE, 50, 20, U8, U16), First("5A3412").Act(), Second("A5CBED", Told(1, Told.Valid), Got("5A3412")).Act(),
            Is8(0x5A).Check(), Is16(0x1234).Check()]);
        await Run("MAPPING", "eight-bytes",
            [.. Waiting(0x7F4B, 50, 20, A32, B32), First("0102030405060708").Act(),
            Second("FEFDFCFBFAF9F8F7", Told(1, Told.Valid), Got("0102030405060708")).Act(),
            Rd(0x2004, 0, 4, 0x04030201).Check(), Rd(0x2005, 0, 4, 0x08070605).Check()]);
    }

    [Theory]
    [InlineData("one-bit", "5A", "A4")]
    [InlineData("the-same-data", "5A", "5A")]
    [InlineData("no-bit-inverted-of-zero", "00", "00")]
    [InlineData("one-byte-more", "5A", "A5FF")]
    [InlineData("one-byte-less", "5A77", "A5")]
    [InlineData("no-data", "5A", "")]
    public Task A_Second_Frame_That_Is_Not_The_Inverse_Moves_No_Data(string vector, string first, string second) =>
        Run("INVERSE", vector,
            [.. Waiting(), First(first).Act(), Second(second, Told(1, Told.Mismatch)).Act(), Is8(0x11).Check()]);

    [Fact]
    public Task A_Wrong_Bit_In_The_Last_Of_Eight_Bytes_Moves_No_Data() =>
        Run("INVERSE", "one-bit-in-the-last-of-eight-bytes",
            [.. Waiting(0x7F4B, 50, 20, A32, B32), First("0102030405060708").Act(), Second("FEFDFCFBFAF9F8F6", Told(1, Told.Mismatch)).Act(),
            Rd(0x2004, 0, 4, 0x44332211).Check(), Rd(0x2005, 0, 4, 0x88776655).Check()]);

    [Fact]
    public async Task The_Sct_Event_Follows_When_The_Sct_Has_Elapsed()
    {
        await Run("SCT", "after-an-srdo", [.. Received(), Tick(49).Act(), Tick(1, Told(1, Told.Sct)).Act(), Tick(1000).Check()]);
        await Run("SCT", "1-ms", [.. Waiting(0x5316, 1, 1), First("5A"), Second("A5", Told(1, Told.Valid), Got("5A")), Tick(1, Told(1, Told.Sct)).Act()]);
        await Run("SCT", "65535-ms",
            [.. Waiting(0x2956, 65535), First("5A"), Second("A5", Told(1, Told.Valid), Got("5A")), Tick(65534).Act(), Tick(1, Told(1, Told.Sct)).Act()]);
    }

    [Fact]
    public Task The_Sct_Counts_Anew_From_Every_Srdo() =>
        Run("SCT.RESTART", "received-in-its-last-millisecond",
            [.. Received(), Tick(49), First("C3"), Second("3C", Got("C3")).Act(), Tick(49).Act(), First("5A").Act(), Second("A5", Got("5A")).Act(),
            Tick(49).Act(), Tick(1, Told(1, Told.Sct)).Act()]);

    [Fact]
    public async Task The_Srvt_Event_Follows_When_The_Srvt_Has_Elapsed()
    {
        await Run("SRVT", "second-frame-in-its-last-millisecond",
            [.. Received(), First("C3"), Tick(19).Act(), Second("3C", Got("C3")).Act(), Is8(0xC3).Check()]);
        await Run("SRVT", "elapsed",
            [.. Received(), First("C3"), Tick(19).Act(), Tick(1, Told(1, Told.Srvt)).Act(), Is8(0x5A).Check()]);
        await Run("SRVT", "1-ms", [.. Waiting(0x3295, 50, 1), First("5A"), Tick(1, Told(1, Told.Srvt)).Act()]);
        await Run("SRVT", "255-ms", [.. Waiting(0x9E2D, 500, 255), First("5A"), Tick(254).Act(), Tick(1, Told(1, Told.Srvt)).Act()]);
    }

    [Fact]
    public async Task Of_A_Longer_Srdo_The_First_Bytes_Are_Moved()
    {
        await Run("LENGTH.LONG", "one-byte-more",
            [.. Waiting(), First("5A77").Act(), Second("A588", Told(1, Told.Valid), Got("5A77")).Act(), Is8(0x5A).Check()]);
        await Run("LENGTH.LONG", "eight-bytes",
            [.. Waiting(), First("5A01020304050607").Act(), Second("A5FEFDFCFBFAF9F8", Told(1, Told.Valid), Got("5A01020304050607")).Act(), Is8(0x5A).Check()]);
    }

    [Fact]
    public async Task A_Shorter_Srdo_Is_Not_Moved_And_An_Emergency_Is_Sent()
    {
        await Run("LENGTH.SHORT", "one-byte-less",
            [.. Waiting(0x62DE, 50, 20, U8, U16), First("5A34").Act(), Second("A5CB", Emcy(0x8210)).Act(), Is8(0x11).Check(), Is16(0x2222).Check()]);
        await Run("LENGTH.SHORT", "no-data",
            [.. Waiting(), First("").Act(), Second("", Emcy(0x8210)).Act(), Is8(0x11).Check()]);
    }

    [Theory]
    [InlineData("first-can-id", 0x153)]
    [InlineData("second-can-id", 0x154)]
    public Task A_Remote_Frame_Is_No_Frame_Of_The_Srdo(string vector, int id) =>
        Run("NO-RTR", vector,
            [.. Received(), First("C3"), new Step(new NodeReplay.Poll(id)).Act(), Second("3C", Got("C3")).Check(), Tick(49).Check(), Tick(1, Told(1, Told.Sct)).Check()]);

    [Fact]
    public async Task An_Srdo_Is_Received_In_Operational_Only()
    {
        await Run("NMT", "pre-operational",
            [.. Consumer(), First("5A").Act(), Second("A5").Act(), Tick(1000).Act(), Is8(0x11).Check()]);
        await Run("NMT", "stopped",
            [.. Received(), Stop(Told(1, Told.NotOperational)), First("C3").Act(), Second("3C").Act(), Tick(1000).Act(),
            Start(Told(1, Told.NotReceived)).Check(), Is8(0x5A).Check()]);
        await Run("NMT", "back-in-pre-operational",
            [.. Received(), PreOp(Told(1, Told.NotOperational)), First("C3").Act(), Second("3C").Act(), Tick(1000).Act(), Is8(0x5A).Check()]);
        // The first frame was received in operational, the second is not.
        await Run("NMT", "between-the-two-frames",
            [.. Received(), First("C3"), PreOp(Told(1, Told.NotOperational)).Act(), Second("3C").Act(), Tick(1000).Check(), Is8(0x5A).Check()]);
    }

    [Fact]
    public async Task Only_An_Srdo_Valid_For_Receive_Is_Received()
    {
        await Run("DIRECTION", "deleted",
            PowerOn, Wr(0x1301, 1, 1, Deleted), Finish, Start(), First("5A").Act(), Second("A5").Act(), Tick(1000).Check(), Is8(0x11).Check());
        await Run("DIRECTION", "for-transmit",
            [PowerOn, .. Configure(1, Transmit, 25, 20, 0x153, 0x154, 0x97C2, U8), Finish, Start(Told(1, Told.Valid)),
            First("5A").Act(), Second("A5").Act(), Is8(0x11).Check()]);
    }

    [Fact]
    public async Task The_Sct_Counts_From_The_Entry_Into_Operational()
    {
        await Run("P-START", "never-received",
            [.. Consumer(), Start(Told(1, Told.NotReceived)).Act(), Tick(49).Check(), Tick(1, Told(1, Told.Sct)).Check(), Tick(1000).Check()]);
        await Run("P-START", "received-in-its-last-millisecond",
            [.. Consumer(), Start(Told(1, Told.NotReceived)).Act(), Tick(49).Check(), First("5A").Check(),
            Second("A5", Told(1, Told.Valid), Got("5A")).Check(), Tick(49).Check(), Tick(1, Told(1, Told.Sct)).Check()]);
    }

    [Fact]
    public async Task An_Srdo_Received_After_An_Event_Is_Valid_Again()
    {
        await Run("P-RECOVER", "after-an-sct-event",
            [.. Received(), Tick(50, Told(1, Told.Sct)), First("C3").Act(), Second("3C", Told(1, Told.Valid), Got("C3")).Act(),
            Is8(0xC3).Check(), Tick(49).Check(), Tick(1, Told(1, Told.Sct)).Check()]);
        await Run("P-RECOVER", "after-an-srvt-event",
            [.. Received(), First("C3"), Tick(20, Told(1, Told.Srvt)), First("C3").Act(), Second("3C", Told(1, Told.Valid), Got("C3")).Act(), Is8(0xC3).Check()]);
        await Run("P-RECOVER", "after-a-wrong-inverse",
            [.. Received(), First("C3"), Second("C3", Told(1, Told.Mismatch)), First("C3").Act(), Second("3C", Told(1, Told.Valid), Got("C3")).Act(), Is8(0xC3).Check()]);
    }

    [Fact]
    public Task A_Wrong_Inverse_Is_Told_And_Leaves_The_Sct_Running() =>
        Run("P-INVERSE", "ten-ms-after-an-srdo",
            [.. Received(), Tick(10), First("C3").Act(), Second("C3", Told(1, Told.Mismatch)).Act(), Is8(0x5A).Check(),
            Tick(39).Check(), Tick(1, Told(1, Told.Sct)).Check()]);

    [Fact]
    public async Task A_Second_Frame_Without_A_First_Is_Out_Of_Order()
    {
        await Run("P-ORDER", "after-an-srdo", [.. Received(), Second("3C", Told(1, Told.OutOfOrder)).Act(), Is8(0x5A).Check()]);
        await Run("P-ORDER", "after-an-sct-event", [.. Received(), Tick(50, Told(1, Told.Sct)), Second("3C", Told(1, Told.OutOfOrder)).Act()]);
        // Nothing seen yet: the consumer came between the two frames of a producer that runs.
        await Run("P-ORDER", "before-the-first-srdo",
            [.. Waiting(), Second("3C").Act(), First("C3").Check(), Second("3C", Told(1, Told.Valid), Got("C3")).Check()]);
        // And the SCT runs on through it, from the entry into operational.
        await Run("P-ORDER", "before-the-first-srdo-the-sct-runs-on",
            [.. Waiting(), Tick(40), Second("3C").Act(), Tick(9).Check(), Tick(1, Told(1, Told.Sct)).Check()]);
    }

    [Fact]
    public async Task A_Later_First_Frame_Takes_The_Place_Of_The_Earlier()
    {
        await Run("P-REPLACE", "its-inverse-completes",
            [.. Received(), First("C3"), First("99").Act(), Second("66", Got("99")).Act(), Is8(0x99).Check()]);
        await Run("P-REPLACE", "the-inverse-of-the-earlier-does-not",
            [.. Received(), First("C3"), First("99").Act(), Second("3C", Told(1, Told.Mismatch)).Act(), Is8(0x5A).Check()]);
        // 15 ms after the earlier first frame the later one comes, and it has its own 20 ms.
        await Run("P-REPLACE", "the-srvt-counts-from-it",
            [.. Received(), First("C3"), Tick(15), First("99").Act(), Tick(19).Check(), Tick(1, Told(1, Told.Srvt)).Check()]);
    }

    [Fact]
    public Task A_Second_Frame_After_The_Srvt_Event_Completes_Nothing() =>
        Run("P-SRVT.LATE", "one-ms-late",
            [.. Received(), First("C3"), Tick(20, Told(1, Told.Srvt)), Second("3C", Told(1, Told.OutOfOrder)).Act(), Is8(0x5A).Check()]);

    [Fact]
    public async Task A_Short_Srdo_Is_Reported_Once_And_Is_Not_Received()
    {
        await Run("P-SHORT", "several-in-a-row",
            [.. Received(), First(""), Second("", Emcy(0x8210)), First("").Act(), Second("").Act(),
            First("C3").Check(), Second("3C", NoError, Got("C3")).Check(), First("").Check(), Second("", Emcy(0x8210)).Check()]);
        // 10 ms after the SRDO a short one comes. The SCT is the one of the SRDO before it.
        await Run("P-SHORT", "the-sct-runs-on",
            [.. Received(), Tick(10), First("").Act(), Second("", Emcy(0x8210)).Act(), Tick(39).Check(), Tick(1, Told(1, Told.Sct)).Check()]);
    }

    [Fact]
    public async Task An_Srdo_Whose_Configuration_Is_Not_Valid_Is_Not_Received()
    {
        await Run("P-CONFIG", "not-finished",
            [PowerOn, .. Configure(1, Receive, 50, 20, 0x153, 0x154, 0xBAB9, U8),
            Start(Told(1, Told.ConfigurationInvalid)).Act(), First("5A").Check(), Second("A5").Check(), Tick(1000).Check(), Is8(0x11).Check()]);
        await Run("P-CONFIG", "another-signature",
            [PowerOn, .. Configure(1, Receive, 50, 20, 0x153, 0x154, 0xBAB8, U8), Finish,
            Start(Told(1, Told.ConfigurationInvalid)).Act(), First("5A").Check(), Second("A5").Check(), Tick(1000).Check(), Is8(0x11).Check()]);
    }

    [Fact]
    public Task The_Application_Is_Told_When_The_Reception_Ends() =>
        Run("P-TOLD", "stop-and-start",
            [.. Received(), Stop(Told(1, Told.NotOperational)).Act(), Start(Told(1, Told.NotReceived)).Act(), PreOp(Told(1, Told.NotOperational)).Act()]);
}
