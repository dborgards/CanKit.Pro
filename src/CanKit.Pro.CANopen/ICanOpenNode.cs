using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;

namespace CanKit.Pro.CANopen;

/// <summary>
/// A single CANopen node running on top of the CanKit.Pro L2 demux (arc42 §5.3, ADR-5;
/// FR-CO-012). Combines an NMT slave state machine, a local Object Dictionary, an SDO server
/// (for the local OD) and an SDO client (for remote nodes on the same bus), plus the SYNC,
/// EMCY, heartbeat producer/consumer, node-guarding and PDO plumbing of CiA 301 §7.
/// </summary>
/// <remarks>
/// <para>
/// One instance represents one CANopen node identity (1..127) on one physical bus, and serves
/// both roles a CANopen application takes: a <b>device</b> (its own object dictionary, PDOs it
/// produces and consumes, configured by a master over SDO) and a <b>tool or master</b> (the
/// SDO client, the NMT master, heartbeat and node-guarding consumers, the SYNC producer).
/// <see cref="CanOpenNodeOptions.Profile"/> says which of the two this instance is; the default
/// of <c>1F80h</c> follows that profile. Two or more nodes may share the same underlying
/// <see cref="CanKit.Pro.RawCan.ICanBusService"/> so a process-hosted master and one or more
/// simulated slaves can coexist on a virtual bus.
/// </para>
/// <para>
/// The object dictionary is the single source of truth for the node's communication
/// parameters. The methods below that configure a service — <see cref="StartHeartbeatProducer"/>,
/// <see cref="AddHeartbeatConsumer"/>, <see cref="StartSyncProducer"/>,
/// <see cref="ConfigureTpdo"/>, <see cref="ConfigureRpdo"/> — are writes to the
/// corresponding CiA 301 objects (<c>1017h</c>, <c>1016h</c>, <c>1005h</c>/<c>1006h</c>,
/// <c>1800h</c>/<c>1A00h</c>, <c>1400h</c>/<c>1600h</c>), and a value those objects accept from
/// a master over SDO, or from the application through <see cref="ObjectDictionary"/>, takes effect
/// the same way. A value that is not implementable is rejected before it is stored, so the
/// dictionary never describes behaviour the node does not have.
/// </para>
/// <para>
/// <b>Disposing.</b> <see cref="IDisposable.Dispose"/> fails every open transfer with
/// <see cref="ObjectDisposedException"/> (on the node's actor: a subscriber that holds the actor
/// for longer than the actor's five-second shutdown timeout, which is reported through
/// <see cref="BackgroundExceptionOccurred"/>, delays that until it returns), stops the producers and starts no further delivery
/// afterwards (a subscriber that is running when the disposal finishes is not interrupted). It
/// blocks for up to two seconds on the node's reader and event pump to let them finish;
/// <see cref="CanOpenNodeExtensions.DisposeAsync(ICanOpenNode)"/> waits for the same without
/// holding a thread. Either may be called from a subscriber of this node, whichever thread it runs
/// on (an event, <c>ApplicationReset</c>, <c>BackgroundExceptionOccurred</c>): the task that thread
/// belongs to is then not waited for, and it ends when the subscriber returns.
/// </para>
/// </remarks>
public interface ICanOpenNode : IDisposable
{
    /// <summary>Node identifier (1..127) this instance answers as on the bus. <c>0xFF</c> while
    /// an LSS slave has no active node-id yet (CiA 305): nothing on the bus is addressed with it.</summary>
    byte NodeId { get; }

    /// <summary>Options this node was constructed with.</summary>
    CanOpenNodeOptions Options { get; }

    /// <summary>
    /// The local Object Dictionary (FR-CO-001). Shared by SDO server, PDO mapping and application
    /// code. Created with the communication-profile objects CiA 301 requires of a device that
    /// supports SDO, PDO, SYNC, EMCY, heartbeat and guarding (<c>1000h</c>, <c>1001h</c>,
    /// <c>1005h</c>, <c>1006h</c>, <c>100Ch</c>, <c>100Dh</c>, <c>1010h</c>, <c>1011h</c>,
    /// <c>1014h</c>, <c>1016h</c>, <c>1017h</c>, <c>1018h</c>, <c>1200h</c>, and per PDO up to
    /// <see cref="CanOpenNodeOptions.PdoCount"/> the records <c>1400h</c>/<c>1600h</c>/<c>1800h</c>/
    /// <c>1A00h</c> + n − 1 — <c>1400h</c>–<c>1403h</c>, <c>1600h</c>–<c>1603h</c>,
    /// <c>1800h</c>–<c>1803h</c>, <c>1A00h</c>–<c>1A03h</c> for the default four), each at its
    /// CiA 301 default. <c>1000h</c> and <c>1018h</c> carry placeholder values (device type 0,
    /// vendor-id 0 = "no vendor-id assigned") that the application replaces with its own; the
    /// remaining objects are managed by the node and take values, not re-declarations.
    /// </summary>
    ObjectDictionary ObjectDictionary { get; }

    /// <summary>Current NMT slave state of this node.</summary>
    NmtState State { get; }

    /// <summary>
    /// What the device description the node was opened with produced — the entries loaded and
    /// everything the node could not take as written — or <see langword="null"/> when the node
    /// was opened without one and carries the built-in CiA 301 defaults.
    /// </summary>
    DeviceDescriptionReport? DeviceDescription { get; }

    // -----------------------------------------------------------------------------------------
    // Events
    // -----------------------------------------------------------------------------------------

