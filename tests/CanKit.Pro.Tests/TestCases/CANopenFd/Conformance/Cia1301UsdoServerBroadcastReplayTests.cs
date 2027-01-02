using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-005. Vectors for the broadcast of the cia1301.usdo.server register. The device has
// node-ID 0Ah and is one of the USDO servers a request to all servers reaches; the script is
// the bus around it, with a USDO client of node-ID 05h unless a vector says otherwise. The
// frames are written out from Figures 20, 21 and 28 of CiA 1301 v1.1.0: the destination of a
// request is 00h, and a response names the client as in unicast.
public class Cia1301UsdoServerBroadcastReplayTests
{
    private const byte Id = 0x0A, Client = 0x05;
    private const byte Start = 0x01, Stop = 0x02;
    private const uint Responses = 0x580u + Id;

    private const ushort Index = 0x2000, Long = 0x2001;
    private const byte Sub = 0x01, U32 = 0x07, Octets = 0x0A;
    private const string Value = "78563412";

    private static Task Run(string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.UsdoServer, rule, vector, () => new Node(Id), steps);

    // Switched on and in pre-operational.
    private static Step Up() =>
        new(new Node.PowerOn(), new Node.Wire(0x700u + Id, "00"), new Node.State(Node.PreOperational));

    private static Step Nmt(byte commandSpecifier, string enters) => new(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}"), new Node.State(enters));

    private static Step Element(string value = Value, string access = "rw", byte type = U32, ushort index = Index, byte sub = Sub) =>
        new(new Node.Entry(index, sub, type, access, value));

    // A frame of a client. The data field as it is on the bus.
    private static Step Receive(string data, params Node.Observation[] seen) => From(Client, data, seen);

    private static Step From(byte client, string data, params Node.Observation[] seen) => new(new Node.Frame(0x600u + client, data), seen);

    // What the server hands to the bus.
    private static Node.Observation Sends(string data) => new Node.Wire(Responses, data);

    private static Step Look(string value, ushort index = Index, byte sub = Sub) => new(new Node.Look(index, sub), new Node.Holds(index, sub, value));

    private static string Bytes(int count) => string.Concat(Enumerable.Range(0, count).Select(static i => $"{(byte)(i * 7 + 1):X2}"));

    // As many 00h as bring the data field to a length a CAN FD frame can have.
    private static string Padded(string data)
    {
        int bytes = data.Length / 2;
        int length = bytes <= 8 ? bytes : bytes <= 24 ? (bytes + 3) / 4 * 4 : bytes <= 32 ? 32 : bytes <= 48 ? 48 : 64;
        return data + new string('0', (length - bytes) * 2);
    }

    private static string Mux(ushort index = Index, byte sub = Sub) => $"{sub:X2}{(byte)index:X2}{(byte)(index >> 8):X2}";

    // A request to all servers, and the abort of this server towards the client.
    private static string All(byte commandSpecifier, byte sid = 0x07, ushort index = Index, byte sub = Sub) => $"00{commandSpecifier:X2}{sid:X2}{Mux(index, sub)}";

    private static string Abort(byte code, byte sid = 0x07, ushort index = Index, byte sub = Sub, byte client = Client) =>
        $"{client:X2}7F{sid:X2}{Mux(index, sub)}{code:X2}";

    // A segmented upload of the long value in unicast, up to its first response.
    private static Step[] Uploading() =>
    [
        Element(Bytes(130), type: Octets, index: Long),
        Element(),
        Up(),
        Receive($"{Id:X2}1107{Mux(Long)}", Sends($"053207{Mux(Long)}0A0082000000")),
    ];

    [Fact]
    public async Task An_Upload_Request_To_All_Servers_Is_Answered_As_One_To_This_Server()
    {
        await Run("BROADCAST.UPLOAD", "unsigned32",
            Element(),
            Up(),
            Receive(All(0x11), Sends($"053107{Mux()}0704{Value}")).Act());
        await Run("BROADCAST.UPLOAD", "of-two-clients",
            Element(),
            Up(),
            From(0x01, All(0x11, 0x00), Sends($"013100{Mux()}0704{Value}")).Act(),
            From(0x7F, All(0x11, 0xFF), Sends($"7F31FF{Mux()}0704{Value}")).Act());
        string longest = Bytes(56);
        await Run("BROADCAST.UPLOAD", "56-bytes",
            Element(longest, type: Octets),
            Up(),
            Receive(All(0x11), Sends($"053107{Mux()}0A38{longest}")).Act());
    }

    [Fact]
    public async Task A_Download_Request_To_All_Servers_Is_Written_And_Confirmed()
    {
        await Run("BROADCAST.DOWNLOAD", "unsigned32",
            Element(),
            Up(),
            Receive(Padded(All(0x01) + "0704EFBEADDE"), Sends($"052107{Mux()}")).Act(),
            Look("EFBEADDE").Check());
        await Run("BROADCAST.DOWNLOAD", "no-data-type",
            Element(),
            Up(),
            Receive(Padded(All(0x01) + "0004EFBEADDE"), Sends($"052107{Mux()}")).Act(),
            Look("EFBEADDE").Check());
    }

