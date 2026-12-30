using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using PdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-005, FR-CO-017, FR-CO-018, FR-CO-020, FR-CO-022, FR-CO-024, FR-CO-053, FR-CO-054. Vectors
// for the cia301.pdo.consumer register. The node has node-ID 2Ah and lets its PDO parameters be
// written; they are written by SDO on 62Ah and answered on 5AAh. RPDO 1 is used throughout, on
// its CAN-ID 22Ah of the pre-defined connection set unless a vector says otherwise. The device
// and the application's objects are PdoReplayDevice's.
//
// What reaches the application is seen twice: as the indication of the RPDO with the data of
// the frame, and in the mapped objects, which are read by SDO.
public class Cia301PdoConsumerReplayTests
{
    private const uint Valid = 0x0000022A, Destroyed = 0x8000022A;
    private const uint M8 = 0x20000008, M16 = 0x20010010, M32 = 0x20040020, N32 = 0x20050020;

    private static Task Run(string rule, string vector, params PdoStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.PdoConsumer, rule, vector, () => PdoReplayDevice.Create(writable: true), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    private static string Mux(int index, int sub) => $"{index & 0xFF:X2}{index >> 8:X2}{sub:X2}";

    private static PdoStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    private static PdoStep Start => new(new NodeReplay.Command("012A"));

    private static PdoStep Stop => new(new NodeReplay.Command("022A"));

    private static PdoStep PreOp => new(new NodeReplay.Command("802A"));

    // An expedited download of 1, 2 or 4 bytes. With an abort code the write is refused.
    private static PdoStep Wr(int index, int sub, int size, uint value, uint? abort = null) =>
        new(new NodeReplay.Receive(0x62A, $"{(size == 1 ? "2F" : size == 2 ? "2B" : "23")}{Mux(index, sub)}{Le(value)}"),
            On(0x5AA, abort is { } code ? $"80{Mux(index, sub)}{Le(code)}" : $"60{Mux(index, sub)}00000000"));

    // An upload and the value it returns, or the abort code.
    private static PdoStep Rd(int index, int sub, int size, uint value) =>
        new(new NodeReplay.Receive(0x62A, $"40{Mux(index, sub)}00000000"),
            On(0x5AA, $"{(size == 1 ? "4F" : size == 2 ? "4B" : "43")}{Mux(index, sub)}{Le(value)}"));

    private static PdoStep RdAbort(int index, int sub, uint code) =>
        new(new NodeReplay.Receive(0x62A, $"40{Mux(index, sub)}00000000"), On(0x5AA, $"80{Mux(index, sub)}{Le(code)}"));

    private static PdoStep CobId(uint value, uint? abort = null) => Wr(0x1400, 1, 4, value, abort);

    private static PdoStep Type(byte value, uint? abort = null) => Wr(0x1400, 2, 1, value, abort);

    private static PdoStep Inhibit(ushort value, uint? abort = null) => Wr(0x1400, 3, 2, value, abort);

    private static PdoStep EventTimer(ushort ms) => Wr(0x1400, 5, 2, ms);

    private static PdoStep Entry(int sub, uint value, uint? abort = null) => Wr(0x1600, sub, 4, value, abort);

    private static PdoStep Count(byte value, uint? abort = null) => Wr(0x1600, 0, 1, value, abort);

    private static PdoStep[] Mapping(params uint[] entries) =>
        entries.Select((entry, i) => Entry(i + 1, entry)).Append(Count((byte)entries.Length)).ToArray();

    // The objects the vectors look at afterwards.
    private static PdoStep Is8(byte value) => Rd(0x2000, 0, 1, value);

    private static PdoStep Is16(ushort value) => Rd(0x2001, 0, 2, value);

    private static PdoStep Is32(uint value) => Rd(0x2004, 0, 4, value);

    private static NodeReplay.Observation Passed(string data) => new NodeReplay.Rpdo(1, data);

    // A frame on 22Ah. With passed it reaches the application at once; a frame may also make the node send.
    private static PdoStep Rx(string data, bool passed = false, params NodeReplay.Observation[] sent) =>
        new(new NodeReplay.Receive(0x22A, data), passed ? sent.Append(Passed(data)).ToArray() : sent);

    // A SYNC on 080h. The node takes it, and it passes the data of a synchronous RPDO if it holds any.
    private static PdoStep Sync(string? passes = null) =>
        new(new NodeReplay.Receive(0x080, ""), passes is null ? [new NodeReplay.Sync()] : [new NodeReplay.Sync(), Passed(passes)]);

    private static PdoStep Tick(int ms, params NodeReplay.Observation[] seen) => new(new NodeReplay.Advance(ms), seen);

    private static NodeReplay.Observation Emcy(ushort code, byte register = 0x11) =>
        On(0x0AA, $"{code & 0xFF:X2}{code >> 8:X2}{register:X2}0000000000");

    private static readonly NodeReplay.Observation TimedOut = new NodeReplay.RpdoTimeout(1);

    private static PdoStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as PdoStep[] ?? [(PdoStep)part]).ToArray();