    /// <summary>Raised when a heartbeat or bootup frame is received from any node. Data frames on
    /// <c>0x700 + node-id</c> are heartbeats; a node-guarding response is reported through
    /// <see cref="NodeGuardingReceived"/> instead when a guarding consumer is registered for the
    /// producer.</summary>
    event EventHandler<HeartbeatReceivedEventArgs>? HeartbeatReceived;

    /// <summary>Raised when a configured heartbeat consumer detects a missing heartbeat, which
    /// it can only do once it has received a first one (see <see cref="AddHeartbeatConsumer"/>).
    /// Not discarded when the event queue is over
    /// <see cref="CanOpenNodeOptions.EventQueueCapacity"/> — losing it would leave the peer
    /// looking alive. While a timeout for the same producer is still waiting for the handler,
    /// a further one is folded into it rather than queued again, unless a heartbeat from that
    /// producer was queued in between. The event that waits then reports the newest settings.</summary>
    event EventHandler<HeartbeatTimeoutEventArgs>? HeartbeatTimeout;

    /// <summary>Raised when an EMCY frame is received on the bus (FR-CO-011). Not discarded
    /// when the event queue is over <see cref="CanOpenNodeOptions.EventQueueCapacity"/>. While a
    /// handler is behind, an EMCY identical to one still waiting (same producer, code, register
    /// and manufacturer field) is folded into it, unless another event about that producer was
    /// queued in between, and a producer with
    /// <see cref="CanOpenNodeOptions.EventQueueCapacity"/> distinct emergencies already waiting
    /// has its further ones discarded, reported once per burst on
    /// <see cref="BackgroundExceptionOccurred"/>. The producer is the COB-ID minus <c>080h</c>,
    /// the pre-defined connection set: for a peer whose <c>1014h</c> was moved off that set,
    /// <see cref="EmcyMessage.ProducerNodeId"/> is not the peer's node-id, and the folding above
    /// is keyed on it as well. An EMCY frame shorter than eight bytes (CiA 301 §7.2.7.3.1) raises
    /// no event: it is dropped, not padded, and the first one from each producer is reported on
    /// <see cref="BackgroundExceptionOccurred"/> as a <see cref="CanOpenTransportException"/>;
    /// later ones from that producer are dropped without a report.</summary>
    event EventHandler<EmcyReceivedEventArgs>? EmcyReceived;

    /// <summary>Raised whenever a SYNC frame is received on the configured SYNC COB-ID
    /// (<c>1005h</c>), either from a remote producer or from this node's own producer if echo is
    /// on. Not raised in NMT state Stopped, where SYNC is not active (CiA 301 Table 37).</summary>
    event EventHandler<SyncReceivedEventArgs>? SyncReceived;

    /// <summary>Raised after an RPDO the local node has mapped is received and unpacked into
    /// the OD — immediately for an event-driven RPDO, with the next SYNC for a synchronous one.</summary>
    event EventHandler<RpdoReceivedEventArgs>? RpdoReceived;

    /// <summary>Raised for every NMT master command whose target matches this node (or the
    /// broadcast target 0) and which the node applies. Delivered on the node's event queue, after
    /// the node has acted on the command — for a reset, possibly after the boot-up is on the bus;
    /// to restore application objects before that, use <see cref="ApplicationReset"/>. While this
    /// node is the active flying master it ignores a command addressed to its own node-id, and it
    /// does not apply a broadcast reset or stop to itself.</summary>
    event EventHandler<NmtCommandReceivedEventArgs>? NmtCommandReceived;

    /// <summary>
    /// Raised synchronously on the actor loop during an NMT Reset Node or Reset Communication,
    /// after the communication-profile objects have been restored and before the boot-up is
    /// transmitted: the application restores its own object dictionary objects in the handler,
    /// and the node announces itself only when the handler has returned — a master reacting to
    /// the boot-up never reads a value the reset had not reached. When layer setting services
    /// are on, the pending node-id is already the active one and the pre-defined COB-IDs already
    /// name it. The handler runs on the loop the node's own work runs on, so it must not wait
    /// for the node (an SDO transfer, <see cref="StoreParameters"/>, a configuration method);
    /// its exception is reported through <see cref="BackgroundExceptionOccurred"/> and does not
    /// stop the reset.
    /// </summary>
    event EventHandler<NmtResetEventArgs>? ApplicationReset;

    /// <summary>Raised whenever a node-guarding response (data frame on <c>0x700 + producer</c>
    /// with the toggle bit in bit 7 and the NMT state in bits 0..6) is received for a
    /// configured node-guarding consumer (FR-CO-009 / CiA 301 §7.2.8.3.2.1). A response whose
    /// toggle bit repeats the previous one is "handled as if it was not received"
    /// (§7.2.8.3.2.1): it raises no event and does not re-arm the life time, so a producer that
    /// stops alternating is reported through <see cref="NodeGuardingTimeout"/>.</summary>
    event EventHandler<NodeGuardingReceivedEventArgs>? NodeGuardingReceived;

    /// <summary>Raised when a configured node-guarding consumer's life-time
    /// (<c>guardTime × lifeTimeFactor</c>) elapses without seeing an answer to the RTR poll
    /// (FR-CO-009). Not discarded when the event queue is over
    /// <see cref="CanOpenNodeOptions.EventQueueCapacity"/> — losing it would leave the peer
    /// looking alive. While a timeout for the same producer is still waiting for the handler,
    /// a further one is folded into it rather than queued again, unless a guarding response from
    /// that producer was queued in between. The event that waits then reports the newest settings.</summary>
    event EventHandler<NodeGuardingTimeoutEventArgs>? NodeGuardingTimeout;

