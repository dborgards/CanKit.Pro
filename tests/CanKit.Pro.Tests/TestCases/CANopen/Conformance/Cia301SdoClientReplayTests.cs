using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using SdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Observation>;
using Verdict = CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Outcome;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-002, FR-CO-003. Vectors for the cia301.sdo.client register. The node is the client of
// node 11h: its requests leave on 611h and the script answers on 591h. Every frame is written out
// from the bit layouts of CiA 301 v4.2.0 §7.2.4.3 and Table 22, for object 2001h:02h.
public class Cia301SdoClientReplayTests
{
    private const string Eight = "0102030405060708";

    private static Task Run(string rule, string vector, params SdoStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.SdoClient, rule, vector, () => new SdoReplay(), steps);

    private static SdoReplay.Observation[] Requests(string[] frames) =>
        frames.Select(frame => (SdoReplay.Observation)new SdoReplay.Wire(0x611, frame)).ToArray();

    private static SdoStep Write(string data, params string[] requests) => new(new SdoReplay.Download(0x2001, 2, data), Requests(requests));

    private static SdoStep Read(params string[] requests) => new(new SdoReplay.Upload(0x2001, 2), Requests(requests));

    private static SdoStep Answer(string response, params string[] requests) => new(new SdoReplay.Receive(0x591, response), Requests(requests));

    private static SdoStep Wait(int ms, params string[] requests) => new(new SdoReplay.Advance(ms * 10_000L), Requests(requests));

    private static SdoStep Is(string state, string? data = null, uint? code = null) =>
        new SdoStep(new SdoReplay.Result(), new Verdict(state, data, code)).Check();

    // Eight bytes down: sized initiate, seven bytes with toggle 0, one byte with toggle 1, n = 6, c = 1.
    private static SdoStep Begin => Write(Eight, "2101200208000000");
    private static SdoStep Accepted => Answer("6001200200000000", "0001020304050607");
    private static SdoStep First => Answer("2000000000000000", "1D08000000000000");
    private static SdoStep Second => Answer("3000000000000000");

    // Eight bytes up in two segments.
    private static SdoStep Ask => Read("4001200200000000");
    private static SdoStep Sized => Answer("4101200208000000", "6000000000000000");
    private static SdoStep Seven => Answer("0001020304050607", "7000000000000000");
    private static SdoStep Rest => Answer("1D08000000000000");

    [Theory]
    [InlineData("A5", "2F012002A5000000")]
    [InlineData("3412", "2B01200234120000")]
    [InlineData("112233", "2701200211223300")]
    [InlineData("78563412", "2301200278563412")]
    public async Task Expedited_Download_Announces_Its_Length_And_Ends_With_The_Response(string data, string request)
    {
        string vector = $"bytes-{data.Length / 2}";
        await Run("DL-EXP", vector, Write(data, request).Act());
        await Run("P-EXP", vector, Write(data, request).Act());
        await Run("DL-DONE", $"expedited-{vector}", Write(data, request), Answer("6001200200000000").Act(), Is(Verdict.Done));
    }

    [Fact]
    public async Task Segmented_Download_Sends_One_Segment_Per_Response_And_Ends_With_The_Last()
    {
        await Run("DL-INIT", "sized-8", Begin.Act());
        await Run("P-EXP", "bytes-8", Begin.Act());
        await Run("DL-WAIT", "initiate", Begin, Is(Verdict.Pending).Act());
        await Run("DL-SEG", "sized-8", Begin, Accepted.Act(), First.Act());
        await Run("DL-WAIT", "segment", Begin, Accepted, Is(Verdict.Pending).Act());
        await Run("DL-LAST", "one-of-seven", Begin, Accepted, First.Act());
        await Run("DL-DONE", "segmented-8", Begin, Accepted, First, Second.Act(), Is(Verdict.Done));
    }

    [Theory]
    [InlineData("4F0120025A000000", "5A")]
    [InlineData("4B012002EFBE0000", "EFBE")]
    [InlineData("4301200278563412", "78563412")]
    public async Task Expedited_Upload_Yields_Four_Minus_N_Bytes(string response, string data)
    {
        await Run("UL-INIT", $"for-{data.Length / 2}", Ask.Act());
        await Run("UL-EXP", $"bytes-{data.Length / 2}", Ask, Answer(response).Act(), Is(Verdict.Done, data));
    }

    [Fact]
    public Task Expedited_Upload_Without_Size_Yields_The_Data_Field() =>
        Run("UL-EXP.UNSIZED", "four", Ask, Answer("4201200278563412").Act(), Is(Verdict.Done, "78563412"));

    [Fact]
    public async Task Segmented_Upload_Requests_Each_Segment_And_Joins_Them()
    {
        await Run("UL-SEG", "sized-8", Ask, Sized.Act(), Seven.Act());
        await Run("UL-END", "sized-8", Ask, Sized, Seven, Rest.Act(), Is(Verdict.Done, Eight));
    }

    [Fact]
    public async Task Repeated_Toggle_Is_Not_Taken_As_Data_And_Is_Aborted()
    {
        // The server answers the second request with toggle 0 again.
        SdoStep[] upload = [Ask, Sized, Seven, Answer("0D99000000000000", "8001200200000305").Act(), Is(Verdict.AbortedHere, null, 0x05030000)];
        await Run("UL-TOGGLE", "repeat-final", upload);
        await Run("P-TOGGLE.ABORT", "upload", upload);
        await Run("ABORT.FORMAT", "toggle", upload);
        // The first segment is confirmed with toggle 1.
        await Run("P-TOGGLE.ABORT", "download", Begin, Accepted, Answer("3000000000000000", "8001200200000305").Act(),
            Is(Verdict.AbortedHere, null, 0x05030000));
    }

    [Theory]
    [InlineData("download", "8001200200000206", 0x06020000u)]
    [InlineData("upload", "8001200201000106", 0x06010001u)]
    public Task Server_Abort_Is_The_Answer_To_The_Outstanding_Service(string vector, string abort, uint code) =>
        Run("ABORT.RX", vector, vector == "download" ? Begin : Ask, Answer(abort).Act(), Is(Verdict.AbortedThere, null, code));

    [Fact]
    public async Task Responses_That_Do_Not_Belong_Are_Refused_Or_Ignored()
    {
        // An upload response to a download initiate. A stray response does not end the transfer.
        await Run("P-CS", "upload-response", Begin, Answer("4101200208000000").Act(), Is(Verdict.Pending), Accepted.Check());
        // The right response for sub-index 3, then for sub-index 2.
        await Run("P-MUX", "other-subindex", Begin, Answer("6001200300000000").Act(), Is(Verdict.Pending), Accepted.Check());
    }

    [Fact]
    public Task Missing_Response_Ends_The_Transfer_At_The_Timeout() =>
        Run("P-IDLE.CLIENT", "idle-100", Begin, Wait(99).Act(), Is(Verdict.Pending).Check(), Wait(1, "8001200200000405").Check(),
            Is(Verdict.AbortedHere, null, 0x05040000));
}
