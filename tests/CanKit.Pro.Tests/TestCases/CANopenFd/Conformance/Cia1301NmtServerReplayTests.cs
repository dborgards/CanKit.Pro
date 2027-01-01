using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-001. Vectors for the cia1301.nmt.server register. The device has node-ID 0Ah unless a
// vector says otherwise; the script is the bus around it. Every frame is written out from Figure
// 15 with Table 8 and Figure 16 with Table 10 of CiA 1301 v1.1.0.
public class Cia1301NmtServerReplayTests
{
    private const byte Id = 0x0A, Other = 0x0B, All = 0x00;
    private const byte Start = 0x01, Stop = 0x02, PreOp = 0x80, ResetNode = 0x81, ResetComm = 0x82;

    private static readonly byte[] Commands = [Start, Stop, PreOp, ResetNode, ResetComm];

    private static Task Run(string rule, string vector, params Step[] steps) => RunWith(Id, null, rule, vector, steps);

    private static Task RunWith(byte nodeId, CanOpenFdNodeOptions? options, string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.NmtServer, rule, vector, () => new Node(nodeId, options), steps);

    private static Node.Observation BootUp(byte nodeId = Id, string format = Node.Fd) => new Node.Wire(0x700u + nodeId, "00", format);

    private static Node.Observation Lost(byte nodeId = Id) => new Node.Unconfirmed(0x700u + nodeId, "00");

    private static Node.Observation Enters(string state) => new Node.State(state);

    private static Step On(params Node.Observation[] seen) => new(new Node.PowerOn(), seen);

    // Switched on and in pre-operational.
    private static Step Up(byte nodeId = Id) => On(BootUp(nodeId), Enters(Node.PreOperational));

    private static Step Nmt(byte commandSpecifier, byte address, params Node.Observation[] seen) =>
        Bytes($"{commandSpecifier:X2}{address:X2}", seen);

    private static Step Bytes(string data, params Node.Observation[] seen) => new(new Node.Frame(0x000, data), seen);

    private static Step Is(string state) => new(new Node.Probe(), new Node.Now(state));

    private static Step Bus(bool confirms) => new(new Node.Bus(confirms));

    private static Step Wait(int milliseconds, params Node.Observation[] seen) => new(new Node.Advance(milliseconds), seen);

    // The steps that bring a device in pre-operational into a state, and the state a command leads to.
    private static Step[] Into(string state) => state switch
    {
        Node.PreOperational => [Up()],
        Node.Operational => [Up(), Nmt(Start, Id, Enters(Node.Operational))],
        Node.Stopped => [Up(), Nmt(Stop, Id, Enters(Node.Stopped))],
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    // What a command makes of a device in a state: nothing for the state it is in, a transition
    // otherwise, and for a reset the way through initialization.
    private static Node.Observation[] Effect(byte commandSpecifier, string from) => commandSpecifier switch
    {
        Start => from == Node.Operational ? [] : [Enters(Node.Operational)],
        Stop => from == Node.Stopped ? [] : [Enters(Node.Stopped)],
        PreOp => from == Node.PreOperational ? [] : [Enters(Node.PreOperational)],
        ResetNode or ResetComm => [Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)],
        _ => throw new ArgumentOutOfRangeException(nameof(commandSpecifier)),
    };

    private static string After(byte commandSpecifier) => commandSpecifier switch
    {
        Start => Node.Operational,
        Stop => Node.Stopped,
        _ => Node.PreOperational,
    };

    private static readonly string[] Communicating = [Node.PreOperational, Node.Operational, Node.Stopped];

    // ---- The state machine at power-on ----

    [Fact]
    public async Task At_Power_On_The_Device_Sends_Its_Boot_Up_Message_And_Is_Then_Pre_Operational()
    {
        await Run("FSA.POWER-ON", "node-0a", On(BootUp(), Enters(Node.PreOperational)).Act(), Is(Node.PreOperational).Check());
        // Nothing follows on its own.
        await Run("FSA.POWER-ON", "nothing-follows", On(BootUp(), Enters(Node.PreOperational)).Act(), Wait(60_000).Check(),
            Is(Node.PreOperational).Check());
    }

