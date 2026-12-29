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
}
