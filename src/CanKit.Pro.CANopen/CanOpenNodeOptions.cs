using System;
using System.Collections.Generic;
using System.ComponentModel;
using CanKit.Pro.CANopen.Application;
using CanKit.Pro.CANopen.Lss;

namespace CanKit.Pro.CANopen;

/// <summary>
/// Runtime configuration for a <see cref="CanOpenNode"/>. All values are captured at construction
/// time and treated as immutable for the node's lifetime; use <c>With(...)</c> to derive a
/// modified template for tests.
/// </summary>
/// <remarks>
/// The SDO client timeout defaults to one second, which matches the widely-used CANopen master
/// libraries (canopen.py, CANopenNode host tools). The heartbeat and SYNC producers are off by
/// default — enable them explicitly through the node's public API when needed.
/// </remarks>
public sealed class CanOpenNodeOptions
{
    /// <summary>
    /// Require matching nonzero configuration date/time in 1F26h/1F27h against the slave's
    /// 1020h:01/:02 before automatic Start or accepting an Operational announcement.
    /// With both configuration options false, expectation objects stay application-owned and no check runs.
    /// </summary>
    /// <remarks>
    /// Enables managed UNSIGNED32 expectation arrays (one entry per node-id, initially zero).
    /// A zero expectation or mismatch reports ConfigurationRequired and prevents Start;
    /// a separate EnableBootConfigurationDownload opt-in can apply a registered configuration. Uploads share the
    /// peer SDO channel and require a bound EDS/DCF permitting both 1020h uploads.
    /// Mandatory failures halt boot; optional failures
    /// follow the selected announcement-based or active retry policy. Copies preserve this option.
    /// This option alone enables the verification part of CiA 302-2 §3.5.
    /// </remarks>
    public bool RequireBootConfigurationMatch { get; init; }

    /// <summary>Enable automatic CiA 302-2 §3.5 configuration updates from streams registered
    /// with SetSlaveBootConfiguration. Default false. Implies configuration comparison and
    /// the 1000h device-type upload. Enables managed 1F8Ah restore sub-indexes, initially zero.</summary>
    /// <remarks>Zero/mismatching 1F26h/1F27h expectations download a registered stream;
    /// without one, ConfigurationRequired still blocks Start. All targets require a bound
    /// writable EDS/DCF declaration. The slave enters Pre-operational before writing.
    /// When 1F81h bit 7 and 1F8Ah are nonzero, acknowledged 1011h restore is followed by
    /// confirmed Reset Node and a valid post-handoff boot-up announcement, waiting at most
    /// SdoTimeout after confirmation. Successful DCF
    /// download permits subsequent safety verification and Start; no implicit store or
    /// signature write is added. A failed sequence retains its acknowledged prefix.</remarks>
    public bool EnableBootConfigurationDownload { get; init; }

    /// <summary>Enable the CiA 302-2 §4.1 error-control startup stage before automatic
    /// slave Start or accepting Operational. Default false. Runs after enabled identity and
    /// configuration checks, before safety verification. Does not enable those earlier checks.</summary>
    /// <remarks>A configured local 1016h entry requires a fresh, valid heartbeat within its
    /// consumer time, measured from this stage's entry. Comparable host RX timestamps are
    /// required. Heartbeat has priority over node guarding. Otherwise nonzero guard time and
    /// retry factor from 1F81h start guarding; zero in either field disables automatic guarding.
    /// Retry factor N allows N additional missed guard-time windows before a timeout event;
    /// an accepted response restores that allowance. Guarding starts without waiting for a reply.
    /// This option replaces existing guarding consumers of assigned, boot-enabled slaves.
    /// Boot-owned pollers stop on role loss, halt, reset or disposal; explicit later replacements
    /// remain application-owned. Heartbeat configuration survives the master's cold reset;
    /// relevant live edits restart boot. Failures follow the existing mandatory/optional policy.
    /// Automatic Starts are individual. Start suppression skips this stage. Does not implement
    /// the ongoing CiA 302-2 §4.2 error handler. Copy methods preserve the option.</remarks>
    public bool EnableBootErrorControl { get; init; }

    /// <summary>Enable CiA 302-2 §4.2 runtime reactions to heartbeat/guarding timeouts.
    /// Default false. Implies EnableBootErrorControl behaviour, without enabling identity or
    /// configuration options. Applies after automatic peer boot, or to application-owned peers.</summary>
    /// <remarks>For a mandatory peer, 1F80h bit 6 requests broadcast Stop; otherwise bit 4
    /// requests broadcast Reset Node. Both halt automatic boot. Other assigned peers receive
    /// individual Reset Node followed by confirmed fresh boot-up and the enabled boot gates.
    /// Boot/start suppression still forbids configuration and Start, but not the reset reaction.
    /// Recovery is serialized with the peer SDO channel. SdoTimeout bounds boot-up after TX
    /// confirmation; nonzero 1F89h bounds the whole recovery, including channel waits.
    /// Concurrent events for that peer coalesce. A failed individual reset/recovery stays latched until a
    /// new boot, relevant configuration edit or role cycle. Initial boot errors retain their
    /// existing policy. This does not implement the independent §4.3 boot-up handler.
    /// Copy methods preserve the option.</remarks>
    public bool EnableNmtErrorHandler { get; init; }

