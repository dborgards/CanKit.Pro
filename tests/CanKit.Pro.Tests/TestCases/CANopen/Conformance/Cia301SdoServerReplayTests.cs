using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using SdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-002, FR-CO-003. Vectors for the cia301.sdo.server register. Every frame is written out
// from the bit layouts of CiA 301 v4.2.0 §7.2.4.3 and Table 22. None comes from a CanKit.Pro codec
// or from recorded output. The server is node 2Ah: requests on 62Ah, responses on 5AAh.
public class Cia301SdoServerReplayTests
{
    private static SdoReplay Server()
    {
        var replay = new SdoReplay();
        var od = replay.Node.ObjectDictionary;
        od.AddDomain(0x2235, 3, SdoReplay.Bytes("ABCD"));
        od.AddU32(0x2240, 0, 0x12345678);
        od.AddU8(0x2241, 0, 0x5A);
        od.AddU16(0x2242, 0, 0xBEEF);
        od.AddDomain(0x2243, 0, SdoReplay.Bytes("0102030405060708"));
        od.AddU32(0x2244, 0, 1, OdAccess.ReadOnly);
        od.AddU32(0x2245, 0, 1, OdAccess.WriteOnly);
        od.AddDomain(0x2247, 0, SdoReplay.Bytes(Fifteen));
        od.AddDomain(0x2248, 0, SdoReplay.Bytes("ABCD"));
        od.AddDomain(0x2249, 0, SdoReplay.Bytes("313233343536373839"));
        return replay;
    }

    private static SdoStep Rx(string request, params string[] replies) => new(new SdoReplay.Receive(0x62A, request),
        replies.Select(reply => (SdoReplay.Observation)new SdoReplay.Wire(0x5AA, reply)).ToArray());

    private static SdoStep Value(ushort index, byte subindex, string hex) =>
        new SdoStep(new SdoReplay.ReadDomain(index, subindex), new SdoReplay.Domain(hex)).Check();

    private static Task Run(string rule, string vector, params SdoStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SdoServer, rule, vector, Server, steps);

    // Eight bytes to the DOMAIN 2235h:03h: sized initiate, seven bytes with toggle 0, one byte with
    // toggle 1, n = 6 and c = 1.
    private static SdoStep Initiate => Rx("2135220308000000", "6035220300000000");
    private static SdoStep First => Rx("0001020304050607", "2000000000000000");
    private static SdoStep Last => Rx("1D08000000000000", "3000000000000000");
    private static SdoStep Written => Value(0x2235, 3, "0102030405060708");
    private static SdoStep Unchanged => Value(0x2235, 3, "ABCD");

    // 0504 0001h naming no object: what a frame that belongs to no open transfer is answered with.
    private const string Stray = "8000000001000405";

    // The eight-byte DOMAIN 2243h:00h, read in two segments.
    private static SdoStep Open => Rx("4043220000000000", "4143220008000000");
    private static SdoStep Seven => Rx("6000000000000000", "0001020304050607");
    private static SdoStep Rest => Rx("7000000000000000", "1D08000000000000");

    [Theory]
    [InlineData("2F412200A5000000", "6041220000000000", 0x2241, 0, "A5")]
    [InlineData("2B42220034120000", "6042220000000000", 0x2242, 0, "3412")]
    [InlineData("2735220311223300", "6035220300000000", 0x2235, 3, "112233")]
    [InlineData("2340220078563412", "6040220000000000", 0x2240, 0, "78563412")]
    public Task Expedited_Download_Stores_Four_Minus_N_Bytes(string request, string reply, ushort index, byte subindex, string value) =>
        Run("DL-EXP", $"bytes-{value.Length / 2}", Rx(request, reply).Act(), Value(index, subindex, value));

    [Fact]
    public Task Expedited_Download_Without_Size_Takes_The_Length_Of_The_Object() =>
        Run("DL-EXP.UNSIZED", "u32", Rx("2240220078563412", "6040220000000000").Act(), Value(0x2240, 0, "78563412"));

