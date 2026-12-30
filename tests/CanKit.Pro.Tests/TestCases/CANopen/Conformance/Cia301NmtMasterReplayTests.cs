using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Guarded = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Guarded;
using Heard = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Heard;
using MsStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-007, FR-CO-009. Vectors for the cia301.nmt.master register. The node has node-ID 2Ah and
// acts as NMT master. Node control frames are on CAN-ID 0: the command specifier, then the
// node-ID. Node 10h is guarded with a remote frame on 710h and answers there with one byte: its
// NMT state in bits 0 to 6 and the toggle bit in bit 7. Node 11h is the second guarded node.
public class Cia301NmtMasterReplayTests
{
    private const byte A = 0x10, B = 0x11;

    private static Task Run(string rule, string vector, params MsStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.NmtMasterRegister, rule, vector, () => new NodeReplay(), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static MsStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    private static MsStep Is(string state) => new(new NodeReplay.Inspect(), new State(state));

    // A node control service the application requests, and the frame it makes.
    private static MsStep Control(int specifier, int node) =>
        new(new NodeReplay.Control(specifier, node), On(0x000, $"{specifier:X2}{node:X2}"));

    private static MsStep Refused(NodeReplay.Input input) => new(input, new NodeReplay.Refused());

    private static NodeReplay.Observation Poll(byte node = A) => new NodeReplay.Remote(0x700u + node);

    // Guarding starts with a remote frame at once.
    private static MsStep Guard(byte node = A, int ms = 100, int factor = 3) => new(new NodeReplay.Guard(node, ms, factor), Poll(node));

    private static MsStep Tick(int ms, params NodeReplay.Observation[] seen) => new(new NodeReplay.Advance(ms), seen);

    // The response of a guarded node, and how the node indicates it. Not indicated with state null.
    private static MsStep Answer(string data, string? state, byte node = A) =>
        new(new NodeReplay.Receive(0x700 + node, data),
            state is null ? [] : [new Guarded(node, state, (System.Convert.ToByte(data, 16) & 0x80) != 0 ? 1 : 0)]);

    private static NodeReplay.Observation Lost(byte node = A, int ms = 100, int factor = 3) => new NodeReplay.GuardLost(node, ms, factor);

    private static MsStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as MsStep[] ?? [(MsStep)part]).ToArray();

    [Theory]
    [InlineData("CONTROL.START", 0x01)]
    [InlineData("CONTROL.STOP", 0x02)]
    [InlineData("CONTROL.PREOP", 0x80)]
    [InlineData("CONTROL.RESET.NODE", 0x81)]
    [InlineData("CONTROL.RESET.COMM", 0x82)]
    public async Task A_Node_Control_Service_Is_Requested_With_Its_Specifier_And_The_Node_Id(string rule, int specifier)
    {
        await Run(rule, "node-01", PowerOn, Control(specifier, 0x01).Act());
        await Run(rule, "node-10", PowerOn, Control(specifier, A).Act());
        await Run(rule, "node-7F", PowerOn, Control(specifier, 0x7F).Act());
    }

    [Theory]
    [InlineData("start", 0x01)]
    [InlineData("stop", 0x02)]
    [InlineData("enter-pre-operational", 0x80)]
    public Task A_Service_For_All_Devices_Carries_Node_Id_0(string vector, int specifier) =>
        Run("CONTROL.ALL", vector, PowerOn, Control(specifier, 0).Act());

    [Theory]
    [InlineData(128)]
    [InlineData(200)]
    [InlineData(255)]
    public Task A_Node_Id_Above_127_Is_Refused(int node) =>
        Run("CONTROL.RANGE", $"node-{node}", PowerOn, Refused(new NodeReplay.Control(0x01, node)).Act(), Control(0x01, 127).Check());