    /// <summary>Enable the CiA 302-2 §4.3 boot-up handler on the active master. Default false.
    /// Includes boot error-control startup, without enabling the runtime error handler or
    /// identity/configuration options. Copy methods preserve the setting.</summary>
    /// <remarks>A valid classical one-byte boot-up from a peer queues SlaveBootupReceived.
    /// Assigned peers repeat their enabled boot gates; their old work and queued Start are
    /// cancelled. Unassigned peers only notify the application. Boot/start suppression still
    /// forbids configuration and Start. Expected reset replies remain owned by their handshake.
    /// Initial boots retain their original deadline; after a completed boot, nonzero 1F89h
    /// bounds each new recovery. A fresh boot-up can release a per-peer failed recovery latch,
    /// but cannot release a network-wide boot halt. A boot-up held behind a master reset
    /// starts its new deadline when verification resumes. No extra NMT reset is sent.</remarks>
    public bool EnableNmtBootupHandler { get; init; }

    /// <summary>Enable the CiA 302-2 §3.4/§3.6 keep-alive branch for boot-enabled slaves
    /// with 1F81h bit 4. Default false. Includes error-control startup. Copies preserve it.</summary>
    /// <remarks>After enabled identity checks, use a still-current heartbeat from local 1016h,
    /// or request the state by guarding with a 100 ms response window. Operational peers skip
    /// configuration and Start and finish as InitiallyOperational (status L) after error control.
    /// Other states require confirmed Reset Communication and fresh boot-up before configuration.
    /// SdoTimeout bounds that boot-up wait. Failures follow the mandatory/optional boot policy.
    /// ActiveSlaveBootRetryInterval is still required to begin without an announcement.
    /// Comparable positive host RX/TX timestamps are required. This is not a real-time guarantee
    /// that reset reaches a guarding slave within its configured life time.</remarks>
    public bool EnableBootKeepAlive { get; init; }

    /// <summary>
    /// Enable active slave boot with this positive delay between a failed attempt and its
    /// retry. Null (default) keeps announcement-based boot. One second is the CiA 302-2 §3.3
    /// recommendation above 125 kbit/s; choose a suitable interval for the network.
    /// </summary>
    /// <remarks>
    /// Assigned, boot-enabled slaves are probed through 1000h even without an announcement
    /// or identity expectation. Required Reset Communication sends must first be confirmed.
    /// Mandatory 1000h local timeouts retry until 1F89h (zero disables the deadline); other
    /// mandatory identity failures halt boot. Optional failures retry in the background until
    /// success or boot cancellation. Configuration download and error-control startup have
    /// separate opt-ins. Copy methods preserve the setting.
    /// </remarks>
    public TimeSpan? ActiveSlaveBootRetryInterval { get; init; }

    /// <summary>
    /// Require an SDO upload of <c>1000h:00</c> before automatic slave Start, even when
    /// <c>1F84h</c> is zero (CiA 302-2 v4.1.0 §3.4, step c). Default false preserves
    /// expectation-only identity checks when active boot is off. A zero expectation skips
    /// comparison, not this upload. ActiveSlaveBootRetryInterval implies the upload too.
    /// </summary>
    /// <remarks>
    /// Applies to assigned, boot-enabled slaves after their announcement, including slaves
    /// already Operational. Requires a four-byte reply and respects the bound peer description.
    /// Failures use the existing identity boot results and error policy. Suppresses broadcast
    /// Start so an unseen slave cannot bypass verification. This does not enable discovery,
    /// configuration download or automatic error-control setup. Copy methods preserve it.
    /// </remarks>
    public bool RequireBootDeviceTypeUpload { get; init; }

    /// <summary>
    /// Manage optional <c>1029h</c>: constant sub-index 0 = 1 and read/write UNSIGNED8
    /// communication-error behavior at sub-index 1 (0 = Pre-Operational, 1 = unchanged,
    /// 2 = Stopped; default 0). Default false preserves existing NMT and data-only behavior.
    /// </summary>
    /// <remarks>React to observed bus-off, heartbeat-consumer and local life-guarding timeouts
    /// while Operational, independently of EMCY options or producer state. Active failures
    /// are rechecked before entering Operational and when the policy changes. Recovery never
    /// resumes Operational automatically. Other error classes are not implemented. Requires
    /// adapter bus-state monitoring. Existing copy methods preserve this capability.</remarks>
    public bool EnableErrorBehavior { get; init; }

    /// <summary>
    /// Manage optional <c>1015h</c> (UNSIGNED16, 100 microsecond units) and enforce the EMCY
    /// minimum interval. Default false preserves the existing data-only treatment of 1015h.
    /// When enabled the object exists with default 0 (no inhibit); dictionary/SDO writes and
    /// EDS/DCF values configure it. Existing copy methods preserve this capability.
    /// </summary>
    /// <remarks>The interval is counted conservatively from send completion. Queued messages
    /// retain their order; producer disable, cancellation, NMT reset and disposal release waits.
    /// Stopped pauses a queued transmission until communication resumes.</remarks>
    public bool EnableEmcyInhibit { get; init; }

    /// <summary>Enable the CiA 302-2 NMT inhibit time (102Ah:00). Application and boot-manager
    /// commands on CAN-ID zero share a FIFO. The initial interval is zero.</summary>
    public bool EnableNmtInhibit { get; init; }

