using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Master = CanKit.Pro.Tests.TestCases.CANopen.Conformance.LssMasterReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.LssMasterReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.LssMasterReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-047. Vectors for the cia305.lss.master register. The script is the application that calls
// a service of the master and the slaves that answer on 7E4h; the master sends on 7E5h. Every
// frame is written out from the protocol figures and value tables of CiA 305 v3.0.0 clause 7.
//
// The Fastscan vectors are long, so they are not written out by hand: the master's side of clause
// 6.7.3 with Figures 26 and 27 and the slave's side with Figure 25 are written down here a second
// time, and what that reference says a scan sends is what the vector expects of the master.
public class Cia305LssMasterReplayTests
{
    private const uint Vendor = 0x11223344, Product = 0x55667788, Revision = 0x00010002, Serial = 0x0A0B0C0D;

    private const string SelectiveResponse = "4400000000000000", IdentifySlave = "4F00000000000000",
        NonConfiguredSlave = "5000000000000000", NodeIdOk = "1100000000000000";

    private static Task Run(string rule, string vector, params Step[] steps) => RunWith(null, rule, vector, steps);

    private static Task RunWith(LssMasterOptions? options, string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.LssMaster, rule, vector, () => new Master(options), steps);

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    // A command specifier with one UNSIGNED32, least significant byte first, and three reserved bytes.
    private static string U32(byte cs, uint value) => $"{cs:X2}{Le(value)}000000";

    private static Master.Observation Sent(string data) => new Master.Wire(0x7E5, data);

    private static Master.Observation Returned(string value) => new Master.Returned(value);

    private static Step Call(string service, uint[] arguments, params Master.Observation[] seen) =>
        new(new Master.Call(service, arguments), seen);

    private static Step Call(string service, params Master.Observation[] seen) => Call(service, [], seen);

    private static Step Answer(string data, params Master.Observation[] seen) => new(new Master.Answer(data), seen);

    private static Step Frame(string data, uint id = 0x7E4, bool extended = false) => new(new Master.Frame(id, data, extended));

    private static Step Wait(int milliseconds, params Master.Observation[] seen) => new(new Master.Advance(milliseconds), seen);

    private static Step ConfigureNodeId(byte nodeId) =>
        Call(Master.Call.ConfigureNodeId, [nodeId], Sent($"11{nodeId:X2}000000000000"));

    private static readonly Master.Observation Ok = Returned("ok"), Timeout = Returned(Master.Returned.Timeout),
        Found = Returned(Master.Returned.Found), None = Returned(Master.Returned.None), Done = Returned(Master.Returned.Done),
        Refused = Returned(Master.Returned.Refused);

    // ---- Messages ----

    [Fact]
    public async Task Every_Request_Is_Eight_Bytes_On_7E5h_With_The_Reserved_Bytes_Zero()
    {
        // One request of each layout: a command alone, one byte, two bytes, a 16-bit number, a 32-bit number.
        await Run("MSG.FORMAT", "command-alone", Call(Master.Call.Store, Sent("1700000000000000")).Act());
        await Run("MSG.FORMAT", "one-byte", ConfigureNodeId(0x7F).Act());
        await Run("MSG.FORMAT", "two-bytes", Call(Master.Call.ConfigureBitTiming, [0x00, 0x08], Sent("1300080000000000")).Act());
        await Run("MSG.FORMAT", "16-bit", Call(Master.Call.ActivateBitTiming, [0x1234, 0], Sent("1534120000000000")).Act());
        await Run("MSG.FORMAT", "32-bit", Call(Master.Call.SwitchSelective, [0x01020304, 0x05060708, 0x090A0B0C, 0x0D0E0F10],
            Sent("4004030201000000"), Sent("4108070605000000"), Sent("420C0B0A09000000"), Sent("43100F0E0D000000")).Act());
    }

    [Fact]
    public async Task An_Invalid_Message_Is_Ignored()
    {
        await Run("MSG.INVALID", "seven-bytes", ConfigureNodeId(0x20), Frame("11000000000000").Act(), Wait(999).Check(), Wait(1, Timeout).Check());
        await Run("MSG.INVALID", "one-byte", ConfigureNodeId(0x20), Frame("11").Act(), Wait(1000, Timeout).Check());
        await Run("MSG.INVALID", "extended-format", ConfigureNodeId(0x20), Frame(NodeIdOk, extended: true).Act(), Wait(1000, Timeout).Check());
        await Run("MSG.INVALID", "the-masters-own-id", ConfigureNodeId(0x20), Frame(NodeIdOk, 0x7E5).Act(), Wait(1000, Timeout).Check());
        await Run("MSG.INVALID", "another-id", ConfigureNodeId(0x20), Frame(NodeIdOk, 0x7E3).Act(), Wait(1000, Timeout).Check());
        // The valid response still confirms after them.
        await Run("MSG.INVALID", "then-the-response", ConfigureNodeId(0x20), Frame("11000000000000").Act(), Frame(NodeIdOk, extended: true).Act(),
            Answer(NodeIdOk, Ok).Check());
    }

