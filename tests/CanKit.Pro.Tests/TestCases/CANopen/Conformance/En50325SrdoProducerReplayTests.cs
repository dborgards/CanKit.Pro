using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplayDevice;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using Told = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.SrdoEvent;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-038, FR-CO-039. Vectors for the en50325-5.srdo.producer register. The device and the
// application's objects are SrdoReplayDevice's. Unless a vector says otherwise SRDO 1 is the
// one to transmit: 2000h:00 (11h) every 25 ms on 153h and 154h. Every frame is written out from
// Figure 9 of EN 50325-5:2010: the SR application data, and the same data with every bit
// inverted.
//
// The device has node-ID 2Ah, so its first cyclic transmission follows 21 ms after the entry
// into operational (P-FIRST); the vectors of the other rules begin after it.
public class En50325SrdoProducerReplayTests
{
    private static Task Run(string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SrdoProducer, rule, vector, Create, steps);

    // SRDO 1 with one object or more, every `refresh` ms on its default CAN-IDs, and the
    // configuration finished.
    private static Step[] Producer(ushort signature, ushort refresh = 25, params uint[] objects) =>
        [PowerOn, .. Configure(1, Transmit, refresh, 20, 0x153, 0x154, signature, objects.Length == 0 ? [U8] : objects), Finish];

    // The same, in operational and with its first cyclic transmission behind it.
    private static Step[] Running(ushort signature = 0x97C2, ushort refresh = 25, string data = "11", string inverted = "EE", params uint[] objects) =>
        [.. Producer(signature, refresh, objects), Start(Told(1, Told.Valid)), Tick(21, Pair(data, inverted))];

    // The two frames of SRDO 1.
    private static NodeReplay.Observation[] Pair(string data, string inverted, uint id = 0x153) => [On(id, data), On(id + 1, inverted)];

    private static NodeReplay.Observation[] Pair() => Pair("11", "EE");

    // The application writes one of its objects.
    private static Step Set(int index, uint value, params NodeReplay.Observation[] seen) => new(new NodeReplay.Set(index, 0, value), seen);

    [Fact]
    public async Task An_Srdo_Leaves_With_Every_Refresh_Time()
    {
        await Run("CYCLIC", "25-ms",
            [.. Running(), Tick(24).Act(), Tick(1, Pair()).Act(), Tick(24).Act(), Tick(1, Pair()).Act(), Tick(25, Pair()).Act()]);
        await Run("CYCLIC", "1-ms",
            [.. Running(0x7427, 1), Tick(1, Pair()).Act(), Tick(1, Pair()).Act(), Tick(1, Pair()).Act()]);
        await Run("CYCLIC", "65535-ms",
            [.. Running(0x864B, 65535), Tick(65534).Act(), Tick(1, Pair()).Act(), Tick(65534).Act(), Tick(1, Pair()).Act()]);
    }

    [Fact]
    public async Task An_Srdo_Is_Two_Frames_With_Nothing_Between_Them()
    {
        await Run("PAIR", "one-srdo", [.. Producer(0x97C2), Start(Told(1, Told.Valid)), Tick(21, On(0x153, "11"), On(0x154, "EE")).Act()]);
        // SRDO 2 with 2001h:00 on 101h and 102h, due at the same instants as SRDO 1.
        await Run("PAIR", "two-srdos-due-together",
            [.. Producer(0x97C2), .. Configure(2, Transmit, 25, 20, 0x101, 0x102, 0x1729, U16), Finish,
            Start(Told(1, Told.Valid), Told(2, Told.Valid)),
            Tick(21, On(0x153, "11"), On(0x154, "EE"), On(0x101, "2222"), On(0x102, "DDDD")).Act(),
            Tick(25, On(0x153, "11"), On(0x154, "EE"), On(0x101, "2222"), On(0x102, "DDDD")).Act()]);
    }

