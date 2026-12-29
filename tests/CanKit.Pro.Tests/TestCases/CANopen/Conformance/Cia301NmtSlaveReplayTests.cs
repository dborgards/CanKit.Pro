using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using NmtStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-007, FR-CO-008, FR-CO-009. Vectors for the cia301.nmt.slave register. The node has
// node-ID 2Ah: node control arrives on 000h with the command specifier and the node-ID, boot-up,
// heartbeat and the guarding response leave on 72Ah. Every frame is written out from the figures of
// CiA 301 v4.2.0 clause 7.2.8.3. The heartbeat producer time is written by SDO to 1017h.
public class Cia301NmtSlaveReplayTests
{
    private const string Start = "012A", Stop = "022A", PreOperational = "802A", ResetNode = "812A", ResetCommunication = "822A";

    // s = 127, 5 and 4 with bit 7 zero.
    private const string InPreOperational = "7F", InOperational = "05", InStopped = "04";

    private static Task Run(string rule, string vector, params NmtStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.NmtSlave, rule, vector, () => new NodeReplay(), steps);

    private static NodeReplay.Observation On72A(string data) => new NodeReplay.Wire(0x72A, data);

    private static NodeReplay.Observation BootUp => On72A("00");

    // Power-on: the boot-up message, and the device is in Pre-operational.
    private static NmtStep PowerOn => new(new NodeReplay.Inspect(), BootUp, new State(State.PreOperational));

    private static NmtStep Cmd(string data, params NodeReplay.Observation[] sent) => new(new NodeReplay.Command(data), sent);

    private static NmtStep Is(string state) => new NmtStep(new NodeReplay.Inspect(), new State(state)).Check();

    private static NmtStep Tick(int ms, params string[] heartbeats) =>
        new(new NodeReplay.Advance(ms), heartbeats.Select(On72A).ToArray());

    private static NmtStep Guard(params string[] responses) => new(new NodeReplay.Poll(0x72A), responses.Select(On72A).ToArray());

    // Expedited download of two bytes to 1017h:00h and its response.
    private static NmtStep Heartbeat(ushort ms) =>
        new(new NodeReplay.Receive(0x62A, $"2B171000{ms & 0xFF:X2}{ms >> 8:X2}0000"), new NodeReplay.Wire(0x5AA, "6017100000000000"));

    // Upload of 1017h:00h. The expedited response carries two bytes.
    private static NmtStep ReadHeartbeat(ushort? ms) => ms is { } value
        ? new(new NodeReplay.Receive(0x62A, "4017100000000000"), new NodeReplay.Wire(0x5AA, $"4B171000{value & 0xFF:X2}{value >> 8:X2}0000"))
        : new(new NodeReplay.Receive(0x62A, "4017100000000000"));