    [Fact]
    public async Task Segmented_Download_Acknowledges_Each_Toggle_And_Stores_The_Sized_Value()
    {
        await Run("DL-INIT", "sized-8", Initiate.Act());
        await Run("DL-INIT.SIZE", "sized-8", Initiate.Act(), First.Check(), Last.Check(), Written);
        await Run("DL-SEG", "sized-8", Initiate, First.Act(), Last.Act(), Written);
        await Run("DL-SEG.N", "one-of-seven", Initiate, First, Last.Act(), Written);
        await Run("DL-END", "sized-8", Initiate, First, Last.Act(), Written);
        await Run("P-COMMIT", "sized-8", Initiate, First.Act(), Unchanged, Last.Check(), Written);
    }

    [Fact]
    public async Task Repeated_Download_Toggle_Contributes_Nothing_And_Is_Aborted()
    {
        // Toggle 0 again, with the final flag and one byte.
        SdoStep[] steps = [Initiate, First, Rx("0D08000000000000", "8035220300000305").Act(), Unchanged];
        await Run("DL-TOGGLE", "repeat-final", steps);
        await Run("P-TOGGLE.ABORT", "download", steps);
    }

    [Fact]
    public Task New_Initiate_Ends_The_Open_Download_And_Starts_At_Toggle_Zero() =>
        Run("DL-RESTART", "after-one-segment", Initiate, First, Rx("2135220302000000", "6035220300000000").Act(),
            Rx("0BEEFF0000000000", "2000000000000000").Check(), Value(0x2235, 3, "EEFF"));

    // The final segment after the abort belongs to no download: it is not acknowledged and stores
    // nothing. Its refusal with 0504 0001h naming no object is the library's answer to a stray frame.
    [Fact]
    public Task Client_Abort_Ends_The_Download_Without_An_Answer() =>
        Run("DL-ABORT.RX", "after-one-segment", Initiate, First, Rx("8035220300000008").Act(),
            Rx("1D08000000000000", Stray).Check(), Unchanged, Rx("2135220302000000", "6035220300000000").Check());

    [Theory]
    [InlineData("missing-object", "23FF2F0001000000", "80FF2F0000000206")]
    [InlineData("missing-subindex", "2340220501000000", "8040220511000906")]
    [InlineData("read-only", "2344220001000000", "8044220002000106")]
    public async Task Download_That_Cannot_Be_Served_Is_Aborted_With_A_Listed_Code(string vector, string request, string abort)
    {
        await Run("DL-FAIL", vector, Rx(request, abort).Act());
        await Run("ABORT.FORMAT", $"download-{vector}", Rx(request, abort).Act());
        await Run("ABORT.CODES", $"download-{vector}", Rx(request, abort).Act());
    }

    [Theory]
    [InlineData("4041220000000000", "4F4122005A000000")]
    [InlineData("4042220000000000", "4B422200EFBE0000")]
    [InlineData("4040220000000000", "4340220078563412")]
    public Task Expedited_Upload_Returns_The_Data_With_Its_Length(string request, string reply) =>
        Run("UL-EXP", $"reply-{reply.Substring(0, 2)}", Rx(request, reply).Act());

    [Fact]
    public async Task Segmented_Upload_Returns_The_Size_And_Every_Byte_Once()
    {
        await Run("UL-INIT", "sized-8", Open.Act());
        await Run("UL-SEG", "sized-8", Open, Seven.Act(), Rest.Act());
        await Run("UL-END", "sized-8", Open, Seven, Rest.Act());
    }

    [Fact]
    public Task New_Initiate_Ends_The_Open_Upload_And_Starts_At_Toggle_Zero() =>
        Run("UL-RESTART", "after-one-segment", Open, Seven, Open.Act(), Seven.Check(), Rest.Check());

    [Fact]
    public Task Client_Abort_Ends_The_Upload_Without_An_Answer() =>
        Run("UL-ABORT.RX", "after-one-segment", Open, Seven, Rx("8043220000000008").Act(),
            Rx("7000000000000000", Stray).Check(), Open.Check(), Seven.Check());

