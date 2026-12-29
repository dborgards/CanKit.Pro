using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using PdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-005, FR-CO-006, FR-CO-015, FR-CO-016, FR-CO-018, FR-CO-020, FR-CO-022, FR-CO-052, FR-CO-053. Vectors
// for the cia301.pdo.producer register. The node has node-ID 2Ah and lets its PDO parameters be
// written; they are written by SDO on 62Ah and answered on 5AAh. TPDO 1 is used throughout, on
// its CAN-ID 1AAh of the pre-defined connection set unless a vector says otherwise.
//
// The application's objects, with the values they start with:
//   2000h:00 UNSIGNED8  11h        rw, mappable
//   2001h:00 UNSIGNED16 2222h      rw, mappable
//   2002h:00 UNSIGNED8  33h        rw, not mappable
//   2004h:00 UNSIGNED32 44332211h  rw, mappable
//   2005h:00 UNSIGNED32 88776655h  rw, mappable
//   2006h:00 UNSIGNED8  66h        wo, mappable
//   2007h:00 BOOLEAN    1          rw, mappable
//   2008h:00 BOOLEAN    0          rw, mappable
public class Cia301PdoProducerReplayTests
{
    private const uint Valid = 0x000001AA, NoRtr = 0x400001AA, Destroyed = 0x800001AA, Default = 0xC00001AA;
    private const uint M8 = 0x20000008, M16 = 0x20010010, M32 = 0x20040020, N32 = 0x20050020;

    // The PDO of the mapping 2000h + 2001h, which most vectors use.
    private const string Pdo = "112222";

