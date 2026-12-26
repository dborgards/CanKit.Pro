using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Core.Exceptions;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Reliability;

namespace CanKit.Pro.CANopen;

/// <summary>
/// Boot-up of the network list once this node is the active NMT master (CiA 302-2 version 4.1.0).
/// The reading of <c>1F80h</c>, <c>1F81h</c>, <c>1F82h</c> and <c>1F89h</c> follows the open
/// implementation that cites that edition. Nonzero 1F84h–1F88h expectations gate the start;
/// RequireBootDeviceTypeUpload additionally requires 1000h even with zero expectations.
/// Configuration and error-control stages are separately opted in.
/// </summary>
internal sealed partial class CanOpenNode
{
    // 1F82h is written with the NMT state byte, not with the command specifier.
    private const byte DeviceMissing = 0x01; // 1F82h upload only (CiA 302-2 Table 28).
    private const byte RequestStopped = 0x04;
    private const byte RequestOperational = 0x05;
    private const byte RequestResetNode = 0x06;
    private const byte RequestResetCommunication = 0x07;
    private const byte RequestPreOperational = 0x7F;
    private const byte RequestAllNodes = 0x80;

    private readonly bool[] _slaveSeen = new bool[CanOpenCobId.MaxNodeId + 1];
    private readonly bool[] _slaveStarted = new bool[CanOpenCobId.MaxNodeId + 1];
    // 1F80h bit 1: the moment the simultaneous start happens has passed — every mandatory slave
    // seen and no verification running. Without a safety slave that is one Start to node 0;
    // with one, every seen slave is started on its own then (see TryFinishBoot).
    private bool _bootStartMoment;
    private bool _bootHalted;
    private bool _bootSelfStarted;
    private IDeadline? _bootDeadline;

    // CiA DSP 304 §8.3.1 step D. A slave whose bound DCF declares SRDOs is verified before it is
    // started; the verification is SDO traffic and runs off the actor, its result is posted back.
    private readonly bool[] _slaveVerifying = new bool[CanOpenCobId.MaxNodeId + 1];
    private readonly bool[] _slaveVerified = new bool[CanOpenCobId.MaxNodeId + 1];
    private CancellationTokenSource? _slaveVerificationCts;

    // Counts the boots: CancelBootUp moves it on. A verification carries the value it began
    // under, so a result that was already posted when its boot was cancelled is not taken for
    // the verification a newer boot started for the same slave.
    private int _bootGeneration;

    // NMT the master sends, in the order it was asked for. Each frame waits for the previous
    // send to finish, so a simultaneous Start cannot pass the Reset Communication that was
    // queued ahead of it. Only the tail is kept, so the chain does not retain every frame.
    private Task _nmtOrder = Task.CompletedTask;

    /// <summary>
    /// Test seam: the last queued NMT frame's outcome. Until it completes, an NMT frame is still
    /// on its way through the thread pool to the bus, or its outcome back to the queue.
    /// </summary>
    internal Task NmtQueueForTests => Volatile.Read(ref _nmtOrder);

    /// <summary>
    /// Takes the network list. Runs only while this node is the active master, and again when
    /// <c>1F80h</c>, <c>1F81h</c> or <c>1F89h</c> change in that role. A slave that is not
    /// keep-alive is reset individually. The pass also includes unlisted node IDs (§3.1 d),
    /// excludes this master and preserves keep-alive entries. It is separate from the
    /// broadcast reset required by the cold election or recovery after master loss.
    /// </summary>
    private void BeginBootUp()
    {
        CancelBootUp();
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            // A missing indication belongs to the previous boot, even if the assignment was removed.
            if (_od.ReadUnsigned(Co.RequestNmt, id) == DeviceMissing)
                _od.WriteRawUnchecked(Co.RequestNmt, id, new byte[] { 0 });
            if (IsAssignedSlave(id))
                _slaveBootResults[id] = new SlaveBootResult(id, SlaveBootStatus.WaitingForAnnouncement);
            _slaveBootResetConfirmed[id] = KeepsAlive(id);
        }

        if ((ReadStartup() & NmtSuppressSlaveStartBit) == 0)
        {
            for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
            {
                if (id == _nodeId || KeepsAlive(id)) continue;
                if (CanActivelyBootSlave(id)) BeginActiveSlaveReset(id);
                else _ = EnqueueNmt(NmtCommand.ResetCommunication, id, BootToken);
            }
        }

