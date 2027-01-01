using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-002. Vectors for the cia1301.nmt.manager register. The device has node-ID 0Ah and the
// application requests the NMT service of it; the script is that application. Every frame is
// written out from Figure 15 with Table 8 of CiA 1301 v1.1.0.
public class Cia1301NmtManagerReplayTests
{
    private const byte Id = 0x0A, Other = 0x0B, All = 0x00;
    private const byte Start = 0x01, Stop = 0x02, PreOp = 0x80, ResetNode = 0x81, ResetComm = 0x82;

    private static Task Run(string rule, string vector, params Step[] steps) => RunWith(null, rule, vector, steps);

    private static Task RunWith(CanOpenFdNodeOptions? options, string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.NmtManager, rule, vector, () => new Node(Id, options), steps);

    private static readonly Node.Observation BootUp = new Node.Wire(0x70A, "00"), Done = new Node.Returned(Node.Returned.Done),
        Refused = new Node.Returned(Node.Returned.Refused), Unavailable = new Node.Returned(Node.Returned.Unavailable),
        NotTransmitted = new Node.Returned(Node.Returned.NotTransmitted);

    private static Node.Observation Enters(string state) => new Node.State(state);

    private static Node.Observation Sent(byte commandSpecifier, byte address, string format = Node.Fd) =>
        new Node.Wire(0x000, $"{commandSpecifier:X2}{address:X2}", format);

    private static Step Up() => new(new Node.PowerOn(), BootUp, Enters(Node.PreOperational));

    private static Step Request(byte commandSpecifier, byte address, params Node.Observation[] seen) =>
        new(new Node.Request(commandSpecifier, address), seen);

    // A request that leaves for another device: the frame, and the service returns.
    private static Step Leaves(byte commandSpecifier, byte address) => Request(commandSpecifier, address, Sent(commandSpecifier, address), Done);

    private static Step Received(byte commandSpecifier, byte address, params Node.Observation[] seen) =>
        new(new Node.Frame(0x000, $"{commandSpecifier:X2}{address:X2}"), seen);

    private static Step Is(string state) => new(new Node.Probe(), new Node.Now(state));

    private static Step Bus(bool confirms) => new(new Node.Bus(confirms));

    // A bus that confirms by the echo of the frame and hands the echo back, at once or when released.
    private static Step EchoingBus(bool holds = false) => new(new Node.Bus(Confirms: true, Echoes: true, Holds: holds));

    private static Step Release(params Node.Observation[] seen) => new(new Node.Release(), seen);

    // A frame the bus marks as sent by this host: the request of another device on the same service.
    private static Step Sibling(byte commandSpecifier, byte address, params Node.Observation[] seen) =>
        new(new Node.Frame(0x000, $"{commandSpecifier:X2}{address:X2}", Node.Fd, Echo: true), seen);

    private static readonly Node.Observation[] Reset = [Enters(Node.Initialization), BootUp, Enters(Node.PreOperational)];

    // What the device makes of a request it carries out itself, from pre-operational.
    private static Node.Observation[] Own(byte commandSpecifier) => commandSpecifier switch
    {
        Start => [Enters(Node.Operational)],
        Stop => [Enters(Node.Stopped)],
        PreOp => [],
        _ => [Enters(Node.Initialization), BootUp, Enters(Node.PreOperational)],
    };

    private static string After(byte commandSpecifier) => commandSpecifier switch
    {
        Start => Node.Operational,
        Stop => Node.Stopped,
        _ => Node.PreOperational,
    };

    // ---- The requests ----

    [Theory]
    [InlineData(Start, "REQUEST.START")]
    [InlineData(Stop, "REQUEST.STOP")]
    [InlineData(PreOp, "REQUEST.PREOP")]
    [InlineData(ResetNode, "REQUEST.RESET.NODE")]
    [InlineData(ResetComm, "REQUEST.RESET.COMM")]
    public async Task A_Request_For_A_Node_Id_Is_The_Command_Specifier_And_The_Node_Id_On_Can_Id_0(byte commandSpecifier, string rule)
    {
        foreach (byte nodeId in new byte[] { 0x01, Other, 0x7F })
            await Run(rule, $"to-{nodeId:x2}", Up(), Leaves(commandSpecifier, nodeId).Act());
    }

    [Theory]
    [InlineData(Start)]
    [InlineData(Stop)]
    [InlineData(PreOp)]
    [InlineData(ResetNode)]
    [InlineData(ResetComm)]
    public Task A_Request_For_All_Devices_Carries_The_Address_0(byte commandSpecifier) =>
        Run("REQUEST.ALL", $"{commandSpecifier:x2}", Up(),
            Request(commandSpecifier, All, [Sent(commandSpecifier, All), .. Own(commandSpecifier), Done]).Act());