    /// <summary>
    /// Producer-side life guarding (CiA 301 §7.2.8.2.2.2 / §7.2.8.3.2.1): raised with
    /// <see cref="LifeGuardingState.Occurred"/> when this node, being guarded by a master, was
    /// not polled within its node life time (<c>100Ch</c> guard time × <c>100Dh</c> life time
    /// factor, both from the object dictionary), and with <see cref="LifeGuardingState.Resolved"/>
    /// when a poll arrives again afterwards. Guarding starts with the first RTR the node answers;
    /// both objects at 0 (the default) disable it, and so does an RTR the node does not answer --
    /// with the heartbeat producer on, or with <see cref="CanOpenNodeOptions.RespondToNodeGuardingRtr"/>
    /// off.
    /// </summary>
    event EventHandler<LifeGuardingEventArgs>? LifeGuardingEvent;

    /// <summary>
    /// Reports exceptions from the actor loop, subscription reader, and resource cleanup.
    /// <para>
    /// Raised on a thread-pool thread, never on the node's actor loop or its event pump, so a
    /// handler may wait on the node -- an SDO transfer, <see cref="StoreParameters"/>, a
    /// configuration method, <see cref="IDisposable.Dispose"/> -- without deadlocking the actor
    /// (#356). Reports are delivered one at a time, in the order they were made; a handler that
    /// blocks holds up the reports behind it, not the node. Each handler is called on its own,
    /// so one that throws does not keep the report from the handlers after it; its exception is
    /// dropped. Ordinary background reporting ends when disposal completes. A report already
    /// queued can still be delivered, and a profile resource released after its final callback
    /// can still report a cleanup failure after <see cref="IDisposable.Dispose"/> returns.
    /// If a handler disposes the node during a report, delivery of that report ends. If the
    /// node was already disposed when delivery began, every handler receives the report.
    /// </para>
    /// </summary>
    event EventHandler<Exception>? BackgroundExceptionOccurred;

    // -----------------------------------------------------------------------------------------
    // NMT master (FR-CO-007)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Sends an NMT master command (COB-ID <c>0x000</c>). <paramref name="targetNodeId"/>
    /// zero means broadcast to all nodes. This method only transmits the command and does not
    /// apply it to the local node. Whether the node obeys it anyway depends on the adapter: one
    /// that delivers the node's own transmits back (a loopback, or hardware in an echo mode) hands
    /// it to the receive path, where it is applied via <see cref="NmtCommandReceived"/>; one that
    /// does not (Normal mode on a non-echoing adapter) leaves the node's own NMT state alone, which
    /// then follows the boot-up of an active flying master (bit 2 of <c>1F80h</c> clear) or another
    /// master. Do not rely on either.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="command"/> is none of the
    /// five command specifiers of CiA 301 §7.2.8.3.1, or <paramref name="targetNodeId"/> is above
    /// 127. Nothing is sent.</exception>
    Task SendNmtCommandAsync(NmtCommand command, byte targetNodeId,
        CancellationToken cancellationToken = default);

    // -----------------------------------------------------------------------------------------
    // Flying master and boot-up (CiA 302-2 version 4.1.0 — see the package README)
    // -----------------------------------------------------------------------------------------

    /// <summary>Role in the flying-master election. <see cref="Nmt.FlyingMasterRole.Inactive"/>
    /// until <see cref="StartFlyingMaster"/> or until bits 0 and 5 of <c>1F80h</c> are set.</summary>
    FlyingMasterRole FlyingMasterRole { get; }

    /// <summary>Node-id of the active NMT master, once one is known: this node's own id when
    /// <see cref="FlyingMasterRole"/> is <see cref="Nmt.FlyingMasterRole.Active"/>.</summary>
    byte? ActiveFlyingMasterNodeId { get; }

    /// <summary>Priority level (0 highest, 2 lowest) of <see cref="ActiveFlyingMasterNodeId"/>.</summary>
    ushort? ActiveFlyingMasterPriority { get; }

    /// <summary>Raised when this node becomes the active master, yields, forces a new election,
    /// loses the active master, sees an inconsistent claim, or times out a mandatory slave.</summary>
    event EventHandler<FlyingMasterChangedEventArgs>? FlyingMasterChanged;

    /// <summary>
    /// Joins the NMT flying-master election at <paramref name="priorityLevel"/> (0 highest, 2
    /// lowest). Writes that level to <c>1F90h:03</c> and sets bits 0 and 5 of <c>1F80h</c>.
    /// The first election after this call is a cold boot: if no master answers, the node
    /// broadcasts NMT Reset Communication and runs the election again as a warm boot. That
    /// reset restores power-on values, so this method records <c>1F80h</c>, <c>1F81h</c>,
    /// <c>1F84h</c>–<c>1F88h</c>, <c>1F89h</c>, <c>1F90h</c> and, when configuration checking is
    /// enabled, <c>1F26h</c>/<c>1F27h</c> as power-on values before it starts; call
    /// <see cref="StoreParameters"/> first if the rest of the configuration must survive the same
    /// reset. After the node becomes the active master it boots the slaves assigned in
    /// <c>1F81h</c> (see the package README).
    /// </summary>
    /// <param name="priorityLevel">0, 1 or 2. Lower wins. Equal priority does not depose an
    /// active master; in a timeslot race the lower node-id waits less and claims first.</param>
    /// <param name="activeMasterHeartbeatTimeout">While this node stands by, a heartbeat consumer
    /// (<c>1016h</c>) for the active master is installed at this timeout unless one already
    /// exists. A timeout starts a new election. When this node becomes the active master and
    /// <c>1017h</c> is 0, the producer is started at half this timeout so peers can see the loss.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="priorityLevel"/> is above 2,
    /// or <paramref name="activeMasterHeartbeatTimeout"/> is outside 1..65535 ms.</exception>
    /// <exception cref="ArgumentException"><c>1F90h:04</c> is not greater than 127 times
    /// <c>1F90h:05</c>, so the timeslots would not keep a better priority ahead of a worse one.</exception>
    void StartFlyingMaster(ushort priorityLevel, TimeSpan activeMasterHeartbeatTimeout);

