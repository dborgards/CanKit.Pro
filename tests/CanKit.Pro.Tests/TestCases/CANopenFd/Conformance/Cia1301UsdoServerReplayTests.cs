using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-005. Vectors for the cia1301.usdo.server register. The device has node-ID 0Ah and is
// the USDO server; the script is the bus around it, with a USDO client of node-ID 05h unless a
// vector says otherwise, and the application that fills the object dictionary. The frames are
// written out from Figures 18, 19 and 28 of CiA 1301 v1.1.0: destination, command specifier,
// session-ID, sub-index, index with its low byte first, then what the protocol adds.
public class Cia1301UsdoServerReplayTests
{
    private const byte Id = 0x0A, Client = 0x05;
    private const byte Start = 0x01, Stop = 0x02;
    private const uint Requests = 0x600u + Client, Responses = 0x580u + Id;

    // The data element most vectors use: 2000h sub-index 01h, UNSIGNED32, 12345678h.
    private const ushort Index = 0x2000;
    private const byte Sub = 0x01, U32 = 0x07, U16 = 0x06, VisibleString = 0x09;
    private const string Value = "78563412";

    private static Task Run(string rule, string vector, params Step[] steps) => Run(rule, vector, null, steps);

    private static Task Run(string rule, string vector, CanOpenFdNodeOptions? options, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.UsdoServer, rule, vector, () => new Node(Id, options), steps);

    private static Step On(params Node.Observation[] seen) => new(new Node.PowerOn(), seen);

    // Switched on and in pre-operational.
    private static Step Up() => On(new Node.Wire(0x700u + Id, "00"), new Node.State(Node.PreOperational));

    private static Step Nmt(byte commandSpecifier, string enters) => new(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}"), new Node.State(enters));

    private static Step Element(string access = "rw", string value = Value, byte type = U32, ushort index = Index, byte sub = Sub) =>
        new(new Node.Entry(index, sub, type, access, value));

    // A frame of the client. The data field as it is on the bus.
    private static Step Receive(string data, params Node.Observation[] seen) => new(new Node.Frame(Requests, data), seen);

    // What the server hands to the bus.
    private static Node.Observation Sends(string data, string format = Node.Fd) => new Node.Wire(Responses, data, format);

    private static Step Look(string value, ushort index = Index, byte sub = Sub) => new(new Node.Look(index, sub), new Node.Holds(index, sub, value));

    private static string Hex(int bytes) => string.Concat(Enumerable.Range(1, bytes).Select(static value => $"{value:X2}"));

    // As many 00h as bring the data field to a length a CAN FD frame can have.
    private static string Padded(string data)
    {
        int bytes = data.Length / 2;
        int length = bytes <= 8 ? bytes : bytes <= 24 ? (bytes + 3) / 4 * 4 : bytes <= 32 ? 32 : bytes <= 48 ? 48 : 64;
        return data + new string('0', (length - bytes) * 2);
    }

    // ---- Upload ----

    [Fact]
    public async Task An_Upload_Request_Is_Answered_With_The_Data_Type_The_Size_And_The_Data()
    {
        await Run("UPLOAD", "unsigned32",
            Element(),
            Up(),
            Receive("0A1107010020", Sends("053107010020" + "0704" + "78563412")).Act());
    }

    [Theory]
    [InlineData(0x02, 1)]
    [InlineData(0x03, 2)]
    [InlineData(0x04, 4)]
    [InlineData(0x05, 1)]
    [InlineData(0x06, 2)]
    [InlineData(0x07, 4)]
    [InlineData(0x08, 4)]
    [InlineData(0x10, 3)]
    [InlineData(0x11, 8)]
    [InlineData(0x12, 5)]
    [InlineData(0x13, 6)]
    [InlineData(0x14, 7)]
    [InlineData(0x15, 8)]
    [InlineData(0x16, 3)]
    [InlineData(0x18, 5)]
    [InlineData(0x19, 6)]
    [InlineData(0x1A, 7)]
    [InlineData(0x1B, 8)]
    public async Task The_Data_Type_Field_Is_The_Low_Byte_Of_The_DEFTYPE_Index_And_The_Size_Its_Length(byte type, int length)
    {
        await Run("UPLOAD.TYPE", $"type-{type:X2}h",
            Element(value: Hex(length), type: type),
            Up(),
            Receive("0A1107010020", Sends(Padded($"053107010020{type:X2}{length:X2}{Hex(length)}"))).Act());
    }

