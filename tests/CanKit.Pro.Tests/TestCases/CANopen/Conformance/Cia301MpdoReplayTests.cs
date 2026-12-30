using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using MxStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.State;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-057. Vectors for the cia301.mpdo register, on the device of MpdoReplayDevice with node-ID
// 2Ah. An MPDO is eight bytes: the address type in bit 7 of byte 0 and a node-ID in bits 0 to 6,
// the index in bytes 1 and 2, the sub-index in byte 3 and the data from byte 4.
//   TPDO1 on 1AAh is the DAM-MPDO the device sends, TPDO2 on 2AAh its SAM-MPDO.
//   RPDO1 on 22Ah is the DAM-MPDO it receives, RPDO2 on 190h the SAM-MPDO of node 10h.
public class Cia301MpdoReplayTests
{
    // Scanner list: 2100h:02 with the sub-index after it, and 2004h:00.
    private static readonly uint[] Scanner = [0x0221_0002, 0x0020_0400];

    // Dispatching list: of node 10h, 2100h:01 to :03 go to 2200h:02 to :04, and 2001h:00 to 2001h:00.
    private static readonly ulong[] Dispatcher =
    [
        0x10UL | (0x01UL << 8) | (0x2100UL << 16) | (0x02UL << 32) | (0x2200UL << 40) | (3UL << 56),
        0x10UL | (0x2001UL << 16) | (0x2001UL << 40),
    ];

    private static Task Run(string rule, string vector, params MxStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.MultiplexPdo, rule, vector, () => MpdoReplayDevice.Create(Scanner, Dispatcher), steps);