    /// <summary>Leaves the election: clears bits 0 and 5 of <c>1F80h</c> and drops a heartbeat
    /// consumer this node installed for the active master. Recorded as the power-on value of
    /// <c>1F80h</c>, so a later reset does not rejoin.</summary>
    void StopFlyingMaster();

    // -----------------------------------------------------------------------------------------
    // Heartbeat producer / consumer (FR-CO-008)
    // -----------------------------------------------------------------------------------------

    /// <summary>Starts (or replaces) the local heartbeat producer with
    /// <paramref name="interval"/>: writes <c>1017h</c> (producer heartbeat time, 1..65535 ms).
    /// While the producer is active the node uses the heartbeat protocol and does not answer
    /// node-guarding RTRs (CiA 301 §7.2.8.3.2.2).</summary>
    void StartHeartbeatProducer(TimeSpan interval);

    /// <summary>Stops the local heartbeat producer: writes <c>1017h</c> = 0.</summary>
    void StopHeartbeatProducer();

    /// <summary>Registers (or replaces) a heartbeat consumer for
    /// <paramref name="producerNodeId"/> in a free sub-index of <c>1016h</c> (consumer heartbeat
    /// time; the array grows as consumers are added): once a heartbeat of that node has been
    /// received, the node raises <see cref="HeartbeatTimeout"/> if the next one does not follow
    /// within <paramref name="timeout"/> (1..65535 ms).</summary>
    /// <remarks>
    /// Monitoring starts with the first heartbeat received after the consumer was registered
    /// (CiA 301 §7.5.2.19); the boot-up message of the node counts as one. Until then the state
    /// of the producer is unknown and no timeout is raised, so a node that never appears is not
    /// reported by this consumer. A master that has to notice a slave that does not start uses
    /// the boot procedure for it (<see cref="CanOpenNodeOptions.EnableBootErrorControl"/>).
    /// Replacing the time of a consumer whose producer has been heard starts the new time at
    /// once. A consumer that was removed and registered again waits for a heartbeat again.
    /// </remarks>
    void AddHeartbeatConsumer(byte producerNodeId, TimeSpan timeout);

    /// <summary>Removes a previously-registered heartbeat consumer for
    /// <paramref name="producerNodeId"/> (clears its <c>1016h</c> entry). No-op if none was
    /// registered.</summary>
    void RemoveHeartbeatConsumer(byte producerNodeId);

    // -----------------------------------------------------------------------------------------
    // SYNC (FR-CO-010)
    // -----------------------------------------------------------------------------------------

    /// <summary>Starts a periodic SYNC producer with the given interval: writes <c>1006h</c>
    /// (communication cycle period, in µs) and sets bit 30 of <c>1005h</c> ("device generates
    /// SYNC"). SYNC is not transmitted in NMT state Stopped (CiA 301 Table 37).</summary>
    void StartSyncProducer(TimeSpan interval);

    /// <summary>Stops the periodic SYNC producer: clears bit 30 of <c>1005h</c>.</summary>
    void StopSyncProducer();

    /// <summary>Transmits a single SYNC frame (payload-less) on the SYNC COB-ID configured in
    /// <c>1005h</c>.</summary>
    /// <remarks>This is a raw send, not the producer: it is not gated by the NMT state and not by
    /// bit 30 of <c>1005h</c> ("device generates SYNC"), so a node in Stopped, or one that is not
    /// configured to produce SYNC, transmits when asked. The periodic producer
    /// (<see cref="StartSyncProducer(TimeSpan)"/>) is the one that follows CiA 301 Table 37.</remarks>
    Task SendSyncAsync(CancellationToken cancellationToken = default);