    [Theory]
    [InlineData("one-byte", 0x5Au, "5A", "A5")]
    [InlineData("all-zero", 0x00u, "00", "FF")]
    [InlineData("all-ones", 0xFFu, "FF", "00")]
    [InlineData("one-bit", 0x80u, "80", "7F")]
    public Task The_Second_Frame_Is_The_First_With_Every_Bit_Inverted(string vector, uint value, string data, string inverted) =>
        Run("PAIR.INVERTED", vector, [.. Running(), Set(0x2000, value, Pair(data, inverted)), Tick(25, Pair(data, inverted)).Act()]);

    [Fact]
    public Task The_Second_Frame_Of_Eight_Bytes_Is_Inverted_In_Every_Byte() =>
        Run("PAIR.INVERTED", "eight-bytes",
            [.. Running(0x611D, 25, "1122334455667788", "EEDDCCBBAA998877", A32, B32), Tick(25, Pair("1122334455667788", "EEDDCCBBAA998877")).Act()]);

    [Theory]
    [InlineData("lowest", 0x101u, 0x781C)]
    [InlineData("highest", 0x17Fu, 0x847A)]
    [InlineData("default", 0x153u, 0x97C2)]
    public Task The_First_Frame_Is_On_The_Odd_Can_Id_And_The_Second_On_The_Next(string vector, uint id, int signature) =>
        Run("PAIR.IDS", vector,
            [PowerOn, .. Configure(1, Transmit, 25, 20, id, id + 1, (ushort)signature, U8), Finish,
            Start(Told(1, Told.Valid)), Tick(21, Pair("11", "EE", id)).Act(), Tick(25, Pair("11", "EE", id)).Act()]);

    [Fact]
    public async Task The_First_Frame_Carries_The_Mapped_Objects()
    {
        await Run("DATA", "one-object", [.. Running(), Tick(25, Pair("11", "EE")).Act()]);
        // UNSIGNED8 and UNSIGNED16, the latter low byte first.
        await Run("DATA", "two-objects",
            [.. Producer(0x7C88, 25, U8, U16), Set(0x2001, 0x1234), Start(Told(1, Told.Valid)), Tick(21, Pair("113412", "EECBED")).Act()]);
        await Run("DATA", "eight-bytes",
            [.. Producer(0x611D, 25, A32, B32), Start(Told(1, Told.Valid)), Tick(21, Pair("1122334455667788", "EEDDCCBBAA998877")).Act()]);
        // A read-only object is one its application still writes.
        await Run("DATA", "the-values-of-that-moment",
            [.. Producer(0x1A13, 25, Ro8), Start(Told(1, Told.Valid)), Tick(21, Pair("44", "BB")),
            Set(0x2003, 0x45, Pair("45", "BA")), Tick(25, Pair("45", "BA")).Act()]);
    }

    [Fact]
    public Task An_Srdo_Leaves_At_Once_When_The_Application_Asks_For_It() =>
        Run("EVENT", "between-two-cyclic-ones",
            [.. Running(), Tick(10), new Step(new NodeReplay.Request(1), Pair()).Act(), new Step(new NodeReplay.Request(1), Pair()).Act()]);

    [Theory]
    [InlineData("first-can-id", 0x153)]
    [InlineData("second-can-id", 0x154)]
    public Task A_Remote_Frame_Is_Not_Answered(string vector, int id) =>
        Run("NO-RTR", vector,
            [.. Running(), Tick(10), new Step(new NodeReplay.Poll(id)).Act(), Tick(14).Check(), Tick(1, Pair()).Check()]);

    [Fact]
    public async Task An_Srdo_Is_Transmitted_In_Operational_Only()
    {
        await Run("NMT", "pre-operational", [.. Producer(0x97C2), Tick(1000).Act(), new Step(new NodeReplay.Request(1)).Act()]);
        await Run("NMT", "stopped",
            [.. Running(), Stop(Told(1, Told.NotOperational)).Act(), Tick(1000).Check(), new Step(new NodeReplay.Request(1)).Check()]);
        await Run("NMT", "back-in-pre-operational",
            [.. Running(), PreOp(Told(1, Told.NotOperational)).Act(), Tick(1000).Check(), new Step(new NodeReplay.Request(1)).Check()]);
        await Run("NMT", "operational-again",
            [.. Running(), Stop(Told(1, Told.NotOperational)), Tick(1000), Start(Told(1, Told.Valid)).Act(), Tick(21, Pair()).Check(), Tick(25, Pair()).Check()]);
    }

