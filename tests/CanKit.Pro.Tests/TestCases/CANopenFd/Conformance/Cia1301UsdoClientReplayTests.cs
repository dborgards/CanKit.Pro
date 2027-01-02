using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-006. Vectors for the cia1301.usdo.client register. The device has node-ID 0Ah and is
// the USDO client; the script is the application that requests transfers, and the bus with a
// USDO server of node-ID 05h unless a vector says otherwise. The frames are written out from
// Figures 18, 19, 26 and 28 of CiA 1301 v1.1.0. The first request of a device carries the
// session-ID 01h, and each further one the next. Time is the script's.
public class Cia1301UsdoClientReplayTests
{
    private const byte Id = 0x0A, Server = 0x05, Other = 0x06;
    private const byte Start = 0x01, Stop = 0x02, ResetNode = 0x81, ResetComm = 0x82;
    private const uint Requests = 0x600u + Id, Responses = 0x580u + Server;
    private const ushort Index = 0x2000;
    private const byte Sub = 0x01, U32 = 0x07;

    // The upload of 2000h sub-index 01h under session-ID 01h, and a response to it.
    private const string Request = "051101010020", Response = "0A3101010020" + "0704" + "78563412";

    private static Task Run(string rule, string vector, params Step[] steps) => Run(rule, vector, null, steps);

    private static Task Run(string rule, string vector, CanOpenFdNodeOptions? options, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.UsdoClient, rule, vector, () => new Node(Id, options), steps);

    private static Step On(params Node.Observation[] seen) => new(new Node.PowerOn(), seen);

    private static Node.Observation BootUp => new Node.Wire(0x700u + Id, "00");

    private static Node.Observation Enters(string state) => new Node.State(state);

    // Switched on and in pre-operational.
    private static Step Up() => On(BootUp, Enters(Node.PreOperational));

    private static Step Nmt(byte commandSpecifier, params Node.Observation[] seen) => new(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}"), seen);

    private static Step Upload(params Node.Observation[] seen) => new(new Node.Upload(Server, Index, Sub), seen);

    private static Step UploadFrom(byte server, ushort index, byte sub, params Node.Observation[] seen) => new(new Node.Upload(server, index, sub), seen);

    private static Step Download(string data, byte type, params Node.Observation[] seen) => new(new Node.Download(Server, Index, Sub, data, type), seen);

    // What the client hands to the bus.
    private static Node.Observation Sends(string data, string format = Node.Fd) => new Node.Wire(Requests, data, format);

    // A frame of the server.
    private static Step Receive(string data, params Node.Observation[] seen) => new(new Node.Frame(Responses, data), seen);

    private static Node.Observation Ends(string outcome, byte server = Server, ushort index = Index, byte sub = Sub) =>
        new Node.Transfer(server, index, sub, outcome);

    private static Node.Observation Reads(string data = "78563412", byte type = U32, byte server = Server, ushort index = Index, byte sub = Sub) =>
        Ends(Node.Transfer.Read(type, data), server, index, sub);

    private static Node.Observation AbortedByClient(byte code) => Ends(Node.Transfer.AbortedBy("client", code));

    private static Node.Observation AbortedByServer(byte code) => Ends(Node.Transfer.AbortedBy("server", code));

    private static Step Wait(int milliseconds, params Node.Observation[] seen) => new(new Node.Advance(milliseconds), seen);

    private static Step Bus(bool confirms, bool defers = false, bool echoes = false) => new(new Node.Bus(confirms, Echoes: echoes, Defers: defers));

    private static string Hex(int bytes) => string.Concat(Enumerable.Range(1, bytes).Select(static value => $"{value:X2}"));

    // ---- The protocols ----

    [Fact]
    public async Task An_Upload_Request_Is_Six_Bytes_On_600h_Plus_The_Node_Id()
    {
        await Run("UPLOAD.REQUEST", "first-request",
            Up(),
            Upload(Sends("05" + "11" + "01" + "01" + "0020")).Act());
        await Run("UPLOAD.REQUEST", "another-server-index-and-sub-index",
            Up(),
            UploadFrom(0x7F, 0x1018, 0x04, Sends("7F" + "11" + "01" + "04" + "1810")).Act());
    }