    // -----------------------------------------------------------------------------------------
    // EMCY (FR-CO-011)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Transmits an EMCY frame from this node on the COB-ID configured in <c>1014h</c>, after
    /// writing <paramref name="errorRegister"/> to <c>1001h</c> so the error register a master
    /// reads over SDO is the one the last EMCY carried: the write and the transmission are one
    /// ordered step on the node's actor loop, and every EMCY of this node goes out through one
    /// ordered path, so overlapping calls reach the bus in the order the register was written.
    /// The returned task faults with <see cref="InvalidOperationException"/> when EMCY is disabled
    /// (bit 31 of <c>1014h</c> set).
    /// </summary>
    /// <remarks>
    /// No EMCY is started in NMT state Stopped (CiA 301 v4.2.0 §7.3.2.2.4, Table 37), whatever the
    /// options; one already handed to the driver when the Stop is processed still goes out.
    /// <list type="bullet">
    /// <item>An EMCY requested in Stopped is kept back, the most recent one only, and its task
    /// completes at once. It is transmitted when the node leaves Stopped; an NMT reset discards it.</item>
    /// <item>An EMCY requested before, which waits because its turn on the ordered path came while
    /// the node is Stopped — queued behind a slow send, for instance — goes out when the node leaves
    /// Stopped, in order with those behind it and ahead of the one kept back. Its task stays pending
    /// while it waits and completes once it has been transmitted; cancelling
    /// <paramref name="cancellationToken"/> while it waits withdraws it, without a frame and without a
    /// write of <c>1001h</c>, and cancels the task. Across an NMT reset it is kept and goes out behind
    /// that reset's boot-up, on the COB-ID active then; with <c>EnableEmcyInhibit</c> or
    /// <c>EnableErrorBehavior</c> set, a reset drops it instead, and its task completes without a
    /// frame. Disposing the node while it waits completes its task without a frame, as for an EMCY
    /// queued on disposal.</item>
    /// </list>
    /// <para>That reset rule is for the EMCYs this method orders. An EMCY the node raises for its own
    /// error state — a communication error, or the <c>0000h</c> that ends one — that has not been
    /// transmitted when an NMT reset is processed is dropped by it, whatever the options and wherever
    /// it waits: queued behind a slow send, or waiting in Stopped. It sends no frame and enters nothing
    /// in <c>1003h</c>: the reset ended that error without an EMCY (CiA 301 v4.2.0 §7.2.7.1, Figure 37,
    /// transitions 5 and 0).</para>
    /// <para>Bit 6 of <paramref name="errorRegister"/> is reserved and always 0 (CiA 301 v4.2.0
    /// §7.5.2.2, Table 54): it is transmitted and recorded in <c>1001h</c> as 0, whatever is passed,
    /// and the call proceeds as it would with the bit clear. A later major version will refuse it.
    /// Bit 7 is manufacturer-specific and is carried as passed.</para>
    /// <para>Bit 0 of <paramref name="errorRegister"/>, the generic error, is set by the node whenever
    /// the call reports or leaves an error, because the generic error is signalled at any error
    /// situation (same table): when the register names any other error, and when
    /// <paramref name="errorCode"/> lies outside the class <c>00xxh</c> even with a register of 0. An
    /// error reset (<c>0000h</c>) with a register of 0 passes 0, and one that leaves errors in the
    /// register keeps bit 0 with them. <paramref name="errorCode"/> is transmitted as passed and no
    /// further EMCY is produced.</para>
    /// <para>An error reported here stands until the application reports its end. The node cannot
    /// tell when an application's error is gone, so it never clears the application's part of
    /// <c>1001h</c> itself: not when its own errors end, and not on an NMT reset. Until then that
    /// part, bit 0 included, is in <c>1001h</c> and in the register of every later EMCY, the node's own
    /// <c>0000h</c> among them. To end it, call this method with <c>0000h</c> and the bits that
    /// remain, 0 when none does (Figure 37, transitions 2 and 4). This holds for an error code
    /// reported with a register of 0 as well: it set bit 0, and only such a reset clears it. The
    /// node's own errors are independent of the application's in the same way: an error reset of the
    /// application leaves them in the register, and they end with their own cause, in either
    /// order.</para>
    /// </remarks>
    Task SendEmcyAsync(ushort errorCode, byte errorRegister,
        ReadOnlyMemory<byte> manufacturerSpecific = default,
        CancellationToken cancellationToken = default);

    // -----------------------------------------------------------------------------------------
    // Peer device description (SDO client gate)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Binds the EDS or DCF of remote node <paramref name="nodeId"/>. Client SDO transfers to
    /// that node then proceed only for (index, sub-index) pairs the description declares
    /// (<see cref="CanOpenDeviceDescription.Contains"/>). Replaces a description already bound
    /// for the same node-id. The description is read at the start of each transfer, without
    /// synchronization against an edit of the bound instance in place
    /// (<see cref="CanOpenDeviceDescription.Objects"/>): edit it only while no call that reads
    /// it is running, or bind another one.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="description"/> is a DCF whose commissioned node-id is not
    /// <paramref name="nodeId"/>. An EDS has no commissioned node-id and may be bound to any node.
    /// A rejected bind leaves the description already stored for that node in place.
    /// </exception>
    /// <remarks>
    /// Without a description bound for the server, <see cref="SdoUploadAsync(byte, ushort, byte, Sdo.SdoTransferMode, CancellationToken)"/>
    /// and <see cref="SdoDownloadAsync(byte, ushort, byte, ReadOnlyMemory{byte}, Sdo.SdoTransferMode, CancellationToken)"/>
    /// transfer only <c>1000h:00</c>, <c>1001h:00</c> and <c>1018h:00</c>–<c>04</c>
    /// (<see cref="PeerSdoAccessException.IsAllowedWithoutPeerDescription"/>). Once a description
    /// is bound, those objects are allowed only when the file lists them. A refused transfer
    /// throws <see cref="PeerSdoAccessException"/> before any frame is sent.
    /// </remarks>
    void BindPeerDeviceDescription(byte nodeId, CanOpenDeviceDescription description);

    /// <summary>The description bound for <paramref name="nodeId"/>, or <see langword="null"/>.</summary>
    CanOpenDeviceDescription? GetPeerDeviceDescription(byte nodeId);

