using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;
using SyncStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-010, FR-CO-018, FR-CO-052. Vectors for the cia301.sync.producer and cia301.sync.consumer
// registers. The node has node-ID 2Ah. The SYNC is a frame on 080h, empty or with one byte of
// counter (CiA 301 v4.2.0 Figure 35); 1005h, 1006h and 1019h are written by SDO on 62Ah and
// answered on 5AAh. The cycle period is given in milliseconds here and written in microseconds.
public class Cia301SyncReplayTests
{
    private static Task Produce(string rule, string vector, params SyncStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SyncProducerRules, rule, vector, () => new NodeReplay(), steps);

    private static Task Consume(string rule, string vector, params SyncStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SyncConsumerRules, rule, vector, () => new NodeReplay(), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    private static SyncStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    private static SyncStep Cmd(string data) => new(new NodeReplay.Command(data));

    private static SyncStep Sdo(string request, string response) => new(new NodeReplay.Receive(0x62A, request), On(0x5AA, response));

    // Expedited downloads: four bytes to 1005h and 1006h, one byte to 1019h. With an abort code the write is refused.
    private static SyncStep CobId(uint value, uint? abort = null) =>
        Sdo($"23051000{Le(value)}", abort is { } code ? $"80051000{Le(code)}" : "6005100000000000");

    private static SyncStep Period(uint ms) => Sdo($"23061000{Le(ms * 1000)}", "6006100000000000");

    private static SyncStep Overflow(byte value, uint? abort = null) =>
        Sdo($"2F191000{value:X2}000000", abort is { } code ? $"80191000{Le(code)}" : "6019100000000000");

    private static SyncStep ReadCobId(uint value) => Sdo("4005100000000000", $"43051000{Le(value)}");

    private static SyncStep ReadOverflow(byte value) => Sdo("4019100000000000", $"4F191000{value:X2}000000");

    private static SyncStep Generate => CobId(0x40000080);

    // Time passes. The SYNCs expected on 080h follow by their data, "" for a data length of 0. The
    // device takes each SYNC it generated as one of its own (P-OWN).
    private static SyncStep Tick(int ms, params string[] syncs) => TickOn(0x080, ms, syncs);

    private static SyncStep TickOn(uint id, int ms, params string[] syncs) =>
        new(new NodeReplay.Advance(ms), syncs.Select(data => On(id, data))
            .Concat(syncs.Select(data => (NodeReplay.Observation)new NodeReplay.Sync(data.Length == 0 ? null : Convert.ToByte(data, 16)))).ToArray());

    // A frame on the bus and the SYNCs the node is expected to take from it.
    private static SyncStep Rx(uint id, string data, params NodeReplay.Observation[] seen) => new(new NodeReplay.Receive((int)id, data), seen);

    private static NodeReplay.Observation Taken(byte? counter = null) => new NodeReplay.Sync(counter);

    private static SyncStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as SyncStep[] ?? [(SyncStep)part]).ToArray();

    private static SyncStep[] Acting(params SyncStep[] steps) => steps.Select(step => step.Act()).ToArray();

    // Generating every 100 ms from power-on, with or without a counter.
    private static SyncStep[] Running(byte overflow = 0) =>
        overflow == 0 ? [PowerOn, Period(100), Generate] : [PowerOn, Overflow(overflow), Period(100), Generate];

    [Fact]
    public async Task No_Sync_Without_The_Generate_Bit_And_A_Period()
    {
        await Produce("SYNC.OFF", "default", PowerOn, ReadCobId(0x00000080).Act(), Tick(1000).Act(), Tick(60_000).Act());
        await Produce("SYNC.OFF", "period-alone", PowerOn, Period(100), Tick(100).Act(), Tick(1000).Act());
        await Produce("SYNC.OFF", "generate-alone", PowerOn, Generate, Tick(100).Act(), Tick(1000).Act());
    }

    [Fact]
    public async Task Sync_Leaves_Once_Per_Period()
    {
        await Produce("SYNC.FORMAT", "empty-on-080", Seq(Running(), Tick(100, "").Act()));
        await Produce("P-OWN", "own-sync-is-taken", Seq(Running(), Tick(100, "").Act()));
        await Produce("SYNC.PERIOD", "100-ms", Seq(Running(), Acting(Tick(100, ""), Tick(99), Tick(1, ""), Tick(100, ""))));
        await Produce("SYNC.PERIOD", "250-ms", PowerOn, Period(250), Generate, Tick(250, "").Act(), Tick(249).Act(), Tick(1, "").Act());
        await Produce("SYNC.PERIOD", "1-ms", PowerOn, Period(1), Generate, Tick(1, "").Act(), Tick(1, "").Act(), Tick(1, "").Act());
        await Produce("SYNC.PERIOD", "operational", Seq(Running(), Cmd("012A"), Acting(Tick(100, ""), Tick(100, ""))));
    }

