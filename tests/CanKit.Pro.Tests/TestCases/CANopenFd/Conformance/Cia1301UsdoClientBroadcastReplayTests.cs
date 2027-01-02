using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-006. Vectors for the broadcast of the cia1301.usdo.client register. The device has
// node-ID 0Ah and is the USDO client; the script is the application that requests transfers
// with all servers, and the bus with USDO servers of node-ID 05h and 06h. The frames are written
// out from Figures 20, 21, 26 and 28 of CiA 1301 v1.1.0. The first request of a device carries
// the session-ID 01h, and each further transfer the next. Time is the script's.
public class Cia1301UsdoClientBroadcastReplayTests
{
    private const byte Id = 0x0A, First = 0x05, Second = 0x06, All = 0x00;
    private const byte Stop = 0x02;
    private const uint Requests = 0x600u + Id;

    private const ushort Index = 0x2000;
    private const byte Sub = 0x01, U32 = 0x07;

    // The upload of 2000h sub-index 01h with all servers under session-ID 01h, and the response
    // of a server to it.
    private const string Request = "001101010020", Response = "0A3101010020" + "0704" + "78563412";

    private static Task Run(string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.UsdoClient, rule, vector, () => new Node(Id), steps);

    // Switched on and in pre-operational.
    private static Step Up() =>
        new(new Node.PowerOn(), new Node.Wire(0x700u + Id, "00"), new Node.State(Node.PreOperational));

    private static Step UploadAll(params Node.Observation[] seen) => new(new Node.UploadAll(Index, Sub), seen);

    private static Step DownloadAll(string data, params Node.Observation[] seen) => new(new Node.DownloadAll(Index, Sub, data, U32), seen);

    // What the client hands to the bus.
    private static Node.Observation Sends(string data) => new Node.Wire(Requests, data);

    // A frame of a server.
    private static Step From(byte server, string data, params Node.Observation[] seen) => new(new Node.Frame(0x580u + server, data), seen);

    // How the transfer with all servers ends: what each server answered, in the order it came.
    private static Node.Observation Ends(params (byte Server, string Outcome)[] answers) =>
        new Node.Transfer(All, Index, Sub, Node.Transfer.All(answers));

    private static Node.Observation EndsAs(string outcome) => new Node.Transfer(All, Index, Sub, outcome);

    private static string Read(string data = "78563412", byte type = U32) => Node.Transfer.Read(type, data);

    private static Step Wait(int milliseconds, params Node.Observation[] seen) => new(new Node.Advance(milliseconds), seen);

    [Fact]
    public async Task A_Request_With_All_Servers_Is_Addressed_To_00h()
    {
        await Run("BROADCAST.REQUEST", "upload",
            Up(),
            UploadAll(Sends(Request)).Act());
        await Run("BROADCAST.REQUEST", "download",
            Up(),
            DownloadAll("EFBEADDE", Sends("000101010020" + "0704" + "EFBEADDE")).Act());
        await Run("BROADCAST.REQUEST", "download-without-a-data-type",
            Up(),
            new Step(new Node.DownloadAll(Index, Sub, "EFBEADDE"), Sends("000101010020" + "0004" + "EFBEADDE")).Act());
        // Under the next session-ID, as any request.
        await Run("BROADCAST.REQUEST", "the-next-session-id",
            Up(),
            UploadAll(Sends(Request)).Act(),
            UploadAll(Sends("001102010020")).Act());
    }