        // 1F89h is UNSIGNED32. A signed cast would skip the deadline for every value from
        // 0x80000000 upward, and a mandatory slave would then stay unseen.
        ArmBootDeadline();
        ResumeActiveSlaveBoots();
        TryFinishBoot();
    }

    private void ArmBootDeadline()
    {
        _bootDeadline?.Dispose();
        _bootDeadline = null;
        uint bootMs = _od.ReadUnsigned(Co.BootTime, 0x00);
        if (bootMs == 0 || !HasMandatorySlave()) return;
        // Cancelling disposes the deadline, and the actor does not run a disposed timer, so this
        // callback is only the one just armed.
        _bootDeadline = _deadlines.Arm(TimeSpan.FromMilliseconds(bootMs), OnBootTimeout);
    }

    // A queued Start is valid only for the boot that approved it, even when per-peer
    // recovery and NMT inhibit are both disabled. A broadcast belongs to the whole boot.
    private CancellationToken BootToken => (_slaveVerificationCts ??= new CancellationTokenSource()).Token;

    private void CancelBootUp()
    {
        CancelTimedMasterCommands();
        CancelNmtErrorRecovery();
        ClearKeepAliveChecks();
        StopBootErrorControl();
        Array.Clear(_slaveErrorControlVerified, 0, _slaveErrorControlVerified.Length);
        Array.Clear(_slaveErrorControlFailed, 0, _slaveErrorControlFailed.Length);
        CancelActiveSlaveRetries();
        Array.Clear(_slaveBootResetConfirmed, 0, _slaveBootResetConfirmed.Length);
        _bootDeadline?.Dispose();
        _bootDeadline = null;
        Array.Clear(_slaveSeen, 0, _slaveSeen.Length);
        Array.Clear(_slaveStarted, 0, _slaveStarted.Length);
        Array.Clear(_slaveIdentityVerified, 0, _slaveIdentityVerified.Length);
        Array.Clear(_slaveIdentityVerifying, 0, _slaveIdentityVerifying.Length);
        Array.Clear(_slaveIdentityFailed, 0, _slaveIdentityFailed.Length);
        Array.Clear(_slaveConfigurationVerified, 0, _slaveConfigurationVerified.Length);
        Array.Clear(_slaveConfigurationNeedsStart, 0, _slaveConfigurationNeedsStart.Length);
        Array.Clear(_slaveConfigurationVerifying, 0, _slaveConfigurationVerifying.Length);
        Array.Clear(_slaveConfigurationFailed, 0, _slaveConfigurationFailed.Length);
        Array.Clear(_slaveBootResults, 0, _slaveBootResults.Length);
        _bootStartMoment = false;
        _bootHalted = false;
        _bootSelfStarted = false;
        Array.Clear(_slaveVerifying, 0, _slaveVerifying.Length);
        Array.Clear(_slaveVerified, 0, _slaveVerified.Length);
        _slaveVerificationCts?.Cancel();
        _slaveVerificationCts?.Dispose();
        _slaveVerificationCts = null;
        _bootGeneration++;
    }

    private void NoteSlaveNmtState(byte nodeId, byte state)
    {
        if (_flyingMasterRole != FlyingMasterRole.Active || _disposed != 0) return;
        if (nodeId == _nodeId || !IsAssignedSlave(nodeId)) return;

        // The announcement is kept while a forced Reset Communication is still unconfirmed.
        // Dropping it would leave a mandatory slave unseen, and 1F89h would then reset a node
        // that already checked in. A start, or finishing boot, still waits: that command must
        // not go out behind the reset.
        _od.WriteRawUnchecked(Co.RequestNmt, nodeId, new[] { state });
        _slaveSeen[nodeId] = true;
        if (_slaveBootResults[nodeId]?.Status == SlaveBootStatus.WaitingForAnnouncement)
            _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.Announced);
        if (_coldResetPending) return;

        ConsiderStart(nodeId, state);
        TryFinishBoot();
    }

    /// <summary>
    /// Starts slaves that announced while a forced reset was still unconfirmed. The failed send
    /// does not reset them; the boot record from the hold is what they are started from.
    /// </summary>
    private void ResumeHeldBoot()
    {
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            if (!_slaveSeen[id]) continue;
            if (_slaveNmtErrorRecovering[id] && !_slaveNmtErrorFailed[id] && _slaveNmtErrorDeadlines[id] is null)
                ArmPeerRecoveryDeadline(id);
            byte state = (byte)_od.ReadUnsigned(Co.RequestNmt, id);
            ConsiderStart(id, state);
        }
        ResumeActiveSlaveBoots();
        TryFinishBoot();
    }

    private void ConsiderStart(byte nodeId, byte state)
    {
        if (_bootHalted || _slaveStarted[nodeId] || _slaveNmtErrorResetting[nodeId] || _slaveNmtErrorFailed[nodeId]) return;
        uint startup = ReadStartup();
        if ((startup & NmtSuppressSlaveStartBit) != 0) return;
        if ((Assignment(nodeId) & (SlaveAssignedBit | SlaveBootBit)) != (SlaveAssignedBit | SlaveBootBit)) return;
        if (ActiveSlaveBootEnabled && (!_slaveBootResetConfirmed[nodeId] || _slaveBootRetries[nodeId] is not null)) return;

        if (_slaveIdentityFailed[nodeId]) return;
        if (!_slaveIdentityVerified[nodeId] && RequiresSlaveIdentityVerification(nodeId))
        {
            if (!_slaveIdentityVerifying[nodeId]) BeginSlaveIdentityVerification(nodeId);
            return;
        }

        if (RequiresKeepAliveCheck(nodeId) && !_slaveKeepAliveChecked[nodeId])
        {
            if (!_slaveKeepAliveChecking[nodeId] && !_slaveKeepAliveFailed[nodeId]) BeginKeepAliveCheck(nodeId);
            return;
        }

        if (_slaveConfigurationFailed[nodeId]) return;
        if (BootConfigurationEnabled && !_slaveInitiallyOperational[nodeId] && !_slaveConfigurationVerified[nodeId])
        {
            if (!_slaveConfigurationVerifying[nodeId]) BeginSlaveConfigurationVerification(nodeId);
            return;
        }

        if (_slaveErrorControlFailed[nodeId]) return;
        if (BootErrorControlEnabled && !_slaveErrorControlVerified[nodeId]
            && !BeginSlaveErrorControl(nodeId)) return;

        if (_slaveInitiallyOperational[nodeId])
        {
            _slaveStarted[nodeId] = true;
            _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.InitiallyOperational);
            FinishNmtErrorRecovery(nodeId);
            return;
        }

        // Once this boot requested Pre-operational for an update, a delayed Operational
        // announcement must not skip safety verification or the explicit final Start.
        if (_slaveConfigurationNeedsStart[nodeId]) state = RequestPreOperational;

        // Already operational: nothing to send. Boot-up, pre-operational and stopped are the
        // states from which the master starts the slave.
        if (state == RequestOperational)
        {
            _slaveStarted[nodeId] = true;
            _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.AlreadyOperational);
            FinishNmtErrorRecovery(nodeId);
            return;
        }
        if (state is not (0x00 or RequestStopped or RequestPreOperational)) return;

        // Step D before step E: a safety slave is started only once its configuration verified.
        // A safety slave that is already Operational when first seen — because it was running
        // before this master took over, or is keep-alive — is not started by this master
        // (returned above) and is therefore not verified; step D is "before NMT Start". This
        // master never starts one unseen: with a safety slave assigned it sends no Start to node 0.
        if (!_slaveVerified[nodeId])
        {
            if (_slaveVerifying[nodeId]) return;
            if (SafetyExpectationOf(nodeId) is not null)
            {
                BeginSlaveVerification(nodeId);
                return;
            }
        }

        // Bit 1 waits for the start moment, and only when this node may enter Operational too.
        // Self-start is applied locally; the active master does not take the broadcast as its own.
        bool simultaneous = (startup & NmtStartAllNodesBit) != 0 && (startup & NmtSuppressSelfStartBit) == 0;
        if (simultaneous && !_bootStartMoment) return;

        _slaveStarted[nodeId] = true;
        _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.StartRequested);
        FinishNmtErrorRecovery(nodeId);
        _ = EnqueueNmt(NmtCommand.Start, nodeId, SlaveBootToken(nodeId));
    }

    private void TryFinishBoot()
    {
        if (_bootHalted || _disposed != 0) return;
        if (HasUnseenMandatorySlave()) return;
        if (HasUnverifiedMandatoryIdentity() || HasPendingMandatoryKeepAlive()) return;
        if (HasUnverifiedMandatoryConfiguration()) return;
        if (HasUnverifiedMandatoryErrorControl()) return;

        uint startup = ReadStartup();
        bool mayStartSlaves = (startup & NmtSuppressSlaveStartBit) == 0;
        bool simultaneous = mayStartSlaves
            && (startup & NmtStartAllNodesBit) != 0
            && (startup & NmtSuppressSelfStartBit) == 0;
        if (simultaneous && !_bootStartMoment && HasBootableSlave() && !AnySlaveVerifying())
        {
            _bootStartMoment = true;
            if (HasAssignedSafetySlave() || HasAssignedIdentityVerification() || BootConfigurationEnabled || BootErrorControlEnabled)
            {
                // CiA DSP 304 §8.3.1 step D is "before NMT Start" for every safety slave, and a
                // Start to node 0 reaches one that has not announced yet — keep-alive, running
                // before this master took over, or with its boot-up still in flight — unverified.
                // Every seen slave is started on its own instead, a safety slave only once
                // verified; one announcing later is started on its own as it announces.
                for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
                {
                    if (HasSlaveBootContact(id)) ConsiderStart(id, SlaveStateForBoot(id));
                }
            }
            else
            {
                for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
                {
                    if (IsAssignedSlave(id) && _slaveSeen[id] && (Assignment(id) & SlaveBootBit) != 0 && !_slaveStarted[id])
                    {
                        _slaveStarted[id] = true;
                        _slaveBootResults[id] = new SlaveBootResult(id, SlaveBootStatus.StartRequested);
                    }
                }
                _ = EnqueueNmt(NmtCommand.Start, 0, BootToken);
            }
        }

        if ((startup & NmtSuppressSelfStartBit) == 0 && !_bootSelfStarted && !AnySlaveVerifying())
        {
            _bootSelfStarted = true;
            if (_state != NmtState.Operational)
                ApplyNmtTransition(NmtState.Operational);
        }
    }

    private void OnBootTimeout()
    {
        // A halt already applied its reaction (a failed safety verification, say). The network is
        // not started past it, so a second stop-all or reset-all would only repeat it.
        if (_bootHalted) return;
        if (_coldResetPending)
        {
            // This tick landed in the wait. Arm the same timeout again instead of commanding
            // slaves while the broadcast reset is still held.
            ArmBootDeadline();
            return;
        }
        var unseenMandatory = new List<byte>();
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            // Runtime episodes own a fresh per-peer deadline, including a latched failure.
            // The original initial-boot timer must still govern other unfinished peers.
            if (!_slaveNmtErrorRecovering[id] && IsMandatory(id)
                && (!HasSlaveBootContact(id) || IsMandatoryIdentityPending(id) || IsMandatoryConfigurationPending(id) || IsMandatoryErrorControlPending(id) || IsMandatoryKeepAlivePending(id)))
            {
                // In announcement-based boot the deadline establishes that this slave is missing.
                // An active probe can still be waiting for its local SDO channel at this point.
                if (!CanActivelyBootSlave(id) && !_slaveSeen[id])
                    _od.WriteRawUnchecked(Co.RequestNmt, id, new[] { DeviceMissing });
                unseenMandatory.Add(id);
                _slaveBootResults[id] = new SlaveBootResult(id, SlaveBootStatus.BootTimeout);
            }
        }
        if (unseenMandatory.Count == 0)
        {
            TryFinishBoot();
            return;
        }
        ApplyBootErrorReaction(unseenMandatory, FlyingMasterSignal.SlaveBootTimeout);
    }

    /// <summary>The 1F80h bit 6 / bit 4 reaction, else Reset Node to the failing slave; then the
    /// signal. Used by the boot timeout (SlaveBootTimeout for each unseen mandatory slave) and by
    /// a failed safety verification (SlaveSafetyConfigurationInvalid).</summary>
    private void ApplyBootErrorReaction(IEnumerable<byte> failedSlaves, FlyingMasterSignal signal)
    {
        HaltBootWork();
        uint startup = ReadStartup();
        bool stopAll = (startup & NmtStopAllOnErrorBit) != 0;
        bool resetAll = !stopAll && (startup & NmtResetAllOnErrorBit) != 0;
        if (stopAll || resetAll)
        {
            var command = stopAll ? NmtCommand.Stop : NmtCommand.ResetNode;
            for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
            {
                if (IsAssignedSlave(id)) SendNmt(command, id);
            }
        }
        foreach (var id in failedSlaves)
        {
            if (!stopAll && !resetAll) SendNmt(NmtCommand.ResetNode, id);
            RaiseFlyingMaster(signal, id, null);
        }
    }

    private void HaltBootWork()
    {
        _bootHalted = true;
        CancelTimedMasterCommands();
        CancelNmtErrorRecovery();
        ClearKeepAliveChecks();
        StopBootErrorControl();
        CancelActiveSlaveRetries();
        // One reaction per boot: a halt from a failed verification must not be followed by the
        // boot timeout's own for a mandatory slave that is still unseen.
        _bootDeadline?.Dispose();
        _bootDeadline = null;
        _slaveVerificationCts?.Cancel();
        Array.Clear(_slaveIdentityVerifying, 0, _slaveIdentityVerifying.Length);
        Array.Clear(_slaveConfigurationVerifying, 0, _slaveConfigurationVerifying.Length);
        Array.Clear(_slaveVerifying, 0, _slaveVerifying.Length);
    }

    /// <summary>The expectation of a safety slave: what its bound DCF says, when that file
    /// declares at least one SRDO (spec decision 4). An EDS has no parameter values and never
    /// makes a safety slave. Built from the description on every call, not kept: a description
    /// can be edited in place, and the peer-SDO gate reads it live too — which is also why the
    /// answer is not memoised per bound instance: an edit in place would leave a memo stale, and
    /// a stale "safety slave" would queue a verification that finds nothing to verify, which
    /// looks here again (<see cref="OnSlaveVerified"/>), without end. What is spared instead is
    /// the load itself, for every description that cannot declare an SRDO
    /// (<see cref="MayDeclareAnSrdo"/>). On the actor this decides
    /// whether a verification is queued; the verification itself takes its expectation again,
    /// from the description bound when it owns the peer's channel
    /// (<see cref="VerifyPeerSafetyCoreAsync"/>).</summary>
    private PeerSafetyConfiguration? SafetyExpectationOf(byte nodeId)
        => BoundPeerDescription(nodeId) is { } description && MayDeclareAnSrdo(description, nodeId)
            ? SafetyExpectationOf(DescribedObjects.Capture(description), nodeId)
            : null;

    private static PeerSafetyConfiguration? SafetyExpectationOf(DescribedObjects? description, byte nodeId)
    {
        if (description is null || !description.IsConfigurationFile) return null;
        var expected = LoadPeerSafetyConfiguration(description, nodeId);
        return expected.DeclaresAnySrdo ? expected : null;
    }

    /// <summary>Whether <paramref name="description"/> can make a safety slave at all: the
    /// necessary condition for <see cref="SafetyExpectationOf(DescribedObjects?, byte)"/> to
    /// yield an expectation, read off the description without capturing or loading it. The loader
    /// creates an SRDO from one thing only — a communication record 1301h–1340h whose sub-index
    /// 01h the file gives a value that reads as a direction other than 0 and fits UNSIGNED8
    /// (<see cref="ApplySrdoCommunicationRecord"/> queues the deferred create from exactly that
    /// entry) — and an EDS never makes a safety slave. So a description without such a record
    /// declares no SRDO, and the step-D probe, which runs on the actor for an assigned slave on
    /// each announcement until it is started or verifying and over every assigned slave at the
    /// start moment, answers for it without building a dictionary from the file (#360, S-5). A
    /// description with one is loaded as before: whether the device creates the SRDO — a COB-ID
    /// pair, a mapping record, a mapping that applies — is the loader's decision, taken with the
    /// loader's own code (FR-CO-043), not a second rule set here.</summary>
    internal static bool MayDeclareAnSrdo(CanOpenDeviceDescription description, byte nodeId)
    {
        if (!description.IsConfigurationFile) return false;
        var objects = description.Objects.Objects;
        for (int n = 1; n <= SrdoRecords.MaxSrdoCount; n++)
        {
            if (!objects.TryGetValue(SrdoRecords.CommIndex(n), out var record)) continue;
            foreach (var entry in EntriesOf(record, description))
            {
                if (entry.Subindex == 0x01 && ParseUnsigned(nodeId, entry, out _) is > 0 and <= byte.MaxValue) return true;
            }
        }
        return false;
    }

    /// <summary>What a slave's step D ended with. <see cref="NothingToVerify"/>: no safety DCF was
    /// bound when the verification owned the slave's channel — neither verified nor failed, and
    /// nothing is kept: <see cref="ConsiderStart"/> looks again, so a DCF bound since is verified
    /// and none means a start as for a slave without SRDOs.</summary>
    private enum SlaveVerification { Verified, Failed, NothingToVerify }

    /// <summary>Whether any assigned slave is a safety slave: then the master sends no Start to node 0.</summary>
    private bool HasAssignedSafetySlave()
    {
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            if (IsAssignedSlave(id) && SafetyExpectationOf(id) is not null) return true;
        }
        return false;
    }

    private bool AnySlaveVerifying()
    {
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            // §3.3: an optional slave owes the master only its first completed attempt.
            // A later in-flight retry must not hold a mandatory slave's start moment.
            if (_slaveBootRetrying[id] && !IsMandatory(id)) continue;
            if (_slaveVerifying[id] || _slaveIdentityVerifying[id] || _slaveConfigurationVerifying[id]
                || _slaveKeepAliveChecking[id] || _slaveBootResetPending[id] || _slaveNmtErrorResetting[id] || _slaveBootHeartbeatWaits[id] is not null) return true;
        }
        return false;
    }

    /// <summary>Test seam, actor loop only: pending verification peers and active transfer
    /// identities. An active transfer needs a settled round; a queued worker needs scheduling.</summary>
    internal (byte[] PendingPeers, object[] ActiveTransfers) CaptureBootVerificationWorkForTests()
    {
        var active = new HashSet<byte>(_sdoClients.Keys);
        active.UnionWith(_sdoBlockClients.Keys);
        var transfers = new List<object>();
        transfers.AddRange(_sdoClients.Values);
        transfers.AddRange(_sdoBlockClients.Values);
        var pending = new List<byte>();
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            // Only a confirmed reset with a running timeout is a protocol wait. Before
            // that, the worker must still enqueue its command/arm its timer; after the
            // waiter completes it must resume before protocol time advances again.
            bool waitingForBootUp = _slaveConfigurationAwaitingBootUp[id] && !_slaveConfigurationBootUps[id]!.Completion.Task.IsCompleted;
            bool waitingForGuard = _slaveKeepAliveProbes[id] is { Deadline: not null } probe && !probe.Completion.Task.IsCompleted;
            bool keepAliveWorker = _slaveKeepAliveChecking[id] && !waitingForGuard;
            if ((keepAliveWorker || _slaveVerifying[id] || _slaveIdentityVerifying[id] || _slaveConfigurationVerifying[id] || _slaveBootResetPending[id] || _slaveNmtErrorResetting[id]) && !active.Contains(id) && !waitingForBootUp) pending.Add(id);
        }
        return (pending.ToArray(), transfers.ToArray());
    }

    private void BeginSlaveVerification(byte nodeId)
    {
        _slaveVerifying[nodeId] = true;
        var token = SlaveBootToken(nodeId);
        int generation = _bootGeneration;
        _ = Task.Run(async () =>
        {
            var outcome = SlaveVerification.Failed;
            Exception? failure = null;
            try
            {
                // The expectation is taken when the transaction owns the peer's channel, from one
                // reading of the description bound then — the same reading its transfers are gated
                // against — not from the actor turn that queued this worker: a rebind or an edit in
                // between would otherwise be compared against stale values. No safety DCF bound at
                // that moment means nothing to verify.
                var result = await VerifyPeerSafetyCoreAsync(nodeId, description => SafetyExpectationOf(description, nodeId), token).ConfigureAwait(false);
                outcome = result is null ? SlaveVerification.NothingToVerify : result.Succeeded ? SlaveVerification.Verified : SlaveVerification.Failed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { failure = ex; } // a cancellation of anything else is a failure
            PostSlaveSafetyResult(nodeId, generation, outcome, failure, token);
        });
    }

    private void PostSlaveSafetyResult(byte nodeId, int generation, SlaveVerification outcome, Exception? failure, CancellationToken token)
    {
        try { _actor.Post(() => { if (!token.IsCancellationRequested) OnSlaveVerified(nodeId, generation, outcome, failure); }); }
        catch (ObjectDisposedException)
        {
            // Disposal may close the mailbox after verification; no live boot remains.
            return;
        }
    }

    private void OnSlaveVerified(byte nodeId, int generation, SlaveVerification outcome, Exception? failure)
    {
        // Cancelled by a reset, a role change or dispose; or begun by a boot that has been
        // cancelled since, while a newer boot is verifying the same slave.
        if (generation != _bootGeneration || !_slaveVerifying[nodeId]) return;
        _slaveVerifying[nodeId] = false;
        if (_disposed != 0 || _flyingMasterRole != FlyingMasterRole.Active || _bootHalted) return;
        if (_coldResetPending)
        {
            // A forced Reset Communication is held: nothing is started, reset or signalled in the
            // window, as for an announcement. A confirmed reset cancels this boot; an abandoned
            // one resumes it, which starts a verified slave and verifies a failed one again — and
            // looks again at one that had nothing to verify, so a DCF bound in the hold is verified.
            if (outcome == SlaveVerification.Verified) _slaveVerified[nodeId] = true;
            return;
        }
        if (failure is not null) RaiseBackgroundException(failure);
        if (outcome == SlaveVerification.Verified) _slaveVerified[nodeId] = true;
        if (outcome != SlaveVerification.Failed)
        {
            // Verified, or nothing to verify: ConsiderStart starts a verified slave, and for one
            // without a safety DCF at the verification looks again — a DCF bound since is
            // verified now, none means a start as for a slave without SRDOs. Not latched: a skip
            // is no verification.
            byte state = SlaveStateForBoot(nodeId);
            ConsiderStart(nodeId, state);
            TryFinishBoot();
            return;
        }
        uint startup = ReadStartup();
        bool simultaneous = (startup & NmtStartAllNodesBit) != 0 && (startup & NmtSuppressSelfStartBit) == 0;
        if (ActiveSlaveBootEnabled && !IsMandatory(nodeId))
        {
            _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.SafetyConfigurationInvalid);
            ScheduleActiveSlaveRetry(nodeId, FlyingMasterSignal.SlaveSafetyConfigurationInvalid);
            return;
        }
        if (IsMandatory(nodeId) || simultaneous)
        {
            // The simultaneous start is one moment for the whole network, and a mandatory slave
            // gates the network: the boot halts, with the 1F80h error reaction, as on a boot timeout.
            _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.SafetyConfigurationInvalid);
            ApplyBootErrorReaction(new[] { nodeId }, FlyingMasterSignal.SlaveSafetyConfigurationInvalid);
            return;
        }
        _slaveStarted[nodeId] = true; // skipped: never started by this boot
        _slaveBootResults[nodeId] = new SlaveBootResult(nodeId, SlaveBootStatus.SafetyConfigurationInvalid);
        RaiseFlyingMaster(FlyingMasterSignal.SlaveSafetyConfigurationInvalid, nodeId, null);
        TryFinishBoot();
    }

    private OdWriteDecision ValidateBootArrayWrite(ushort index, byte subindex, byte[] value)
    {
        if (subindex == 0) return OdWriteDecision.Reject(SdoAbortCode.AttemptWriteReadOnly);
        if (subindex > CanOpenCobId.MaxNodeId) return OdWriteDecision.Reject(SdoAbortCode.SubIndexDoesNotExist);

        // CiA 302-2 §6.3: reject changes to unsupported software verification (5) or update (6)
        // before storing the assignment. A stored write would restart the active master's boot.
        const uint softwareBits = (1u << 5) | (1u << 6);
        if (index == Co.SlaveAssignment && _od.TryReadUnsigned(index, subindex, out uint current)
            && ((current ^ value[0]) & softwareBits) != 0)
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);
        return OdWriteDecision.Accept;
    }

    private OdWriteDecision ValidateBootTimeWrite(byte subindex, byte[] value)
    {
        if (subindex != 0) return OdWriteDecision.Reject(SdoAbortCode.SubIndexDoesNotExist);
        if (value.Length != 4) return OdWriteDecision.Accept;
        return OdWriteDecision.Accept;
    }

    /// <summary>
    /// A write to <c>1F82h</c> requests an NMT service and does not replace the tracked state.
    /// The values are the state bytes: 4 stopped, 5 operational, 6 reset node, 7 reset
    /// communication, 127 pre-operational. Sub-index <c>80h</c> addresses every node.
    /// </summary>
    private OdWriteDecision ValidateRequestNmtWrite(byte subindex, byte[] value)
    {
        if (subindex == 0) return OdWriteDecision.Reject(SdoAbortCode.AttemptWriteReadOnly);
        if (subindex > RequestAllNodes) return OdWriteDecision.Reject(SdoAbortCode.SubIndexDoesNotExist);
        if (value.Length != 1) return OdWriteDecision.Accept;
        if (_flyingMasterRole != FlyingMasterRole.Active)
            return OdWriteDecision.Reject(SdoAbortCode.DataCannotBeTransferredDeviceState);

        byte target = subindex == RequestAllNodes ? (byte)0 : subindex;
        if (target != 0 && (target == _nodeId || !IsAssignedSlave(target)))
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);

        NmtCommand? command = value[0] switch
        {
            RequestStopped => NmtCommand.Stop,
            RequestOperational => NmtCommand.Start,
            RequestResetNode => NmtCommand.ResetNode,
            RequestResetCommunication => NmtCommand.ResetCommunication,
            RequestPreOperational => NmtCommand.EnterPreOperational,
            _ => null,
        };
        if (command is not { } nmt)
            return OdWriteDecision.Reject(SdoAbortCode.ValueRangeExceeded);

        RunOnActor(() =>
        {
            if (_flyingMasterRole != FlyingMasterRole.Active || _disposed != 0) return;
            SendNmt(nmt, target);
        });
        return OdWriteDecision.Handled;
    }

    private uint ReadStartup() => _od.ReadUnsigned(Co.NmtStartup, 0x00);

    private uint Assignment(byte nodeId) => _od.ReadUnsigned(Co.SlaveAssignment, nodeId);

    private bool IsAssignedSlave(byte nodeId)
        => nodeId != _nodeId
           && nodeId is >= CanOpenCobId.MinNodeId and <= CanOpenCobId.MaxNodeId
           && (Assignment(nodeId) & SlaveAssignedBit) != 0;

    private bool KeepsAlive(byte nodeId) => (Assignment(nodeId) & SlaveKeepAliveBit) != 0;

    private bool IsMandatory(byte nodeId)
        => IsAssignedSlave(nodeId) && (Assignment(nodeId) & SlaveMandatoryBit) != 0;

    private bool HasMandatorySlave()
    {
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
            if (IsMandatory(id)) return true;
        return false;
    }

    private bool HasUnseenMandatorySlave()
    {
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
            if (IsMandatory(id) && !HasSlaveBootContact(id)) return true;
        return false;
    }

    private bool HasBootableSlave()
    {
        for (byte id = 1; id <= CanOpenCobId.MaxNodeId; id++)
        {
            if (!IsAssignedSlave(id)) continue;
            if ((Assignment(id) & (SlaveAssignedBit | SlaveBootBit)) == (SlaveAssignedBit | SlaveBootBit))
                return true;
        }
        return false;
    }

    private void SendNmt(NmtCommand command, byte target)
        => _ = EnqueueNmt(command, target);

    /// <summary>Queues one NMT frame behind the previous one. The task completes with
    /// <see langword="true"/> only when the adapter confirmed the send. Cancellation faults
    /// the task. Every other failure is reported through <c>BackgroundExceptionOccurred</c>
    /// and completes with <see langword="false"/>, including an unconfirmed send.</summary>
    private Task<bool> EnqueueNmt(NmtCommand command, byte target, CancellationToken token = default)
    {
        var payload = new[] { (byte)command, target };
        if (_options.EnableNmtInhibit)
        {
            if (!token.CanBeCanceled) token = (_timedMasterCommands ??= new CancellationTokenSource()).Token;
            return QueueTimedNmt(payload, token, masterOwned: true);
        }
        var previous = _nmtOrder;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _nmtOrder = done.Task;
        // Method groups, not capturing lambdas: a fresh closure would leave the compiler's
        // delegate cache on the untaken side of a branch.
        previous.ContinueWith(
            SendNextNmt,
            (payload, done, token),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        return done.Task;
    }

    private void SendNextNmt(Task completed, object? state)
    {
        _ = completed;
        var (payload, done, token) = ((byte[], TaskCompletionSource<bool>, CancellationToken))state!;
        SendNmtReporting(payload, token).ContinueWith(
            FinishNmt,
            done,
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private void FinishNmt(Task<bool> send, object? state)
        => FinishNmt(send, (TaskCompletionSource<bool>)state!, CancellationToken.None);

    private void FinishNmt(Task<bool> send, TaskCompletionSource<bool> done, CancellationToken caller)
    {
        if (IsNmtCancellation(send))
            done.TrySetCanceled(caller.IsCancellationRequested ? caller : CancellationToken.None);
        else if (send.IsFaulted)
        {
            // Same report as SendControlFrame. Completing with false, rather than
            // faulting this task, is what a fire-and-forget SendNmt can observe:
            // the exception is no longer sitting on a task nobody awaits.
            RaiseBackgroundException(send.Exception!.GetBaseException());
            done.TrySetResult(false);
        }
        else done.TrySetResult(send.Result);
    }

    private static bool IsNmtCancellation(Task send)
    {
        if (send.IsCanceled) return true;
        if (!send.IsFaulted || send.Exception is null) return false;

        // The async send reports cancellation as TaskStatus.Canceled, handled above.
        // TrySetException(OperationCanceledException) faults the task instead. That shape is
        // the same outcome: every inner exception is cancellation, and it is not a transport failure.
        return send.Exception.InnerExceptions.All(static ex => ex is OperationCanceledException);
    }

    /// <summary>
    /// Sends one NMT frame. An unconfirmed send (timeout, bus-off, rejection) is reported here
    /// and comes back as <see langword="false"/>. A throw other than cancellation leaves this
    /// task faulted; <see cref="EnqueueNmt"/> reports it and still completes with false.
    /// <c>SendConfirmedAsync</c> throws <see cref="ObjectDisposedException"/> for a disposed service
    /// and rethrows the bus (<see cref="CanKitException"/> from a device adapter, and whatever
    /// else the driver raised, including <see cref="InvalidOperationException"/>).
    /// </summary>
    private Task<bool> SendNmtReporting(byte[] payload, CancellationToken cancellationToken = default)
    {
        // Flying-master NMT uses this path rather than SendControlFrame. The switch delay
        // holds the frame: completing with true here would apply the reset before it is sent.
        // The same gate as every other transmit: a frame already reserved goes out before
        // silence starts, and one that arrives during the delay is held.
        var frame = CanFrame.Classic(unchecked((int)CanOpenCobId.NmtCommand), payload, isExtendedFrame: false);
        if (GateTransmit(CanOpenCobId.NmtCommand, payload, null, cancellationToken) is { } held)
            return held;
        var send = Task.Run(async () =>
        {
            var conf = await SendReservedFrame(frame, cancellationToken).ConfigureAwait(false);
            if (conf.Confirmed) return true;
            RaiseBackgroundException(new CanOpenTransportException(
                $"CANopen frame TX on COB-ID 0x{CanOpenCobId.NmtCommand:X3} failed: {conf.FailureReason}."));
            return false;
        });
        return send;
    }
}