    [Fact]
    public async Task Sync_Starts_Within_One_Period_And_Stops_When_Switched_Off()
    {
        await Produce("SYNC.START", "generate-last", PowerOn, Period(100), Generate.Act(), Tick(100, "").Check());
        await Produce("SYNC.START", "period-last", PowerOn, Generate, Period(100).Act(), Tick(100, "").Check());
        await Produce("P-FIRST", "generate-last", PowerOn, Period(100), Generate.Act(), Tick(99).Check(), Tick(1, "").Check());
        await Produce("P-FIRST", "period-last", PowerOn, Generate, Period(100).Act(), Tick(99).Check(), Tick(1, "").Check());
        await Produce("SYNC.STOP", "generate-cleared", Seq(Running(), Tick(100, ""), CobId(0x00000080).Act(), Tick(100).Check(), Tick(1000).Check()));
        await Produce("SYNC.STOP", "period-zero", Seq(Running(), Tick(100, ""), Period(0).Act(), Tick(100).Check(), Tick(1000).Check()));
        await Produce("PERIOD.CHANGE", "100-to-50", Seq(Running(), Tick(100, ""), Period(50).Act(), Tick(50, "").Check(), Tick(49).Check(), Tick(1, "").Check()));
        await Produce("PERIOD.CHANGE", "100-to-200", Seq(Running(), Tick(100, ""), Period(200).Act(), Tick(200, "").Check(), Tick(199).Check(), Tick(1, "").Check()));
    }

    [Fact]
    public async Task Counter_Runs_From_One_To_The_Overflow_Value()
    {
        await Produce("COUNTER.LENGTH", "overflow-0", Seq(Running(), Tick(100, "").Act()));
        await Produce("COUNTER.LENGTH", "overflow-3", Seq(Running(3), Tick(100, "01").Act()));
        await Produce("COUNTER.SEQUENCE", "overflow-3", Seq(Running(3), Acting(Tick(100, "01"), Tick(100, "02"), Tick(100, "03"), Tick(100, "01"), Tick(100, "02"))));
        await Produce("COUNTER.SEQUENCE", "overflow-2", Seq(Running(2), Acting(Tick(100, "01"), Tick(100, "02"), Tick(100, "01"), Tick(100, "02"))));
        await Produce("COUNTER.SEQUENCE", "overflow-240", Seq(Running(240), Acting(Tick(100, "01"), Tick(100, "02"), Tick(100, "03"))));
    }

    [Fact]
    public async Task Counter_Starts_At_One_Again()
    {
        SyncStep[] advanced = Seq(Running(3), Tick(100, "01"), Tick(100, "02"));
        await Produce("COUNTER.START", "generate-bit", Seq(advanced, CobId(0x00000080).Act(), Generate.Act(), Tick(100, "01").Check(), Tick(100, "02").Check()));
        await Produce("COUNTER.START", "period", Seq(advanced, Period(0).Act(), Period(100).Act(), Tick(100, "01").Check(), Tick(100, "02").Check()));
        await Produce("COUNTER.STOPPED", "to-pre-operational", Seq(advanced, Cmd("022A").Act(), Cmd("802A").Act(), Tick(100, "01").Check(), Tick(100, "02").Check()));
        await Produce("COUNTER.STOPPED", "to-operational", Seq(advanced, Cmd("022A").Act(), Cmd("012A").Act(), Tick(100, "01").Check()));
        // Pre-operational to Operational is no such transition: the counter goes on.
        await Produce("COUNTER.STOPPED", "not-from-pre-operational", Seq(advanced, Cmd("012A").Act(), Tick(100, "03").Check(), Tick(100, "01").Check()));
    }