    [Fact]
    public async Task The_Transfer_Ends_With_The_Time_Out_And_One_Answer_Per_Server()
    {
        await Run("BROADCAST.CONFIRMATIONS", "upload-of-two-servers",
            Up(),
            UploadAll(Sends(Request)),
            From(First, Response).Act(),
            Wait(500).Act(),
            From(Second, "0A3101010020" + "0602" + "3412" + "0000").Act(),
            Wait(499).Act(),
            Wait(1, Ends((First, Read()), (Second, Read("3412", 0x06)))).Act(),
            // Over: a further response is nobody's.
            From(0x07, Response).Check(),
            Wait(60_000).Check());
        await Run("BROADCAST.CONFIRMATIONS", "in-the-order-they-came",
            Up(),
            UploadAll(Sends(Request)),
            From(Second, Response).Act(),
            From(First, Response).Act(),
            Wait(1000, Ends((Second, Read()), (First, Read()))).Act());
        await Run("BROADCAST.CONFIRMATIONS", "download",
            Up(),
            DownloadAll("EFBEADDE", Sends("000101010020" + "0704" + "EFBEADDE")),
            From(First, "0A2101010020").Act(),
            From(Second, "0A2101010020").Act(),
            Wait(1000, Ends((First, Node.Transfer.Written), (Second, Node.Transfer.Written))).Act());
        await Run("BROADCAST.CONFIRMATIONS", "nobody",
            Up(),
            UploadAll(Sends(Request)),
            Wait(999).Act(),
            Wait(1, Ends()).Act());
        await Run("BROADCAST.CONFIRMATIONS", "the-time-out-of-the-call",
            Up(),
            new Step(new Node.UploadAll(Index, Sub, Timeout: 50), Sends(Request)),
            From(First, Response).Act(),
            Wait(49).Act(),
            Wait(1, Ends((First, Read()))).Act());
    }

    [Fact]
    public async Task The_Abort_Of_A_Server_Is_Its_Answer_And_The_Transfer_Goes_On()
    {
        await Run("BROADCAST.ABORT", "one-of-two",
            Up(),
            UploadAll(Sends(Request)),
            From(First, "0A7F01010020" + "33").Act(),
            From(Second, Response).Act(),
            Wait(1000, Ends((First, Node.Transfer.AbortedBy("server", 0x33)), (Second, Read()))).Act());
        await Run("BROADCAST.ABORT", "download",
            Up(),
            DownloadAll("EFBEADDE", Sends("000101010020" + "0704" + "EFBEADDE")),
            From(First, "0A7F01010020" + "32").Act(),
            Wait(1000, Ends((First, Node.Transfer.AbortedBy("server", 0x32)))).Act());
        // An abort without its code is not the protocol, and the server has not answered by it.
        await Run("BROADCAST.ABORT", "without-its-code",
            Up(),
            UploadAll(Sends(Request)),
            From(First, "0A7F01010020").Act(),
            From(First, Response).Act(),
            Wait(1000, Ends((First, Read()))).Act());
    }

