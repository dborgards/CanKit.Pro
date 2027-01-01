using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using Node = CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopenFd.Conformance.FdNodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// FR-COFD-004. Vectors for the cia1301.heartbeat.consumer register. The device has node-ID 0Ah
// and watches the producers 0Bh and 0Ch; the script is the bus around it and the application on
// top of it. Every frame is written out from Figure 17 with Table 12 and Figure 16 with Table 10
// of CiA 1301 v1.1.0. Time is the script's: only a step that lets time pass moves it.
public class Cia1301HeartbeatConsumerReplayTests
{
    private const byte Id = 0x0A, B = 0x0B, C = 0x0C;
    private const byte Start = 0x01, Stop = 0x02, ResetNode = 0x81, ResetComm = 0x82;

    private static readonly string[] Communicating = [Node.PreOperational, Node.Operational, Node.Stopped];

    private static readonly string[] Indicated = [Node.PreOperational, Node.Operational, Node.Stopped];

    // A device that watches these producers at power-on.
    private static CanOpenFdNodeOptions PowerOn(params (byte NodeId, int Milliseconds)[] watches)
    {
        var times = new Dictionary<byte, TimeSpan>();
        foreach (var (nodeId, milliseconds) in watches) times[nodeId] = TimeSpan.FromMilliseconds(milliseconds);
        return new CanOpenFdNodeOptions { HeartbeatConsumers = times };
    }

    private static Task Run(string rule, string vector, CanOpenFdNodeOptions? options, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenFdRules.HeartbeatConsumer, rule, vector, () => new Node(Id, options), steps);