    [Fact]
    public async Task Overflow_Value_Is_Fixed_While_A_Period_Is_Set()
    {
        await Produce("COUNTER.LOCKED", "period-set", PowerOn, Period(100), Overflow(4, 0x08000022).Act(), ReadOverflow(0).Check());
        await Produce("COUNTER.LOCKED", "generating", Seq(Running(3), Tick(100, "01"), Overflow(4, 0x08000022).Act(), ReadOverflow(3).Check(), Tick(100, "02").Check()));
        await Produce("COUNTER.LOCKED", "period-0", PowerOn, Overflow(4).Act(), ReadOverflow(4).Check());
        await Produce("COUNTER.LOCKED", "period-back-to-0", PowerOn, Period(100), Period(0), Overflow(4).Act(), ReadOverflow(4).Check());
        // The same value is no change.
        await Produce("COUNTER.LOCKED", "same-value", Seq(Running(3), Overflow(3).Act(), Tick(100, "01").Check()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(241)]
    [InlineData(255)]
    public Task Reserved_Overflow_Values_Are_Refused(byte value) =>
        Produce("P-COUNTER.RESERVED", $"value-{value}", PowerOn, Overflow(value, 0x06090030).Act(), ReadOverflow(0).Check());

    [Fact]
    public async Task Cob_Id_Sync_Is_Fixed_While_The_Device_Generates()
    {
        await Produce("COBID.LOCKED", "other-can-id", Seq(Running(), CobId(0x40000081, 0x06090030).Act(), ReadCobId(0x40000080).Check(), Tick(100, "").Check()));
        await Produce("COBID.CHANGE", "to-081", PowerOn, Period(100), CobId(0x00000081).Act(), CobId(0x40000081).Act(), TickOn(0x081, 100, "").Check(),
            ReadCobId(0x40000081).Check());
        await Produce("COBID.FRAME", "bit-29", PowerOn, CobId(0x20000080, 0x06090030).Act(), ReadCobId(0x00000080).Check());
        await Produce("COBID.FRAME", "bit-29-with-generate", PowerOn, CobId(0x60000080, 0x06090030).Act(), ReadCobId(0x00000080).Check());
    }

    [Fact]
    public async Task Stopped_Generates_No_Sync()
    {
        await Produce("STATE.STOPPED", "stopped", Seq(Running(), Tick(100, ""), Cmd("022A").Act(), Tick(100).Act(), Tick(1000).Act()));
        await Produce("STATE.STOPPED", "pre-operational-again", Seq(Running(), Tick(100, ""), Cmd("022A"), Tick(100), Cmd("802A").Act(), Tick(100, "").Act()));
        // Stopped at 100 ms, left at 250 ms: the next tick of the cycle is at 300 ms.
        await Produce("P-RESUME", "mid-cycle", Seq(Running(), Tick(100, ""), Cmd("022A"), Tick(100), Tick(50), Cmd("802A").Act(), Tick(49).Check(),
            Tick(1, "").Check(), Tick(100, "").Check()));
    }

    // #751. The clock steps past one tick or several in one go, which is what a callback that runs
    // late looks like. Period 100 ms, first SYNC at 100 ms.

    // The tick due at 200 ms runs at 250 ms. The next one is still due at 300 ms.
    [Fact]
    public Task A_Tick_Handled_Late_Does_Not_Move_The_Cycle() =>
        Produce("P-LATE", "half-a-period", Seq(Running(), Tick(100, ""), Tick(150, "").Act(), Tick(49).Check(), Tick(1, "").Check(), Tick(100, "").Check()));

    // At 450 ms the ticks of 200, 300 and 400 ms are overdue: one SYNC, the next at 500 ms.
    [Fact]
    public Task Overdue_Ticks_Are_Skipped_Not_Caught_Up() =>
        Produce("P-LATE", "three-ticks-overdue", Seq(Running(), Tick(100, ""), Tick(350, "").Act(), Tick(49).Check(), Tick(1, "").Check(),
            Tick(100, "").Check()));

    // At 300 ms the tick of 200 ms is a whole period late and the one of 300 ms is due: one SYNC.
    [Fact]
    public Task A_Tick_A_Whole_Period_Late_Gives_Way_To_The_One_That_Is_Due() =>
        Produce("P-LATE", "exactly-on-the-next-tick", Seq(Running(), Tick(100, ""), Tick(200, "").Act(), Tick(99).Check(), Tick(1, "").Check()));

    [Fact]
    public Task Skipped_Ticks_Take_No_Counter_Value() =>
        Produce("P-LATE", "counter-over-a-stall", Seq(Running(3), Tick(100, "01"), Tick(350, "02").Act(), Tick(50, "03").Check(), Tick(100, "01").Check()));

    // 60 s without a tick handled: still one SYNC and the grid.
    [Fact]
    public Task A_Long_Stall_Ends_With_One_Sync_On_The_Grid() =>
        Produce("P-LATE", "long-stall", Seq(Running(), Tick(100, ""), Tick(60_050, "").Act(), Tick(49).Check(), Tick(1, "").Check()));

    [Theory]
    [InlineData("late-tick-in-stopped", 150)] // the tick at 200 ms handled 50 ms late
    [InlineData("stall-in-stopped", 450)]     // four ticks overdue
    public Task A_Tick_Late_In_Stopped_Does_Not_Move_The_Cycle(string vector, int stopped) =>
        Produce("P-RESUME", vector, Seq(Running(), Tick(100, ""), Cmd("022A"), Tick(stopped), Cmd("802A").Act(), Tick(49).Check(), Tick(1, "").Check(),
            Tick(100, "").Check()));

    [Fact]
    public async Task Sync_Is_Indicated_On_The_Can_Id_Of_1005h()
    {
        await Consume("RX.INDICATION", "pre-operational", PowerOn, Rx(0x080, "", Taken()).Act(), Rx(0x080, "", Taken()).Act());
        await Consume("RX.INDICATION", "operational", PowerOn, Cmd("012A"), Rx(0x080, "", Taken()).Act());
        await Consume("RX.COBID", "moved-to-081", PowerOn, CobId(0x00000081), Rx(0x080, "").Act(), Rx(0x081, "", Taken()).Act());
        await Consume("RX.COBID", "another-can-id", PowerOn, Rx(0x081, "").Act(), Rx(0x100, "").Act(), Rx(0x080, "", Taken()).Check());
        await Consume("RX.STATE", "stopped", PowerOn, Cmd("022A"), Rx(0x080, "").Act(), Rx(0x080, "").Act(), Cmd("802A").Check(), Rx(0x080, "", Taken()).Check());
        await Consume("RX.STATE", "stopped-then-operational", PowerOn, Cmd("022A"), Rx(0x080, "").Act(), Cmd("012A").Check(), Rx(0x080, "", Taken()).Check());
    }

    [Fact]
    public async Task Consumer_Does_Not_Hold_A_Counter_Against_Its_Own_Overflow_Value()
    {
        await Consume("RX.COUNTER", "in-sequence", PowerOn, Overflow(4), Rx(0x080, "01", Taken(1)).Act(), Rx(0x080, "02", Taken(2)).Act());
        await Consume("RX.COUNTER", "out-of-sequence", PowerOn, Overflow(4), Rx(0x080, "03", Taken(3)).Act(), Rx(0x080, "01", Taken(1)).Act(),
            Rx(0x080, "01", Taken(1)).Act());
        await Consume("RX.COUNTER", "above-the-own-overflow", PowerOn, Overflow(4), Rx(0x080, "05", Taken(5)).Act(), Rx(0x080, "C8", Taken(200)).Act(),
            Rx(0x080, "F0", Taken(240)).Act());
        await Consume("P-RX.RESERVED", "counter-0", PowerOn, Overflow(4), Rx(0x080, "00").Act(), Rx(0x080, "01", Taken(1)).Check());
        await Consume("P-RX.RESERVED", "counter-241", PowerOn, Overflow(4), Rx(0x080, "F1").Act(), Rx(0x080, "FF").Act(), Rx(0x080, "01", Taken(1)).Check());
    }

    [Fact]
    public async Task Sync_Of_The_Wrong_Data_Length_Is_Reported_Once()
    {
        // 8240h, unexpected SYNC data length, with the generic and the communication error bit.
        NodeReplay.Observation unexpected = On(0x0AA, "4082110000000000"), over = On(0x0AA, "0000000000000000");
        await Consume("P-RX.LENGTH", "byte-without-counter", PowerOn, Rx(0x080, "01", unexpected).Act(), Rx(0x080, "02").Act(),
            Rx(0x080, "", over, Taken()).Act(), Rx(0x080, "", Taken()).Check());
        await Consume("P-RX.LENGTH", "empty-with-counter", PowerOn, Overflow(4), Rx(0x080, "", unexpected).Act(), Rx(0x080, "").Act(),
            Rx(0x080, "01", over, Taken(1)).Act());
        await Consume("P-RX.LENGTH", "two-bytes", PowerOn, Overflow(4), Rx(0x080, "0102", unexpected).Act(), Rx(0x080, "02", over, Taken(2)).Act());
    }
}