    private static NmtStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as NmtStep[] ?? [(NmtStep)part]).ToArray();

    // The steps that bring the device into a state after power-on.
    private static NmtStep[] In(string state) => state switch
    {
        State.Operational => [PowerOn, Cmd(Start)],
        State.Stopped => [PowerOn, Cmd(Stop)],
        _ => [PowerOn]
    };

    [Fact]
    public Task Device_Announces_Itself_And_Enters_Pre_Operational() => Run("NMT.BOOT", "power-on", PowerOn.Act());

    [Theory]
    [InlineData("NMT.START", State.PreOperational, Start, State.Operational)]
    [InlineData("NMT.START", State.Stopped, Start, State.Operational)]
    [InlineData("NMT.START", State.Operational, Start, State.Operational)]
    [InlineData("NMT.STOP", State.PreOperational, Stop, State.Stopped)]
    [InlineData("NMT.STOP", State.Operational, Stop, State.Stopped)]
    [InlineData("NMT.STOP", State.Stopped, Stop, State.Stopped)]
    [InlineData("NMT.PREOP", State.Operational, PreOperational, State.PreOperational)]
    [InlineData("NMT.PREOP", State.Stopped, PreOperational, State.PreOperational)]
    [InlineData("NMT.PREOP", State.PreOperational, PreOperational, State.PreOperational)]
    public Task Node_Control_Changes_The_State_Without_A_Response(string rule, string from, string command, string to) =>
        Run(rule, $"from-{from}", Seq(In(from), Cmd(command).Act(), Is(to)));

    [Theory]
    [InlineData("NMT.RESET.NODE", State.PreOperational, ResetNode)]
    [InlineData("NMT.RESET.NODE", State.Operational, ResetNode)]
    [InlineData("NMT.RESET.NODE", State.Stopped, ResetNode)]
    [InlineData("NMT.RESET.COMM", State.PreOperational, ResetCommunication)]
    [InlineData("NMT.RESET.COMM", State.Operational, ResetCommunication)]
    [InlineData("NMT.RESET.COMM", State.Stopped, ResetCommunication)]
    public Task Resets_Pass_Through_Initialisation(string rule, string from, string command) =>
        Run(rule, $"from-{from}", Seq(In(from), Cmd(command, BootUp).Act(), Is(State.PreOperational)));

    [Fact]
    public async Task Node_Id_Zero_Addresses_Every_Device_And_Another_Node_Id_None()
    {
        await Run("NMT.ADDRESS", "all-start", PowerOn, Cmd("0100").Act(), Is(State.Operational));
        await Run("NMT.ADDRESS", "all-stop", PowerOn, Cmd("0200").Act(), Is(State.Stopped));
        await Run("NMT.ADDRESS", "all-reset-communication", PowerOn, Cmd(Start), Cmd("8200", BootUp).Act(), Is(State.PreOperational));
        await Run("NMT.ADDRESS", "other-start", PowerOn, Cmd("012B").Act(), Is(State.PreOperational));
        await Run("NMT.ADDRESS", "other-stop", PowerOn, Cmd(Start), Cmd("022B").Act(), Is(State.Operational));
        await Run("NMT.ADDRESS", "other-reset-node", PowerOn, Cmd(Start), Cmd("812B").Act(), Is(State.Operational));
        await Run("NMT.ADDRESS", "other-reset-communication", PowerOn, Cmd(Start), Cmd("827F").Act(), Is(State.Operational));
    }

    [Theory]
    [InlineData("reset-communication", ResetCommunication)]
    [InlineData("reset-node", ResetNode)]
    public Task Reset_Restores_The_Power_On_Value_Of_A_Communication_Parameter(string vector, string command) =>
        Run("NMT.RESET.VALUES", vector, PowerOn, Heartbeat(100), Tick(100, InPreOperational), ReadHeartbeat(100),
            Cmd(command, BootUp).Act(), ReadHeartbeat(0).Check(), Tick(100).Check(), Tick(1000).Check());

    [Fact]
    public async Task Sdo_Is_Served_Except_In_Stopped()
    {
        await Run("STATE.SDO", "pre-operational", PowerOn, ReadHeartbeat(0).Act());
        await Run("STATE.SDO", "operational", PowerOn, Cmd(Start), ReadHeartbeat(0).Act());
        await Run("STATE.SDO", "stopped", PowerOn, Cmd(Stop), ReadHeartbeat(null).Act(), Cmd(PreOperational).Check(), ReadHeartbeat(0).Check());
        await Run("STATE.SDO", "stopped-download", PowerOn, Cmd(Stop), new NmtStep(new NodeReplay.Receive(0x62A, "2B17100064000000")).Act(),
            Tick(1000).Check(), Cmd(PreOperational).Check(), ReadHeartbeat(0).Check());
    }

    [Fact]
    public async Task Node_Control_And_Error_Control_Work_In_Stopped()
    {
        await Run("STATE.CONTROL", "start", PowerOn, Cmd(Stop), Cmd(Start).Act(), Is(State.Operational));
        await Run("STATE.CONTROL", "reset", PowerOn, Cmd(Stop), Cmd(ResetCommunication, BootUp).Act(), Is(State.PreOperational));
        await Run("STATE.CONTROL", "heartbeat", PowerOn, Heartbeat(100), Cmd(Stop, On72A(InStopped)), Tick(100, InStopped).Act(), Tick(100, InStopped).Act());
        await Run("STATE.CONTROL", "guarding", PowerOn, Cmd(Stop), Guard(InStopped).Act());
    }

    [Fact]
    public async Task Heartbeat_Reports_The_State_Once_Per_Producer_Time()
    {
        // The heartbeat that announces each change is the library's own choice, see P-HB.CHANGE.
        await Run("HB.FORMAT", "each-state", PowerOn, Heartbeat(100), Tick(100, InPreOperational).Act(), Cmd(Start, On72A(InOperational)).Act(),
            Tick(100, InOperational).Act(), Cmd(Stop, On72A(InStopped)).Act(), Tick(100, InStopped).Act(),
            Cmd(PreOperational, On72A(InPreOperational)).Act(), Tick(100, InPreOperational).Act());
        await Run("HB.CYCLE", "100-ms", PowerOn, Heartbeat(100), Tick(99).Act(), Tick(1, InPreOperational).Act(), Tick(99).Act(),
            Tick(1, InPreOperational).Act(), Tick(100, InPreOperational).Act());
        await Run("HB.CYCLE", "250-ms", PowerOn, Heartbeat(250), Tick(249).Act(), Tick(1, InPreOperational).Act(), Tick(249).Act(), Tick(1, InPreOperational).Act());
        await Run("HB.CYCLE", "1-ms", PowerOn, Heartbeat(1), Tick(1, InPreOperational).Act(), Tick(1, InPreOperational).Act());
        await Run("HB.CYCLE", "changed", PowerOn, Heartbeat(100), Tick(100, InPreOperational), Heartbeat(50).Act(), Tick(49).Act(),
            Tick(1, InPreOperational).Act(), Tick(50, InPreOperational).Act());
        await Run("P-HB.FIRST", "after-one-period", PowerOn, Heartbeat(100).Act(), Tick(99).Check(), Tick(1, InPreOperational).Check());
        // 40 ms into the cycle the state changes. The next cyclic heartbeat is still due at 100 ms.
        await Run("P-HB.CHANGE", "start", PowerOn, Heartbeat(100), Tick(40), Cmd(Start, On72A(InOperational)).Act(), Tick(59).Check(),
            Tick(1, InOperational).Check());
        await Run("P-HB.CHANGE", "stop", PowerOn, Heartbeat(100), Tick(40), Cmd(Stop, On72A(InStopped)).Act(), Tick(59).Check(), Tick(1, InStopped).Check());
        await Run("P-HB.CHANGE", "producer-off", PowerOn, Cmd(Start).Act(), Cmd(Stop).Act(), Cmd(PreOperational).Act());
    }

    // #753. The clock steps past one tick or several in one go, which is what a callback that runs
    // late looks like. Producer time 100 ms, written at 0 ms, first heartbeat at 100 ms.
    [Theory]
    [InlineData("half-a-period", 150, 50)]        // the tick of 200 ms runs at 250 ms, the next is due at 300 ms
    [InlineData("three-ticks-overdue", 350, 50)]  // 450 ms: one heartbeat, the next at 500 ms
    [InlineData("exactly-on-the-next-tick", 200, 100)]
    [InlineData("long-stall", 60_050, 50)]
    public Task A_Heartbeat_Tick_Handled_Late_Does_Not_Move_The_Cycle(string vector, int step, int untilNext) =>
        Run("P-HB.LATE", vector, PowerOn, Heartbeat(100), Tick(100, InPreOperational), Tick(step, InPreOperational).Act(),
            Tick(untilNext - 1).Check(), Tick(1, InPreOperational).Check(), Tick(100, InPreOperational).Check());

    // A heartbeat that announces a change of state between two late ticks leaves the grid alone too.
    [Fact]
    public Task A_Late_Heartbeat_Tick_And_A_Change_Of_State_Leave_The_Grid() =>
        Run("P-HB.LATE", "with-a-change-of-state", PowerOn, Heartbeat(100), Tick(100, InPreOperational), Tick(150, InPreOperational).Act(),
            Cmd(Start, On72A(InOperational)).Act(), Tick(49).Check(), Tick(1, InOperational).Check());

    [Fact]
    public async Task Heartbeat_Is_Off_At_Producer_Time_Zero()
    {
        await Run("HB.OFF", "default", PowerOn, Tick(1000).Act(), Tick(60_000).Act());
        await Run("HB.OFF", "set-back", PowerOn, Heartbeat(100), Tick(100, InPreOperational), Heartbeat(0).Act(), Tick(100).Act(), Tick(1000).Act());
    }

    [Fact]
    public async Task Guarding_Response_Carries_State_And_Toggle()
    {
        await Run("GUARD.RESPONSE", "pre-operational", PowerOn, Guard(InPreOperational).Act());
        await Run("GUARD.RESPONSE", "operational", PowerOn, Cmd(Start), Guard(InOperational).Act());
        await Run("GUARD.RESPONSE", "stopped", PowerOn, Cmd(Stop), Guard(InStopped).Act());
        // Bit 7 set on every second response: FFh = 80h + 127, 85h = 80h + 5.
        await Run("GUARD.TOGGLE", "alternates", PowerOn, Guard("7F").Act(), Guard("FF").Act(), Guard("7F").Act(), Guard("FF").Act());
        await Run("GUARD.TOGGLE", "across-states", PowerOn, Guard("7F").Act(), Cmd(Start).Act(), Guard("85").Act(), Cmd(Stop).Act(), Guard("04").Act(),
            Cmd(PreOperational).Act(), Guard("FF").Act());
        await Run("GUARD.TOGGLE", "reset-communication", PowerOn, Guard("7F"), Cmd(ResetCommunication, BootUp).Act(), Guard("7F").Act(), Guard("FF").Act());
        await Run("GUARD.TOGGLE", "reset-node", PowerOn, Guard("7F"), Cmd(ResetNode, BootUp).Act(), Guard("7F").Act());
        await Run("GUARD.TOGGLE", "another-node-is-polled", PowerOn, Guard("7F"), new NmtStep(new NodeReplay.Poll(0x72B)).Act(), Guard("FF").Act());
        await Run("GUARD.EXCLUSIVE", "heartbeat-on", PowerOn, Heartbeat(100), Guard().Act(), Tick(100, InPreOperational).Check());
        await Run("GUARD.EXCLUSIVE", "heartbeat-off-again", PowerOn, Heartbeat(100), Guard(), Heartbeat(0), Guard("7F").Act());
    }

    [Fact]
    public async Task Other_Node_Control_Frames_Change_Nothing()
    {
        await Run("P-NMT.CS", "cs-0", PowerOn, Cmd(Start), Cmd("002A").Act(), Is(State.Operational));
        await Run("P-NMT.CS", "cs-3", PowerOn, Cmd("032A").Act(), Is(State.PreOperational));
        await Run("P-NMT.CS", "cs-127", PowerOn, Cmd(Start), Cmd("7F2A").Act(), Is(State.Operational));
        await Run("P-NMT.CS", "cs-131", PowerOn, Cmd(Start), Cmd("832A").Act(), Is(State.Operational));
        await Run("P-NMT.LENGTH", "one-byte", PowerOn, Cmd("01").Act(), Is(State.PreOperational));
        await Run("P-NMT.LENGTH", "empty", PowerOn, Cmd("").Act(), Is(State.PreOperational));
        await Run("P-NMT.LENGTH", "three-bytes", PowerOn, Cmd("012A00").Act(), Is(State.Operational));
    }
}
