using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using SdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Observation>;
using Verdict = CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Outcome;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-004. Block transfer vectors for the cia301.sdo.client register. The node is the client of
// node 11h: its requests leave on 611h and the script answers on 591h. Every frame is written out
// from the bit layouts of CiA 301 v4.2.0 §7.2.4.3.9 to 7.2.4.3.15 for object 2001h:02h, and every
// checksum was computed apart from the library with the parameters of §7.2.4.3.16. The client
// announces a block size of three for uploads.
public class Cia301SdoClientBlockReplayTests
{
    private const string Fourteen = "0102030405060708090A0B0C0D0E";
    private const string Fifteen = Fourteen + "0F";
    private const string TwentyTwo = Fifteen + "10111213141516";

    // The fifteen bytes as segments 1 to 3. The last carries one byte and c = 1.
    private const string One = "0101020304050607";
    private const string Two = "0208090A0B0C0D0E";
    private const string Three = "830F000000000000";

    // The same data under the numbers a later block gives it.
    private const string TwoAsFirst = "0108090A0B0C0D0E";
    private const string ThreeAsFirst = "810F000000000000";
    private const string ThreeAsSecond = "820F000000000000";

    // n = 6 with the checksum 513Dh of the fifteen bytes, as request of a download and as response of an upload.
    private const string End = "D93D510000000000";
    private const string Closed = "A100000000000000";
    private const string Start = "A300000000000000";
    private const string Timeout = "8001200200000405";
    private const string General = "8001200200000008";

    private static Task Run(string rule, string vector, params SdoStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SdoClient, rule, vector, () => new SdoReplay(), steps);

    // A client that announces no CRC support.
    private static Task RunPlain(string rule, string vector, params SdoStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SdoClient, rule, vector, () => new SdoReplay(crc: false), steps);

    private static SdoReplay.Observation[] Requests(string[] frames) =>
        frames.Select(frame => (SdoReplay.Observation)new SdoReplay.Wire(0x611, frame)).ToArray();

    private static SdoStep Write(string data, params string[] requests) =>
        new(new SdoReplay.Download(0x2001, 2, data, Block: true), Requests(requests));

    private static SdoStep Read(params string[] requests) => new(new SdoReplay.Upload(0x2001, 2, Block: true), Requests(requests));

    private static SdoStep Answer(string response, params string[] requests) => new(new SdoReplay.Receive(0x591, response), Requests(requests));

    private static SdoStep Wait(int ms, params string[] requests) => new(new SdoReplay.Advance(ms * 10_000L), Requests(requests));

    private static SdoStep Is(string state, string? data = null, uint? code = null) =>
        new SdoStep(new SdoReplay.Result(), new Verdict(state, data, code)).Check();

    // Fifteen bytes down: the sized initiate with cc = 1, then the server's block size with sc = 1.
    private static SdoStep Send => Write(Fifteen, "C60120020F000000");
    private static SdoStep Granted(byte blockSize, params string[] segments) => Answer($"A4012002{blockSize:X2}000000", segments);
    private static SdoStep Acked(byte ackseq, byte blockSize, params string[] requests) =>
        Answer($"A2{ackseq:X2}{blockSize:X2}0000000000", requests);
    private static SdoStep AllThree => Granted(3, One, Two, Three);

    // Fifteen bytes up: the initiate with cc = 1, block size three and pst = 0, then the sized response with sc = 1.
    private static SdoStep Fetch => Read("A401200203000000");
    private static SdoStep Offered => Answer("C60120020F000000", Start);
    private static SdoStep Last => Answer(Three, "A203030000000000");
    private static SdoStep Finish => Answer(End, Closed);
    private static SdoStep[] Received => [Fetch, Offered, Answer(One), Answer(Two), Last];

    private static SdoStep[] Then(SdoStep[] before, params SdoStep[] after) => before.Concat(after).ToArray();

