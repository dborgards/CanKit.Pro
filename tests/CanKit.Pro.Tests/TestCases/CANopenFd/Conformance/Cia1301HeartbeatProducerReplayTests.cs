using System;
using System.Threading.Tasks;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-003. Vectors for the cia1301.heartbeat.producer register. The device has node-ID 0Ah;
// the script is the bus around it and the application on top of it. Every frame is written out
// from Figure 17 with Table 12 of CiA 1301 v1.1.0. Time is the script's: only a step that lets
// time pass moves it.
public class Cia1301HeartbeatProducerReplayTests
{
    private const byte Id = 0x0A;
    private const byte Start = 0x01, Stop = 0x02, PreOp = 0x80, ResetNode = 0x81, ResetComm = 0x82;
    private const uint CanId = 0x700u + Id;

    private static readonly string[] Communicating = [Node.PreOperational, Node.Operational, Node.Stopped];

    // A device whose producer heartbeat time is this at power-on.
    private static CanOpenFdNodeOptions PowerOnTime(int milliseconds, bool bitRateSwitch = false) =>
        new() { ProducerHeartbeatTime = TimeSpan.FromMilliseconds(milliseconds), BitRateSwitch = bitRateSwitch };

    private static Task Run(string rule, string vector, CanOpenFdNodeOptions? options, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.HeartbeatProducer, rule, vector, () => new Node(Id, options), steps);

