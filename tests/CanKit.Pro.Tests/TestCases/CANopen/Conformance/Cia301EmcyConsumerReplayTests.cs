using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Emergency = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Emergency;
using EmStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-011. Vectors for the cia301.emcy.consumer register. The node has node-ID 2Ah, so its own
// emergency object is on 0AAh. The emergency object of node 10h is on 090h: the emergency error
// code in bytes 0 and 1, least significant byte first, the error register in byte 2 and the
// manufacturer-specific field in bytes 3 to 7.
public class Cia301EmcyConsumerReplayTests
{
    private const byte A = 0x10, B = 0x11;

    private static Task Run(string rule, string vector, params EmStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.EmcyConsumer, rule, vector, () => new NodeReplay(), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static EmStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    private static EmStep Cmd(string data) => new(new NodeReplay.Command(data));

    // The frame of an emergency object, and what the node passes on of it.
    private static EmStep Emcy(byte node, int code, int register, string field = "0000000000") =>
        new(new NodeReplay.Receive(0x80 + node, $"{code & 0xFF:X2}{code >> 8:X2}{register:X2}{field}"), new Emergency(node, code, register, field));

    // A message on a CAN-ID of which nothing is passed on.
    private static EmStep Ignored(int id, string data) => new(new NodeReplay.Receive(id, data));

    [Theory]
    [InlineData("generic", 0x1000, 0x01, "0000000000")]
    [InlineData("heartbeat-error", 0x8130, 0x11, "0000000000")]
    [InlineData("device-specific-with-a-field", 0xFF01, 0x81, "0102030405")]
    [InlineData("every-bit", 0xFFFF, 0xFF, "FFFFFFFFFF")]
    [InlineData("byte-order", 0x1234, 0x56, "789ABCDEF0")]
    public Task An_Emergency_Is_Indicated_With_Its_Three_Parts(string vector, int code, int register, string field) =>
        Run("INDICATION", vector, PowerOn, Emcy(A, code, register, field).Act());

    [Fact]
    public async Task An_Error_Reset_Is_Indicated_Like_Any_Other_Emergency()
    {
        await Run("RESET", "all-gone", PowerOn, Emcy(A, 0x1000, 0x01), Emcy(A, 0x0000, 0x00).Act());
        await Run("RESET", "one-left", PowerOn, Emcy(A, 0x1000, 0x01), Emcy(A, 0x8130, 0x11), Emcy(A, 0x0000, 0x01).Act());
        await Run("RESET", "without-an-error-before", PowerOn, Emcy(A, 0x0000, 0x00).Act());
    }

    [Fact]
    public Task Every_Emergency_Of_Every_Device_Is_Indicated() =>
        Run("EACH", "two-devices", PowerOn, Emcy(A, 0x1000, 0x01).Act(), Emcy(B, 0x2000, 0x03).Act(), Emcy(A, 0x1000, 0x01).Act(),
            Emcy(A, 0x3000, 0x05).Act(), Emcy(B, 0x0000, 0x00).Act());

    [Fact]
    public async Task A_Remote_Frame_For_An_Emergency_Is_Left_Alone()
    {
        await Run("RTR", "pre-operational", PowerOn, new EmStep(new NodeReplay.Poll(0x80 + A)).Act());
        await Run("RTR", "operational", PowerOn, Cmd("012A"), new EmStep(new NodeReplay.Poll(0x80 + A)).Act(), Emcy(A, 0x1000, 0x01).Check());
    }

    [Fact]
    public async Task Without_1028h_Every_Node_Of_The_Pre_Defined_Connection_Set_Is_Consumed()
    {
        await Run("P-ALL", "no-object", PowerOn, new EmStep(new NodeReplay.Receive(0x62A, "4028100000000000"), On(0x5AA, "8028100000000206")).Act(),
            new EmStep(new NodeReplay.Receive(0x62A, "2328100190000080"), On(0x5AA, "8028100100000206")).Act());
        await Run("P-ALL", "node-1", PowerOn, Emcy(0x01, 0x1000, 0x01).Act());
        await Run("P-ALL", "node-127", PowerOn, Emcy(0x7F, 0x1000, 0x01).Act());
        await Run("P-ALL", "the-neighbours", PowerOn, Emcy(0x29, 0x1000, 0x01).Act(), Emcy(0x2B, 0x1000, 0x01).Act());
    }

    [Theory]
    [InlineData("pre-operational", null)]
    [InlineData("operational", "012A")]
    [InlineData("stopped", "022A")]
    public Task An_Emergency_Is_Indicated_In_Every_State(string vector, string? command) =>
        Run("P-STATE", vector, new[] { PowerOn }.Concat(command is null ? [] : new[] { Cmd(command) })
            .Append(Emcy(A, 0x1000, 0x01).Act()).ToArray());

    [Theory]
    [InlineData("no-data", "")]
    [InlineData("code-only", "0010")]
    [InlineData("seven-bytes", "00100100000000")]
    public Task A_Short_Emergency_Is_Not_Indicated(string vector, string data) =>
        Run("P-SHORT", vector, PowerOn, Ignored(0x80 + A, data).Act(), Ignored(0x80 + A, data).Act(), Emcy(A, 0x1000, 0x01).Check());

    [Fact]
    public Task A_Message_On_The_Devices_Own_Emergency_CAN_ID_Is_Not_Indicated() =>
        Run("P-OWN", "own-id", PowerOn, Ignored(0x0AA, "0010010000000000").Act(), Emcy(A, 0x1000, 0x01).Check());

    [Fact]
    public Task An_Extended_Frame_Is_No_Emergency() =>
        Run("P-EXTENDED", "low-bits-of-an-emergency", PowerOn, new EmStep(new NodeReplay.ReceiveExtended(0x80 + A, "0010010000000000")).Act(),
            new EmStep(new NodeReplay.ReceiveExtended(0x1000_0090, "0010010000000000")).Act(), Emcy(A, 0x1000, 0x01).Check());
}