    [Theory]
    [InlineData("0704" + "78563412", U32, "78563412")]
    [InlineData("0501" + "AB" + "000000", 0x05, "AB")]
    [InlineData("0900", 0x09, "")]
    [InlineData("0004" + "78563412", 0x00, "78563412")]
    [InlineData("1B08" + "0102030405060708", 0x1B, "0102030405060708")]
    public async Task An_Upload_Ends_With_The_Data_Type_And_The_Data_Of_The_Response(string typeSizeData, byte type, string data)
    {
        await Run("UPLOAD.CONFIRMATION", $"type-{type:X2}h-{data.Length / 2}-bytes",
            Up(),
            Upload(Sends(Request)),
            Receive("0A3101010020" + typeSizeData, Reads(data, type)).Act());
    }

    [Fact]
    public async Task An_Upload_Of_56_Bytes_Ends_With_All_Of_Them()
    {
        await Run("UPLOAD.CONFIRMATION", "56-bytes",
            Up(),
            Upload(Sends(Request)),
            Receive("0A3101010020" + "0F38" + Hex(56), Reads(Hex(56), 0x0F)).Act());
    }

    [Fact]
    public async Task A_Download_Request_Carries_Data_Type_Size_And_Data()
    {
        await Run("DOWNLOAD.REQUEST", "unsigned32",
            Up(),
            Download("EFBEADDE", U32, Sends("05" + "01" + "01" + "01" + "0020" + "07" + "04" + "EFBEADDE")).Act());
        await Run("DOWNLOAD.REQUEST", "no-data-type",
            Up(),
            Download("EFBEADDE", 0x00, Sends("050101010020" + "0004" + "EFBEADDE")).Act());
        await Run("DOWNLOAD.REQUEST", "one-byte",
            Up(),
            Download("AB", 0x05, Sends("050101010020" + "0501" + "AB" + "000000")).Act());
        await Run("DOWNLOAD.REQUEST", "no-byte",
            Up(),
            Download("", 0x09, Sends("050101010020" + "0900")).Act());
        await Run("DOWNLOAD.REQUEST", "56-bytes",
            Up(),
            Download(Hex(56), 0x0F, Sends("050101010020" + "0F38" + Hex(56))).Act());
    }

    [Fact]
    public async Task A_Download_Ends_With_The_Confirmation_Of_The_Server()
    {
        await Run("DOWNLOAD.CONFIRMATION", "unsigned32",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive("0A2101010020", Ends(Node.Transfer.Written)).Act());
    }

    // ---- Session-ID ----

    [Fact]
    public async Task The_Session_Id_Changes_From_Request_To_Request()
    {
        await Run("SESSION.CHANGES", "one-after-the-other",
            Up(),
            Upload(Sends("051101010020")).Act(),
            Receive("0A3101010020" + "0704" + "78563412", Reads()).Act(),
            Upload(Sends("051102010020")).Check(),
            Receive("0A3102010020" + "0704" + "78563412", Reads()).Check(),
            Download("AB", 0x05, Sends("050103010020" + "0501" + "AB" + "000000")).Check());
        await Run("SESSION.CHANGES", "at-once-and-with-two-servers",
            Up(),
            Upload(Sends("051101010020")).Act(),
            Upload(Sends("051102010020")).Act(),
            UploadFrom(Other, Index, Sub, Sends("061103010020")).Check(),
            Upload(Sends("051104010020")).Check());
    }

    [Fact]
    public async Task A_Response_Is_The_One_Of_The_Server_Under_The_Session_Id_Of_The_Request()
    {
        await Run("SESSION.EQUAL", "another-session-id-then-another-server",
            Up(),
            Upload(Sends(Request)),
            Receive("0A3102010020" + "0704" + "11111111").Act(),
            Receive("0A3100010020" + "0704" + "22222222").Act(),
            new Step(new Node.Frame(0x580u + Other, "0A3101010020" + "0704" + "33333333")).Act(),
            Receive(Response, Reads()).Check());
    }

    [Fact]
    public async Task Several_Transfers_Each_End_With_Their_Own_Response()
    {
        await Run("PARALLEL", "one-server-and-two",
            Up(),
            UploadFrom(Server, 0x2000, 0x01, Sends("051101010020")),
            UploadFrom(Server, 0x2001, 0x02, Sends("051102020120")),
            UploadFrom(Other, 0x2000, 0x01, Sends("061103010020")),
            new Step(new Node.Download(Server, 0x2002, 0x00, "AB", 0x05), Sends("050104000220" + "0501" + "AB" + "000000")),
            new Step(new Node.Frame(0x580u + Other, "0A3103010020" + "0501" + "CC" + "000000"), Reads("CC", 0x05, Other)).Act(),
            Receive("0A2104000220", Ends(Node.Transfer.Written, index: 0x2002, sub: 0x00)).Act(),
            Receive("0A3102020120" + "0501" + "BB" + "000000", Reads("BB", 0x05, index: 0x2001, sub: 0x02)).Act(),
            Receive("0A3101010020" + "0501" + "AA" + "000000", Reads("AA", 0x05)).Act());
    }