    [Fact]
    public async Task Only_An_Srdo_Valid_For_Transmit_Is_Transmitted()
    {
        // SRDO 2 is deleted by default, and SRDO 1 is deleted here.
        await Run("DIRECTION", "deleted",
            PowerOn, Wr(0x1301, 1, 1, Deleted), Finish, Start().Act(), Tick(1000).Check(), new Step(new NodeReplay.Request(1)).Check());
        await Run("DIRECTION", "for-receive",
            [PowerOn, .. Configure(1, Receive, 50, 20, 0x153, 0x154, 0xBAB9, U8), Finish,
            Start(Told(1, Told.NotReceived)).Act(), Tick(49).Check(), new Step(new NodeReplay.Request(1)).Check()]);
    }

    [Fact]
    public Task The_First_Cyclic_Transmission_Waits_Half_A_Millisecond_For_Every_Node_Id() =>
        Run("P-FIRST", "node-2Ah", [.. Producer(0x97C2), Start(Told(1, Told.Valid)).Act(), Tick(20).Check(), Tick(1, Pair()).Check()]);

    [Fact]
    public Task The_Refresh_Time_Counts_Anew_From_A_Transmission_On_Request() =>
        Run("P-EVENT.CYCLE", "ten-ms-into-the-cycle",
            [.. Running(), Tick(10), new Step(new NodeReplay.Request(1), Pair()).Act(), Tick(24).Check(), Tick(1, Pair()).Check()]);

    [Fact]
    public async Task A_Write_To_A_Mapped_Object_Transmits_The_Srdo()
    {
        await Run("P-EVENT.WRITE", "another-value",
            [.. Running(), Tick(10), Set(0x2000, 0x5A, Pair("5A", "A5")).Act(), Tick(24).Check(), Tick(1, Pair("5A", "A5")).Check()]);
        await Run("P-EVENT.WRITE", "the-same-value",
            [.. Running(), Tick(10), Set(0x2000, 0x11, Pair()).Act(), Tick(24).Check(), Tick(1, Pair()).Check()]);
        // An object that is not mapped into it.
        await Run("P-EVENT.WRITE", "another-object",
            [.. Running(), Tick(10), Set(0x2001, 0x1234).Act(), Tick(14).Check(), Tick(1, Pair()).Check()]);
    }

    [Fact]
    public async Task An_Srdo_Whose_Configuration_Is_Not_Valid_Is_Not_Transmitted()
    {
        await Run("P-CONFIG", "not-finished",
            [PowerOn, .. Configure(1, Transmit, 25, 20, 0x153, 0x154, 0x97C2, U8),
            Start(Told(1, Told.ConfigurationInvalid)).Act(), Tick(1000).Check(), new Step(new NodeReplay.Request(1)).Check(),
            new Step(new NodeReplay.Inspect(), new NodeReplay.State(NodeReplay.State.Operational)).Check()]);
        await Run("P-CONFIG", "another-signature",
            [PowerOn, .. Configure(1, Transmit, 25, 20, 0x153, 0x154, 0x97C3, U8), Finish,
            Start(Told(1, Told.ConfigurationInvalid)).Act(), Tick(1000).Check(), new Step(new NodeReplay.Request(1)).Check(),
            new Step(new NodeReplay.Inspect(), new NodeReplay.State(NodeReplay.State.Operational)).Check()]);
    }

    [Fact]
    public Task The_Application_Is_Told_When_The_Transmission_Begins_And_Ends() =>
        Run("P-TOLD", "start-stop-start",
            [.. Producer(0x97C2), Start(Told(1, Told.Valid)).Act(), Stop(Told(1, Told.NotOperational)).Act(), Start(Told(1, Told.Valid)).Act(),
            PreOp(Told(1, Told.NotOperational)).Act()]);
}