    private static string Byte(string state) => state switch
    {
        Node.Initialization => "00",
        Node.PreOperational => "7F",
        Node.Operational => "05",
        Node.Stopped => "04",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static Node.Observation Heard(byte nodeId, string state = Node.Operational) => new Node.Heard(nodeId, state);

    private static Node.Observation TimedOut(byte nodeId, string last = Node.Operational) =>
        new Node.Event(nodeId, Node.Event.Occurred, Node.Event.TimeOut, last);

    private static Node.Observation HeardAgain(byte nodeId, string state = Node.Operational) =>
        new Node.Event(nodeId, Node.Event.Resolved, Node.Event.TimeOut, state);

    private static Node.Observation Changed(byte nodeId, string state) =>
        new Node.Event(nodeId, Node.Event.Occurred, Node.Event.StateChange, state);

    private static Node.Observation Enters(string state) => new Node.State(state);

    private static Node.Observation BootUp() => new Node.Wire(0x700u + Id, "00");

    private static Node.Observation Done => new Node.Returned(Node.Returned.Done);

    private static Node.Observation Refused => new Node.Returned(Node.Returned.Refused);

    private static Step On(params Node.Observation[] seen) => new(new Node.PowerOn(), seen);

    // Switched on and in pre-operational.
    private static Step Up() => On(BootUp(), Enters(Node.PreOperational));

    // A heartbeat of a producer on the bus.
    private static Step Beat(byte nodeId, string state, params Node.Observation[] seen) => Message(nodeId, Byte(state), Node.Fd, seen);

    // A heartbeat of a producer in operational, indicated and nothing else.
    private static Step Beat(byte nodeId) => Beat(nodeId, Node.Operational, Heard(nodeId));

    private static Step Message(byte nodeId, string data, string format = Node.Fd, params Node.Observation[] seen) =>
        new(new Node.Frame(0x700u + nodeId, data, format), seen);

    private static Step Nmt(byte commandSpecifier, params Node.Observation[] seen) => new(new Node.Frame(0x000, $"{commandSpecifier:X2}{Id:X2}"), seen);

    private static Step Watch(byte nodeId, int milliseconds, params Node.Observation[] seen) => new(new Node.Consumer(nodeId, milliseconds), seen);

    private static Step Watch(byte nodeId, int milliseconds) => Watch(nodeId, milliseconds, Done);

    private static Step Wait(int milliseconds, params Node.Observation[] seen) => new(new Node.Advance(milliseconds), seen);

    private static Step Bus(bool confirms, bool echoes = false, bool unmarked = false) => new(new Node.Bus(confirms, Echoes: echoes, Unmarked: unmarked));

    // The steps that bring a device that is up into a state.
    private static Step[] Into(string state) => state switch
    {
        Node.PreOperational => [Up()],
        Node.Operational => [Up(), Nmt(Start, Enters(Node.Operational))],
        Node.Stopped => [Up(), Nmt(Stop, Enters(Node.Stopped))],
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    // ---- The indication ----

    [Fact]
    public async Task A_Heartbeat_Of_Another_Device_Is_Indicated_With_Its_Node_Id_And_State()
    {
        foreach (var state in Indicated)
        {
            await Run("INDICATION", $"not-watched-{state}", null,
                Up(),
                Beat(B, state, Heard(B, state)).Act());
            await Run("INDICATION", $"watched-{state}", PowerOn((B, 100)),
                Up(),
                Beat(B, state, Heard(B, state)).Act());
        }
        await Run("INDICATION", "lowest-and-highest-node-id", null,
            Up(),
            Beat(0x01, Node.Operational, Heard(0x01)).Act(),
            Beat(0x7F, Node.Stopped, Heard(0x7F, Node.Stopped)).Act());
        // 700h is no node-ID's, and 780h is past the last.
        await Run("INDICATION", "beside-the-range", null,
            Up(),
            new Step(new Node.Frame(0x700, "05")).Act(),
            new Step(new Node.Frame(0x780, "05")).Act(),
            new Step(new Node.Frame(0x6FF, "05")).Act());
    }

    // ---- Monitoring ----

    [Fact]
    public async Task Monitoring_Starts_With_The_First_Heartbeat()
    {
        await Run("START", "set-at-run-time", null,
            Up(),
            Watch(B, 100),
            Wait(600_000).Act(),
            Beat(B).Act(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("START", "set-at-power-on", PowerOn((B, 100)),
            Up(),
            Wait(600_000).Act(),
            Beat(B).Act(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
    }

    [Fact]
    public async Task A_Producer_That_Falls_Silent_Is_A_Heartbeat_Event()
    {
        await Run("EVENT", "after-one-heartbeat", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(99).Act(),
            Wait(1, TimedOut(B)).Check());
        await Run("EVENT", "after-several-heartbeats", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(50),
            Beat(B),
            Wait(50),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped), Changed(B, Node.Stopped)),
            Wait(99).Act(),
            // The event carries the state the producer indicated last.
            Wait(1, TimedOut(B, Node.Stopped)).Check());
        await Run("EVENT", "not-watched", null,
            Up(),
            Beat(B),
            Wait(600_000).Act());
    }

    [Fact]
    public async Task Heartbeats_In_Time_Are_No_Event()
    {
        await Run("RESTART", "each-a-millisecond-early", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(99).Act(),
            Beat(B).Act(),
            Wait(99).Act(),
            Beat(B).Act(),
            Wait(99).Act(),
            Beat(B).Act(),
            // From the last heartbeat, not from the first.
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(250)]
    [InlineData(65535)]
    public async Task The_Event_Comes_When_The_Consumer_Heartbeat_Time_Has_Elapsed(int time)
    {
        await Run("TIME", $"{time}-ms", null,
            Up(),
            Watch(B, time),
            Beat(B),
            Wait(time - 1).Act(),
            Wait(1, TimedOut(B)).Check());
    }

    [Fact]
    public async Task A_Producer_That_Is_Heard_Again_Resolves_The_Event()
    {
        await Run("RESOLVED", "heard-again-then-silent-again", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(100, TimedOut(B)),
            Wait(5000),
            Beat(B, Node.Operational, Heard(B), HeardAgain(B)).Act(),
            // Resolved once: the heartbeats that follow are heartbeats.
            Beat(B).Check(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check(),
            Beat(B, Node.Operational, Heard(B), HeardAgain(B)).Check(),
            Beat(B).Check());
    }

    [Fact]
    public async Task Another_State_Than_The_Producer_Indicated_Is_A_Heartbeat_Event()
    {
        foreach (var (from, to) in new[]
        {
            (Node.Operational, Node.Stopped), (Node.Operational, Node.PreOperational), (Node.Stopped, Node.Operational),
            (Node.PreOperational, Node.Operational), (Node.PreOperational, Node.Stopped), (Node.Stopped, Node.PreOperational),
        })
        {
            await Run("UNEXPECTED", $"{from}-then-{to}", PowerOn((B, 100)),
                Up(),
                Beat(B, from, Heard(B, from)),
                Beat(B, to, Heard(B, to), Changed(B, to)).Act());
        }
        // Not for a device nobody watches.
        await Run("UNEXPECTED", "not-watched", null,
            Up(),
            Beat(B),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped)).Act());
    }

    [Fact]
    public async Task Each_Producer_Is_Monitored_By_Itself()
    {
        await Run("EACH", "two-times", PowerOn((B, 100), (C, 250)),
            Up(),
            Beat(B),
            Beat(C),
            Wait(99).Act(),
            Wait(1, TimedOut(B)).Check(),
            Wait(149).Check(),
            Wait(1, TimedOut(C)).Check());
        await Run("EACH", "one-goes-on", PowerOn((B, 100), (C, 250)),
            Up(),
            Beat(B),
            Beat(C),
            Wait(90).Act(),
            Beat(B).Act(),
            Wait(90).Act(),
            Beat(B).Act(),
            Wait(69).Check(),
            Wait(1, TimedOut(C)).Check(),
            Wait(29).Check(),
            Wait(1, TimedOut(B)).Check());
        // One has been heard, the other not yet.
        await Run("EACH", "one-never-heard", PowerOn((B, 100), (C, 250)),
            Up(),
            Beat(C),
            Wait(249).Act(),
            Wait(1, TimedOut(C)).Check(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task The_Heartbeat_Is_Monitored_In_Every_Communicating_State()
    {
        foreach (var state in Communicating)
        {
            await Run("STATES", $"device-in-{state}", PowerOn((B, 100)),
                [.. Into(state), Beat(B).Act(), Wait(99).Check(), Wait(1, TimedOut(B)).Check(),
                    Beat(B, Node.Operational, Heard(B), HeardAgain(B)).Check()]);
        }
        // The time runs on through a change of the device's own state.
        await Run("STATES", "device-changes-state-meanwhile", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(30),
            Nmt(Start, Enters(Node.Operational)).Act(),
            Wait(30).Act(),
            Nmt(Stop, Enters(Node.Stopped)).Act(),
            Wait(39).Check(),
            Wait(1, TimedOut(B)).Check());
    }

    [Fact]
    public async Task In_Initialization_No_Heartbeat_Is_Indicated()
    {
        await Run("INITIALIZATION", "boot-up-not-transmitted", PowerOn((B, 100)),
            Bus(confirms: false),
            On(new Node.Unconfirmed(0x700u + Id, "00")),
            Beat(B, Node.Operational).Act(),
            // It started nothing either: no event follows it.
            Wait(999).Check(),
            Bus(confirms: true).Check(),
            Wait(1, BootUp(), Enters(Node.PreOperational)).Check(),
            Wait(600_000).Check(),
            Beat(B).Check(),
            Wait(100, TimedOut(B)).Check());
    }

    [Theory]
    [InlineData(ResetComm)]
    [InlineData(ResetNode)]
    public async Task A_Reset_Brings_Back_The_Power_On_Values_Of_The_Times(byte reset)
    {
        await Run("RESET", $"added-and-removed-cs-{reset:X2}", PowerOn((B, 100)),
            Up(),
            Watch(C, 50),
            Watch(B, 0),
            Beat(C),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            // The producer added after power-on is not watched any more, and its time does not run on.
            Wait(600_000).Check(),
            Beat(C).Check(),
            Wait(600_000).Check(),
            // The one removed after power-on is watched again.
            Beat(B).Check(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("RESET", $"time-changed-cs-{reset:X2}", PowerOn((B, 100)),
            Up(),
            Watch(B, 500),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            Beat(B).Check(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("RESET", $"heard-before-cs-{reset:X2}", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(50),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            // From its next heartbeat on, and with nothing kept of what it indicated before.
            Wait(600_000).Check(),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped)).Check(),
            Wait(99).Check(),
            Wait(1, TimedOut(B, Node.Stopped)).Check());
        await Run("RESET", $"silent-before-cs-{reset:X2}", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(100, TimedOut(B)),
            Nmt(reset, Enters(Node.Initialization), BootUp(), Enters(Node.PreOperational)).Act(),
            // The event is not the new watch's: nothing is resolved.
            Beat(B).Check(),
            Wait(100, TimedOut(B)).Check());
    }

    [Theory]
    [InlineData(Node.Classic)]
    [InlineData(Node.Remote)]
    [InlineData(Node.FdExtended)]
    public async Task A_Frame_In_Another_Format_Is_No_Heartbeat(string format)
    {
        await Run("FRAME", $"{format.Replace(' ', '-')}", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Message(B, "05", format).Act(),
            Wait(39).Check(),
            Wait(1, TimedOut(B)).Check(),
            Message(B, "05", format).Check());
    }

    [Fact]
    public async Task A_Heartbeat_With_Bit_Rate_Switching_Is_One_Like_Any_Other()
    {
        await Run("BRS", "with-and-without", PowerOn((B, 100)),
            Up(),
            Message(B, "05", Node.FdBrs, Heard(B)).Act(),
            Wait(60).Act(),
            Message(B, "05", Node.Fd, Heard(B)).Act(),
            Wait(60).Act(),
            Message(B, "05", Node.FdBrs, Heard(B)).Act(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
    }

    // ---- Choices the text leaves open ----

    [Fact]
    public async Task Expected_Is_The_State_The_Producer_Indicated_Last()
    {
        await Run("P-EXPECTED", "same-other-other-back", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Beat(B).Act(),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped), Changed(B, Node.Stopped)).Act(),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped)).Act(),
            Beat(B, Node.Operational, Heard(B), Changed(B, Node.Operational)).Act(),
            Beat(B).Act());
        // The first heartbeat has nothing to differ from.
        await Run("P-EXPECTED", "first-heartbeat", PowerOn((B, 100)),
            Up(),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped)).Act());
        // Heard again in another state: the event is resolved, and the state is a change.
        await Run("P-EXPECTED", "heard-again-in-another-state", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(100, TimedOut(B)),
            Beat(B, Node.PreOperational, Heard(B, Node.PreOperational), HeardAgain(B, Node.PreOperational), Changed(B, Node.PreOperational)).Act());
    }

    [Fact]
    public async Task The_Boot_Up_Message_Of_A_Producer_Counts_As_A_Heartbeat()
    {
        await Run("P-BOOT-UP", "before-any-heartbeat", PowerOn((B, 100)),
            Up(),
            Beat(B, Node.Initialization, Heard(B, Node.Initialization)).Act(),
            Wait(99).Check(),
            Wait(1, TimedOut(B, Node.Initialization)).Check());
        await Run("P-BOOT-UP", "after-heartbeats", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Beat(B, Node.Initialization, Heard(B, Node.Initialization), Changed(B, Node.Initialization)).Act(),
            Wait(60).Check(),
            Beat(B, Node.PreOperational, Heard(B, Node.PreOperational), Changed(B, Node.PreOperational)).Check(),
            Wait(99).Check(),
            Wait(1, TimedOut(B, Node.PreOperational)).Check());
        await Run("P-BOOT-UP", "not-watched", null,
            Up(),
            Beat(B, Node.Initialization, Heard(B, Node.Initialization)).Act());
    }

    [Fact]
    public async Task The_Event_Is_Indicated_Once_While_The_Silence_Lasts()
    {
        await Run("P-ONCE", "long-silence", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(100, TimedOut(B)),
            Wait(100).Act(),
            Wait(100).Act(),
            Wait(600_000).Act());
    }

    [Theory]
    [InlineData("01")]
    [InlineData("03")]
    [InlineData("06")]
    [InlineData("7E")]
    [InlineData("80")]
    [InlineData("84")]
    [InlineData("85")]
    [InlineData("FF")]
    public async Task A_Message_With_A_Reserved_State_Is_No_Heartbeat(string data)
    {
        await Run("P-RESERVED", $"byte-{data}", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Message(B, data).Act(),
            Wait(39).Check(),
            Wait(1, TimedOut(B)).Check(),
            Message(B, data).Check());
    }

    [Fact]
    public async Task A_Longer_Heartbeat_Is_Taken_By_Its_First_Byte()
    {
        await Run("P-LONG", "two-bytes-and-eight", PowerOn((B, 100)),
            Up(),
            Message(B, "05FF", Node.Fd, Heard(B)).Act(),
            Wait(60).Act(),
            Message(B, "0400000000000000", Node.Fd, Heard(B, Node.Stopped), Changed(B, Node.Stopped)).Act(),
            Wait(99).Check(),
            Wait(1, TimedOut(B, Node.Stopped)).Check());
    }

    [Fact]
    public async Task A_Message_Without_A_Data_Byte_Is_No_Heartbeat()
    {
        await Run("P-EMPTY", "watched", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Message(B, "").Act(),
            Wait(39).Check(),
            Wait(1, TimedOut(B)).Check(),
            Message(B, "").Check());
        await Run("P-EMPTY", "never-heard", PowerOn((B, 100)),
            Up(),
            Message(B, "").Act(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task Another_Time_Runs_From_Where_It_Was_Set()
    {
        await Run("P-RETIME", "longer-for-a-producer-waited-for", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Watch(B, 250).Act(),
            Wait(249).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("P-RETIME", "shorter-for-a-producer-waited-for", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Watch(B, 20).Act(),
            Wait(19).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("P-RETIME", "same-time-again", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Watch(B, 100).Act(),
            Wait(39).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("P-RETIME", "never-heard", PowerOn((B, 100)),
            Up(),
            Watch(B, 20).Act(),
            Wait(600_000).Check(),
            Beat(B).Check(),
            Wait(19).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("P-RETIME", "silent-since-its-event", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(100, TimedOut(B)),
            Watch(B, 20).Act(),
            // The event stands, and nothing runs until the producer is heard.
            Wait(600_000).Check(),
            Beat(B, Node.Operational, Heard(B), HeardAgain(B)).Check(),
            Wait(19).Check(),
            Wait(1, TimedOut(B)).Check());
    }

    [Fact]
    public async Task A_Watch_That_Is_Set_Again_Waits_For_A_Heartbeat_Again()
    {
        await Run("P-REWRITE", "ended-and-set-again", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Watch(B, 0).Act(),
            // Its time does not run on.
            Wait(600_000).Act(),
            Watch(B, 100).Act(),
            Wait(600_000).Check(),
            // Nothing is kept of the state it indicated before.
            Beat(B, Node.Stopped, Heard(B, Node.Stopped)).Check(),
            Wait(99).Check(),
            Wait(1, TimedOut(B, Node.Stopped)).Check());
        await Run("P-REWRITE", "set-only-after-a-heartbeat", null,
            Up(),
            Beat(B),
            Watch(B, 100).Act(),
            Wait(600_000).Check(),
            Beat(B, Node.Stopped, Heard(B, Node.Stopped)).Check(),
            Wait(100, TimedOut(B, Node.Stopped)).Check());
        await Run("P-REWRITE", "ended-while-silent", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(100, TimedOut(B)),
            Watch(B, 0).Act(),
            Watch(B, 100).Act(),
            // The event was the old watch's: nothing is resolved.
            Beat(B).Check());
        await Run("P-REWRITE", "ended-twice-and-never-set", null,
            Up(),
            Watch(B, 0).Act(),
            Watch(B, 0).Act(),
            Beat(B).Check(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task A_Message_On_The_Devices_Own_Can_Id_Is_Not_Indicated()
    {
        var beating = new CanOpenFdNodeOptions { ProducerHeartbeatTime = TimeSpan.FromMilliseconds(100) };
        foreach (bool unmarked in new[] { false, true })
        {
            await Run("P-OWN", $"handed-back-{(unmarked ? "unmarked" : "marked")}", beating,
                Bus(confirms: true, echoes: true, unmarked: unmarked),
                On(BootUp(), Enters(Node.PreOperational)).Act(),
                Wait(100, new Node.Wire(0x700u + Id, "7F")).Act(),
                Wait(100, new Node.Wire(0x700u + Id, "7F")).Act());
        }
        await Run("P-OWN", "from-the-bus", null,
            Up(),
            Message(Id, "05").Act(),
            Message(Id, "00").Act());
    }

    [Theory]
    [InlineData(Id)]
    [InlineData(0x00)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public async Task A_Watch_For_The_Own_Node_Id_Or_For_None_Is_Refused(byte nodeId)
    {
        await Run("P-OWN.WATCH", $"set-for-{nodeId:X2}", null,
            Up(),
            Watch(nodeId, 100, Refused).Act(),
            Watch(nodeId, 0, Refused).Act());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(int.MaxValue)]
    public async Task A_Time_Outside_The_Range_Of_The_Object_Is_Refused(int time)
    {
        await Run("P-RANGE", $"{time}-ms", PowerOn((B, 100)),
            Up(),
            Beat(B),
            Wait(60),
            Watch(B, time, Refused).Act(),
            Wait(39).Check(),
            Wait(1, TimedOut(B)).Check());
        await Run("P-RANGE", $"{time}-ms-for-a-producer-not-watched", null,
            Up(),
            Watch(B, time, Refused).Act(),
            Beat(B).Check(),
            Wait(600_000).Check());
    }

    [Fact]
    public async Task A_Device_That_Is_Not_Switched_On_Takes_No_Watch()
    {
        await Run("P-OFF-DEVICE", "set-then-switched-on", null,
            Watch(B, 100, new Node.Returned(Node.Returned.Unavailable)).Act(),
            On(BootUp(), Enters(Node.PreOperational)).Check(),
            Beat(B).Check(),
            Wait(600_000).Check());
        await Run("P-OFF-DEVICE", "ended-then-switched-on", PowerOn((B, 100)),
            Watch(B, 0, new Node.Returned(Node.Returned.Unavailable)).Act(),
            On(BootUp(), Enters(Node.PreOperational)).Check(),
            Beat(B).Check(),
            Wait(100, TimedOut(B)).Check());
    }

    [Fact]
    public async Task A_Heartbeat_Marked_As_Sent_By_This_Host_Is_One_Like_Any_Other()
    {
        await Run("P-ECHO", "marked", PowerOn((B, 100)),
            Up(),
            new Step(new Node.Frame(0x700u + B, "05", Node.Fd, Echo: true), Heard(B)).Act(),
            Wait(99).Check(),
            Wait(1, TimedOut(B)).Check());
    }
}
