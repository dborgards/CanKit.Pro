using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-006. Vectors for the segmented transfers of the cia1301.usdo.client register. The
// device has node-ID 0Ah and is the USDO client; the script is the application that requests
// transfers, and the bus with a USDO server of node-ID 05h. The frames are written out from
// Figures 22, 23, 26 and 28 of CiA 1301 v1.1.0. The first request of a device carries the
// session-ID 01h, and each further transfer the next. Time is the script's.
public class Cia1301UsdoClientSegmentedReplayTests
{
    private const byte Id = 0x0A, Server = 0x05;
    private const byte Stop = 0x02;
    private const uint Requests = 0x600u + Id, Responses = 0x580u + Server;

    private const ushort Index = 0x2000;
    private const byte Sub = 0x01, Octets = 0x0A;
    private const uint Unknown = 0xFFFF_FFFF;

    // The upload of 2000h sub-index 01h under session-ID 01h.
    private const string Request = "051101010020";

    private static Task Run(string rule, string vector, params Step[] steps) => Run(rule, vector, null, steps);

    private static Task Run(string rule, string vector, CanOpenFdNodeOptions? options, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.UsdoClient, rule, vector, () => new Node(Id, options), steps);

    // Switched on and in pre-operational.
    private static Step Up() =>
        new(new Node.PowerOn(), new Node.Wire(0x700u + Id, "00"), new Node.State(Node.PreOperational));

    private static Step Upload(params Node.Observation[] seen) => new(new Node.Upload(Server, Index, Sub), seen);

    private static Step Download(string data, params Node.Observation[] seen) => new(new Node.Download(Server, Index, Sub, data, Octets), seen);

    // What the client hands to the bus.
    private static Node.Observation Sends(string data) => new Node.Wire(Requests, data);

    // A frame of the server.
    private static Step Receive(string data, params Node.Observation[] seen) => new(new Node.Frame(Responses, data), seen);

    private static Node.Observation Ends(string outcome, ushort index = Index, byte sub = Sub) => new Node.Transfer(Server, index, sub, outcome);

    private static Node.Observation Reads(string data, byte type = Octets) => Ends(Node.Transfer.Read(type, data));

    private static Node.Observation AbortedByClient(byte code) => Ends(Node.Transfer.AbortedBy("client", code));

    private static Step Wait(int milliseconds, params Node.Observation[] seen) => new(new Node.Advance(milliseconds), seen);

    // A value of so many bytes, none of them equal to its neighbours.
    private static string Bytes(int count, int seed = 1) =>
        string.Concat(Enumerable.Range(0, count).Select(i => $"{(byte)(i * 7 + seed):X2}"));

    // The bytes of a value that its segment of this number carries.
    private static string Cut(string value, int segment) =>
        value.Substring(segment * 120, Math.Min(120, value.Length - segment * 120));

    // As many 00h as bring the data field to a length a CAN FD frame can have.
    private static string Padded(string data)
    {
        int bytes = data.Length / 2;
        int length = bytes <= 8 ? bytes : bytes <= 24 ? (bytes + 3) / 4 * 4 : bytes <= 32 ? 32 : bytes <= 48 ? 48 : 64;
        return data + new string('0', (length - bytes) * 2);
    }

    private static string Mux(ushort index = Index, byte sub = Sub) => $"{sub:X2}{(byte)index:X2}{(byte)(index >> 8):X2}";

    private static string Size(uint size) => $"{(byte)size:X2}{(byte)(size >> 8):X2}{(byte)(size >> 16):X2}{(byte)(size >> 24):X2}";

    // ---- The frames of a segmented upload: what the server sends, and what the client asks ----

    private static string First(uint size, byte sid = 0x01, byte type = Octets, ushort index = Index, byte sub = Sub) =>
        $"{Id:X2}32{sid:X2}{Mux(index, sub)}{type:X2}00{Size(size)}";

    private static string Next(int counter, byte sid = 0x01) => $"{Server:X2}13{sid:X2}{(byte)counter:X2}";

    private static string Part(int counter, string data, byte sid = 0x01) => $"{Id:X2}33{sid:X2}{(byte)counter:X2}{data}";

    private static string Rest(string data, byte sid = 0x01) => Padded($"{Id:X2}34{sid:X2}{data.Length / 2:X2}{data}");