    [Fact]
    public async Task A_Request_Is_A_Can_Fd_Frame_In_Base_Format_Two_Bytes_Long()
    {
        await Run("REQUEST.FORMAT", "without-bit-rate-switching", Up(), Request(Start, Other, Sent(Start, Other, Node.Fd), Done).Act());
        await RunWith(new CanOpenFdNodeOptions { BitRateSwitch = true }, "REQUEST.FORMAT", "with-bit-rate-switching",
            new Step(new Node.PowerOn(), new Node.Wire(0x70A, "00", Node.FdBrs), Enters(Node.PreOperational)),
            Request(Start, Other, Sent(Start, Other, Node.FdBrs), Done).Act());
    }

    [Fact]
    public Task Requests_Leave_In_The_Order_Requested_And_Wait_For_No_Response() =>
        Run("REQUEST.UNCONFIRMED", "five-in-a-row", Up(),
            Leaves(Start, Other).Act(), Leaves(Stop, 0x0C).Act(), Leaves(PreOp, Other).Act(), Leaves(ResetNode, 0x0C).Act(),
            Leaves(ResetComm, 0x7F).Act(), Is(Node.PreOperational).Check());

    [Fact]
    public async Task The_Service_Is_There_In_Every_Communicating_State()
    {
        await Run("REQUEST.STATES", "pre-operational", Up(), Leaves(Start, Other).Act(), Is(Node.PreOperational).Check());
        await Run("REQUEST.STATES", "operational", Up(), Received(Start, Id, Enters(Node.Operational)),
            Leaves(Stop, Other).Act(), Is(Node.Operational).Check());
        await Run("REQUEST.STATES", "stopped", Up(), Received(Stop, Id, Enters(Node.Stopped)),
            Leaves(Start, Other).Act(), Is(Node.Stopped).Check());
    }

    [Theory]
    [InlineData(Start, Other)]
    [InlineData(Start, All)]
    [InlineData(ResetNode, Id)]
    public Task Nothing_Is_Requested_Before_The_Boot_Up_Message_Was_Transmitted(byte commandSpecifier, byte address) =>
        Run("REQUEST.INITIALIZATION", $"{commandSpecifier:x2}-to-{address:x2}",
            Bus(confirms: false),
            new Step(new Node.PowerOn(), new Node.Unconfirmed(0x70A, "00")),
            Request(commandSpecifier, address, Unavailable).Act(),
            Is(Node.Initialization).Check(),
            // The device comes up as if nothing had been asked.
            Bus(confirms: true).Check(),
            new Step(new Node.Advance(1000), BootUp, Enters(Node.PreOperational)).Check(),
            Is(Node.PreOperational).Check());

