using System.Threading.Tasks;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplayDevice;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-041. Vectors for the en50325-5.gfc register. The device is SrdoReplayDevice's, with
// SRDO 1 deleted, so that nothing but the GFC is on the bus. The GFC is written out from
// Figure 10 of EN 50325-5:2010: a data frame on 001h without data. The parameter 1300h is read
// and written by SDO.
//
// The bus of the vectors hands back to the device what it sends, so its own GFC is one it
// receives as well (P-OWN). The vectors about what a request alone does run on a bus that
// does not.
public class En50325GfcReplayTests
{
    private static Task Run(string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.GlobalFailSafeCommand, rule, vector, Create, steps);

    private static Task RunWithoutEcho(string rule, string vector, params Step[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.GlobalFailSafeCommand, rule, vector, () => Create(echo: false), steps);

    private static readonly NodeReplay.Observation Gfc = On(0x001, ""), Indicated = new NodeReplay.FailSafeCommand(), Refused = new NodeReplay.Refused();

    private static Step[] Up => [PowerOn, Wr(0x1301, 1, 1, Deleted)];

    private static Step[] Running => [.. Up, Start()];

    // The application requests the GFC.
    private static Step Request(params NodeReplay.Observation[] seen) => new(new NodeReplay.FailSafe(), seen);

    // The GFC of another device.
    private static Step Receive(params NodeReplay.Observation[] seen) => Frame(0x001, "", seen);

    private static Step Parameter(byte value) => Rd(0x1300, 0, 1, value);

    [Fact]
    public async Task The_Gfc_Is_One_Frame_On_001h_Without_Data()
    {
        await Run("FRAME", "requested", [.. Running, Request(Gfc, Indicated).Act()]);
        await RunWithoutEcho("FRAME", "requested-on-a-bus-without-echo", [.. Running, Request(Gfc).Act()]);
    }

    [Fact]
    public async Task The_Gfc_Is_Transmitted_On_A_Request_Only()
    {
        await Run("EVENT", "not-requested", [.. Running, Tick(100_000).Act()]);
        await Run("EVENT", "requested-once", [.. Running, Request(Gfc, Indicated).Act(), Tick(100_000).Check()]);
        await Run("EVENT", "requested-twice", [.. Running, Request(Gfc, Indicated).Act(), Request(Gfc, Indicated).Act(), Tick(100_000).Check()]);
        // Nor does one received make the device transmit its own.
        await Run("EVENT", "received", [.. Running, Receive(Indicated).Act(), Tick(100_000).Check()]);
    }

    [Fact]
    public Task A_Gfc_Received_Is_Signalled() =>
        Run("INDICATION", "received", [.. Running, Receive(Indicated).Act(), Receive(Indicated).Act()]);

    [Fact]
    public async Task The_Parameter_Is_00h_Without_A_Gfc()
    {
        await Run("PARAMETER", "pre-operational", [.. Up, Parameter(0).Act()]);
        await Run("PARAMETER", "operational", [.. Running, Tick(1000), Parameter(0).Act()]);
    }

    [Fact]
    public async Task A_Request_Sets_The_Parameter()
    {
        await Run("PARAMETER.REQUEST", "requested", [.. Running, Parameter(0), Request(Gfc, Indicated).Act(), Parameter(1).Check()]);
        // Here nothing is received, and the request alone sets it.
        await RunWithoutEcho("PARAMETER.REQUEST", "requested-on-a-bus-without-echo", [.. Running, Parameter(0), Request(Gfc).Act(), Parameter(1).Check()]);
    }

    [Fact]
    public Task A_Gfc_Received_Sets_The_Parameter() =>
        Run("PARAMETER.INDICATION", "received", [.. Running, Parameter(0), Receive(Indicated).Act(), Parameter(1).Check()]);

    [Fact]
    public async Task The_Parameter_Is_Written_In_Operational_Too()
    {
        await Run("PARAMETER.ACCESS", "pre-operational",
            [.. Up, Wr(0x1300, 0, 1, 1).Act(), Parameter(1).Check(), Wr(0x1300, 0, 1, 0).Check(), Parameter(0).Check()]);
        await Run("PARAMETER.ACCESS", "operational",
            [.. Running, Wr(0x1300, 0, 1, 1).Act(), Parameter(1).Check(), Wr(0x1300, 0, 1, 0).Check(), Parameter(0).Check()]);
        await Run("PARAMETER.ACCESS", "reserved-02h", [.. Running, Wr(0x1300, 0, 1, 2, 0x06090030).Act(), Parameter(0).Check()]);
        await Run("PARAMETER.ACCESS", "reserved-FFh", [.. Running, Wr(0x1300, 0, 1, 0xFF, 0x06090030).Act(), Parameter(0).Check()]);
    }

    [Fact]
    public async Task A_Request_Outside_Of_Operational_Is_Refused()
    {
        await Run("P-NMT.REQUEST", "pre-operational", [.. Up, Request(Refused).Act(), Parameter(0).Check()]);
        await Run("P-NMT.REQUEST", "stopped", [.. Running, Stop(), Request(Refused).Act(), Start().Check(), Parameter(0).Check()]);
    }

    [Fact]
    public async Task A_Gfc_Is_Taken_In_Pre_Operational_And_Not_In_Stopped()
    {
        await Run("P-NMT.INDICATION", "pre-operational", [.. Up, Receive(Indicated).Act(), Parameter(1).Check()]);
        await Run("P-NMT.INDICATION", "stopped", [.. Running, Stop(), Receive().Act(), Start().Check(), Parameter(0).Check()]);
    }

    [Fact]
    public async Task A_Frame_On_001h_That_Is_Not_The_Gfc_Is_None()
    {
        await Run("P-FRAME.OTHER", "one-byte", [.. Running, Frame(0x001, "00").Act(), Parameter(0).Check()]);
        await Run("P-FRAME.OTHER", "eight-bytes", [.. Running, Frame(0x001, "0000000000000000").Act(), Parameter(0).Check()]);
        await Run("P-FRAME.OTHER", "remote-frame", [.. Running, new Step(new NodeReplay.Poll(0x001)).Act(), Parameter(0).Check()]);
    }

    [Fact]
    public Task The_Devices_Own_Gfc_Is_Signalled_As_One_Received() =>
        Run("P-OWN", "requested", [.. Running, Request(Gfc, Indicated).Act()]);

    [Fact]
    public async Task The_Parameter_Stays_Until_It_Is_Written()
    {
        await Run("P-KEEP", "time-and-further-gfcs",
            [.. Running, Receive(Indicated), Parameter(1), Tick(100_000).Act(), Parameter(1).Check(), Receive(Indicated).Check(),
            Request(Gfc, Indicated).Check(), Parameter(1).Check()]);
        await Run("P-KEEP", "through-the-nmt-states",
            [.. Running, Receive(Indicated), Parameter(1), Stop().Act(), PreOp().Act(), Parameter(1).Check(), Start().Check(), Parameter(1).Check()]);
        await Run("P-KEEP", "written-back-and-set-again",
            [.. Running, Receive(Indicated), Wr(0x1300, 0, 1, 0).Act(), Parameter(0).Check(), Receive(Indicated).Check(), Parameter(1).Check()]);
    }
}