    /// <summary>Drops the description bound for <paramref name="nodeId"/>. No-op when none is bound.
    /// Afterwards the mandatory-object exemption applies to that node again.</summary>
    void UnbindPeerDeviceDescription(byte nodeId);

    // -----------------------------------------------------------------------------------------
    // SDO client (FR-CO-002 / FR-CO-003)
    // -----------------------------------------------------------------------------------------

    /// <summary>Reads an object from <paramref name="serverNodeId"/>'s OD using
    /// <see cref="SdoTransferMode.Auto"/> (the server's initiate response decides expedited vs.
    /// segmented; the size is unknown up front so Auto does not select block upload — pass
    /// <see cref="SdoTransferMode.Block"/> explicitly).
    /// Source-compatible overload for callers that pass a positional
    /// <see cref="CancellationToken"/>.</summary>
    Task<byte[]> SdoUploadAsync(byte serverNodeId, ushort index, byte subindex,
        CancellationToken cancellationToken);

    /// <summary>Reads an object from <paramref name="serverNodeId"/>'s OD.
    /// <see cref="SdoTransferMode.Auto"/> uses the classic client because the payload length is
    /// unknown until the server replies — whether that reply is expedited or segmented is the
    /// server's choice and is handled transparently. Pass <see cref="SdoTransferMode.Block"/> to
    /// force block transfer (CiA 301 §7.2.4.3.12–7.2.4.3.15).
    /// (FR-CO-002 / FR-CO-003 / FR-CO-004). Refused locally with
    /// <see cref="PeerSdoAccessException"/> when the pair is not allowed for
    /// <paramref name="serverNodeId"/>; see <see cref="BindPeerDeviceDescription"/>.
    /// One transfer per server is in flight at a time: with one in flight — a safety transaction
    /// with that server counts as one for its whole length — the call fails with
    /// <see cref="InvalidOperationException"/> before anything is sent.</summary>
    /// <remarks>The client is not gated by this node's NMT state: it transfers in Stopped too,
    /// as <see cref="SendSyncAsync"/> sends (#254). What CiA 301 Table 37 rules out in Stopped is
    /// applied to this node's SDO server.</remarks>
    Task<byte[]> SdoUploadAsync(byte serverNodeId, ushort index, byte subindex,
        SdoTransferMode mode = SdoTransferMode.Auto,
        CancellationToken cancellationToken = default);

    /// <summary>Writes an object to <paramref name="serverNodeId"/>'s OD using
    /// <see cref="SdoTransferMode.Auto"/>. Source-compatible overload for callers that pass a
    /// positional <see cref="CancellationToken"/> after <paramref name="data"/>.</summary>
    Task SdoDownloadAsync(byte serverNodeId, ushort index, byte subindex,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken);

    /// <summary>Writes an object to <paramref name="serverNodeId"/>'s OD.
    /// <see cref="SdoTransferMode.Auto"/> selects the transport from the <paramref name="data"/>
    /// length: at or above <see cref="CanOpenNodeOptions.SdoBlockThresholdBytes"/> block transfer,
    /// and below it the CiA 301 split — 1..4 bytes expedited, an empty value and 5 bytes and up
    /// segmented (the expedited encoding cannot express 0 bytes). The
    /// threshold is checked first, so it also decides the expedited range: a threshold of 1..4
    /// (which the options permit) sends a short payload by block transfer rather than expedited.
    /// Pass
    /// <see cref="SdoTransferMode.Block"/> to force block transfer below that threshold; the
    /// expedited/segmented split itself is dictated by CiA 301 and is not selectable.
    /// Refused locally with <see cref="PeerSdoAccessException"/> when the pair is not allowed
    /// for <paramref name="serverNodeId"/>; see <see cref="BindPeerDeviceDescription"/>.
    /// One transfer per server is in flight at a time: with one in flight — a safety transaction
    /// with that server counts as one for its whole length — the call fails with
    /// <see cref="InvalidOperationException"/> before anything is sent.</summary>
    /// <remarks>
    /// <para>Not gated by this node's NMT state, as
    /// <see cref="SdoUploadAsync(byte, ushort, byte, SdoTransferMode, CancellationToken)"/>.</para>
    /// <para>Cancelling <paramref name="cancellationToken"/> ends the returned task as cancelled and
    /// sends the server an abort (<c>0800 0000h</c>). During a block download the sub-block
    /// being sent stops before its next segment, but the segment it had already started to hand to
    /// the bus is not recalled: it can reach the bus after the abort, and after the initiate of a
    /// transfer to the same server started right after the cancellation (#377). The task does not
    /// wait for the abort to be on the wire.</para>
    /// </remarks>
    Task SdoDownloadAsync(byte serverNodeId, ushort index, byte subindex,
        ReadOnlyMemory<byte> data,
        SdoTransferMode mode = SdoTransferMode.Auto,
        CancellationToken cancellationToken = default);