    [Fact]
    public async Task Nothing_Is_Sent_When_The_Time_Out_Has_Passed_And_A_Late_Response_Is_Not_Taken()
    {
        await Run("BROADCAST.TIMEOUT", "late",
            Up(),
            UploadAll(Sends(Request)),
            Wait(1000, Ends()).Act(),
            From(First, Response).Check(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task A_Transfer_With_All_Servers_Takes_A_Session_Id_No_Transfer_Waits_Under()
    {
        // One transfer waits with 05h under 01h. 255 more with 06h, each answered at once, bring
        // the device back to 00h as the session-ID of its last request.
        var steps = new List<Step> { Up(), new(new Node.Upload(First, Index, Sub), Sends("051101010020")) };
        for (int session = 2; session <= 256; session++)
        {
            steps.Add(new(new Node.Upload(Second, Index, Sub), Sends($"0611{(byte)session:X2}010020")));
            steps.Add(From(Second, $"0A31{(byte)session:X2}010020" + "0704" + "78563412",
                new Node.Transfer(Second, Index, Sub, Read())));
        }
        // 01h would be the next, and a transfer with 06h alone would take it. One with all
        // servers does not: 05h could answer under it for either.
        steps.Add(UploadAll(Sends("001102010020")).Act());
        await Run("P-BROADCAST.SESSION", "one-that-is-free-with-every-server", [.. steps]);
    }

    // 255 transfers wait with 05h under 01h to FFh, and the 256th request, under 00h, is
    // answered. Nothing waits under 00h then, but it is the session-ID of the request before,
    // which no request repeats (§8.5.3.1): the transfer with all servers has none to take.
    [Fact]
    public async Task A_Transfer_With_All_Servers_Does_Not_Repeat_The_Session_Id_Of_The_Request_Before()
    {
        var steps = new List<Step> { Up() };
        for (int session = 1; session <= 256; session++)
            steps.Add(new(new Node.Upload(First, Index, Sub), Sends($"0511{(byte)session:X2}010020")));
        steps.Add(From(First, "0A3100010020" + "0704" + "78563412", new Node.Transfer(First, Index, Sub, Read())));
        steps.Add(UploadAll(EndsAs(Node.Transfer.Unavailable)).Act());
        // One more ends, and its session-ID is one the transfer with all servers can take.
        steps.Add(From(First, "0A3105010020" + "0704" + "78563412", new Node.Transfer(First, Index, Sub, Read())).Check());
        steps.Add(UploadAll(Sends("001105010020")).Check());
        await Run("P-BROADCAST.SESSION", "not-the-one-of-the-request-before", [.. steps]);
    }

    [Fact]
    public async Task No_Transfer_Begins_Under_The_Session_Id_Of_One_With_All_Servers()
    {
        var steps = new List<Step> { Up(), new(new Node.UploadAll(Index, Sub, Timeout: 3_600_000), Sends(Request)) };
        for (int session = 2; session <= 256; session++)
        {
            steps.Add(new(new Node.Upload(First, Index, Sub), Sends($"0511{(byte)session:X2}010020")));
            steps.Add(From(First, $"0A31{(byte)session:X2}010020" + "0704" + "78563412",
                new Node.Transfer(First, Index, Sub, Read())));
        }
        // 01h would be the next: it is the one of the transfer with all servers.
        steps.Add(new Step(new Node.Upload(First, Index, Sub), Sends("051102010020")).Act());
        steps.Add(From(First, "0A3102010020" + "0704" + "78563412", new Node.Transfer(First, Index, Sub, Read())).Check());
        // And a response of 05h under 01h is still an answer to the transfer with all servers.
        steps.Add(From(First, Response).Check());
        steps.Add(Wait(3_600_000, Ends((First, Read()))).Check());
        await Run("P-BROADCAST.SESSION", "none-begins-under-it", [.. steps]);
    }

    [Theory]
    [InlineData("the-confirmation-of-a-download", "0A2101010020", 0x13)]
    [InlineData("a-segmented-first-response", "0A3201010020" + "0A0082000000", 0x13)]
    [InlineData("another-sub-index", "0A3101020020" + "0704" + "78563412", 0x1F)]
    [InlineData("another-index", "0A3101010120" + "0704" + "78563412", 0x1F)]
    [InlineData("without-its-data", "0A3101010020" + "0704", 0x1E)]
    [InlineData("without-its-multiplexer", "0A3101", 0x1E)]
    public async Task A_Response_The_Client_Cannot_Take_Is_Aborted_Towards_Its_Server_Alone(string vector, string response, byte code)
    {
        await Run("P-BROADCAST.INVALID", vector,
            Up(),
            UploadAll(Sends(Request)),
            From(First, response, Sends($"057F01010020{code:X2}")).Act(),
            From(Second, Response).Act(),
            Wait(1000, Ends((First, Node.Transfer.AbortedBy("client", code)), (Second, Read()))).Act());
    }

    [Fact]
    public async Task The_First_Response_Of_A_Server_Is_Its_Answer()
    {
        await Run("P-BROADCAST.ONCE", "two-responses",
            Up(),
            UploadAll(Sends(Request)),
            From(First, Response).Act(),
            From(First, "0A3101010020" + "0704" + "EFBEADDE").Act(),
            From(First, "0A7F01010020" + "33").Act(),
            // Nor is what cannot be taken aborted then.
            From(First, "0A2101010020").Act(),
            Wait(1000, Ends((First, Read()))).Act());
    }

    [Fact]
    public async Task A_Download_Of_More_Than_56_Bytes_With_All_Servers_Is_Refused()
    {
        string longest = string.Concat(Enumerable.Range(1, 56).Select(static value => $"{value:X2}"));
        await Run("P-BROADCAST.LONG", "56-bytes",
            Up(),
            new Step(new Node.DownloadAll(Index, Sub, longest, 0x0A), Sends("000101010020" + "0A38" + longest)).Act());
        await Run("P-BROADCAST.LONG", "57-bytes",
            Up(),
            new Step(new Node.DownloadAll(Index, Sub, longest + "39", 0x0A), EndsAs(Node.Transfer.Refused)).Act(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task A_Transfer_With_All_Servers_That_Does_Not_Run_Its_Time_Hands_No_Answers_Over()
    {
        await Run("P-BROADCAST.ENDS", "not-confirmed",
            Up(),
            new Step(new Node.Bus(Confirms: false)),
            UploadAll(new Node.Unconfirmed(Requests, Request), EndsAs(Node.Transfer.NotTransmitted)).Act(),
            From(First, Response).Check(),
            Wait(60_000).Check());
        await Run("P-BROADCAST.ENDS", "not-confirmed-after-a-response",
            Up(),
            new Step(new Node.Bus(Confirms: false, Defers: true)),
            UploadAll(new Node.Handed(Requests, Request)),
            From(First, Response),
            new Step(new Node.Confirm(), new Node.Unconfirmed(Requests, Request), EndsAs(Node.Transfer.NotTransmitted)).Act());
        // Nor is a response the client cannot take aborted then: the transfer it would be
        // aborted under is not one the bus had.
        await Run("P-BROADCAST.ENDS", "not-confirmed-after-a-response-it-cannot-take",
            Up(),
            new Step(new Node.Bus(Confirms: false, Defers: true)),
            UploadAll(new Node.Handed(Requests, Request)),
            From(First, "0A2101010020"),
            new Step(new Node.Confirm(), new Node.Unconfirmed(Requests, Request), EndsAs(Node.Transfer.NotTransmitted)).Act(),
            Wait(60_000).Check());
        await Run("P-BROADCAST.ENDS", "given-up",
            Up(),
            UploadAll(Sends(Request)),
            From(First, Response),
            new Step(new Node.Cancel(), EndsAs(Node.Transfer.Cancelled)).Act(),
            From(Second, Response).Check(),
            Wait(60_000).Check());
        await Run("P-BROADCAST.ENDS", "stopped",
            Up(),
            UploadAll(Sends(Request)),
            From(First, Response),
            new Step(new Node.Frame(0x000, $"{Stop:X2}{Id:X2}"), new Node.State(Node.Stopped), EndsAs(Node.Transfer.Unavailable)).Act(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task Responses_Faster_Than_The_Confirmation_Of_The_Request_Wait_For_It()
    {
        await Run("P-FAST", "responses-to-a-request-with-all-servers",
            Up(),
            new Step(new Node.Bus(Confirms: true, Defers: true)),
            UploadAll(new Node.Handed(Requests, Request)),
            From(First, Response).Act(),
            From(Second, Response).Act(),
            new Step(new Node.Confirm(), Sends(Request)).Act(),
            Wait(1000, Ends((First, Read()), (Second, Read()))).Act());
        // Late by the instant of the transmission: 100 ms against 50.
        await Run("P-FAST", "a-late-response-to-a-request-with-all-servers",
            Up(),
            new Step(new Node.Bus(Confirms: true, Defers: true)),
            new Step(new Node.UploadAll(Index, Sub, Timeout: 50), new Node.Handed(Requests, Request)),
            Wait(30),
            From(First, Response).Act(),
            Wait(70).Act(),
            From(Second, Response).Act(),
            Wait(100).Act(),
            new Step(new Node.Confirm(Ago: 200), Sends(Request), Ends((First, Read()))).Act());
    }

    [Fact]
    public async Task The_Devices_Own_Request_Handed_Back_By_The_Bus_Is_No_Answer()
    {
        await Run("P-OWN-ID", "to-all-servers",
            Up(),
            UploadAll(Sends(Request)),
            // On 580h + the device's own node-ID, under the session-ID: no server is the device itself.
            From(Id, Response).Act(),
            Wait(1000, Ends()).Check());
    }
}