    // ---- Switch state ----

    [Fact]
    public async Task Switch_State_Global_Is_One_Request_And_Not_Confirmed()
    {
        await Run("SW.GLOBAL", "configuration", Call(Master.Call.SwitchGlobal, [1], Sent("0401000000000000"), Done).Act());
        await Run("SW.GLOBAL", "waiting", Call(Master.Call.SwitchGlobal, [0], Sent("0400000000000000"), Done).Act());
        await Run("SW.GLOBAL", "one-after-the-other", Call(Master.Call.SwitchGlobal, [1], Sent("0401000000000000"), Done).Act(),
            Call(Master.Call.SwitchGlobal, [0], Sent("0400000000000000"), Done).Act());
    }

    private static Step SwitchSelective(uint vendor = Vendor, uint product = Product, uint revision = Revision, uint serial = Serial) =>
        Call(Master.Call.SwitchSelective, [vendor, product, revision, serial],
            Sent(U32(0x40, vendor)), Sent(U32(0x41, product)), Sent(U32(0x42, revision)), Sent(U32(0x43, serial)));

    [Fact]
    public async Task Switch_State_Selective_Sends_The_Address_And_Is_Confirmed_With_44h()
    {
        await Run("SW.SELECTIVE", "confirmed", SwitchSelective().Act(), Answer(SelectiveResponse, Found).Check());
        await Run("SW.SELECTIVE", "zero-and-all-ones", SwitchSelective(0, 0xFFFFFFFF, 0, 0xFFFFFFFF).Act(), Answer(SelectiveResponse, Found).Check());
        await Run("SW.SELECTIVE", "confirmed-late-in-the-time", SwitchSelective().Act(), Wait(999).Check(), Answer(SelectiveResponse, Found).Check());
    }

    // ---- Configuration ----

    [Fact]
    public async Task Configure_Node_Id_Gives_The_Slaves_Error_Code_To_The_Application()
    {
        await Run("CFG.NODE-ID", "ok", ConfigureNodeId(0x20).Act(), Answer(NodeIdOk, Ok).Check());
        await Run("CFG.NODE-ID", "01h-and-7Fh", ConfigureNodeId(0x01).Act(), Answer(NodeIdOk, Ok).Check(), ConfigureNodeId(0x7F).Check(), Answer(NodeIdOk, Ok).Check());
        await Run("CFG.NODE-ID", "FFh", ConfigureNodeId(0xFF).Act(), Answer(NodeIdOk, Ok).Check());
        await Run("CFG.NODE-ID", "out-of-range", ConfigureNodeId(0x20).Act(), Answer("1101000000000000", Returned("error 01 specific 00")).Check());
        await Run("CFG.NODE-ID", "implementation-specific", ConfigureNodeId(0x20).Act(), Answer("11FF050000000000", Returned("error FF specific 05")).Check());
    }

    [Fact]
    public async Task Configure_Bit_Timing_Sends_Selector_And_Index()
    {
        await Run("CFG.BIT-TIMING", "table-0-index-4", Call(Master.Call.ConfigureBitTiming, [0, 4], Sent("1300040000000000")).Act(),
            Answer("1300000000000000", Ok).Check());
        await Run("CFG.BIT-TIMING", "not-supported", Call(Master.Call.ConfigureBitTiming, [0, 5], Sent("1300050000000000")).Act(),
            Answer("1301000000000000", Returned("error 01 specific 00")).Check());
        await Run("CFG.BIT-TIMING", "manufacturer-table", Call(Master.Call.ConfigureBitTiming, [0x80, 0xFF], Sent("1380FF0000000000")).Act(),
            Answer("13FF070000000000", Returned("error FF specific 07")).Check());
    }

    [Fact]
    public async Task Activate_Bit_Timing_Sends_The_Switch_Delay()
    {
        await Run("CFG.ACTIVATE", "100-ms", Call(Master.Call.ActivateBitTiming, [100, 0], Sent("1564000000000000")).Act());
        await Run("CFG.ACTIVATE", "65535-ms", Call(Master.Call.ActivateBitTiming, [0xFFFF, 0], Sent("15FFFF0000000000")).Act());
        await Run("CFG.ACTIVATE", "0-ms", Call(Master.Call.ActivateBitTiming, [0, 0], Sent("1500000000000000"), Done).Act());
    }

    [Fact]
    public async Task Store_Configuration_Gives_The_Slaves_Error_Code_To_The_Application()
    {
        Step store = Call(Master.Call.Store, Sent("1700000000000000"));
        await Run("CFG.STORE", "ok", store.Act(), Answer("1700000000000000", Ok).Check());
        await Run("CFG.STORE", "not-supported", store.Act(), Answer("1701000000000000", Returned("error 01 specific 00")).Check());
        await Run("CFG.STORE", "media-error", store.Act(), Answer("1702000000000000", Returned("error 02 specific 00")).Check());
        await Run("CFG.STORE", "implementation-specific", store.Act(), Answer("17FF090000000000", Returned("error FF specific 09")).Check());
    }

