using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using EmcyStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-011, FR-CO-018, FR-CO-062. Vectors for the cia301.emcy.producer register. The node has
// node-ID 2Ah: its emergency object leaves on 0AAh, SDO requests arrive on 62Ah and are answered on
// 5AAh. Every frame is written out from Figure 38 and the object definitions of CiA 301 v4.2.0
// clause 7.5.2. The script is the application that reports an error and the master that reads the
// objects. The node keeps an error history of four entries.
public class Cia301EmcyProducerReplayTests
{
    private const string Generic = "0010010000000000";
    private const string NoError = "0000000000000000";

    private static Task Run(string rule, string vector, params EmcyStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.EmcyProducer, rule, vector, () => new NodeReplay(new CanOpenNodeOptions { ErrorHistoryCapacity = 4 }), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static EmcyStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    // The application reports an error. The emergency objects expected on 0AAh follow.
    private static EmcyStep Raise(ushort code, byte register, params string[] emergencies) => RaiseWith("", code, register, emergencies);

    // The same with a manufacturer-specific error field.
    private static EmcyStep RaiseWith(string field, ushort code, byte register, params string[] emergencies) =>
        new(new NodeReplay.Raise(code, register, field), emergencies.Select(data => On(0x0AA, data)).ToArray());

    private static EmcyStep Cmd(string data, params NodeReplay.Observation[] sent) => new(new NodeReplay.Command(data), sent);

    private static EmcyStep Tick(int ms) => new(new NodeReplay.Advance(ms));

    private static EmcyStep Sdo(string request, params string[] responses) =>
        new(new NodeReplay.Receive(0x62A, request), responses.Select(data => On(0x5AA, data)).ToArray());

    // Expedited upload. The response carries one byte (4Fh) or four (43h).
    private static EmcyStep Read8(ushort index, byte sub, byte value) =>
        Sdo($"40{index & 0xFF:X2}{index >> 8:X2}{sub:X2}00000000", $"4F{index & 0xFF:X2}{index >> 8:X2}{sub:X2}{value:X2}000000");

    private static EmcyStep Read32(ushort index, byte sub, uint value) =>
        Sdo($"40{index & 0xFF:X2}{index >> 8:X2}{sub:X2}00000000", $"43{index & 0xFF:X2}{index >> 8:X2}{sub:X2}{Le(value)}");

    private static EmcyStep ReadAborted(ushort index, byte sub, uint code) =>
        Sdo($"40{index & 0xFF:X2}{index >> 8:X2}{sub:X2}00000000", $"80{index & 0xFF:X2}{index >> 8:X2}{sub:X2}{Le(code)}");

    // Expedited download of four bytes to 1014h:00h.
    private static EmcyStep WriteCobId(uint value, uint? abort = null) =>
        Sdo($"23141000{Le(value)}", abort is { } code ? $"80141000{Le(code)}" : "6014100000000000");

    // Expedited download of one byte to 1003h:00h.
    private static EmcyStep WriteHistory(byte value, uint? abort = null) =>
        Sdo($"2F031000{value:X2}000000", abort is { } code ? $"80031000{Le(code)}" : "6003100000000000");

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    [Fact]
    public Task Device_Starts_Error_Free() =>
        Run("EMCY.FREE", "power-on", PowerOn.Act(), Read8(0x1001, 0, 0).Check(), Read8(0x1003, 0, 0).Check(), Tick(1000).Check());

    [Fact]
    public async Task Emergency_Object_Carries_Code_Register_And_Field()
    {
        await Run("EMCY.FORMAT", "generic", PowerOn, Raise(0x1000, 0x01, Generic).Act());
        await Run("EMCY.FORMAT", "code-8130-register-11", PowerOn, Raise(0x8130, 0x11, "3081110000000000").Act());
        await Run("EMCY.FORMAT", "with-field", PowerOn, RaiseWith("A1B2C3D4E5", 0x1000, 0x01, "001001A1B2C3D4E5").Act());
        await Run("EMCY.FORMAT", "code-ff01-register-81", PowerOn, RaiseWith("0102030405", 0xFF01, 0x81, "01FF810102030405").Act());
    }

    [Fact]
    public async Task Every_Reported_Error_Is_Transmitted_Once()
    {
        await Run("EMCY.ERROR", "first", PowerOn, Raise(0x1000, 0x01, Generic).Act());
        await Run("EMCY.ERROR", "second", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03, "1023030000000000").Act());
        await Run("EMCY.ERROR", "same-again", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x1000, 0x01, Generic).Act());
        await Run("EMCY.ERROR", "operational", PowerOn, Cmd("012A"), Raise(0x1000, 0x01, Generic).Act());
        await Run("EMCY.ONCE", "time-passes", PowerOn, Raise(0x1000, 0x01, Generic), Tick(1).Act(), Tick(1000).Act(), Tick(60_000).Act());
        await Run("EMCY.ONCE", "state-changes", PowerOn, Raise(0x1000, 0x01, Generic), Cmd("012A").Act(), Cmd("802A").Act());
    }

    [Fact]
    public async Task Error_Reset_Is_Transmitted_And_Clears_The_Register()
    {
        await Run("EMCY.RESET", "after-one-error", PowerOn, Raise(0x1000, 0x01, Generic), Read8(0x1001, 0, 0x01), Raise(0x0000, 0x00, NoError).Act(),
            Read8(0x1001, 0, 0x00).Check());
        await Run("EMCY.RESET", "after-two-errors", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03, "1023030000000000"),
            Raise(0x0000, 0x00, NoError).Act(), Read8(0x1001, 0, 0x00).Check());
        await Run("EMCY.CODES", "1000-then-0000", PowerOn, Raise(0x1000, 0x01, Generic).Act(), Raise(0x0000, 0x00, NoError).Act());
        await Run("P-HISTORY.RESET", "history-keeps-the-error", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x0000, 0x00, NoError).Act(),
            Read8(0x1003, 0, 1).Check(), Read32(0x1003, 1, 0x00001000).Check());
    }

    [Fact]
    public async Task Remote_Frame_Is_Not_Answered()
    {
        await Run("EMCY.RTR", "error-free", PowerOn, new EmcyStep(new NodeReplay.Poll(0x0AA)).Act());
        await Run("EMCY.RTR", "error-present", PowerOn, Raise(0x1000, 0x01, Generic), new EmcyStep(new NodeReplay.Poll(0x0AA)).Act());
    }

    [Fact]
    public async Task Error_Register_Is_The_One_Of_The_Last_Emergency()
    {
        await Run("REGISTER.VALUE", "generic", PowerOn, Raise(0x1000, 0x01, Generic), Read8(0x1001, 0, 0x01).Act());
        await Run("REGISTER.VALUE", "generic-current-voltage", PowerOn, Raise(0x2310, 0x07, "1023070000000000"), Read8(0x1001, 0, 0x07).Act());
        await Run("REGISTER.VALUE", "follows-the-last", PowerOn, Raise(0x2310, 0x03, "1023030000000000"), Raise(0x4200, 0x09, "0042090000000000"),
            Read8(0x1001, 0, 0x09).Act());
        // Communication error only: the generic bit comes with it.
        await Run("REGISTER.GENERIC", "communication", PowerOn, Raise(0x8100, 0x10, "0081110000000000").Act(), Read8(0x1001, 0, 0x11).Check());
        await Run("REGISTER.GENERIC", "manufacturer", PowerOn, Raise(0xFF00, 0x80, "00FF810000000000").Act(), Read8(0x1001, 0, 0x81).Check());
        // An error code with an empty register is an error situation as well.
        await Run("REGISTER.GENERIC", "empty-register", PowerOn, Raise(0x8100, 0x00, "0081010000000000").Act(), Read8(0x1001, 0, 0x01).Check());
        // Transition 2: the voltage error is gone, the current error remains, and the generic error with it.
        await Run("REGISTER.GENERIC", "reset-with-a-remaining-error", PowerOn, Raise(0x2310, 0x07, "1023070000000000"),
            Raise(0x0000, 0x02, "0000030000000000").Act(), Read8(0x1001, 0, 0x03).Check(), Raise(0x0000, 0x00, NoError).Check(), Read8(0x1001, 0, 0x00).Check());
        await Run("REGISTER.RESERVED", "bit-6", PowerOn, Raise(0x1000, 0x41, Generic).Act(), Read8(0x1001, 0, 0x01).Check());
    }

    [Fact]
    public async Task Error_History_Lists_The_Newest_Error_First()
    {
        await Run("HISTORY.COUNT", "one", PowerOn, Raise(0x1000, 0x01, Generic), Read8(0x1003, 0, 1).Act());
        await Run("HISTORY.COUNT", "three", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03, "1023030000000000"),
            Raise(0x4200, 0x09, "0042090000000000"), Read8(0x1003, 0, 3).Act());
        await Run("HISTORY.ORDER", "three", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03, "1023030000000000"),
            Raise(0x4200, 0x09, "0042090000000000"), Read32(0x1003, 1, 0x00004200).Act(), Read32(0x1003, 2, 0x00002310).Act(), Read32(0x1003, 3, 0x00001000).Act());
        await Run("P-HISTORY.EMPTY", "sub-index-1", PowerOn, ReadAborted(0x1003, 1, 0x08000024).Act());
        await Run("P-HISTORY.CAPACITY", "fifth-error", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03, "1023030000000000"),
            Raise(0x4200, 0x09, "0042090000000000"), Raise(0x5000, 0x01, "0050010000000000"), Raise(0x6100, 0x01, "0061010000000000").Act(),
            Read8(0x1003, 0, 4).Check(), Read32(0x1003, 1, 0x00006100).Check(), Read32(0x1003, 4, 0x00002310).Check());
        await Run("P-HISTORY.INFO", "field-a1b2", PowerOn, RaiseWith("A1B2C3D4E5", 0x1000, 0x01, "001001A1B2C3D4E5").Act(), Read32(0x1003, 1, 0xB2A11000).Check());
    }

    [Fact]
    public async Task Error_History_Is_Cleared_By_Writing_Zero_Only()
    {
        await Run("HISTORY.CLEAR", "two-errors", PowerOn, Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03, "1023030000000000"),
            WriteHistory(0).Act(), Read8(0x1003, 0, 0).Check(), ReadAborted(0x1003, 1, 0x08000024).Check());
        await Run("HISTORY.CLEAR", "then-a-new-error", PowerOn, Raise(0x1000, 0x01, Generic), WriteHistory(0).Act(),
            Raise(0x2310, 0x03, "1023030000000000").Check(), Read8(0x1003, 0, 1).Check(), Read32(0x1003, 1, 0x00002310).Check());
        await Run("HISTORY.WRITE", "value-1", PowerOn, Raise(0x1000, 0x01, Generic), WriteHistory(1, 0x06090030).Act(), Read8(0x1003, 0, 1).Check());
        await Run("HISTORY.WRITE", "value-ff", PowerOn, Raise(0x1000, 0x01, Generic), WriteHistory(0xFF, 0x06090030).Act(), Read8(0x1003, 0, 1).Check());
    }

    [Fact]
    public async Task Cob_Id_Emcy_Switches_The_Emergency_Object()
    {
        await Run("COBID.DEFAULT", "node-2a", PowerOn, Read32(0x1014, 0, 0x000000AA).Act());
        await Run("COBID.VALID", "bit-31-set", PowerOn, WriteCobId(0x800000AA), new EmcyStep(new NodeReplay.Raise(0x1000, 0x01, ""), new NodeReplay.Refused()).Act(),
            Tick(1000).Check(), Read32(0x1014, 0, 0x800000AA).Check());
        await Run("P-DISABLED", "refused", PowerOn, WriteCobId(0x800000AA), new EmcyStep(new NodeReplay.Raise(0x1000, 0x01, ""), new NodeReplay.Refused()).Act());
        await Run("COBID.VALID", "valid-again", PowerOn, WriteCobId(0x800000AA), WriteCobId(0x000000AA), Raise(0x1000, 0x01, Generic).Act());
        await Run("COBID.LOCKED", "other-can-id", PowerOn, WriteCobId(0x000000AB, 0x06090030).Act(), Read32(0x1014, 0, 0x000000AA).Check(),
            Raise(0x1000, 0x01, Generic).Check());
        await Run("COBID.CHANGE", "to-0ab", PowerOn, WriteCobId(0x800000AB).Act(), WriteCobId(0x000000AB).Act(),
            new EmcyStep(new NodeReplay.Raise(0x1000, 0x01, ""), On(0x0AB, Generic)).Act(), Read32(0x1014, 0, 0x000000AB).Check());
        await Run("COBID.FRAME", "bit-29", PowerOn, WriteCobId(0xA00000AA, 0x06090030).Act(), Read32(0x1014, 0, 0x000000AA).Check());
    }

    [Fact]
    public async Task Stopped_Holds_Emergencies_Back()
    {
        await Run("STATE.STOPPED", "one-error", PowerOn, Cmd("022A"), Raise(0x1000, 0x01).Act(), Tick(1000).Act());
        await Run("P-PENDING", "one-error", PowerOn, Cmd("022A"), Raise(0x1000, 0x01), Cmd("802A", On(0x0AA, Generic)).Act());
        await Run("P-PENDING", "most-recent-of-two", PowerOn, Cmd("022A"), Raise(0x1000, 0x01), Raise(0x2310, 0x03),
            Cmd("012A", On(0x0AA, "1023030000000000")).Act(), Tick(1000).Check());
    }

    // Clause 7.5.2.32 and the two emergency error codes of Table 26 that concern the CAN
    // controller. The script sets the state the controller's driver reports; the node reads it
    // every 50 ms.
    private static Task RunOn(CanOpenNodeOptions options, string rule, string vector, params EmcyStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.EmcyProducer, rule, vector, () => new NodeReplay(options), steps);

    private static CanOpenNodeOptions Behaving => new() { EnableErrorBehavior = true };

    private static EmcyStep Controller(string state) => new(new NodeReplay.Controller(state));

    private static EmcyStep Is(string state) => new(new NodeReplay.Inspect(), new State(state));

    private static EmcyStep Class(byte value) => Sdo($"2F291001{value:X2}000000", "6029100100000000");

    private static EmcyStep Wait(int ms, params string[] emergencies) => new(new NodeReplay.Advance(ms), emergencies.Select(data => On(0x0AA, data)).ToArray());

    private const string Start = "012A", BusOff = NodeReplay.Controller.BusOff, ErrorActive = NodeReplay.Controller.ErrorActive,
        ErrorPassive = NodeReplay.Controller.ErrorPassive;

    [Fact]
    public async Task A_Bus_Off_In_Operational_Is_Answered_As_1029h_Says()
    {
        await RunOn(Behaving, "BEHAVIOUR", "pre-operational", PowerOn, Cmd(Start), Is(State.Operational), Controller(BusOff).Act(), Wait(50).Act(),
            Is(State.PreOperational).Check());
        await RunOn(Behaving, "BEHAVIOUR", "no-change", PowerOn, Class(1), Cmd(Start), Controller(BusOff).Act(), Wait(50).Act(), Is(State.Operational).Check());
        await RunOn(Behaving, "BEHAVIOUR", "stopped", PowerOn, Class(2), Cmd(Start), Controller(BusOff).Act(), Wait(50).Act(), Is(State.Stopped).Check());
        await RunOn(Behaving, "BEHAVIOUR", "error-passive-is-no-bus-off", PowerOn, Cmd(Start), Controller(ErrorPassive).Act(), Wait(500).Act(),
            Is(State.Operational).Check());
    }

    [Fact]
    public Task A_Bus_Off_Is_Read_At_The_Next_Poll_Of_The_Controller() =>
        RunOn(Behaving, "P-BUSOFF.POLL", "49-and-1", PowerOn, Cmd(Start), Controller(BusOff).Act(), Wait(49).Act(), Is(State.Operational).Check(),
            Wait(1).Check(), Is(State.PreOperational).Check());

    [Fact]
    public async Task A_Recovery_From_Bus_Off_Does_Not_Start_The_Device_Again()
    {
        await RunOn(Behaving, "P-BUSOFF.RECOVERY", "pre-operational", PowerOn, Cmd(Start), Controller(BusOff), Wait(50), Is(State.PreOperational),
            Cmd(Start).Act(), Is(State.PreOperational).Check(), Controller(ErrorActive).Check(), Wait(50).Check(), Is(State.PreOperational).Check(),
            Cmd(Start).Check(), Is(State.Operational).Check());
        await RunOn(Behaving, "P-BUSOFF.RECOVERY", "stopped", PowerOn, Class(2), Cmd(Start), Controller(BusOff), Wait(50), Is(State.Stopped),
            Cmd(Start).Act(), Is(State.Stopped).Check(), Controller(ErrorActive).Check(), Wait(50).Check(), Is(State.Stopped).Check(),
            Cmd(Start).Check(), Is(State.Operational).Check());
        await RunOn(Behaving, "P-BUSOFF.RECOVERY", "through-error-passive", PowerOn, Cmd(Start), Controller(BusOff), Wait(50), Controller(ErrorPassive).Act(),
            Wait(50).Act(), Cmd(Start).Check(), Is(State.Operational).Check());
    }

    [Fact]
    public Task Without_The_Option_A_Bus_Off_Leaves_The_State() =>
        RunOn(new CanOpenNodeOptions(), "P-BUSOFF.OPT-IN", "operational", PowerOn, Cmd(Start), Controller(BusOff).Act(), Wait(500).Act(),
            Is(State.Operational).Check());

    [Fact]
    public async Task An_Error_Passive_Controller_Is_Reported_With_8120h()
    {
        await RunOn(new CanOpenNodeOptions { EmitControllerErrorEmcy = true }, "P-CONTROLLER.PASSIVE", "passive-and-active-again", PowerOn,
            Controller(ErrorPassive).Act(), Wait(49).Act(), Wait(1, "2081110000000000").Act(), Read8(0x1001, 0, 0x11).Check(), Wait(500).Check(),
            Controller(ErrorActive).Check(), Wait(50, NoError).Check(), Read8(0x1001, 0, 0x00).Check());
        await RunOn(new CanOpenNodeOptions(), "P-CONTROLLER.PASSIVE", "without-the-option", PowerOn, Controller(ErrorPassive).Act(), Wait(500).Act(),
            Read8(0x1001, 0, 0x00).Check());
    }

    [Fact]
    public async Task A_Recovery_From_Bus_Off_Is_Reported_With_8140h()
    {
        await RunOn(new CanOpenNodeOptions { EmitBusOffRecoveryEmcy = true }, "P-CONTROLLER.RECOVERED", "bus-off-and-back", PowerOn, Controller(BusOff),
            Wait(50), Wait(500), Controller(ErrorActive).Act(), Wait(50, "4081110000000000", NoError).Act(), Read8(0x1001, 0, 0x00).Check());
        await RunOn(new CanOpenNodeOptions(), "P-CONTROLLER.RECOVERED", "without-the-option", PowerOn, Controller(BusOff), Wait(50),
            Controller(ErrorActive).Act(), Wait(500).Act(), Read8(0x1001, 0, 0x00).Check());
    }

    // The inhibit time of the emergency object, clauses 4.4.1 and 7.5.2.18. The device has object
    // 1015h; the script is the application that reports errors faster than the inhibit time allows.
    private static CanOpenNodeOptions Inhibiting => new() { EnableEmcyInhibit = true, ErrorHistoryCapacity = 4 };

    private const string Current = "1023030000000000", Voltage = "1032050000000000", BootUp = "00";

    // Expedited download of two bytes to 1015h:00h, in multiples of 100 microseconds.
    private static EmcyStep Inhibit(ushort units) => Sdo($"2B151000{units & 0xFF:X2}{units >> 8:X2}0000", "6015100000000000");

    private static EmcyStep ReadInhibit(ushort units) => Sdo("4015100000000000", $"4B151000{units & 0xFF:X2}{units >> 8:X2}0000");

    [Fact]
    public async Task Emergency_Objects_Keep_The_Inhibit_Time_Apart()
    {
        await RunOn(Inhibiting, "INHIBIT", "10-ms", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03).Act(), Wait(9).Check(),
            Wait(1, Current).Check(), Wait(100).Check());
        await RunOn(Inhibiting, "INHIBIT", "1-ms", PowerOn, Inhibit(10), Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03).Act(), Wait(1, Current).Check());
        await RunOn(Inhibiting, "INHIBIT", "6553-5-ms", PowerOn, Inhibit(0xFFFF), Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03).Act(), Wait(6553).Check(),
            Wait(1, Current).Check());
        await RunOn(Inhibiting, "INHIBIT", "reported-9-ms-after", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Wait(9), Raise(0x2310, 0x03).Act(),
            Wait(1, Current).Check());
        await RunOn(Inhibiting, "INHIBIT", "error-reset-counts", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x0000, 0x00).Act(), Wait(9).Check(),
            Wait(1, NoError).Check(), Raise(0x1000, 0x01).Check(), Wait(9).Check(), Wait(1, Generic).Check());
        await RunOn(Inhibiting, "INHIBIT", "0-by-default", PowerOn, Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03, Current).Act(),
            Raise(0x3210, 0x05, Voltage).Act());
        await RunOn(Inhibiting, "INHIBIT", "0-written", PowerOn, Inhibit(100), Inhibit(0), Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03, Current).Act(),
            Raise(0x3210, 0x05, Voltage).Act());
    }

    [Fact]
    public async Task Object_1015h_Holds_The_Inhibit_Time()
    {
        await RunOn(Inhibiting, "INHIBIT.OBJECT", "default-write-read", PowerOn, ReadInhibit(0).Act(), Inhibit(100).Act(), ReadInhibit(100).Check(),
            Inhibit(0xFFFF).Check(), ReadInhibit(0xFFFF).Check());
        await RunOn(Inhibiting, "INHIBIT.OBJECT", "reset-communication", PowerOn, Inhibit(100), Cmd("822A", On(0x72A, BootUp)).Act(), ReadInhibit(0).Check());
        await RunOn(Inhibiting, "INHIBIT.OBJECT", "another-length", PowerOn, Inhibit(100), Sdo("2F15100032000000", "8015100013000706").Act(),
            Sdo("2315100032000000", "8015100012000706").Act(), ReadInhibit(100).Check(), Raise(0x1000, 0x01, Generic).Check(), Raise(0x2310, 0x03).Check(),
            Wait(9).Check(), Wait(1, Current).Check());
    }

    [Fact]
    public async Task Without_The_Option_There_Is_No_Inhibit_Time()
    {
        await Run("P-INHIBIT.OPT-IN", "no-object", PowerOn, ReadAborted(0x1015, 0, 0x06020000).Act(),
            Sdo("2B15100064000000", "8015100000000206").Act(), Raise(0x1000, 0x01, Generic).Check(), Raise(0x2310, 0x03, Current).Check());
    }

    [Fact]
    public async Task Waiting_Emergency_Objects_Leave_In_Order_One_Per_Inhibit_Time()
    {
        await RunOn(Inhibiting, "P-INHIBIT.ORDER", "three-in-a-row", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03).Act(),
            Raise(0x3210, 0x05).Act(), Wait(10, Current).Check(), Read8(0x1001, 0, 0x03).Check(), Wait(9).Check(), Wait(1, Voltage).Check(),
            Read8(0x1001, 0, 0x05).Check(), Read8(0x1003, 0, 3).Check(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.ORDER", "the-same-error-twice", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic).Act(), Raise(0x2310, 0x03).Act(),
            Raise(0x2310, 0x03).Act(), Wait(10, Current).Check(), Wait(10, Current).Check(), Wait(100).Check());
    }

    [Fact]
    public async Task The_Inhibit_Time_Delays_Nothing_It_Does_Not_Have_To()
    {
        await RunOn(Inhibiting, "P-INHIBIT.PROMPT", "after-the-time", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Wait(10), Raise(0x2310, 0x03, Current).Act(),
            Raise(0x3210, 0x05).Check(), Wait(10, Voltage).Check());
        await RunOn(Inhibiting, "P-INHIBIT.PROMPT", "first-after-boot-up", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic).Act());
        await RunOn(Inhibiting, "P-INHIBIT.PROMPT", "long-after", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Wait(60000), Raise(0x2310, 0x03, Current).Act());
    }

    // The application writes the object in its own dictionary: no response, the emergency object
    // alone. Written by SDO, the response and the emergency object leave from one step, and nothing
    // orders two frames of different kinds (#782); those vectors leave the order open.
    private static EmcyStep InhibitLocally(ushort units, params string[] emergencies) =>
        new(new NodeReplay.Set(0x1015, 0, units), emergencies.Select(data => On(0x0AA, data)).ToArray());

    [Fact]
    public async Task A_New_Inhibit_Time_Counts_For_The_One_That_Waits()
    {
        await RunOn(Inhibiting, "P-INHIBIT.CHANGE", "to-0", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Wait(4),
            InhibitLocally(0, Current).Act(), ReadInhibit(0).Check(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.CHANGE", "shorter-and-passed", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Wait(6),
            InhibitLocally(50, Current).Act(), ReadInhibit(50).Check(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.CHANGE", "shorter-and-not-passed", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Wait(4),
            Inhibit(50).Act(), Wait(1, Current).Check());
        await RunOn(Inhibiting, "P-INHIBIT.CHANGE", "longer", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Wait(6),
            Inhibit(200).Act(), Wait(4).Check(), Wait(9).Check(), Wait(1, Current).Check());
    }

    // The same written by SDO, the immediate path: the response and the emergency object leave from
    // one step. Each is expected exactly once; their order is left open, because nothing orders two
    // frames of different kinds (#782).
    [Fact]
    public async Task A_New_Inhibit_Time_Written_By_Sdo_Releases_The_One_That_Waits()
    {
        await RunOn(Inhibiting, "P-INHIBIT.CHANGE", "to-0-by-sdo", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Wait(4),
            new EmcyStep(new NodeReplay.Receive(0x62A, "2B15100000000000"), On(0x5AA, "6015100000000000"), On(0x0AA, Current)).InAnyOrder().Act(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.CHANGE", "shorter-and-passed-by-sdo", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Wait(6),
            new EmcyStep(new NodeReplay.Receive(0x62A, "2B15100032000000"), On(0x5AA, "6015100000000000"), On(0x0AA, Current)).InAnyOrder().Act(), Wait(100).Check());
    }

    [Fact]
    public async Task A_Waiting_Emergency_Object_Waits_Through_Stopped()
    {
        await RunOn(Inhibiting, "P-INHIBIT.STOPPED", "long-in-stopped", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Cmd("022A").Act(),
            Wait(1000).Act(), Cmd("012A", On(0x0AA, Current)).Act(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.STOPPED", "short-in-stopped", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Cmd("022A").Act(),
            Wait(4).Act(), Cmd("012A").Act(), Wait(5).Check(), Wait(1, Current).Check());
        // The application writes the object in its own dictionary: Stopped has no SDO.
        await RunOn(Inhibiting, "P-INHIBIT.STOPPED", "0-written-in-stopped", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Cmd("022A").Act(),
            new EmcyStep(new NodeReplay.Set(0x1015, 0, 0)).Act(), Wait(100).Act(), Cmd("012A", On(0x0AA, Current)).Act(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.STOPPED", "one-reported-in-stopped", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03),
            Cmd("022A").Act(), Wait(100).Act(), Raise(0x3210, 0x05).Act(), Cmd("012A", On(0x0AA, Current)).Act(), Wait(9).Check(), Wait(1, Voltage).Check());
    }

    [Fact]
    public async Task A_Reset_Drops_The_Emergency_Object_That_Waits()
    {
        await RunOn(Inhibiting, "P-INHIBIT.RESET", "reset-communication", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03),
            Cmd("822A", On(0x72A, BootUp)).Act(), Wait(100).Check(), Inhibit(100).Check(), Raise(0x3210, 0x05, Voltage).Check(), Raise(0x1000, 0x01).Check(),
            Wait(10, Generic).Check());
        await RunOn(Inhibiting, "P-INHIBIT.RESET", "two-that-wait", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03), Raise(0x3210, 0x05),
            Cmd("822A", On(0x72A, BootUp)).Act(), Wait(100).Check(), Read8(0x1003, 0, 1).Check());
        await RunOn(Inhibiting, "P-INHIBIT.RESET", "the-next-at-once", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03),
            Cmd("822A", On(0x72A, BootUp)).Act(), Raise(0x3210, 0x05, Voltage).Check(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.RESET", "reset-node", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03),
            Cmd("812A", On(0x72A, BootUp)).Act(), Wait(100).Check(), Inhibit(100).Check(), Raise(0x3210, 0x05, Voltage).Check());
        await RunOn(Inhibiting, "P-INHIBIT.RESET", "afresh-with-no-time-passed", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic),
            Cmd("822A", On(0x72A, BootUp)).Act(), Inhibit(100).Check(), Raise(0x3210, 0x05, Voltage).Check());
    }

    [Fact]
    public async Task Switching_The_Producer_Off_Releases_The_Emergency_Object_That_Waits()
    {
        await RunOn(Inhibiting, "P-INHIBIT.DISABLED", "bit-31", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03),
            WriteCobId(0x800000AA).Act(), Wait(100).Check(), Read8(0x1001, 0, 0x01).Check(), WriteCobId(0x000000AA).Check(), Wait(100).Check());
        await RunOn(Inhibiting, "P-INHIBIT.DISABLED", "on-again-within-the-time", PowerOn, Inhibit(100), Raise(0x1000, 0x01, Generic), Raise(0x2310, 0x03),
            WriteCobId(0x800000AA).Act(), WriteCobId(0x000000AA).Check(), Wait(100).Check(), Read8(0x1001, 0, 0x01).Check());
    }
}