    [Theory]
    [InlineData("missing-object", "40FF2F0000000000", "80FF2F0000000206")]
    [InlineData("missing-subindex", "4040220500000000", "8040220511000906")]
    [InlineData("write-only", "4045220000000000", "8045220001000106")]
    public async Task Upload_That_Cannot_Be_Served_Is_Aborted_With_A_Listed_Code(string vector, string request, string abort)
    {
        await Run("UL-FAIL", vector, Rx(request, abort).Act());
        await Run("ABORT.FORMAT", $"upload-{vector}", Rx(request, abort).Act());
        await Run("ABORT.CODES", $"upload-{vector}", Rx(request, abort).Act());
    }

    [Fact]
    public Task Repeated_Upload_Toggle_Is_Aborted() =>
        Run("P-TOGGLE.ABORT", "upload", Open, Seven, Rx("6000000000000000", "8043220000000305").Act());

    // Block transfer, §7.2.4.3.8 to 7.2.4.3.16. Fifteen bytes are two full segments and one byte,
    // so the last segment and the end frame carry n = 6. The fixture's server announces CRC
    // support and a block size of three. 513Dh is the CRC of the fifteen bytes, computed
    // outside CanKit.Pro from the polynomial of §7.2.4.3.16.
    private const string Fifteen = "0102030405060708090A0B0C0D0E0F";
    private const string One = "0101020304050607";
    private const string Two = "0208090A0B0C0D0E";
    private const string Three = "830F000000000000";
    private const string Crc = "D93D510000000000";

    // Download to 2248h:00h: client and server with CRC, size indicated.
    private static SdoStep Offer => Rx("C64822000F000000", "A448220003000000");
    private static SdoStep[] Block => [Rx(One), Rx(Two), Rx(Three, "A203030000000000")];
    private static SdoStep Stored => Value(0x2248, 0, Fifteen);
    private static SdoStep Kept => Value(0x2248, 0, "ABCD");

    // Upload of 2247h:00h: client block size three, CRC, no protocol switch.
    private static SdoStep Ask => Rx("A447220003000000", "C64722000F000000");
    private static SdoStep Begin => Rx("A300000000000000", One, Two, Three);

    [Fact]
    public async Task Block_Download_Acknowledges_The_Block_And_Stores_The_Value_On_End()
    {
        await Run("BD-INIT", "crc-sized-15", Offer.Act());
        await Run("BD-ACK", "full-block", [Offer, .. Block.Select(step => step.Act())]);
        await Run("BD-LAST", "c-in-third", [Offer, Rx(One), Rx(Two), Rx(Three, "A203030000000000").Act(),
            Rx(Crc, "A100000000000000").Check(), Stored]);
        await Run("BD-END", "n-6", [Offer, .. Block, Rx(Crc, "A100000000000000").Act(), Stored]);
        await Run("P-COMMIT", "block-15", [Offer, .. Block.Select(step => step.Act()), Kept,
            Rx(Crc, "A100000000000000").Check(), Stored]);
    }

    [Theory]
    [InlineData("first-lost", "A200030000000000", "0101020304050607|0208090A0B0C0D0E|830F000000000000")]
    [InlineData("second-lost", "A201030000000000", "0108090A0B0C0D0E|820F000000000000")]
    public Task Block_Download_Acknowledges_Up_To_The_Gap_And_Takes_The_Rest_Again(string vector, string ack, string again)
    {
        // The block arrives without segment 1, or without segment 2. The retry numbers from 1.
        string[] retry = again.Split('|');
        SdoStep[] lossy = vector == "first-lost" ? [Rx(Two), Rx(Three, ack).Act()] : [Rx(One), Rx(Three, ack).Act()];
        string full = $"A2{retry.Length:X2}030000000000";
        return Run("BD-GAP", vector, [Offer, .. lossy,
            .. retry.Select((segment, i) => (i == retry.Length - 1 ? Rx(segment, full) : Rx(segment)).Check()),
            Rx(Crc, "A100000000000000").Check(), Stored]);
    }

    [Fact]
    public async Task Block_Download_Compares_The_Checksum_Only_When_Both_Sides_Announced_It()
    {
        await Run("BD-CRC", "wrong", [Offer, .. Block, Rx("D900000000000000", "8048220004000405").Act(), Kept]);
        // cc = 0: the client announces no CRC and sends zero.
        await Run("BD-NOCRC", "client-without", [Rx("C24822000F000000", "A448220003000000"), .. Block,
            Rx("D900000000000000", "A100000000000000").Act(), Stored]);
    }

