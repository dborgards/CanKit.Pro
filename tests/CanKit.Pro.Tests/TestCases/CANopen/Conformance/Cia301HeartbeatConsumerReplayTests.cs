using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using HbStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using Heard = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Heard;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-008, FR-CO-023. Vectors for the cia301.heartbeat.consumer register. The node has node-ID
// 2Ah. It watches node 10h, whose heartbeat is one byte on 710h, and in some vectors node 11h on
// 711h. 1016h is written by SDO on 62Ah and answered on 5AAh; an entry is the node-ID in bits 16
// to 23 and the consumer heartbeat time in milliseconds in bits 0 to 15.
public class Cia301HeartbeatConsumerReplayTests
{
    private const byte A = 0x10, B = 0x11;

    // The default device has one entry in 1016h. A second one comes with a second consumer the
    // application registered, and stays when both are removed again.
    private static NodeReplay Device(int entries)
    {
        var replay = new NodeReplay();
        if (entries == 2)
        {
            replay.Node.AddHeartbeatConsumer(0x7C, TimeSpan.FromSeconds(1));
            replay.Node.AddHeartbeatConsumer(0x7D, TimeSpan.FromSeconds(1));
            replay.Node.RemoveHeartbeatConsumer(0x7C);
            replay.Node.RemoveHeartbeatConsumer(0x7D);
        }
        return replay;
    }

    private static Task Run(string rule, string vector, params HbStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.HeartbeatConsumer, rule, vector, () => Device(entries: 1), steps);

    private static Task RunTwo(string rule, string vector, params HbStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.HeartbeatConsumer, rule, vector, () => Device(entries: 2), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    private static HbStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    private static HbStep Cmd(string data) => new(new NodeReplay.Command(data));

    private static HbStep Start => Cmd("012A");

    private static HbStep Stop => Cmd("022A");

    // An expedited download of four bytes to 1016h. With an abort code the write is refused.
    private static HbStep Write(int sub, uint value, uint? abort = null) =>
        new(new NodeReplay.Receive(0x62A, $"231610{sub:X2}{Le(value)}"),
            On(0x5AA, abort is { } code ? $"801610{sub:X2}{Le(code)}" : $"601610{sub:X2}00000000"));

    private static HbStep Read(int sub, uint value) =>
        new(new NodeReplay.Receive(0x62A, $"401610{sub:X2}00000000"), On(0x5AA, $"{(sub == 0 ? "4F" : "43")}1610{sub:X2}{Le(value)}"));

    // The entry in sub-index 01h, or in another one: a node-ID and a time in milliseconds.
    private static HbStep Entry(byte node, ushort ms, int sub = 1, uint? abort = null) => Write(sub, ((uint)node << 16) | ms, abort);

    // A message on 700h + node-ID with one byte, and how the node indicates it.
    private static HbStep Hb(byte node = A, string data = "05", string? indicated = Heard.Operational) =>
        new(new NodeReplay.Receive(0x700 + node, data), indicated is null ? [] : [new Heard(node, indicated)]);

    private static NodeReplay.Observation Lost(byte node = A, int ms = 100) => new NodeReplay.HeartbeatLost(node, ms);

    private static HbStep Tick(int ms, params NodeReplay.Observation[] seen) => new(new NodeReplay.Advance(ms), seen);

    private static HbStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as HbStep[] ?? [(HbStep)part]).ToArray();

    private static HbStep[] Acting(params HbStep[] steps) => steps.Select(step => step.Act()).ToArray();

    private static HbStep[] Checking(params HbStep[] steps) => steps.Select(step => step.Check()).ToArray();

    // Node 10h is watched with 100 ms and has been heard.
    private static HbStep[] Watching => [PowerOn, Entry(A, 100), Hb()];

    [Fact]
    public Task The_Consumer_Heartbeat_Time_Is_An_Array_With_A_Constant_Count() =>
        Run("RECORD", "default", PowerOn, Read(0, 1).Act(), Read(1, 0).Act(),
            new HbStep(new NodeReplay.Receive(0x62A, "2F16100002000000"), On(0x5AA, "8016100002000106")).Act(), Read(0, 1).Check());