    [Fact]
    public async Task So_Many_Transfers_Waiting_With_One_Server_That_No_Session_Id_Is_Free_Refuse_The_Next()
    {
        // 01h to FFh, then 00h: the session-ID of the request before it is the only one a request
        // does not take.
        var steps = new List<Step> { Up() };
        for (int request = 1; request <= 256; request++) steps.Add(Upload(Sends($"0511{(byte)request:X2}010020")));
        steps.Add(Upload(Ends(Node.Transfer.Unavailable)).Act());
        steps.Add(UploadFrom(Other, Index, Sub, Sends("061101010020")).Act());
        // One of them answered, and its session-ID is free again.
        steps.Add(Receive("0A3180010020" + "0704" + "78563412", Reads()).Check());
        steps.Add(Upload(Sends("051180010020")).Check());
        await Run("P-SESSIONS", "256-waiting", [.. steps]);
    }

    // §8.5.3.1 has the session-ID change from request to request. With 255 transfers waiting and
    // the one of the last request answered, the only session-ID nothing waits under is the one
    // the next request must not repeat.
    [Fact]
    public async Task The_Session_Id_Of_The_Request_Before_Is_Not_Repeated_Although_Nothing_Waits_Under_It()
    {
        var steps = new List<Step> { Up() };
        for (int request = 1; request <= 256; request++) steps.Add(Upload(Sends($"0511{(byte)request:X2}010020")));
        steps.Add(Receive("0A3100010020" + "0704" + "78563412", Reads()));
        steps.Add(Upload(Ends(Node.Transfer.Unavailable)).Act());
        // With another server every session-ID but 00h is free, and 01h is the next.
        steps.Add(UploadFrom(Other, Index, Sub, Sends("061101010020")).Check());
        await Run("P-SESSIONS", "the-last-one-free", [.. steps]);
    }

    [Fact]
    public async Task A_Session_Id_A_Transfer_Still_Waits_Under_Is_Left_Out()
    {
        var steps = new List<Step> { Up(), Upload(Sends("051101010020")) };
        for (int request = 2; request <= 256; request++)
        {
            string session = $"{(byte)request:X2}";
            steps.Add(UploadFrom(Server, 0x2001, 0x00, Sends($"0511{session}000120")));
            steps.Add(Receive($"0A31{session}000120" + "0501" + "AB" + "000000", Reads("AB", 0x05, index: 0x2001, sub: 0x00)));
        }
        // 01h is next, and the first transfer still waits under it.
        steps.Add(UploadFrom(Server, 0x2001, 0x00, Sends("051102000120")).Act());
        steps.Add(Receive(Response, Reads()).Check());
        await Run("P-REUSE", "all-the-way-round", [.. steps]);
    }

    // ---- Abort ----

    [Theory]
    [InlineData(0x33)]
    [InlineData(0x31)]
    [InlineData(0x70)]
    public async Task An_Abort_Of_The_Server_Ends_The_Transfer_With_Its_Code(byte code)
    {
        await Run("ABORT.INDICATION", $"upload-{code:X2}h",
            Up(),
            Upload(Sends(Request)),
            Receive($"0A7F01010020{code:X2}", AbortedByServer(code)).Act());
        await Run("ABORT.INDICATION", $"download-{code:X2}h",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive($"0A7F01010020{code:X2}", AbortedByServer(code)).Act());
        // A server that does not know what it aborts names index and sub-index 0.
        await Run("ABORT.INDICATION", $"without-multiplexer-{code:X2}h",
            Up(),
            Upload(Sends(Request)),
            Receive($"0A7F01000000{code:X2}", AbortedByServer(code)).Act());
    }