    private static PdoStep[] Acting(params PdoStep[] steps) => steps.Select(step => step.Act()).ToArray();

    private static PdoStep[] Checking(params PdoStep[] steps) => steps.Select(step => step.Check()).ToArray();

    // RPDO 1 with the mapping 2000h + 2001h, created in Pre-operational.
    private static PdoStep[] Rpdo(byte type = 0xFF, uint cobId = Valid, ushort timer = 0) => Seq(
        PowerOn, Mapping(M8, M16), Type(type), timer == 0 ? Array.Empty<PdoStep>() : [EventTimer(timer)], CobId(cobId));

    private static PdoStep[] Running(byte type = 0xFF, uint cobId = Valid, ushort timer = 0) => Seq(Rpdo(type, cobId, timer), Start);

    [Fact]
    public async Task The_Communication_Record_Has_Five_Sub_Indices_And_Neither_04h_Nor_06h()
    {
        await Run("COMM.RECORD", "sub-index-00h", PowerOn, Rd(0x1400, 0, 1, 5).Act());
        await Run("COMM.RECORD", "sub-index-04h", PowerOn, RdAbort(0x1400, 4, 0x06090011).Act(), Wr(0x1400, 4, 1, 1, 0x06090011).Act());
        await Run("COMM.RECORD", "sub-index-06h", PowerOn, RdAbort(0x1400, 6, 0x06090011).Act(), Wr(0x1400, 6, 1, 1, 0x06090011).Act());
    }

    [Fact]
    public Task The_First_Four_RPDOs_Use_The_Pre_Defined_Connection_Set() =>
        Run("COMM.CONNECTION", "rpdo-1-to-4", PowerOn, Rd(0x1400, 1, 4, 0x8000022A).Act(), Rd(0x1401, 1, 4, 0x8000032A).Act(),
            Rd(0x1402, 1, 4, 0x8000042A).Act(), Rd(0x1403, 1, 4, 0x8000052A).Act());

    [Fact]
    public async Task Bit_31_Decides_Whether_The_RPDO_Exists()
    {
        await Run("COBID.VALID", "created", Seq(PowerOn, Mapping(M8, M16), Start, Rx("AA3412"), CobId(Valid).Act(), Rx("BB7856", passed: true).Check(), Is8(0xBB).Check()));
        await Run("COBID.VALID", "destroyed", Seq(Running(), Rx("AA3412", passed: true), CobId(Destroyed).Act(), Rx("BB7856").Check(), Is8(0xAA).Check()));
        await Run("COBID.VALID", "created-again", Seq(Running(), CobId(Destroyed), Rx("AA3412"), CobId(Valid).Act(), Rx("BB7856", passed: true).Check()));
    }

    [Fact]
    public async Task The_CAN_ID_Of_An_Existing_RPDO_Cannot_Be_Changed()
    {
        await Run("COBID.LOCKED", "another-can-id", Seq(Running(), CobId(0x0000022B, 0x06090030).Act(), Rd(0x1400, 1, 4, Valid).Check(), Rx("AA3412", passed: true).Check()));
        await Run("COBID.LOCKED", "another-frame-bit", Seq(Running(), CobId(0x2000022A, 0x06090030).Act(), Rd(0x1400, 1, 4, Valid).Check()));
        await Run("COBID.LOCKED", "bit-30", Seq(Running(), CobId(0x4000022A).Act(), Rd(0x1400, 1, 4, 0x4000022A).Check(), Rx("AA3412", passed: true).Check()));
        await Run("COBID.LOCKED", "destroyed-first", Seq(Running(), CobId(Destroyed), CobId(0x0000022B).Act(), Rd(0x1400, 1, 4, 0x0000022B).Check(), Rx("AA3412").Check(),
            new PdoStep(new NodeReplay.Receive(0x22B, "BB7856"), Passed("BB7856")).Check()));
    }

    // 12345h cannot be the CAN-ID of a base frame. Its lower 11 bit are 345h.
    [Fact]
    public Task Bit_29_Selects_The_Extended_Frame_Format() =>
        Run("COBID.FRAME", "29-bit-can-id", Seq(PowerOn, Mapping(M8, M16), CobId(0x20012345).Act(), Rd(0x1400, 1, 4, 0x20012345).Check(), Start.Check(),
            new PdoStep(new NodeReplay.Receive(0x345, "AA3412")).Check(), Is8(0x11).Check(),
            new PdoStep(new NodeReplay.ReceiveExtended(0x12345, "BB7856"), Passed("BB7856")).Check(), Is8(0xBB).Check()));

