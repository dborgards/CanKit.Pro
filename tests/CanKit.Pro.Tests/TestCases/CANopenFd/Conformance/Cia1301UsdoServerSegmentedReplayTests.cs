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

// FR-COFD-005. Vectors for the segmented transfers of the cia1301.usdo.server register. The
// device has node-ID 0Ah and is the USDO server; the script is the bus around it, with a USDO
// client of node-ID 05h unless a vector says otherwise, and the application that fills the
// object dictionary. The frames are written out from Figures 22, 23 and 28 of CiA 1301 v1.1.0:
// destination, command specifier, session-ID, then the multiplexer with data type and size in
// the first frame of a transfer, and the counter or the size of the last segment in the others.
public class Cia1301UsdoServerSegmentedReplayTests
{
    private const byte Id = 0x0A, Client = 0x05, Other = 0x01;
    private const byte Start = 0x01, Stop = 0x02;
    private const uint Responses = 0x580u + Id;

    // The data element most vectors use: 2001h sub-index 01h, an OCTET_STRING.
    private const ushort Index = 0x2001;
    private const byte Sub = 0x01, Octets = 0x0A, U32 = 0x07;
    private const byte Sid = 0x07;
    private const uint Unknown = 0xFFFF_FFFF;

    private static Task Run(string rule, string vector, params Step[] steps) => Run(rule, vector, null, steps);

    private static Task Run(string rule, string vector, CanOpenFdNodeOptions? options, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.UsdoServer, rule, vector, () => new Node(Id, options), steps);

    // Switched on and in pre-operational.
    private static Step Up() =>
        new(new Node.PowerOn(), new Node.Wire(0x700u + Id, "00"), new Node.State(Node.PreOperational));

    private static Step Nmt(byte commandSpecifier, string enters) => new(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}"), new Node.State(enters));

    private static Step Element(string value, string access = "rw", byte type = Octets, ushort index = Index, byte sub = Sub) =>
        new(new Node.Entry(index, sub, type, access, value));

    // A frame of a client. The data field as it is on the bus.
    private static Step Receive(string data, params Node.Observation[] seen) => From(Client, data, seen);

    private static Step From(byte client, string data, params Node.Observation[] seen) => new(new Node.Frame(0x600u + client, data), seen);

    // What the server hands to the bus.
    private static Node.Observation Sends(string data) => new Node.Wire(Responses, data);

    private static Step Look(string value, ushort index = Index, byte sub = Sub) => new(new Node.Look(index, sub), new Node.Holds(index, sub, value));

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

    private static string Mux(ushort index, byte sub) => $"{sub:X2}{(byte)index:X2}{(byte)(index >> 8):X2}";

    private static string Size(uint size) => $"{(byte)size:X2}{(byte)(size >> 8):X2}{(byte)(size >> 16):X2}{(byte)(size >> 24):X2}";

    // ---- The frames of a segmented upload ----

    private static string Ask(byte sid = Sid, ushort index = Index, byte sub = Sub) => $"{Id:X2}11{sid:X2}{Mux(index, sub)}";

    private static string First(int size, byte sid = Sid, byte type = Octets, ushort index = Index, byte sub = Sub, byte client = Client) =>
        $"{client:X2}32{sid:X2}{Mux(index, sub)}{type:X2}00{Size((uint)size)}";

    private static string Next(int counter, byte sid = Sid) => $"{Id:X2}13{sid:X2}{(byte)counter:X2}";

    private static string Part(int counter, string data, byte sid = Sid, byte client = Client) => $"{client:X2}33{sid:X2}{(byte)counter:X2}{data}";

    private static string Rest(string data, byte sid = Sid, byte client = Client) => Padded($"{client:X2}34{sid:X2}{data.Length / 2:X2}{data}");

    // ---- The frames of a segmented download ----

    private static string Begin(uint size, byte sid = Sid, byte type = Octets, ushort index = Index, byte sub = Sub) =>
        $"{Id:X2}02{sid:X2}{Mux(index, sub)}{type:X2}00{Size(size)}";

    private static string Begun(byte sid = Sid, ushort index = Index, byte sub = Sub, byte client = Client) => $"{client:X2}22{sid:X2}{Mux(index, sub)}";

    private static string Put(int counter, string data, byte sid = Sid) => $"{Id:X2}03{sid:X2}{(byte)counter:X2}{data}";

    private static string Got(int counter, byte sid = Sid, byte client = Client) => $"{client:X2}23{sid:X2}{(byte)counter:X2}";

    private static string End(string data, byte sid = Sid) => Padded($"{Id:X2}04{sid:X2}{data.Length / 2:X2}{data}");

    private static string Done(byte sid = Sid, byte client = Client) => $"{client:X2}24{sid:X2}";

    private static string Abort(byte code, byte sid = Sid, ushort index = Index, byte sub = Sub, byte client = Client) =>
        $"{client:X2}7F{sid:X2}{Mux(index, sub)}{code:X2}";

