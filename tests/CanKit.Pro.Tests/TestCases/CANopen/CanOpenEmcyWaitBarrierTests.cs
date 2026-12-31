using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// #737: what CanOpenTransmitBarrier.DrainEmcyOrWaitAsync tells. The replay of the EMCY inhibit time
// rests on it: a step that reports an error ends either with the emergency object out or with it
// known to wait, and the barrier is what tells the two apart. No clock decides here: the inhibit
// time runs on the manual clock, and every assertion is on a state.
public partial class CanOpenPdoEngineTests
{
    [Fact]
    public async Task The_Emcy_Barrier_Tells_A_Wait_For_The_Inhibit_Time_From_A_Chain_That_Ran_Out()
    {
        using var rig = new EmcyInhibitRig();
        rig.Configure(100);

        var first = rig.Node.SendEmcyAsync(0x1000, 0x01);
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeFalse("the first emergency object waits for nothing");
        await first.WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, 0x1000, 0x01);

        var second = rig.Node.SendEmcyAsync(0x2310, 0x02);
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeTrue("the second waits for its inhibit time");
        second.IsCompleted.Should().BeFalse("it has not been sent");
        rig.Wire.Count(EmcyId).Should().Be(1);

        // One tick short of the inhibit time it still waits, and the barrier says so again.
        rig.Clock.Advance(TimeSpan.FromMilliseconds(9));
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeTrue();
        second.IsCompleted.Should().BeFalse();

        // The time has passed: the barrier returns with the emergency object out, not before.
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeFalse("the chain has run out");
        await second.WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 2, 0x2310, 0x03);
    }

    [Fact]
    public async Task The_Emcy_Barrier_Tells_A_Wait_In_Stopped_Which_No_Clock_Ends()
    {
        using var rig = new EmcyInhibitRig();
        rig.Configure(100);
        await rig.Node.SendEmcyAsync(0x1000, 0x01).WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 1, 0x1000, 0x01);
        var waiting = rig.Node.SendEmcyAsync(0x2310, 0x02);
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeTrue();

        await Inject(rig.Node, CanOpenCobId.NmtCommand, (byte)NmtCommand.Stop, Device);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeTrue("Stopped holds it, whatever time passes");
        waiting.IsCompleted.Should().BeFalse();
        rig.Wire.Count(EmcyId).Should().Be(1);

        await Inject(rig.Node, CanOpenCobId.NmtCommand, (byte)NmtCommand.Start, Device);
        (await CanOpenTransmitBarrier.DrainEmcyOrWaitAsync(rig.Node)).Should().BeFalse("the device has left Stopped and the time has passed");
        await waiting.WaitAsync(ShortTimeout);
        await ExpectEmcyAsync(rig.Wire, 2, 0x2310, 0x03);
    }
}