    [Theory]
    [InlineData(0x000u)]
    [InlineData(0x001u)]
    [InlineData(0x07Fu)]
    [InlineData(0x101u)]
    [InlineData(0x180u)]
    [InlineData(0x581u)]
    [InlineData(0x5FFu)]
    [InlineData(0x601u)]
    [InlineData(0x67Fu)]
    [InlineData(0x6E0u)]
    [InlineData(0x6FFu)]
    [InlineData(0x701u)]
    [InlineData(0x77Fu)]
    [InlineData(0x780u)]
    [InlineData(0x7FFu)]
    public Task A_Restricted_CAN_ID_Is_Refused(uint id) =>
        Run("COBID.RESTRICTED", $"restricted-{id:X3}", PowerOn, CobId(0x80000000 | id, 0x06090030).Act(), Rd(0x1400, 1, 4, Destroyed).Check());

    [Theory]
    [InlineData(0x080u)]
    [InlineData(0x100u)]
    [InlineData(0x181u)]
    [InlineData(0x580u)]
    [InlineData(0x600u)]
    [InlineData(0x680u)]
    [InlineData(0x6DFu)]
    [InlineData(0x700u)]
    public Task A_CAN_ID_Next_To_A_Restricted_Range_Is_Taken(uint id) =>
        Run("COBID.RESTRICTED", $"free-{id:X3}", PowerOn, CobId(0x80000000 | id).Act(), Rd(0x1400, 1, 4, 0x80000000 | id).Check());