    // ---- The frames of a segmented download: what the client sends, and what the server confirms ----

    private static string Begin(uint size, byte sid = 0x01, byte type = Octets, ushort index = Index, byte sub = Sub) =>
        $"{Server:X2}02{sid:X2}{Mux(index, sub)}{type:X2}00{Size(size)}";

    private static string Begun(byte sid = 0x01, ushort index = Index, byte sub = Sub) => $"{Id:X2}22{sid:X2}{Mux(index, sub)}";

    private static string Put(int counter, string data, byte sid = 0x01) => $"{Server:X2}03{sid:X2}{(byte)counter:X2}{data}";

    private static string Got(int counter, byte sid = 0x01) => $"{Id:X2}23{sid:X2}{(byte)counter:X2}";

    private static string End(string data, byte sid = 0x01) => Padded($"{Server:X2}04{sid:X2}{data.Length / 2:X2}{data}");

    private static string Done(byte sid = 0x01) => $"{Id:X2}24{sid:X2}";

    // The abort of the client, and the one of the server.
    private static string Gives(byte code, byte sid = 0x01) => $"{Server:X2}7F{sid:X2}{Mux()}{code:X2}";

    private static string Refuses(byte code, byte sid = 0x01) => $"{Id:X2}7F{sid:X2}{Mux()}{code:X2}";

    // An upload requested and answered in segments, up to the request for its first segment.
    private static Step[] Uploading(uint size) => [Up(), Upload(Sends(Request)), Receive(First(size), Sends(Next(0)))];

    // A download requested and confirmed, up to its first segment on the bus.
    private static Step[] Downloading(string value) =>
    [
        Up(),
        Download(value, Sends(Begin((uint)(value.Length / 2)))),
        Receive(Begun(), Sends(value.Length > 120 ? Put(0, Cut(value, 0)) : End(value))),
    ];

    // ---- Upload ----

    [Theory]
    [InlineData(130)]
    [InlineData(120)]
    [InlineData(61)]
    [InlineData(57)]
    public async Task An_Upload_The_Server_Answers_In_Segments_Is_Requested_Segment_By_Segment(int size)
    {
        string value = Bytes(size);
        int segments = (size + 59) / 60;
        var steps = new List<Step> { Up(), Upload(Sends(Request)).Act(), Receive(First((uint)size), Sends(Next(0))).Act() };
        for (int segment = 0; segment < segments - 1; segment++)
            steps.Add(Receive(Part(segment, Cut(value, segment)), Sends(Next(segment + 1))).Act());
        steps.Add(Receive(Rest(Cut(value, segments - 1)), Reads(value)).Act());
        // Over: what the server still sends under the session-ID is nobody's.
        steps.Add(Receive(Rest("AA")).Check());
        steps.Add(Wait(60_000).Check());
        await Run("SEG.UPLOAD", $"{size}-bytes", [.. steps]);
    }