    /// <summary>Enable the CiA 302-2 Table 16 slave startup modes and the timing array
    /// <c>1F91h</c>. At boot, <c>1F80h = 2</c> requests master detection before a possible
    /// broadcast Start. A value of 8 starts only this node. Defaults to false.</summary>
    public bool EnableSelfStartingNodes { get; init; }

    /// <summary>Use the CiA 302-2 §5.5.3 periodic force request (076h) while this node is
    /// the active flying master. The default uses a negotiation trigger (072h) and a claim.</summary>
    /// <remarks>Enable only on a Normal-mode channel verified to suppress reception of its own transmissions.
    /// A force request carries no sender identity. Opening the node in another work mode with this
    /// option throws <see cref="ArgumentException"/>.</remarks>
    public bool EnablePeriodicFlyingMasterForce { get; init; }

    /// <summary>
    /// Emit optional <c>8130h</c> EMCYs for heartbeat-consumer timeouts and this node's life-
    /// guarding timeout. Defaults to <see langword="false"/>; timeout events remain available
    /// regardless. Enabled errors contribute bits 4 and 0 to <c>1001h</c> until reception,
    /// removal/reconfiguration of the watch, a guarding poll or disabling life guarding ends
    /// their cause. The last repaired communication error emits <c>0000h</c>.
    /// </summary>
    /// <remarks>Does not enable controller-state or node-guarding-consumer EMCYs. Existing
    /// <c>With</c> copy methods preserve this setting.</remarks>
    public bool EmitGuardingErrorEmcy { get; init; }

    /// <summary>
    /// Emit optional <c>8120h</c> EMCYs when the CAN controller is observed error passive.
    /// Defaults to <see langword="false"/>. Uses the shared bus-state monitor (50 ms polling
    /// plus error/fault hints). Once observed, the cause remains active through bus-off or an
    /// unknown reading until error-active, error-warning or no-error state is observed.
    /// It contributes bits 4 and 0 to <c>1001h</c>; the last repaired cause emits <c>0000h</c>.
    /// </summary>
    /// <remarks>Does not enable overrun or recovered-from-bus-off EMCYs. An initially passive
    /// controller is reported when the node enters Pre-Operational. Existing <c>With</c> methods preserve this setting.</remarks>
    public bool EmitControllerErrorEmcy { get; init; }

    /// <summary>
    /// Emit optional <c>8140h</c> after an observed bus-off is followed by an observed
    /// error-active, error-warning, error-passive or no-error controller state. Defaults to
    /// <see langword="false"/>. An unknown reading does not prove recovery. Reset starts a
    /// fresh observation history; no pre-reset recovery is replayed.
    /// </summary>
    /// <remarks>
    /// The recovery indication is a transient communication-error event: <c>8140h</c>
    /// carries bits 4/0, followed by <c>0000h</c> only if no other node communication error
    /// remains. Application error bits are preserved. This sequence is this library's
    /// opt-in contract; CiA 301 Table 26 names the code without prescribing its lifetime.
    /// The existing EMCY producer-disable and Stopped-state rules apply.
    /// Does not enable <c>8120h</c> or overrun EMCYs. Existing copy methods preserve it.
    /// </remarks>
    public bool EmitBusOffRecoveryEmcy { get; init; }

    /// <summary>
    /// Emit optional <c>8110h</c> for adapter error-frame notifications whose controller status
    /// contains RxOverflow or TxOverflow. Defaults to <see langword="false"/>. Both directions
    /// form one latched communication-error cause, reported once until
    /// <see cref="CanOpenNodeExtensions.AcknowledgeControllerOverrun(ICanOpenNode)"/> or NMT reset.
    /// A healthy controller sample does not clear lost objects. Existing copy methods preserve it.
    /// </summary>
    /// <remarks>
    /// Requires adapter error notifications; it neither enables error-frame capture in the
    /// adapter nor polls for overruns. A rejected subscription fails opening the opted-in node.
    /// Notifications are accepted after entry to Pre-Operational, including while Stopped;
    /// reset discards queued pre-reset observations. Producer-disable and Stopped
    /// coalescing rules apply. Independent of the controller-passive and bus-off recovery options.
    /// The acknowledged lifetime is a library contract, not a repair signal supplied by CiA 301.
    /// </remarks>
    public bool EmitControllerOverrunEmcy { get; init; }