    // 80h is no segment: sequence number zero does not exist. The frame after it finds no transfer.
    [Fact]
    public Task Client_Abort_Ends_The_Block_Download_Without_An_Answer() =>
        Run("BD-ABORT.RX", "after-one-segment", Offer, Rx(One), Rx("8048220000000008").Act(), Rx(Two, Stray).Check(), Kept);

    [Theory]
    [InlineData("missing-object", "C6FF2F000F000000", "80FF2F0000000206")]
    [InlineData("read-only", "C644220004000000", "8044220002000106")]
    public Task Block_Download_That_Cannot_Be_Served_Is_Aborted(string vector, string request, string abort) =>
        Run("BD-FAIL", vector, Rx(request, abort).Act());

    [Fact]
    public async Task Block_Upload_Sends_Numbered_Segments_And_Ends_With_Unused_Bytes_And_Checksum()
    {
        await Run("BU-INIT", "crc-sized-15", Ask.Act());
        await Run("BU-SEQ", "block-of-three", Ask, Begin.Act());
        await Run("BU-END", "n-6", Ask, Begin, Rx("A203030000000000", Crc).Act());
        await Run("BU-CLOSE", "end-confirmed", Ask, Begin, Rx("A203030000000000", Crc), Rx("A100000000000000").Act(),
            Rx("A300000000000000", Stray).Check());
    }

    [Theory]
    [InlineData("none", "A200030000000000", "0101020304050607|0208090A0B0C0D0E|830F000000000000")]
    [InlineData("one", "A201030000000000", "0108090A0B0C0D0E|820F000000000000")]
    [InlineData("one-window-1", "A201010000000000", "0108090A0B0C0D0E")]
    public Task Block_Upload_Resends_From_The_First_Unacknowledged_Byte_In_The_New_Block_Size(string vector, string ack, string again) =>
        Run("BU-RETRANSMIT", vector, Ask, Begin, Rx(ack, again.Split('|')).Act());

    [Theory]
    [InlineData("zero", "A447220000000000")]
    [InlineData("above-127", "A447220080000000")]
    public Task Block_Upload_Refuses_A_Block_Size_Outside_1_To_127(string vector, string request) =>
        Run("BU-BLKSIZE", vector, Rx(request, "8047220002000405").Act());

    [Fact]
    public Task Client_Abort_Ends_The_Block_Upload() =>
        Run("BU-ABORT.RX", "after-first-block", Ask, Begin, Rx("8047220000000008").Act(), Rx("A203030000000000", Stray).Check());

    // The check value of §7.2.4.3.16: the nine characters 123456789 give 31C3h. Two segments, the
    // second with two bytes, so n = 5 in it and in the end frame.
    [Fact]
    public Task Block_Upload_Checksum_Matches_The_Check_Value_Of_The_Specification() =>
        Run("CRC.POLY", "123456789", Rx("A449220003000000", "C649220009000000"),
            Rx("A300000000000000", "0131323334353637", "8238390000000000"),
            Rx("A202030000000000", "D5C3310000000000").Act());

    [Fact]
    public async Task Downloads_Without_An_Indicated_Size_Store_What_Arrives()
    {
        await Run("DL-INIT.UNSIZED", "8-bytes", Rx("2035220300000000", "6035220300000000").Act(), First.Act(), Last.Act(), Written);
        await Run("BD-INIT.UNSIZED", "15-bytes", [Rx("C448220000000000", "A448220003000000").Act(), .. Block.Select(step => step.Act()),
            Rx(Crc, "A100000000000000").Act(), Stored]);
    }

    [Fact]
    public async Task Frames_Outside_The_Protocol_Are_Refused_With_Their_Own_Code()
    {
        await Run("P-CS", "ccs-7", Rx("E035220300000000", Stray).Act());
        await Run("P-SEQNO", "4-of-3", Offer, Rx(One), Rx("0408090A0B0C0D0E", "8048220003000405").Act(), Kept);
    }
}