    // ---- Inquiry ----

    [Theory]
    [InlineData("vendor-id", (byte)0x5A, Vendor)]
    [InlineData("product-code", (byte)0x5B, Product)]
    [InlineData("revision-number", (byte)0x5C, Revision)]
    [InlineData("serial-number", (byte)0x5D, Serial)]
    public async Task An_Inquiry_Gives_The_Number_Of_The_Response_To_The_Application(string vector, byte cs, uint value)
    {
        await Run("INQ.ADDRESS", vector, Call(Master.Call.Inquire, [cs], Sent($"{cs:X2}00000000000000")).Act(),
            Answer(U32(cs, value), Returned($"{value:X8}")).Check());
        await Run("INQ.ADDRESS", vector + "-all-ones", Call(Master.Call.Inquire, [cs], Sent($"{cs:X2}00000000000000")).Act(),
            Answer(U32(cs, 0xFFFFFFFF), Returned("FFFFFFFF")).Check());
    }

    [Fact]
    public async Task Inquire_Node_Id_Gives_The_Node_Id_Of_The_Response_To_The_Application()
    {
        Step inquire = Call(Master.Call.Inquire, [0x5E], Sent("5E00000000000000"));
        await Run("INQ.NODE-ID", "2Ah", inquire.Act(), Answer("5E2A000000000000", Returned("2A")).Check());
        await Run("INQ.NODE-ID", "none", inquire.Act(), Answer("5EFF000000000000", Returned("FF")).Check());
    }

    // ---- Identification ----

    private static Step IdentifyRemote(uint vendor, uint product, uint revisionLow, uint revisionHigh, uint serialLow, uint serialHigh) =>
        Call(Master.Call.IdentifyRemote, [vendor, product, revisionLow, revisionHigh, serialLow, serialHigh],
            Sent(U32(0x46, vendor)), Sent(U32(0x47, product)), Sent(U32(0x48, revisionLow)), Sent(U32(0x49, revisionHigh)),
            Sent(U32(0x4A, serialLow)), Sent(U32(0x4B, serialHigh)));

    [Fact]
    public async Task Identify_Remote_Slave_Sends_The_Six_Parts_And_Takes_4Fh_As_A_Match()
    {
        await Run("ID.REMOTE", "a-slave-matches", IdentifyRemote(Vendor, Product, 0x00010000, 0x0001FFFF, 0x0A000000, 0x0AFFFFFF).Act(),
            Frame(IdentifySlave).Check(), Wait(100, Found).Check());
        await Run("ID.REMOTE", "none-matches", IdentifyRemote(Vendor, Product, 0, 0xFFFFFFFF, 0, 0xFFFFFFFF).Act(), Wait(100, None).Check());
    }

    [Fact]
    public async Task Identify_Non_Configured_Remote_Slave_Takes_50h_As_A_Slave_Without_Node_Id()
    {
        Step identify = Call(Master.Call.IdentifyNonConfigured, Sent("4C00000000000000"));
        await Run("ID.NONCONFIGURED", "a-slave-answers", identify.Act(), Frame(NonConfiguredSlave).Check(), Wait(100, Found).Check());
        await Run("ID.NONCONFIGURED", "none-answers", identify.Act(), Wait(100, None).Check());
    }

    // ---- What the text leaves to the implementation ----