    [Fact]
    public async Task A_Heartbeat_Is_Indicated_With_Its_State()
    {
        await Run("INDICATION", "each-state", PowerOn, Hb(A, "05", Heard.Operational).Act(), Hb(A, "04", Heard.Stopped).Act(), Hb(A, "7F", Heard.PreOperational).Act());
        await Run("INDICATION", "each-node", PowerOn, Hb(A).Act(), Hb(B).Act(), Hb(0x01).Act(), Hb(0x7F).Act());
        await Run("INDICATION", "with-and-without-an-entry", PowerOn, Hb(A).Act(), Entry(A, 100).Act(), Hb(A).Act(), Hb(B).Act());
        await Run("INDICATION", "device-operational", PowerOn, Start, Hb(A).Act());
        await Run("INDICATION", "device-stopped", PowerOn, Stop, Hb(A).Act());
    }

    [Fact]
    public async Task Monitoring_Starts_With_The_First_Heartbeat()
    {
        await Run("START", "never-heard", PowerOn, Entry(A, 100), Tick(100).Act(), Tick(100).Act(), Tick(60_000).Act());
        await Run("START", "first-heartbeat-late", PowerOn, Entry(A, 100), Tick(250), Hb().Act(), Tick(99).Check(), Tick(1, Lost()).Check());
        await Run("START", "another-node-heard", PowerOn, Entry(A, 100), Hb(B).Act(), Tick(1000).Check());
    }

    [Fact]
    public async Task A_Producer_That_Falls_Silent_Is_Reported_When_Its_Time_Has_Elapsed()
    {
        await Run("EVENT", "after-the-time", Seq(Watching, Tick(99).Act(), Tick(1, Lost()).Act()));
        await Run("EVENT", "in-one-step", Seq(Watching, Tick(100, Lost()).Act()));
    }