    // ---- What the device refuses ----

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x03)]
    [InlineData(0x7F)]
    [InlineData(0x83)]
    [InlineData(0xFF)]
    public async Task A_Reserved_Command_Specifier_Is_Refused(byte commandSpecifier)
    {
        foreach (byte address in new[] { Other, All, Id })
            await Run("P-REQUEST.CS", $"{commandSpecifier:x2}-to-{address:x2}", Up(), Request(commandSpecifier, address, Refused).Act(),
                Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(0x80)]
    [InlineData(0x8A)]
    [InlineData(0xFF)]
    public async Task A_Reserved_Address_Is_Refused(byte address)
    {
        foreach (byte commandSpecifier in new[] { Start, ResetNode })
            await Run("P-REQUEST.ADDRESS", $"{commandSpecifier:x2}-to-{address:x2}", Up(), Request(commandSpecifier, address, Refused).Act(),
                Is(Node.PreOperational).Check());
    }

    // ---- The manager's own state ----

    [Theory]
    [InlineData(Start)]
    [InlineData(Stop)]
    [InlineData(PreOp)]
    [InlineData(ResetNode)]
    [InlineData(ResetComm)]
    public async Task The_Device_Carries_Out_Its_Own_Request(byte commandSpecifier)
    {
        await Run("P-REQUEST.OWN", $"{commandSpecifier:x2}-to-its-node-id", Up(),
            Request(commandSpecifier, Id, [Sent(commandSpecifier, Id), .. Own(commandSpecifier), Done]).Act(), Is(After(commandSpecifier)).Check());
        await Run("P-REQUEST.OWN", $"{commandSpecifier:x2}-to-all", Up(),
            Request(commandSpecifier, All, [Sent(commandSpecifier, All), .. Own(commandSpecifier), Done]).Act(), Is(After(commandSpecifier)).Check());
    }

    [Fact]
    public Task The_Device_Carries_Out_Its_Own_Requests_One_After_The_Other() =>
        Run("P-REQUEST.OWN", "start-stop-start-pre-operational", Up(),
            Request(Start, All, Sent(Start, All), Enters(Node.Operational), Done).Act(),
            Request(Stop, Id, Sent(Stop, Id), Enters(Node.Stopped), Done).Act(),
            // The state it is in: the frame leaves all the same, and the device ignores it as a server would.
            Request(Stop, All, Sent(Stop, All), Done).Act(),
            Request(Start, Id, Sent(Start, Id), Enters(Node.Operational), Done).Act(),
            Request(PreOp, All, Sent(PreOp, All), Enters(Node.PreOperational), Done).Act(),
            Is(Node.PreOperational).Check());

    // ---- The device's own request, handed back by the bus ----

    [Theory]
    [InlineData(Start)]
    [InlineData(Stop)]
    [InlineData(PreOp)]
    [InlineData(ResetNode)]
    [InlineData(ResetComm)]
    public async Task On_A_Bus_That_Echoes_The_Device_Carries_Out_Its_Own_Request_Once(byte commandSpecifier)
    {
        foreach (byte address in new[] { All, Id })
            await Run("P-REQUEST.ECHO", $"{commandSpecifier:x2}-to-{address:x2}", Up(), EchoingBus(),
                Request(commandSpecifier, address, [Sent(commandSpecifier, address), .. Own(commandSpecifier), Done]).Act(),
                Is(After(commandSpecifier)).Check());
    }

    [Fact]
    public async Task The_Device_Carries_Its_Own_Request_Out_When_It_Handles_The_Echo()
    {
        // The request returns when the bus has confirmed it. The echo is still to come, and with
        // it what the device makes of its own request.
        await Run("P-REQUEST.ECHO", "the-echo-comes-later", Up(), EchoingBus(holds: true),
            Request(ResetNode, All, Sent(ResetNode, All), Done).Act(),
            Is(Node.PreOperational).Act(),
            Release(Reset).Act(),
            Is(Node.PreOperational).Check());

        // In the order in which the frames reach the device: the stop of another device first,
        // then the device's own start.
        await Run("P-REQUEST.ECHO", "behind-another-devices-request", Up(), EchoingBus(holds: true),
            Request(Start, All, Sent(Start, All), Done).Act(),
            Received(Stop, Id, Enters(Node.Stopped)).Act(),
            Release(Enters(Node.Operational)).Act(),
            Is(Node.Operational).Check());

        // Two requests with the same content are two frames, and each is carried out.
        await Run("P-REQUEST.ECHO", "two-requests-two-echoes", Up(), EchoingBus(holds: true),
            Request(ResetComm, Id, Sent(ResetComm, Id), Done).Act(),
            Request(ResetComm, Id, Sent(ResetComm, Id), Done).Act(),
            Release([.. Reset, .. Reset]).Act(),
            Is(Node.PreOperational).Check());

        // And so is the same request of another device on the service, before or behind it.
        await Run("P-REQUEST.ECHO", "and-another-devices-echo", Up(), EchoingBus(),
            Sibling(ResetNode, All, Reset).Act(),
            Request(ResetNode, All, [Sent(ResetNode, All), .. Reset, Done]).Act(),
            Sibling(ResetNode, All, Reset).Act());
    }

    [Fact]
    public async Task A_Request_The_Bus_Did_Not_Confirm_By_An_Echo_Waits_For_None()
    {
        // Confirmed by acceptance: carried out at once, and an echo that follows is another device's.
        await Run("P-REQUEST.ECHO", "confirmed-by-acceptance", Up(),
            Request(ResetNode, All, [Sent(ResetNode, All), .. Reset, Done]).Act(),
            Sibling(ResetNode, All, Reset).Check());

        // Not confirmed: not carried out. Its frame reaches the bus after all, and then it is.
        await Run("P-REQUEST.ECHO", "not-confirmed-and-on-the-bus-after-all", Up(), Bus(confirms: false),
            Request(ResetNode, Id, new Node.Unconfirmed(0x000, "810A"), NotTransmitted).Act(),
            Is(Node.PreOperational).Act(),
            Bus(confirms: true).Check(),
            Sibling(ResetNode, Id, Reset).Check());

        // For another device: its echo concerns this one no more than the request did.
        await Run("P-REQUEST.ECHO", "for-another-device", Up(), EchoingBus(),
            Leaves(ResetNode, Other).Act(), Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(Start)]
    [InlineData(Stop)]
    [InlineData(ResetNode)]
    [InlineData(ResetComm)]
    public async Task A_Request_For_Another_Device_Leaves_The_Devices_Own_State(byte commandSpecifier)
    {
        foreach (byte nodeId in new byte[] { 0x01, Other, 0x7F })
            await Run("P-REQUEST.OTHER", $"{commandSpecifier:x2}-to-{nodeId:x2}", Up(), Leaves(commandSpecifier, nodeId).Act(),
                Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(Start, All)]
    [InlineData(ResetNode, All)]
    [InlineData(Stop, Id)]
    [InlineData(Start, Other)]
    public Task A_Request_That_Was_Not_Transmitted_Is_Reported_And_Not_Carried_Out(byte commandSpecifier, byte address) =>
        Run("P-REQUEST.FAILED", $"{commandSpecifier:x2}-to-{address:x2}", Up(),
            Bus(confirms: false),
            Request(commandSpecifier, address, new Node.Unconfirmed(0x000, $"{commandSpecifier:X2}{address:X2}"), NotTransmitted).Act(),
            Is(Node.PreOperational).Check(),
            // And the next one, transmitted, is carried out as ever.
            Bus(confirms: true).Check(),
            Request(Start, All, Sent(Start, All), Enters(Node.Operational), Done).Check());
}