    // -----------------------------------------------------------------------------------------
    // PDO (FR-CO-005 / FR-CO-006)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Configures (or replaces) TPDO <paramref name="pdoIndex"/> (1..PdoCount) by writing its
    /// communication record <c>1800h + n − 1</c> and mapping record <c>1A00h + n − 1</c>, in the
    /// CiA 301 §7.5.2.38 re-mapping order (PDO invalidated, mapping rewritten, parameters set,
    /// PDO validated). Values not provided use CiA 301 defaults: the COB-ID is the pre-defined
    /// connection set entry, the inhibit time is 0 (off), and the event timer is
    /// <see cref="CanOpenNodeOptions.DefaultTpdoEventTimerInterval"/> for
    /// <see cref="TpdoTransmission.EventTimer"/> and 0 otherwise. The writes are one transaction
    /// on the node's actor loop and under the dictionary's write gate: the method returns with
    /// the configuration applied, and neither another caller, nor an SDO download, nor a direct
    /// dictionary write interleaves with the sequence.
    /// </summary>
    /// <param name="pdoIndex">TPDO number 1..CanOpenNodeOptions.PdoCount (or the description's higher count).</param>
    /// <param name="mapping">The mapped objects; copied into the mapping record. Every target
    /// must exist in the OD, be PDO-mappable and readable, and have the mapped bit length. A dummy
    /// entry <c>0001h</c>–<c>0007h</c> (sub-index 0) touches no object but must have its data
    /// type's bit length too (<see cref="PdoMappingEntry.DummyBitLength"/>).</param>
    /// <param name="transmission">Trigger mode; see <see cref="TpdoTransmission"/>. Cyclic
    /// "every n-th SYNC" is configured by writing the raw byte to <c>1800h:02</c> instead.</param>
    /// <param name="cobId">The <c>1800h:01</c> word: a CAN-ID plus the CiA 301 control
    /// bits — bit 31 set configures the PDO but leaves it disabled ("PDO does not exist"), bit 30
    /// set forbids RTR on it. Bit 29 selects a 29-bit CAN-ID; PDOs above 4 require an explicit COB-ID.</param>
    /// <param name="eventTimerInterval">Event timer for <see cref="TpdoTransmission.EventTimer"/>,
    /// 1..65535 ms; ignored for the other modes.</param>
    /// <param name="inhibitTime">Minimum interval between two transmissions of an event-driven
    /// TPDO (<c>1800h:03</c>, in multiples of 100 µs, at most 6.5535 s). Has no effect on the
    /// synchronous and RTR-only modes, per CiA 301 §7.5.2.37.</param>
    /// <exception cref="ArgumentException">A value was rejected; the message names the CiA 301
    /// abort code the same write would have produced over SDO. The PDO is left disabled. Also
    /// thrown, before anything is written, when the PDO is not declared on this node (a bound
    /// description omits its records), or when the bound description declares no inhibit time
    /// (<c>1800h:03</c>) or no event timer (<c>1800h:05</c>) — both optional per CiA 301 Table 71 —
    /// and a non-zero value is requested for the absent one.</exception>
    void ConfigureTpdo(int pdoIndex, PdoMapping mapping,
        TpdoTransmission transmission = TpdoTransmission.EventDriven,
        uint? cobId = null,
        TimeSpan? eventTimerInterval = null,
        TimeSpan? inhibitTime = null);

    /// <summary>
    /// Configures (or replaces) RPDO <paramref name="pdoIndex"/> (1..PdoCount) by writing its
    /// communication record <c>1400h + n − 1</c> and mapping record <c>1600h + n − 1</c>. Incoming
    /// frames matching the COB-ID unpack into the local OD and raise <see cref="RpdoReceived"/> —
    /// immediately, or with the next SYNC for <see cref="RpdoTransmission.Synchronous"/>.
    /// <paramref name="cobId"/> is the <c>1400h:01</c> word (bit 31 set = configured but disabled;
    /// bit 29 selects an extended CAN frame; bit 30, the RTR bit of a TPDO, has no meaning for an
    /// RPDO and is accepted and ignored); the CAN-ID must not be one CiA 301 §7.3.5 restricts.
    /// The writes are one transaction on the actor loop, as for <see cref="ConfigureTpdo"/>.
    /// </summary>
    /// <exception cref="ArgumentException">A value was rejected; see <see cref="ConfigureTpdo"/>.</exception>
    void ConfigureRpdo(int pdoIndex, PdoMapping mapping, uint? cobId = null,
        RpdoTransmission transmission = RpdoTransmission.EventDriven);

    /// <summary>Requests a TPDO transmission from the application (CiA 301 "internal event").
    /// Event-driven TPDOs (<c>FEh</c>/<c>FFh</c>) transmit subject to their inhibit time; a
    /// synchronous-acyclic TPDO (<c>00h</c>) transmits after the next SYNC. The other types do
    /// not react to an event, so the call sends nothing for them: a cyclic TPDO
    /// (<c>01h</c>–<c>F0h</c>) is transmitted by the SYNC, and an RTR-only TPDO
    /// (<c>FCh</c>/<c>FDh</c>) by an RTR. The node still respects the current NMT state (only
    /// fires in <see cref="NmtState.Operational"/>); a call that sends nothing completes
    /// normally, as for a PDO that is not valid.</summary>
    Task TriggerTpdoAsync(int pdoIndex, CancellationToken cancellationToken = default);