    /// <summary>Client-side SDO transfer timeout, applied to every request (initiate as well as
    /// each segment ack). In a block download it also restarts at every confirmed segment of a
    /// sub-block, so it measures the server's silence and not the time a sub-block takes to send.
    /// On a bus without echo that confirmation is the driver accepting the frame, not the frame
    /// reaching the wire: a driver queue holding more than this much bus time still outlasts
    /// the timer, and raising it is the remedy.
    /// CiA 301 does not specify a fixed value; one second matches common
    /// production tooling and is aggressive enough for tests on a virtual bus.</summary>
    public TimeSpan SdoTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Server-side SDO session timeout: how long an open segmented server transfer (download or
    /// upload) may idle without the peer sending the next segment / segment-ack before the
    /// session is torn down and an SDO abort (<see cref="Sdo.SdoAbortCode.SdoProtocolTimedOut"/>)
    /// is emitted. Prevents a client that starts a segmented transfer and then goes silent from
    /// pinning the server's single session slot forever (the block-transfer server side already
    /// had this guard; CiA 301 leaves the concrete value to the implementation). Deliberately
    /// longer than <see cref="SdoTimeout"/> so a well-behaved client always times out first.
    /// Defaults to 5 s.
    /// </summary>
    public TimeSpan SdoServerTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When <c>true</c> (default), a local application write to an OD entry that is mapped in an
    /// event-driven TPDO (<see cref="Pdo.TpdoTransmission.EventDriven"/>) automatically emits
    /// that TPDO — change-of-state triggering per FR-CO-006 / CiA 301 §7.3.6, without the
    /// application having to call <c>TriggerTpdoAsync</c> manually. Only application-originated
    /// writes count: bus-originated writes (SDO server download commit, RPDO unpack) run on the
    /// node's actor thread and never re-trigger TPDOs, so no bus echo loops can form. Set to
    /// <c>false</c> to restore the pure manual-trigger behavior.
    /// </summary>
    public bool EnableChangeOfStateTpdo { get; init; } = true;

    /// <summary>Interval used by the built-in TPDO event-timer scheduler for TPDOs configured
    /// with <c>TpdoTransmission.EventTimer</c>. May be overridden per-PDO at configuration time.</summary>
    public TimeSpan DefaultTpdoEventTimerInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How many ordinary events may wait in the dispatch queue that feeds
    /// <see cref="CanOpenNode.HeartbeatReceived"/>, <see cref="CanOpenNode.SyncReceived"/>,
    /// <see cref="CanOpenNode.RpdoReceived"/>, <see cref="CanOpenNode.NmtCommandReceived"/>,
    /// <see cref="CanOpenNode.NodeGuardingReceived"/> and <see cref="CanOpenNode.LifeGuardingEvent"/>.
    /// When a subscriber falls behind, the oldest of those events is discarded so the queue
    /// never holds more than this many of them and the actor loop is never blocked by a slow
    /// handler. Defaults to 64.
    /// <see cref="CanOpenNode.HeartbeatTimeout"/>, <see cref="CanOpenNode.NodeGuardingTimeout"/>
    /// and <see cref="CanOpenNode.EmcyReceived"/> travel on the same queue, in the order they
    /// were raised, but are never discarded to make room: a guarding consumer that misses one
    /// treats a silent peer as alive. They can make the queue longer than this capacity while
    /// a handler is stuck, but not without bound. A timeout for a producer whose timeout is
    /// already waiting is folded into it, and so is an EMCY identical to one already waiting,
    /// provided nothing else about that producer was queued in between.
    /// Each EMCY producer may have at most this many distinct emergencies waiting; the surplus
    /// from it is discarded until its backlog drains, and one
    /// <see cref="CanOpenNode.BackgroundExceptionOccurred"/> report is raised per such burst.
    /// <see cref="CanOpenNode.BackgroundExceptionOccurred"/> is not part of this queue and not
    /// bounded by it: it is delivered on the thread pool, one report at a time.
    /// </summary>
    public int EventQueueCapacity { get; init; } = 64;

    /// <summary>
    /// Upper bound (in bytes) on the total payload of a single segmented SDO transfer, applied
    /// both to server-side segmented downloads (initiator's declared 32-bit length) and to
    /// client-side segmented upload responses (server's declared 32-bit length). Bounds a
    /// hostile / buggy peer's ability to drive us into an unbounded <c>new byte[declaredLen]</c>
    /// allocation: any initiate declaring more than this many bytes is aborted with the CiA 301
    /// "out of memory" SDO abort code (0x05040005) rather than being honored. Fixed-width OD
    /// entries are additionally capped to their declared size at the type-check layer above;
    /// this limit only matters for <see cref="OdDataType.Domain"/> payloads (and for the
    /// client's upload path where the OD type is not yet known). Defaults to 1 MiB, which is
    /// well above any realistic CiA-301 profile payload but small enough to reject an accidental
    /// or malicious 4 GiB initiate outright.
    /// </summary>
    public int MaxSdoTransferBytes { get; init; } = 1 * 1024 * 1024;

    /// <summary>
    /// Auto-select threshold (bytes) at or above which the SDO client uses block transfer
    /// (FR-CO-004 / CiA 301 §7.2.4.3.8–7.2.4.3.11, block download) for an
    /// <see cref="Sdo.SdoTransferMode.Auto"/> download instead of the segmented protocol. Below
    /// the threshold the payload length picks the codec: expedited for 1..4 bytes, segmented
    /// above that. Uploads never auto-switch to block
    /// because the length is unknown until the server replies; callers can bypass the threshold
    /// in either direction by explicitly passing <see cref="Sdo.SdoTransferMode.Block"/>.
    /// Defaults to 128 bytes.
    /// </summary>
    public int SdoBlockThresholdBytes { get; init; } = 128;

    /// <summary>
    /// Preferred block size (segments per sub-block, 1..127) that this node advertises when it
    /// acts as a block-transfer receiver (server for download, client for upload). CiA 301
    /// §7.2.4.3.9 (download) and §7.2.4.3.13 (upload) bound blksize to 0 &lt; blksize &lt; 128, so the
    /// receiver may choose any value in [1,127]; peers with a smaller
    /// window will re-negotiate downward via their own initiate. Defaults to 127.
    /// </summary>
    public byte SdoBlockSize { get; init; } = 127;

    /// <summary>
    /// When <c>true</c> this node advertises CRC-16/XMODEM support on block-transfer initiates
    /// (cc / sc bit) and both computes and validates the CRC on the end-of-block frame. The peer
    /// must also set its CRC bit for the CRC to be exchanged (per CiA 301 §7.2.4.3.11 and
    /// §7.2.4.3.15 the CRC is only valid when both endpoints set cc and sc in the initiate, and is
    /// 0 otherwise). Defaults to <c>true</c>.
    /// </summary>
    public bool SdoBlockCrcSupported { get; init; } = true;

    /// <summary>
    /// Maximum number of sub-block retransmissions per block transfer before the node aborts
    /// (CiA 301 §7.2.4.3.10 for download, §7.2.4.3.14 for upload): on a partial sub-block ACK
    /// (ackseq &lt; segments sent) the sender rewinds to the first unconfirmed segment and resends,
    /// up to this many times per transfer
    /// — a bound against peers that never confirm progress. Applies to the download client and
    /// the upload server alike. <c>0</c> restores the previous MVP behavior (abort on the first
    /// partial ACK). Defaults to 3.
    /// </summary>
    public int SdoBlockMaxRetransmissions { get; init; } = 3;

    /// <summary>
    /// When <c>true</c> this node answers a Node-Guarding RTR (COB-ID <c>0x700 + own node-id</c>)
    /// with a one-byte data frame carrying the current NMT state (bits 0..6) and an alternating
    /// toggle bit (bit 7), per CiA 301 §7.2.8.3.2.1. Ignored when the heartbeat producer is active
    /// (CiA 301 §7.2.8.3.2.2 makes heartbeat and node-guarding mutually exclusive on the same node).
    /// Defaults to <c>true</c> so slaves are answered out of the box.
    /// <para>
    /// <c>false</c> also keeps producer-side life guarding off: guarding starts with the first RTR
    /// the node answers, so with no RTR answered <see cref="ICanOpenNode.LifeGuardingEvent"/> is
    /// never raised, whatever <c>100Ch</c> and <c>100Dh</c> hold.
    /// </para>
    /// </summary>
    public bool RespondToNodeGuardingRtr { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, the PDO communication and mapping records of the node's built-in object
    /// dictionary (<c>1400h</c>/<c>1600h</c>/<c>1800h</c>/<c>1A00h</c> + n − 1 for every PDO up to
    /// <see cref="PdoCount"/>; <c>1400h</c>–<c>1403h</c> … <c>1A00h</c>–<c>1A03h</c> for the default
    /// four) are writable over SDO, so a master or configuration tool can
    /// configure this node's PDOs over the bus; every accepted write takes effect in the PDO
    /// engine. When <c>false</c> (default) those records are read-only on the bus: the
    /// application configures its PDOs through <c>ConfigureTpdo</c> / <c>ConfigureRpdo</c>, and
    /// the records describe that configuration truthfully to a master without offering to change
    /// it (CiA 301 permits <c>ro</c> PDO parameter records, objects overview footnote). The
    /// SYNC, EMCY, heartbeat and guarding objects are writable in either case, as CiA 301
    /// prescribes for them, and so are the safety objects, as EN 50325-5:2010 does.
    /// </summary>
    public bool WritableCommunicationParameters { get; init; }

    /// <summary>Number of PDO records per direction (1..512), default 4. An EDS/DCF
    /// raises this to its highest declared PDO. PDOs above 4 require an explicit COB-ID.</summary>
    public int PdoCount { get; init; } = 4;

    /// <summary>
    /// Device or tool. Read when <c>1F80h</c> is created: <see cref="CanOpenNodeProfile.Device"/>
    /// leaves the self-start and slave-start suppress bits clear, <see cref="CanOpenNodeProfile.Tool"/>
    /// sets both. The profile does not change for the life of the node. Defaults to device.
    /// </summary>
    public CanOpenNodeProfile Profile { get; init; } = CanOpenNodeProfile.Device;

    /// <summary>
    /// How many SRDOs (CiA DSP 304 V1.0) this node implements, 0..64. With 0 — the default — the
    /// node creates none of the safety objects 1300h–13FFh and is a plain CiA 301 node
    /// (§9.4: "The implementation of CANopen Safety shall be allowed only in safety devices").
    /// A device description that declares SRDO records raises the count to the highest record
    /// it declares. The safety API is reached through <c>node.Safety()</c>.
    /// </summary>
    public int SrdoCount { get; init; }

    /// <summary>A write by the application to an object mapped in a transmit SRDO transmits the
    /// SRDO at once (CiA DSP 304 V1.0 §8.1, "event-driven … to ensure fast reaction"), like
    /// <see cref="EnableChangeOfStateTpdo"/>. The refresh cycle restarts from that transmission.</summary>
    public bool EnableChangeOfStateSrdo { get; init; } = true;

    /// <summary>
    /// How often a node with SRDOs recalculates the checksums of its existing SRDOs and compares
    /// them with <c>13FFh</c> while <c>13FEh</c> says <c>A5h</c> — CiA 319 v2.0.0 §5.3: the SRD
    /// "should validate the consistency of its safety-related configuration by periodically
    /// recalculating the CRC". A mismatch sets <c>13FEh</c> to <c>00h</c>; in Operational every
    /// SRDO is then <c>ConfigurationInvalid</c>, as it would be at the transition. <see langword="null"/>,
    /// the default, runs no periodic check: CiA 319 names no interval, and the checks at the write
    /// of <c>A5h</c>, after a reset and at the transition to Operational run regardless. Kept by
    /// <see cref="With(TimeSpan?, TimeSpan?, TimeSpan?, int?, int?, int?, byte?, bool?, int?, bool?, bool?, bool?, CanOpenNodeProfile?, int?, bool?, int?)"/>;
    /// <see cref="WithSrdoConfigurationCheckInterval"/> replaces it.
    /// </summary>
    public TimeSpan? SrdoConfigurationCheckInterval { get; init; }

    /// <summary>
    /// The entries of the pre-defined error field <c>1003h</c> (CiA 301 §7.5.2.4), 0..254. 0, the
    /// default, leaves the optional object out, and an application may declare it itself. A device
    /// description that declares the object raises this to its highest entry. The node enters every
    /// EMCY it transmits except <c>0000h</c>, the newest at sub-index <c>01h</c>, the first two
    /// manufacturer-specific bytes as the additional information; a full history drops the oldest.
    /// Writing 0 to sub-index <c>00h</c> empties it. An NMT reset leaves it, <c>1010h</c> does not
    /// store it, so power-off ends it. Kept by <c>With(...)</c>;
    /// <see cref="WithErrorHistoryCapacity"/> replaces it.
    /// </summary>
    public int ErrorHistoryCapacity { get; init; }

    /// <summary>
    /// Layer setting services (CiA 305). <see langword="null"/> (the default) leaves them off,
    /// unless the device description the node is opened with sets <c>LSS_Supported</c>. An
    /// instance turns them on, and <see cref="LssSlaveOptions.Enabled"/> <see langword="false"/>
    /// turns them off even when the file says they are supported. A node-id of <c>0xFF</c> is
    /// legal only while they are on.
    /// </summary>
    public LssSlaveOptions? Lss { get; init; }

    /// <summary>The device-profile applications attached to the node when it opens, in the order
    /// their <c>Attach</c> runs. Not part of the public surface: a profile reaches the node through
    /// <see cref="WithApplication"/> or <see cref="WithApplicationFactory"/>.</summary>
    internal IReadOnlyList<Func<ICanOpenApplication>> ApplicationFactories { get; private init; } = Array.Empty<Func<ICanOpenApplication>>();

    /// <summary>Returns a copy of this options record with the provided overrides. The 1.3.0
    /// signature, kept so that callers compiled against it still bind; source callers resolve
    /// to the overload with every parameter optional.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public CanOpenNodeOptions With(
        TimeSpan? sdoTimeout,
        TimeSpan? sdoServerTimeout,
        TimeSpan? defaultTpdoEventTimerInterval,
        int? eventQueueCapacity,
        int? maxSdoTransferBytes,
        int? sdoBlockThresholdBytes,
        byte? sdoBlockSize,
        bool? sdoBlockCrcSupported,
        int? sdoBlockMaxRetransmissions,
        bool? respondToNodeGuardingRtr,
        bool? enableChangeOfStateTpdo,
        bool? writableCommunicationParameters,
        CanOpenNodeProfile? profile)
        => With(sdoTimeout, sdoServerTimeout, defaultTpdoEventTimerInterval, eventQueueCapacity, maxSdoTransferBytes,
            sdoBlockThresholdBytes, sdoBlockSize, sdoBlockCrcSupported, sdoBlockMaxRetransmissions, respondToNodeGuardingRtr,
            enableChangeOfStateTpdo, writableCommunicationParameters, profile, srdoCount: null, enableChangeOfStateSrdo: null);

    /// <summary>The previous full signature, retained for callers compiled against it.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public CanOpenNodeOptions With(
        TimeSpan? sdoTimeout,
        TimeSpan? sdoServerTimeout,
        TimeSpan? defaultTpdoEventTimerInterval,
        int? eventQueueCapacity,
        int? maxSdoTransferBytes,
        int? sdoBlockThresholdBytes,
        byte? sdoBlockSize,
        bool? sdoBlockCrcSupported,
        int? sdoBlockMaxRetransmissions,
        bool? respondToNodeGuardingRtr,
        bool? enableChangeOfStateTpdo,
        bool? writableCommunicationParameters,
        CanOpenNodeProfile? profile,
        int? srdoCount,
        bool? enableChangeOfStateSrdo)
        => With(sdoTimeout, sdoServerTimeout, defaultTpdoEventTimerInterval, eventQueueCapacity, maxSdoTransferBytes,
            sdoBlockThresholdBytes, sdoBlockSize, sdoBlockCrcSupported, sdoBlockMaxRetransmissions, respondToNodeGuardingRtr,
            enableChangeOfStateTpdo, writableCommunicationParameters, profile, srdoCount, enableChangeOfStateSrdo, pdoCount: null);