    [Theory]
    [InlineData("upload-no-object", "001107010030", "057F0701003033")]
    [InlineData("upload-no-sub-index", "001107090020", "057F0709002034")]
    [InlineData("upload-write-only", "001107020020", "057F0702002031")]
    [InlineData("download-read-only", "000107030020" + "0704EFBEADDE", "057F0703002032")]
    [InlineData("download-another-data-type", "000107010020" + "0602EFBE0000", "057F0701002036")]
    [InlineData("download-another-size", "000107010020" + "0702EFBE0000", "057F0701002015")]
    [InlineData("download-without-its-data", "000107010020", "057F070100201E")]
    [InlineData("upload-without-its-multiplexer", "001107", "057F070000001E")]
    public async Task What_A_Server_Cannot_Carry_Out_It_Aborts_Towards_The_Client(string vector, string request, string abort)
    {
        await Run("BROADCAST.FAILURE", vector,
            Element(),
            Element("AA000000", "wo", sub: 0x02),
            Element("BB000000", "ro", sub: 0x03),
            Up(),
            Receive(request, Sends(abort)).Act(),
            Look(Value).Check());
    }

    [Theory]
    [InlineData("with-its-code", "10")]
    [InlineData("without-a-code", "")]
    public async Task The_Abort_Of_A_Client_To_All_Servers_Ends_Its_Transfer(string vector, string code)
    {
        await Run("BROADCAST.ABORT", vector,
        [
            .. Uploading(),
            Receive($"007F07{Mux(Long)}{code}").Act(),
            Receive($"{Id:X2}130700", Sends("057F0700000021")).Check(),
        ]);
    }

    [Fact]
    public async Task The_Abort_Of_Another_Client_To_All_Servers_Ends_Nothing()
    {
        string value = Bytes(130);
        await Run("BROADCAST.ABORT", "of-another-client",
        [
            .. Uploading(),
            From(0x01, $"007F07{Mux(Long)}10").Act(),
            Receive($"{Id:X2}130700", Sends($"05330700{value.Substring(0, 120)}")).Check(),
        ]);
    }

    [Fact]
    public async Task A_Request_To_All_Servers_Is_Not_Carried_Out_In_Stopped()
    {
        await Run("BROADCAST.STATES", "stopped",
            Element(),
            Up(),
            Nmt(Stop, Node.Stopped),
            Receive(All(0x11)).Act(),
            Receive(Padded(All(0x01) + "0704EFBEADDE")).Act(),
            Look(Value).Check(),
            Nmt(Start, Node.Operational).Check(),
            Receive(All(0x11), Sends($"053107{Mux()}0704{Value}")).Check());
    }

    [Fact]
    public async Task A_Value_Of_More_Than_56_Bytes_Is_Not_Uploaded_In_Broadcast()
    {
        await Run("P-BROADCAST.LONG", "57-bytes",
            Element(Bytes(57), type: Octets, index: Long),
            Up(),
            Receive(All(0x11, index: Long), Sends(Abort(0x60, index: Long))).Act(),
            // No transfer began.
            Receive($"{Id:X2}130700", Sends("057F0700000021")).Check());
    }

    [Theory]
    [InlineData("a-segment-request", "00130700", "057F0700000013")]
    [InlineData("a-last-segment", "0004070155", "057F0700000013")]
    [InlineData("an-initial-request-of-a-segmented-download", "000207010020" + "070004000000", "057F0701002013")]
    [InlineData("an-unknown-command-specifier", "005507010020", "057F0701002013")]
    public async Task What_The_Broadcast_Does_Not_Have_Is_Aborted_With_13h(string vector, string frame, string abort)
    {
        await Run("P-BROADCAST.CS", vector,
            Element(),
            Up(),
            Receive(frame, Sends(abort)).Act(),
            Look(Value).Check());
        // And a transfer under that session-ID is over with the abort.
        await Run("P-BROADCAST.CS", vector + "-under-a-transfer",
        [
            .. Uploading(),
            Receive(frame, Sends(abort)).Act(),
            Receive($"{Id:X2}130700", Sends("057F0700000021")).Check(),
        ]);
    }

    [Fact]
    public async Task A_Segment_To_All_Servers_Is_Not_A_Part_Of_A_Transfer()
    {
        // 64 bytes as a segment of a download has them: the abort names what stands where a
        // request has its multiplexer.
        string segment = "00030700" + Bytes(60);
        await Run("P-BROADCAST.CS", "a-segment",
            Element(),
            Up(),
            Receive(segment, Sends("057F0700010813")).Act());
    }

    [Fact]
    public async Task A_Request_To_All_Servers_Meets_A_Transfer_As_One_In_Unicast_Does()
    {
        string value = Bytes(130);
        await Run("P-BROADCAST.SESSION", "under-the-session-id-of-a-transfer",
        [
            .. Uploading(),
            Receive(All(0x11), Sends(Abort(0x21, index: Long)), Sends($"053107{Mux()}0704{Value}")).Act(),
            Receive($"{Id:X2}130700", Sends("057F0700000021")).Check(),
        ]);
        await Run("P-BROADCAST.SESSION", "for-the-sub-index-of-a-transfer",
        [
            .. Uploading(),
            Receive(All(0x11, 0x08, Long), Sends(Abort(0x20, 0x08, Long))).Act(),
            From(0x01, Padded(All(0x01, 0x07, Long) + "0A01CC"), Sends(Abort(0x20, 0x07, Long, client: 0x01))).Act(),
            Receive($"{Id:X2}130700", Sends($"05330700{value.Substring(0, 120)}")).Check(),
        ]);
    }

    [Fact]
    public async Task The_Devices_Own_Request_To_All_Servers_Is_Not_For_Its_Server()
    {
        await Run("P-OWN-ID", "to-all-servers",
            Element(),
            Up(),
            From(Id, All(0x11)).Act(),
            From(Id, Padded(All(0x01) + "0704EFBEADDE")).Act(),
            Look(Value).Check());
    }
}