    [Fact]
    public async Task Block_Download_Initiate_Carries_Size_And_Crc_Support()
    {
        await Run("BD-INIT", "sized-15-crc", Send.Act());
        await RunPlain("BD-INIT", "sized-15-no-crc", Write(Fifteen, "C20120020F000000").Act());
    }

    [Fact]
    public async Task Block_Download_Sends_Its_Segments_In_One_Go_And_Marks_The_Last()
    {
        await Run("BD-SEG", "three-of-127", Send, Granted(0x7F, One, Two, Three).Act());
        // Fourteen bytes fill the second segment. It is still the last one.
        await Run("BD-SEG", "full-last-segment", Write(Fourteen, "C60120020E000000"), Granted(0x7F, One, "8208090A0B0C0D0E").Act());
    }

    [Fact]
    public async Task Block_Download_Keeps_To_The_Block_Size_Of_The_Server()
    {
        await Run("BD-BLKSIZE", "initiate-2", Send, Granted(2, One, Two).Act(), Acked(2, 2, ThreeAsFirst).Act());
        await Run("BD-BLKSIZE", "ack-1-then-2", Send, Granted(1, One), Acked(1, 2, TwoAsFirst, ThreeAsSecond).Act());
        await Run("BD-BLKSIZE", "ack-3-then-1", Send, Granted(1, One), Acked(1, 1, TwoAsFirst).Act(), Acked(1, 1, ThreeAsFirst).Act());
    }

    [Fact]
    public async Task Block_Download_Retransmits_What_The_Server_Did_Not_Acknowledge()
    {
        await Run("BD-RETRANSMIT", "after-1", Send, AllThree, Acked(1, 3, TwoAsFirst, ThreeAsSecond).Act());
        await Run("BD-RETRANSMIT", "after-2", Send, AllThree, Acked(2, 3, ThreeAsFirst).Act());
        await Run("BD-RETRANSMIT", "none", Send, AllThree, Acked(0, 3, One, Two, Three).Act());
        // The retransmission uses the block size of the acknowledgement that asked for it.
        await Run("BD-RETRANSMIT", "none-then-2", Send, AllThree, Acked(0, 2, One, Two).Act(), Acked(2, 2, ThreeAsFirst).Check());
    }

    [Fact]
    public async Task Block_Download_Ends_With_Unused_Bytes_And_Checksum()
    {
        await Run("BD-END", "n-6", Send, AllThree, Acked(3, 3, End).Act());
        await Run("BD-END", "n-0", Write(Fourteen, "C60120020E000000"), Granted(3, One, "8208090A0B0C0D0E"), Acked(2, 3, "C1929B0000000000").Act());
        await Run("BD-DONE", "outstanding", Send, AllThree, Acked(3, 3, End), Is(Verdict.Pending).Act());
        await Run("BD-DONE", "block-15", Send, AllThree, Acked(3, 3, End), Answer(Closed).Act(), Is(Verdict.Done));
    }

    [Fact]
    public async Task Block_Download_Sends_No_Checksum_Unless_Both_Sides_Support_It()
    {
        await Run("BD-NOCRC", "server", Send, Answer("A001200203000000", One, Two, Three), Acked(3, 3, "D900000000000000").Act());
        await RunPlain("BD-NOCRC", "client", Write(Fifteen, "C20120020F000000"), AllThree, Acked(3, 3, "D900000000000000").Act());
    }

    [Fact]
    public async Task Block_Upload_Initiate_Carries_Block_Size_Crc_Support_And_Threshold()
    {
        await Run("BU-INIT", "crc", Fetch.Act());
        await RunPlain("BU-INIT", "no-crc", Read("A001200203000000").Act());
        await Run("BU-START", "sized", Fetch, Offered.Act());
        await Run("BU-START", "unsized", Fetch, Answer("C401200200000000", Start).Act());
    }