    /// <summary>Returns a copy of this options record with the provided overrides, validated
    /// like the options a node is opened with. The optional PDO count override is 1..512. <see cref="Lss"/> is kept; <see cref="WithLss"/> replaces it.
    /// <see cref="SrdoConfigurationCheckInterval"/> is kept likewise; <see cref="WithSrdoConfigurationCheckInterval"/> replaces it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A resulting value is out of its range.</exception>
    public CanOpenNodeOptions With(
        TimeSpan? sdoTimeout = null,
        TimeSpan? sdoServerTimeout = null,
        TimeSpan? defaultTpdoEventTimerInterval = null,
        int? eventQueueCapacity = null,
        int? maxSdoTransferBytes = null,
        int? sdoBlockThresholdBytes = null,
        byte? sdoBlockSize = null,
        bool? sdoBlockCrcSupported = null,
        int? sdoBlockMaxRetransmissions = null,
        bool? respondToNodeGuardingRtr = null,
        bool? enableChangeOfStateTpdo = null,
        bool? writableCommunicationParameters = null,
        CanOpenNodeProfile? profile = null,
        int? srdoCount = null,
        bool? enableChangeOfStateSrdo = null,
        int? pdoCount = null)
        => Copy(sdoTimeout, sdoServerTimeout, defaultTpdoEventTimerInterval, eventQueueCapacity, maxSdoTransferBytes,
            sdoBlockThresholdBytes, sdoBlockSize, sdoBlockCrcSupported, sdoBlockMaxRetransmissions, respondToNodeGuardingRtr,
            enableChangeOfStateTpdo, writableCommunicationParameters, profile, srdoCount, enableChangeOfStateSrdo, Lss, pdoCount,
            SrdoConfigurationCheckInterval);

