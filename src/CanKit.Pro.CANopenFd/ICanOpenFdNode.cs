using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// A CANopen FD device after CiA 1301 v1.1.0: an NMT server and a USDO server, and an NMT manager
/// and a USDO client where the application uses it as one. Opened by <see cref="CanOpenFd"/>.
/// </summary>
public interface ICanOpenFdNode : IDisposable, IAsyncDisposable
{
    /// <summary>The node-ID of the device, 01h to 7Fh.</summary>
    byte NodeId { get; }

    /// <summary>The network-ID of the device, 00h to 7Fh.</summary>
    byte NetworkId { get; }

    /// <summary>The settings the device was opened with.</summary>
    CanOpenFdNodeOptions Options { get; }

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
    /// <para>
    /// A failure inside a bus service the device shares is reported by the service, to the
    /// application that holds it, and not a second time by every device on it. A service the
    /// device owns, because it was opened on a bus or the service was handed over, has nobody
    /// else to report to: its failures are raised here.
    /// </para>
    /// <para>
    /// After a failure that ended the reception of frames the device hears nothing any more: it
    /// carries out no request, and on a bus that hands its own requests back as echoes not its own
    /// either. Dispose it and open another.
    /// </para>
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
    /// A service on an adapter without echoes confirms when the driver has accepted the frame, or
    /// behind a queued bus when the frame was queued (<c>TxConfirmation.IsApproximated</c>); the
    /// device takes that as the transmission, since such a bus has no better word. On a bus that does not confirm, with no other device on it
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
    /// This is the service on the bus, and only that: the device sends the request and changes
    /// nothing about its own state. A manager controls its own state by a local service
    /// (§8.2.2.1), which is <see cref="ApplyNmtCommandAsync"/>.
    /// </para>
    /// <para>
    /// The device carries out every NMT request it receives for all devices or for its node-ID,
    /// and on many buses that includes its own: an adapter that hands back what the host sends,
    /// marked as an echo or not, hands back this request too, and the device cannot and need not
    /// tell it from the request of another device. So on such a bus a request for all devices
    /// reaches this device through the bus, once, where it stands among the requests of others.
    /// The device handles it at about the time the task ends, before or after: a handler of
    /// <see cref="NmtStateChanged"/> that is to hear the change has to be in place before the
    /// request is made. On a bus that hands nothing back it does not reach this
    /// device at all, and the application calls <see cref="ApplyNmtCommandAsync"/> for it. Which
    /// kind a bus is depends on the adapter and its work mode, and the bus service does not say
    /// it reliably; doing both on a bus that hands frames back carries a reset out twice.
    /// </para>
    /// <para>
    /// The task ends when the request was transmitted. A request that follows a reset of this
    /// device at once is therefore on the bus before the device has come up again, and the device
    /// does not carry it out, like every other device that was reset: wait for the boot-up
    /// messages first.
    /// </para>
    /// <para>
    /// A request the bus did not confirm ends in <see cref="CanOpenTransportException"/>. Its frame
    /// can reach the bus after all; every device that then receives it carries it out.
    /// </para>
    /// <para>
    /// One request at a time: a request is sent when the one before it has ended, so requests that
    /// overlap reach the bus in the order they were made. A request that is cancelled while it
    /// waits for the one before it ends as cancelled when its turn comes. A request that is with
    /// the bus when the device is disposed is cancelled there.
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
    /// <exception cref="ObjectDisposedException">The device is disposed, or is disposed while the
    /// request is with the bus.</exception>
    Task SendNmtCommandAsync(NmtCommand command, byte nodeId = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// The local NMT service: carries <paramref name="command"/> out on this device, as if it had
    /// been received for its node-ID, and sends nothing. This is how a device that acts as NMT
    /// manager controls its own NMT state (§8.2.2.1). The task ends when the device has carried
    /// the command out.
    /// </summary>
    /// <remarks>
    /// The rules are those of a received request: a command for the state the device is in
    /// changes nothing, and a reset sends the boot-up message again. See
    /// <see cref="SendNmtCommandAsync"/> for when a request on the bus reaches this device by
    /// itself.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="command"/> is not one of the
    /// five the protocol defines.</exception>
    /// <exception cref="InvalidOperationException">The device is in NMT state initialization, where
    /// the NMT service is not available (§5.4.5).</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    Task ApplyNmtCommandAsync(NmtCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Raised with every heartbeat of another device, watched or not (§8.4.3), and with its
    /// boot-up message, which carries <see cref="NmtState.Initializing"/> (§8.3.2). Nothing is
    /// raised while the device is in NMT state initialization, where it has no error control
    /// (§5.4.5), and nothing for a message on the device's own CAN-ID.
    /// </summary>
    /// <remarks>
    /// Raised on the device's own thread, like <see cref="NmtStateChanged"/>, and before a
    /// heartbeat event the same message causes.
    /// </remarks>
    event EventHandler<CanOpenFdHeartbeat>? HeartbeatReceived;

    /// <summary>
    /// Raised with a heartbeat event of a producer the device watches (§8.4.2 Table 11): its
    /// heartbeat did not come within the consumer heartbeat time, it is heard again after that,
    /// or it indicates another NMT state than before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A time out is indicated once. It stands until the producer is heard again, which is
    /// indicated as <see cref="HeartbeatEventStatus.Resolved"/>; the silence in between raises
    /// nothing further.
    /// </para>
    /// <para>
    /// CiA 1301 asks for an event when a producer indicates an unexpected NMT state and does not
    /// say what is expected. The device expects the state the producer indicated last: every
    /// other state is indicated once, as <see cref="HeartbeatEventReason.StateChange"/>, and is
    /// the expected one from then on. The boot-up message of a producer that has been heard is
    /// such a change, to <see cref="NmtState.Initializing"/>: the producer was reset.
    /// </para>
    /// <para>
    /// The device's own NMT state does not react to the event yet (§9.6.33).
    /// </para>
    /// </remarks>
    event EventHandler<CanOpenFdHeartbeatEvent>? HeartbeatEventIndicated;

    /// <summary>
    /// Sets the producer heartbeat time (§9.6.20, 1017h): the device sends its heartbeat with its
    /// NMT state every <paramref name="time"/>, in pre-operational, operational and stopped
    /// (§5.4.5).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first heartbeat follows one producer time after the call. The time the device has
    /// already changes nothing; another time starts the cycle anew. The cycle keeps its grid: a
    /// heartbeat that is late does not move the ones after it, and of several that have fallen
    /// due together one is sent. While a heartbeat is still with the bus, the next place of the
    /// grid is left out.
    /// </para>
    /// <para>
    /// With the producer on, a change of the NMT state by an NMT service is announced by a
    /// heartbeat at once, outside the cycle.
    /// </para>
    /// <para>
    /// A reset of the communication or of the node brings back the power-on value,
    /// <see cref="CanOpenFdNodeOptions.ProducerHeartbeatTime"/> (§5.4.3.2.3.3). After it the cycle
    /// counts from the device's entry into pre-operational: the boot-up message stands for the
    /// first heartbeat.
    /// </para>
    /// </remarks>
    /// <param name="time">1 to 65535 milliseconds, rounded to whole milliseconds.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="time"/> is outside that range.</exception>
    /// <exception cref="InvalidOperationException">The device is not switched on.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    void StartHeartbeatProducer(TimeSpan time);

    /// <summary>Sets the producer heartbeat time to zero: the device sends no heartbeat (§9.6.20).</summary>
    /// <exception cref="InvalidOperationException">The device is not switched on.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    void StopHeartbeatProducer();

    /// <summary>
    /// Sets a consumer heartbeat time (§9.6.19, 1016h): the device watches the heartbeat of
    /// <paramref name="producerNodeId"/> and raises <see cref="HeartbeatEventIndicated"/> when
    /// the next one does not follow within <paramref name="time"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Monitoring starts with the first heartbeat received after the call; the boot-up message of
    /// the producer counts as one. Until then the producer is unknown and no event is raised, so
    /// a device that never appears is not reported by this.
    /// </para>
    /// <para>
    /// Another time for a producer that is being watched runs from the call if the producer has
    /// been heard, and waits for its heartbeat otherwise. A producer that was removed and added
    /// again waits for a heartbeat again.
    /// </para>
    /// <para>
    /// A reset of the communication or of the node brings back the power-on values,
    /// <see cref="CanOpenFdNodeOptions.HeartbeatConsumers"/> (§5.4.3.2.3.3).
    /// </para>
    /// </remarks>
    /// <param name="producerNodeId">The node-ID of another device, 01h to 7Fh.</param>
    /// <param name="time">1 to 65535 milliseconds, rounded to whole milliseconds.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="producerNodeId"/> or
    /// <paramref name="time"/> is outside its range.</exception>
    /// <exception cref="ArgumentException"><paramref name="producerNodeId"/> is the device's own
    /// node-ID.</exception>
    /// <exception cref="InvalidOperationException">The device is not switched on.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    void AddHeartbeatConsumer(byte producerNodeId, TimeSpan time);

    /// <summary>
    /// Ends the watch of <paramref name="producerNodeId"/>: its consumer heartbeat time is zero
    /// (§9.6.19). Changes nothing for a producer that is not watched.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="producerNodeId"/> is not
    /// 01h to 7Fh.</exception>
    /// <exception cref="ArgumentException"><paramref name="producerNodeId"/> is the device's own
    /// node-ID.</exception>
    /// <exception cref="InvalidOperationException">The device is not switched on.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    void RemoveHeartbeatConsumer(byte producerNodeId);

    /// <summary>
    /// The object dictionary of the device: what its USDO server reads and writes (§8.5). Empty
    /// when the device is opened; the application adds the data objects of the device, before it
    /// switches the device on or later.
    /// </summary>
    /// <remarks>
    /// <para>
    /// As USDO server the device answers the transfers in unicast of every USDO client, in
    /// pre-operational and operational (§5.4.5): an upload request with the value of the data
    /// element, its data type and its size, a download request by writing the value and
    /// confirming it. Up to 56 bytes go by the expedited protocols and more by the segmented
    /// ones, which the server processes for a download of any size. What it cannot do it aborts,
    /// with the abort code of Table 31 that names the reason. A download is verified as §8.5.2.3.3 asks: a data type the client indicates has to
    /// be the one of the data element, and for a data type of fixed length the size has to be its
    /// length.
    /// </para>
    /// <para>
    /// While a segmented transfer accesses a sub-index, every other access to it is aborted with
    /// 20h. The value a segmented upload carries is the one of its initial request, and a
    /// segmented download is stored with its last segment. See
    /// <see cref="CanOpenFdNodeOptions.UsdoServerTimeout"/>,
    /// <see cref="CanOpenFdNodeOptions.MaxUsdoServerTransfers"/> and
    /// <see cref="CanOpenFdNodeOptions.MaxUsdoTransferBytes"/>.
    /// </para>
    /// <para>
    /// A request addressed to all servers (§8.5.2.1.3) the device answers like the one addressed
    /// to it alone, by the expedited protocols: a value of more than 56 bytes is not uploaded in
    /// broadcast.
    /// </para>
    /// <para>
    /// Not there yet: the bulk transfers and the remote access.
    /// </para>
    /// </remarks>
    ObjectDictionary ObjectDictionary { get; }

    /// <summary>
    /// Reads a data element of another device as USDO client: the USDO upload service in unicast
    /// (§8.5.2.3.2), by the expedited protocol (§8.5.3.3.2) or the segmented one (§8.5.3.3.6),
    /// whichever the server answers with.
    /// </summary>
    /// <remarks>
    /// The request leaves on CAN-ID 600h + the device's node-ID under a session-ID that changes
    /// from request to request, and the response is the one of that server under that session-ID
    /// for that index and sub-index. Several transfers may wait at once, with one server or with
    /// several. A response the device cannot take it aborts towards the server, and the call
    /// fails with the abort code. A server that answers in segments is asked for them one by one;
    /// each request has the time-out for itself, and the transfer takes up to
    /// <see cref="CanOpenFdNodeOptions.MaxUsdoTransferBytes"/>.
    /// </remarks>
    /// <param name="nodeId">The node-ID of the USDO server, 01h to 7Fh, not the device's own.</param>
    /// <param name="index">The index of the data object.</param>
    /// <param name="subIndex">The sub-index of the data element.</param>
    /// <param name="timeout">How long a response is waited for, counted from when the request was
    /// on the bus; <see cref="CanOpenFdNodeOptions.UsdoResponseTimeout"/> when
    /// <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the wait. Nothing is sent for an expedited transfer;
    /// a segmented one is aborted towards the server.</param>
    /// <returns>The data and the data type the server indicated.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="nodeId"/> or
    /// <paramref name="timeout"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException">The device is not in pre-operational or
    /// operational, or left these states while the transfer waited (§5.4.5).</exception>
    /// <exception cref="UsdoAbortException">The transfer was aborted.</exception>
    /// <exception cref="TimeoutException">No response came in time.</exception>
    /// <exception cref="CanOpenTransportException">The bus did not confirm the request.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    Task<UsdoData> UsdoUploadAsync(byte nodeId, ushort index, byte subIndex, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a data element of every other device as USDO client: the USDO upload service in
    /// broadcast (§8.5.2.1.3), by the expedited protocol (§8.5.3.3.4).
    /// </summary>
    /// <remarks>
    /// The request is addressed to all servers, and each answers for itself: with the data, or
    /// with an abort. A client cannot know how many servers there are, so the call always takes
    /// the whole response time-out and ends with what came within it, which can be nothing.
    /// A response the device cannot take it aborts towards the server that sent it, and the
    /// answer of that server says so. A value of more than 56 bytes is not read this way: its
    /// server aborts.
    /// </remarks>
    /// <param name="index">The index of the data object.</param>
    /// <param name="subIndex">The sub-index of the data element.</param>
    /// <param name="timeout">How long responses are collected, counted from when the request was
    /// on the bus; <see cref="CanOpenFdNodeOptions.UsdoResponseTimeout"/> when
    /// <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the wait. Nothing is sent for it.</param>
    /// <returns>One answer per server that answered in time, in the order the answers came.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException">The device is not in pre-operational or
    /// operational, or left these states while the transfer waited (§5.4.5).</exception>
    /// <exception cref="CanOpenTransportException">The bus did not confirm the request.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    Task<IReadOnlyList<UsdoBroadcastResponse>> UsdoUploadAllAsync(ushort index, byte subIndex, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a data element of every other device as USDO client: the USDO download service in
    /// broadcast (§8.5.2.1.3), by the expedited protocol (§8.5.3.3.5).
    /// </summary>
    /// <param name="index">The index of the data object.</param>
    /// <param name="subIndex">The sub-index of the data element.</param>
    /// <param name="data">The value as it goes on the bus, up to 56 bytes.</param>
    /// <param name="dataType">The data type to indicate, which each server verifies against its
    /// data element; <see langword="null"/> to indicate none.</param>
    /// <param name="timeout">As for <see cref="UsdoUploadAllAsync"/>.</param>
    /// <param name="cancellationToken">Ends the wait. Nothing is sent for it, and servers may have
    /// written the value all the same.</param>
    /// <returns>One answer per server that answered in time, in the order the answers came: the
    /// confirmation of the write, or an abort.</returns>
    /// <exception cref="ArgumentException"><paramref name="data"/> is longer than 56 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException">The device is not in pre-operational or
    /// operational, or left these states while the transfer waited (§5.4.5).</exception>
    /// <exception cref="CanOpenTransportException">The bus did not confirm the request.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    Task<IReadOnlyList<UsdoBroadcastResponse>> UsdoDownloadAllAsync(ushort index, byte subIndex, ReadOnlyMemory<byte> data,
        OdDataType? dataType = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a data element of another device as USDO client: the USDO download service in
    /// unicast (§8.5.2.3.3), by the expedited protocol (§8.5.3.3.3) for up to 56 bytes and by
    /// the segmented one (§8.5.3.3.7) for more. Ends when the server has confirmed the write.
    /// </summary>
    /// <param name="nodeId">The node-ID of the USDO server, 01h to 7Fh, not the device's own.</param>
    /// <param name="index">The index of the data object.</param>
    /// <param name="subIndex">The sub-index of the data element.</param>
    /// <param name="data">The value as it goes on the bus. The device copies it: what the caller
    /// does with the buffer afterwards does not change the transfer.</param>
    /// <param name="dataType">The data type to indicate, which the server verifies against the
    /// data element; <see langword="null"/> to indicate none.</param>
    /// <param name="timeout">As for <see cref="UsdoUploadAsync"/>.</param>
    /// <param name="cancellationToken">Ends the wait. Nothing is sent for an expedited transfer,
    /// and the server may have written the value all the same; a segmented one is aborted towards
    /// the server.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="nodeId"/> or
    /// <paramref name="timeout"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException">The device is not in pre-operational or
    /// operational, or left these states while the transfer waited (§5.4.5).</exception>
    /// <exception cref="UsdoAbortException">The transfer was aborted.</exception>
    /// <exception cref="TimeoutException">No response came in time.</exception>
    /// <exception cref="CanOpenTransportException">The bus did not confirm the request.</exception>
    /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
    Task UsdoDownloadAsync(byte nodeId, ushort index, byte subIndex, ReadOnlyMemory<byte> data, OdDataType? dataType = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default);
}