    [Theory]
    [InlineData(0xF1)]
    [InlineData(0xF8)]
    [InlineData(0xFC)]
    [InlineData(0xFD)]
    public Task A_Reserved_Transmission_Type_Is_Refused(byte type) =>
        Run("TYPE.RESERVED", $"type-{type:X2}", PowerOn, Type(type, 0x06090030).Act(), Rd(0x1400, 2, 1, 0xFE).Check());

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0xF0)]
    [InlineData(0xFE)]
    [InlineData(0xFF)]
    public Task A_Defined_Transmission_Type_Is_Taken(byte type) =>
        Run("TYPE.RESERVED", $"defined-{type:X2}", PowerOn, Type(type).Act(), Rd(0x1400, 2, 1, type).Check());

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0x05)]
    [InlineData(0xF0)]
    public async Task A_Synchronous_RPDO_Reaches_The_Application_With_The_Next_SYNC(byte type)
    {
        await Run("TYPE.SYNC", $"with-the-sync-{type:X2}", Seq(Running(type), Rx("AA3412").Act(), Is8(0x11).Act(), Sync("AA3412").Act(), Is8(0xAA).Check(), Is16(0x1234).Check()));
        await Run("TYPE.SYNC", $"each-sync-{type:X2}", Seq(Running(type), Acting(Rx("AA3412"), Sync("AA3412"), Rx("BB7856"), Sync("BB7856")), Is8(0xBB).Check()));
        await Run("TYPE.SYNC", $"time-passes-nothing-{type:X2}", Seq(Running(type), Rx("AA3412").Act(), Tick(60_000).Act(), Is8(0x11).Check()));
    }

    [Theory]
    [InlineData(0xFE)]
    [InlineData(0xFF)]
    public async Task An_Event_Driven_RPDO_Reaches_The_Application_At_Once(byte type)
    {
        await Run("TYPE.EVENT", $"at-once-{type:X2}", Seq(Running(type), Rx("AA3412", passed: true).Act(), Is8(0xAA).Check(), Is16(0x1234).Check()));
        await Run("TYPE.EVENT", $"each-pdo-{type:X2}", Seq(Running(type), Acting(Rx("AA3412", passed: true), Rx("BB7856", passed: true), Rx("BB7856", passed: true)), Is8(0xBB).Check()));
        await Run("TYPE.EVENT", $"sync-plays-no-part-{type:X2}", Seq(Running(type), Acting(Sync(), Rx("AA3412", passed: true), Sync())));
    }

    [Fact]
    public async Task The_Inhibit_Time_Of_An_Existing_RPDO_Cannot_Be_Changed()
    {
        await Run("INHIBIT.LOCKED", "existing", Seq(Rpdo(), Inhibit(50, 0x06090030).Act(), Rd(0x1400, 3, 2, 0).Check()));
        await Run("INHIBIT.LOCKED", "destroyed", Seq(Rpdo(), CobId(Destroyed), Inhibit(50).Act(), Rd(0x1400, 3, 2, 50).Check()));
    }

    // Event timer 50 ms. The device of these vectors sends no EMCY: its 1014h is switched off, so
    // the indication stands alone. P-DEADLINE.EMCY has the EMCY.
    private static PdoStep EmcyOff => Wr(0x1014, 0, 4, 0x800000AA);

    [Fact]
    public async Task The_Event_Timer_Monitors_The_RPDO()
    {
        await Run("DEADLINE", "stays-away", Seq(Rpdo(timer: 50), EmcyOff, Start, Rx("AA3412", passed: true), Tick(49).Act(), Tick(1, TimedOut).Act(), Tick(1000).Check()));
        await Run("DEADLINE", "every-pdo-starts-the-time", Seq(Rpdo(timer: 50), EmcyOff, Start, Rx("AA3412", passed: true), Tick(40), Rx("BB7856", passed: true).Act(),
            Tick(49).Check(), Tick(1, TimedOut).Check()));
        await Run("DEADLINE", "starts-with-the-first-pdo", Seq(Rpdo(timer: 50), EmcyOff, Start, Tick(1000).Act(), Rx("AA3412", passed: true).Act(), Tick(49).Check(),
            Tick(1, TimedOut).Check()));
        await Run("DEADLINE", "told-again-after-a-pdo", Seq(Rpdo(timer: 50), EmcyOff, Start, Rx("AA3412", passed: true), Tick(50, TimedOut), Rx("BB7856", passed: true).Act(),
            Tick(50, TimedOut).Check()));
        await Run("DEADLINE", "off", Seq(Running(), Rx("AA3412", passed: true), Tick(60_000).Act()));
        await Run("DEADLINE", "written-while-it-exists", Seq(Rpdo(timer: 50), EmcyOff, Start, EventTimer(20).Act(), Rx("AA3412", passed: true).Check(), Tick(19).Check(),
            Tick(1, TimedOut).Check()));
        await Run("DEADLINE", "synchronous", Seq(Rpdo(0x01, timer: 50), EmcyOff, Start, Rx("AA3412"), Tick(49).Act(), Tick(1, TimedOut).Act()));
    }

    [Fact]
    public async Task The_PDO_Reaches_The_Mapped_Objects_In_Their_Order()
    {
        await Run("MAP.LAYOUT", "8-16-32", Seq(PowerOn, Mapping(M8, M16, M32), CobId(Valid), Start, Rx("AA3412DDCCBBEE", passed: true).Act(), Is8(0xAA).Check(), Is16(0x1234).Check(),
            Is32(0xEEBBCCDD).Check()));
        await Run("MAP.LAYOUT", "32-16-8", Seq(PowerOn, Mapping(M32, M16, M8), CobId(Valid), Start, Rx("DDCCBBEE3412AA", passed: true).Act(), Is8(0xAA).Check(), Is16(0x1234).Check(),
            Is32(0xEEBBCCDD).Check()));
        await Run("MAP.LAYOUT", "eight-bytes", Seq(PowerOn, Mapping(M32, N32), CobId(Valid), Start, Rx("0102030405060708", passed: true).Act(), Is32(0x04030201).Check(),
            Rd(0x2005, 0, 4, 0x08070605).Check()));
        // Bit 0 is 2007h, bit 1 is 2008h, and 2000h follows from bit 2 on: 2Eh = 0 1 and 0Bh, with 2000h = 0Bh.
        await Run("MAP.LAYOUT", "single-bits", Seq(PowerOn, Mapping(0x20070001, 0x20080001, M8), CobId(Valid), Start, Rx("2E00", passed: true).Act(), Rd(0x2007, 0, 1, 0).Check(),
            Rd(0x2008, 0, 1, 1).Check(), Is8(0x0B).Check()));
        await Run("MAP.LAYOUT", "objects-not-mapped-stay", Seq(PowerOn, Mapping(M16), CobId(Valid), Start, Rx("3412", passed: true).Act(), Is16(0x1234).Check(), Is8(0x11).Check(),
            Is32(0x44332211).Check()));
    }

    [Fact]
    public async Task A_Dummy_Entry_Takes_Its_Part_Of_The_Data_Away()
    {
        await Run("MAP.DUMMY", "between-two-objects", Seq(PowerOn, Mapping(M16, 0x00050008, M8), CobId(Valid), Start, Rx("3412FFAA", passed: true).Act(), Is16(0x1234).Check(),
            Is8(0xAA).Check()));
        await Run("MAP.DUMMY", "unsigned32-first", Seq(PowerOn, Mapping(0x00070020, M8), CobId(Valid), Start, Rx("FFFFFFFFAA", passed: true).Act(), Is8(0xAA).Check(),
            Is32(0x44332211).Check()));
        await Run("MAP.DUMMY", "a-length-that-is-not-the-data-types", PowerOn, Entry(1, 0x00050010, 0x06040041).Act(), Entry(1, 0x00070008, 0x06040041).Act());
    }

    [Fact]
    public async Task An_Entry_That_Cannot_Be_Mapped_Is_Refused()
    {
        await Run("MAP.OBJECT", "no-such-object", PowerOn, Entry(1, 0x30000008, 0x06020000).Act(), Rd(0x1600, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "no-such-sub-index", PowerOn, Entry(1, 0x20000108, 0x06020000).Act(), Rd(0x1600, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "not-mappable", PowerOn, Entry(1, 0x20020008, 0x06040041).Act(), Rd(0x1600, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "cannot-be-written", PowerOn, Entry(1, 0x20030008, 0x06040041).Act(), Rd(0x1600, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "write-only-is-fine", PowerOn, Entry(1, 0x20060008).Act(), Rd(0x1600, 1, 4, 0x20060008).Check());
        await Run("MAP.OBJECT", "shorter-than-the-object", PowerOn, Entry(1, 0x20010008, 0x06040041).Act(), Rd(0x1600, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "longer-than-the-object", PowerOn, Entry(1, 0x20000010, 0x06040041).Act(), Rd(0x1600, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "a-communication-object", PowerOn, Entry(1, 0x10170010, 0x06040041).Act(), Rd(0x1600, 1, 4, 0).Check());
    }

    [Fact]
    public async Task A_Number_Of_Entries_That_Does_Not_Fit_Is_Refused()
    {
        await Run("MAP.ENABLE", "nine-bytes", PowerOn, Entry(1, M32), Entry(2, N32), Entry(3, M8), Count(3, 0x06040042).Act(), Rd(0x1600, 0, 1, 0).Check(),
            Count(2).Check());
        await Run("MAP.ENABLE", "an-entry-not-written", PowerOn, Entry(1, M8), Count(2, 0x06020000).Act(), Rd(0x1600, 0, 1, 0).Check(), Count(1).Check());
        await Run("MAP.ENABLE", "fewer-than-written", Seq(PowerOn, Entry(1, M8), Entry(2, M16), Entry(3, M32), Count(2).Act(), Acting(CobId(Valid), Start),
            Rx("AA3412", passed: true).Check(), Is32(0x44332211).Check()));
    }

    [Theory]
    [InlineData(0x41)]
    [InlineData(0x80)]
    [InlineData(0xFD)]
    public Task A_Reserved_Number_Of_Entries_Is_Refused(byte count) =>
        Run("MAP.COUNT", $"count-{count:X2}", PowerOn, Entry(1, M8), Count(count, 0x06090030).Act(), Rd(0x1600, 0, 1, 0).Check());

    [Fact]
    public async Task The_Mapping_Is_Changed_By_The_Five_Steps()
    {
        await Run("MAP.REMAP", "pre-operational", Seq(Rpdo(), Acting(CobId(Destroyed), Count(0), Entry(1, M32), Count(1), CobId(Valid)), Start.Check(),
            Rx("DDCCBBEE", passed: true).Check(), Is32(0xEEBBCCDD).Check(), Is8(0x11).Check()));
        await Run("MAP.REMAP", "operational", Seq(Running(), Rx("AA3412", passed: true), Acting(CobId(Destroyed), Count(0), Entry(1, M32), Entry(2, M8), Count(2), CobId(Valid)),
            Rx("DDCCBBEE77", passed: true).Check(), Is32(0xEEBBCCDD).Check(), Is8(0x77).Check(), Is16(0x1234).Check()));
    }

    [Fact]
    public async Task A_PDO_With_More_Data_Is_Used_Up_To_The_Mapped_Length()
    {
        await Run("LENGTH.LONG", "one-byte-more", Seq(Running(), Rx("AA3412FF", passed: true).Act(), Is8(0xAA).Check(), Is16(0x1234).Check()));
        await Run("LENGTH.LONG", "eight-bytes", Seq(Running(), Rx("AA3412FFFFFFFFFF", passed: true).Act(), Is8(0xAA).Check(), Is16(0x1234).Check()));
        await Run("LENGTH.LONG", "synchronous", Seq(Running(0x01), Rx("AA3412FF").Act(), Sync("AA3412FF").Act(), Is8(0xAA).Check()));
    }

    [Fact]
    public async Task A_PDO_With_Less_Data_Is_Answered_With_EMCY_8210h()
    {
        await Run("LENGTH.SHORT", "one-byte-less", Seq(Running(), Rx("AA34", sent: Emcy(0x8210)).Act(), Is8(0x11).Check(), Is16(0x2222).Check()));
        await Run("LENGTH.SHORT", "no-data", Seq(Running(), Rx("", sent: Emcy(0x8210)).Act(), Is8(0x11).Check()));
        await Run("LENGTH.SHORT", "synchronous", Seq(Running(0x01), Rx("AA34", sent: Emcy(0x8210)).Act(), Sync().Check(), Is8(0x11).Check()));
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0xFF)]
    public async Task An_RPDO_Is_Processed_In_Operational_Only(byte type)
    {
        bool sync = type == 0x01;
        // The PDO and, for the synchronous kind, the SYNC that would pass it. In Stopped the SYNC is not taken either.
        PdoStep[] Tried(string data, bool passes, bool syncSeen = true) => sync
            ? [Rx(data), syncSeen ? Sync(passes ? data : null) : new PdoStep(new NodeReplay.Receive(0x080, ""))]
            : [Rx(data, passed: passes)];
        await Run("STATE", $"pre-operational-{type:X2}", Seq(Rpdo(type), Acting(Tried("AA3412", passes: false)), Is8(0x11).Check()));
        await Run("STATE", $"stopped-{type:X2}", Seq(Rpdo(type), Stop, Acting(Tried("AA3412", passes: false, syncSeen: false)), PreOp.Check(), Is8(0x11).Check()));
        await Run("STATE", $"left-operational-{type:X2}", Seq(Running(type), Tried("AA3412", passes: true), PreOp.Act(), Checking(Tried("BB7856", passes: false)), Is8(0xAA).Check()));
        await Run("STATE", $"operational-{type:X2}", Seq(Rpdo(type), Tried("AA3412", passes: false), Start.Act(), Checking(Tried("BB7856", passes: true)), Is8(0xBB).Check()));
    }

    [Fact]
    public async Task Entering_Operational_Creates_The_RPDO_From_The_Object_Dictionary()
    {
        await Run("STATE.CREATE", "written-in-pre-operational", Seq(Rpdo(), Start.Act(), Rx("AA3412", passed: true).Check()));
        await Run("STATE.CREATE", "changed-in-pre-operational", Seq(Running(), Rx("AA3412", passed: true), PreOp, CobId(Destroyed), Type(0x01), Count(0), Entry(1, M32), Count(1), CobId(Valid),
            Start.Act(), Rx("DDCCBBEE").Check(), Sync("DDCCBBEE").Check(), Is32(0xEEBBCCDD).Check(), Is8(0xAA).Check()));
    }

    // 1007h is given in microseconds: 10 ms.
    [Fact]
    public async Task A_Synchronous_RPDO_Received_After_The_Window_Is_Discarded()
    {
        await Run("WINDOW", "inside", Seq(Running(0x01), Wr(0x1007, 0, 4, 10_000), Sync(), Tick(9), Rx("AA3412").Act(), Tick(100).Act(), Sync("AA3412").Act(), Is8(0xAA).Check()));
        await Run("WINDOW", "after", Seq(Running(0x01), Wr(0x1007, 0, 4, 10_000), Sync(), Tick(10), Rx("AA3412").Act(), Sync().Act(), Is8(0x11).Check()));
        await Run("WINDOW", "opened-again", Seq(Running(0x01), Wr(0x1007, 0, 4, 10_000), Sync(), Tick(50), Rx("AA3412"), Sync().Act(), Rx("BB7856").Act(), Sync("BB7856").Act(),
            Is8(0xBB).Check()));
        await Run("WINDOW", "before-the-first-sync", Seq(Running(0x01), Wr(0x1007, 0, 4, 10_000), Rx("AA3412").Act(), Sync().Act(), Is8(0x11).Check()));
        await Run("WINDOW", "off", Seq(Running(0x01), Sync(), Tick(60_000), Rx("AA3412").Act(), Sync("AA3412").Act()));
        await Run("WINDOW", "event-driven-has-none", Seq(Running(), Wr(0x1007, 0, 4, 10_000), Sync(), Tick(50), Rx("AA3412", passed: true).Act()));
    }

    [Fact]
    public Task An_RPDO_Starts_Out_Disabled() =>
        Run("P-DEFAULT", "rpdo-1", PowerOn, Rd(0x1400, 1, 4, Destroyed).Act(), Rd(0x1400, 2, 1, 0xFE).Act(), Rd(0x1400, 3, 2, 0).Act(), Rd(0x1400, 5, 2, 0).Act(),
            Rd(0x1600, 0, 1, 0).Act(), Rd(0x1600, 1, 4, 0).Act(), Rd(0x1600, 0x40, 4, 0).Act(), Start.Check(), Rx("AA3412").Check(), Is8(0x11).Check());

    [Fact]
    public Task The_Parameters_Are_Constant_Unless_The_Device_Lets_Them_Be_Written() =>
        ReplayRunner.RunAsync(CanOpenRules.PdoConsumer, "P-CONST", "default-device", () => PdoReplayDevice.Create(writable: false),
            [PowerOn, CobId(Valid, 0x06010002).Act(), Type(0x01, 0x06010002).Act(), Inhibit(100, 0x06010002).Act(), Wr(0x1400, 5, 2, 50, 0x06010002).Act(),
                Entry(1, M8, 0x06010002).Act(), Count(1, 0x06010002).Act(), Rd(0x1400, 1, 4, Destroyed).Check()]);

    [Fact]
    public async Task An_RPDO_Cannot_Be_Created_On_The_CAN_ID_Of_The_SYNC()
    {
        await Run("P-COBID.SYNC", "on-080h", PowerOn, CobId(0x00000080, 0x06090030).Act(), Rd(0x1400, 1, 4, Destroyed).Check());
        await Run("P-COBID.SYNC", "sync-moved-away", PowerOn, Wr(0x1005, 0, 4, 0x00000090), CobId(0x00000080).Act(), CobId(0x80000080).Act(),
            CobId(0x00000090, 0x06090030).Act());
    }

    [Fact]
    public async Task The_Mapping_Is_Written_Only_While_It_Is_Disabled()
    {
        await Run("P-MAP.LOCKED", "entry-while-enabled", Seq(PowerOn, Mapping(M8, M16), Entry(1, M32, 0x06010000).Act(), Rd(0x1600, 1, 4, M8).Check()));
        await Run("P-MAP.LOCKED", "number-while-the-rpdo-exists", Seq(Rpdo(), Count(0, 0x06010000).Act(), Count(1, 0x06010000).Act(), Rd(0x1600, 0, 1, 2).Check()));
        await Run("P-MAP.LOCKED", "entry-while-the-rpdo-exists", Seq(Rpdo(), Entry(1, M32, 0x06010000).Act(), Start.Check(), Rx("AA3412", passed: true).Check(), Is8(0xAA).Check()));
    }

    [Theory]
    [InlineData(0x20000000u)]
    [InlineData(0x20040041u)]
    [InlineData(0x200400FFu)]
    public Task An_Entry_Of_No_Length_Or_More_Than_64_Bit_Is_Refused(uint entry) =>
        Run("P-MAP.LENGTH", $"entry-{entry:X8}", PowerOn, Entry(1, entry, 0x06070010).Act(), Rd(0x1600, 1, 4, 0).Check());

    [Fact]
    public async Task The_SYNC_Passes_The_Data_Received_Last()
    {
        await Run("P-SYNC.LATEST", "three-before-the-sync", Seq(Running(0x01), Acting(Rx("AA3412"), Rx("BB7856"), Rx("CC0000")), Sync("CC0000").Act(), Is8(0xCC).Check(),
            Is16(0).Check()));
        await Run("P-SYNC.LATEST", "once", Seq(Running(0x01), Rx("AA3412"), Sync("AA3412"), Sync().Act(), Sync().Act(), Is8(0xAA).Check()));
        await Run("P-SYNC.LATEST", "nothing-received", Seq(Running(0x01), Sync().Act(), Sync().Act(), Is8(0x11).Check()));
    }

    [Fact]
    public async Task EMCY_8210h_Is_Sent_Once_Until_A_PDO_Is_Long_Enough()
    {
        await Run("P-SHORT.ONCE", "once", Seq(Running(), Rx("AA34", sent: Emcy(0x8210)), Acting(Rx("BB"), Rx(""), Rx("CC78")), Rd(0x1001, 0, 1, 0x11).Check(), Is8(0x11).Check()));
        await Run("P-SHORT.ONCE", "ended-by-a-pdo", Seq(Running(), Rx("AA34", sent: Emcy(0x8210)), Rx("BB7856", passed: true, Emcy(0x0000, 0x00)).Act(), Rd(0x1001, 0, 1, 0).Check(),
            Is8(0xBB).Check(), Rx("CC", sent: Emcy(0x8210)).Check()));
        await Run("P-SHORT.ONCE", "ended-by-a-longer-pdo", Seq(Running(), Rx("AA34", sent: Emcy(0x8210)), Rx("BB7856FFFF", passed: true, Emcy(0x0000, 0x00)).Act()));
    }

    [Fact]
    public async Task EMCY_8250h_Goes_With_The_Timeout()
    {
        await Run("P-DEADLINE.EMCY", "once", Seq(Running(timer: 50), Rx("AA3412", passed: true), Tick(50, Emcy(0x8250), TimedOut).Act(), Tick(1000).Check(), Rd(0x1001, 0, 1, 0x11).Check()));
        await Run("P-DEADLINE.EMCY", "ended-by-a-pdo", Seq(Running(timer: 50), Rx("AA3412", passed: true), Tick(50, Emcy(0x8250), TimedOut),
            Rx("BB7856", passed: true, Emcy(0x0000, 0x00)).Act(), Rd(0x1001, 0, 1, 0).Check(), Tick(49).Check(), Tick(1, Emcy(0x8250), TimedOut).Check()));
        await Run("P-DEADLINE.EMCY", "a-short-pdo-does-not-start-the-time", Seq(Running(timer: 50), Rx("AA3412", passed: true), Tick(40), Rx("BB", sent: Emcy(0x8210)).Act(),
            Tick(9).Check(), Tick(1, Emcy(0x8250), TimedOut).Check()));
    }

    [Fact]
    public async Task The_Timeout_Is_Not_Told_Outside_Operational()
    {
        await Run("P-DEADLINE.STATE", "pre-operational", Seq(Rpdo(timer: 50), EmcyOff, Start, Rx("AA3412", passed: true), Tick(20), PreOp.Act(), Tick(1000).Check(), Start.Check(),
            Tick(1000).Check(), Rx("BB7856", passed: true).Check(), Tick(49).Check(), Tick(1, TimedOut).Check()));
        await Run("P-DEADLINE.STATE", "stopped", Seq(Rpdo(timer: 50), EmcyOff, Start, Rx("AA3412", passed: true), Tick(20), Stop.Act(), Tick(1000).Check(), Start.Check(),
            Tick(1000).Check()));
        await Run("P-DEADLINE.STATE", "destroyed", Seq(Rpdo(timer: 50), EmcyOff, Start, Rx("AA3412", passed: true), Tick(20), CobId(Destroyed).Act(), Tick(1000).Check()));
    }

    [Fact]
    public async Task An_Error_Of_An_RPDO_Stands_Until_A_PDO_Or_Its_Destruction_Ends_It()
    {
        await Run("P-ERROR.STATE", "timeout-through-pre-operational", Seq(Running(timer: 50), Rx("AA3412", passed: true), Tick(50, Emcy(0x8250), TimedOut), PreOp.Act(),
            Rd(0x1001, 0, 1, 0x11).Check(), Start.Check(), Rd(0x1001, 0, 1, 0x11).Check(), Rx("BB7856", passed: true, Emcy(0x0000, 0x00)).Check()));
        await Run("P-ERROR.STATE", "length-through-pre-operational", Seq(Running(), Rx("AA", sent: Emcy(0x8210)), PreOp.Act(), Rd(0x1001, 0, 1, 0x11).Check(), Start.Check(),
            Rx("BB", sent: []).Check(), Rx("CC7856", passed: true, Emcy(0x0000, 0x00)).Check()));
        await Run("P-ERROR.STATE", "both", Seq(Running(timer: 50), Rx("AA3412", passed: true), Tick(50, Emcy(0x8250), TimedOut), Rx("BB", sent: Emcy(0x8210)).Act(),
            Rx("CC7856", passed: true, Emcy(0x0000, 0x00)).Check(), Rd(0x1001, 0, 1, 0).Check()));
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0xFF)]
    public Task A_Remote_Frame_On_The_CAN_ID_Of_An_RPDO_Is_Ignored(byte type) =>
        Run("P-RTR", $"type-{type:X2}", Seq(Running(type), new PdoStep(new NodeReplay.Poll(0x22A)).Act(), new PdoStep(new NodeReplay.Receive(0x080, ""), new NodeReplay.Sync()).Check(),
            Is8(0x11).Check()));

    [Fact]
    public async Task Data_Held_For_A_SYNC_Do_Not_Survive_Leaving_Operational()
    {
        await Run("P-FRESH", "pre-operational", Seq(Running(0x01), Rx("AA3412"), Acting(PreOp, Start), Sync().Check(), Is8(0x11).Check()));
        await Run("P-FRESH", "stopped", Seq(Running(0x01), Rx("AA3412"), Acting(Stop, Start), Sync().Check(), Is8(0x11).Check()));
        await Run("P-FRESH", "destroyed", Seq(Running(0x01), Rx("AA3412"), Acting(CobId(Destroyed), CobId(Valid)), Sync().Check(), Is8(0x11).Check()));
    }
}