    /// <summary>
    /// Returns a copy with <see cref="Lss"/> replaced. Pass <see langword="null"/> to turn layer
    /// setting services back off unless a device description enables them.
    /// </summary>
    public CanOpenNodeOptions WithLss(LssSlaveOptions? lss)
        => Copy(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, lss, pdoCount: null,
            SrdoConfigurationCheckInterval);

    /// <summary>
    /// Returns a copy with <see cref="SrdoConfigurationCheckInterval"/> replaced — a template's
    /// way to turn the periodic check on, off (<see langword="null"/>) or to another interval,
    /// validated like the options a node is opened with (Codex on #329).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval"/> is not positive.</exception>
    public CanOpenNodeOptions WithSrdoConfigurationCheckInterval(TimeSpan? interval)
        => Copy(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, Lss, pdoCount: null,
            interval);

    /// <summary>Returns a copy that attaches the given instance on each open. Use
    /// <see cref="WithApplicationFactory"/> for an independent profile instance per node.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    public CanOpenNodeOptions WithApplication(ICanOpenApplication application)
    {
        if (application is null) throw new ArgumentNullException(nameof(application));
        return WithApplicationFactory(() => application);
    }

    /// <summary>Registers a factory evaluated once for each open, after copying options and before
    /// reading profile requirements. Acquire per-node resources in Attach, after the factories
    /// have succeeded. Return a fresh stateful profile for each node. An explicitly
    /// registered instance is passed through on each open and retains its own reuse rules.</summary>
    public CanOpenNodeOptions WithApplicationFactory(Func<ICanOpenApplication> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        var applications = new List<Func<ICanOpenApplication>>(ApplicationFactories) { factory };
        return Copy(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, Lss, pdoCount: null,
            SrdoConfigurationCheckInterval, applications: applications);
    }