    private static NodeReplay Device(bool writable)
    {
        var replay = new NodeReplay(new CanOpenNodeOptions { WritableCommunicationParameters = writable });
        var od = replay.Node.ObjectDictionary;
        od.AddU8(0x2000, 0, 0x11, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU16(0x2001, 0, 0x2222, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2002, 0, 0x33, OdAccess.ReadWrite, pdoMappable: false);
        od.AddU32(0x2004, 0, 0x44332211, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU32(0x2005, 0, 0x88776655, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2006, 0, 0x66, OdAccess.WriteOnly, pdoMappable: true);
        od.AddRaw(0x2007, 0, OdDataType.Boolean, [1], OdAccess.ReadWrite, pdoMappable: true);
        od.AddRaw(0x2008, 0, OdDataType.Boolean, [0], OdAccess.ReadWrite, pdoMappable: true);
        return replay;
    }

    // The watchdog is a guard against a hang and asserts nothing about time. Its default of 5 s is
    // meant for a vector of a few steps; the one that counts 240 SYNCs took longer than that on a
    // loaded host, so the guard grows with the number of steps: half a second for each.
    private static Task Run(string rule, string vector, params PdoStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.PdoProducer, rule, vector, () => Device(writable: true), steps,
            watchdog: TimeSpan.FromSeconds(Math.Max(5, steps.Length / 2)));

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

    private static PdoStep CobId(uint value, uint? abort = null) => Wr(0x1800, 1, 4, value, abort);

    private static PdoStep Type(byte value, uint? abort = null) => Wr(0x1800, 2, 1, value, abort);

    private static PdoStep Inhibit(ushort value, uint? abort = null) => Wr(0x1800, 3, 2, value, abort);

    private static PdoStep EventTimer(ushort ms) => Wr(0x1800, 5, 2, ms);

    private static PdoStep SyncStart(byte value, uint? abort = null) => Wr(0x1800, 6, 1, value, abort);

    private static PdoStep Entry(int sub, uint value, uint? abort = null) => Wr(0x1A00, sub, 4, value, abort);

    private static PdoStep Count(byte value, uint? abort = null) => Wr(0x1A00, 0, 1, value, abort);

    private static PdoStep[] Mapping(params uint[] entries) =>
        entries.Select((entry, i) => Entry(i + 1, entry)).Append(Count((byte)entries.Length)).ToArray();

    // The PDOs expected on 1AAh follow each input by their data.
    private static PdoStep Event(params string[] pdos) => new(new NodeReplay.Event(1), pdos.Select(data => On(0x1AA, data)).ToArray());

    private static PdoStep Rtr(params string[] pdos) => new(new NodeReplay.Poll(0x1AA), pdos.Select(data => On(0x1AA, data)).ToArray());

    private static PdoStep Tick(int ms, params string[] pdos) => new(new NodeReplay.Advance(ms), pdos.Select(data => On(0x1AA, data)).ToArray());

    // The application writes one of its objects.
    private static PdoStep Set(int index, uint value, params string[] pdos) =>
        new(new NodeReplay.Set(index, 0, value), pdos.Select(data => On(0x1AA, data)).ToArray());

    // A SYNC on 080h, with its counter if it has one. The node takes it, and the PDOs follow.
    private static PdoStep Sync(params string[] pdos) => SyncNo(null, pdos);

    private static PdoStep SyncNo(byte? counter, params string[] pdos) =>
        new(new NodeReplay.Receive(0x080, counter is { } value ? $"{value:X2}" : ""),
            pdos.Select(data => On(0x1AA, data)).Append(new NodeReplay.Sync(counter)).ToArray());

    private static PdoStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as PdoStep[] ?? [(PdoStep)part]).ToArray();

    private static PdoStep[] Acting(params PdoStep[] steps) => steps.Select(step => step.Act()).ToArray();

    // TPDO 1 with the mapping 2000h + 2001h, created in Pre-operational with a transmission type.
    private static PdoStep[] Tpdo(byte type, uint cobId = Valid, ushort inhibit = 0, ushort timer = 0, byte start = 0) => Seq(
        PowerOn, Mapping(M8, M16), Type(type),
        inhibit == 0 ? Array.Empty<PdoStep>() : [Inhibit(inhibit)],
        timer == 0 ? Array.Empty<PdoStep>() : [EventTimer(timer)],
        start == 0 ? Array.Empty<PdoStep>() : [SyncStart(start)],
        CobId(cobId));

    private static PdoStep[] Running(byte type, uint cobId = Valid, ushort inhibit = 0, ushort timer = 0, byte start = 0) =>
        Seq(Tpdo(type, cobId, inhibit, timer, start), Start);

    [Fact]
    public async Task The_Communication_Record_Has_Six_Sub_Indices_And_No_Sub_Index_04h()
    {
        await Run("COMM.RECORD", "sub-index-00h", PowerOn, Rd(0x1800, 0, 1, 6).Act());
        await Run("COMM.RECORD", "sub-index-04h", PowerOn, RdAbort(0x1800, 4, 0x06090011).Act(), Wr(0x1800, 4, 1, 1, 0x06090011).Act());
        await Run("COMM.RECORD", "sub-index-07h", PowerOn, RdAbort(0x1800, 7, 0x06090011).Act());
    }

    [Fact]
    public Task The_First_Four_TPDOs_Use_The_Pre_Defined_Connection_Set() =>
        Run("COMM.CONNECTION", "tpdo-1-to-4", PowerOn, Rd(0x1800, 1, 4, 0xC00001AA).Act(), Rd(0x1801, 1, 4, 0xC00002AA).Act(),
            Rd(0x1802, 1, 4, 0xC00003AA).Act(), Rd(0x1803, 1, 4, 0xC00004AA).Act());

    [Fact]
    public async Task Bit_31_Decides_Whether_The_PDO_Exists()
    {
        await Run("COBID.VALID", "created", Seq(PowerOn, Mapping(M8, M16), Type(0xFF), Start, Event(), CobId(Valid).Act(), Event(Pdo).Check()));
        await Run("COBID.VALID", "destroyed", Seq(Running(0xFF), Event(Pdo), CobId(Destroyed).Act(), Event().Check(), Rtr().Check()));
        await Run("COBID.VALID", "created-again", Seq(Running(0xFF), CobId(Destroyed), Event(), CobId(Valid).Act(), Event(Pdo).Check()));
    }

    [Fact]
    public async Task The_CAN_ID_Of_An_Existing_PDO_Cannot_Be_Changed()
    {
        await Run("COBID.LOCKED", "another-can-id", Seq(Running(0xFF), CobId(0x000001AB, 0x06090030).Act(), Rd(0x1800, 1, 4, Valid).Check(), Event(Pdo).Check()));
        await Run("COBID.LOCKED", "another-frame-bit", Seq(Running(0xFF), CobId(0x200001AA, 0x06090030).Act(), Rd(0x1800, 1, 4, Valid).Check(), Event(Pdo).Check()));
        await Run("COBID.LOCKED", "bit-30-alone", Seq(Running(0xFF), CobId(NoRtr).Act(), Rd(0x1800, 1, 4, NoRtr).Check(), Event(Pdo).Check()));
        await Run("COBID.LOCKED", "destroyed-first", Seq(Running(0xFF), CobId(0x800001AA), CobId(0x000001AB).Act(), Rd(0x1800, 1, 4, 0x000001AB).Check(),
            new PdoStep(new NodeReplay.Event(1), On(0x1AB, Pdo)).Check()));
    }

    [Fact]
    public async Task Bit_30_Decides_Whether_A_Remote_Frame_Is_Answered()
    {
        await Run("COBID.RTR", "allowed", Seq(Running(0xFD), Rtr(Pdo).Act(), Rtr(Pdo).Act()));
        await Run("COBID.RTR", "not-allowed", Seq(Running(0xFD, NoRtr), Rtr().Act(), Rtr().Act()));
        await Run("COBID.RTR", "switched", Seq(Running(0xFD), Rtr(Pdo), Acting(CobId(NoRtr), Rtr(), CobId(Valid), Rtr(Pdo))));
        await Run("COBID.RTR", "not-allowed-event-driven", Seq(Running(0xFF, NoRtr), Rtr().Act(), Event(Pdo).Check()));
    }

    // 12345h cannot be the CAN-ID of a base frame, so a frame on it is an extended frame.
    [Fact]
    public Task Bit_29_Selects_The_Extended_Frame_Format() =>
        Run("COBID.FRAME", "29-bit-can-id", Seq(PowerOn, Mapping(M8, M16), Type(0xFF), CobId(0x20012345).Act(), Rd(0x1800, 1, 4, 0x20012345).Check(), Start.Check(),
            new PdoStep(new NodeReplay.Event(1), On(0x12345, Pdo)).Check()));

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
        Run("COBID.RESTRICTED", $"restricted-{id:X3}", PowerOn, CobId(0x80000000 | id, 0x06090030).Act(), Rd(0x1800, 1, 4, Default).Check());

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
        Run("COBID.RESTRICTED", $"free-{id:X3}", PowerOn, CobId(0x80000000 | id).Act(), Rd(0x1800, 1, 4, 0x80000000 | id).Check());

    [Fact]
    public async Task A_PDO_Cannot_Be_Created_On_The_CAN_ID_Of_The_SYNC()
    {
        await Run("P-COBID.SYNC", "on-080h", PowerOn, CobId(0x00000080, 0x06090030).Act(), Rd(0x1800, 1, 4, Default).Check());
        await Run("P-COBID.SYNC", "sync-moved-away", PowerOn, Wr(0x1005, 0, 4, 0x00000090), CobId(0x00000080).Act(), CobId(0x80000080).Act(),
            CobId(0x00000090, 0x06090030).Act());
    }

    [Theory]
    [InlineData(0xF1)]
    [InlineData(0xF5)]
    [InlineData(0xFB)]
    public Task A_Reserved_Transmission_Type_Is_Refused(byte type) =>
        Run("TYPE.RESERVED", $"type-{type:X2}", PowerOn, Type(type, 0x06090030).Act(), Rd(0x1800, 2, 1, 0xFE).Check());

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0xF0)]
    [InlineData(0xFC)]
    [InlineData(0xFD)]
    [InlineData(0xFE)]
    [InlineData(0xFF)]
    public Task A_Defined_Transmission_Type_Is_Taken(byte type) =>
        Run("TYPE.RESERVED", $"defined-{type:X2}", PowerOn, Type(type).Act(), Rd(0x1800, 2, 1, type).Check());

    [Fact]
    public async Task An_Acyclic_PDO_Follows_The_SYNC_After_Its_Event()
    {
        await Run("TYPE.ACYCLIC", "no-event", Seq(Running(0x00), Acting(Sync(), Sync(), Sync())));
        await Run("TYPE.ACYCLIC", "event-then-sync", Seq(Running(0x00), Sync(), Event().Act(), Sync(Pdo).Act(), Sync().Check(), Sync().Check()));
        await Run("TYPE.ACYCLIC", "two-events-one-sync", Seq(Running(0x00), Event().Act(), Event().Act(), Sync(Pdo).Act(), Sync().Check()));
        await Run("TYPE.ACYCLIC", "event-for-each-sync", Seq(Running(0x00), Acting(Event(), Sync(Pdo), Event(), Sync(Pdo)), Sync().Check()));
        await Run("TYPE.ACYCLIC", "application-write", Seq(Running(0x00), Set(0x2000, 0x99).Act(), Sync("992222").Act(), Sync().Check()));
    }

    [Fact]
    public async Task A_Cyclic_PDO_Follows_Every_Nth_SYNC()
    {
        await Run("TYPE.CYCLIC", "every-sync", Seq(Running(0x01), Acting(Sync(Pdo), Sync(Pdo), Sync(Pdo))));
        await Run("TYPE.CYCLIC", "every-third", Seq(Running(0x03), Acting(Sync(), Sync(), Sync(Pdo), Sync(), Sync(), Sync(Pdo), Sync())));
        await Run("TYPE.CYCLIC", "event-changes-nothing", Seq(Running(0x03), Acting(Sync(), Event(), Sync(), Event(), Sync(Pdo), Event(), Sync())));
        await Run("TYPE.CYCLIC", "data-at-the-sync", Seq(Running(0x01), Sync(Pdo), Set(0x2000, 0x99).Act(), Sync("992222").Act()));
        await Run("TYPE.CYCLIC", "every-240th", Seq(Running(0xF0), Acting(Enumerable.Repeat(Sync(), 239).ToArray()), Sync(Pdo).Act(), Sync().Check()));
    }

    [Fact]
    public async Task An_RTR_Only_Synchronous_PDO_Answers_With_The_Data_Of_The_Last_SYNC()
    {
        await Run("TYPE.RTR.SYNC", "sampled-at-the-sync", Seq(Running(0xFC), Sync().Act(), Rtr(Pdo).Act(), Set(0x2000, 0x99).Act(), Rtr(Pdo).Act(),
            Sync().Act(), Rtr("992222").Act(), Rtr("992222").Act()));
        await Run("TYPE.RTR.SYNC", "no-event", Seq(Running(0xFC), Sync().Act(), Event().Act(), Sync().Act()));
    }

    [Fact]
    public async Task An_RTR_Only_Event_Driven_PDO_Answers_With_The_Data_As_They_Are()
    {
        await Run("TYPE.RTR.EVENT", "sampled-at-the-rtr", Seq(Running(0xFD), Rtr(Pdo).Act(), Set(0x2000, 0x99).Act(), Rtr("992222").Act(), Rtr("992222").Act()));
        await Run("TYPE.RTR.EVENT", "no-event-no-sync", Seq(Running(0xFD), Acting(Event(), Sync(), Set(0x2001, 0x1234), Tick(1000))));
    }

    [Theory]
    [InlineData(0xFE)]
    [InlineData(0xFF)]
    public async Task An_Event_Driven_PDO_Is_Transmitted_On_Its_Event(byte type)
    {
        await Run("TYPE.EVENT", $"each-event-{type:X2}", Seq(Running(type), Acting(Event(Pdo), Event(Pdo), Event(Pdo))));
        await Run("TYPE.EVENT", $"sync-triggers-nothing-{type:X2}", Seq(Running(type), Acting(Sync(), Event(Pdo), Sync(), Sync())));
        await Run("TYPE.EVENT", $"time-triggers-nothing-{type:X2}", Seq(Running(type), Acting(Tick(1000), Event(Pdo), Tick(60_000))));
    }

    [Theory]
    [InlineData(0xFE)]
    [InlineData(0xFF)]
    public Task A_Remote_Frame_Requests_An_Event_Driven_PDO(byte type) =>
        Run("RTR.EVENT", $"type-{type:X2}", Seq(Running(type), Acting(Rtr(Pdo), Set(0x2001, 0x1234, "113412"), Rtr("113412"))));

    // 100 x 100 us = 10 ms.
    [Fact]
    public async Task The_Inhibit_Time_Keeps_Two_Transmissions_Apart()
    {
        await Run("INHIBIT", "second-event-waits", Seq(Running(0xFF, inhibit: 100), Event(Pdo), Event().Act(), Tick(9).Check(), Tick(1, Pdo).Check(), Tick(100).Check()));
        await Run("INHIBIT", "event-after-the-time", Seq(Running(0xFF, inhibit: 100), Event(Pdo), Acting(Tick(10), Event(Pdo), Tick(10), Event(Pdo))));
        await Run("INHIBIT", "one-step-of-100-us", Seq(Running(0xFF, inhibit: 15), Event(Pdo), Tick(1), Event().Act(), Tick(1, Pdo).Check()));
        await Run("INHIBIT", "off", Seq(Running(0xFF), Acting(Event(Pdo), Event(Pdo), Event(Pdo))));
        await Run("INHIBIT", "event-timer-waits-too", Seq(Running(0xFF, inhibit: 300, timer: 10), Event(Pdo), Tick(10).Act(), Tick(19).Act(), Tick(1, Pdo).Check()));
    }

    [Fact]
    public async Task The_Inhibit_Time_Of_An_Existing_PDO_Cannot_Be_Changed()
    {
        await Run("INHIBIT.LOCKED", "existing", Seq(Tpdo(0xFF, inhibit: 100), Inhibit(50, 0x06090030).Act(), Rd(0x1800, 3, 2, 100).Check()));
        await Run("INHIBIT.LOCKED", "destroyed", Seq(Tpdo(0xFF, inhibit: 100), CobId(Destroyed), Inhibit(50).Act(), Rd(0x1800, 3, 2, 50).Check()));
    }

    [Fact]
    public async Task The_Event_Timer_Transmits_Without_An_Event()
    {
        await Run("EVENT.TIMER", "every-50-ms", Seq(Tpdo(0xFF, timer: 50), Start, Tick(49).Act(), Tick(1, Pdo).Act(), Tick(49).Act(), Tick(1, Pdo).Act()));
        await Run("EVENT.TIMER", "counted-from-the-last-transmission", Seq(Tpdo(0xFF, timer: 50), Start, Tick(30), Event(Pdo), Tick(49).Act(), Tick(1, Pdo).Act()));
        await Run("EVENT.TIMER", "off", Seq(Running(0xFF), Tick(1000).Act(), Tick(60_000).Act()));
        await Run("EVENT.TIMER", "written-to-zero", Seq(Tpdo(0xFF, timer: 50), Start, Tick(50, Pdo), EventTimer(0).Act(), Tick(1000).Check()));
        await Run("EVENT.TIMER", "other-types-have-none", Seq(Tpdo(0xFD, timer: 50), Start, Tick(500).Act()));
    }

    // 1019h = 4: the counter runs 1, 2, 3, 4. Start value 3.
    [Fact]
    public async Task The_SYNC_With_The_Start_Value_Counts_As_The_First()
    {
        await Run("SYNC.START", "every-sync", Seq(Tpdo(0x01, start: 3), Wr(0x1019, 0, 1, 4), Start,
            Acting(SyncNo(4), SyncNo(1), SyncNo(2), SyncNo(3, Pdo), SyncNo(4, Pdo), SyncNo(1, Pdo))));
        await Run("SYNC.START", "every-second", Seq(Tpdo(0x02, start: 3), Wr(0x1019, 0, 1, 4), Start,
            Acting(SyncNo(1), SyncNo(2), SyncNo(3), SyncNo(4, Pdo), SyncNo(1), SyncNo(2, Pdo), SyncNo(3), SyncNo(4, Pdo))));
        await Run("SYNC.START", "entered-behind-it", Seq(Tpdo(0x01, start: 2), Wr(0x1019, 0, 1, 4), Start,
            Acting(SyncNo(3), SyncNo(4), SyncNo(1), SyncNo(2, Pdo), SyncNo(3, Pdo))));
        await Run("SYNC.START", "acyclic", Seq(Tpdo(0x00, start: 3), Wr(0x1019, 0, 1, 4), Start,
            Event(), Acting(SyncNo(1), SyncNo(2), SyncNo(3, Pdo), SyncNo(4))));
    }

    [Fact]
    public async Task Without_A_Start_Value_Or_A_Counter_Every_SYNC_Counts()
    {
        await Run("SYNC.START.OFF", "start-value-0", Seq(Tpdo(0x02), Wr(0x1019, 0, 1, 4), Start, Acting(SyncNo(3), SyncNo(4, Pdo), SyncNo(1), SyncNo(2, Pdo))));
        await Run("SYNC.START.OFF", "no-counter", Seq(Tpdo(0x02, start: 3), Start, Acting(Sync(), Sync(Pdo), Sync(), Sync(Pdo))));
    }

    [Fact]
    public async Task The_Start_Value_Of_An_Existing_PDO_Cannot_Be_Changed()
    {
        await Run("SYNC.START.LOCKED", "existing", Seq(Tpdo(0x01, start: 3), SyncStart(2, 0x06090030).Act(), Rd(0x1800, 6, 1, 3).Check()));
        await Run("SYNC.START.LOCKED", "destroyed", Seq(Tpdo(0x01, start: 3), CobId(Destroyed), SyncStart(2).Act(), Rd(0x1800, 6, 1, 2).Check()));
    }

    [Theory]
    [InlineData(241)]
    [InlineData(255)]
    public Task A_Start_Value_Above_240_Is_Refused(byte value) =>
        Run("P-START.RANGE", $"value-{value}", PowerOn, SyncStart(value, 0x06090030).Act(), Rd(0x1800, 6, 1, 0).Check(), SyncStart(240).Check());

    [Fact]
    public async Task The_PDO_Carries_The_Mapped_Objects_In_Their_Order()
    {
        await Run("MAP.LAYOUT", "8-16-32", Seq(PowerOn, Mapping(M8, M16, M32), Type(0xFF), CobId(Valid), Start, Event("11222211223344").Act()));
        await Run("MAP.LAYOUT", "32-16-8", Seq(PowerOn, Mapping(M32, M16, M8), Type(0xFF), CobId(Valid), Start, Event("11223344222211").Act()));
        await Run("MAP.LAYOUT", "eight-bytes", Seq(PowerOn, Mapping(M32, N32), Type(0xFF), CobId(Valid), Start, Event("1122334455667788").Act()));
        await Run("MAP.LAYOUT", "one-object", Seq(PowerOn, Mapping(M16), Type(0xFF), CobId(Valid), Start, Event("2222").Act(), Set(0x2001, 0xBEEF, "EFBE").Check()));
        await Run("MAP.LAYOUT", "the-same-object-twice", Seq(PowerOn, Mapping(M8, M8), Type(0xFF), CobId(Valid), Start, Event("1111").Act()));
        // Bit 0 is 2007h, bit 1 is 2008h, bit 2 is 2007h again, and 2000h follows from bit 3 on.
        await Run("MAP.LAYOUT", "single-bits", Seq(PowerOn, Mapping(0x20070001, 0x20080001, 0x20070001, M8), Type(0xFF), CobId(Valid), Start, Event("8D00").Act(),
            Set(0x2008, 1, "8F00").Check()));
        await Run("MAP.LAYOUT", "read-back", Seq(PowerOn, Mapping(M8, M16), Rd(0x1A00, 0, 1, 2).Act(), Rd(0x1A00, 1, 4, M8).Act(), Rd(0x1A00, 2, 4, M16).Act()));
    }

    [Fact]
    public async Task An_Entry_That_Cannot_Be_Mapped_Is_Refused()
    {
        await Run("MAP.OBJECT", "no-such-object", PowerOn, Entry(1, 0x30000008, 0x06020000).Act(), Rd(0x1A00, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "no-such-sub-index", PowerOn, Entry(1, 0x20000108, 0x06020000).Act(), Rd(0x1A00, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "not-mappable", PowerOn, Entry(1, 0x20020008, 0x06040041).Act(), Rd(0x1A00, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "shorter-than-the-object", PowerOn, Entry(1, 0x20010008, 0x06040041).Act(), Rd(0x1A00, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "longer-than-the-object", PowerOn, Entry(1, 0x20000010, 0x06040041).Act(), Rd(0x1A00, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "cannot-be-read", PowerOn, Entry(1, 0x20060008, 0x06040041).Act(), Rd(0x1A00, 1, 4, 0).Check());
        await Run("MAP.OBJECT", "a-communication-object", PowerOn, Entry(1, 0x10170010, 0x06040041).Act(), Rd(0x1A00, 1, 4, 0).Check());
    }

    [Fact]
    public async Task A_Number_Of_Entries_That_Does_Not_Fit_Is_Refused()
    {
        await Run("MAP.ENABLE", "nine-bytes", PowerOn, Entry(1, M32), Entry(2, N32), Entry(3, M8), Count(3, 0x06040042).Act(), Rd(0x1A00, 0, 1, 0).Check(),
            Count(2).Check());
        await Run("MAP.ENABLE", "an-entry-not-written", PowerOn, Entry(1, M8), Count(2, 0x06020000).Act(), Rd(0x1A00, 0, 1, 0).Check(), Count(1).Check());
        await Run("MAP.ENABLE", "fewer-than-written", Seq(PowerOn, Entry(1, M8), Entry(2, M16), Entry(3, M32), Count(2).Act(), Acting(Type(0xFF), CobId(Valid), Start),
            Event(Pdo).Check()));
    }

    [Theory]
    [InlineData(0x41)]
    [InlineData(0x80)]
    [InlineData(0xFD)]
    public Task A_Reserved_Number_Of_Entries_Is_Refused(byte count) =>
        Run("MAP.COUNT", $"count-{count:X2}", PowerOn, Entry(1, M8), Count(count, 0x06090030).Act(), Rd(0x1A00, 0, 1, 0).Check());

    [Fact]
    public async Task The_Mapping_Is_Changed_By_The_Five_Steps()
    {
        await Run("MAP.REMAP", "pre-operational", Seq(Tpdo(0xFF), Acting(CobId(Destroyed), Count(0), Entry(1, M32), Count(1), CobId(Valid)), Start.Check(), Event("11223344").Check()));
        await Run("MAP.REMAP", "operational", Seq(Running(0xFF), Event(Pdo), Acting(CobId(Destroyed), Count(0), Entry(1, M32), Entry(2, M8), Count(2), CobId(Valid)),
            Event("1122334411").Check()));
        await Run("MAP.REMAP", "shorter", Seq(Running(0xFF), Acting(CobId(Destroyed), Count(0), Count(1), CobId(Valid)), Event("11").Check()));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0xFC)]
    [InlineData(0xFD)]
    [InlineData(0xFF)]
    public async Task A_PDO_Is_Transmitted_In_Operational_Only(byte type)
    {
        // What each type is transmitted by, tried in every state. In Operational the sequence
        // transmits at least once, which the last vector shows.
        PdoStep[] Tried(params string[] sent) => TriedWith(Sync(), Sync(sent), sent);
        PdoStep[] TriedWith(PdoStep sync, PdoStep syncAndPdo, params string[] sent) => type switch
        {
            0x00 => [Event(), syncAndPdo],
            0x01 => [syncAndPdo],
            0xFC => [sync, Rtr(sent)],
            0xFD => [Rtr(sent)],
            _ => [Event(sent), Rtr(sent), Set(0x2000, 0x11, sent)],
        };
        // In Stopped the SYNC is not taken either (cia301.sync.consumer, RX.STATE).
        var unseen = new PdoStep(new NodeReplay.Receive(0x080, ""));
        await Run("STATE", $"pre-operational-{type:X2}", Seq(Tpdo(type), Acting(Tried())));
        await Run("STATE", $"stopped-{type:X2}", Seq(Tpdo(type), Stop, Acting(TriedWith(unseen, unseen))));
        await Run("STATE", $"left-operational-{type:X2}", Seq(Running(type), Tried(Pdo), PreOp.Act(), Tried().Select(step => step.Check()).ToArray()));
        await Run("STATE", $"operational-{type:X2}", Seq(Tpdo(type), Tried(), Start.Act(), Tried(Pdo).Select(step => step.Check()).ToArray()));
    }

    [Fact]
    public Task The_Event_Timer_Transmits_In_Operational_Only() =>
        Run("STATE", "event-timer", Seq(Tpdo(0xFF, timer: 50), Acting(Tick(50), Tick(50), Stop, Tick(50), Tick(50), Start), Tick(49).Check(), Tick(1, Pdo).Check()));

    [Fact]
    public Task A_TPDO_Starts_Out_Disabled() =>
        Run("P-DEFAULT", "tpdo-1", PowerOn, Rd(0x1800, 1, 4, Default).Act(), Rd(0x1800, 2, 1, 0xFE).Act(), Rd(0x1800, 3, 2, 0).Act(), Rd(0x1800, 5, 2, 0).Act(),
            Rd(0x1800, 6, 1, 0).Act(), Rd(0x1A00, 0, 1, 0).Act(), Rd(0x1A00, 1, 4, 0).Act(), Rd(0x1A00, 0x40, 4, 0).Act(), Start.Check(), Event().Check(), Rtr().Check());

    [Fact]
    public Task The_Parameters_Are_Constant_Unless_The_Device_Lets_Them_Be_Written() =>
        ReplayRunner.RunAsync(CanOpenRules.PdoProducer, "P-CONST", "default-device", () => Device(writable: false),
            [PowerOn, CobId(Valid, 0x06010002).Act(), Type(0x01, 0x06010002).Act(), Inhibit(100, 0x06010002).Act(), Wr(0x1800, 5, 2, 50, 0x06010002).Act(),
                SyncStart(1, 0x06010002).Act(), Entry(1, M8, 0x06010002).Act(), Count(1, 0x06010002).Act(), Rd(0x1800, 1, 4, Default).Check()]);

    [Fact]
    public async Task The_Mapping_Is_Written_Only_While_It_Is_Disabled()
    {
        await Run("P-MAP.LOCKED", "entry-while-enabled", Seq(PowerOn, Mapping(M8, M16), Entry(1, M32, 0x06010000).Act(), Rd(0x1A00, 1, 4, M8).Check()));
        await Run("P-MAP.LOCKED", "number-while-the-pdo-exists", Seq(Tpdo(0xFF), Count(0, 0x06010000).Act(), Count(1, 0x06010000).Act(), Rd(0x1A00, 0, 1, 2).Check()));
        await Run("P-MAP.LOCKED", "entry-while-the-pdo-exists", Seq(Tpdo(0xFF), Entry(1, M32, 0x06010000).Act(), Start.Check(), Event(Pdo).Check()));
        await Run("P-MAP.LOCKED", "number-to-number", Seq(PowerOn, Mapping(M8, M16), Count(1).Act(), Count(2).Act(), Rd(0x1A00, 0, 1, 2).Check()));
    }

    [Theory]
    [InlineData(0x20000000u)]
    [InlineData(0x20040041u)]
    [InlineData(0x200400FFu)]
    public Task An_Entry_Of_No_Length_Or_More_Than_64_Bit_Is_Refused(uint entry) =>
        Run("P-MAP.LENGTH", $"entry-{entry:X8}", PowerOn, Entry(1, entry, 0x06070010).Act(), Rd(0x1A00, 1, 4, 0).Check());

    [Fact]
    public async Task A_Dummy_Entry_Leaves_Zeros_In_The_PDO()
    {
        await Run("P-MAP.DUMMY", "between-two-objects", Seq(PowerOn, Mapping(M16, 0x00050008, M8), Type(0xFF), CobId(Valid), Start, Event("22220011").Act()));
        await Run("P-MAP.DUMMY", "unsigned32", Seq(PowerOn, Mapping(0x00070020, M8), Type(0xFF), CobId(Valid), Start, Event("0000000011").Act()));
        await Run("P-MAP.DUMMY", "no-such-data-type", PowerOn, Entry(1, 0x00080020, 0x06020000).Act(), Entry(1, 0x00050108, 0x06020000).Act());
    }

    [Fact]
    public Task A_PDO_Without_A_Mapping_Has_No_Data() =>
        Run("P-MAP.EMPTY", "created-without-mapping", PowerOn, Type(0xFF), CobId(Valid), Start, Event("").Act(), Rtr("").Act());

    [Fact]
    public async Task The_Events_Of_An_Event_Driven_PDO()
    {
        await Run("P-EVENT", "reported", Seq(Running(0xFF), Event(Pdo).Act()));
        await Run("P-EVENT", "application-write", Seq(Running(0xFF), Set(0x2000, 0x99, "992222").Act(), Set(0x2001, 0x1234, "993412").Act()));
        await Run("P-EVENT", "same-value", Seq(Running(0xFF), Set(0x2000, 0x11, Pdo).Act(), Set(0x2000, 0x11, Pdo).Act()));
        await Run("P-EVENT", "sdo-write", Seq(Running(0xFF), Wr(0x2000, 0, 1, 0x99).Act(), Event("992222").Check()));
        await Run("P-EVENT", "object-not-mapped", Seq(Running(0xFF), Set(0x2002, 0x99).Act(), Set(0x2004, 0x99).Act()));
    }

    [Fact]
    public async Task Events_Inside_The_Inhibit_Time_Become_One_PDO()
    {
        await Run("P-INHIBIT.PENDING", "several-events", Seq(Running(0xFF, inhibit: 100), Event(Pdo), Acting(Event(), Event(), Set(0x2000, 0x99), Event()), Tick(10, "992222").Check(),
            Tick(100).Check()));
        await Run("P-INHIBIT.PENDING", "remote-frame", Seq(Running(0xFF, inhibit: 100), Event(Pdo), Rtr().Act(), Tick(10, Pdo).Check(), Tick(100).Check()));
        await Run("P-INHIBIT.PENDING", "first-pdo", Seq(Tpdo(0xFF, inhibit: 100), Start, Event(Pdo).Act()));
        await Run("P-INHIBIT.PENDING", "left-operational", Seq(Running(0xFF, inhibit: 100), Event(Pdo), Acting(Event(), PreOp), Tick(10).Check(), Start.Check(), Tick(100).Check()));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0xF0)]
    public Task A_Remote_Frame_For_A_Synchronous_PDO_Is_Not_Answered(byte type) =>
        Run("P-RTR.SYNC", $"type-{type:X2}", Seq(Running(type), Rtr().Act(), Sync(type == 0x01 ? [Pdo] : []).Act(), Rtr().Act()));

    [Fact]
    public Task An_RTR_Only_Synchronous_PDO_Has_Nothing_To_Answer_With_Before_The_First_SYNC() =>
        Run("P-RTR.SYNC", "type-FC-before-the-first-sync", Seq(Running(0xFC), Rtr().Act(), Rtr().Act(), Sync().Check(), Rtr(Pdo).Check()));

    // 1007h is given in microseconds: 10 ms.
    [Fact]
    public async Task An_RTR_Only_Synchronous_PDO_Answers_Inside_The_Window_Only()
    {
        await Run("P-WINDOW.RTR", "inside-and-after", Seq(Tpdo(0xFC), Wr(0x1007, 0, 4, 10_000), Start, Sync(), Tick(9),
            Acting(Rtr(Pdo), Tick(1), Rtr(), Tick(100), Rtr(), Sync(), Rtr(Pdo))));
        await Run("P-WINDOW.RTR", "no-window", Seq(Running(0xFC), Sync(), Tick(60_000), Rtr(Pdo).Act()));
        await Run("P-WINDOW.RTR", "cyclic-pdo-at-the-sync", Seq(Tpdo(0x01), Wr(0x1007, 0, 4, 10_000), Start, Sync(Pdo).Act(), Tick(100).Act(), Sync(Pdo).Act()));
    }

    [Fact]
    public async Task Entering_Operational_Creates_The_PDO_From_The_Object_Dictionary()
    {
        await Run("STATE.CREATE", "written-in-pre-operational", Seq(Tpdo(0xFF), Start.Act(), Event(Pdo).Check()));
        await Run("STATE.CREATE", "changed-in-pre-operational", Seq(Running(0xFF), Event(Pdo), PreOp, CobId(Destroyed), Type(0x01), Count(0), Entry(1, M32), Count(1), CobId(Valid),
            Start.Act(), Event().Check(), Sync("11223344").Check()));
        await Run("STATE.CREATE", "written-in-stopped-is-not-served", Seq(Tpdo(0xFF), Stop, new PdoStep(new NodeReplay.Receive(0x62A, "2F00180201000000")).Act(),
            Start.Act(), Event(Pdo).Check()));
    }

    [Fact]
    public async Task Entering_Operational_Starts_A_TPDO_Afresh()
    {
        await Run("P-FRESH", "sync-count", Seq(Tpdo(0x03), Sync(), Sync(), Start.Act(), Sync().Check(), Sync().Check(), Sync(Pdo).Check()));
        await Run("P-FRESH", "sync-count-again", Seq(Running(0x03), Sync(), Sync(), PreOp, Start.Act(), Sync().Check(), Sync().Check(), Sync(Pdo).Check()));
        await Run("P-FRESH", "acyclic-event", Seq(Tpdo(0x00), Event(), Start.Act(), Sync().Check(), Event().Check(), Sync(Pdo).Check()));
        await Run("P-FRESH", "acyclic-event-again", Seq(Running(0x00), Event(), PreOp, Start.Act(), Sync().Check()));
        await Run("P-FRESH", "sample-for-a-remote-frame", Seq(Running(0xFC), Sync(), Rtr(Pdo), PreOp, Start.Act(), Rtr().Check(), Sync().Check(), Rtr(Pdo).Check()));
        await Run("P-FRESH", "event-time", Seq(Tpdo(0xFF, timer: 50), Tick(20), Start.Act(), Tick(49).Check(), Tick(1, Pdo).Check()));
        await Run("P-FRESH", "event-time-through-stopped", Seq(Tpdo(0xFF, timer: 50), Start, Tick(50, Pdo), Stop, Tick(130), Start.Act(), Tick(49).Check(), Tick(1, Pdo).Check()));
        await Run("P-FRESH", "nothing-on-entering", Seq(Tpdo(0xFF, timer: 50), Tick(500), Start.Act(), Tick(1).Check()));
    }
}