    /// <summary>
    /// Decodes a PDO payload of <paramref name="peerNodeId"/> and writes each mapped object to
    /// <paramref name="sink"/>. Nothing is written to this node's object dictionary, and a frame
    /// that is not one of this node's own RPDOs is still not applied when it arrives: this method
    /// is the only path that splits a peer PDO.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Which PDO the COB-ID belongs to is read live from <c>1400h:01</c> / <c>1800h:01</c> when a
    /// peer description bound for <paramref name="peerNodeId"/> declares the record; without a
    /// binding the peer-SDO gate refuses every PDO record before a frame is sent, and the whole
    /// observation is decoded from <paramref name="peerDescription"/>. A
    /// value that comes back is used ahead of <paramref name="peerDescription"/>, including a PDO
    /// the device marks invalid (bit 31 set) or a CAN-ID the file does not name. The same entry
    /// in the file (<c>$NODEID</c> resolved to <paramref name="peerNodeId"/>) is used only when
    /// that upload aborts, times out, is refused by the peer-SDO gate, or does not return a word.
    /// A CAN-ID CiA 301 §7.3.5 restricts is not accepted from either source. Observations of one
    /// peer are serialized, so two of them do not fail each other on the one-transfer-per-server
    /// limit.
    /// </para>
    /// <para>
    /// The live reads of one observation are one snapshot of the peer: the peer's SDO channel is
    /// taken without waiting and held to the end, so a safety transaction that starts meanwhile
    /// waits for it and another SDO call of this node to that peer is refused as in flight. A
    /// channel busy at the start — a call in flight, a safety transaction — makes every live read
    /// of that observation "already in flight", and the whole snapshot is the file's; a live
    /// COB-ID is never combined with the file's mapping because a caller came in between.
    /// </para>
    /// <para>
    /// The mapping is the live record <c>1600h</c>–<c>17FFh</c> or <c>1A00h</c>–<c>1BFFh</c>,
    /// uploaded over the same SDO client. A pair the bound peer description does not allow is
    /// refused before a frame is sent and is a failed live read. An upload that aborts or times
    /// out, or an invalid mapping exceeding 64 bits, makes the live record unavailable and the
    /// mapping in the file is used instead. Mapping counts FEh/FFh decode an MPDO multiplexer.
    /// A record neither the device nor the file can supply is not decoded.
    /// </para>
    /// <para>
    /// The split follows the same length rule as an RPDO this node consumes: fewer bytes than
    /// the mapping writes nothing; extra bytes are ignored; a dummy entry <c>0001h</c>–<c>0007h</c>
    /// consumes its bits and writes no signal.
    /// </para>
    /// </remarks>
    /// <param name="peerNodeId">The node whose PDO this payload is (1..127).</param>
    /// <param name="cobId">The observed ID, with bit 29 set for an extended frame.</param>
    /// <param name="payload">The PDO data, 0..8 bytes.</param>
    /// <param name="peerDescription">EDS or DCF of the peer. Supplies the COB-ID and the mapping
    /// when the live read of that record fails.</param>
    /// <param name="sink">Where each decoded object is written.</param>
    /// <param name="cancellationToken">Cancels an in-flight mapping upload. Cancellation is not a
    /// failed read: the file is not used in its place. It is checked last when the reads are
    /// done, before the first signal is written; from then on the observation is delivered, and a
    /// token cancelled or a node disposed meanwhile, from inside <paramref name="sink"/> say, no
    /// longer turns it into an exception.</param>
    /// <exception cref="ArgumentNullException"><paramref name="peerDescription"/> or
    /// <paramref name="sink"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="peerNodeId"/> is outside
    /// 1..127, <paramref name="cobId"/> is not a valid base or extended PDO key, or <paramref name="payload"/> is
    /// longer than 8 bytes.</exception>
    Task<ForeignPdoObserveResult> ObserveForeignPdoAsync(byte peerNodeId, uint cobId,
        ReadOnlyMemory<byte> payload, CanOpenDeviceDescription peerDescription, IForeignPdoSink sink,
        CancellationToken cancellationToken = default);

    // -----------------------------------------------------------------------------------------
    // Parameter storage (CiA 301 §7.5.2.13 / §7.5.2.14)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Takes the current values of the node's communication-profile objects as the power-on
    /// values an NMT reset restores — the local equivalent of a master writing "save" to
    /// <c>1010h:01</c>. Without a store, a reset restores the CiA 301 defaults the node was
    /// created with, so a device configured through <see cref="ConfigureTpdo"/> /
    /// <see cref="ConfigureRpdo"/> calls this once its configuration is complete.
    /// </summary>
    void StoreParameters();

    /// <summary>
    /// Marks the stored power-on values for discarding: the next NMT reset restores the CiA 301
    /// defaults the node was created with (the local equivalent of a master writing "load" to
    /// <c>1011h:01</c>; per §7.5.2.14 the defaults become valid with the reset, not before).
    /// </summary>
    void RestoreDefaultParameters();

    // -----------------------------------------------------------------------------------------
    // Node-Guarding (FR-CO-009, CiA 301 §7.2.8.3.2.1)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the node-guarding consumer for <paramref name="producerNodeId"/>: sends an RTR
    /// on <c>0x700 + producerNodeId</c> every <paramref name="guardTime"/> and expects the peer
    /// to reply with a one-byte data frame (toggle bit in bit 7, NMT state in bits 0..6). If
    /// <c>guardTime × lifeTimeFactor</c> elapses without a valid response the node raises
    /// <see cref="NodeGuardingTimeout"/>. Replaces any existing consumer for the same peer.
    /// </summary>
    /// <remarks>
    /// The first RTR leaves at once, and the others keep a grid of one <paramref name="guardTime"/>
    /// from there: a poll the node gets to late leaves at once and the next one at its own time,
    /// and of several overdue polls one is sent. Starting the consumer again starts a new grid.
    /// </remarks>
    void StartNodeGuardingConsumer(byte producerNodeId, TimeSpan guardTime, byte lifeTimeFactor);

    /// <summary>Stops the node-guarding consumer for <paramref name="producerNodeId"/>. No-op
    /// when none is running.</summary>
    void StopNodeGuardingConsumer(byte producerNodeId);
}