    [Fact]
    public Task Services_Leave_In_The_Order_Requested_And_Wait_For_Nothing() =>
        Run("CONTROL.UNCONFIRMED", "five-in-a-row", PowerOn, Control(0x80, A).Act(), Control(0x82, A).Act(), Control(0x01, A).Act(),
            Control(0x02, B).Act(), Control(0x01, B).Act());

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x03)]
    [InlineData(0x7F)]
    [InlineData(0x83)]
    [InlineData(0xFF)]
    public Task A_Command_Specifier_Outside_The_Specification_Is_Refused(int specifier) =>
        Run("P-CONTROL.CS", $"specifier-{specifier:X2}", PowerOn, Refused(new NodeReplay.Control(specifier, A)).Act(), Control(0x01, A).Check());

    [Fact]
    public async Task The_Device_Obeys_Its_Own_Command_When_The_Bus_Hands_It_Back()
    {
        await Run("P-CONTROL.OWN", "start-all", PowerOn, Control(0x01, 0).Act(), Is(State.Operational).Check());
        await Run("P-CONTROL.OWN", "start-itself", PowerOn, Control(0x01, 0x2A).Act(), Is(State.Operational).Check());
        await Run("P-CONTROL.OWN", "stop-itself", PowerOn, Control(0x02, 0x2A).Act(), Is(State.Stopped).Check());
        await Run("P-CONTROL.OWN", "another-node", PowerOn, Control(0x01, A).Act(), Is(State.PreOperational).Check());
        await Run("P-CONTROL.OWN", "reset-communication-all", PowerOn, Control(0x01, 0),
            new MsStep(new NodeReplay.Control(0x82, 0), On(0x000, "8200"), On(0x72A, "00")).Act(), Is(State.PreOperational).Check());
    }

    [Fact]
    public async Task A_Guarded_Node_Is_Polled_Every_Guard_Time()
    {
        // The life time factor keeps the node guarding event out of these.
        await Run("GUARD.POLL", "100-ms", PowerOn, Guard(factor: 255), Tick(99).Act(), Tick(1, Poll()).Act(), Tick(99).Act(), Tick(1, Poll()).Act(),
            Tick(100, Poll()).Act());
        await Run("GUARD.POLL", "40-ms", PowerOn, Guard(ms: 40, factor: 255), Tick(39).Act(), Tick(1, Poll()).Act(), Tick(40, Poll()).Act(),
            Tick(40, Poll()).Act());
        await Run("GUARD.POLL", "answered-or-not", PowerOn, Guard(factor: 255), Answer("05", Heard.Operational), Tick(100, Poll()).Act(),
            Tick(100, Poll()).Act(), Answer("85", Heard.Operational).Act(), Tick(99).Act(), Tick(1, Poll()).Act());
    }

    [Theory]
    [InlineData("stopped", "04", Heard.Stopped)]
    [InlineData("operational", "05", Heard.Operational)]
    [InlineData("pre-operational", "7F", Heard.PreOperational)]
    [InlineData("stopped-toggle", "84", Heard.Stopped)]
    [InlineData("operational-toggle", "85", Heard.Operational)]
    [InlineData("pre-operational-toggle", "FF", Heard.PreOperational)]
    public Task A_Response_Is_Indicated_With_Its_State_And_Toggle_Bit(string vector, string data, string state) =>
        Run("GUARD.RESPONSE", vector, PowerOn, Guard(), Answer(data, state).Act());

    [Fact]
    public async Task A_Response_With_The_Same_Toggle_Bit_Is_As_If_Not_Received()
    {
        await Run("GUARD.TOGGLE", "alternating", PowerOn, Guard(), Answer("05", Heard.Operational).Act(), Answer("85", Heard.Operational).Act(),
            Answer("05", Heard.Operational).Act(), Answer("FF", Heard.PreOperational).Act());
        await Run("GUARD.TOGGLE", "repeated", PowerOn, Guard(), Answer("05", Heard.Operational), Answer("05", null).Act(), Answer("7F", null).Act(),
            Answer("85", Heard.Operational).Check());
        await Run("GUARD.TOGGLE", "repeated-does-not-keep-alive", PowerOn, Guard(), Answer("85", Heard.Operational), Tick(100, Poll()),
            Tick(100, Poll()), Answer("85", null).Act(), Tick(99).Check(), Tick(1, Poll(), Lost()).Check());
    }

    [Fact]
    public async Task Without_A_Response_Within_The_Node_Life_Time_The_Event_Comes()
    {
        await Run("GUARD.EVENT", "never-answered", PowerOn, Guard(), Tick(100, Poll()).Act(), Tick(100, Poll()).Act(), Tick(99).Act(),
            Tick(1, Poll(), Lost()).Act());
        await Run("GUARD.EVENT", "stops-answering", PowerOn, Guard(), Tick(100, Poll()), Tick(50), Answer("05", Heard.Operational),
            Tick(50, Poll()).Act(), Tick(100, Poll()).Act(), Tick(100, Poll()).Act(), Tick(49).Act(), Tick(1, Lost()).Act());
        await Run("GUARD.EVENT", "factor-1", PowerOn, Guard(factor: 1), Tick(99).Act(), Tick(1, Poll(), Lost(factor: 1)).Act());
        await Run("GUARD.EVENT", "answering", PowerOn, Guard(factor: 2), Answer("05", Heard.Operational), Tick(100, Poll()).Act(),
            Answer("85", Heard.Operational).Act(), Tick(100, Poll()).Act(), Answer("05", Heard.Operational).Act(), Tick(100, Poll()).Act(),
            Answer("85", Heard.Operational).Act(), Tick(100, Poll()).Act());
    }

    [Fact]
    public Task A_Response_After_The_Event_Is_Indicated_And_Guarded_Again() =>
        Run("GUARD.RESOLVED", "answers-again", PowerOn, Guard(factor: 2), Tick(100, Poll()), Tick(100, Poll(), Lost(factor: 2)), Tick(30),
            Answer("05", Heard.Operational).Act(), Tick(70, Poll()).Check(), Tick(100, Poll()).Check(), Tick(29).Check(),
            Tick(1, Lost(factor: 2)).Check());

    [Fact]
    public Task Each_Guarded_Node_Has_Its_Own_Times() =>
        // A: 100 ms x 2, silent, so its event comes at 200 ms. B: 70 ms x 3, answers at 100 ms, so its event comes at 310 ms.
        Run("GUARD.EACH", "two-nodes", PowerOn, Guard(A, 100, 2), Guard(B, 70, 3), Tick(70, Poll(B)).Act(), Tick(30, Poll(A)).Act(),
            Answer("05", Heard.Operational, B).Act(), Tick(40, Poll(B)).Act(), Tick(60, Poll(A), Lost(A, 100, 2)).Act(), Tick(10, Poll(B)).Act(),
            Tick(70, Poll(B)).Act(), Tick(20, Poll(A)).Act(), Tick(10, Lost(B, 70, 3)).Act());

    [Fact]
    public async Task Guarding_Starts_With_A_Poll_And_Takes_The_First_Response_As_It_Is()
    {
        await Run("P-GUARD.FIRST", "toggle-0", PowerOn, Guard().Act(), Answer("05", Heard.Operational).Check());
        await Run("P-GUARD.FIRST", "toggle-1", PowerOn, Guard().Act(), Answer("85", Heard.Operational).Check(), Answer("05", Heard.Operational).Check());
    }

    [Fact]
    public async Task A_Poll_Handled_Late_Keeps_The_Grid()
    {
        await Run("P-GUARD.LATE", "less-than-a-guard-time", PowerOn, Guard(factor: 255), Tick(100, Poll()), Tick(150, Poll()).Act(), Tick(49).Check(),
            Tick(1, Poll()).Check(), Tick(100, Poll()).Check());
        await Run("P-GUARD.LATE", "several-overdue", PowerOn, Guard(factor: 255), Tick(100, Poll()), Tick(100, Poll()), Tick(250, Poll()).Act(),
            Tick(49).Check(), Tick(1, Poll()).Check(), Tick(100, Poll()).Check());
    }

    [Fact]
    public Task The_Event_Is_Repeated_While_The_Node_Stays_Silent() =>
        Run("P-GUARD.REPEAT", "every-life-time", PowerOn, Guard(factor: 2), Tick(100, Poll()), Tick(100, Poll(), Lost(factor: 2)), Tick(100, Poll()).Act(),
            Tick(99).Act(), Tick(1, Poll(), Lost(factor: 2)).Act(), Tick(200, Poll(), Lost(factor: 2)).Act());

    [Fact]
    public Task A_State_Other_Than_The_Commanded_One_Is_Indicated_And_Is_No_Event() =>
        Run("P-GUARD.STATE", "commanded-operational", PowerOn, Guard(), Control(0x01, A), Answer("7F", Heard.PreOperational).Act(), Tick(100, Poll()).Act(),
            Answer("FF", Heard.PreOperational).Act(), Tick(100, Poll()).Act(), Answer("04", Heard.Stopped).Act(), Tick(100, Poll()).Act(),
            Answer("85", Heard.Operational).Act());

    [Fact]
    public async Task The_Boot_Up_Message_Of_A_Guarded_Node_Is_No_Response()
    {
        await Run("P-GUARD.BOOTUP", "toggle-starts-anew", PowerOn, Guard(), Answer("05", Heard.Operational),
            new MsStep(new NodeReplay.Receive(0x700 + A, "00"), new Heard(A, Heard.BootUp)).Act(), Answer("05", Heard.Operational).Check(),
            Answer("05", null).Check());
        await Run("P-GUARD.BOOTUP", "life-time-runs-on", PowerOn, Guard(factor: 2), Tick(100, Poll()), Tick(99),
            new MsStep(new NodeReplay.Receive(0x700 + A, "00"), new Heard(A, Heard.BootUp)).Act(), Tick(1, Poll(), Lost(factor: 2)).Check());
    }

    [Theory]
    [InlineData("state-01", "85", "01")]
    [InlineData("state-7E", "85", "7E")]
    [InlineData("state-00-with-toggle", "05", "80")]
    public Task A_Response_With_A_State_That_Is_None_Counts_And_Is_Not_Indicated(string vector, string before, string data) =>
        Run("P-GUARD.RESERVED", vector, PowerOn, Guard(factor: 2), Answer(before, Heard.Operational), Tick(100, Poll()), Tick(99),
            Answer(data, null).Act(), Tick(1, Poll()).Check(), Tick(100, Poll()).Check(), Tick(98).Check(), Tick(1, Lost(factor: 2)).Check(),
            Answer(before, Heard.Operational).Check());

    [Fact]
    public Task A_Node_No_Longer_Guarded_Is_Not_Polled() =>
        Run("P-GUARD.STOP", "stopped", PowerOn, Guard(), Tick(100, Poll()), new MsStep(new NodeReplay.Unguard(A)).Act(), Tick(1000).Check(),
            new MsStep(new NodeReplay.Receive(0x700 + A, "05"), new Heard(A, Heard.Operational)).Check());

    [Fact]
    public async Task Guarding_Started_Again_Begins_Anew()
    {
        await Run("P-GUARD.RESTART", "same-times", PowerOn, Guard(factor: 2), Answer("85", Heard.Operational), Tick(100, Poll()), Tick(30),
            Guard(factor: 2).Act(), Tick(70).Check(), Answer("85", Heard.Operational).Check(), Tick(30, Poll()).Check(), Tick(100, Poll()).Check(),
            Tick(69).Check(), Tick(1, Lost(factor: 2)).Check());
        await Run("P-GUARD.RESTART", "other-times", PowerOn, Guard(), Tick(100, Poll()), Guard(ms: 40, factor: 2).Act(), Tick(40, Poll()).Check(),
            Tick(40, Poll(), Lost(ms: 40, factor: 2)).Check());
    }

    [Theory]
    [InlineData("node-0", 0, 100, 3)]
    [InlineData("node-128", 128, 100, 3)]
    [InlineData("guard-time-0", 0x10, 0, 3)]
    [InlineData("factor-0", 0x10, 100, 0)]
    public Task Guarding_With_Arguments_Out_Of_Range_Is_Refused(string vector, int node, int ms, int factor) =>
        Run("P-GUARD.ARGS", vector, PowerOn, Refused(new NodeReplay.Guard(node, ms, factor)).Act(), Tick(1000).Check());
}