    [Fact]
    public async Task The_Abort_Of_The_Client_Is_Seven_Bytes_With_Session_Id_Multiplexer_And_Code()
    {
        await Run("ABORT.FORMAT", "upload",
            Up(),
            UploadFrom(0x7F, 0x1018, 0x04, Sends("7F1101041810")),
            new Step(new Node.Frame(0x5FF, "0A2101041810"), Sends("7F" + "7F" + "01" + "04" + "1810" + "13"),
                Ends(Node.Transfer.AbortedBy("client", 0x13), 0x7F, 0x1018, 0x04)).Act());
    }

    [Theory]
    [InlineData("0A3101010120" + "0704" + "78563412")]
    [InlineData("0A3101020020" + "0704" + "78563412")]
    [InlineData("0A3101000000" + "0704" + "78563412")]
    public async Task A_Response_For_Another_Index_Or_Sub_Index_Is_Aborted_With_1Fh(string response)
    {
        await Run("ABORT.MULTIPLEXER", $"upload-{response.Substring(6, 6)}",
            Up(),
            Upload(Sends(Request)),
            Receive(response, Sends("057F01010020" + "1F"), AbortedByClient(0x1F)).Act(),
            // The transfer is over: what the server sends under its session-ID now is not taken.
            Receive(Response).Check());
        await Run("ABORT.MULTIPLEXER", $"download-{response.Substring(6, 6)}",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive("0A21" + response.Substring(4, 8), Sends("057F01010020" + "1F"), AbortedByClient(0x1F)).Act());
    }

    [Theory]
    [InlineData(0x21)]
    [InlineData(0x11)]
    [InlineData(0x35)]
    [InlineData(0x00)]
    [InlineData(0x7E)]
    public async Task Another_Command_Specifier_Than_The_Response_To_The_Request_Is_Aborted_With_13h(byte commandSpecifier)
    {
        await Run("ABORT.CS", $"upload-answered-with-{commandSpecifier:X2}h",
            Up(),
            Upload(Sends(Request)),
            Receive($"0A{commandSpecifier:X2}01010020" + "0704" + "78563412", Sends("057F01010020" + "13"), AbortedByClient(0x13)).Act());
        if (commandSpecifier == 0x21) return;
        await Run("ABORT.CS", $"download-answered-with-{commandSpecifier:X2}h",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive($"0A{commandSpecifier:X2}01010020", Sends("057F01010020" + "13"), AbortedByClient(0x13)).Act());
    }

    [Fact]
    public async Task A_Download_Answered_With_The_Response_To_An_Upload_Is_Aborted_With_13h()
    {
        await Run("ABORT.CS", "download-answered-with-31h",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive(Response, Sends("057F01010020" + "13"), AbortedByClient(0x13)).Act());
    }

    [Theory]
    // Ends in the index, before the data type, before the size, before the data, and before the
    // last byte the size announces.
    [InlineData("0A31010100")]
    [InlineData("0A3101")]
    [InlineData("0A3101010020")]
    [InlineData("0A310101002007")]
    [InlineData("0A31010100200704")]
    [InlineData("0A31010100200705" + "78563412")]
    [InlineData("0A31010100200739" + "78563412")]
    public async Task A_Response_That_Ends_Before_The_Protocol_Does_Is_Aborted_With_1Eh(string response)
    {
        await Run("P-LENGTH", $"upload-{response}",
            Up(),
            Upload(Sends(Request)),
            Receive(response, Sends("057F01010020" + "1E"), AbortedByClient(0x1E)).Act());
    }

    [Theory]
    [InlineData("0A2101")]
    [InlineData("0A21010100")]
    public async Task A_Confirmation_That_Ends_Before_The_Protocol_Does_Is_Aborted_With_1Eh(string response)
    {
        await Run("P-LENGTH", $"download-{response}",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive(response, Sends("057F01010020" + "1E"), AbortedByClient(0x1E)).Act());
    }

    [Fact]
    public async Task An_Abort_Without_Its_Code_Is_Not_The_Protocol()
    {
        await Run("P-ABORT.SHORT", "six-bytes-then-seven",
            Up(),
            Upload(Sends(Request)),
            Receive("0A7F01010020").Act(),
            Receive("0A7F01").Act(),
            Receive("0A7F01010020" + "33", AbortedByServer(0x33)).Check());
        // Nor is it what waits for the confirmation of the request in place of a response.
        await Run("P-ABORT.SHORT", "before-the-confirmation",
            Up(),
            Bus(confirms: true, defers: true),
            Upload(new Node.Handed(Requests, Request)),
            Receive("0A7F01010020").Act(),
            Receive(Response).Act(),
            new Step(new Node.Confirm(), Sends(Request), Reads()).Check());
    }