    private static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    private static MxStep PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), new State(State.PreOperational));

    private static MxStep Start => new(new NodeReplay.Command("012A"));

    private static MxStep Stop => new(new NodeReplay.Command("022A"));

    private static MxStep PreOperational => new(new NodeReplay.Command("802A"));

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    // An expedited download of one, two or four bytes. With an abort code the write is refused.
    private static MxStep Write(int index, int sub, int size, uint value, uint? abort = null)
    {
        string mux = $"{index & 0xFF:X2}{index >> 8:X2}{sub:X2}";
        string command = size switch { 1 => "2F", 2 => "2B", _ => "23" };
        return new(new NodeReplay.Receive(0x62A, command + mux + Le(value)), On(0x5AA, abort is { } code ? "80" + mux + Le(code) : "60" + mux + "00000000"));
    }

    private static MxStep Read(int index, int sub, int size, uint value)
    {
        string mux = $"{index & 0xFF:X2}{index >> 8:X2}{sub:X2}";
        return new(new NodeReplay.Receive(0x62A, "40" + mux + "00000000"), On(0x5AA, (size switch { 1 => "4F", 2 => "4B", _ => "43" }) + mux + Le(value)));
    }

    // A PDO set invalid, given its mapping count and an event-driven type, and set valid again.
    private static MxStep[] Tpdo(int number, uint id, byte count) =>
    [
        Write(0x17FF + number, 1, 4, 0x8000_0000 | id), Write(0x19FF + number, 0, 1, 0), Write(0x19FF + number, 0, 1, count),
        Write(0x17FF + number, 2, 1, 0xFF), Write(0x17FF + number, 1, 4, 0x4000_0000 | id),
    ];

    private static MxStep[] Rpdo(int number, uint id, byte count) =>
    [
        Write(0x13FF + number, 1, 4, 0x8000_0000 | id), Write(0x15FF + number, 0, 1, 0), Write(0x15FF + number, 0, 1, count),
        Write(0x13FF + number, 1, 4, id),
    ];

    private static MxStep[] DamTx => Tpdo(1, 0x1AA, 0xFF);

    private static MxStep[] SamTx => Tpdo(2, 0x2AA, 0xFE);

    private static MxStep[] DamRx => Rpdo(1, 0x22A, 0xFF);

    private static MxStep[] SamRx => Rpdo(2, 0x190, 0xFE);

    // What the application asks for, and the MPDO that leaves. Without a frame nothing leaves.
    private static MxStep Dam(int node, int index, int sub, string data, string? frame) =>
        new(new NodeReplay.SendDestination(1, node, index, sub, data), frame is null ? [] : [On(0x1AA, frame)]);

    private static MxStep Sam(int index, int sub, string? frame) =>
        new(new NodeReplay.SendSource(2, index, sub), frame is null ? [] : [On(0x2AA, frame)]);

    private static MxStep Refused(NodeReplay.Input input) => new(input, new NodeReplay.Refused());

    // An MPDO received on the CAN-ID of an RPDO, and whether the device indicates it.
    private static MxStep Rx(uint id, string data, bool indicated = true, params NodeReplay.Observation[] sent) =>
        new(new NodeReplay.Receive((int)id, data), indicated ? sent.Append(new NodeReplay.Rpdo(id == 0x22A ? 1 : 2, data)).ToArray() : sent);

    private static MxStep Tick(int ms, params NodeReplay.Observation[] seen) => new(new NodeReplay.Advance(ms), seen);

    private static MxStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as MxStep[] ?? [(MxStep)part]).ToArray();

    private static NodeReplay.Observation Emcy(string data) => On(0x0AA, data);

    [Fact]
    public async Task A_DAM_MPDO_Carries_The_Consumer_The_Multiplexer_And_The_Data()
    {
        await Run("TX.DAM", "node-10", Seq(PowerOn, DamTx, Start, Dam(0x10, 0x2004, 0, "11223344", "9004200011223344").Act()));
        await Run("TX.DAM", "node-01", Seq(PowerOn, DamTx, Start, Dam(0x01, 0x6000, 2, "AABBCCDD", "81006002AABBCCDD").Act()));
        await Run("TX.DAM", "node-7F", Seq(PowerOn, DamTx, Start, Dam(0x7F, 0x1234, 0xFF, "01020304", "FF3412FF01020304").Act()));
        await Run("TX.DAM.ALL", "node-0", Seq(PowerOn, DamTx, Start, Dam(0, 0x2004, 0, "11223344", "8004200011223344").Act()));
    }

    [Fact]
    public async Task A_SAM_MPDO_Carries_The_Producer_Its_Object_And_Its_Value()
    {
        await Run("TX.SAM", "four-bytes", Seq(PowerOn, SamTx, Start, Sam(0x2004, 0, "2A04200011223344").Act()));
        await Run("TX.SAM", "array-member", Seq(PowerOn, SamTx, Start, Sam(0x2100, 4, "2A002104A4000000").Act()));
    }

    [Fact]
    public async Task Data_Shorter_Than_Four_Bytes_Is_Filled_Up()
    {
        await Run("TX.FILL", "dam-one-byte", Seq(PowerOn, DamTx, Start, Dam(0x10, 0x2000, 0, "55", "9000200055000000").Act()));
        await Run("TX.FILL", "dam-two-bytes", Seq(PowerOn, DamTx, Start, Dam(0x10, 0x2001, 0, "1122", "9001200011220000").Act()));
        await Run("TX.FILL", "dam-three-bytes", Seq(PowerOn, DamTx, Start, Dam(0x10, 0x2004, 0, "112233", "9004200011223300").Act()));
        await Run("TX.FILL", "sam-one-byte", Seq(PowerOn, SamTx, Start, Sam(0x2000, 0, "2A00200011000000").Act()));
        await Run("TX.FILL", "sam-two-bytes", Seq(PowerOn, SamTx, Start, Sam(0x2001, 0, "2A01200022220000").Act()));
    }

    [Fact]
    public Task An_MPDO_Is_Not_Sent_On_SYNC_Or_On_A_Remote_Frame() =>
        Run("TX.EVENT", "sync-and-rtr", Seq(PowerOn, DamTx, SamTx, Start, new MxStep(new NodeReplay.Receive(0x080, ""), new NodeReplay.Sync()).Act(),
            new MxStep(new NodeReplay.Poll(0x1AA)).Act(), new MxStep(new NodeReplay.Poll(0x2AA)).Act(), Tick(60_000).Act(),
            Sam(0x2000, 0, "2A00200011000000").Check()));

    [Fact]
    public async Task An_MPDO_Is_Created_Event_Driven_Only()
    {
        await Run("TX.CREATE", "dam", Seq(PowerOn, Write(0x1800, 1, 4, 0x8000_01AA).Act(), Write(0x1A00, 0, 1, 0).Act(), Write(0x1A00, 0, 1, 0xFF).Act(),
            Write(0x1800, 2, 1, 0xFF).Act(), Write(0x1800, 1, 4, 0x4000_01AA).Act(), Read(0x1A00, 0, 1, 0xFF).Check(), Start.Check(),
            Dam(0x10, 0x2000, 0, "55", "9000200055000000").Check()));
        await Run("TX.CREATE", "synchronous-type", Seq(PowerOn, Write(0x1800, 1, 4, 0x8000_01AA), Write(0x1A00, 0, 1, 0), Write(0x1A00, 0, 1, 0xFF),
            Write(0x1800, 2, 1, 0x01, 0x06040043).Act(), Write(0x1800, 2, 1, 0xF0, 0x06040043).Act(), Read(0x1800, 2, 1, 0xFE).Check()));
        await Run("TX.CREATE", "synchronous-type-first", Seq(PowerOn, Write(0x1800, 1, 4, 0x8000_01AA), Write(0x1800, 2, 1, 0x01), Write(0x1A00, 0, 1, 0),
            Write(0x1A00, 0, 1, 0xFE).Act(), Write(0x1800, 1, 4, 0x4000_01AA, 0x06040043).Act(), Write(0x1800, 2, 1, 0xFE).Check(),
            Write(0x1800, 1, 4, 0x4000_01AA).Check()));
        await Run("TX.CREATE", "event-timer", Seq(PowerOn, DamTx, Write(0x1800, 5, 2, 100, 0x06040043).Act(), Read(0x1800, 5, 2, 0).Check()));
        await Run("TX.CREATE", "event-timer-first", Seq(PowerOn, Write(0x1800, 1, 4, 0x8000_01AA), Write(0x1800, 5, 2, 100), Write(0x1A00, 0, 1, 0),
            Write(0x1A00, 0, 1, 0xFF).Act(), Write(0x1800, 1, 4, 0x4000_01AA, 0x06040043).Act(), Write(0x1800, 5, 2, 0).Check(),
            Write(0x1800, 1, 4, 0x4000_01AA).Check()));
    }

    [Fact]
    public async Task A_Device_Has_One_SAM_MPDO_Producer()
    {
        await Run("TX.SAM.ONE", "second-sam", Seq(PowerOn, SamTx, Write(0x1802, 1, 4, 0x8000_03AA), Write(0x1A02, 0, 1, 0), Write(0x1A02, 0, 1, 0xFE),
            Write(0x1802, 2, 1, 0xFE), Write(0x1802, 1, 4, 0x4000_03AA, 0x06040043).Act(), Read(0x1802, 1, 4, 0x8000_03AA).Check()));
        await Run("TX.SAM.ONE", "second-dam", Seq(PowerOn, DamTx, Write(0x1802, 1, 4, 0x8000_03AA), Write(0x1A02, 0, 1, 0), Write(0x1A02, 0, 1, 0xFF),
            Write(0x1802, 2, 1, 0xFF), Write(0x1802, 1, 4, 0x4000_03AA).Act()));
        await Run("TX.SAM.ONE", "sam-beside-dam", Seq(PowerOn, DamTx, SamTx, Start, Sam(0x2000, 0, "2A00200011000000").Act(),
            Dam(0x10, 0x2000, 0, "55", "9000200055000000").Act()));
    }

    // Without an inhibit time the MPDOs of one event leave at once, in the order of the list
    // (#774). With one they leave one by one.
    [Fact]
    public async Task The_Scanner_List_Names_The_Objects_Of_The_SAM_MPDO()
    {
        await Run("TX.SCANNER", "block-of-2-and-one", Seq(PowerOn, Read(0x1FA0, 0, 1, 2), Read(0x1FA0, 1, 4, 0x0221_0002), Read(0x1FA0, 2, 4, 0x0020_0400),
            SamTx, Start, new MxStep(new NodeReplay.Event(2), On(0x2AA, "2A002102A2000000"), On(0x2AA, "2A002103A3000000"), On(0x2AA, "2A04200011223344")).Act()));
        await Run("TX.SCANNER", "one-by-one", Seq(PowerOn, Write(0x1801, 1, 4, 0x8000_02AA), Write(0x1A01, 0, 1, 0), Write(0x1A01, 0, 1, 0xFE),
            Write(0x1801, 2, 1, 0xFF), Write(0x1801, 3, 2, 100), Write(0x1801, 1, 4, 0x4000_02AA), Start,
            new MxStep(new NodeReplay.Event(2), On(0x2AA, "2A002102A2000000")).Act(), Tick(9).Check(), Tick(1, On(0x2AA, "2A002103A3000000")).Check(),
            Tick(10, On(0x2AA, "2A04200011223344")).Check(), Tick(1000).Check()));
    }

    [Theory]
    [InlineData("pre-operational", false)]
    [InlineData("stopped", true)]
    public async Task No_MPDO_Is_Sent_Outside_Operational(string vector, bool stopped)
    {
        var state = stopped ? new[] { Stop } : [];
        await Run("TX.STATE", vector, Seq(PowerOn, DamTx, SamTx, state, Dam(0x10, 0x2000, 0, "55", null).Act(), Sam(0x2000, 0, null).Act(),
            new MxStep(new NodeReplay.Event(2)).Act()));
        await Run("P-TX.DROPPED", vector, Seq(PowerOn, DamTx, SamTx, state, Dam(0x10, 0x2000, 0, "55", null), Sam(0x2000, 0, null), Start.Act(),
            Tick(1000).Check(), Dam(0x10, 0x2001, 0, "1122", "9001200011220000").Check()));
    }

    [Theory]
    [InlineData("not-mappable", 0x2002, 0)]
    [InlineData("write-only", 0x2006, 0)]
    [InlineData("missing", 0x2222, 0)]
    [InlineData("missing-sub-index", 0x2100, 5)]
    public Task An_Object_That_Cannot_Be_Sent_Is_Refused(string vector, int index, int sub) =>
        Run("P-TX.SOURCE", vector, Seq(PowerOn, SamTx, Start, Refused(new NodeReplay.SendSource(2, index, sub)).Act(), Sam(0x2000, 0, "2A00200011000000").Check()));

    [Fact]
    public async Task A_Request_Out_Of_Range_Is_Refused()
    {
        var good = Dam(0x10, 0x2000, 0, "55", "9000200055000000").Check();
        await Run("P-TX.ARGS", "node-128", Seq(PowerOn, DamTx, SamTx, Start, Refused(new NodeReplay.SendDestination(1, 128, 0x2000, 0, "55")).Act(), good));
        await Run("P-TX.ARGS", "no-data", Seq(PowerOn, DamTx, SamTx, Start, Refused(new NodeReplay.SendDestination(1, 0x10, 0x2000, 0, "")).Act(), good));
        await Run("P-TX.ARGS", "five-bytes", Seq(PowerOn, DamTx, SamTx, Start, Refused(new NodeReplay.SendDestination(1, 0x10, 0x2000, 0, "1122334455")).Act(), good));
        await Run("P-TX.ARGS", "dam-through-the-sam-pdo", Seq(PowerOn, DamTx, SamTx, Start, Refused(new NodeReplay.SendDestination(2, 0x10, 0x2000, 0, "55")).Act(), good));
        await Run("P-TX.ARGS", "sam-through-the-dam-pdo", Seq(PowerOn, DamTx, SamTx, Start, Refused(new NodeReplay.SendSource(1, 0x2000, 0)).Act(), good));
        await Run("P-TX.ARGS", "no-mpdo", Seq(PowerOn, Start, Refused(new NodeReplay.SendDestination(1, 0x10, 0x2000, 0, "55")).Act(),
            Refused(new NodeReplay.SendSource(2, 0x2000, 0)).Act()));
    }

    [Fact]
    public Task A_Changed_Object_Of_The_Scanner_List_Is_Sent() =>
        Run("P-TX.CHANGE", "listed-and-not", Seq(PowerOn, SamTx, Start, new MxStep(new NodeReplay.Set(0x2100, 3, 0xB3), On(0x2AA, "2A002103B3000000")).Act(),
            new MxStep(new NodeReplay.Set(0x2100, 1, 0xB1)).Act(), new MxStep(new NodeReplay.Set(0x2000, 0, 0x12)).Act(),
            new MxStep(new NodeReplay.Set(0x2004, 0, 0x0403_0201), On(0x2AA, "2A04200001020304")).Act()));

    [Fact]
    public Task With_An_Inhibit_Time_The_MPDOs_Leave_One_By_One() =>
        Run("P-TX.INHIBIT", "four-requests", Seq(PowerOn, Write(0x1800, 1, 4, 0x8000_01AA), Write(0x1A00, 0, 1, 0), Write(0x1A00, 0, 1, 0xFF),
            Write(0x1800, 2, 1, 0xFF), Write(0x1800, 3, 2, 100), Write(0x1800, 1, 4, 0x4000_01AA), Start,
            Dam(0x10, 0x2000, 0, "01", "9000200001000000").Act(), Dam(0x10, 0x2001, 0, "02", null).Act(), Dam(0x11, 0x2001, 0, "04", null).Act(),
            Dam(0x10, 0x2001, 0, "03", null).Act(), Tick(9).Check(), Tick(1, On(0x1AA, "9001200003000000")).Check(), Tick(9).Check(),
            Tick(1, On(0x1AA, "9101200004000000")).Check(), Tick(1000).Check()));

    [Fact]
    public async Task A_DAM_MPDO_For_This_Device_Or_For_All_Is_Written()
    {
        await Run("RX.DAM", "own-node-id", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA00200077000000").Act(), Read(0x2000, 0, 1, 0x77).Check()));
        await Run("RX.DAM", "array-member", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA00220512000000").Act(), Read(0x2200, 5, 1, 0x12).Check(),
            Read(0x2200, 4, 1, 0).Check()));
        await Run("RX.DAM.ALL", "node-0", Seq(PowerOn, DamRx, Start, Rx(0x22A, "8001200034120000").Act(), Read(0x2001, 0, 2, 0x1234).Check()));
        await Run("RX.DAM.OTHER", "node-10", Seq(PowerOn, DamRx, Start, Rx(0x22A, "9000200099000000", indicated: false).Act(), Read(0x2000, 0, 1, 0x11).Check()));
        await Run("RX.DAM.OTHER", "node-2B", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AB00200099000000", indicated: false).Act(), Read(0x2000, 0, 1, 0x11).Check()));
    }

    [Fact]
    public Task A_DAM_MPDO_For_An_Object_That_Does_Not_Exist_Is_Answered_With_An_Emergency() =>
        Run("RX.DAM.MISSING", "no-such-object", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA22220001000000", false, Emcy("3082110000000000")).Act(),
            Read(0x1001, 0, 1, 0x11).Check()));

    [Fact]
    public async Task A_SAM_MPDO_Is_Written_Where_The_Dispatching_List_Says()
    {
        await Run("RX.SAM", "first-of-the-block", Seq(PowerOn, SamRx, Start, Rx(0x190, "10002101C1000000").Act(), Read(0x2200, 2, 1, 0xC1).Check(),
            Read(0x2200, 1, 1, 0).Check()));
        await Run("RX.SAM", "last-of-the-block", Seq(PowerOn, SamRx, Start, Rx(0x190, "10002103C3000000").Act(), Read(0x2200, 4, 1, 0xC3).Check(),
            Read(0x2200, 3, 1, 0).Check()));
        await Run("RX.SAM", "block-size-0", Seq(PowerOn, SamRx, Start, Rx(0x190, "10012000AABB0000").Act(), Read(0x2001, 0, 2, 0xBBAA).Check()));
        await Run("RX.SAM.UNLISTED", "after-the-block", Seq(PowerOn, SamRx, Start, Rx(0x190, "10002104C4000000", indicated: false).Act(),
            Read(0x2200, 5, 1, 0).Check()));
        await Run("RX.SAM.UNLISTED", "another-sender", Seq(PowerOn, SamRx, Start, Rx(0x190, "11002101C1000000", indicated: false).Act(),
            Read(0x2200, 2, 1, 0).Check()));
        await Run("RX.SAM.UNLISTED", "another-object", Seq(PowerOn, SamRx, Start, Rx(0x190, "10002201C1000000", indicated: false).Act(),
            Read(0x2200, 2, 1, 0).Check(), Read(0x1001, 0, 1, 0).Check()));
    }

    [Fact]
    public async Task As_Many_Bytes_As_The_Object_Has_Are_Taken()
    {
        await Run("RX.SIZE", "one-of-four", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA002000FFEEDDCC").Act(), Read(0x2000, 0, 1, 0xFF).Check()));
        await Run("RX.SIZE", "two-of-four", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA012000FFEEDDCC").Act(), Read(0x2001, 0, 2, 0xEEFF).Check()));
        await Run("RX.SIZE", "four", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA042000FFEEDDCC").Act(), Read(0x2004, 0, 4, 0xCCDD_EEFF).Check()));
    }

    [Fact]
    public async Task No_MPDO_Is_Taken_Outside_Operational()
    {
        await Run("RX.STATE", "pre-operational", Seq(PowerOn, DamRx, SamRx, Rx(0x22A, "AA00200077000000", indicated: false).Act(),
            Rx(0x190, "10002101C1000000", indicated: false).Act(), Read(0x2000, 0, 1, 0x11).Check(), Read(0x2200, 2, 1, 0).Check()));
        await Run("RX.STATE", "stopped", Seq(PowerOn, DamRx, SamRx, Stop, Rx(0x22A, "AA00200077000000", indicated: false).Act(),
            Rx(0x22A, "AA22220001000000", indicated: false).Act(), PreOperational.Check(), Read(0x2000, 0, 1, 0x11).Check()));
    }

    [Fact]
    public Task Fewer_Than_Eight_Bytes_Are_No_MPDO() =>
        Run("P-RX.LENGTH", "seven-bytes", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA002000770000", false, Emcy("1082110000000000")).Act(),
            Rx(0x22A, "AA0020007700", indicated: false).Act(), Read(0x2000, 0, 1, 0x11).Check(),
            Rx(0x22A, "AA00200078000000", true, Emcy("0000000000000000")).Check(), Read(0x2000, 0, 1, 0x78).Check()));

    [Fact]
    public async Task An_MPDO_Of_The_Other_Address_Type_Is_Left_Alone()
    {
        await Run("P-RX.MODE", "sam-on-the-dam-rpdo", Seq(PowerOn, DamRx, Start, Rx(0x22A, "2A00200077000000", indicated: false).Act(),
            Rx(0x22A, "1000200077000000", indicated: false).Act(), Read(0x2000, 0, 1, 0x11).Check(), Read(0x1001, 0, 1, 0).Check()));
        await Run("P-RX.MODE", "dam-on-the-sam-rpdo", Seq(PowerOn, SamRx, Start, Rx(0x190, "AA00200077000000", indicated: false).Act(),
            Rx(0x190, "9000210177000000", indicated: false).Act(), Read(0x2000, 0, 1, 0x11).Check(), Read(0x1001, 0, 1, 0).Check()));
        await Run("P-RX.MODE", "sam-with-node-id-0", Seq(PowerOn, SamRx, Start, Rx(0x190, "00002101C1000000", indicated: false).Act(),
            Read(0x2200, 2, 1, 0).Check()));
    }

    [Fact]
    public async Task A_Target_That_Cannot_Be_Written_Is_Answered_Like_One_That_Does_Not_Exist()
    {
        await Run("P-RX.TARGET", "read-only", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA03200001000000", false, Emcy("3082110000000000")).Act(),
            Read(0x2003, 0, 1, 0x44).Check()));
        await Run("P-RX.TARGET", "not-mappable", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA02200001000000", false, Emcy("3082110000000000")).Act(),
            Read(0x2002, 0, 1, 0x33).Check()));
        await Run("P-RX.TARGET", "write-only", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA06200012000000").Act()));
        await Run("P-RX.TARGET", "communication-object", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA17100064000000", false, Emcy("3082110000000000")).Act(),
            Read(0x1017, 0, 2, 0).Check()));
    }

    [Fact]
    public Task The_Emergency_For_A_Target_Is_Sent_Once_And_Ended_By_A_Good_MPDO() =>
        Run("P-RX.ONCE", "three-then-good", Seq(PowerOn, DamRx, Start, Rx(0x22A, "AA22220001000000", false, Emcy("3082110000000000")),
            Rx(0x22A, "AA22220001000000", indicated: false).Act(), Rx(0x22A, "AA03200001000000", indicated: false).Act(), Read(0x1001, 0, 1, 0x11).Act(),
            Rx(0x22A, "AA00200078000000", true, Emcy("0000000000000000")).Check(), Read(0x1001, 0, 1, 0).Check(),
            Rx(0x22A, "AA22220001000000", false, Emcy("3082110000000000")).Check()));
}
