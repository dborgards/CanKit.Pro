using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// A CANopen FD device after CiA 1301 v1.1.0: an NMT server, and an NMT manager where the
/// application uses it as one.
/// </summary>
public interface ICanOpenFdNode : IDisposable, IAsyncDisposable
{
    /// <summary>The node-ID of the device, 01h to 7Fh.</summary>
    byte NodeId { get; }

    /// <summary>The network-ID of the device, 00h to 7Fh.</summary>
    byte NetworkId { get; }

    /// <summary>
    /// The NMT state (§5.4.3). <see cref="NmtState.Initializing"/> stands for both sub-states of
    /// the NMT state initialization.
    /// </summary>
    NmtState State { get; }

    /// <summary>
    /// Raised with the new state whenever <see cref="State"/> changes, in the order of the changes.
    /// A request for the state the device is in changes nothing and raises nothing (§5.4.3.3).
    /// </summary>
    /// <remarks>
    /// Raised on the device's own thread, which handles nothing else until the handlers have
    /// returned. An exception a handler throws is reported by
    /// <see cref="BackgroundExceptionOccurred"/> and changes nothing for the device or for the
    /// other handlers.
    /// </remarks>
    event EventHandler<NmtState>? NmtStateChanged;

    /// <summary>
    /// Raised with an exception that ended work of the device in the background: one a handler of
    /// <see cref="NmtStateChanged"/> threw, the reason a boot-up message could not be handed to the
    /// bus, or the failure that ended the reception of frames. Nothing is raised once the device
    /// is disposed.
    /// </summary>
    /// <remarks>
    /// A failure inside the bus service itself is reported by the service, which the application
    /// holds, and not a second time by every device on it.
    /// </remarks>
    event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>
    /// Switches the device on: its NMT state machine starts with reset application and reset
    /// communication, sends the boot-up message and enters pre-operational (§5.4.3.1). The task
    /// ends when the device is in pre-operational, which is when the NMT service can be requested.
    /// Until the call the device is in <see cref="NmtState.Initializing"/>, sends nothing and
    /// carries out nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separate from opening the device so that the handlers of its events can be in place before
    /// the first state change.
    /// </para>
    /// <para>
    /// The device enters pre-operational when the bus service has confirmed the boot-up message.
    /// A service on an adapter without echoes confirms when the driver has accepted the frame
    /// (<c>TxConfirmation.IsApproximated</c>); the device takes that as the transmission, since
    /// such a bus has no better word. On a bus that does not confirm, with no other device on it
    /// for instance, the device asks again after
    /// <see cref="CanOpenFdNodeOptions.BootUpRetryInterval"/> and the task goes on.
    /// </para>
    /// <para>
    /// An NMT request can follow the boot-up message faster than its confirmation is handled. The
    /// device keeps what arrives while the boot-up message is with the bus and, once that is
    /// confirmed, carries out what the bus service took no earlier than it handed the boot-up
    /// message over. A request the service took before that instant is one from initialization,
    /// whenever the device gets to handle it, and is not carried out.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Ends the waiting, not the device: it goes on coming up. A
    /// token that is cancelled already switches nothing on.</param>
    /// <exception cref="InvalidOperationException">The device is switched on already.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed, or is disposed before it
    /// is in pre-operational.</exception>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests the NMT service as NMT manager (§8.2): <paramref name="command"/> for the device
    /// with <paramref name="nodeId"/>, or for all devices with 0. The service is not confirmed;
    /// the task ends when the request has been transmitted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A request to all devices, or to this device's own node-ID, is one to this device as well:
    /// a manager controls its own state by local services (§8.2.2.1), and this is the one the
    /// device offers. It carries the request out as an NMT server would, which in initialization
    /// is not at all. When it does so depends on how the bus confirms a transmission.
    /// </para>
    /// <para>
    /// A bus that confirms by the echo of the frame hands that echo to the device, and the device
    /// carries it out like the request of any other device: once, and where it stands on the bus
    /// among the requests of others. That can be shortly after this task has ended; where the
    /// state matters, wait for <see cref="NmtStateChanged"/>. A bus that confirms by accepting the
    /// frame (<c>TxConfirmation.IsApproximated</c>) hands nothing back, so the device carries the
    /// request out when the transmission is confirmed, and has done so when the task has ended.
    /// </para>
    /// <para>
    /// A request the bus did not confirm ends in <see cref="CanOpenTransportException"/> and is
    /// not carried out. Should its frame reach the bus after all, the device carries it out when
    /// the echo arrives, as every other device on the bus does.
    /// </para>
    /// <para>
    /// One request at a time: a request is sent when the one before it has ended, so requests that
    /// overlap reach the bus in the order they were made. A request that is cancelled while it
    /// waits for the one before it ends as cancelled when its turn comes.
    /// </para>
    /// <para>
    /// Devices that share one bus service hear each other where the adapter hands back what the
    /// host sends. On an adapter that hands nothing back they do not, as with the classical node.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="command"/> is not one of the
    /// five the protocol defines, or <paramref name="nodeId"/> is above 7Fh.</exception>
    /// <exception cref="InvalidOperationException">The device is in NMT state initialization, where
    /// the NMT service is not available (§5.4.5).</exception>
    /// <exception cref="CanOpenTransportException">The transmission was not confirmed.</exception>
    Task SendNmtCommandAsync(NmtCommand command, byte nodeId = 0, CancellationToken cancellationToken = default);
}