    private static string Byte(string state) => state switch
    {
        Node.PreOperational => "7F",
        Node.Operational => "05",
        Node.Stopped => "04",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static Node.Observation Beat(string state = Node.PreOperational, string format = Node.Fd) => new Node.Wire(CanId, Byte(state), format);

    private static Node.Observation WithTheBus(string state = Node.PreOperational) => new Node.Handed(CanId, Byte(state));

    private static Node.Observation NotConfirmed(string state = Node.PreOperational) => new Node.Unconfirmed(CanId, Byte(state));

    private static Node.Observation BootUp(string format = Node.Fd) => new Node.Wire(CanId, "00", format);

    private static Node.Observation Enters(string state) => new Node.State(state);

    private static Node.Observation Done => new Node.Returned(Node.Returned.Done);

    private static Step On(params Node.Observation[] seen) => new(new Node.PowerOn(), seen);

    // Switched on and in pre-operational.
    private static Step Up() => On(BootUp(), Enters(Node.PreOperational));

    private static Step Nmt(byte commandSpecifier, params Node.Observation[] seen) => new(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}"), seen);

    private static Step Time(int milliseconds, params Node.Observation[] seen) => new(new Node.Producer(milliseconds), seen);

    private static Step Wait(int milliseconds, params Node.Observation[] seen) => new(new Node.Advance(milliseconds), seen);

    private static Step Bus(bool confirms, bool defers = false, bool echoes = false, bool unmarked = false) =>
        new(new Node.Bus(confirms, Echoes: echoes, Defers: defers, Unmarked: unmarked));

    private static Step Confirm(params Node.Observation[] seen) => new(new Node.Confirm(), seen);

    // The bus answers the send it was handed last, and leaves the older one unanswered.
    private static Step ConfirmNewest(params Node.Observation[] seen) => new(new Node.Confirm(Newest: true), seen);

    // The steps that bring a device that is up into a state, with the producer off.
    private static Step[] Into(string state) => state switch
    {
        Node.PreOperational => [Up()],
        Node.Operational => [Up(), Nmt(Start, Enters(Node.Operational))],
        Node.Stopped => [Up(), Nmt(Stop, Enters(Node.Stopped))],
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    // ---- The message ----

    [Fact]
    public async Task A_Heartbeat_Is_One_Byte_With_The_State_On_700h_Plus_The_Node_Id()
    {
        await Run("FORMAT", "each-state", PowerOnTime(100),
            Up(),
            Wait(100, Beat(Node.PreOperational)).Act(),
            Nmt(Start, Beat(Node.Operational), Enters(Node.Operational)).Act(),
            Wait(100, Beat(Node.Operational)).Check(),
            Nmt(Stop, Beat(Node.Stopped), Enters(Node.Stopped)).Check(),
            Wait(100, Beat(Node.Stopped)).Check());
        await Run("FORMAT", "with-bit-rate-switching", PowerOnTime(100, bitRateSwitch: true),
            On(BootUp(Node.FdBrs), Enters(Node.PreOperational)),
            Wait(100, Beat(Node.PreOperational, Node.FdBrs)).Act());
    }

    // ---- The cycle ----

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(250)]
    [InlineData(65535)]
    public async Task One_Heartbeat_Leaves_Per_Producer_Heartbeat_Time(int time)
    {
        await Run("CYCLE", $"every-{time}-ms", PowerOnTime(time),
            Up(),
            Wait(time, Beat()).Act(),
            Wait(time, Beat()).Check(),
            Wait(time, Beat()).Check(),
            Wait(time, Beat()).Check());
        if (time == 1) return;
        await Run("CYCLE", $"not-before-{time}-ms", PowerOnTime(time),
            Up(),
            Wait(time - 1).Act(),
            Wait(1, Beat()).Check(),
            Wait(time - 1).Check(),
            Wait(1, Beat()).Check());
    }

    [Fact]
    public async Task Without_A_Producer_Heartbeat_Time_No_Heartbeat_Leaves()
    {
        foreach (var state in Communicating)
        {
            await Run("OFF", $"zero-at-power-on-{state}", null,
                [.. Into(state), Wait(600_000).Act()]);
        }
        await Run("OFF", "set-back-to-zero", PowerOnTime(100),
            Up(),
            Wait(100, Beat()),
            Time(0, Done).Act(),
            Wait(600_000).Check());
        await Run("OFF", "zero-twice", null,
            Up(),
            Time(0, Done).Act(),
            Time(0, Done).Act(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task A_Producer_Heartbeat_Time_Set_In_A_Communicating_State_Starts_The_Heartbeat()
    {
        foreach (var state in Communicating)
        {
            await Run("START", $"set-in-{state}", null,
                [.. Into(state), Time(100, Done).Act(), Wait(100, Beat(state)).Check(), Wait(100, Beat(state)).Check()]);
        }
    }

    [Fact]
    public async Task The_Heartbeat_Goes_On_In_Every_Communicating_State()
    {
        await Run("STATES", "operational-then-stopped-then-pre-operational", PowerOnTime(100),
            Up(),
            Nmt(Start, Beat(Node.Operational), Enters(Node.Operational)).Act(),
            Wait(100, Beat(Node.Operational)).Check(),
            Wait(100, Beat(Node.Operational)).Check(),
            Nmt(Stop, Beat(Node.Stopped), Enters(Node.Stopped)).Check(),
            Wait(100, Beat(Node.Stopped)).Check(),
            Wait(100, Beat(Node.Stopped)).Check(),
            Nmt(PreOp, Beat(Node.PreOperational), Enters(Node.PreOperational)).Check(),
            Wait(100, Beat(Node.PreOperational)).Check(),
            Wait(100, Beat(Node.PreOperational)).Check());
    }

    [Fact]
    public async Task In_Initialization_No_Heartbeat_Leaves()
    {
        // The boot-up message is asked for again every second, and nothing else is sent.
        await Run("INITIALIZATION", "boot-up-not-transmitted", PowerOnTime(100),
            Bus(confirms: false),
            On(new Node.Unconfirmed(CanId, "00")),
            Wait(999).Act(),
            Wait(1, new Node.Unconfirmed(CanId, "00")).Check(),
            Wait(999).Check(),
            Bus(confirms: true).Check(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
        // A reset takes the device through initialization again, and the cycle with it.
        await Run("INITIALIZATION", "reset-with-an-unconfirmed-boot-up", PowerOnTime(100),
            Up(),
            Wait(100, Beat()),
            Bus(confirms: false),
            Nmt(ResetComm, Enters(Node.Initialization), new Node.Unconfirmed(CanId, "00")).Act(),
            Wait(999).Check(),
            Bus(confirms: true).Check(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
    }

    [Theory]
    [InlineData(ResetComm)]
    [InlineData(ResetNode)]
    public async Task A_Reset_Brings_Back_The_Power_On_Value_Of_The_Time(byte reset)
    {
        await Run("RESET", $"zero-at-power-on-cs-{reset:X2}", null,
            Up(),
            Time(100, Done),
            Wait(100, Beat()),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(600_000).Check());
        await Run("RESET", $"another-at-power-on-cs-{reset:X2}", PowerOnTime(200),
            Up(),
            Time(50, Done),
            Wait(50, Beat()),
            Wait(50, Beat()),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(199).Check(),
            Wait(1, Beat()).Check(),
            Wait(200, Beat()).Check());
        await Run("RESET", $"switched-off-after-power-on-cs-{reset:X2}", PowerOnTime(200),
            Up(),
            Time(0, Done),
            Wait(1000),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(200, Beat()).Check());
    }

    // ---- Choices the text leaves open ----

    [Fact]
    public async Task The_First_Heartbeat_Follows_One_Producer_Heartbeat_Time_After_The_Time_Was_Set()
    {
        foreach (var state in Communicating)
        {
            await Run("P-FIRST", $"set-in-{state}", null,
                [.. Into(state), Time(100, Done).Act(), Wait(99).Check(), Wait(1, Beat(state)).Check()]);
        }
        // Counted from when the time was set, wherever a cycle before it stood.
        await Run("P-FIRST", "after-time-has-passed", null,
            Up(),
            Wait(12_345),
            Time(100, Done).Act(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
    }

    [Fact]
    public async Task The_Boot_Up_Message_Stands_For_The_First_Heartbeat()
    {
        await Run("P-BOOT-UP", "power-on", PowerOnTime(100),
            On(BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
        await Run("P-BOOT-UP", "reset-in-the-middle-of-a-cycle", PowerOnTime(100),
            Up(),
            Wait(100, Beat()),
            Wait(40),
            Nmt(ResetNode, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(99).Check(),
            Wait(1, Beat()).Check(),
            Wait(100, Beat()).Check());
        // The boot-up message was transmitted a second after power-on: the cycle counts from there.
        await Run("P-BOOT-UP", "transmitted-late", PowerOnTime(100),
            Bus(confirms: false),
            On(new Node.Unconfirmed(CanId, "00")),
            Bus(confirms: true),
            Wait(1000, BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
    }

    [Fact]
    public async Task A_Heartbeat_That_Is_Late_Moves_None_After_It()
    {
        await Run("P-LATE", "late-by-less-than-a-time", PowerOnTime(100),
            Up(),
            Wait(150, Beat()).Act(),
            Wait(49).Check(),
            Wait(1, Beat()).Check(),
            Wait(100, Beat()).Check());
        await Run("P-LATE", "late-by-several-times", PowerOnTime(100),
            Up(),
            Wait(100, Beat()),
            // The places at 200, 300 and 400 ms are overdue at 450 ms: one heartbeat.
            Wait(350, Beat()).Act(),
            Wait(49).Check(),
            Wait(1, Beat()).Check(),
            Wait(100, Beat()).Check());
        await Run("P-LATE", "late-by-exactly-one-time", PowerOnTime(100),
            Up(),
            // The place at 100 ms is handled at 200 ms, where the next one is: one heartbeat for both.
            Wait(200, Beat()).Act(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
        await Run("P-LATE", "late-by-a-millisecond-less-than-a-time", PowerOnTime(100),
            Up(),
            Wait(199, Beat()).Act(),
            Wait(1, Beat()).Check(),
            Wait(100, Beat()).Check());
    }

    [Fact]
    public async Task A_Change_Of_State_Is_Announced_At_Once_And_Leaves_The_Cycle_Where_It_Is()
    {
        await Run("P-CHANGE", "by-a-request-on-the-bus", PowerOnTime(100),
            Up(),
            Wait(30),
            Nmt(Start, Beat(Node.Operational), Enters(Node.Operational)).Act(),
            Wait(69).Check(),
            Wait(1, Beat(Node.Operational)).Check(),
            Wait(60).Check(),
            Nmt(Stop, Beat(Node.Stopped), Enters(Node.Stopped)).Check(),
            Nmt(PreOp, Beat(Node.PreOperational), Enters(Node.PreOperational)).Check(),
            Wait(39).Check(),
            Wait(1, Beat(Node.PreOperational)).Check());
        await Run("P-CHANGE", "by-the-local-service", PowerOnTime(100),
            Up(),
            Wait(30),
            new Step(new Node.Local(Start), Beat(Node.Operational), Enters(Node.Operational), Done).Act(),
            Wait(69).Check(),
            Wait(1, Beat(Node.Operational)).Check());
        await Run("P-CHANGE", "request-for-the-state-the-device-is-in", PowerOnTime(100),
            Up(),
            Nmt(Start, Beat(Node.Operational), Enters(Node.Operational)),
            Nmt(Start).Act(),
            Wait(99).Check(),
            Wait(1, Beat(Node.Operational)).Check());
        await Run("P-CHANGE", "producer-off", null,
            Up(),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Nmt(Stop, Enters(Node.Stopped)).Act(),
            Nmt(PreOp, Enters(Node.PreOperational)).Act(),
            Wait(600_000).Check());
        await Run("P-CHANGE", "producer-switched-off", PowerOnTime(100),
            Up(),
            Time(0, Done),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task One_Heartbeat_Is_With_The_Bus_At_A_Time()
    {
        await Run("P-BUSY", "places-fall-due-meanwhile", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()).Act(),
            Wait(100).Act(),
            Wait(150).Act(),
            Confirm(Beat()).Act(),
            // The bus answered at 350 ms. The next place is at 400 ms.
            Wait(49).Check(),
            Wait(1, WithTheBus()).Check(),
            Confirm(Beat()).Check(),
            Wait(100, WithTheBus()).Check(),
            Confirm(Beat()).Check());
        await Run("P-BUSY", "state-changes-meanwhile", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Nmt(Stop, Enters(Node.Stopped)).Act(),
            // The heartbeat that was with the bus carries the state of when it was handed over.
            // What follows it is one heartbeat, with the state the device has now.
            Confirm(Beat(Node.PreOperational), WithTheBus(Node.Stopped)).Check(),
            Confirm(Beat(Node.Stopped)).Check(),
            Wait(100, WithTheBus(Node.Stopped)).Check(),
            Confirm(Beat(Node.Stopped)).Check());
        await Run("P-BUSY", "state-changes-and-a-place-falls-due-meanwhile", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Wait(100).Act(),
            Confirm(Beat(Node.PreOperational), WithTheBus(Node.Operational)).Check(),
            Confirm(Beat(Node.Operational)).Check());
        await Run("P-BUSY", "reset-meanwhile", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()),
            Nmt(Start, Enters(Node.Operational)).Act(),
            // The boot-up message announces the device anew. The change before it is not owed any more.
            Nmt(ResetComm, Enters(Node.Initialization), new Node.Handed(CanId, "00")).Act(),
            Confirm(Beat(Node.PreOperational)).Check(),
            Confirm(BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(100, WithTheBus()).Check(),
            Confirm(Beat()).Check());
        await Run("P-BUSY", "heartbeat-from-before-a-reset-stays-with-the-bus", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()),
            Nmt(ResetComm, Enters(Node.Initialization), new Node.Handed(CanId, "00")).Act(),
            // The bus answers the boot-up message and not yet the heartbeat from before it.
            ConfirmNewest(BootUp(), Enters(Node.PreOperational)).Act(),
            Wait(100).Check(),
            Wait(100).Check(),
            Confirm(Beat(Node.PreOperational)).Check(),
            // The next place after the answer, on the grid that counts from the entry into pre-operational.
            Wait(99).Check(),
            Wait(1, WithTheBus()).Check());
        await Run("P-BUSY", "producer-switched-off-and-on-again-meanwhile", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Time(0, Done).Act(),
            Time(100, Done).Act(),
            // What the producer owed when it was switched off is not announced by the one switched on after it.
            Confirm(Beat(Node.PreOperational)).Check(),
            Wait(99).Check(),
            Wait(1, WithTheBus(Node.Operational)).Check());
        await Run("P-BUSY", "producer-switched-off-meanwhile", PowerOnTime(100),
            Up(),
            Bus(confirms: true, defers: true),
            Wait(100, WithTheBus()),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Time(0, Done).Act(),
            // A producer that is off sends nothing, the announcement it owed included.
            Confirm(Beat(Node.PreOperational)).Check(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task The_Same_Time_Again_Leaves_The_Cycle_And_Another_Starts_It_Anew()
    {
        await Run("P-RETIME", "same-time", PowerOnTime(100),
            Up(),
            Wait(40),
            Time(100, Done).Act(),
            Wait(59).Check(),
            Wait(1, Beat()).Check(),
            Wait(100, Beat()).Check());
        await Run("P-RETIME", "longer-time", PowerOnTime(100),
            Up(),
            Wait(40),
            Time(250, Done).Act(),
            Wait(249).Check(),
            Wait(1, Beat()).Check(),
            Wait(250, Beat()).Check());
        await Run("P-RETIME", "shorter-time", PowerOnTime(100),
            Up(),
            Wait(40),
            Time(20, Done).Act(),
            Wait(19).Check(),
            Wait(1, Beat()).Check(),
            Wait(20, Beat()).Check());
        await Run("P-RETIME", "off-and-on-again", PowerOnTime(100),
            Up(),
            Wait(40),
            Time(0, Done),
            Wait(30),
            Time(100, Done).Act(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
    }

    [Fact]
    public async Task A_Heartbeat_The_Bus_Did_Not_Confirm_Is_Not_Sent_Again()
    {
        await Run("P-UNCONFIRMED", "two-places-then-confirmed", PowerOnTime(100),
            Up(),
            Bus(confirms: false),
            Wait(100, NotConfirmed()).Act(),
            Wait(99).Check(),
            Wait(1, NotConfirmed()).Check(),
            Bus(confirms: true).Check(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
        await Run("P-UNCONFIRMED", "announcement-of-a-state", PowerOnTime(100),
            Up(),
            Bus(confirms: false),
            Nmt(Start, NotConfirmed(Node.Operational), Enters(Node.Operational)).Act(),
            Wait(99).Check(),
            Wait(1, NotConfirmed(Node.Operational)).Check());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(int.MaxValue)]
    public async Task A_Time_Outside_The_Range_Of_The_Object_Is_Refused(int time)
    {
        await Run("P-RANGE", $"{time}-ms", PowerOnTime(100),
            Up(),
            Wait(40),
            Time(time, new Node.Returned(Node.Returned.Refused)).Act(),
            Wait(59).Check(),
            Wait(1, Beat()).Check());
    }

    [Fact]
    public async Task A_Device_That_Is_Not_Switched_On_Takes_No_Time()
    {
        await Run("P-OFF-DEVICE", "set-then-switched-on", null,
            Time(100, new Node.Returned(Node.Returned.Unavailable)).Act(),
            On(BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(600_000).Check());
        await Run("P-OFF-DEVICE", "switched-off-then-switched-on", PowerOnTime(100),
            Time(0, new Node.Returned(Node.Returned.Unavailable)).Act(),
            On(BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(100, Beat()).Check());
    }

    [Fact]
    public async Task A_Time_Set_In_Initialization_Is_Taken()
    {
        await Run("P-WRITE.INITIALIZATION", "set-before-the-boot-up-message-was-transmitted", null,
            Bus(confirms: false),
            On(new Node.Unconfirmed(CanId, "00")),
            Time(100, Done).Act(),
            Wait(999).Check(),
            Bus(confirms: true).Check(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(99).Check(),
            Wait(1, Beat()).Check());
        await Run("P-WRITE.INITIALIZATION", "switched-off-before-the-boot-up-message-was-transmitted", PowerOnTime(100),
            Bus(confirms: false),
            On(new Node.Unconfirmed(CanId, "00")),
            Time(0, Done).Act(),
            Bus(confirms: true).Check(),
            Wait(1000, BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(600_000).Check());
    }
}