    [Fact]
    public Task Every_Heartbeat_Starts_The_Time_Anew() =>
        Run("RESTART", "three-in-time", Seq(Watching, Acting(Tick(60), Hb(), Tick(60), Hb(), Tick(99), Hb(), Tick(99)), Tick(1, Lost()).Check()));

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(1000)]
    [InlineData(65535)]
    public Task The_Time_Is_Given_In_Milliseconds(int ms) =>
        Run("TIME", $"{ms}-ms", PowerOn, Entry(A, (ushort)ms), Hb(), Tick(ms - 1).Act(), Tick(1, Lost(A, ms)).Act());

    [Fact]
    public Task A_Heartbeat_After_The_Event_Is_Indicated_And_Monitored_Again() =>
        Run("RESOLVED", "heard-again", Seq(Watching, Tick(100, Lost()), Hb().Act(), Tick(99).Check(), Tick(1, Lost()).Check()));

    [Theory]
    [InlineData("time-0", 0x0010_0000u)]
    [InlineData("node-0", 0x0000_0064u)]
    [InlineData("node-128", 0x0080_0064u)]
    [InlineData("node-255", 0x00FF_0064u)]
    public Task An_Entry_Without_A_Time_Or_A_Valid_Node_Is_Not_Used(string vector, uint entry)
    {
        // What 700h + the node-ID of the entry carries: 700h, 780h and 7FFh are nobody's heartbeat.
        int id = 0x700 + (int)((entry >> 16) & 0xFF);
        var onItsId = id == 0x700 + A ? Hb() : new HbStep(new NodeReplay.Receive(id, "05"));
        return Run("UNUSED", vector, PowerOn, Write(1, entry).Act(), Read(1, entry).Act(), onItsId.Check(), Hb().Check(), Tick(60_000).Check());
    }

    [Fact]
    public async Task A_Second_Time_For_The_Same_Node_Is_Refused()
    {
        await RunTwo("DUPLICATE", "second-entry", PowerOn, Read(0, 2), Entry(A, 100), Entry(A, 200, sub: 2, abort: 0x06040043).Act(), Read(2, 0).Check());
        await RunTwo("DUPLICATE", "the-entry-itself-again", PowerOn, Entry(A, 100), Entry(A, 200).Act(), Read(1, 0x0010_00C8).Check());
        await RunTwo("DUPLICATE", "second-entry-without-a-time", PowerOn, Entry(A, 100), Entry(A, 0, sub: 2).Act(), Read(2, 0x0010_0000).Check());
        await RunTwo("DUPLICATE", "first-switched-off", PowerOn, Entry(A, 100), Entry(A, 0), Entry(A, 200, sub: 2).Act(), Read(2, 0x0010_00C8).Check());
        await RunTwo("DUPLICATE", "another-node", PowerOn, Entry(A, 100), Entry(B, 100, sub: 2).Act(), Read(2, 0x0011_0064).Check());
    }

    [Fact]
    public Task Each_Producer_Is_Monitored_By_Itself() =>
        RunTwo("EACH", "two-times", PowerOn, Entry(A, 100), Entry(B, 150, sub: 2), Hb(A), Hb(B), Tick(99).Act(), Tick(1, Lost(A)).Act(), Hb(A).Act(),
            Tick(49).Act(), Tick(1, Lost(B, 150)).Act(), Tick(49).Act(), Tick(1, Lost(A)).Act());

    [Fact]
    public async Task The_Heartbeat_Is_Monitored_In_Every_State()
    {
        await Run("STATE", "pre-operational", Seq(Watching, Tick(100, Lost()).Act()));
        await Run("STATE", "operational", Seq(Watching, Start.Act(), Tick(100, Lost()).Check()));
        await Run("STATE", "stopped", Seq(Watching, Stop.Act(), Tick(99).Check(), Tick(1, Lost()).Check()));
        await Run("STATE", "heard-in-stopped", PowerOn, Entry(A, 100), Stop.Act(), Tick(1000).Check(), Hb().Check(), Tick(100, Lost()).Check());
    }

    [Theory]
    [InlineData(0x0110_0064u)]
    [InlineData(0x8010_0064u)]
    [InlineData(0xFF00_0000u)]
    public Task An_Entry_With_A_Reserved_Bit_Is_Refused(uint entry) =>
        Run("P-RESERVED", $"entry-{entry:X8}", PowerOn, Write(1, entry, 0x06090030).Act(), Read(1, 0).Check());

    [Fact]
    public async Task The_Event_Is_Repeated_While_The_Silence_Lasts()
    {
        await Run("P-REPEAT", "every-time", Seq(Watching, Tick(100, Lost()), Acting(Tick(100, Lost()), Tick(99), Tick(1, Lost()))));
        await Run("P-REPEAT", "until-heard", Seq(Watching, Tick(100, Lost()), Tick(100, Lost()), Hb().Act(), Tick(99).Check()));
    }

    [Fact]
    public async Task The_Boot_Up_Message_Counts_As_A_Heartbeat()
    {
        await Run("P-BOOTUP", "starts-monitoring", PowerOn, Entry(A, 100), Hb(A, "00", Heard.BootUp).Act(), Tick(99).Check(), Tick(1, Lost()).Check());
        await Run("P-BOOTUP", "starts-the-time-anew", Seq(Watching, Tick(60), Hb(A, "00", Heard.BootUp).Act(), Tick(99).Check(), Tick(1, Lost()).Check()));
    }

    [Theory]
    [InlineData("state-6", "06")]
    [InlineData("state-1", "01")]
    [InlineData("bit-7", "85")]
    public async Task A_Message_With_No_State_Is_Not_Indicated_And_Still_A_Sign_Of_Life(string vector, string data)
    {
        await Run("P-INVALID", $"{vector}-time-anew", Seq(Watching, Tick(60), Hb(A, data, indicated: null).Act(), Tick(99).Check(), Tick(1, Lost()).Check()));
        await Run("P-INVALID", $"{vector}-starts-monitoring", PowerOn, Entry(A, 100), Hb(A, data, indicated: null).Act(), Tick(99).Check(), Tick(1, Lost()).Check());
    }

    [Fact]
    public async Task A_New_Time_Runs_At_Once_Only_For_A_Producer_That_Was_Heard()
    {
        await Run("P-RETIME", "heard", Seq(Watching, Tick(50), Entry(A, 200).Act(), Tick(199).Check(), Tick(1, Lost(A, 200)).Check()));
        await Run("P-RETIME", "never-heard", PowerOn, Entry(A, 100), Entry(A, 200).Act(), Tick(1000).Check(), Hb().Check(), Tick(200, Lost(A, 200)).Check());
        await Run("P-RETIME", "after-the-event", Seq(Watching, Tick(100, Lost()), Entry(A, 200).Act(), Tick(199).Check(), Tick(1, Lost(A, 200)).Check()));
    }

    [Fact]
    public async Task An_Entry_Written_Anew_Waits_For_A_Heartbeat_Again()
    {
        await Run("P-REWRITE", "switched-off-and-on", Seq(Watching, Entry(A, 0), Entry(A, 100).Act(), Tick(1000).Check(), Hb().Check(), Tick(100, Lost()).Check()));
        await Run("P-REWRITE", "heartbeat-before-the-entry", PowerOn, Hb(), Entry(A, 100).Act(), Tick(1000).Check());
        await Run("P-REWRITE", "another-node-in-the-entry", Seq(Watching, Entry(B, 100).Act(), Tick(1000).Check(), Hb(B).Check(), Tick(100, Lost(B)).Check()));
    }

    [Fact]
    public Task A_Message_On_The_Devices_Own_Heartbeat_CAN_ID_Is_Not_Indicated() =>
        Run("P-OWN", "from-outside", PowerOn, new HbStep(new NodeReplay.Receive(0x72A, "05")).Act(), new HbStep(new NodeReplay.Receive(0x72A, "00")).Act());

    // Clause 7.5.2.32. The device has the error behaviour object 1029h; sub-index 01h is the
    // class of the communication error, which the heartbeat event is.
    private static Task RunBehaving(string rule, string vector, params HbStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.HeartbeatConsumer, rule, vector,
            () => new NodeReplay(new CanOpenNodeOptions { EnableErrorBehavior = true }), steps);

    private static HbStep Is(string state) => new(new NodeReplay.Inspect(), new State(state));

    private static HbStep Class(byte value, uint? abort = null) =>
        new(new NodeReplay.Receive(0x62A, $"2F291001{value:X2}000000"),
            On(0x5AA, abort is { } code ? $"80291001{Le(code)}" : "6029100100000000"));

    private static HbStep ReadClass(int sub, byte value) =>
        new(new NodeReplay.Receive(0x62A, $"402910{sub:X2}00000000"), On(0x5AA, $"4F2910{sub:X2}{value:X2}000000"));

    // The producer has been heard and falls silent: the heartbeat event after 100 ms.
    private static HbStep Silence => Tick(100, Lost());

    [Fact]
    public Task The_Error_Behaviour_Is_A_Record_With_The_Communication_Error() =>
        RunBehaving("BEHAVIOUR.RECORD", "power-on", PowerOn.Act(), ReadClass(0, 1).Act(), ReadClass(1, 0).Act(),
            new HbStep(new NodeReplay.Receive(0x62A, "2F29100002000000"), On(0x5AA, "8029100002000106")).Act(), ReadClass(0, 1).Check());

    [Fact]
    public async Task A_Heartbeat_Event_In_Operational_Is_Answered_As_1029h_Says()
    {
        await RunBehaving("BEHAVIOUR.DEFAULT", "as-delivered", Seq(Watching, Start, Tick(99), Is(State.Operational),
            Tick(1, Lost()).Act(), Is(State.PreOperational).Check()));
        await RunBehaving("BEHAVIOUR.DEFAULT", "written", Seq(Watching, Class(1), Class(0), Start, Silence.Act(), Is(State.PreOperational).Check()));
        await RunBehaving("BEHAVIOUR.NONE", "stays", Seq(Watching, Class(1), Start, Silence.Act(), Is(State.Operational).Check(),
            Silence.Check(), Is(State.Operational).Check()));
        await RunBehaving("BEHAVIOUR.STOPPED", "stops", Seq(Watching, Class(2), Start, Tick(99), Is(State.Operational),
            Tick(1, Lost()).Act(), Is(State.Stopped).Check()));
    }

    [Fact]
    public async Task The_Default_Behaviour_Changes_The_State_Only_From_Operational()
    {
        await RunBehaving("BEHAVIOUR.ELSEWHERE", "stopped", Seq(Watching, Stop, Silence.Act(), Is(State.Stopped).Check()));
        await RunBehaving("BEHAVIOUR.ELSEWHERE", "pre-operational", Seq(Watching, Silence.Act(), Is(State.PreOperational).Check()));
    }

    [Theory]
    [InlineData(0x03)]
    [InlineData(0x7F)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public Task An_Error_Class_Above_02h_Is_Refused(byte value) =>
        RunBehaving("P-BEHAVIOUR.CLASS", $"value-{value:X2}", PowerOn, Class(2), Class(value, 0x06090030).Act(), ReadClass(1, 2).Check());

    [Fact]
    public Task A_Heartbeat_Event_In_Pre_Operational_Does_Not_Stop_The_Device() =>
        RunBehaving("P-BEHAVIOUR.OUTSIDE", "pre-operational", Seq(Watching, Class(2), Silence.Act(), Is(State.PreOperational).Check()));

    [Fact]
    public async Task A_Start_Under_A_Standing_Heartbeat_Event_Is_Answered_As_1029h_Says()
    {
        await RunBehaving("P-BEHAVIOUR.ADMIT", "stays-pre-operational", Seq(Watching, Silence, Start.Act(), Is(State.PreOperational).Check()));
        await RunBehaving("P-BEHAVIOUR.ADMIT", "stays-out-after-leaving", Seq(Watching, Start, Silence, Is(State.PreOperational), Start.Act(), Is(State.PreOperational).Check()));
        await RunBehaving("P-BEHAVIOUR.ADMIT", "stopped-instead", Seq(Watching, Class(2), Silence, Is(State.PreOperational), Start.Act(), Is(State.Stopped).Check()));
        await RunBehaving("P-BEHAVIOUR.ADMIT", "pre-operational-from-stopped", Seq(Watching, Stop, Silence, Is(State.Stopped), Start.Act(), Is(State.PreOperational).Check()));
        await RunBehaving("P-BEHAVIOUR.ADMIT", "no-change-starts", Seq(Watching, Class(1), Silence, Start.Act(), Is(State.Operational).Check()));
    }

    [Fact]
    public async Task A_Heartbeat_After_The_Event_Does_Not_Start_The_Device_Again()
    {
        await RunBehaving("P-BEHAVIOUR.RECOVERY", "from-pre-operational", Seq(Watching, Start, Silence, Hb().Act(), Is(State.PreOperational).Check(),
            Start.Check(), Is(State.Operational).Check()));
        await RunBehaving("P-BEHAVIOUR.RECOVERY", "from-stopped", Seq(Watching, Class(2), Start, Silence, Hb().Act(), Is(State.Stopped).Check(),
            Start.Check(), Is(State.Operational).Check()));
    }

    [Fact]
    public async Task A_Changed_Entry_Ends_The_Standing_Heartbeat_Event()
    {
        await RunBehaving("P-BEHAVIOUR.RECONFIGURED", "switched-off", Seq(Watching, Start, Silence, Is(State.PreOperational), Entry(A, 0).Act(),
            Start.Act(), Is(State.Operational).Check(), Tick(60_000).Check(), Is(State.Operational).Check()));
        await RunBehaving("P-BEHAVIOUR.RECONFIGURED", "another-time", Seq(Watching, Start, Silence, Is(State.PreOperational), Entry(A, 150).Act(),
            Start.Act(), Is(State.Operational).Check(), Tick(149).Check(), Is(State.Operational).Check(), Tick(1, Lost(A, 150)).Check(),
            Is(State.PreOperational).Check()));
        await RunBehaving("P-BEHAVIOUR.RECONFIGURED", "the-same-time-again", Seq(Watching, Start, Silence, Is(State.PreOperational), Entry(A, 100).Act(),
            Start.Act(), Is(State.PreOperational).Check()));
    }

    [Fact]
    public async Task A_New_Error_Class_Is_Applied_To_A_Standing_Heartbeat_Event()
    {
        await RunBehaving("P-BEHAVIOUR.REWRITE", "to-pre-operational", Seq(Watching, Class(1), Start, Silence, Is(State.Operational), Class(0).Act(),
            Is(State.PreOperational).Check(), Class(1).Check(), Is(State.PreOperational).Check()));
        await RunBehaving("P-BEHAVIOUR.REWRITE", "to-stopped", Seq(Watching, Class(1), Start, Silence, Class(2).Act(), Is(State.Stopped).Check()));
        await RunBehaving("P-BEHAVIOUR.REWRITE", "heard-again-first", Seq(Watching, Class(1), Start, Silence, Hb(), Class(0).Act(), Is(State.Operational).Check()));
    }

    private static HbStep NoClass => new(new NodeReplay.Receive(0x62A, "4029100100000000"), On(0x5AA, "8029100100000206"));

    // The second device reports the heartbeat event with an EMCY, so it keeps track of the
    // silent producer as the error behaviour does, and still has no error behaviour.
    [Fact]
    public async Task Without_The_Option_The_Heartbeat_Event_Leaves_The_State()
    {
        await Run("P-BEHAVIOUR.OPT-IN", "operational", Seq(Watching, Start, NoClass.Act(), Silence.Act(), Is(State.Operational).Check()));
        await ReplayRunner.RunAsync(CanOpenRules.HeartbeatConsumer, "P-BEHAVIOUR.OPT-IN", "operational-with-the-emcy",
            () => new NodeReplay(new CanOpenNodeOptions { EmitGuardingErrorEmcy = true }),
            Seq(Watching, Start, NoClass.Act(), Tick(100, On(0x0AA, "3081110000000000"), Lost()).Act(), Is(State.Operational).Check()));
    }
}
