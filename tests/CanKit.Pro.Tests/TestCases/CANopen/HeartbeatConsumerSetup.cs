using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// For tests that need a watched heartbeat producer to fall silent.
/// </summary>
/// <remarks>
/// A heartbeat consumer monitors a producer from its first heartbeat on (CiA 301 v4.2.0 §7.5.2.19,
/// #760); a producer that was never heard is not reported. So a test whose subject is what a
/// heartbeat timeout does, and not when monitoring starts, lets the producer be heard once and
/// then leaves it silent. The time of the watch runs from that heartbeat, which is where it ran
/// from when a watch was still armed as it was installed, so the timings of such a test stand.
/// </remarks>
internal static class HeartbeatConsumerSetup
{
    /// <summary>
    /// Lets <paramref name="node"/> receive one heartbeat of <paramref name="producer"/>: the frame
    /// is handled on the node's actor, as one read from the bus is, and has been handled when the
    /// call returns. It is a reception like any other, so <c>HeartbeatReceived</c> is raised for it.
    /// </summary>
    internal static void HearOnce(this ICanOpenNode node, byte producer, NmtState state = NmtState.Operational)
    {
        var target = (CanOpenNode)node;
        target.PostToActorAsync(() => target.HandleIncoming(CanOpenCobId.Heartbeat(producer), new[] { (byte)state }, isRtr: false))
            .GetAwaiter().GetResult();
    }
}