    internal ICanOpenApplication[] CreateApplications()
    {
        if (ApplicationFactories.Count == 0) return Array.Empty<ICanOpenApplication>();
        var applications = new ICanOpenApplication[ApplicationFactories.Count];
        for (int i = 0; i < applications.Length; i++)
            applications[i] = ApplicationFactories[i]() ?? throw new ArgumentException($"Application factory at index {i} returned null.", "options");
        return applications;
    }

    /// <summary>Returns a copy with <see cref="EnableErrorBehavior"/> replaced and everything else
    /// kept: how a device profile that monitors communication failures
    /// (<see cref="CanOpenApplicationRequirements.CommunicationFailureMonitoring"/>) turns it on in
    /// options it is handed.</summary>
    public CanOpenNodeOptions WithErrorBehavior(bool enabled)
        => Copy(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, Lss, pdoCount: null,
            SrdoConfigurationCheckInterval, enableErrorBehavior: enabled);

    /// <summary>Returns a copy of this options record with <see cref="ErrorHistoryCapacity"/> replaced.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is outside 0..254.</exception>
    public CanOpenNodeOptions WithErrorHistoryCapacity(int capacity)
        => Copy(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, Lss, pdoCount: null,
            SrdoConfigurationCheckInterval, capacity);

    private CanOpenNodeOptions Copy(
        TimeSpan? sdoTimeout,
        TimeSpan? sdoServerTimeout,
        TimeSpan? defaultTpdoEventTimerInterval,
        int? eventQueueCapacity,
        int? maxSdoTransferBytes,
        int? sdoBlockThresholdBytes,
        byte? sdoBlockSize,
        bool? sdoBlockCrcSupported,
        int? sdoBlockMaxRetransmissions,
        bool? respondToNodeGuardingRtr,
        bool? enableChangeOfStateTpdo,
        bool? writableCommunicationParameters,
        CanOpenNodeProfile? profile,
        int? srdoCount,
        bool? enableChangeOfStateSrdo,
        LssSlaveOptions? lss,
        int? pdoCount,
        TimeSpan? srdoConfigurationCheckInterval,
        int? errorHistoryCapacity = null,
        IReadOnlyList<Func<ICanOpenApplication>>? applications = null,
        bool? enableErrorBehavior = null)
    {
        var options = new CanOpenNodeOptions
        {
            ActiveSlaveBootRetryInterval = ActiveSlaveBootRetryInterval,
            RequireBootConfigurationMatch = RequireBootConfigurationMatch,
            EnableBootConfigurationDownload = EnableBootConfigurationDownload,
            EnableBootErrorControl = EnableBootErrorControl,
            EnableNmtErrorHandler = EnableNmtErrorHandler,
            EnableNmtBootupHandler = EnableNmtBootupHandler,
            EnableBootKeepAlive = EnableBootKeepAlive,
            RequireBootDeviceTypeUpload = RequireBootDeviceTypeUpload,
            EmitGuardingErrorEmcy = EmitGuardingErrorEmcy,
            EmitControllerErrorEmcy = EmitControllerErrorEmcy,
            EmitBusOffRecoveryEmcy = EmitBusOffRecoveryEmcy,
            EmitControllerOverrunEmcy = EmitControllerOverrunEmcy,
            EnableEmcyInhibit = EnableEmcyInhibit,
            EnableNmtInhibit = EnableNmtInhibit,
            EnablePeriodicFlyingMasterForce = EnablePeriodicFlyingMasterForce,
            EnableSelfStartingNodes = EnableSelfStartingNodes,
            EnableErrorBehavior = enableErrorBehavior ?? EnableErrorBehavior,
            PdoCount = pdoCount ?? PdoCount,
            SdoTimeout = sdoTimeout ?? SdoTimeout,
            SdoServerTimeout = sdoServerTimeout ?? SdoServerTimeout,
            DefaultTpdoEventTimerInterval = defaultTpdoEventTimerInterval ?? DefaultTpdoEventTimerInterval,
            EventQueueCapacity = eventQueueCapacity ?? EventQueueCapacity,
            MaxSdoTransferBytes = maxSdoTransferBytes ?? MaxSdoTransferBytes,
            SdoBlockThresholdBytes = sdoBlockThresholdBytes ?? SdoBlockThresholdBytes,
            SdoBlockSize = sdoBlockSize ?? SdoBlockSize,
            SdoBlockCrcSupported = sdoBlockCrcSupported ?? SdoBlockCrcSupported,
            SdoBlockMaxRetransmissions = sdoBlockMaxRetransmissions ?? SdoBlockMaxRetransmissions,
            RespondToNodeGuardingRtr = respondToNodeGuardingRtr ?? RespondToNodeGuardingRtr,
            EnableChangeOfStateTpdo = enableChangeOfStateTpdo ?? EnableChangeOfStateTpdo,
            WritableCommunicationParameters = writableCommunicationParameters ?? WritableCommunicationParameters,
            Profile = profile ?? Profile,
            SrdoCount = srdoCount ?? SrdoCount,
            EnableChangeOfStateSrdo = enableChangeOfStateSrdo ?? EnableChangeOfStateSrdo,
            Lss = lss,
            SrdoConfigurationCheckInterval = srdoConfigurationCheckInterval,
            ErrorHistoryCapacity = errorHistoryCapacity ?? ErrorHistoryCapacity,
            ApplicationFactories = applications ?? ApplicationFactories,
        };
        options.Validate();
        return options;
    }