    [Fact]
    public async Task The_Device_Stays_In_Initialization_Until_Its_Boot_Up_Message_Was_Transmitted()
    {
        await Run("FSA.BOOT-UP.TRANSMITTED", "not-confirmed-then-confirmed",
            Bus(confirms: false),
            On(Lost()).Act(),
            Is(Node.Initialization).Act(),
            Wait(999).Act(),
            Is(Node.Initialization).Act(),
            Bus(confirms: true).Act(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Act(),
            Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x2A)]
    [InlineData(0x7F)]
    public Task The_Boot_Up_Message_Is_One_Zero_Byte_On_700h_Plus_The_Node_Id(byte nodeId) =>
        RunWith(nodeId, null, "BOOT-UP.FORMAT", $"node-{nodeId:x2}", On(BootUp(nodeId), Enters(Node.PreOperational)).Act());

    // ---- Frames ----

    [Fact]
    public async Task What_The_Device_Sends_Is_A_Can_Fd_Frame_In_Base_Format()
    {
        await Run("FRAME.FORMAT", "without-bit-rate-switching", On(BootUp(Id, Node.Fd), Enters(Node.PreOperational)).Act());
        await RunWith(Id, new CanOpenFdNodeOptions { BitRateSwitch = true }, "FRAME.FORMAT", "with-bit-rate-switching",
            On(BootUp(Id, Node.FdBrs), Enters(Node.PreOperational)).Act());
        // After a reset as at power-on.
        await RunWith(Id, new CanOpenFdNodeOptions { BitRateSwitch = true }, "FRAME.FORMAT", "after-a-reset",
            On(BootUp(Id, Node.FdBrs), Enters(Node.PreOperational)),
            Nmt(ResetComm, Id, Enters(Node.Initialization), BootUp(Id, Node.FdBrs), Enters(Node.PreOperational)).Act());
    }

    [Theory]
    [InlineData(Node.Fd, "without")]
    [InlineData(Node.FdBrs, "with")]
    public Task A_Request_Is_Carried_Out_With_And_Without_Bit_Rate_Switching(string format, string vector) =>
        Run("FRAME.BRS", $"{vector}-bit-rate-switching", Up(),
            new Step(new Node.Frame(0x000, "010A", format), Enters(Node.Operational)).Act(),
            new Step(new Node.Frame(0x000, "820A", format), Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act());

    [Fact]
    public async Task A_Classical_Frame_Is_No_Request()
    {
        await Run("P-FRAME.CLASSIC", "classical", Up(), new Step(new Node.Frame(0x000, "010A", Node.Classic)).Act(), Is(Node.PreOperational).Check());
        await Run("P-FRAME.CLASSIC", "classical-reset", Up(), new Step(new Node.Frame(0x000, "810A", Node.Classic)).Act(), Is(Node.PreOperational).Check());
        await Run("P-FRAME.CLASSIC", "remote", Up(), new Step(new Node.Frame(0x000, "", Node.Remote)).Act(), Is(Node.PreOperational).Check());
    }

    [Fact]
    public Task A_Frame_Of_The_Extended_Format_Is_No_Request() =>
        Run("P-FRAME.EXTENDED", "can-id-0-extended", Up(), new Step(new Node.Frame(0x000, "010A", Node.FdExtended)).Act(),
            Is(Node.PreOperational).Check());

    // ---- The NMT service ----

    // Every command from every communicating state in which it is a transition.
    public static TheoryData<byte, string> Transitions()
    {
        var data = new TheoryData<byte, string>();
        foreach (var (commandSpecifier, from) in Commands.SelectMany(commandSpecifier => Communicating
            .Where(from => Effect(commandSpecifier, from).Length != 0).Select(from => (commandSpecifier, from))))
            data.Add(commandSpecifier, from);
        return data;
    }

    private static string Rule(byte commandSpecifier) => commandSpecifier switch
    {
        Start => "NMT.START",
        Stop => "NMT.STOP",
        PreOp => "NMT.PREOP",
        ResetNode => "NMT.RESET.NODE",
        _ => "NMT.RESET.COMM",
    };

    [Theory]
    [MemberData(nameof(Transitions))]
    public Task A_Request_For_The_Device_Leads_To_Its_State(byte commandSpecifier, string from) =>
        Run(Rule(commandSpecifier), $"from-{from}",
            [.. Into(from), Nmt(commandSpecifier, Id, Effect(commandSpecifier, from)).Act(), Is(After(commandSpecifier)).Check()]);

    [Theory]
    [MemberData(nameof(Transitions))]
    public Task A_Request_For_All_Devices_Is_Carried_Out(byte commandSpecifier, string from) =>
        Run("NMT.ALL", $"{commandSpecifier:x2}-from-{from}",
            [.. Into(from), Nmt(commandSpecifier, All, Effect(commandSpecifier, from)).Act(), Is(After(commandSpecifier)).Check()]);

    [Theory]
    [InlineData(Other)]
    [InlineData(0x01)]
    [InlineData(0x7F)]
    public async Task A_Request_For_Another_Device_Is_Not_Carried_Out(byte address)
    {
        foreach (string from in Communicating)
            await Run("NMT.OTHER", $"to-{address:x2}-in-{from}",
                [.. Into(from), .. Commands.Select(commandSpecifier => Nmt(commandSpecifier, address).Act()), Is(from).Check()]);
    }

    [Theory]
    [InlineData(Node.PreOperational, PreOp)]
    [InlineData(Node.Operational, Start)]
    [InlineData(Node.Stopped, Stop)]
    public async Task A_Request_For_The_State_The_Device_Is_In_Is_Ignored(string state, byte commandSpecifier)
    {
        await Run("NMT.SAME", $"{state}-own-node-id", [.. Into(state), Nmt(commandSpecifier, Id).Act(), Is(state).Check()]);
        await Run("NMT.SAME", $"{state}-all", [.. Into(state), Nmt(commandSpecifier, All).Act(), Is(state).Check()]);
        // Ignored, and not remembered: the next request for another state is carried out as ever.
        byte next = commandSpecifier == Start ? Stop : Start;
        await Run("NMT.SAME", $"{state}-then-another", [.. Into(state), Nmt(commandSpecifier, Id).Act(), Nmt(commandSpecifier, Id).Act(),
            Nmt(next, Id, Enters(After(next))).Check()]);
    }

    [Fact]
    public async Task No_Request_Is_Carried_Out_Before_The_Boot_Up_Message_Was_Transmitted()
    {
        foreach (byte commandSpecifier in Commands)
            foreach (byte address in new[] { Id, All })
                await Run("NMT.INITIALIZATION", $"{commandSpecifier:x2}-to-{address:x2}",
                    Bus(confirms: false),
                    On(Lost()),
                    Nmt(commandSpecifier, address).Act(),
                    Is(Node.Initialization).Check(),
                    Bus(confirms: true).Check(),
                    // Only the boot-up message that was due anyway, and pre-operational whatever was asked.
                    Wait(1000, BootUp(), Enters(Node.PreOperational)).Check(),
                    Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(Start)]
    [InlineData(PreOp)]
    [InlineData(ResetNode)]
    [InlineData(ResetComm)]
    public Task In_Stopped_Every_Request_Is_Carried_Out(byte commandSpecifier) =>
        Run("NMT.STOPPED", $"{commandSpecifier:x2}",
            [.. Into(Node.Stopped), Nmt(commandSpecifier, Id, Effect(commandSpecifier, Node.Stopped)).Act(), Is(After(commandSpecifier)).Check()]);

    [Fact]
    public async Task A_Request_Another_Device_On_The_Same_Service_Sent_Is_Carried_Out()
    {
        foreach (string from in Communicating)
            foreach (byte commandSpecifier in Commands)
                await Run("P-NMT.ECHO", $"{commandSpecifier:x2}-in-{from}",
                    [.. Into(from), new Step(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}", Node.Fd, Echo: true), Effect(commandSpecifier, from)).Act(),
                        Is(After(commandSpecifier)).Check()]);
        await Run("P-NMT.ECHO", "for-all-devices", Up(),
            new Step(new Node.Frame(0x000, "0100", Node.FdBrs, Echo: true), Enters(Node.Operational)).Act());
        await Run("P-NMT.ECHO", "for-another-device", Up(),
            new Step(new Node.Frame(0x000, "010B", Node.Fd, Echo: true)).Act(), Is(Node.PreOperational).Check());
    }

    // ---- Frames on CAN-ID 000h that are not the protocol ----

    [Fact]
    public async Task A_Frame_Without_A_Data_Byte_Changes_Nothing()
    {
        foreach (string from in Communicating)
            await Run("NMT.EMPTY", $"in-{from}", [.. Into(from), Bytes("").Act(), Is(from).Check()]);
    }

    // The lengths a CAN FD data field can have above the two bytes of the protocol.
    [Theory]
    [InlineData(3, "00")]
    [InlineData(4, "00")]
    [InlineData(8, "FF")]
    [InlineData(12, "CC")]
    [InlineData(32, "00")]
    [InlineData(64, "CC")]
    public Task A_Request_With_Padding_Is_Carried_Out_By_Its_First_Two_Bytes(int length, string padding) =>
        Run("P-NMT.LONG", $"{length}-bytes-padding-{padding.ToLowerInvariant()}", Up(),
            Bytes("010A" + string.Concat(Enumerable.Repeat(padding, length - 2)), Enters(Node.Operational)).Act(), Is(Node.Operational).Check());

    [Fact]
    public async Task Padding_That_Looks_Like_A_Request_Is_Padding()
    {
        // Stop for another device, followed by bytes that read as a start for this one.
        await Run("P-NMT.LONG", "another-request-in-the-padding", Up(), Bytes("020B010A").Act(), Is(Node.PreOperational).Check());
        await Run("P-NMT.LONG", "address-in-the-third-byte", Up(), Bytes("01FF0A").Act(), Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData("01")]
    [InlineData("02")]
    [InlineData("81")]
    [InlineData("0A")]
    [InlineData("00")]
    public Task A_Command_Specifier_Without_An_Address_Is_Ignored(string data) =>
        Run("P-NMT.SHORT", data, [.. Into(Node.Operational), Bytes(data).Act(), Is(Node.Operational).Check()]);

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x03)]
    [InlineData(0x7F)]
    [InlineData(0x83)]
    [InlineData(0xFF)]
    public async Task A_Reserved_Command_Specifier_Is_Ignored(byte commandSpecifier)
    {
        foreach (string from in Communicating)
            await Run("P-NMT.CS", $"{commandSpecifier:x2}-in-{from}",
                [.. Into(from), Nmt(commandSpecifier, Id).Act(), Nmt(commandSpecifier, All).Act(), Is(from).Check()]);
    }

    [Theory]
    [InlineData(0x80)]
    [InlineData(0x8A)]
    [InlineData(0xFF)]
    public Task A_Reserved_Address_Is_Ignored(byte address) =>
        Run("P-NMT.ADDRESS", $"{address:x2}",
            [Up(), .. Commands.Select(commandSpecifier => Nmt(commandSpecifier, address).Act()), Is(Node.PreOperational).Check()]);

    // ---- What counts as transmitted, and what arrives in between ----

    [Fact]
    public async Task A_Confirmation_By_Acceptance_Or_By_Echo_Is_The_Transmission()
    {
        await Run("P-BOOT-UP.ACCEPTED", "by-acceptance", new Step(new Node.Bus(Confirms: true)),
            On(BootUp(), Enters(Node.PreOperational)).Act(), Is(Node.PreOperational).Check());
        await Run("P-BOOT-UP.ACCEPTED", "by-echo", new Step(new Node.Bus(Confirms: true, Echoes: true)),
            On(BootUp(), Enters(Node.PreOperational)).Act(), Is(Node.PreOperational).Check(),
            // Its own boot-up message, handed back, is nothing to it.
            Wait(5000).Check(), Is(Node.PreOperational).Check());
    }

    private static Step DeferringBus(bool confirms = true) => new(new Node.Bus(confirms, Defers: true));

    private static Step Confirmed(params Node.Observation[] seen) => new(new Node.Confirm(), seen);

    private static readonly Node.Observation WithTheBus = new Node.Handed(0x70A, "00");

    [Fact]
    public async Task A_Request_That_Follows_The_Boot_Up_Message_Faster_Than_Its_Confirmation_Is_Carried_Out()
    {
        await Run("P-NMT.EARLY", "start", DeferringBus(), On(WithTheBus),
            Nmt(Start, Id).Act(), Is(Node.Initialization).Act(),
            Confirmed(BootUp(), Enters(Node.PreOperational), Enters(Node.Operational)).Act(),
            Is(Node.Operational).Check());

        // Several, in the order they arrived; the one for another device among them is none.
        await Run("P-NMT.EARLY", "start-stop-for-another-start", DeferringBus(), On(WithTheBus),
            Nmt(Start, All).Act(), Nmt(Stop, Id).Act(), Nmt(PreOp, Other).Act(), Nmt(Start, Id).Act(),
            Confirmed(BootUp(), Enters(Node.PreOperational), Enters(Node.Operational), Enters(Node.Stopped), Enters(Node.Operational)).Act(),
            Is(Node.Operational).Check());

        // Enter pre-operational is the state the device comes up in: nothing to carry out.
        await Run("P-NMT.EARLY", "enter-pre-operational", DeferringBus(), On(WithTheBus),
            Nmt(PreOp, Id).Act(), Confirmed(BootUp(), Enters(Node.PreOperational)).Act(), Is(Node.PreOperational).Check());
    }

    [Fact]
    public async Task A_Reset_That_Follows_The_Boot_Up_Message_Is_Carried_Out_And_Ends_What_Arrived_With_It()
    {
        // The reset sends the next boot-up message, which is with the bus in its turn. What had
        // arrived behind the reset is part of the first round and is not kept for the second.
        await Run("P-NMT.EARLY", "reset-then-start", DeferringBus(), On(WithTheBus),
            Nmt(ResetComm, Id).Act(), Nmt(Start, Id).Act(),
            Confirmed(BootUp(), Enters(Node.PreOperational), Enters(Node.Initialization), WithTheBus).Act(),
            Confirmed(BootUp(), Enters(Node.PreOperational)).Act(),
            Is(Node.PreOperational).Check());
    }

    [Fact]
    public async Task Nothing_Is_Carried_Out_When_The_Boot_Up_Message_Is_Not_Confirmed()
    {
        await Run("P-NMT.EARLY", "not-confirmed", DeferringBus(confirms: false), On(WithTheBus),
            Nmt(Start, Id).Act(),
            Confirmed(Lost()).Act(),
            Is(Node.Initialization).Check(),
            // The next boot-up message is a new round: what arrived in the first is gone.
            new Step(new Node.Bus(Confirms: true)).Check(),
            Wait(1000, BootUp(), Enters(Node.PreOperational)).Check(),
            Is(Node.PreOperational).Check());
    }

    // ---- The boot-up message that was not transmitted ----

    [Fact]
    public async Task A_Boot_Up_Message_That_Was_Not_Transmitted_Is_Requested_Again_When_The_Interval_Has_Passed()
    {
        await Run("P-BOOT-UP.AGAIN", "default-1-s",
            Bus(confirms: false),
            On(Lost()),
            Wait(999).Act(),
            Wait(1, Lost()).Act(),
            Wait(999).Act(),
            Wait(1, Lost()).Act(),
            Bus(confirms: true).Act(),
            Wait(999).Act(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Act(),
            // Transmitted: none follows.
            Wait(10_000).Check(),
            Is(Node.PreOperational).Check());

        await RunWith(Id, new CanOpenFdNodeOptions { BootUpRetryInterval = TimeSpan.FromMilliseconds(250) }, "P-BOOT-UP.AGAIN", "configured-250-ms",
            Bus(confirms: false),
            On(Lost()),
            Wait(249).Act(),
            Wait(1, Lost()).Act(),
            Bus(confirms: true).Act(),
            Wait(249).Act(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(10_000).Check());
    }

    [Fact]
    public Task A_Reset_Whose_Boot_Up_Message_Was_Not_Transmitted_Asks_Again_Too() =>
        Run("P-BOOT-UP.AGAIN", "after-a-reset",
            Up(),
            Bus(confirms: false),
            Nmt(ResetNode, Id, Enters(Node.Initialization), Lost()).Act(),
            Wait(999).Act(),
            Bus(confirms: true).Act(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Act(),
            Is(Node.PreOperational).Check());
}