    [Theory]
    [InlineData(0x09, 0)]
    [InlineData(0x09, 1)]
    [InlineData(0x09, 8)]
    [InlineData(0x09, 9)]
    [InlineData(0x0A, 24)]
    [InlineData(0x0A, 25)]
    [InlineData(0x0B, 40)]
    [InlineData(0x0F, 41)]
    [InlineData(0x0F, 56)]
    public async Task A_Data_Element_Of_Variable_Length_Is_Uploaded_With_The_Length_It_Has(byte type, int length)
    {
        await Run("UPLOAD.VARIABLE", $"type-{type:X2}h-{length}-bytes",
            Element(value: Hex(length), type: type),
            Up(),
            Receive("0A1107010020", Sends(Padded($"053107010020{type:X2}{length:X2}{Hex(length)}"))).Act());
    }

    // ---- Download ----

    [Fact]
    public async Task A_Download_Request_Is_Written_And_Confirmed()
    {
        await Run("DOWNLOAD", "unsigned32",
            Element(),
            Up(),
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("052107010020")).Act(),
            Look("EFBEADDE").Check());
    }

    [Fact]
    public async Task A_Download_With_The_Data_Type_Of_Another_Data_Element_Is_Aborted_With_36h()
    {
        // UNSIGNED16 with two bytes, then INTEGER32, which has the length of the element.
        await Run("DOWNLOAD.TYPE", "unsigned16-to-unsigned32",
            Element(),
            Up(),
            Receive("0A0107010020" + "0602" + "EFBE", Sends("057F07010020" + "36")).Act(),
            Look(Value).Check());
        await Run("DOWNLOAD.TYPE", "integer32-to-unsigned32",
            Element(),
            Up(),
            Receive("0A0107010020" + "0404" + "EFBEADDE", Sends("057F07010020" + "36")).Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task A_Download_That_Indicates_No_Data_Type_Is_Written()
    {
        await Run("DOWNLOAD.NO-TYPE", "unsigned32",
            Element(),
            Up(),
            Receive("0A0107010020" + "0004" + "EFBEADDE", Sends("052107010020")).Act(),
            Look("EFBEADDE").Check());
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(0)]
    public async Task A_Download_With_Another_Size_Than_The_Length_Of_The_Data_Type_Is_Aborted(int size)
    {
        // Enough bytes on the bus for the size either way: what is wrong is the size alone.
        await Run("DOWNLOAD.SIZE", $"{size}-bytes-to-unsigned32",
            Element(),
            Up(),
            Receive($"0A0107010020{U32:X2}{size:X2}" + "EFBEADDE" + "AABBCCDD", Sends("057F07010020" + "15")).Act(),
            Look(Value).Check());
    }

    [Theory]
    [InlineData(U32, 3)]
    [InlineData(U32, 5)]
    [InlineData(0x00, 3)]
    [InlineData(0x00, 5)]
    public async Task A_Wrong_Size_Is_Aborted_With_15h(byte indicated, int size)
    {
        await Run("P-SIZE.CODE", $"type-{indicated:X2}h-{size}-bytes",
            Element(),
            Up(),
            Receive($"0A0107010020{indicated:X2}{size:X2}" + "EFBEADDE" + "AABBCCDD", Sends("057F07010020" + "15")).Act(),
            Look(Value).Check());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(56)]
    public async Task A_Data_Element_Of_Variable_Length_Takes_The_Length_Of_The_Request(int length)
    {
        await Run("P-VARIABLE", $"{length}-bytes",
            Element(value: "616263", type: VisibleString),
            Up(),
            Receive(Padded($"0A0107010020{VisibleString:X2}{length:X2}{Hex(length)}"), Sends("052107010020")).Act(),
            Look(Hex(length)).Check(),
            Receive("0A1108010020", Sends(Padded($"053108010020{VisibleString:X2}{length:X2}{Hex(length)}"))).Check());
    }

    // ---- Session-ID ----

    [Fact]
    public async Task The_Session_Id_Of_A_Request_Is_Copied_To_Its_Response()
    {
        await Run("SESSION", "any-value-and-twice",
            Element(),
            Up(),
            Receive("0A1100010020", Sends("053100010020" + "0704" + Value)).Act(),
            Receive("0A11FF010020", Sends("0531FF010020" + "0704" + Value)).Act(),
            Receive("0A1142010020", Sends("053142010020" + "0704" + Value)).Act(),
            Receive("0A1142010020", Sends("053142010020" + "0704" + Value)).Act(),
            Receive("0A0142010020" + "0704" + "EFBEADDE", Sends("052142010020")).Act(),
            Receive("0A0142010020" + "0704" + "01020304", Sends("052142010020")).Act(),
            Look("01020304").Check());
    }

    // ---- Abort ----

    [Fact]
    public async Task An_Abort_Is_Seven_Bytes_With_Session_Id_Multiplexer_And_Code()
    {
        await Run("ABORT.FORMAT", "upload-of-no-object",
            Up(),
            Receive("0A11C3AB3412", Sends("057FC3AB3412" + "33")).Act());
        await Run("ABORT.FORMAT", "download-to-read-only",
            Element("ro"),
            Up(),
            Receive("0A0199010020" + "0704" + "EFBEADDE", Sends("057F99010020" + "32")).Act());
    }

    [Fact]
    public async Task No_Data_Object_At_The_Index_Is_33h()
    {
        await Run("ABORT.NO-OBJECT", "upload",
            Element(),
            Up(),
            Receive("0A1107010120", Sends("057F07010120" + "33")).Act());
        await Run("ABORT.NO-OBJECT", "download",
            Element(),
            Up(),
            Receive("0A0107010120" + "0704" + "EFBEADDE", Sends("057F07010120" + "33")).Act());
        await Run("ABORT.NO-OBJECT", "empty-dictionary",
            Up(),
            Receive("0A1107000010", Sends("057F07000010" + "33")).Act());
    }

    [Fact]
    public async Task No_Data_Element_At_The_Sub_Index_Is_34h()
    {
        await Run("ABORT.NO-SUB", "upload",
            Element(),
            Up(),
            Receive("0A1107020020", Sends("057F07020020" + "34")).Act(),
            Receive("0A1107000020", Sends("057F07000020" + "34")).Act());
        await Run("ABORT.NO-SUB", "download",
            Element(),
            Up(),
            Receive("0A0107020020" + "0704" + "EFBEADDE", Sends("057F07020020" + "34")).Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task An_Upload_Of_A_Write_Only_Data_Element_Is_31h()
    {
        await Run("ABORT.WRITE-ONLY", "upload",
            Element("wo"),
            Up(),
            Receive("0A1107010020", Sends("057F07010020" + "31")).Act(),
            // And it can be written.
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("052107010020")).Check(),
            Look("EFBEADDE").Check());
    }

    [Fact]
    public async Task A_Download_To_A_Read_Only_Data_Element_Is_32h()
    {
        await Run("ABORT.READ-ONLY", "download",
            Element("ro"),
            Up(),
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("057F07010020" + "32")).Act(),
            Look(Value).Check(),
            // And it can be read.
            Receive("0A1107010020", Sends("053107010020" + "0704" + Value)).Check());
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x05)]
    [InlineData(0x09)]
    [InlineData(0x10)]
    [InlineData(0x12)]
    [InlineData(0x14)]
    [InlineData(0x20)]
    [InlineData(0x7E)]
    // What a server sends.
    [InlineData(0x21)]
    [InlineData(0x31)]
    public async Task A_Command_Specifier_The_Server_Does_Not_Know_Is_13h(byte commandSpecifier)
    {
        await Run("ABORT.CS", $"cs-{commandSpecifier:X2}h",
            Element(),
            Up(),
            Receive($"0A{commandSpecifier:X2}07010020" + "0704" + "EFBEADDE", Sends("057F07010020" + "13")).Act(),
            Look(Value).Check());
        // Without an index and a sub-index, the abort names none.
        await Run("ABORT.CS", $"cs-{commandSpecifier:X2}h-and-nothing-else",
            Up(),
            Receive($"0A{commandSpecifier:X2}", Sends("057F00000000" + "13")).Act());
    }

    [Theory]
    [InlineData("0A11")]
    [InlineData("0A1107")]
    [InlineData("0A110701")]
    [InlineData("0A11070100")]
    [InlineData("0A01")]
    [InlineData("0A0107")]
    [InlineData("0A01070100")]
    public async Task An_Abort_For_A_Request_Without_Its_Multiplexer_Names_Index_And_Sub_Index_Zero(string request)
    {
        string session = request.Length >= 6 ? request.Substring(4, 2) : "00";
        await Run("ABORT.UNADDRESSED", $"request-{request}",
            Element(),
            Up(),
            Receive(request, Sends($"057F{session}000000" + "1E")).Act());
    }

    [Theory]
    // An upload request that ends in the index.
    [InlineData("0A11070100", "057F07000000")]
    // A download request that ends before the data type, before the size, before the data, and
    // before the last byte its size announces.
    [InlineData("0A0107010020", "057F07010020")]
    [InlineData("0A010701002007", "057F07010020")]
    [InlineData("0A01070100200704", "057F07010020")]
    [InlineData("0A01070100200705" + "EFBEADDE", "057F07010020")]
    // A size no frame can carry behind the header.
    [InlineData("0A01070100200739" + "EFBEADDE", "057F07010020")]
    [InlineData("0A010701002007FF" + "EFBEADDE", "057F07010020")]
    public async Task A_Data_Field_That_Ends_Before_The_Protocol_Does_Is_1Eh(string request, string abort)
    {
        await Run("P-LENGTH", $"request-{request}",
            Element(),
            Up(),
            Receive(request, Sends(abort + "1E")).Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task With_Several_Things_Wrong_The_First_In_The_Order_Of_The_Checks_Is_Named()
    {
        // Too short, and no such object.
        await Run("P-ORDER", "length-before-object",
            Element(),
            Up(),
            Receive("0A01070101200704", Sends("057F07010120" + "1E")).Act());
        // No such sub-index, and the wrong data type.
        await Run("P-ORDER", "sub-index-before-data-type",
            Element(),
            Up(),
            Receive("0A0107020020" + "0602" + "EFBE", Sends("057F07020020" + "34")).Act());
        // Read-only, the wrong data type and the wrong size.
        await Run("P-ORDER", "access-before-data-type",
            Element("ro"),
            Up(),
            Receive("0A0107010020" + "0602" + "EFBE", Sends("057F07010020" + "32")).Act());
        // The wrong data type and the wrong size.
        await Run("P-ORDER", "data-type-before-size",
            Element(),
            Up(),
            Receive("0A0107010020" + "0602" + "EFBE", Sends("057F07010020" + "36")).Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task A_Boolean_Of_The_Dictionary_Is_Uploaded_Without_A_Data_Type()
    {
        await Run("P-BOOLEAN", "upload",
            Element(value: "01", type: 0x01),
            Up(),
            Receive("0A1107010020", Sends("053107010020" + "0001" + "01" + "000000")).Act(),
            // And written the same way; 01h is no data type of CiA 1301.
            Receive("0A0107010020" + "0001" + "00", Sends("052107010020")).Check(),
            Receive("0A0107010020" + "0101" + "01", Sends("057F07010020" + "36")).Check(),
            Look("00").Check());
    }

    // ---- Who is asked, and when ----

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(64)]
    public async Task What_Follows_The_Protocol_In_The_Data_Field_Is_Padding(int length)
    {
        string Filled(string protocol) => protocol + string.Concat(Enumerable.Repeat("A5", length - protocol.Length / 2));

        await Run("PADDING", $"upload-request-of-{length}-bytes",
            Element(),
            Up(),
            Receive(Filled("0A1107010020"), Sends("053107010020" + "0704" + Value)).Act());
        if (length < 12) return;
        await Run("PADDING", $"download-request-of-{length}-bytes",
            Element(),
            Up(),
            Receive(Filled("0A0107010020" + "0704" + "EFBEADDE"), Sends("052107010020")).Act(),
            Look("EFBEADDE").Check());
    }

    [Theory]
    [InlineData("0B")]
    [InlineData("05")]
    [InlineData("7F")]
    [InlineData("8A")]
    public async Task A_Request_For_Another_Node_Id_Is_Not_Answered(string destination)
    {
        await Run("ADDRESS", $"to-{destination}h",
            Element(),
            Up(),
            Receive(destination + "1107010020").Act(),
            Receive(destination + "0107010020" + "0704" + "EFBEADDE").Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task Each_Client_Is_Answered_Under_Its_Own_Node_Id()
    {
        await Run("CLIENTS", "01h-and-7Fh",
            Element(),
            Up(),
            new Step(new Node.Frame(0x601, "0A1107010020"), Sends("013107010020" + "0704" + Value)).Act(),
            new Step(new Node.Frame(0x67F, "0A1107010020"), Sends("7F3107010020" + "0704" + Value)).Act(),
            new Step(new Node.Frame(0x67F, "0A0107010020" + "0704" + "EFBEADDE"), Sends("7F2107010020")).Act(),
            new Step(new Node.Frame(0x601, "0A1108010020"), Sends("013108010020" + "0704" + "EFBEADDE")).Check());
    }

    [Fact]
    public async Task Requests_Are_Carried_Out_In_Pre_Operational_And_Operational_And_Not_In_Stopped()
    {
        await Run("STATES", "pre-operational",
            Element(),
            Up(),
            Receive("0A1107010020", Sends("053107010020" + "0704" + Value)).Act(),
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("052107010020")).Act());
        await Run("STATES", "operational",
            Element(),
            Up(),
            Nmt(Start, Node.Operational),
            Receive("0A1107010020", Sends("053107010020" + "0704" + Value)).Act(),
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("052107010020")).Act());
        await Run("STATES", "stopped",
            Element(),
            Up(),
            Nmt(Stop, Node.Stopped),
            Receive("0A1107010020").Act(),
            Receive("0A0107010020" + "0704" + "EFBEADDE").Act(),
            Look(Value).Check(),
            // Back in a state with the service, the next request is answered, and only it.
            Nmt(Start, Node.Operational).Check(),
            Receive("0A1108010020", Sends("053108010020" + "0704" + Value)).Check());
    }

    [Fact]
    public async Task In_Initialization_No_Request_Is_Carried_Out()
    {
        await Run("INITIALIZATION", "boot-up-not-transmitted",
            Element(),
            new Step(new Node.Bus(Confirms: false)),
            On(new Node.Unconfirmed(0x700u + Id, "00")),
            Receive("0A1107010020").Act(),
            Receive("0A0107010020" + "0704" + "EFBEADDE").Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task Only_A_CAN_FD_Frame_In_Base_Format_Is_A_Request_And_A_Response_Is_One_Too()
    {
        foreach (string format in new[] { Node.Classic, Node.Remote, Node.FdExtended })
        {
            await Run("FRAME", $"request-{format.Replace(' ', '-')}",
                Element(),
                Up(),
                new Step(new Node.Frame(Requests, format == Node.Remote ? "" : "0A110701", format)).Act(),
                new Step(new Node.Frame(Requests, format == Node.Remote ? "" : "0A01070100200704", format)).Act(),
                Look(Value).Check());
        }
        // Six bytes for the confirmation of a download, seven for an abort, and the next length a
        // CAN FD frame has for the rest: twelve for a value of four bytes, sixteen for five.
        await Run("FRAME", "lengths",
            Element(),
            Element(value: "0102030405", type: 0x18, sub: 0x02),
            Up(),
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("052107010020")).Act(),
            Receive("0A1107030020", Sends("057F07030020" + "34")).Act(),
            Receive("0A1107010020", Sends("053107010020" + "0704" + "EFBEADDE")).Act(),
            Receive("0A1107020020", Sends("053107020020" + "1805" + "0102030405" + "000000")).Act());
        await Run("FRAME", "with-bit-rate-switching", new CanOpenFdNodeOptions { BitRateSwitch = true },
            Element(),
            On(new Node.Wire(0x700u + Id, "00", Node.FdBrs), new Node.State(Node.PreOperational)),
            Receive("0A1107010020", Sends("053107010020" + "0704" + Value, Node.FdBrs)).Act(),
            Receive("0A0107010020" + "0704" + "EFBEADDE", Sends("052107010020", Node.FdBrs)).Act(),
            Receive("0A1107020020", Sends("057F07020020" + "34", Node.FdBrs)).Act());
    }

    [Fact]
    public async Task A_Request_With_Bit_Rate_Switching_Is_Carried_Out_Like_One_Without()
    {
        await Run("BRS", "upload-and-download",
            Element(),
            Up(),
            new Step(new Node.Frame(Requests, "0A1107010020", Node.FdBrs), Sends("053107010020" + "0704" + Value)).Act(),
            new Step(new Node.Frame(Requests, "0A0108010020" + "0704" + "EFBEADDE", Node.FdBrs), Sends("052108010020")).Act(),
            Receive("0A1109010020", Sends("053109010020" + "0704" + "EFBEADDE")).Act());
    }

    // ---- What the text leaves open ----

    [Fact]
    public async Task A_Request_On_The_Devices_Own_Client_CAN_Id_Is_Not_Answered()
    {
        await Run("P-OWN-ID", "upload-and-download",
            Element(),
            Up(),
            new Step(new Node.Frame(0x600u + Id, "0A1107010020")).Act(),
            new Step(new Node.Frame(0x600u + Id, "0A0107010020" + "0704" + "EFBEADDE")).Act(),
            new Step(new Node.Frame(0x600u + Id, "0A1107010020", Echo: true)).Act(),
            Look(Value).Check());
    }

    [Fact]
    public async Task The_Abort_Of_A_Client_Changes_Nothing()
    {
        await Run("P-ABORT", "with-and-without-code",
            Element(),
            Up(),
            Receive("0A7F07010020" + "10").Act(),
            Receive("0A7F07010020").Act(),
            Receive("0A7F").Act(),
            Receive("0A1108010020", Sends("053108010020" + "0704" + Value)).Check());
    }

    [Theory]
    [InlineData("")]
    [InlineData("0A")]
    public async Task A_Frame_Without_Destination_And_Command_Specifier_Is_Not_Answered(string data)
    {
        await Run("P-SHORT", $"{data.Length / 2}-bytes",
            Element(),
            Up(),
            Receive(data).Act());
    }

    [Fact]
    public async Task A_Request_Of_Another_Device_On_The_Same_Bus_Service_Is_Carried_Out()
    {
        await Run("P-ECHO", "upload-and-download",
            Element(),
            Up(),
            new Step(new Node.Frame(Requests, "0A1107010020", Echo: true), Sends("053107010020" + "0704" + Value)).Act(),
            new Step(new Node.Frame(Requests, "0A0108010020" + "0704" + "EFBEADDE", Echo: true), Sends("052108010020")).Act(),
            Look("EFBEADDE").Check());
    }

    [Fact]
    public async Task A_Response_The_Bus_Does_Not_Confirm_Is_Not_Sent_Again()
    {
        await Run("P-UNCONFIRMED", "download-and-upload",
            Element(),
            Up(),
            new Step(new Node.Bus(Confirms: false)),
            Receive("0A0107010020" + "0704" + "EFBEADDE", new Node.Unconfirmed(Responses, "052107010020")).Act(),
            Receive("0A1108010020", new Node.Unconfirmed(Responses, "053108010020" + "0704" + "EFBEADDE")).Act(),
            new Step(new Node.Advance(60_000)).Check(),
            Look("EFBEADDE").Check());
    }
}