    internal void Validate()
    {
        if (ActiveSlaveBootRetryInterval is { } retry && retry <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ActiveSlaveBootRetryInterval), retry,
                "Active slave boot retry interval must be positive, or null for announcement-based boot.");
        if (PdoCount is < 1 or > 512)
            throw new ArgumentOutOfRangeException(nameof(PdoCount), PdoCount, "PDO count must be 1..512.");
        if (SdoTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SdoTimeout), SdoTimeout,
                "SDO timeout must be positive.");
        if (SdoServerTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SdoServerTimeout), SdoServerTimeout,
                "SDO server session timeout must be positive.");
        if (DefaultTpdoEventTimerInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(DefaultTpdoEventTimerInterval),
                DefaultTpdoEventTimerInterval,
                "Default TPDO event-timer interval must be positive.");
        if (EventQueueCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(EventQueueCapacity), EventQueueCapacity,
                "EventQueueCapacity must be >= 1.");
        if (MaxSdoTransferBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxSdoTransferBytes), MaxSdoTransferBytes,
                "MaxSdoTransferBytes must be >= 1.");
        if (SdoBlockThresholdBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(SdoBlockThresholdBytes), SdoBlockThresholdBytes,
                "SdoBlockThresholdBytes must be >= 1.");
        if (SdoBlockSize is < 1 or > 127)
            throw new ArgumentOutOfRangeException(nameof(SdoBlockSize), SdoBlockSize,
                "SdoBlockSize must be in [1, 127] per CiA 301 §7.2.4.3.9 and §7.2.4.3.13 (0 < blksize < 128).");
        if (SdoBlockMaxRetransmissions < 0)
            throw new ArgumentOutOfRangeException(nameof(SdoBlockMaxRetransmissions), SdoBlockMaxRetransmissions,
                "SdoBlockMaxRetransmissions must be >= 0.");
        if (SrdoCount is < 0 or > 64)
            throw new ArgumentOutOfRangeException(nameof(SrdoCount), SrdoCount,
                "SrdoCount must be 0..64: CiA DSP 304 limits a network to 64 SRDOs (§3).");
        if (ErrorHistoryCapacity is < 0 or > 254)
            throw new ArgumentOutOfRangeException(nameof(ErrorHistoryCapacity), ErrorHistoryCapacity,
                "ErrorHistoryCapacity must be 0..254: the entries of 1003h end at sub-index FEh (CiA 301 §7.5.2.4).");
        if (SrdoConfigurationCheckInterval is { } check && check <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SrdoConfigurationCheckInterval), check,
                "SrdoConfigurationCheckInterval must be positive, or null for no periodic check.");
    }
}