    // The abort of a server that cannot tell index and sub-index.
    private static string Nowhere(byte code, byte sid = Sid, byte client = Client) => Abort(code, sid, 0, 0, client);

    // The steps of an upload from the segment of this number to its end.
    private static IEnumerable<Step> Upload(string value, int from = 0, byte sid = Sid, byte client = Client)
    {
        int segments = (value.Length / 2 + 59) / 60;
        for (int segment = from; segment < segments; segment++)
        {
            string data = Cut(value, segment);
            yield return From(client, Next(segment, sid),
                Sends(segment < segments - 1 ? Part(segment, data, sid, client) : Rest(data, sid, client))).Act();
        }
    }

    // ---- Upload ----

    [Theory]
    [InlineData(130)]
    [InlineData(120)]
    [InlineData(61)]
    public async Task A_Long_Value_Is_Uploaded_In_Segments_Of_60_Bytes_And_A_Last_One(int size)
    {
        string value = Bytes(size);
        await Run("SEG.UPLOAD", $"{size}-bytes",
        [
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(size))).Act(),
            .. Upload(value),
            // The transfer is over with its last segment.
            Receive(Next((size + 59) / 60), Sends(Nowhere(0x21))).Check(),
        ]);
    }

    [Fact]
    public async Task The_First_Response_Indicates_The_Data_Type_Of_The_Data_Element()
    {
        string text = Bytes(70);
        await Run("SEG.UPLOAD", "visible-string",
        [
            Element(text, "ro", type: 0x09),
            Up(),
            Receive(Ask(), Sends(First(70, type: 0x09))).Act(),
            .. Upload(text),
        ]);
    }

    [Fact]
    public async Task Up_To_56_Bytes_Go_In_One_Response_And_57_In_Segments()
    {
        string longest = Bytes(56), shortest = Bytes(57);
        await Run("SEG.UPLOAD.SHORTEST", "56-and-57",
            Element(longest, "ro"),
            Element(shortest, "ro", sub: 0x02),
            Up(),
            Receive(Ask(), Sends($"0531{Sid:X2}{Mux(Index, Sub)}0A38{longest}")).Act(),
            Receive(Ask(sub: 0x02), Sends(First(57, sub: 0x02))).Act(),
            Receive(Next(0), Sends(Rest(shortest))).Act());
    }

    [Fact]
    public async Task The_Counter_Begins_With_0_And_Is_0_Again_After_255()
    {
        // 257 segments of 60 bytes and one of 40.
        string value = Bytes((257 * 60) + 40);
        var steps = new List<Step> { Element(value, "ro"), Up(), Receive(Ask(), Sends(First((257 * 60) + 40))).Act() };
        steps.AddRange(Upload(value));
        await Run("SEG.UPLOAD.COUNTER", "258-segments", [.. steps]);
        // What the helper wrote: the segment after the one with counter 255 has counter 0.
        ((Node.Frame)steps[3 + 256].Input).Data.Should().Be(Next(0));
        ((Node.Frame)steps[3 + 255].Input).Data.Should().Be($"{Id:X2}13{Sid:X2}FF");
    }

    [Theory]
    [InlineData("the-first-with-1", 0, 1)]
    [InlineData("one-again", 2, 1)]
    [InlineData("one-ahead", 1, 2)]
    [InlineData("after-the-wrap", 256, 1)]
    public async Task A_Segment_Request_Out_Of_Order_Is_Aborted_With_14h(string vector, int served, int counter)
    {
        string value = Bytes((257 * 60) + 40);
        await Run("SEG.UPLOAD.ORDER", vector,
        [
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First((257 * 60) + 40))),
            .. Upload(value).Take(served).Select(static step => new Step(step.Input, step.Expected)),
            Receive(Next(counter), Sends(Abort(0x14))).Act(),
            // Over: the segment that would have been the next finds no transfer.
            Receive(Next(served), Sends(Nowhere(0x21))).Check(),
        ]);
    }

    // ---- Download ----

    [Fact]
    public async Task A_Download_In_Segments_Is_Confirmed_Part_By_Part_And_Stored_With_The_Last()
    {
        string value = Bytes(130);
        await Run("SEG.DOWNLOAD", "130-bytes",
            Element("AA"),
            Up(),
            Receive(Begin(130), Sends(Begun())).Act(),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))).Act(),
            Receive(Put(1, Cut(value, 1)), Sends(Got(1))).Act(),
            Receive(End(Cut(value, 2)), Sends(Done())).Act(),
            Look(value).Check(),
            // And the transfer is over.
            Receive(End("00"), Sends(Nowhere(0x21))).Check());
        await Run("SEG.DOWNLOAD", "not-before-the-last",
            Element("AA"),
            Up(),
            Receive(Begin(130), Sends(Begun())).Act(),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))).Act(),
            Receive(Put(1, Cut(value, 1)), Sends(Got(1))).Act(),
            Look("AA").Check());
        // The last segment may fill its frame.
        string even = Bytes(120);
        await Run("SEG.DOWNLOAD", "120-bytes",
            Element("AA"),
            Up(),
            Receive(Begin(120), Sends(Begun())).Act(),
            Receive(Put(0, Cut(even, 0)), Sends(Got(0))).Act(),
            Receive(End(Cut(even, 1)), Sends(Done())).Act(),
            Look(even).Check());
    }

    [Fact]
    public async Task A_Data_Type_Indicated_With_A_Segmented_Download_Is_Verified_And_None_Is_Not()
    {
        string value = Bytes(70);
        await Run("SEG.DOWNLOAD", "no-data-type",
            Element("AA"),
            Up(),
            Receive(Begin(70, type: 0x00), Sends(Begun())).Act(),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))).Act(),
            Receive(End(Cut(value, 1)), Sends(Done())).Act(),
            Look(value).Check());
    }

    [Fact]
    public async Task A_Segmented_Download_Is_Processed_Where_An_Expedited_One_Would_Do()
    {
        await Run("SEG.DOWNLOAD.SMALL", "unsigned32",
            Element("78563412", type: U32),
            Up(),
            Receive(Begin(4, type: U32), Sends(Begun())).Act(),
            Receive(End("EFBEADDE"), Sends(Done())).Act(),
            Look("EFBEADDE").Check());
    }

    [Fact]
    public async Task The_Counter_Of_A_Download_Begins_With_0_And_Is_0_Again_After_255()
    {
        string value = Bytes((257 * 60) + 40);
        var steps = new List<Step> { Element("AA"), Up(), Receive(Begin((257 * 60) + 40), Sends(Begun())).Act() };
        for (int segment = 0; segment < 257; segment++)
            steps.Add(Receive(Put(segment, Cut(value, segment)), Sends(Got(segment))).Act());
        steps.Add(Receive(End(Cut(value, 257)), Sends(Done())).Act());
        steps.Add(Look(value).Check());
        await Run("SEG.DOWNLOAD.COUNTER", "258-segments", [.. steps]);
        ((Node.Frame)steps[3 + 256].Input).Data.Should().StartWith($"{Id:X2}03{Sid:X2}00");
    }

    [Theory]
    [InlineData("the-first-with-1", 0, 1)]
    [InlineData("the-second-with-2", 1, 2)]
    [InlineData("the-second-with-0", 1, 0)]
    [InlineData("after-the-wrap", 256, 1)]
    public async Task A_Segment_Out_Of_Order_Is_Aborted_With_14h_And_Nothing_Is_Written(string vector, int taken, int counter)
    {
        string value = Bytes((257 * 60) + 40);
        var steps = new List<Step> { Element("AA"), Up(), Receive(Begin((257 * 60) + 40), Sends(Begun())) };
        for (int segment = 0; segment < taken; segment++)
            steps.Add(Receive(Put(segment, Cut(value, segment)), Sends(Got(segment))));
        steps.Add(Receive(Put(counter, Cut(value, taken)), Sends(Abort(0x14))).Act());
        steps.Add(Look("AA").Check());
        steps.Add(Receive(Put(taken, Cut(value, taken)), Sends(Nowhere(0x21))).Check());
        await Run("SEG.DOWNLOAD.COUNTER", vector, [.. steps]);
    }

    [Fact]
    public async Task More_Or_Fewer_Bytes_Than_Indicated_Are_Aborted_With_15h()
    {
        string value = Bytes(130);
        await Run("SEG.DOWNLOAD.SIZE", "more-with-a-segment",
            Element("AA"),
            Up(),
            Receive(Begin(100), Sends(Begun())),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))),
            Receive(Put(1, Cut(value, 1)), Sends(Abort(0x15))).Act(),
            Look("AA").Check(),
            Receive(End("00"), Sends(Nowhere(0x21))).Check());
        await Run("SEG.DOWNLOAD.SIZE", "more-with-the-last",
            Element("AA"),
            Up(),
            Receive(Begin(100), Sends(Begun())),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))),
            Receive(End(Bytes(41)), Sends(Abort(0x15))).Act(),
            Look("AA").Check());
        await Run("SEG.DOWNLOAD.SIZE", "fewer",
            Element("AA"),
            Up(),
            Receive(Begin(100), Sends(Begun())),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))),
            Receive(End(Bytes(39)), Sends(Abort(0x15))).Act(),
            Look("AA").Check());
        await Run("SEG.DOWNLOAD.SIZE", "as-many",
            Element("AA"),
            Up(),
            Receive(Begin(100), Sends(Begun())),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))),
            Receive(End(Bytes(40)), Sends(Done())).Act(),
            Look(Cut(value, 0) + Bytes(40)).Check());
    }

    [Fact]
    public async Task A_Download_Of_Unknown_Size_Ends_With_What_Its_Last_Segment_Completes()
    {
        string value = Bytes(65);
        await Run("SEG.DOWNLOAD.SIZE", "unknown",
            Element("AA"),
            Up(),
            Receive(Begin(Unknown), Sends(Begun())).Act(),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))).Act(),
            Receive(End(Cut(value, 1)), Sends(Done())).Act(),
            Look(value).Check());
    }

    [Theory]
    [InlineData("no-object", 0x2005, 0x01, Octets, 70u, 0x33)]
    [InlineData("no-sub-index", 0x2001, 0x09, Octets, 70u, 0x34)]
    [InlineData("read-only", 0x2001, 0x02, Octets, 70u, 0x32)]
    [InlineData("another-data-type", 0x2001, 0x01, 0x09, 70u, 0x36)]
    [InlineData("not-the-length-of-the-data-type", 0x2001, 0x03, U32, 5u, 0x15)]
    [InlineData("a-data-type-of-fixed-length-and-the-wrong-one", 0x2001, 0x03, 0x06, 2u, 0x36)]
    public async Task What_Is_Wrong_With_A_Segmented_Download_Is_Said_At_Its_Initial_Request(
        string vector, ushort index, byte sub, byte type, uint size, byte code)
    {
        await Run("SEG.DOWNLOAD.VERIFY", vector,
            Element("AA"),
            Element("BB", "ro", sub: 0x02),
            Element("78563412", type: U32, sub: 0x03),
            Up(),
            Receive(Begin(size, type: type, index: index, sub: sub), Sends(Abort(code, index: index, sub: sub))).Act(),
            // No transfer began.
            Receive(End("00"), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check(),
            Look("78563412", sub: 0x03).Check());
    }

    [Fact]
    public async Task A_Data_Type_Of_Fixed_Length_Takes_A_Download_Of_Unknown_Size_That_Has_Its_Length()
    {
        await Run("SEG.DOWNLOAD.VERIFY", "unknown-size-of-the-right-length",
            Element("78563412", type: U32),
            Up(),
            Receive(Begin(Unknown, type: U32), Sends(Begun())).Act(),
            Receive(End("EFBEADDE"), Sends(Done())).Act(),
            Look("EFBEADDE").Check());
        // And refuses one that has not, when it is complete.
        await Run("SEG.DOWNLOAD.VERIFY", "unknown-size-of-another-length",
            Element("78563412", type: U32),
            Up(),
            Receive(Begin(Unknown, type: U32), Sends(Begun())).Act(),
            Receive(End("EFBEADDE00"), Sends(Abort(0x15))).Act(),
            Look("78563412").Check());
    }

    // ---- The abort of the client, and parts without a transfer ----

    [Theory]
    [InlineData("with-its-code", "10")]
    [InlineData("with-the-time-out", "12")]
    [InlineData("without-a-code", "")]
    public async Task An_Upload_Its_Client_Aborts_Is_Over_And_Nothing_Is_Answered(string vector, string code)
    {
        string value = Bytes(130);
        await Run("SEG.ABORT", "upload-" + vector,
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Next(0), Sends(Part(0, Cut(value, 0)))),
            Receive($"{Id:X2}7F{Sid:X2}{Mux(Index, Sub)}{code}").Act(),
            Receive(Next(1), Sends(Nowhere(0x21))).Check());
    }

    [Fact]
    public async Task A_Download_Its_Client_Aborts_Wrote_Nothing()
    {
        string value = Bytes(130);
        await Run("SEG.ABORT", "download",
            Element("AA"),
            Up(),
            Receive(Begin(130), Sends(Begun())),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))),
            Receive($"{Id:X2}7F{Sid:X2}{Mux(Index, Sub)}10").Act(),
            Receive(Put(1, Cut(value, 1)), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check());
    }

    [Fact]
    public async Task The_Abort_Of_Another_Client_Or_Under_Another_Session_Id_Ends_Nothing()
    {
        string value = Bytes(130);
        await Run("SEG.ABORT", "not-this-transfer",
        [
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            From(Other, $"{Id:X2}7F{Sid:X2}{Mux(Index, Sub)}10").Act(),
            Receive($"{Id:X2}7F08{Mux(Index, Sub)}10").Act(),
            .. Upload(value).Select(static step => new Step(step.Input, step.Expected).Check()),
        ]);
    }

    [Theory]
    [InlineData("segment-request")]
    [InlineData("segment")]
    [InlineData("last-segment")]
    public async Task A_Part_Of_A_Transfer_That_Is_Not_There_Is_Aborted_With_21h_And_No_Multiplexer(string part)
    {
        string frame = part switch
        {
            "segment-request" => Next(0),
            "segment" => Put(0, Bytes(60)),
            _ => End("AABB"),
        };
        await Run("SEG.SESSION", part,
            Element("AA"),
            Up(),
            Receive(frame, Sends(Nowhere(0x21))).Act(),
            Look("AA").Check());
    }

    [Fact]
    public async Task A_Part_Under_The_Session_Id_Of_Another_Clients_Transfer_Is_Not_Part_Of_It()
    {
        string value = Bytes(130);
        await Run("SEG.SESSION", "of-another-client",
        [
            Element(value, "ro"),
            Up(),
            From(Other, Ask(), Sends(First(130, client: Other))),
            Receive(Next(0), Sends(Nowhere(0x21))).Act(),
            .. Upload(value, client: Other).Select(static step => new Step(step.Input, step.Expected).Check()),
        ]);
    }

    // ---- Several transfers ----

    [Fact]
    public async Task Transfers_Go_On_Side_By_Side_By_Client_And_Session_Id()
    {
        string one = Bytes(70, 1), two = Bytes(70, 2), three = Bytes(70, 3);
        await Run("SEG.SESSIONS", "two-sessions-and-two-clients",
            Element(one, "ro"),
            Element(two, "ro", sub: 0x02),
            Element("AA", sub: 0x03),
            Up(),
            Receive(Ask(), Sends(First(70))).Act(),
            Receive(Ask(0x08, sub: 0x02), Sends(First(70, 0x08, sub: 0x02))).Act(),
            // The same session-ID as the first, of another client.
            From(Other, Begin(70, sub: 0x03), Sends(Begun(sub: 0x03, client: Other))).Act(),
            Receive(Next(0, 0x08), Sends(Part(0, Cut(two, 0), 0x08))).Act(),
            From(Other, Put(0, Cut(three, 0)), Sends(Got(0, client: Other))).Act(),
            Receive(Next(0), Sends(Part(0, Cut(one, 0)))).Act(),
            Receive(Next(1), Sends(Rest(Cut(one, 1)))).Act(),
            From(Other, End(Cut(three, 1)), Sends(Done(client: Other))).Act(),
            Receive(Next(1, 0x08), Sends(Rest(Cut(two, 1), 0x08))).Act(),
            Look(three, sub: 0x03).Check());
    }

    [Fact]
    public async Task An_Access_To_A_Sub_Index_A_Transfer_Has_Is_Aborted_With_20h()
    {
        string value = Bytes(130);
        await Run("PARALLEL", "an-upload-in-progress",
        [
            Element(value),
            Element("BB", sub: 0x02),
            Element("78563412", type: U32, index: 0x2000),
            Up(),
            Receive(Ask(), Sends(First(130))),
            // Another session of the client, and another client under the same session-ID.
            Receive(Ask(0x08), Sends(Abort(0x20, 0x08))).Act(),
            From(Other, Ask(), Sends(Abort(0x20, client: Other))).Act(),
            Receive($"{Id:X2}0109{Mux(Index, Sub)}0A01CC", Sends(Abort(0x20, 0x09))).Act(),
            Receive(Begin(70, 0x0A), Sends(Abort(0x20, 0x0A))).Act(),
            // Another sub-index of the data object is free, and the same sub-index of another.
            Receive(Ask(0x0B, sub: 0x02), Sends(Padded($"05310B{Mux(Index, 0x02)}0A01BB"))).Act(),
            Receive(Ask(0x0C, index: 0x2000), Sends($"05310C{Mux(0x2000, Sub)}070478563412")).Act(),
            // The transfer goes on to its end, and nothing was written under it.
            .. Upload(value).Select(static step => new Step(step.Input, step.Expected).Check()),
            Look(value).Check(),
            // Then the sub-index is free.
            Receive(Ask(0x08), Sends(First(130, 0x08))).Check(),
        ]);
        await Run("PARALLEL", "a-download-in-progress",
            Element("AA"),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive(Ask(0x08), Sends(Abort(0x20, 0x08))).Act(),
            From(Other, Begin(70), Sends(Abort(0x20, client: Other))).Act(),
            Receive(Put(0, Bytes(60)), Sends(Got(0))).Check(),
            Receive(End(Bytes(10, 9)), Sends(Done())).Check(),
            Look(Bytes(60) + Bytes(10, 9)).Check(),
            Receive(Ask(0x08), Sends(First(70, 0x08))).Check());
    }

    [Fact]
    public async Task Of_Two_Requests_For_A_Sub_Index_The_Second_Is_Refused()
    {
        // As CT_1.3.14 of CiA 1310-1 sends them: both requests, then the responses are read.
        string value = Bytes(70);
        await Run("P-PARALLEL.WHO", "two-uploads-in-a-row",
        [
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(70))).Act(),
            Receive(Ask(0x08), Sends(Abort(0x20, 0x08))).Act(),
            .. Upload(value).Select(static step => new Step(step.Input, step.Expected).Check()),
        ]);
    }

    [Fact]
    public async Task One_Transfer_More_Than_The_Device_Serves_At_Once_Is_Aborted_With_70h()
    {
        string value = Bytes(70);
        await Run("BUSY", "two-at-once", new CanOpenFdNodeOptions { MaxUsdoServerTransfers = 2 },
            Element(value, "ro"),
            Element(value, "ro", sub: 0x02),
            Element(value, sub: 0x03),
            Element("BB", sub: 0x04),
            Up(),
            Receive(Ask(), Sends(First(70))),
            Receive(Begin(70, 0x08, sub: 0x03), Sends(Begun(0x08, sub: 0x03))),
            Receive(Ask(0x09, sub: 0x02), Sends(Abort(0x70, 0x09, sub: 0x02))).Act(),
            Receive(Begin(70, 0x09, sub: 0x02), Sends(Abort(0x32, 0x09, sub: 0x02))).Act(),
            // An expedited transfer holds nothing.
            Receive(Ask(0x0A, sub: 0x04), Sends(Padded($"05310A{Mux(Index, 0x04)}0A01BB"))).Act(),
            Receive($"{Id:X2}010B{Mux(Index, 0x04)}0A01CC", Sends($"05210B{Mux(Index, 0x04)}")).Act(),
            // One ends, and there is room for the next.
            Receive(Next(0), Sends(Part(0, Cut(value, 0)))).Check(),
            Receive(Next(1), Sends(Rest(Cut(value, 1)))).Check(),
            Receive(Ask(0x09, sub: 0x02), Sends(First(70, 0x09, sub: 0x02))).Check());
    }

    [Fact]
    public async Task A_Segmented_Download_More_Than_The_Device_Serves_At_Once_Is_Aborted_With_70h()
    {
        string value = Bytes(70);
        await Run("BUSY", "one-at-once-download", new CanOpenFdNodeOptions { MaxUsdoServerTransfers = 1 },
            Element(value, "ro"),
            Element("AA", sub: 0x02),
            Up(),
            Receive(Ask(), Sends(First(70))),
            Receive(Begin(70, 0x08, sub: 0x02), Sends(Abort(0x70, 0x08, sub: 0x02))).Act(),
            Receive(Put(0, Bytes(60), 0x08), Sends(Nowhere(0x21, 0x08))).Check());
    }

    // ---- The NMT states ----

    [Fact]
    public async Task A_Transfer_Ends_With_The_Service_And_Without_An_Abort()
    {
        string value = Bytes(130);
        await Run("SEG.STATES", "upload",
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Next(0), Sends(Part(0, Cut(value, 0)))),
            Nmt(Stop, Node.Stopped).Act(),
            Nmt(Start, Node.Operational).Act(),
            Receive(Next(1), Sends(Nowhere(0x21))).Check(),
            // The time-out of the transfer that is gone does nothing either.
            Wait(60_000).Check());
        await Run("SEG.STATES", "download",
            Element("AA"),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive(Put(0, Bytes(60)), Sends(Got(0))),
            Nmt(Stop, Node.Stopped).Act(),
            Nmt(Start, Node.Operational).Act(),
            Receive(End(Bytes(10)), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check());
    }

    // ---- What the device decides ----

    [Fact]
    public async Task A_Request_That_Begins_A_Transfer_Under_A_Session_Id_In_Use_Ends_The_Old_One_With_21h()
    {
        string value = Bytes(130);
        await Run("P-SEG.RESTART", "the-same-upload-again",
        [
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Next(0), Sends(Part(0, Cut(value, 0)))),
            Receive(Ask(), Sends(Abort(0x21)), Sends(First(130))).Act(),
            // From its beginning.
            .. Upload(value).Select(static step => new Step(step.Input, step.Expected).Check()),
        ]);
        await Run("P-SEG.RESTART", "an-expedited-upload-elsewhere",
            Element(value, "ro"),
            Element("78563412", type: U32, index: 0x2000),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Ask(index: 0x2000), Sends(Abort(0x21)), Sends($"0531{Sid:X2}{Mux(0x2000, Sub)}070478563412")).Act(),
            Receive(Next(0), Sends(Nowhere(0x21))).Check());
        await Run("P-SEG.RESTART", "an-expedited-download",
            Element("AA"),
            Element("78563412", type: U32, index: 0x2000),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive(Put(0, Bytes(60)), Sends(Got(0))),
            Receive($"{Id:X2}01{Sid:X2}{Mux(0x2000, Sub)}0704EFBEADDE", Sends(Abort(0x21)), Sends($"0521{Sid:X2}{Mux(0x2000, Sub)}")).Act(),
            Receive(End(Bytes(10)), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check(),
            Look("EFBEADDE", 0x2000).Check());
        await Run("P-SEG.RESTART", "a-segmented-download-to-the-same-sub-index",
            Element("AA"),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive(Put(0, Bytes(60)), Sends(Got(0))),
            Receive(Begin(5), Sends(Abort(0x21)), Sends(Begun())).Act(),
            Receive(End("0102030405"), Sends(Done())).Check(),
            Look("0102030405").Check());
        // A new request that is refused for its own reasons has ended the old transfer all the same.
        await Run("P-SEG.RESTART", "a-request-that-is-refused",
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Ask(index: 0x2005), Sends(Abort(0x21)), Sends(Abort(0x33, index: 0x2005))).Act(),
            Receive(Next(0), Sends(Nowhere(0x21))).Check());
    }

    [Theory]
    [InlineData("size-0", "0A040700")]
    [InlineData("size-61", "0A04073D" + "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("more-than-its-frame-holds", "0A04070A" + "0102030405060708")]
    [InlineData("fewer-than-its-frame-was-made-for", "0A04070A" + "0102030405060708090A" + "00000000000000000000")]
    [InlineData("in-a-full-frame-for-one-byte", "0A040701" + "AA00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")]
    public async Task A_Last_Segment_Whose_Size_Does_Not_Agree_With_Its_Frame_Is_Aborted_With_11h(string vector, string frame)
    {
        await Run("P-SEG.LAST", vector,
            Element("AA"),
            Up(),
            Receive(Begin(Unknown), Sends(Begun())),
            Receive(frame, Sends(Abort(0x11))).Act(),
            Look("AA").Check(),
            Receive(End("BB"), Sends(Nowhere(0x21))).Check());
    }

    [Fact]
    public async Task A_Part_Of_A_Transfer_In_A_Frame_Of_The_Wrong_Length_Is_Aborted_With_1Eh()
    {
        string value = Bytes(130);
        await Run("P-SEG.LENGTH", "a-segment-of-44-bytes",
            Element("AA"),
            Up(),
            Receive(Begin(Unknown), Sends(Begun())),
            Receive(Put(0, Bytes(44)), Sends(Abort(0x1E))).Act(),
            Look("AA").Check(),
            Receive(End("BB"), Sends(Nowhere(0x21))).Check());
        await Run("P-SEG.LENGTH", "a-segment-request-without-its-counter",
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive($"{Id:X2}13{Sid:X2}", Sends(Abort(0x1E))).Act(),
            Receive(Next(0), Sends(Nowhere(0x21))).Check());
        await Run("P-SEG.LENGTH", "a-last-segment-without-its-size",
            Element("AA"),
            Up(),
            Receive(Begin(Unknown), Sends(Begun())),
            Receive($"{Id:X2}04{Sid:X2}", Sends(Abort(0x1E))).Act(),
            Look("AA").Check());
        await Run("P-SEG.LENGTH", "an-initial-request-without-its-multiplexer",
            Element("AA"),
            Up(),
            Receive($"{Id:X2}02{Sid:X2}", Sends(Nowhere(0x1E))).Act(),
            Receive(End("BB"), Sends(Nowhere(0x21))).Check());
        await Run("P-SEG.LENGTH", "an-initial-request-without-its-size",
            Element("AA"),
            Up(),
            Receive($"{Id:X2}02{Sid:X2}{Mux(Index, Sub)}0A00", Sends(Abort(0x1E))).Act(),
            Receive(End("BB"), Sends(Nowhere(0x21))).Check());
    }

    [Theory]
    [InlineData("13")]
    [InlineData("03")]
    [InlineData("04")]
    public async Task A_Part_Without_A_Session_Id_Is_Aborted_Under_00h(string commandSpecifier)
    {
        string value = Bytes(130);
        await Run("P-SEG.LENGTH", $"cs-{commandSpecifier}h-and-nothing-else",
            Element(value, "ro"),
            Up(),
            Receive($"{Id:X2}{commandSpecifier}", Sends(Nowhere(0x1E, 0x00))).Act());
        // A transfer under 00h is the one such a frame is held to be of.
        await Run("P-SEG.LENGTH", $"cs-{commandSpecifier}h-and-a-transfer-under-00h",
            Element(value, "ro"),
            Up(),
            Receive(Ask(0x00), Sends(First(130, 0x00))),
            Receive($"{Id:X2}{commandSpecifier}", Sends(Abort(commandSpecifier == "13" ? (byte)0x1E : (byte)0x13, 0x00))).Act(),
            Receive(Next(0, 0x00), Sends(Nowhere(0x21, 0x00))).Check());
    }

    [Fact]
    public async Task A_Part_Of_The_Other_Direction_Or_An_Unknown_Command_Specifier_Ends_The_Transfer_With_13h()
    {
        string value = Bytes(130);
        await Run("P-SEG.CS", "a-segment-for-an-upload",
            Element(value),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Put(0, Bytes(60)), Sends(Abort(0x13))).Act(),
            Receive(Next(0), Sends(Nowhere(0x21))).Check(),
            Look(value).Check());
        await Run("P-SEG.CS", "a-last-segment-for-an-upload",
            Element(value),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(End("AA"), Sends(Abort(0x13))).Act(),
            Receive(Next(0), Sends(Nowhere(0x21))).Check(),
            Look(value).Check());
        await Run("P-SEG.CS", "a-segment-request-for-a-download",
            Element("AA"),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive(Next(0), Sends(Abort(0x13))).Act(),
            Receive(Put(0, Bytes(60)), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check());
        // The abort names the multiplexer of the frame, which for a command specifier the device
        // does not know is whatever stands where a request has it.
        await Run("P-SEG.CS", "an-unknown-command-specifier",
            Element("AA"),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive($"{Id:X2}55{Sid:X2}{Mux(Index, Sub)}", Sends(Abort(0x13))).Act(),
            Receive(Put(0, Bytes(60)), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check());
    }

    [Fact]
    public async Task A_Transfer_Whose_Next_Part_Does_Not_Come_Is_Aborted_With_12h()
    {
        string value = Bytes(130);
        await Run("P-SEG.TIMEOUT", "upload",
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Wait(4999).Act(),
            Wait(1, Sends(Abort(0x12))).Act(),
            Receive(Next(0), Sends(Nowhere(0x21))).Check(),
            Wait(60_000).Check());
        // The time starts again with each part.
        await Run("P-SEG.TIMEOUT", "from-each-part",
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Wait(4000),
            Receive(Next(0), Sends(Part(0, Cut(value, 0)))),
            Wait(4000),
            // Later than the first wait would have allowed, and in time for the second.
            Receive(Next(1), Sends(Part(1, Cut(value, 1)))).Act(),
            Wait(4999).Act(),
            Wait(1, Sends(Abort(0x12))).Act());
        await Run("P-SEG.TIMEOUT", "download",
            Element("AA"),
            Up(),
            Receive(Begin(130), Sends(Begun())),
            Wait(4000),
            Receive(Put(0, Cut(value, 0)), Sends(Got(0))),
            Wait(4999).Act(),
            Wait(1, Sends(Abort(0x12))).Act(),
            Receive(Put(1, Cut(value, 1)), Sends(Nowhere(0x21))).Check(),
            Look("AA").Check());
        await Run("P-SEG.TIMEOUT", "as-configured", new CanOpenFdNodeOptions { UsdoServerTimeout = TimeSpan.FromMilliseconds(250) },
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Wait(249).Act(),
            Wait(1, Sends(Abort(0x12))).Act());
        // A transfer that ended in time leaves no time-out behind.
        await Run("P-SEG.TIMEOUT", "none-after-the-end",
        [
            Element(value, "ro"),
            Up(),
            Receive(Ask(), Sends(First(130))),
            .. Upload(value),
            Wait(60_000).Check(),
        ]);
    }

    [Fact]
    public async Task A_Download_Of_More_Bytes_Than_The_Device_Takes_Is_Aborted_With_16h()
    {
        var options = new CanOpenFdNodeOptions { MaxUsdoTransferBytes = 100 };
        await Run("P-SEG.MEMORY", "indicated", options,
            Element("AA"),
            Up(),
            Receive(Begin(101), Sends(Abort(0x16))).Act(),
            Receive(End("BB"), Sends(Nowhere(0x21))).Check());
        await Run("P-SEG.MEMORY", "the-limit-itself", options,
            Element("AA"),
            Up(),
            Receive(Begin(100), Sends(Begun())).Act(),
            Receive(Put(0, Bytes(60)), Sends(Got(0))).Act(),
            Receive(End(Bytes(40)), Sends(Done())).Act(),
            Look(Bytes(60) + Bytes(40)).Check());
        await Run("P-SEG.MEMORY", "of-unknown-size-with-a-segment", options,
            Element("AA"),
            Up(),
            Receive(Begin(Unknown), Sends(Begun())),
            Receive(Put(0, Bytes(60)), Sends(Got(0))),
            Receive(Put(1, Bytes(60)), Sends(Abort(0x16))).Act(),
            Look("AA").Check());
        await Run("P-SEG.MEMORY", "of-unknown-size-with-the-last", options,
            Element("AA"),
            Up(),
            Receive(Begin(Unknown), Sends(Begun())),
            Receive(Put(0, Bytes(60)), Sends(Got(0))),
            Receive(End(Bytes(41)), Sends(Abort(0x16))).Act(),
            Look("AA").Check());
    }

    [Fact]
    public async Task An_Upload_Carries_The_Value_As_It_Was_At_Its_Initial_Request()
    {
        string value = Bytes(130), later = Bytes(130, 5);
        await Run("P-SEG.SNAPSHOT", "replaced-after-the-first-segment",
        [
            Element(value),
            Up(),
            Receive(Ask(), Sends(First(130))),
            Receive(Next(0), Sends(Part(0, Cut(value, 0)))),
            Element(later).Act(),
            .. Upload(value, from: 1).Select(static step => new Step(step.Input, step.Expected).Check()),
            Look(later).Check(),
        ]);
    }

    [Fact]
    public async Task A_Download_Is_Verified_Against_The_Data_Element_As_It_Is_When_The_Value_Is_Stored()
    {
        await Run("P-SEG.STORE", "read-only-by-then",
            Element("AA"),
            Up(),
            Receive(Begin(70), Sends(Begun())),
            Receive(Put(0, Bytes(60)), Sends(Got(0))),
            Element("BB", "ro").Act(),
            Receive(End(Bytes(10)), Sends(Abort(0x32))).Act(),
            Look("BB").Check());
        await Run("P-SEG.STORE", "gone-by-then",
            Element("78563412", type: U32),
            Up(),
            Receive(Begin(Unknown, type: U32), Sends(Begun())),
            Element("7856", type: 0x06).Act(),
            Receive(End("EFBEADDE"), Sends(Abort(0x36))).Act(),
            Look("7856").Check());
    }
}