    [Fact]
    public async Task A_Confirmed_Service_Without_A_Response_Times_Out()
    {
        await Run("P-TIMEOUT", "configure-node-id", ConfigureNodeId(0x20).Act(), Wait(999).Check(), Wait(1, Timeout).Check());
        await Run("P-TIMEOUT", "store", Call(Master.Call.Store, Sent("1700000000000000")).Act(), Wait(999).Check(), Wait(1, Timeout).Check());
        await Run("P-TIMEOUT", "inquire", Call(Master.Call.Inquire, [0x5E], Sent("5E00000000000000")).Act(), Wait(999).Check(), Wait(1, Timeout).Check());
        await RunWith(new LssMasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(20) }, "P-TIMEOUT", "set-to-20-ms",
            ConfigureNodeId(0x20).Act(), Wait(19).Check(), Wait(1, Timeout).Check());
        await Run("P-TIMEOUT", "the-master-goes-on", ConfigureNodeId(0x20).Act(), Wait(1000, Timeout).Check(), ConfigureNodeId(0x21).Check(),
            Answer(NodeIdOk, Ok).Check());
    }

    [Fact]
    public async Task A_Message_With_Another_Command_Specifier_Is_Not_The_Confirmation()
    {
        await Run("P-RESPONSE.OTHER", "another-confirmation", ConfigureNodeId(0x20), Frame("1300000000000000").Act(), Frame("1700000000000000").Act(),
            Wait(999).Check(), Wait(1, Timeout).Check());
        await Run("P-RESPONSE.OTHER", "then-its-own", ConfigureNodeId(0x20), Frame("1300000000000000").Act(), Answer("1101000000000000", Returned("error 01 specific 00")).Check());
        await Run("P-RESPONSE.OTHER", "selective", SwitchSelective(), Frame(IdentifySlave).Act(), Wait(1000, None).Check());
    }

    [Fact]
    public async Task A_Response_That_Arrives_Before_Its_Request_Does_Not_Confirm_It()
    {
        await Run("P-RESPONSE.EARLY", "configure-node-id", Frame(NodeIdOk).Act(), ConfigureNodeId(0x20).Check(), Wait(1000, Timeout).Check());
        await Run("P-RESPONSE.EARLY", "selective", Frame(SelectiveResponse).Act(), SwitchSelective().Check(), Wait(1000, None).Check());
    }

    [Fact]
    public async Task A_Late_Response_Confirms_Nothing_That_Follows()
    {
        await Run("P-RESPONSE.LATE", "the-service-that-follows", ConfigureNodeId(0x20), Wait(1000, Timeout), Frame(NodeIdOk).Act(),
            Call(Master.Call.Store, Sent("1700000000000000")).Check(), Wait(1000, Timeout).Check());
        await Run("P-RESPONSE.LATE", "the-same-service-again", ConfigureNodeId(0x20), Wait(1000, Timeout), Frame(NodeIdOk).Act(),
            ConfigureNodeId(0x20).Check(), Wait(1000, Timeout).Check());
    }

    [Fact]
    public async Task Switch_State_Selective_Without_A_Response_Says_That_No_Slave_Matched()
    {
        await Run("P-SELECTIVE.NONE", "after-1-s", SwitchSelective(1, 2, 3, 4).Act(), Wait(999).Check(), Wait(1, None).Check());
    }

    [Theory]
    [InlineData((byte)0x00)]
    [InlineData((byte)0x80)]
    [InlineData((byte)0xFE)]
    public Task A_Reserved_Node_Id_Is_Sent_As_Given(byte nodeId) =>
        Run("P-NODE-ID.AS-GIVEN", $"{nodeId:X2}h", ConfigureNodeId(nodeId).Act(), Answer("1101000000000000", Returned("error 01 specific 00")).Check());

    [Fact]
    public async Task Switch_State_Global_Refuses_A_Mode_It_Does_Not_Know()
    {
        await Run("P-GLOBAL.MODE", "mode-2", Call(Master.Call.SwitchGlobal, [2], Refused).Act());
        await Run("P-GLOBAL.MODE", "mode-FFh", Call(Master.Call.SwitchGlobal, [0xFF], Refused).Act(),
            Call(Master.Call.SwitchGlobal, [1], Sent("0401000000000000"), Done).Check());
    }

    [Fact]
    public async Task The_Whole_Address_Is_Inquired_In_Its_Order_As_One_Service()
    {
        await Run("P-INQ.WHOLE", "four-inquiries", Call(Master.Call.InquireAddress, Sent("5A00000000000000")).Act(),
            Answer(U32(0x5A, Vendor), Sent("5B00000000000000")).Check(), Answer(U32(0x5B, Product), Sent("5C00000000000000")).Check(),
            Answer(U32(0x5C, Revision), Sent("5D00000000000000")).Check(),
            Answer(U32(0x5D, Serial), Returned($"{Vendor:X8} {Product:X8} {Revision:X8} {Serial:X8}")).Check());
        await Run("P-INQ.WHOLE", "one-is-not-answered", Call(Master.Call.InquireAddress, Sent("5A00000000000000")).Act(),
            Answer(U32(0x5A, Vendor), Sent("5B00000000000000")).Check(), Wait(999).Check(), Wait(1, Timeout).Check());
    }

    [Fact]
    public async Task An_Identify_Service_Lasts_Its_Whole_Window()
    {
        Step nonConfigured = Call(Master.Call.IdentifyNonConfigured, Sent("4C00000000000000"));
        await Run("P-IDENTIFY.WINDOW", "an-answer-at-once", nonConfigured.Act(), Frame(NonConfiguredSlave).Act(), Wait(99).Check(), Wait(1, Found).Check());
        await Run("P-IDENTIFY.WINDOW", "an-answer-late-in-the-window", nonConfigured.Act(), Wait(99).Act(), Frame(NonConfiguredSlave).Act(), Wait(1, Found).Check());
        await Run("P-IDENTIFY.WINDOW", "several-answers", nonConfigured.Act(), Frame(NonConfiguredSlave).Act(), Frame(NonConfiguredSlave).Act(),
            Wait(50).Check(), Frame(NonConfiguredSlave).Check(), Wait(50, Found).Check());
        await Run("P-IDENTIFY.WINDOW", "none", nonConfigured.Act(), Wait(99).Check(), Wait(1, None).Check());
        await Run("P-IDENTIFY.WINDOW", "the-other-answer", nonConfigured.Act(), Frame(IdentifySlave).Act(), Wait(100, None).Check());
        await Run("P-IDENTIFY.WINDOW", "remote-with-the-other-answer", IdentifyRemote(1, 2, 3, 4, 5, 6).Act(), Frame(NonConfiguredSlave).Act(), Wait(100, None).Check());
        await Run("P-IDENTIFY.WINDOW", "remote-window", IdentifyRemote(1, 2, 3, 4, 5, 6).Act(), Frame(IdentifySlave).Act(), Wait(99).Check(), Wait(1, Found).Check());
        await RunWith(new LssMasterOptions { IdentificationTimeout = TimeSpan.FromMilliseconds(20) }, "P-IDENTIFY.WINDOW", "set-to-20-ms",
            nonConfigured.Act(), Wait(19).Check(), Wait(1, None).Check());
        // An answer left over from one window is not taken in the next.
        await Run("P-IDENTIFY.WINDOW", "after-the-window", nonConfigured.Act(), Wait(100, None).Check(), Frame(NonConfiguredSlave).Check(),
            nonConfigured.Check(), Wait(100, None).Check());
    }

    [Fact]
    public async Task Activation_Returns_When_Both_Periods_Have_Passed()
    {
        Step activate = Call(Master.Call.ActivateBitTiming, [100, 0], Sent("1564000000000000"));
        await Run("P-ACTIVATE.PERIODS", "two-periods", activate.Act(), Wait(99).Check(), Wait(1).Check(), Wait(99).Check(), Wait(1, Done).Check());
        await Run("P-ACTIVATE.PERIODS", "zero", Call(Master.Call.ActivateBitTiming, [0, 0], Sent("1500000000000000"), Done).Act());
        await Run("P-ACTIVATE.PERIODS", "then-a-service", activate.Act(), Wait(200, Done).Check(), Call(Master.Call.Store, Sent("1700000000000000")).Check(),
            Answer("1700000000000000", Ok).Check());
    }

    [Fact]
    public async Task A_Master_That_Keeps_Its_Bit_Rate_Sends_Waiting_Right_Behind_The_Activation()
    {
        await Run("P-ACTIVATE.WAITING", "100-ms", Call(Master.Call.ActivateBitTiming, [100, 1], Sent("1564000000000000"), Sent("0400000000000000")).Act(),
            Wait(100).Check(), Wait(99).Check(), Wait(1, Done).Check());
        await Run("P-ACTIVATE.WAITING", "zero-is-refused", Call(Master.Call.ActivateBitTiming, [0, 1], Refused).Act());
    }

    // ---- Fastscan ----

    private enum Mode { Scan, Match, Skip }

    // One LSS number of a scan as the application asks for it.
    private readonly record struct Part(Mode Mode = Mode.Scan, uint Value = 0, int KnownHighBits = 0);

    private readonly record struct Request(uint IdNumber, byte BitCheck, byte LssSub, byte LssNext, bool Answered)
    {
        internal string Data => $"51{Le(IdNumber)}{BitCheck:X2}{LssSub:X2}{LssNext:X2}";
    }

    // The slave's side, Figure 25: it answers while it is on the number the request names and the
    // bits from BitCheck up match, and takes LSSNext as its position whenever it answers. BitCheck
    // 80h puts it back to the vendor-ID. A slave that has gone, alive false, answers nothing.
    private sealed class Slave(uint vendor, uint product, uint revision, uint serial)
    {
        private readonly uint[] _address = [vendor, product, revision, serial];
        private int _position = 0xFF;

        internal bool Configuration { get; private set; }

        internal bool Answers(uint idNumber, byte bitCheck, byte lssSub, byte lssNext)
        {
            if (Configuration) return false;
            if (bitCheck == 0x80)
            {
                _position = 0;
                return true;
            }
            if (_position != lssSub || (_address[lssSub] ^ idNumber) >> bitCheck != 0) return false;
            _position = lssNext;
            if (bitCheck == 0 && lssNext < lssSub) Configuration = true;
            return true;
        }
    }

    // The master's side, clause 6.7.3 with Figures 26 and 27 and annex A.3.4: the requests of one
    // scan for the slaves on the bus, and what the scan tells the application. answeredUntil cuts
    // the slaves off after that many requests, for a slave that leaves in the middle of a scan.
    private static (List<Request> Requests, string Result) Reference(Slave[] slaves, Part[] parts, int answeredUntil = int.MaxValue)
    {
        var requests = new List<Request>();
        bool Ask(uint idNumber, int bitCheck, int lssSub, int lssNext)
        {
            bool answered = false;
            if (requests.Count < answeredUntil)
                foreach (var slave in slaves) answered |= slave.Answers(idNumber, (byte)bitCheck, (byte)lssSub, (byte)lssNext);
            requests.Add(new Request(idNumber, (byte)bitCheck, (byte)lssSub, (byte)lssNext, answered));
            return answered;
        }

        if (!Ask(0, 0x80, 0, 0)) return (requests, Master.Returned.None);
        var found = new uint[4];
        string Address() => string.Join(" ", found.Select(number => $"{number:X8}"));
        for (int sub = 0; sub < 4; sub++)
        {
            var part = parts[sub];
            if (part.Mode == Mode.Skip) continue;
            int next = sub + 1;
            while (next < 4 && parts[next].Mode == Mode.Skip) next++;
            if (next == 4) next = 0;

            uint idNumber = 0;
            if (part.Mode == Mode.Match || part.KnownHighBits == 32)
                idNumber = part.Value;
            else
            {
                int unknown = 32 - part.KnownHighBits;
                if (part.KnownHighBits > 0)
                {
                    idNumber = part.Value & (0xFFFFFFFFu << unknown);
                    if (!Ask(idNumber, unknown, sub, sub)) return (requests, $"no match {Address()}");
                }
                for (int bit = unknown - 1; bit >= 0; bit--)
                    if (!Ask(idNumber, bit, sub, sub)) idNumber |= 1u << bit;
            }
            if (!Ask(idNumber, 0, sub, next)) return (requests, $"no match {Address()}");
            found[sub] = idNumber;
        }
        return (requests, $"{Master.Returned.Found} {Address()}");
    }

    private static readonly Part[] All = [new(), new(), new(), new()];

    private static uint[] Arguments(Part[] parts) => parts.SelectMany(part => new[] { (uint)part.Mode, part.Value, (uint)part.KnownHighBits }).ToArray();

    // The vector of one scan: the call, then for every request the answer where the reference says
    // a slave answers, and the response window. The window is 50 ms and there is no cycle time, so
    // that the next request is what the end of the window shows.
    private static (Step[] Steps, List<Request> Requests, string Result) Scan(Slave[] slaves, Part[] parts, int answeredUntil = int.MaxValue)
    {
        var (requests, result) = Reference(slaves, parts, answeredUntil);
        var steps = new List<Step> { Call(Master.Call.Fastscan, Arguments(parts), Sent(requests[0].Data)).Act() };
        for (int i = 0; i < requests.Count; i++)
        {
            if (requests[i].Answered) steps.Add(Frame(IdentifySlave).Check());
            steps.Add(Wait(50, i + 1 < requests.Count ? Sent(requests[i + 1].Data) : Returned(result)).Check());
        }
        return (steps.ToArray(), requests, result);
    }

    private static readonly LssMasterOptions NoCycleTime = new() { FastscanCycleTime = TimeSpan.Zero };

    private static Task RunScan(string rule, string vector, Step[] steps) => RunWith(NoCycleTime, rule, vector, steps);

    private static Slave One(uint vendor = Vendor, uint product = Product, uint revision = Revision, uint serial = Serial) =>
        new(vendor, product, revision, serial);

    [Fact]
    public async Task A_Fastscan_Request_Carries_IdNumber_BitCheck_LssSub_And_LssNext()
    {
        // Written out, not taken from the reference: the reset, the first bit cycle, and the complete
        // serial number 0A0B0C0Dh that ends a scan in which the other three numbers are known.
        await RunWith(NoCycleTime, "FS.FORMAT", "written-out",
            Call(Master.Call.Fastscan, Arguments([new(Mode.Match, Vendor), new(Mode.Match, Product), new(Mode.Match, Revision), new(Mode.Match, Serial)]),
                Sent("5100000000800000")).Act(),
            Frame(IdentifySlave).Check(), Wait(50, Sent("5144332211000001")).Check(),
            Frame(IdentifySlave).Check(), Wait(50, Sent("5188776655000102")).Check(),
            Frame(IdentifySlave).Check(), Wait(50, Sent("5102000100000203")).Check(),
            Frame(IdentifySlave).Check(), Wait(50, Sent("510D0C0B0A000300")).Check(),
            Frame(IdentifySlave).Check(), Wait(50, Returned($"found {Vendor:X8} {Product:X8} {Revision:X8} {Serial:X8}")).Check());
        await RunWith(NoCycleTime, "FS.FORMAT", "the-first-bit", Call(Master.Call.Fastscan, Arguments(All), Sent("5100000000800000")).Act(),
            Frame(IdentifySlave).Check(), Wait(50, Sent("51000000001F0000")).Check(), Wait(50, Sent("51000000801E0000")).Check());
    }

    [Fact]
    public async Task A_Fastscan_Starts_With_BitCheck_80h()
    {
        await Run("FS.RESET", "nobody-answers", Call(Master.Call.Fastscan, Arguments(All), Sent("5100000000800000")).Act(), Wait(49).Check(), Wait(1, None).Check());
        var scan = Scan([One()], All);
        Assert.Equal((0u, (byte)0x80, (byte)0, (byte)0, true), (scan.Requests[0].IdNumber, scan.Requests[0].BitCheck, scan.Requests[0].LssSub, scan.Requests[0].LssNext, scan.Requests[0].Answered));
        await RunScan("FS.RESET", "a-slave-answers", scan.Steps);
    }

    [Theory]
    [InlineData("mixed-bits", Vendor, Product, Revision, Serial)]
    [InlineData("all-zero", 0u, 0u, 0u, 0u)]
    [InlineData("all-ones", 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu)]
    [InlineData("alternating", 0xAAAAAAAAu, 0x55555555u, 0x80000001u, 0x7FFFFFFEu)]
    public async Task A_Fastscan_Determines_Every_Number_Bit_By_Bit(string vector, uint vendor, uint product, uint revision, uint serial)
    {
        var scan = Scan([One(vendor, product, revision, serial)], All);
        Assert.Equal($"found {vendor:X8} {product:X8} {revision:X8} {serial:X8}", scan.Result);
        await RunScan("FS.BITS", vector, scan.Steps);
    }

    [Fact]
    public async Task Among_Several_Slaves_A_Fastscan_Finds_The_Smallest_Address()
    {
        // The two differ in bit 0 of the serial number alone; a third has another vendor-ID.
        var scan = Scan([One(serial: 0x0A0B0C0F), One(serial: 0x0A0B0C0E), One(vendor: 0x11223345)], All);
        Assert.Equal($"found {Vendor:X8} {Product:X8} {Revision:X8} 0A0B0C0E", scan.Result);
        await RunScan("FS.BITS", "three-slaves", scan.Steps);

        // Slaves that differ early: the one with a 0 in the higher bit wins, whatever follows.
        scan = Scan([One(vendor: 0x40000000), One(vendor: 0x3FFFFFFF)], All);
        Assert.StartsWith("found 3FFFFFFF", scan.Result);
        await RunScan("FS.BITS", "decided-by-a-high-bit", scan.Steps);
    }

    [Theory]
    [InlineData("every-number-ends-in-0", 0x11223344u, 0x55667788u, 0x00010002u, 0x0A0B0C0Eu)]
    [InlineData("every-number-ends-in-1", 0x11223345u, 0x55667789u, 0x00010003u, 0x0A0B0C0Du)]
    public async Task A_Fastscan_Sends_The_Complete_Number_After_Its_32_Bits_Always(string vector, uint vendor, uint product, uint revision, uint serial)
    {
        var scan = Scan([One(vendor, product, revision, serial)], All);
        // What the reference has to say for this rule, stated once more without it: 133 requests,
        // and request 33 of each number is the complete number with BitCheck 0.
        Assert.Equal(1 + 4 * 33, scan.Requests.Count);
        uint[] address = [vendor, product, revision, serial];
        for (int sub = 0; sub < 4; sub++)
            Assert.Equal((address[sub], (byte)0, (byte)sub), (scan.Requests[33 * (sub + 1)].IdNumber, scan.Requests[33 * (sub + 1)].BitCheck, scan.Requests[33 * (sub + 1)].LssSub));
        await RunScan("FS.COMPLETE", vector, scan.Steps);
    }

    [Fact]
    public async Task A_Fastscan_Names_The_Next_Number_Only_With_The_Complete_One()
    {
        var scan = Scan([One()], All);
        for (int sub = 0; sub < 4; sub++)
        {
            var cycles = scan.Requests.Skip(1 + 33 * sub).Take(33).ToArray();
            Assert.All(cycles.Take(32), cycle => Assert.Equal((sub, sub), (cycle.LssSub, cycle.LssNext)));
            Assert.Equal((sub, sub == 3 ? 0 : sub + 1), (cycles[32].LssSub, cycles[32].LssNext));
        }
        await RunScan("FS.NEXT", "one-slave", scan.Steps);
        await RunScan("FS.ORDER", "one-slave", scan.Steps);
    }

    [Fact]
    public async Task A_Fastscan_Ends_With_LssNext_0_And_Has_Found_The_Slave()
    {
        var slave = One();
        var scan = Scan([slave], All);
        var last = scan.Requests[^1];
        Assert.Equal((Serial, (byte)0, (byte)3, (byte)0, true), (last.IdNumber, last.BitCheck, last.LssSub, last.LssNext, last.Answered));
        Assert.True(slave.Configuration);
        await RunScan("FS.LAST", "one-slave", scan.Steps);

        // Two slaves: the last request switches the one found and leaves the other.
        var smaller = One(serial: 0x0A0B0C0C);
        var larger = One();
        scan = Scan([larger, smaller], All);
        Assert.Equal((true, false), (smaller.Configuration, larger.Configuration));
        await RunScan("FS.LAST", "two-slaves", scan.Steps);
    }

    [Fact]
    public async Task Every_Fastscan_Request_Has_Its_Whole_Window()
    {
        Step start = Call(Master.Call.Fastscan, Arguments(All), Sent("5100000000800000"));
        // The answer comes at once, and the next request still waits for the end of the window and the cycle time.
        await Run("P-FS.WINDOW", "answered-at-once", start.Act(), Frame(IdentifySlave).Act(), Wait(49).Check(), Wait(1).Check(),
            Wait(1, Sent("51000000001F0000")).Check());
        await Run("P-FS.WINDOW", "answered-late", start.Act(), Wait(49).Act(), Frame(IdentifySlave).Act(), Wait(1).Check(), Wait(1, Sent("51000000001F0000")).Check());
        await Run("P-FS.WINDOW", "several-answers", start.Act(), Frame(IdentifySlave).Act(), Frame(IdentifySlave).Act(), Wait(50).Check(),
            Wait(1, Sent("51000000001F0000")).Check(), Wait(50).Check(), Wait(1, Sent("51000000801E0000")).Check());
        // An answer after the window is not the answer to the next request: bit 31 stays unanswered and is set.
        await Run("P-FS.WINDOW", "an-answer-after-the-window", start.Act(), Frame(IdentifySlave).Act(), Wait(50).Check(), Frame(IdentifySlave).Check(),
            Wait(1, Sent("51000000001F0000")).Check(), Wait(50).Check(), Wait(1, Sent("51000000801E0000")).Check());
        await RunWith(new LssMasterOptions { FastscanTimeout = TimeSpan.FromMilliseconds(10), FastscanCycleTime = TimeSpan.FromMilliseconds(5) },
            "P-FS.WINDOW", "set-to-10-and-5-ms", start.Act(), Frame(IdentifySlave).Act(), Wait(10).Check(), Wait(4).Check(), Wait(1, Sent("51000000001F0000")).Check());
    }

    [Fact]
    public async Task A_Fastscan_Whose_Complete_Number_Is_Not_Answered_Has_No_Match()
    {
        // The slave answers the reset and the 32 bit cycles of the vendor-ID and is gone for the complete number.
        var scan = Scan([One()], All, answeredUntil: 33);
        Assert.Equal("no match 00000000 00000000 00000000 00000000", scan.Result);
        Assert.Equal(34, scan.Requests.Count);
        await RunScan("P-FS.NO-MATCH", "gone-before-the-complete-vendor-id", scan.Steps);

        // Gone in the middle of the product code: every later bit is set, and the complete number finds nobody.
        scan = Scan([One()], All, answeredUntil: 40);
        Assert.Equal($"no match {Vendor:X8} 00000000 00000000 00000000", scan.Result);
        await RunScan("P-FS.NO-MATCH", "gone-in-the-product-code", scan.Steps);
    }

    [Fact]
    public async Task A_Fastscan_Uses_What_Is_Known_Of_The_Address()
    {
        // Annex A.3.4: the upper 16 bits of the product code and the whole revision number are known.
        Part[] known = [new(), new(Mode.Scan, 0x54730000, 16), new(Mode.Match, 0x00010001), new()];
        var scan = Scan([One(product: 0x54731234, revision: 0x00010001)], known);
        Assert.Equal(1 + 33 + (1 + 16 + 1) + 1 + 33, scan.Requests.Count);
        Assert.Equal("5100007354100101", scan.Requests[34].Data);
        Assert.Equal("5101000100000203", scan.Requests[52].Data);
        await RunScan("P-FS.KNOWN", "prefix-and-match", scan.Steps);

        // A prefix no slave has: the one request for it is not answered and the scan ends.
        scan = Scan([One(product: 0x54741234)], [new(), new(Mode.Scan, 0x54730000, 16), new(), new()]);
        Assert.Equal($"no match {Vendor:X8} 00000000 00000000 00000000", scan.Result);
        await RunScan("P-FS.KNOWN", "prefix-nobody-has", scan.Steps);

        // The serial number left out: the revision number is the last one and ends the scan with LSSNext 0.
        var slave = One();
        scan = Scan([slave], [new(), new(), new(), new(Mode.Skip)]);
        Assert.Equal((byte)0, scan.Requests[^1].LssNext);
        Assert.Equal((byte)2, scan.Requests[^1].LssSub);
        Assert.True(slave.Configuration);
        await RunScan("P-FS.KNOWN", "serial-number-left-out", scan.Steps);

        scan = Scan([One()], [new(), new(Mode.Skip), new(Mode.Skip), new()]);
        Assert.Equal($"found {Vendor:X8} 00000000 00000000 {Serial:X8}", scan.Result);
        await RunScan("P-FS.KNOWN", "two-left-out", scan.Steps);

        // All 32 bits given as a prefix are a known number.
        scan = Scan([One()], [new(Mode.Scan, Vendor, 32), new(Mode.Match, Product), new(Mode.Match, Revision), new(Mode.Match, Serial)]);
        Assert.Equal(5, scan.Requests.Count);
        await RunScan("P-FS.KNOWN", "everything-known", scan.Steps);
    }

    [Fact]
    public async Task A_Fastscan_That_Cannot_Select_One_Slave_Is_Refused()
    {
        await Run("P-FS.REFUSED", "vendor-id-left-out", Call(Master.Call.Fastscan, Arguments([new(Mode.Skip), new(), new(), new()]), Refused).Act());
        await Run("P-FS.REFUSED", "three-left-out", Call(Master.Call.Fastscan, Arguments([new(), new(Mode.Skip), new(Mode.Skip), new(Mode.Skip)]), Refused).Act());
        await Run("P-FS.REFUSED", "33-known-bits", Call(Master.Call.Fastscan, Arguments([new(Mode.Scan, 0, 33), new(), new(), new()]), Refused).Act());
        await Run("P-FS.REFUSED", "then-a-scan", Call(Master.Call.Fastscan, Arguments([new(Mode.Skip), new(), new(), new()]), Refused).Act(),
            Call(Master.Call.Fastscan, Arguments(All), Sent("5100000000800000")).Check());
    }
}