    [Fact]
    public async Task A_Frame_Too_Short_To_Say_Whose_Response_It_Is_Is_Not_The_Protocol()
    {
        await Run("P-SHORT", "zero-to-two-bytes",
            Up(),
            Upload(Sends(Request)),
            Receive("").Act(),
            Receive("0A").Act(),
            Receive("0A31").Act(),
            Receive("0A7F").Act(),
            Receive(Response, Reads()).Check());
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x17)]
    [InlineData(0xFF)]
    public async Task A_Reserved_Abort_Code_Is_Passed_On_As_It_Came(byte code)
    {
        await Run("P-ABORT.RESERVED", $"code-{code:X2}h",
            Up(),
            Upload(Sends(Request)),
            Receive($"0A7F01010020{code:X2}", AbortedByServer(code)).Act());
    }

    // ---- Time-out ----

    [Fact]
    public async Task Without_A_Response_The_Transfer_Ends_When_The_Time_Out_Has_Passed()
    {
        await Run("TIMEOUT", "the-devices-own-1-s",
            Up(),
            Upload(Sends(Request)),
            Wait(999).Act(),
            Wait(1, Ends(Node.Transfer.TimedOut)).Act(),
            Wait(60_000).Check());
        await Run("TIMEOUT", "50-ms-of-the-call",
            Up(),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 50), Sends(Request)),
            Wait(49).Act(),
            Wait(1, Ends(Node.Transfer.TimedOut)).Act());
        await Run("TIMEOUT", "250-ms-of-the-device", new CanOpenFdNodeOptions { UsdoResponseTimeout = TimeSpan.FromMilliseconds(250) },
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Wait(249).Act(),
            Wait(1, Ends(Node.Transfer.TimedOut)).Act());
        // Each transfer has its own.
        await Run("TIMEOUT", "two-transfers",
            Up(),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 100), Sends("051101010020")),
            Wait(40),
            new Step(new Node.Upload(Server, 0x2001, 0x00, Timeout: 100), Sends("051102000120")),
            Wait(60, Ends(Node.Transfer.TimedOut)).Act(),
            Wait(39).Act(),
            Wait(1, Ends(Node.Transfer.TimedOut, index: 0x2001, sub: 0x00)).Act());
    }

    [Fact]
    public async Task A_Response_After_The_Time_Out_Is_Not_Taken_And_Nothing_Is_Sent_For_It()
    {
        foreach (string rule in new[] { "TIMEOUT.LATE", "P-LATE" })
        {
            await Run(rule, "response-and-abort",
                Up(),
                Upload(Sends(Request)),
                Wait(1000, Ends(Node.Transfer.TimedOut)),
                Receive(Response).Act(),
                Receive("0A7F01010020" + "33").Act(),
                // The next request is none the worse for it.
                Upload(Sends("051102010020")).Check(),
                Receive("0A3102010020" + "0704" + "78563412", Reads()).Check());
        }
    }

    [Fact]
    public async Task The_Time_Out_Counts_From_The_Instant_The_Bus_Gives_For_The_Transmission()
    {
        // Transmitted late: the time before that does not count.
        await Run("P-TIMEOUT.FROM", "a-bus-that-takes-its-time-to-transmit",
            Up(),
            Bus(confirms: true, defers: true),
            Upload(new Node.Handed(Requests, Request)),
            Wait(5000).Act(),
            new Step(new Node.Confirm(), Sends(Request)).Act(),
            Wait(999).Check(),
            Wait(1, Ends(Node.Transfer.TimedOut)).Check());
        // Transmitted at once and confirmed 30 ms later: those 30 ms are gone from the 50.
        await Run("P-TIMEOUT.FROM", "a-confirmation-that-takes-its-time",
            Up(),
            Bus(confirms: true, defers: true),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 50), new Node.Handed(Requests, Request)),
            Wait(30).Act(),
            new Step(new Node.Confirm(Ago: 30), Sends(Request)).Act(),
            Wait(19).Check(),
            Wait(1, Ends(Node.Transfer.TimedOut)).Check());
    }

    [Fact]
    public async Task A_Response_Faster_Than_The_Confirmation_Of_Its_Request_Waits_For_It()
    {
        await Run("P-FAST", "response-then-confirmation",
            Up(),
            Bus(confirms: true, defers: true),
            Upload(new Node.Handed(Requests, Request)),
            Receive(Response).Act(),
            new Step(new Node.Confirm(), Sends(Request), Reads()).Act(),
            Wait(60_000).Check());
        // In time by the instant of the transmission, although the confirmation came long after
        // the time-out: 30 ms of 50.
        await Run("P-FAST", "in-time-before-a-late-confirmation",
            Up(),
            Bus(confirms: true, defers: true),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 50), new Node.Handed(Requests, Request)),
            Wait(30),
            Receive(Response).Act(),
            Wait(170).Act(),
            new Step(new Node.Confirm(Ago: 200), Sends(Request), Reads()).Act());
        // Too late by it: 100 ms against 50. A time-out counted from the confirmation would have
        // taken it.
        await Run("P-FAST", "late-before-a-late-confirmation",
            Up(),
            Bus(confirms: true, defers: true),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 50), new Node.Handed(Requests, Request)),
            Wait(100),
            Receive(Response).Act(),
            Wait(100).Act(),
            new Step(new Node.Confirm(Ago: 200), Sends(Request), Ends(Node.Transfer.TimedOut)).Act());
        // The first response is the one that waits, as the first would have ended the transfer.
        await Run("P-FAST", "two-responses-before-the-confirmation",
            Up(),
            Bus(confirms: true, defers: true),
            Upload(new Node.Handed(Requests, Request)),
            Receive("0A7F01010020" + "33").Act(),
            Receive(Response).Act(),
            new Step(new Node.Confirm(), Sends(Request), AbortedByServer(0x33)).Act());
        // A bus that never confirms the request it was answered for: the response says that it
        // was on the bus all the same.
        await Run("P-FAST", "response-then-no-confirmation",
            Up(),
            Bus(confirms: false, defers: true),
            Upload(new Node.Handed(Requests, Request)),
            Receive(Response).Act(),
            new Step(new Node.Confirm(), new Node.Unconfirmed(Requests, Request), Reads()).Act());
        // Such a bus says when its driver had the frame all the same, and the response is held
        // against that like any other: 30 ms of 50 is in time,
        await Run("P-FAST", "in-time-before-a-bus-that-gives-up-late",
            Up(),
            Bus(confirms: false, defers: true),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 50), new Node.Handed(Requests, Request)),
            Wait(30),
            Receive(Response).Act(),
            Wait(170).Act(),
            new Step(new Node.Confirm(Ago: 200), new Node.Unconfirmed(Requests, Request), Reads()).Act());
        // and 100 ms against 50 is not. The transfer ends with what the bus said of the request.
        await Run("P-FAST", "late-before-a-bus-that-gives-up-late",
            Up(),
            Bus(confirms: false, defers: true),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: 50), new Node.Handed(Requests, Request)),
            Wait(100),
            Receive(Response).Act(),
            Wait(100).Act(),
            new Step(new Node.Confirm(Ago: 200), new Node.Unconfirmed(Requests, Request), Ends(Node.Transfer.NotTransmitted)).Act(),
            // And it is over: the same response once more is nobody's.
            Receive(Response).Check(),
            Wait(60_000).Check());
    }

    // ---- How else a transfer ends ----

    [Fact]
    public async Task A_Request_The_Bus_Does_Not_Confirm_Ends_The_Transfer()
    {
        await Run("P-UNCONFIRMED", "upload",
            Up(),
            Bus(confirms: false),
            Upload(new Node.Unconfirmed(Requests, Request), Ends(Node.Transfer.NotTransmitted)).Act(),
            Receive(Response).Check(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task A_Transfer_The_Application_Gives_Up_Ends_As_Cancelled_And_Sends_Nothing()
    {
        await Run("P-CANCEL", "then-the-response",
            Up(),
            Upload(Sends(Request)),
            new Step(new Node.Cancel(), Ends(Node.Transfer.Cancelled)).Act(),
            Receive(Response).Check(),
            Wait(60_000).Check());
        // The oldest of two: the other goes on.
        await Run("P-CANCEL", "one-of-two",
            Up(),
            Upload(Sends("051101010020")),
            UploadFrom(Server, 0x2001, 0x00, Sends("051102000120")),
            new Step(new Node.Cancel(), Ends(Node.Transfer.Cancelled)).Act(),
            Receive("0A3102000120" + "0501" + "AB" + "000000", Reads("AB", 0x05, index: 0x2001, sub: 0x00)).Check());
    }

    [Theory]
    [InlineData(Stop)]
    [InlineData(ResetComm)]
    [InlineData(ResetNode)]
    public async Task A_Transfer_Ends_When_The_Device_Leaves_The_States_With_The_Service(byte commandSpecifier)
    {
        Node.Observation[] left = commandSpecifier == Stop
            ? [Enters(Node.Stopped)]
            : [Enters(Node.Initialization), BootUp, Enters(Node.PreOperational)];
        await Run("P-LEFT", $"nmt-{commandSpecifier:X2}h",
            Up(),
            Upload(Sends("051101010020")),
            UploadFrom(Other, 0x2001, 0x00, Sends("061102000120")),
            Nmt(commandSpecifier, [.. left, Ends(Node.Transfer.Unavailable), Ends(Node.Transfer.Unavailable, Other, 0x2001, 0x00)]).Act(),
            Receive(Response).Check(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task A_Transfer_That_Ended_With_The_Service_Is_Not_Revived_By_The_Confirmation_Of_Its_Request()
    {
        await Run("P-LEFT", "stopped-before-the-confirmation",
            Up(),
            Bus(confirms: true, defers: true),
            Upload(new Node.Handed(Requests, Request)),
            Nmt(Stop, Enters(Node.Stopped), Ends(Node.Transfer.Unavailable)).Act(),
            new Step(new Node.Confirm(), Sends(Request)).Check(),
            Receive(Response).Check(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task Entering_Operational_Ends_No_Transfer()
    {
        await Run("P-LEFT", "start-keeps-the-transfer",
            Up(),
            Upload(Sends(Request)),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Receive(Response, Reads()).Check());
    }

    // ---- Who is asked, and when ----

    [Theory]
    [InlineData(8)]
    [InlineData(20)]
    [InlineData(64)]
    public async Task What_Follows_The_Protocol_In_A_Response_Is_Padding(int length)
    {
        string Filled(string protocol) => protocol + string.Concat(Enumerable.Repeat("A5", length - protocol.Length / 2));

        await Run("PADDING", $"confirmation-of-{length}-bytes",
            Up(),
            Download("EFBEADDE", U32, Sends("050101010020" + "0704" + "EFBEADDE")),
            Receive(Filled("0A2101010020"), Ends(Node.Transfer.Written)).Act());
        await Run("PADDING", $"abort-of-{length}-bytes",
            Up(),
            Upload(Sends(Request)),
            Receive(Filled("0A7F01010020" + "33"), AbortedByServer(0x33)).Act());
        if (length < 12) return;
        await Run("PADDING", $"upload-response-of-{length}-bytes",
            Up(),
            Upload(Sends(Request)),
            Receive(Filled(Response), Reads()).Act());
    }

    [Theory]
    [InlineData("0B")]
    [InlineData("05")]
    [InlineData("00")]
    public async Task A_Response_Addressed_To_Another_Node_Id_Is_Not_The_Response(string destination)
    {
        await Run("ADDRESS", $"to-{destination}h",
            Up(),
            Upload(Sends(Request)),
            Receive(destination + "3101010020" + "0704" + "11111111").Act(),
            Receive(destination + "7F01010020" + "33").Act(),
            Receive(Response, Reads()).Check());
    }

    [Fact]
    public async Task Requests_Leave_In_Pre_Operational_And_Operational_And_Not_In_Stopped()
    {
        await Run("STATES", "pre-operational",
            Up(),
            Upload(Sends(Request)).Act(),
            Receive(Response, Reads()).Check());
        await Run("STATES", "operational",
            Up(),
            Nmt(Start, Enters(Node.Operational)),
            Upload(Sends(Request)).Act(),
            Receive(Response, Reads()).Check());
        await Run("STATES", "stopped",
            Up(),
            Nmt(Stop, Enters(Node.Stopped)),
            Upload(Ends(Node.Transfer.Unavailable)).Act(),
            Download("EFBEADDE", U32, Ends(Node.Transfer.Unavailable)).Act(),
            // Back in a state with the service the next request leaves. The refused ones took
            // no session-ID.
            Nmt(Start, Enters(Node.Operational)).Check(),
            Upload(Sends(Request)).Check());
    }

    [Fact]
    public async Task In_Initialization_No_Request_Leaves()
    {
        await Run("INITIALIZATION", "boot-up-not-transmitted",
            Bus(confirms: false),
            On(new Node.Unconfirmed(0x700u + Id, "00")),
            Upload(Ends(Node.Transfer.Unavailable)).Act(),
            Download("EFBEADDE", U32, Ends(Node.Transfer.Unavailable)).Act());
    }

    [Fact]
    public async Task A_Request_Is_A_CAN_FD_Frame_In_Base_Format_And_Only_Such_A_Frame_Is_A_Response()
    {
        await Run("FRAME", "with-bit-rate-switching", new CanOpenFdNodeOptions { BitRateSwitch = true },
            On(new Node.Wire(0x700u + Id, "00", Node.FdBrs), Enters(Node.PreOperational)),
            Upload(Sends(Request, Node.FdBrs)).Act(),
            // The client's abort too.
            Receive("0A2101010020", Sends("057F01010020" + "13", Node.FdBrs), AbortedByClient(0x13)).Act());
        foreach (string format in new[] { Node.Classic, Node.FdExtended })
        {
            await Run("FRAME", $"response-{format.Replace(' ', '-')}",
                Up(),
                Upload(Sends(Request)),
                new Step(new Node.Frame(Responses, "0A7F01010020" + "33", format)).Act(),
                new Step(new Node.Frame(Responses, "0A310101", format)).Act(),
                Receive(Response, Reads()).Check());
        }
        await Run("FRAME", "response-with-bit-rate-switching",
            Up(),
            Upload(Sends(Request)),
            new Step(new Node.Frame(Responses, Response, Node.FdBrs), Reads()).Act());
        // Six bytes for an upload request, and the next length a CAN FD frame has for a download:
        // eight without data, twelve up to four bytes, then 16, 20, 24, 32, 48 and 64.
        foreach (var (bytes, length) in new[] { (0, 8), (1, 12), (4, 12), (5, 16), (8, 16), (9, 20), (13, 24), (17, 32), (25, 48), (41, 64), (56, 64) })
        {
            string protocol = $"0501010100200F{bytes:X2}{Hex(bytes)}";
            await Run("FRAME", $"download-request-of-{bytes}-bytes",
                Up(),
                Download(Hex(bytes), 0x0F, Sends(protocol + new string('0', length * 2 - protocol.Length))).Act());
        }
    }

    // ---- What the text leaves open ----

    [Theory]
    [InlineData(Id)]
    [InlineData(0x00)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public async Task A_Server_That_Is_No_Other_Device_Is_Refused(byte server)
    {
        await Run("P-SERVER", $"node-{server:X2}h",
            Up(),
            new Step(new Node.Upload(server, Index, Sub), Ends(Node.Transfer.Refused, server)).Act(),
            new Step(new Node.Download(server, Index, Sub, "AB"), Ends(Node.Transfer.Refused, server)).Act(),
            // And took no session-ID.
            Upload(Sends(Request)).Check());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_Time_Out_Of_Zero_Or_Below_Is_Refused(int timeout)
    {
        await Run("P-TIMEOUT.RANGE", $"{timeout}-ms",
            Up(),
            new Step(new Node.Upload(Server, Index, Sub, Timeout: timeout), Ends(Node.Transfer.Refused)).Act(),
            new Step(new Node.Download(Server, Index, Sub, "AB", Timeout: timeout), Ends(Node.Transfer.Refused)).Act());
    }

    [Fact]
    public async Task The_Devices_Own_Frames_Handed_Back_By_The_Bus_Are_Neither_Request_Nor_Response()
    {
        await Run("P-OWN-ID", "a-bus-that-echoes",
            new Step(new Node.Entry(Index, Sub, U32, "rw", "78563412")),
            Up(),
            Bus(confirms: true, echoes: true),
            // The request comes back on 600h + the device's own node-ID, and nothing follows.
            Upload(Sends(Request)).Act(),
            // A frame on 580h + the device's own node-ID under that session-ID is no response.
            new Step(new Node.Frame(0x580u + Id, "0A3101010020" + "0704" + "11111111")).Act(),
            new Step(new Node.Frame(0x580u + Id, "0A7F01010020" + "33")).Act(),
            Receive(Response, Reads()).Check());
    }

    [Fact]
    public async Task A_Response_Of_Another_Device_On_The_Same_Bus_Service_Is_Taken()
    {
        await Run("P-ECHO", "upload",
            Up(),
            Upload(Sends(Request)),
            new Step(new Node.Frame(Responses, Response, Echo: true), Reads()).Act());
    }
}