    [Fact]
    public async Task Block_Upload_Acknowledges_A_Block_Once_It_Is_Complete()
    {
        await Run("BU-ACK", "last-of-three", Fetch, Offered, Answer(One).Act(), Answer(Two).Act(), Last.Act());
        // Twenty-two bytes: a full block without c, then one segment with it.
        await Run("BU-ACK", "full-block", Read("A401200203000000"), Answer("C601200216000000", Start),
            Answer(One).Act(), Answer(Two).Act(), Answer("030F101112131415", "A203030000000000").Act(),
            Answer("8116000000000000", "A201030000000000").Act(),
            Answer("D9168A0000000000", Closed).Check(), Is(Verdict.Done, TwentyTwo));
    }

    [Fact]
    public async Task Block_Upload_Names_The_Last_Segment_In_Sequence_And_Drops_The_Rest()
    {
        await Run("BU-GAP", "second-missing", Fetch, Offered, Answer(One), Answer(Three, "A201030000000000").Act(),
            Answer(TwoAsFirst).Check(), Answer(ThreeAsSecond, "A202030000000000").Check(), Finish.Check(), Is(Verdict.Done, Fifteen));
        await Run("BU-GAP", "first-missing", Fetch, Offered, Answer(Two), Answer(Three, "A200030000000000").Act(),
            Answer(One).Check(), Answer(Two).Check(), Last.Check(), Finish.Check(), Is(Verdict.Done, Fifteen));
    }

    [Fact]
    public async Task Block_Upload_Ends_With_The_Data_Less_The_Unused_Bytes()
    {
        await Run("BU-END", "n-6", Then(Received, Finish.Act(), Is(Verdict.Done, Fifteen)));
        await Run("BU-END", "n-0", Fetch, Answer("C60120020E000000", Start), Answer(One), Answer("8208090A0B0C0D0E", "A202030000000000"),
            Answer("C1929B0000000000", Closed).Act(), Is(Verdict.Done, Fourteen));
        await Run("BU-UNSIZED", "fifteen", Fetch, Answer("C401200200000000", Start).Act(), Answer(One).Check(), Answer(Two).Check(),
            Last.Check(), Finish.Check(), Is(Verdict.Done, Fifteen));
    }

    [Fact]
    public async Task Block_Upload_Compares_The_Checksum_Only_If_Both_Sides_Support_It()
    {
        SdoStep[] differs = Then(Received, Answer("D93D520000000000", "8001200204000405").Act(), Is(Verdict.AbortedHere, null, 0x05040004));
        await Run("BU-CRC", "differs", differs);
        await Run("ABORT.FORMAT", "block-crc", differs);
        await Run("BU-NOCRC", "server", Fetch, Answer("C20120020F000000", Start), Answer(One), Answer(Two), Last,
            Answer("D900000000000000", Closed).Act(), Is(Verdict.Done, Fifteen));
        await RunPlain("BU-NOCRC", "client", Read("A001200203000000"), Offered, Answer(One), Answer(Two), Last,
            Answer("D900000000000000", Closed).Act(), Is(Verdict.Done, Fifteen));
    }

    [Fact]
    public async Task Server_Abort_Ends_A_Block_Transfer_In_Every_Phase()
    {
        const string abort = "8001200200000206";
        await Run("ABORT.RX", "block-download-initiate", Send, Answer(abort).Act(), Is(Verdict.AbortedThere, null, 0x06020000));
        await Run("ABORT.RX", "block-download-ack", Send, AllThree, Answer(abort).Act(), Is(Verdict.AbortedThere, null, 0x06020000));
        await Run("ABORT.RX", "block-download-end", Send, AllThree, Acked(3, 3, End), Answer(abort).Act(), Is(Verdict.AbortedThere, null, 0x06020000));
        await Run("ABORT.RX", "block-upload-initiate", Fetch, Answer(abort).Act(), Is(Verdict.AbortedThere, null, 0x06020000));
        await Run("ABORT.RX", "block-upload-segments", Fetch, Offered, Answer(One), Answer(abort).Act(), Is(Verdict.AbortedThere, null, 0x06020000));
        await Run("ABORT.RX", "block-upload-end", Then(Received, Answer(abort).Act(), Is(Verdict.AbortedThere, null, 0x06020000)));
    }

