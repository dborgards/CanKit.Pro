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

    // A bus that hands back what the device sends: marked as sent by this host or not, at once or
    // when released.
    private static Step ReturningBus(bool marked = true, bool holds = false) =>
        new(new Node.Bus(Confirms: true, Echoes: true, Holds: holds, Unmarked: !marked));

    private static Step Release(params Node.Observation[] seen) => new(new Node.Release(), seen);

    // A frame the bus marks as sent by this host: the request of another device on the same service.
    private static Step Sibling(byte commandSpecifier, byte address, params Node.Observation[] seen) =>
        new(new Node.Frame(0x000, $"{commandSpecifier:X2}{address:X2}", Node.Fd, Echo: true), seen);

    private static Step Local(byte commandSpecifier, params Node.Observation[] seen) => new(new Node.Local(commandSpecifier), seen);

    private static readonly Node.Observation[] Reset = [Enters(Node.Initialization), BootUp, Enters(Node.PreOperational)];

    private static readonly byte[] Commands = [Start, Stop, PreOp, ResetNode, ResetComm];

    // What the device makes of a command it carries out, from a state.
    private static Node.Observation[] Effect(byte commandSpecifier, string from = Node.PreOperational) => commandSpecifier switch
    {
        Start => from == Node.Operational ? [] : [Enters(Node.Operational)],
        Stop => from == Node.Stopped ? [] : [Enters(Node.Stopped)],
        PreOp => from == Node.PreOperational ? [] : [Enters(Node.PreOperational)],
        _ => Reset,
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
        Run("REQUEST.ALL", $"{commandSpecifier:x2}", Up(), Leaves(commandSpecifier, All).Act());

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
            Leaves(Start, Other).Act(), Leaves(Stop, 0x0C).Act(), Leaves(PreOp, All).Act(), Leaves(ResetNode, 0x0C).Act(),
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

    // ---- The request is the service on the bus ----

    [Theory]
    [InlineData(Start)]
    [InlineData(Stop)]
    [InlineData(ResetNode)]
    [InlineData(ResetComm)]
    public async Task On_A_Bus_That_Hands_Nothing_Back_A_Request_Leaves_The_Devices_Own_State(byte commandSpecifier)
    {
        foreach (byte address in new byte[] { All, Id, Other, 0x01, 0x7F })
            await Run("P-REQUEST.ONLY", $"{commandSpecifier:x2}-to-{address:x2}", Up(), Leaves(commandSpecifier, address).Act(),
                Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_A_Bus_That_Hands_The_Frame_Back_The_Device_Carries_Its_Own_Request_Out_Once(bool marked)
    {
        string kind = marked ? "marked" : "unmarked";
        foreach (byte commandSpecifier in Commands)
            foreach (byte address in new[] { All, Id })
                await Run("P-REQUEST.BACK", $"{commandSpecifier:x2}-to-{address:x2}-{kind}", Up(), ReturningBus(marked),
                    Request(commandSpecifier, address, [Sent(commandSpecifier, address), .. Effect(commandSpecifier), Done]).Act(),
                    Is(After(commandSpecifier)).Check());

        // For another device: what comes back concerns this one no more than the request did.
        await Run("P-REQUEST.BACK", $"for-another-device-{kind}", Up(), ReturningBus(marked),
            Leaves(ResetNode, Other).Act(), Is(Node.PreOperational).Check());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Device_Carries_Its_Own_Request_Out_When_It_Handles_What_Came_Back(bool marked)
    {
        string kind = marked ? "marked" : "unmarked";

        // The request returns when the bus has confirmed it. The frame is still to come back, and
        // with it what the device makes of its own request.
        await Run("P-REQUEST.BACK", $"it-comes-back-later-{kind}", Up(), ReturningBus(marked, holds: true),
            Request(ResetNode, All, Sent(ResetNode, All), Done).Act(),
            Is(Node.PreOperational).Act(),
            Release(Reset).Act(),
            Is(Node.PreOperational).Check());

        // In the order in which the frames reach the device: the stop of another device first,
        // then the device's own start.
        await Run("P-REQUEST.BACK", $"behind-another-devices-request-{kind}", Up(), ReturningBus(marked, holds: true),
            Request(Start, All, Sent(Start, All), Done).Act(),
            Received(Stop, Id, Enters(Node.Stopped)).Act(),
            Release(Enters(Node.Operational)).Act(),
            Is(Node.Operational).Check());

        // Two resets behind each other on the bus. The second is there before the device has
        // announced itself again, and is one from initialization for it as for every other device.
        await Run("P-REQUEST.BACK", $"two-resets-in-a-row-{kind}", Up(), ReturningBus(marked, holds: true),
            Request(ResetComm, Id, Sent(ResetComm, Id), Done).Act(),
            Request(ResetComm, Id, Sent(ResetComm, Id), Done).Act(),
            Release(Reset).Act(),
            Is(Node.PreOperational).Check());

        // The same request of another device on the service is a frame of its own, before and behind.
        await Run("P-REQUEST.BACK", $"and-another-devices-request-{kind}", Up(), ReturningBus(marked),
            Sibling(ResetNode, All, Reset).Act(),
            Request(ResetNode, All, [Sent(ResetNode, All), .. Reset, Done]).Act(),
            Sibling(ResetNode, All, Reset).Act());
    }

    [Theory]
    [InlineData(Start, All)]
    [InlineData(ResetNode, All)]
    [InlineData(Stop, Id)]
    [InlineData(Start, Other)]
    public Task A_Request_That_Was_Not_Transmitted_Is_Reported(byte commandSpecifier, byte address) =>
        Run("P-REQUEST.FAILED", $"{commandSpecifier:x2}-to-{address:x2}", Up(),
            Bus(confirms: false),
            Request(commandSpecifier, address, new Node.Unconfirmed(0x000, $"{commandSpecifier:X2}{address:X2}"), NotTransmitted).Act(),
            Is(Node.PreOperational).Check(),
            // And the next one, transmitted, leaves as ever.
            Bus(confirms: true).Check(),
            Leaves(Start, All).Check());

    [Fact]
    public Task A_Request_That_Was_Not_Confirmed_And_Is_On_The_Bus_After_All_Is_Carried_Out_When_It_Comes_Back() =>
        Run("P-REQUEST.FAILED", "on-the-bus-after-all", Up(), Bus(confirms: false),
            Request(ResetNode, Id, new Node.Unconfirmed(0x000, "810A"), NotTransmitted).Act(),
            Is(Node.PreOperational).Act(),
            Bus(confirms: true).Check(),
            Sibling(ResetNode, Id, Reset).Check());

    // ---- The local service ----

    public static TheoryData<byte, string> LocalCommands()
    {
        var data = new TheoryData<byte, string>();
        foreach (var (commandSpecifier, from) in Commands.SelectMany(commandSpecifier =>
            new[] { Node.PreOperational, Node.Operational, Node.Stopped }.Select(from => (commandSpecifier, from))))
            data.Add(commandSpecifier, from);
        return data;
    }

    private static Step[] Into(string state) => state switch
    {
        Node.Operational => [Up(), Received(Start, Id, Enters(Node.Operational))],
        Node.Stopped => [Up(), Received(Stop, Id, Enters(Node.Stopped))],
        _ => [Up()],
    };

    [Theory]
    [MemberData(nameof(LocalCommands))]
    public Task The_Local_Service_Carries_A_Command_Out_On_The_Device_And_Sends_Nothing(byte commandSpecifier, string from) =>
        Run("P-LOCAL.SERVICE", $"{commandSpecifier:x2}-in-{from}",
            [.. Into(from), Local(commandSpecifier, [.. Effect(commandSpecifier, from), Done]).Act(), Is(After(commandSpecifier)).Check()]);

    [Fact]
    public Task The_Local_Service_And_The_Request_Together_Are_How_A_Manager_Starts_A_Network_On_A_Bus_That_Hands_Nothing_Back() =>
        Run("P-LOCAL.SERVICE", "beside-a-request-for-all", Up(),
            Leaves(Start, All).Act(), Local(Start, Enters(Node.Operational), Done).Act(),
            Leaves(Stop, All).Act(), Local(Stop, Enters(Node.Stopped), Done).Act(),
            Is(Node.Stopped).Check());

    [Theory]
    [InlineData(Start)]
    [InlineData(ResetNode)]
    public Task The_Local_Service_Is_Not_There_In_Initialization(byte commandSpecifier) =>
        Run("P-LOCAL.INITIALIZATION", $"{commandSpecifier:x2}",
            Bus(confirms: false),
            new Step(new Node.PowerOn(), new Node.Unconfirmed(0x70A, "00")),
            Local(commandSpecifier, Unavailable).Act(),
            Is(Node.Initialization).Check(),
            Bus(confirms: true).Check(),
            new Step(new Node.Advance(1000), BootUp, Enters(Node.PreOperational)).Check(),
            Is(Node.PreOperational).Check());

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x03)]
    [InlineData(0x7F)]
    [InlineData(0x83)]
    [InlineData(0xFF)]
    public Task The_Local_Service_Refuses_A_Reserved_Command_Specifier(byte commandSpecifier) =>
        Run("P-LOCAL.CS", $"{commandSpecifier:x2}", Up(), Local(commandSpecifier, Refused).Act(), Is(Node.PreOperational).Check());
}
