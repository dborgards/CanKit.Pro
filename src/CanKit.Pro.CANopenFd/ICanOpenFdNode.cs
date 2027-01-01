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
    event EventHandler<Exception>? BackgroundExceptionOccurred;

    /// <summary>
    /// Switches the device on: its NMT state machine starts with reset application and reset
    /// communication, sends the boot-up message and enters pre-operational (§5.4.3.1). Until then
    /// the device is in <see cref="NmtState.Initializing"/>, sends nothing and carries out nothing.
    /// </summary>
    /// <remarks>
    /// Separate from opening the device so that the handlers of its events can be in place before
    /// the first state change.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The device is switched on already.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    void Start();

    /// <summary>
    /// Requests the NMT service as NMT manager (§8.2): <paramref name="command"/> for the device
    /// with <paramref name="nodeId"/>, or for all devices with 0. The service is not confirmed;
    /// the task ends when the request has been transmitted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A request to all devices, or to this device's own node-ID, is carried out by this device as
    /// well, once it has been transmitted: a manager controls its own state by local services
    /// (§8.2.2.1), and this is the one the device offers.
    /// </para>
    /// <para>
    /// On a bus that hands the device its own frames back as received ones, the device also
    /// receives its request. For start, stop and enter pre-operational that changes nothing, since
    /// a request for the current state is ignored. A reset can run a second time there.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="command"/> is not one of the
    /// five the protocol defines, or <paramref name="nodeId"/> is above 7Fh.</exception>
    /// <exception cref="InvalidOperationException">The device is in NMT state initialization, where
    /// the NMT service is not available (§5.4.5).</exception>
    /// <exception cref="CanOpenTransportException">The transmission was not confirmed.</exception>
    Task SendNmtCommandAsync(NmtCommand command, byte nodeId = 0, CancellationToken cancellationToken = default);
}