    [Fact]
    public async Task A_Segmented_Upload_Ends_With_The_Data_Type_The_Server_Indicated()
    {
        string value = Bytes(70);
        await Run("SEG.UPLOAD", "visible-string",
            Up(),
            Upload(Sends(Request)).Act(),
            Receive(First(70, type: 0x09), Sends(Next(0))).Act(),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))).Act(),
            Receive(Rest(Cut(value, 1)), Reads(value, 0x09)).Act());
        await Run("SEG.UPLOAD", "no-data-type",
            Up(),
            Upload(Sends(Request)).Act(),
            Receive(First(70, type: 0x00), Sends(Next(0))).Act(),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))).Act(),
            Receive(Rest(Cut(value, 1)), Reads(value, 0x00)).Act());
    }

    [Fact]
    public async Task The_Client_Requests_Counter_0_After_255()
    {
        string value = Bytes((257 * 60) + 40);
        var steps = new List<Step> { Up(), Upload(Sends(Request)).Act(), Receive(First((257 * 60) + 40), Sends(Next(0))).Act() };
        for (int segment = 0; segment < 257; segment++)
            steps.Add(Receive(Part(segment, Cut(value, segment)), Sends(Next(segment + 1))).Act());
        steps.Add(Receive(Rest(Cut(value, 257)), Reads(value)).Act());
        await Run("SEG.UPLOAD.COUNTER", "258-segments", [.. steps]);
        // What the loop wrote: after the segment with counter 255 the client asks for counter 0.
        ((Node.Wire)steps[3 + 255].Expected[0]).Data.Should().Be($"{Server:X2}130100");
    }

    [Theory]
    [InlineData("the-first-with-1", 0, 1)]
    [InlineData("the-second-with-0", 1, 0)]
    [InlineData("the-second-with-2", 1, 2)]
    public async Task A_Segment_With_Another_Counter_Than_Requested_Is_Aborted_With_14h(string vector, int taken, int counter)
    {
        string value = Bytes(250);
        var steps = new List<Step>(Uploading(250));
        for (int segment = 0; segment < taken; segment++)
            steps.Add(Receive(Part(segment, Cut(value, segment)), Sends(Next(segment + 1))));
        steps.Add(Receive(Part(counter, Cut(value, taken)), Sends(Gives(0x14)), AbortedByClient(0x14)).Act());
        steps.Add(Receive(Part(taken, Cut(value, taken))).Check());
        await Run("SEG.UPLOAD.COUNTER", vector, [.. steps]);
    }

    [Fact]
    public async Task More_Or_Fewer_Bytes_Than_The_Server_Indicated_Are_Aborted_With_15h()
    {
        string value = Bytes(130);
        await Run("SEG.UPLOAD.SIZE", "more-with-a-segment",
        [
            .. Uploading(100),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))),
            Receive(Part(1, Cut(value, 1)), Sends(Gives(0x15)), AbortedByClient(0x15)).Act(),
        ]);
        await Run("SEG.UPLOAD.SIZE", "more-with-the-last",
        [
            .. Uploading(100),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))),
            Receive(Rest(Bytes(41)), Sends(Gives(0x15)), AbortedByClient(0x15)).Act(),
        ]);
        await Run("SEG.UPLOAD.SIZE", "fewer",
        [
            .. Uploading(100),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))),
            Receive(Rest(Bytes(39)), Sends(Gives(0x15)), AbortedByClient(0x15)).Act(),
        ]);
        await Run("SEG.UPLOAD.SIZE", "unknown",
        [
            .. Uploading(Unknown),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))).Act(),
            Receive(Rest(Bytes(5)), Reads(Cut(value, 0) + Bytes(5))).Act(),
        ]);
    }

    // ---- Download ----

    [Theory]
    [InlineData(130)]
    [InlineData(120)]
    [InlineData(61)]
    public async Task A_Download_Of_More_Than_56_Bytes_Goes_In_Segments(int size)
    {
        string value = Bytes(size);
        int segments = (size + 59) / 60;
        var steps = new List<Step> { Up(), Download(value, Sends(Begin((uint)size))).Act(), Receive(Begun(), Sends(Put(0, Cut(value, 0)))).Act() };
        for (int segment = 1; segment < segments; segment++)
        {
            string data = Cut(value, segment);
            steps.Add(Receive(Got(segment - 1), Sends(segment < segments - 1 ? Put(segment, data) : End(data))).Act());
        }
        steps.Add(Receive(Done(), Ends(Node.Transfer.Written)).Act());
        steps.Add(Receive(Done()).Check());
        steps.Add(Wait(60_000).Check());
        await Run("SEG.DOWNLOAD", $"{size}-bytes", [.. steps]);
    }

    [Fact]
    public async Task Up_To_56_Bytes_Go_In_One_Request_And_57_By_The_Segmented_Protocol()
    {
        string longest = Bytes(56), shortest = Bytes(57);
        await Run("SEG.DOWNLOAD.SHORTEST", "56",
            Up(),
            Download(longest, Sends($"{Server:X2}0101{Mux()}0A38{longest}")).Act(),
            Receive($"{Id:X2}2101{Mux()}", Ends(Node.Transfer.Written)).Act());
        await Run("SEG.DOWNLOAD.SHORTEST", "57",
            Up(),
            Download(shortest, Sends(Begin(57))).Act(),
            Receive(Begun(), Sends(End(shortest))).Act(),
            Receive(Done(), Ends(Node.Transfer.Written)).Act());
    }

    [Fact]
    public async Task A_Download_Without_A_Data_Type_Indicates_None()
    {
        string value = Bytes(57);
        await Run("SEG.DOWNLOAD", "no-data-type",
            Up(),
            new Step(new Node.Download(Server, Index, Sub, value), Sends(Begin(57, type: 0x00))).Act());
    }

    [Fact]
    public async Task The_Segment_After_The_One_With_Counter_255_Has_Counter_0()
    {
        string value = Bytes((257 * 60) + 40);
        var steps = new List<Step>(Downloading(value));
        for (int segment = 1; segment < 257; segment++)
            steps.Add(Receive(Got(segment - 1), Sends(Put(segment, Cut(value, segment)))).Act());
        steps.Add(Receive(Got(256), Sends(End(Cut(value, 257)))).Act());
        steps.Add(Receive(Done(), Ends(Node.Transfer.Written)).Act());
        await Run("SEG.DOWNLOAD.COUNTER", "258-segments", [.. steps]);
        ((Node.Wire)steps[2 + 256].Expected[0]).Data.Should().StartWith($"{Server:X2}030100");
        ((Node.Frame)steps[2 + 257].Input).Data.Should().Be($"{Id:X2}230100");
    }

    [Theory]
    [InlineData("the-first-with-1", 0, 1)]
    [InlineData("the-second-with-0", 1, 0)]
    [InlineData("the-second-with-2", 1, 2)]
    public async Task A_Confirmation_With_Another_Counter_Than_The_Segment_Is_Aborted_With_14h(string vector, int confirmed, int counter)
    {
        string value = Bytes(250);
        var steps = new List<Step>(Downloading(value));
        for (int segment = 1; segment <= confirmed; segment++)
            steps.Add(Receive(Got(segment - 1), Sends(Put(segment, Cut(value, segment)))));
        steps.Add(Receive(Got(counter), Sends(Gives(0x14)), AbortedByClient(0x14)).Act());
        steps.Add(Receive(Got(confirmed)).Check());
        await Run("SEG.DOWNLOAD.COUNTER", vector, [.. steps]);
    }

    // ---- How a segmented transfer ends otherwise ----

    [Fact]
    public async Task The_Abort_Of_The_Server_Ends_A_Segmented_Transfer_At_Any_Stage()
    {
        string value = Bytes(130);
        await Run("SEG.ABORT", "upload-after-a-segment",
        [
            .. Uploading(130),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))),
            Receive(Refuses(0x12), Ends(Node.Transfer.AbortedBy("server", 0x12))).Act(),
            Receive(Part(1, Cut(value, 1))).Check(),
            Wait(60_000).Check(),
        ]);
        await Run("SEG.ABORT", "download-at-its-initial-request",
            Up(),
            Download(value, Sends(Begin(130))),
            Receive(Refuses(0x32), Ends(Node.Transfer.AbortedBy("server", 0x32))).Act(),
            Receive(Begun()).Check(),
            Wait(60_000).Check());
        await Run("SEG.ABORT", "download-after-a-segment",
        [
            .. Downloading(value),
            Receive(Refuses(0x14), Ends(Node.Transfer.AbortedBy("server", 0x14))).Act(),
            Receive(Got(0)).Check(),
        ]);
        await Run("SEG.ABORT", "download-at-its-last-segment",
        [
            .. Downloading(Bytes(57)),
            Receive(Refuses(0x15), Ends(Node.Transfer.AbortedBy("server", 0x15))).Act(),
            Receive(Done()).Check(),
        ]);
    }

    [Fact]
    public async Task Each_Request_Of_A_Segmented_Transfer_Has_The_Time_Out_For_Itself()
    {
        string value = Bytes(250);
        await Run("SEG.TIMEOUT", "upload",
            Up(),
            Upload(Sends(Request)),
            Wait(999).Act(),
            Receive(First(250), Sends(Next(0))).Act(),
            Wait(999).Act(),
            Receive(Part(0, Cut(value, 0)), Sends(Next(1))).Act(),
            Wait(999).Act(),
            Receive(Part(1, Cut(value, 1)), Sends(Next(2))).Act(),
            Wait(999).Act(),
            Wait(1, Sends(Gives(0x12)), Ends(Node.Transfer.TimedOut)).Act(),
            Receive(Part(2, Cut(value, 2))).Check());
        await Run("SEG.TIMEOUT", "download",
            Up(),
            Download(value, Sends(Begin(250))),
            Wait(999).Act(),
            Receive(Begun(), Sends(Put(0, Cut(value, 0)))).Act(),
            Wait(999).Act(),
            Receive(Got(0), Sends(Put(1, Cut(value, 1)))).Act(),
            Wait(999).Act(),
            Wait(1, Sends(Gives(0x12)), Ends(Node.Transfer.TimedOut)).Act(),
            Receive(Got(1)).Check());
    }

    [Fact]
    public async Task Two_Segmented_Transfers_With_One_Server_Go_On_Under_Their_Session_Ids()
    {
        string read = Bytes(70, 1), written = Bytes(70, 2);
        await Run("SEG.SESSIONS", "an-upload-and-a-download",
            Up(),
            Upload(Sends(Request)).Act(),
            new Step(new Node.Download(Server, 0x2001, 0x02, written, Octets), Sends(Begin(70, 0x02, index: 0x2001, sub: 0x02))).Act(),
            Receive(Begun(0x02, 0x2001, 0x02), Sends(Put(0, Cut(written, 0), 0x02))).Act(),
            Receive(First(70), Sends(Next(0))).Act(),
            Receive(Got(0, 0x02), Sends(End(Cut(written, 1), 0x02))).Act(),
            Receive(Part(0, Cut(read, 0)), Sends(Next(1))).Act(),
            Receive(Done(0x02), Ends(Node.Transfer.Written, 0x2001, 0x02)).Act(),
            Receive(Rest(Cut(read, 1)), Reads(read)).Act());
    }

    // ---- What the device decides ----

    [Fact]
    public async Task A_Segmented_Transfer_The_Client_Gives_Up_Is_Aborted_Towards_The_Server()
    {
        string value = Bytes(130);
        await Run("P-SEG.GIVEN-UP", "an-upload-the-application-cancels",
        [
            .. Uploading(130),
            new Step(new Node.Cancel(), Sends(Gives(0x10)), Ends(Node.Transfer.Cancelled)).Act(),
            Receive(Part(0, Cut(value, 0))).Check(),
            Wait(60_000).Check(),
        ]);
        await Run("P-SEG.GIVEN-UP", "a-download-the-application-cancels",
        [
            .. Downloading(value),
            new Step(new Node.Cancel(), Sends(Gives(0x10)), Ends(Node.Transfer.Cancelled)).Act(),
            Receive(Got(0)).Check(),
            Wait(60_000).Check(),
        ]);
        // The server may have begun the transfer with the initial request it did not confirm in time.
        await Run("P-SEG.GIVEN-UP", "a-download-whose-initial-request-times-out",
            Up(),
            Download(value, Sends(Begin(130))),
            Wait(1000, Sends(Gives(0x12)), Ends(Node.Transfer.TimedOut)).Act(),
            Receive(Begun()).Check());
        await Run("P-SEG.GIVEN-UP", "a-download-cancelled-at-its-initial-request",
            Up(),
            Download(value, Sends(Begin(130))),
            new Step(new Node.Cancel(), Sends(Gives(0x10)), Ends(Node.Transfer.Cancelled)).Act(),
            Receive(Begun()).Check());
        // An upload is not known to be segmented before its first response, and is given up in silence.
        await Run("P-SEG.GIVEN-UP", "an-upload-before-its-first-response",
            Up(),
            Upload(Sends(Request)),
            Wait(1000, Ends(Node.Transfer.TimedOut)).Act(),
            Receive(First(130)).Check());
    }

    [Theory]
    [InlineData("an-expedited-response-for-a-segment", "0A3101" + "010020" + "0A01AA000000")]
    [InlineData("the-first-response-again", "0A3201" + "010020" + "0A0082000000")]
    [InlineData("a-confirmation-of-a-download-segment", "0A230100")]
    [InlineData("the-end-of-a-download", "0A2401")]
    [InlineData("a-reserved-one", "0A350100")]
    public async Task A_Response_That_Is_Not_A_Segment_Of_The_Upload_Is_Aborted_With_13h(string vector, string response)
    {
        await Run("P-SEG.CS", "upload-" + vector,
        [
            .. Uploading(130),
            Receive(response, Sends(Gives(0x13)), AbortedByClient(0x13)).Act(),
        ]);
    }

    [Theory]
    [InlineData("a-segment-before-the-first-response", "0A330100")]
    [InlineData("a-last-segment-before-the-first-response", "0A340101AA")]
    public async Task A_Segment_Before_The_Server_Said_That_It_Answers_In_Segments_Is_Aborted_With_13h(string vector, string response)
    {
        await Run("P-SEG.CS", "upload-" + vector,
            Up(),
            Upload(Sends(Request)),
            Receive(response, Sends(Gives(0x13)), AbortedByClient(0x13)).Act());
    }

    [Fact]
    public async Task A_Response_That_Is_Not_The_Next_Of_The_Download_Is_Aborted_With_13h()
    {
        string value = Bytes(130);
        await Run("P-SEG.CS", "download-an-expedited-confirmation-of-the-initial-request",
            Up(),
            Download(value, Sends(Begin(130))),
            Receive($"{Id:X2}2101{Mux()}", Sends(Gives(0x13)), AbortedByClient(0x13)).Act());
        await Run("P-SEG.CS", "download-the-initial-confirmation-again",
        [
            .. Downloading(value),
            Receive(Begun(), Sends(Gives(0x13)), AbortedByClient(0x13)).Act(),
        ]);
        await Run("P-SEG.CS", "download-the-end-for-a-segment",
        [
            .. Downloading(value),
            Receive(Done(), Sends(Gives(0x13)), AbortedByClient(0x13)).Act(),
        ]);
        await Run("P-SEG.CS", "download-a-segment-confirmation-for-the-last",
        [
            .. Downloading(Bytes(57)),
            Receive(Got(0), Sends(Gives(0x13)), AbortedByClient(0x13)).Act(),
        ]);
        await Run("P-SEG.CS", "download-a-segment-of-an-upload",
        [
            .. Downloading(value),
            Receive(Part(0, Bytes(60)), Sends(Gives(0x13)), AbortedByClient(0x13)).Act(),
        ]);
    }

    [Fact]
    public async Task A_Part_In_A_Frame_Of_The_Wrong_Length_Is_Aborted_With_1Eh()
    {
        await Run("P-SEG.LENGTH", "a-first-response-without-its-size",
            Up(),
            Upload(Sends(Request)),
            Receive($"{Id:X2}3201{Mux()}0A00", Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act());
        await Run("P-SEG.LENGTH", "a-first-response-without-its-multiplexer",
            Up(),
            Upload(Sends(Request)),
            Receive($"{Id:X2}3201", Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act());
        await Run("P-SEG.LENGTH", "a-segment-of-44-bytes",
        [
            .. Uploading(130),
            Receive(Part(0, Bytes(44)), Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act(),
        ]);
        await Run("P-SEG.LENGTH", "a-segment-without-its-counter",
        [
            .. Uploading(130),
            Receive($"{Id:X2}3301", Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act(),
        ]);
        await Run("P-SEG.LENGTH", "a-last-segment-without-its-size",
        [
            .. Uploading(130),
            Receive($"{Id:X2}3401", Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act(),
        ]);
        await Run("P-SEG.LENGTH", "a-confirmation-without-its-counter",
        [
            .. Downloading(Bytes(130)),
            Receive($"{Id:X2}2301", Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act(),
        ]);
        await Run("P-SEG.LENGTH", "an-initial-confirmation-without-its-multiplexer",
            Up(),
            Download(Bytes(130), Sends(Begin(130))),
            Receive($"{Id:X2}2201", Sends(Gives(0x1E)), AbortedByClient(0x1E)).Act());
    }

    [Fact]
    public async Task A_First_Response_Or_An_Initial_Confirmation_For_Another_Multiplexer_Is_Aborted_With_1Fh()
    {
        await Run("ABORT.MULTIPLEXER", "segmented-upload",
            Up(),
            Upload(Sends(Request)),
            Receive(First(130, sub: 0x02), Sends(Gives(0x1F)), AbortedByClient(0x1F)).Act());
        await Run("ABORT.MULTIPLEXER", "segmented-download",
            Up(),
            Download(Bytes(130), Sends(Begin(130))),
            Receive(Begun(index: 0x2001), Sends(Gives(0x1F)), AbortedByClient(0x1F)).Act());
    }

    [Theory]
    [InlineData("size-0", "0A340100")]
    [InlineData("size-61", "0A34013D" + "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("more-than-its-frame-holds", "0A34010A" + "0102030405060708")]
    [InlineData("fewer-than-its-frame-was-made-for", "0A34010A" + "0102030405060708090A" + "00000000000000000000")]
    public async Task A_Last_Segment_Whose_Size_Does_Not_Agree_With_Its_Frame_Is_Aborted_With_11h(string vector, string frame)
    {
        await Run("P-SEG.LAST", vector,
        [
            .. Uploading(Unknown),
            Receive(frame, Sends(Gives(0x11)), AbortedByClient(0x11)).Act(),
        ]);
    }

    [Fact]
    public async Task An_Upload_Of_More_Bytes_Than_The_Device_Takes_Is_Aborted_With_16h()
    {
        var options = new CanOpenFdNodeOptions { MaxUsdoTransferBytes = 100 };
        await Run("P-SEG.MEMORY", "indicated", options,
            Up(),
            Upload(Sends(Request)),
            Receive(First(101), Sends(Gives(0x16)), AbortedByClient(0x16)).Act());
        await Run("P-SEG.MEMORY", "the-limit-itself", options,
            Up(),
            Upload(Sends(Request)),
            Receive(First(100), Sends(Next(0))).Act(),
            Receive(Part(0, Bytes(60)), Sends(Next(1))).Act(),
            Receive(Rest(Bytes(40)), Reads(Bytes(60) + Bytes(40))).Act());
        await Run("P-SEG.MEMORY", "of-unknown-size-with-a-segment", options,
            Up(),
            Upload(Sends(Request)),
            Receive(First(Unknown), Sends(Next(0))),
            Receive(Part(0, Bytes(60)), Sends(Next(1))),
            Receive(Part(1, Bytes(60)), Sends(Gives(0x16)), AbortedByClient(0x16)).Act());
        await Run("P-SEG.MEMORY", "of-unknown-size-with-the-last", options,
            Up(),
            Upload(Sends(Request)),
            Receive(First(Unknown), Sends(Next(0))),
            Receive(Part(0, Bytes(60)), Sends(Next(1))),
            Receive(Rest(Bytes(41)), Sends(Gives(0x16)), AbortedByClient(0x16)).Act());
    }

    [Fact]
    public async Task A_Segmented_Transfer_Ends_With_The_Service_And_Without_An_Abort()
    {
        await Run("P-SEG.LEFT", "stopped",
        [
            .. Uploading(130),
            new Step(new Node.Frame(0x000, $"{Stop:X2}{Id:X2}"), new Node.State(Node.Stopped), Ends(Node.Transfer.Unavailable)).Act(),
            Receive(Part(0, Bytes(60))).Check(),
            Wait(60_000).Check(),
        ]);
    }

    [Fact]
    public async Task A_Segment_Request_The_Bus_Does_Not_Confirm_Ends_The_Transfer()
    {
        await Run("P-UNCONFIRMED", "a-segment-request",
            Up(),
            Upload(Sends(Request)),
            new Step(new Node.Bus(Confirms: false)),
            Receive(First(130), new Node.Unconfirmed(Requests, Next(0)), Ends(Node.Transfer.NotTransmitted)).Act(),
            Receive(Part(0, Bytes(60))).Check(),
            Wait(60_000).Check());
    }

    [Fact]
    public async Task A_Segment_Faster_Than_The_Confirmation_Of_Its_Request_Waits_For_It()
    {
        string value = Bytes(130);
        await Run("P-FAST", "a-segment-before-the-confirmation-of-its-request",
            Up(),
            Upload(Sends(Request)),
            new Step(new Node.Bus(Confirms: true, Defers: true)),
            Receive(First(130), new Node.Handed(Requests, Next(0))),
            Receive(Part(0, Cut(value, 0))).Act(),
            new Step(new Node.Confirm(), Sends(Next(0)), new Node.Handed(Requests, Next(1))).Act(),
            new Step(new Node.Confirm(), Sends(Next(1))).Check());
    }
}