    [Fact]
    public async Task Threshold_Zero_Keeps_The_Upload_In_Block_Mode()
    {
        // An expedited upload response is what pst > 0 would allow. With pst = 0 it does not belong.
        await Run("P-PST", "upload-response", Fetch.Act(), Answer("4301200278563412").Act(), Is(Verdict.Pending), Offered.Check());
    }

    [Theory]
    [InlineData("initiate-0", "00")]
    [InlineData("initiate-128", "80")]
    public Task Block_Size_Outside_1_To_127_Aborts_At_The_Initiate(string vector, string size) =>
        Run("P-BLKSIZE", vector, Send, Answer($"A4012002{size}000000", "8001200202000405").Act(), Is(Verdict.AbortedHere, null, 0x05040002));

    [Theory]
    [InlineData("ack-0", 0)]
    [InlineData("ack-128", 128)]
    public Task Block_Size_Outside_1_To_127_Aborts_At_An_Acknowledgement(string vector, byte size) =>
        Run("P-BLKSIZE", vector, Send, AllThree, Acked(3, size, "8001200202000405").Act(), Is(Verdict.AbortedHere, null, 0x05040002));

    [Fact]
    public async Task Acknowledgements_The_Client_Cannot_Follow_Abort_The_Download()
    {
        await Run("P-ACKSEQ", "beyond-the-block", Send, AllThree, Acked(4, 3, General).Act(), Is(Verdict.AbortedHere, null, 0x08000000));
        await Run("P-ACKSEQ", "fourth-retransmission", Send, AllThree, Acked(0, 3, One, Two, Three), Acked(0, 3, One, Two, Three),
            Acked(0, 3, One, Two, Three).Act(), Acked(0, 3, General).Act(), Is(Verdict.AbortedHere, null, 0x08000000));
    }

    [Theory]
    [InlineData("zero", "0001020304050607")]
    [InlineData("four", "0401020304050607")]
    public Task Sequence_Number_Outside_The_Block_Aborts_The_Upload(string vector, string segment) =>
        Run("P-SEQNO", vector, Fetch, Offered, Answer(segment, "8001200203000405").Act(), Is(Verdict.AbortedHere, null, 0x05040003));

    [Theory]
    [InlineData("fewer-than-16", "10", "8001200213000706", 0x06070013u)]
    [InlineData("more-than-14", "0E", "8001200212000706", 0x06070012u)]
    public Task Announced_Size_Is_Compared_With_What_Arrived(string vector, string size, string abort, uint code) =>
        Run("P-SIZE", vector, Fetch, Answer($"C6012002{size}000000", Start), Answer(One), Answer(Two), Last,
            Answer(End, abort).Act(), Is(Verdict.AbortedHere, null, code));

    [Fact]
    public async Task Responses_That_Do_Not_Belong_Leave_A_Block_Transfer_Open()
    {
        // The end response while the acknowledgement of the block is outstanding.
        await Run("P-CS", "block-end-before-ack", Send, AllThree, Answer(Closed).Act(), Is(Verdict.Pending), Acked(3, 3, End).Check());
        // The initiate response for sub-index 3, then for sub-index 2.
        await Run("P-MUX", "block-other-subindex", Send, Answer("A401200303000000").Act(), Is(Verdict.Pending), AllThree.Check());
    }

    [Fact]
    public async Task Missing_Response_Ends_A_Block_Transfer_At_The_Timeout()
    {
        SdoStep[] expiry = [Wait(99).Act(), Is(Verdict.Pending).Check(), Wait(1, Timeout).Check(), Is(Verdict.AbortedHere, null, 0x05040000)];
        await Run("P-IDLE.CLIENT", "block-download-initiate", Then([Send], expiry));
        await Run("P-IDLE.CLIENT", "block-download-ack", Then([Send, AllThree], expiry));
        await Run("P-IDLE.CLIENT", "block-upload-segments", Then([Fetch, Offered, Answer(One)], expiry));
    }
}
