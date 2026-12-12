using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;
using EdsDcfNet;
using EdsDcfNet.Models;
using EdsDcfNet.Utilities;

namespace CanKit.Pro.CANopen;

/// <summary>
/// The device-description loader of <see cref="CanOpenNode"/> (scope items 1, 2, 13 and 26 of
/// docs/reviews/2026-09-15-canopen-scope.md): an EDS or DCF shapes the object dictionary —
/// application objects are created from it, the managed communication objects take its access
/// rights and values through the same validated write path an SDO download uses — and the
/// runtime follows the dictionary as always. What the node cannot implement as written is
/// degraded, and the degradation is corrected in the dictionary and reported, never silently
/// ignored.
/// </summary>
/// <remarks>
/// <para>
/// Order of work: the mandatory objects the description lacks are noted; PDO records it does not
/// declare are removed; every object other than a PDO record is applied in index order (the
/// application objects a mapping names among them), then the PDO communication records with
/// the PDO destroyed, then the mapping records, and last the "create PDO" step (bit 31 of the
/// COB-ID cleared) — steps 1 to 5 of CiA 301 §7.5.2.38; the loaded state then becomes the
/// power-on state and the defaults a "load" (1011h) returns to.
/// </para>
/// <para>
/// Runs on the constructing thread before the node's boot-up is posted, so a master sees the
/// described device from the first frame. The individual applies it posts to the actor are
/// followed by the constructor's full rebuild, which is what makes the runtime match.
/// </para>
/// </remarks>
internal sealed partial class CanOpenNode
{
    private DeviceDescriptionReport? _deviceDescription;

    /// <inheritdoc />
    public DeviceDescriptionReport? DeviceDescription => _deviceDescription;

    private static readonly ushort[] MandatoryObjects = { Co.DeviceType, Co.ErrorRegister, Co.Identity };

    private static int DescribedPdoCount(CanOpenDeviceDescription? description)
    {
        int count = 0;
        if (description is null) return count;
        foreach (ushort index in description.Objects.Objects.Keys.Where(index => index is >= Co.RpdoComm and < Co.TpdoMap + Co.PdoCount))
            count = Math.Max(count, ((index - Co.RpdoComm) % Co.PdoCount) + 1);
        return count;
    }

    private void ApplyDeviceDescription(CanOpenDeviceDescription description)
    {
        var findings = new List<DeviceDescriptionFinding>();
        var objects = description.Objects.Objects;
        int loaded = 0;

        foreach (var mandatory in MandatoryObjects.Where(m => !objects.ContainsKey(m)))
        {
            findings.Add(new DeviceDescriptionFinding(mandatory, 0, DeviceDescriptionOutcome.SuppliedDefault,
                "CiA 301 §7.5.2 makes this object mandatory and the description does not declare it; the node keeps its placeholder"));
        }

        // §7.3.3: "A CANopen device shall provide the corresponding CAN-IDs only for the
        // supported communication objects" — a PDO the description does not declare does not exist.
        for (int n = 1; n <= _pdoCount; n++)
        {
            foreach (var baseIndex in new[] { Co.RpdoComm, Co.RpdoMap, Co.TpdoComm, Co.TpdoMap })
            {
                var index = (ushort)(baseIndex + n - 1);
                if (!objects.ContainsKey(index)) RemoveObject(index);
            }
        }
        // Not so for an SRDO (CiA DSP 304 §8.4.2.2): 13FFh:00 is the number of SRDOs, so records
        // 1..n exist by definition, and a master configures and verifies every one of them. A
        // record below the highest one the description declares that the file leaves out is
        // provided at its defaults — the SRDO deleted — and reported.
        for (int n = 1; n <= DescribedSrdoCount(description); n++)
        {
            foreach (var record in new[] { SrdoRecords.CommIndex(n), SrdoRecords.MapIndex(n) })
            {
                if (!objects.ContainsKey(record))
                    findings.Add(new DeviceDescriptionFinding(record, 0x00, DeviceDescriptionOutcome.SuppliedDefault,
                        $"13FFh:00 counts {_srdoCount} SRDOs, so this record exists (CiA DSP 304 §8.4.2.2); the description does not declare it and the node provides it at its defaults, the SRDO deleted"));
            }
        }

        DeleteOmittedSrdos(_od, DescribedSrdoCount(description), objects.ContainsKey);

        // A mapping names application objects, so every other object comes first, then the
        // PDO communication records (the PDO is destroyed while its mapping is written), then
        // the mapping records, then — below — the creates.
        var pendingPdoCreates = new List<(ushort CommIndex, uint Word, string Raw)>();
        var pendingSrdoCreates = new List<(int Srdo, byte Direction, string Raw)>();
        var failedMappings = new HashSet<ushort>();
        var ordered = objects.Values.OrderBy(o => PdoRecordRank(o.Index)).ThenBy(o => o.Index).ToList();
        foreach (var obj in ordered.Where(o => PdoRecordRank(o.Index) < ConfigurationValidRank))
        {
            loaded += ApplyDescribedObject(obj, description, findings, pendingPdoCreates, pendingSrdoCreates, failedMappings);
        }

        // Step 5 for every PDO the description creates, now that its mapping is in.
        foreach (var (commIndex, word, raw) in pendingPdoCreates)
        {
            var mapIndex = (ushort)(commIndex + 0x200);
            if (!objects.ContainsKey(mapIndex))
            {
                findings.Add(new DeviceDescriptionFinding(commIndex, 0x01, DeviceDescriptionOutcome.PdoDisabled,
                    $"the description declares no mapping record 0x{mapIndex:X4} for this PDO; a PDO exists only with both records (CiA 301 objects overview, footnote *)", raw));
                continue;
            }
            if (failedMappings.Contains(mapIndex))
            {
                findings.Add(new DeviceDescriptionFinding(commIndex, 0x01, DeviceDescriptionOutcome.PdoDisabled,
                    "the PDO stays destroyed because its mapping record could not be applied as described", raw));
                continue;
            }
            if (!_od.TryWriteRaw(commIndex, 0x01, ObjectDictionary.EncodeU32(word), out var abort))
            {
                findings.Add(new DeviceDescriptionFinding(commIndex, 0x01, DeviceDescriptionOutcome.PdoDisabled,
                    "the COB-ID word was rejected; the PDO stays destroyed", raw, abort));
            }
        }

        // The same for every SRDO the description creates (direction not 0). Creating one is a
        // write to a checksummed record, so it clears 13FEh: that object is applied after it.
        CreateDescribedSrdos(_od, description.Objects.Objects.ContainsKey, pendingSrdoCreates, failedMappings, findings);
        foreach (var obj in ordered.Where(o => PdoRecordRank(o.Index) >= ConfigurationValidRank))
        {
            loaded += ApplyDescribedObject(obj, description, findings, pendingPdoCreates, pendingSrdoCreates, failedMappings);
        }

        // What the description declared has a power-on value from now on: the objects it
        // created and the managed ones it gave values to, as far as they still exist.
        foreach (var index in objects.Keys.Where(index => _od.ContainsIndex(index))) _describedObjects.Add(index);

        if (_options.ApplicationFactories.Count == 0) ReportDeviceTypeTopology(description, findings);

        _factoryDefaults = SnapshotRestorableValues();
        _powerOnValues = _factoryDefaults;
        _deviceDescription = new DeviceDescriptionReport(description, _nodeId, loaded,
            findings.OrderBy(f => f.Index).ThenBy(f => f.Subindex).ToList());
    }

    private void ReportDeviceTypeTopology(CanOpenDeviceDescription description, List<DeviceDescriptionFinding> findings)
    {
        if (ReadType(Co.DeviceType) is not { HasFurtherLogicalDevices: true } head) return;

        for (int device = 0; device < CanOpenLogicalDevices.MaxCount; device++)
        {
            ushort index = DeviceTypeObjectOf(device);
            if (!_od.ContainsIndex(index))
            {
                if (device < 2)
                    Report(Co.DeviceType, $"1000h announces multiple logical devices, but 0x{index:X4} is missing.");
                break;
            }

            var type = ReadType(index);
            if (device == 0 && type is { } first && first.ProfileNumber != head.ProfileNumber)
                Report(index, $"67FFh names profile {first.ProfileNumber}, while 1000h names profile {head.ProfileNumber}.");
        }

        CanOpenDeviceType? ReadType(ushort index)
        {
            if (!_od.TryGet(index, 0, out var entry) || entry.DataType != OdDataType.Unsigned32)
            {
                Report(index, "A device-type object requires an UNSIGNED32 at sub-index 0.");
                return null;
            }
            if (entry.Access != OdAccess.ReadOnly)
                Report(index, "A device-type object requires read-only access at sub-index 0.");

            var type = new CanOpenDeviceType(_od.ReadUnsigned(index, 0));
            if (type.HasReservedAdditionalInformation)
                Report(index, "Profile 0000h allows only 0000h or FFFFh as additional information.");
            return type;
        }

        void Report(ushort index, string reason)
        {
            var entry = description.Objects.Objects[index];
            var value = EntriesOf(entry, description).FirstOrDefault(e => e.Subindex == 0).Value;
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Inconsistent, reason, value));
        }
    }

    // -----------------------------------------------------------------------------------------
    // CiA DSP 304: the loader's SRDO steps are static over the dictionary they write, so that
    // LoadPeerSafetyConfiguration runs the very same code for PeerSafetyConfiguration.
    // -----------------------------------------------------------------------------------------

    /// <summary>An SRDO whose communication record the description leaves out is provided "at its
    /// defaults — the SRDO deleted" (the finding the loaders report). SRDO 1 of a node-id up to 64
    /// exists at power-on (EN 50325-5:2010 Table 5, #289), so the deletion is a write now, not
    /// the power-on value. A declared record starts deleted in <see cref="ApplySrdoCommunicationRecord"/>.</summary>
    private static void DeleteOmittedSrdos(ObjectDictionary od, int srdoCount, Func<ushort, bool> declares)
    {
        for (int n = 1; n <= srdoCount; n++)
        {
            var comm = SrdoRecords.CommIndex(n);
            if (!declares(comm) && od.ReadUnsigned(comm, 0x01) != 0) od.WriteUnsigned(comm, 0x01, 0);
        }
    }

    /// <summary>The deferred "create SRDO" step: the direction is written last, once the mapping
    /// is in, and only over a mapping record that exists and was applied as described.</summary>
    private static void CreateDescribedSrdos(ObjectDictionary od, Func<ushort, bool> declares,
        List<(int Srdo, byte Direction, string Raw)> pendingSrdoCreates, HashSet<ushort> failedMappings, List<DeviceDescriptionFinding> findings)
    {
        foreach (var (srdo, direction, raw) in pendingSrdoCreates)
        {
            var srdoComm = SrdoRecords.CommIndex(srdo);
            var srdoMap = SrdoRecords.MapIndex(srdo);
            if (!declares(srdoMap))
            {
                findings.Add(new DeviceDescriptionFinding(srdoComm, 0x01, DeviceDescriptionOutcome.Corrected,
                    $"the description declares no mapping record 0x{srdoMap:X4} for this SRDO; the SRDO stays deleted", raw));
                continue;
            }
            if (failedMappings.Contains(srdoMap))
            {
                findings.Add(new DeviceDescriptionFinding(srdoComm, 0x01, DeviceDescriptionOutcome.Corrected,
                    "the SRDO stays deleted because its mapping record could not be applied as described", raw));
                continue;
            }
            if (!od.TryWriteRaw(SrdoRecords.CommIndex(srdo), 0x01, new[] { direction }, out var abort))
                findings.Add(new DeviceDescriptionFinding(SrdoRecords.CommIndex(srdo), 0x01, DeviceDescriptionOutcome.Corrected,
                    "the direction was rejected; the SRDO stays deleted", raw, abort));
        }
    }

    /// <summary>
    /// Builds the expected peer configuration for <paramref name="nodeId"/> from <paramref name="description"/>.
    /// A temporary dictionary holds 1300h and the SRDO records. The loader applies them in the
    /// same order as the node — the §8.4.2.2 defaults, the
    /// application objects a mapping can name, 1300h, the communication records with the SRDO
    /// deleted, the mapping records, the deferred creates — through the node's own write
    /// validator (CiA DSP 304 §8.4.2.2), as in Pre-Operational — with the mapping rule of a peer,
    /// which may keep its inverted data in objects of their own (EN 50325-5:2010 §6.4.1.4,
    /// Table 8; #506), where this device's own dictionary repeats the plain object. Findings are not
    /// kept; the node reports them when it loads the file. What
    /// <see cref="Safety.PeerSafetyConfiguration.FromDeviceDescription"/> reads, so that step D
    /// against a slave's own DCF expects what the slave holds.
    /// </summary>
    internal static PeerSafetyConfiguration LoadPeerSafetyConfiguration(CanOpenDeviceDescription description, byte nodeId)
        => LoadPeerSafetyConfiguration(DescribedObjects.Capture(description), nodeId);

    /// <summary>The same over a snapshot taken once (<see cref="DescribedObjects.Capture"/>): what a
    /// safety transaction derives its expectation from, next to its gate, from one reading.</summary>
    private static PeerSafetyConfiguration LoadPeerSafetyConfiguration(DescribedObjects objects, byte nodeId)
    {
        CanOpenCobId.ValidateNodeId(nodeId);
        var od = new ObjectDictionary();
        int srdoCount = objects.SrdoCount;
        PopulateSafetyObjects(od, nodeId, srdoCount);
        // Application entries are declared below for mapping lookups. Only the managed safety
        // records go through validated writes, and the dictionary stays local to this load.
        od.WriteValidator = (index, subindex, value, _) =>
            ValidateSafetyWrite(od, srdoCount, operational: false, index, subindex, value, peerMapping: true);
        var findings = new List<DeviceDescriptionFinding>();
        var pendingSrdoCreates = new List<(int Srdo, byte Direction, string Raw)>();
        var failedMappings = new HashSet<ushort>();
        DeleteOmittedSrdos(od, srdoCount, objects.Contains);
        // Rank 0 as in ApplyDeviceDescription: what a mapping names is data the loader declares
        // first (1000h–1FFFh cannot be mapped, so only the application area matters).
        foreach (var (index, entries) in objects.Ordered(i => i >= 0x2000))
        {
            foreach (var entry in entries) DeclareDescribedEntry(od, nodeId, index, entry, findings);
        }
        // 1300h is managed only on a node with SRDOs; without, it is data like any other object.
        if (objects.TryGet(Co.GfcParameter, out var gfc))
        {
            if (srdoCount > 0) ApplyManagedVariable(od, nodeId, Co.GfcParameter, gfc, findings);
            else foreach (var entry in gfc) DeclareDescribedEntry(od, nodeId, Co.GfcParameter, entry, findings);
        }
        foreach (var (index, entries) in objects.Ordered(i => IsManagedSafetyObject(srdoCount, i) && SrdoRecords.IsCommunicationRecord(i)))
            ApplySrdoCommunicationRecord(od, nodeId, srdoCount, index, entries, findings, pendingSrdoCreates);
        foreach (var (index, entries) in objects.Ordered(i => IsManagedSafetyObject(srdoCount, i) && SrdoRecords.IsMappingRecord(i)))
            ApplySrdoMappingRecord(od, nodeId, index, entries, findings, failedMappings);
        CreateDescribedSrdos(od, objects.Contains, pendingSrdoCreates, failedMappings, findings);
        return PeerSafetyConfiguration.FromSafetyObjects(od);
    }

    /// <summary>A description's objects as read in one traversal, frozen: every index with its
    /// entries (values, types, access, mappability). A safety transaction takes one at its start
    /// and derives everything it reads from the description — the step-D expectation, the gate of
    /// its transfers, the mapped objects of its pre-check — from it, so that an edit of the bound,
    /// publicly mutable instance between two readings cannot give them different contents.</summary>
    private sealed class DescribedObjects
    {
        private readonly Dictionary<ushort, List<DescribedEntry>> _objects;

        private DescribedObjects(Dictionary<ushort, List<DescribedEntry>> objects, bool isConfigurationFile,
            (uint? VendorId, uint? ProductCode, uint? RevisionNumber) declaredIdentity,
            (uint VendorId, uint ProductCode, uint RevisionNumber) deviceInfoIdentity)
        {
            _objects = objects;
            IsConfigurationFile = isConfigurationFile;
            DeclaredIdentity = declaredIdentity;
            DeviceInfoIdentity = deviceInfoIdentity;
            int highest = 0;
            foreach (var index in objects.Keys)
            {
                if (SrdoRecords.SrdoNumberOf(index) is { } n) highest = Math.Max(highest, n);
            }
            SrdoCount = highest;
        }

        public static DescribedObjects Capture(CanOpenDeviceDescription description)
        {
            var objects = new Dictionary<ushort, List<DescribedEntry>>();
            foreach (var pair in description.Objects.Objects) objects[pair.Key] = EntriesOf(pair.Value, description);
            uint? vendorId = null, productCode = null, revisionNumber = null;
            if (objects.TryGetValue(Co.Identity, out var identity))
            {
                foreach (var entry in identity)
                {
                    // An identity is a plain number. A $NODEID formula has no place in one and is
                    // not read: resolved with any node-id it would make up a value to verify a
                    // peer against, so the entry counts as having no value, which is refused.
                    var value = IsNodeIdFormula(entry.Value) ? null : ParseUnsigned(0, entry, out _);
                    switch (entry.Subindex)
                    {
                        case 0x01: vendorId = value; break;
                        case 0x02: productCode = value; break;
                        case 0x03: revisionNumber = value; break;
                    }
                }
            }
            var info = description.DeviceInfo;
            return new DescribedObjects(objects, description.IsConfigurationFile,
                (vendorId, productCode, revisionNumber), (info.VendorNumber, info.ProductNumber, info.RevisionNumber));
        }

        /// <summary>Whether the description is a DCF (<see cref="CanOpenDeviceDescription.IsConfigurationFile"/>).</summary>
        public bool IsConfigurationFile { get; }

        /// <summary>The identity the file declares in its own 1018h:01–03 — "the entries in the
        /// EDS" CiA 319 v2.0.0 §5.2 compares a device with — as read at the capture: the
        /// ParameterValue, the DefaultValue where none; null where the entry is not declared or has
        /// no value this implementation reads.</summary>
        public (uint? VendorId, uint? ProductCode, uint? RevisionNumber) DeclaredIdentity { get; }

        /// <summary>The file's <c>[DeviceInfo]</c> numbers — <c>VendorNumber</c>, <c>ProductNumber</c>,
        /// <c>RevisionNumber</c> (CiA 306) — as read at the capture; an absent key reads as 0, and
        /// a model built from an XDD carries its firmware version there. A second source of the
        /// identity, which must agree with the first where it says anything.</summary>
        public (uint VendorId, uint ProductCode, uint RevisionNumber) DeviceInfoIdentity { get; }

        /// <summary>The highest SRDO record declared (<see cref="DescribedSrdoCount"/>); 0 without one.</summary>
        public int SrdoCount { get; }

        public IEnumerable<ushort> Indices => _objects.Keys;

        public bool Contains(ushort index) => _objects.ContainsKey(index);

        public bool TryGet(ushort index, out List<DescribedEntry> entries) => _objects.TryGetValue(index, out entries!);

        /// <summary>The objects whose index <paramref name="take"/> selects, in index order.</summary>
        public IEnumerable<(ushort Index, List<DescribedEntry> Entries)> Ordered(Func<ushort, bool> take)
            => _objects.Where(p => take(p.Key)).OrderBy(p => p.Key).Select(p => (p.Key, p.Value));
    }

    /// <summary>13FEh is applied after everything else: every validated write to a checksummed
    /// record, to 13FFh or the creation of an SRDO clears it (CiA DSP 304 §8.4.2.2).</summary>
    private const int ConfigurationValidRank = 4;

    private static int PdoRecordRank(ushort index) => index switch
    {
        Co.SyncCounterOverflow => -1,
        // 1F81h and 1F89h before 1F80h, and 1F90h before both: the network list, the boot
        // timeout and the times are in the dictionary when bits 0 and 5 start the election.
        Co.SlaveAssignment or Co.BootTime => -2,
        Co.ExpectedConfigurationDate or Co.ExpectedConfigurationTime or Co.RestoreConfiguration => -2,
        >= Co.ExpectedDeviceType and <= Co.ExpectedSerialNumber => -2,
        Co.FlyingMasterTiming => -1,
        >= Co.RpdoComm and < Co.RpdoComm + 0x200 => 1,
        >= Co.TpdoComm and < Co.TpdoComm + 0x200 => 1,
        >= Co.RpdoMap and < Co.RpdoMap + 0x200 => 2,
        >= Co.TpdoMap and < Co.TpdoMap + 0x200 => 2,
        // SRDOs: communication records before mappings as for PDOs; then the checksums, which
        // only make sense next to the final records; 13FEh last.
        >= 0x1301 and <= 0x1340 => 1,
        >= 0x1381 and <= 0x13C0 => 2,
        0x13FF => 3,
        0x13FE => ConfigurationValidRank,
        _ => 0,
    };

    private void RemoveObject(ushort index)
    {
        foreach (var key in _od.SnapshotKeys().Where(k => (ushort)(k >> 8) == index))
        {
            _od.Remove(index, (byte)(key & 0xFF));
        }
    }

    /// <summary>One described entry, whatever section of the file it came from.</summary>
    private readonly struct DescribedEntry
    {
        public DescribedEntry(byte subindex, ushort? dataType, AccessType access, string? value, bool pdoMappable, bool? srdoMappable = null)
        {
            Subindex = subindex;
            DataType = dataType;
            Access = access;
            Value = value;
            PdoMappable = pdoMappable;
            SrdoMappable = srdoMappable ?? pdoMappable;
        }

        public byte Subindex { get; }
        public ushort? DataType { get; }
        public AccessType Access { get; }
        public string? Value { get; }
        public bool PdoMappable { get; }
        public bool SrdoMappable { get; }
    }

    private static List<DescribedEntry> EntriesOf(CanOpenObject obj, CanOpenDeviceDescription description)
    {
        var entries = new List<DescribedEntry>();
        if (obj.SubObjects.Count == 0)
        {
            entries.Add(new DescribedEntry(0, obj.DataType, obj.AccessType,
                string.IsNullOrEmpty(obj.ParameterValue) ? obj.DefaultValue : obj.ParameterValue, obj.PdoMapping, description.SrdoMappingOf(obj)));
            return entries;
        }
        foreach (var sub in obj.SubObjects.Values.OrderBy(s => s.SubIndex))
        {
            entries.Add(new DescribedEntry(sub.SubIndex, sub.DataType == 0 ? null : sub.DataType, sub.AccessType,
                string.IsNullOrEmpty(sub.ParameterValue) ? sub.DefaultValue : sub.ParameterValue, sub.PdoMapping, description.SrdoMappingOf(sub)));
        }
        return entries;
    }

    private int ApplyDescribedObject(CanOpenObject obj, CanOpenDeviceDescription description,
        List<DeviceDescriptionFinding> findings, List<(ushort, uint, string)> pendingPdoCreates,
        List<(int, byte, string)> pendingSrdoCreates, HashSet<ushort> failedMappings)
    {
        ushort index = obj.Index;
        // 0001h–0FFFh: data-type definitions and reserved space, nothing a device serves.
        if (index < 0x1000) return 0;
        var entries = EntriesOf(obj, description);

        switch (index)
        {
            case Co.ErrorBehavior when _options.EnableErrorBehavior:
                return ApplyErrorBehaviorDescription(entries, findings);
            case Co.NmtInhibit when _options.EnableNmtInhibit:
            case Co.EmcyInhibitTime when _options.EnableEmcyInhibit:
                return ApplyManagedVariable(index, entries, findings);
            case Co.SdoServer:
                return ApplyFixedRecord(index, entries, findings,
                    "the default SDO server is fixed at 600h/580h + node-id (1200h is const); the described value is not applied");
            case Co.StoreParameters:
            case Co.RestoreDefaults:
                return ApplyFixedRecord(index, entries, findings,
                    "only sub-index 01h (all parameters) is implemented; the described sub-index is not created");
            case Co.ConsumerHeartbeat:
                return ApplyConsumerHeartbeatArray(entries, findings);
            case Co.SyncCobId:
            case Co.CyclePeriod:
            case Co.SyncWindow:
            case Co.SyncCounterOverflow:
            case Co.EmcyCobId:
            case Co.ProducerHeartbeat:
            case Co.GuardTime:
            case Co.LifeTimeFactor:
            case Co.ErrorRegister:
            case Co.NmtStartup:
            case Co.BootTime:
                return ApplyManagedVariable(index, entries, findings);
            case Co.SlaveAssignment:
            case >= Co.ExpectedDeviceType and <= Co.ExpectedSerialNumber:
            case Co.ExpectedConfigurationDate or Co.ExpectedConfigurationTime when BootConfigurationEnabled:
            case Co.RestoreConfiguration when _options.EnableBootConfigurationDownload:
                return ApplyFixedSizeArray(index, CanOpenCobId.MaxNodeId, entries, findings);
            case Co.SelfStartTiming when _options.EnableSelfStartingNodes:
                return ApplyFixedSizeArray(index, 3, entries, findings);
            case Co.RequestNmt:
                return ApplyRequestNmt(entries, findings);
            case Co.FlyingMasterTiming:
                return ApplyFlyingMasterTiming(entries, findings);
        }
        if (index is >= Co.RpdoComm and < Co.RpdoComm + 0x200)
            return ApplyPdoCommunicationRecord(index, isTpdo: false, entries, findings, pendingPdoCreates);
        if (index is >= Co.TpdoComm and < Co.TpdoComm + 0x200)
            return ApplyPdoCommunicationRecord(index, isTpdo: true, entries, findings, pendingPdoCreates);
        if (index is >= Co.RpdoMap and < Co.RpdoMap + 0x200)
            return ApplyPdoMappingRecord(index, entries, findings, failedMappings);
        if (index is >= Co.TpdoMap and < Co.TpdoMap + 0x200)
            return ApplyPdoMappingRecord(index, entries, findings, failedMappings);

        if (IsManagedErrorHistory(index)) return ApplyErrorHistory(entries, findings);

        // CiA DSP 304: only when the node has SRDOs; otherwise the objects are data like any other.
        if (IsManagedSafetyObject(index))
        {
            if (index == Co.GfcParameter || index == Co.SrdoConfigurationValid)
                return ApplyManagedVariable(index, entries, findings);
            if (index == Co.SrdoChecksum)
                return ApplySafetyChecksumArray(entries, findings);
            if (SrdoRecords.IsCommunicationRecord(index))
                return ApplySrdoCommunicationRecord(_od, _nodeId, _srdoCount, index, entries, findings, pendingSrdoCreates);
            if (SrdoRecords.IsMappingRecord(index))
                return ApplySrdoMappingRecord(_od, _nodeId, index, entries, findings, failedMappings);
        }

        // Everything else is data: created as described. Communication-profile objects the node
        // has no behaviour for are still created — a master reads and writes what the file
        // promised — and reported as such once, on their sub-index 0.
        int loaded = 0;
        foreach (var entry in entries)
        {
            loaded += DeclareDescribedEntry(index, entry, findings) ? 1 : 0;
        }
        if (IsCommunicationProfileArea(index) && index is not (Co.DeviceType or Co.Identity or 0x1002 or 0x1008 or 0x1009 or 0x100A or >= 0x1FA0))
        {
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.NotImplemented,
                "created as data: the node implements no behaviour behind this communication-profile object"));
        }
        return loaded;
    }

    private int ApplyFixedRecord(ushort index, List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings, string reason)
    {
        foreach (var entry in entries)
        {
            if (!_od.TryGet(index, entry.Subindex, out var ours))
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted, reason, entry.Value));
                continue;
            }
            if (index == Co.SdoServer && entry.Subindex is 1 or 2)
                _od.Declare(index, entry.Subindex, ours.DataType, ours.Access, ours.GetRawValue(), entry.PdoMappable);
            // 1200h names the default server's COB-IDs; a description that puts other values
            // there promises something this node does not do, and the node says so rather than
            // exposing the file's value. The capability words of 1010h/1011h carry no promise.
            if (index == Co.SdoServer && entry.Subindex != 0 && ParseUnsigned(entry, out var raw) is { } described
                && described != ObjectDictionary.DecodeU32(ours.GetRawValue()))
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.NotImplemented,
                    reason, raw));
            }
        }
        return 0;
    }

    /// <summary>
    /// A described <c>1029h</c> on a node that manages it: sub-index 00h stays the constant the node
    /// gives it, and the classes the node has take the file's access and value. Without a layout that
    /// is the communication error alone. With one (<see cref="Application.CanOpenApplicationRequirements.ErrorBehavior"/>)
    /// it is every class the layout names, and the file must declare all of them, or the open fails:
    /// the file wins over the layout's defaults, and a record it shortened would not be the profile's.
    /// A class above the node's is omitted and reported, as before.
    /// </summary>
    /// <exception cref="ArgumentException">The file lacks a sub-index the layout names; the parameter
    /// is <c>options</c>.</exception>
    private int ApplyErrorBehaviorDescription(List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        var layout = _errorBehaviorLayout;
        int highest = layout?.Length ?? 1;
        int loaded = 0;
        foreach (var entry in entries)
        {
            if (entry.Subindex == 0)
            {
                if (ParseUnsigned(entry, out _) == (uint)highest) loaded++;
                else findings.Add(new DeviceDescriptionFinding(Co.ErrorBehavior, 0, DeviceDescriptionOutcome.Corrected,
                    layout is null
                        ? "1029h sub-index 00h is constant 1; only communication-error behavior is implemented"
                        : $"1029h sub-index 00h is constant {highest:X2}h, the error classes application '{_errorBehaviorLayoutOwner}' lays out",
                    entry.Value));
            }
            else if (entry.Subindex <= highest)
            {
                _od.TryGet(Co.ErrorBehavior, entry.Subindex, out var current);
                _od.Declare(Co.ErrorBehavior, entry.Subindex, OdDataType.Unsigned8, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
                loaded++;
                ApplyManagedValue(Co.ErrorBehavior, entry.Subindex, OdDataType.Unsigned8, entry, findings);
            }
            else findings.Add(new DeviceDescriptionFinding(Co.ErrorBehavior, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                "profile- and manufacturer-specific error classes are not implemented", entry.Value));
        }
        if (layout is not null)
        {
            var missing = Enumerable.Range(1, highest).Where(sub => !entries.Any(entry => entry.Subindex == sub)).ToList();
            if (missing.Count > 0)
            {
                throw OptionsError($"The device description declares 1029h without sub-index {string.Join(", ", missing.Select(sub => $"{sub:X2}h"))}, " +
                    $"which application '{_errorBehaviorLayoutOwner}' lays out (CanOpenApplicationRequirements.ErrorBehavior): " +
                    "the file wins over the layout, so it declares every error class the profile has.");
            }
        }
        return loaded;
    }

    /// <summary>
    /// <c>1F90h</c>: six UNSIGNED16 times. Sub-index <c>00h</c> stays the constant 6. Each other
    /// value goes through the checks an SDO download hits. Sub-indices <c>04h</c> and <c>05h</c>
    /// constrain each other, so they are written in whichever order keeps a currently valid pair
    /// valid between the two writes.
    /// </summary>
    private int ApplyFlyingMasterTiming(List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        const ushort index = Co.FlyingMasterTiming;
        int loaded = 0;
        var described = new Dictionary<byte, DescribedEntry>();
        foreach (var entry in entries) described[entry.Subindex] = entry;

        if (described.TryGetValue(0, out var sub0))
        {
            if (ParseUnsigned(sub0, out _) == 6) loaded++;
            else
            {
                findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                    "1F90h sub-index 00h is constant 6; the described count is not applied", sub0.Value));
            }
        }
        foreach (var entry in entries.Where(e => e.Subindex > 6))
        {
            findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                "1F90h implements sub-indices 01h to 06h; this sub-index is not created", entry.Value));
        }

        void Take(byte sub)
        {
            if (!described.TryGetValue(sub, out var entry)) return;
            // 1F90h:01 to :06 are created with the node, so the described sub-index is present.
            _od.TryGet(index, sub, out var current);
            _od.Declare(index, sub, current.DataType, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
            loaded++;
            ApplyManagedValue(index, sub, current.DataType, entry, findings);
        }

        Take(0x01);
        Take(0x02);
        Take(0x03);
        Take(0x06);

        int currentDevice = (int)_od.ReadUnsigned(index, 0x05);
        int currentPrioritySlot = (int)_od.ReadUnsigned(index, 0x04);
        int nextDevice = DescribedU16(0x05) ?? currentDevice;
        int nextPrioritySlot = DescribedU16(0x04) ?? currentPrioritySlot;
        // A larger priority slot has to land before a larger device slot, and a smaller device
        // slot before a smaller priority slot. Otherwise the pair is rejected mid-way even when
        // the two described values together would be accepted.
        bool deviceFirst = nextPrioritySlot <= 127 * currentDevice && currentPrioritySlot > 127 * nextDevice;
        if (deviceFirst)
        {
            Take(0x05);
            Take(0x04);
        }
        else
        {
            Take(0x04);
            Take(0x05);
        }
        return loaded;

        int? DescribedU16(byte sub)
        {
            if (!described.TryGetValue(sub, out var entry)) return null;
            var parsed = ParseUnsigned(entry, out _);
            if (parsed is null || parsed > ushort.MaxValue) return null;
            return (int)parsed.Value;
        }
    }

    /// <summary>Load a fixed-size array. The node supplies the count and element type;
    /// described values pass through the same validation as an SDO download.</summary>
    private int ApplyFixedSizeArray(ushort index, byte highest, List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        int loaded = 0;
        foreach (var entry in entries)
        {
            if (entry.Subindex == 0)
            {
                if (ParseUnsigned(entry, out _) == highest) loaded++;
                else
                {
                    findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                        $"{index:X4}h sub-index 00h is constant {highest}; the described count is not applied", entry.Value));
                }
                continue;
            }
            if (!_od.TryGet(index, entry.Subindex, out var current))
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                    $"{index:X4}h implements sub-indices 01h to {highest:X2}h; this sub-index is not created", entry.Value));
                continue;
            }
            var type = current.DataType;
            var access = MapAccess(entry.Access);
            if (index == Co.SelfStartTiming && access is not (OdAccess.ReadWrite or OdAccess.WriteOnly))
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Corrected,
                    "1F91h timing parameters must be writable; read/write access is used"));
                access = OdAccess.ReadWrite;
            }
            _od.Declare(index, entry.Subindex, type, access, current.GetRawValue(), pdoMappable: false);
            loaded++;
            ApplyManagedValue(index, entry.Subindex, type, entry, findings);
        }
        return loaded;
    }

    /// <summary><c>1F82h</c>: the tracked NMT state. A described value is stored as that state and
    /// is not executed as a request — a request is a write once the node is the active master.
    /// Sub-index <c>00h</c> stays 128.</summary>
    private int ApplyRequestNmt(List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        const ushort index = Co.RequestNmt;
        int loaded = 0;
        foreach (var entry in entries)
        {
            if (entry.Subindex == 0)
            {
                if (ParseUnsigned(entry, out _) == 0x80) loaded++;
                else
                {
                    findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                        "1F82h sub-index 00h is constant 128; the described count is not applied", entry.Value));
                }
                continue;
            }
            if (entry.Subindex > 0x80 || !_od.TryGet(index, entry.Subindex, out var current))
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                    "1F82h implements sub-indices 01h to 80h; this sub-index is not created", entry.Value));
                continue;
            }
            var access = MapAccess(entry.Access);
            if (entry.Subindex == RequestAllNodes && access != OdAccess.WriteOnly)
            {
                access = OdAccess.WriteOnly;
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Corrected,
                    $"1F82h:80h is the write-only NMT broadcast request; the declared access was {entry.Access}"));
            }
            _od.Declare(index, entry.Subindex, OdDataType.Unsigned8, access, current.GetRawValue(), pdoMappable: false);
            loaded++;
            var parsed = ParseUnsigned(entry, out var raw);
            if (parsed is null || parsed > byte.MaxValue)
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Corrected,
                    "1F82h holds the tracked NMT state as UNSIGNED8; the described value is not applied", raw));
                continue;
            }
            _od.WriteRawUnchecked(index, entry.Subindex, new[] { (byte)parsed.Value });
        }
        return loaded;
    }

    /// <summary>1005h, 1006h, 1014h, 1017h, 100Ch, 100Dh, 1001h, 1F80h, 1F89h: the node's type stays, the
    /// description's access and value are taken — the value through the validated path.</summary>
    private int ApplyManagedVariable(ushort index, List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
        => ApplyManagedVariable(_od, _nodeId, index, entries, findings);

    private static int ApplyManagedVariable(ObjectDictionary od, byte nodeId, ushort index, List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        int loaded = 0;
        foreach (var entry in entries)
        {
            if (entry.Subindex != 0 || !od.TryGet(index, 0, out var current))
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                    "this object is a VAR; only sub-index 00h exists", entry.Value));
                continue;
            }
            od.Declare(index, 0, current.DataType, MapAccess(entry.Access), current.GetRawValue(),
                pdoMappable: entry.PdoMappable && IsCommunicationPdoTarget(index, 0));
            loaded++;
            ApplyManagedValue(od, nodeId, index, 0, current.DataType, entry, findings);
        }
        return loaded;
    }

    /// <summary>1016h: the array grows to the described size, every entry goes through the
    /// validated path (a duplicate node-id is rejected there with 0604 0043h).</summary>
    private int ApplyConsumerHeartbeatArray(List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        int loaded = 0;
        // §7.5.2.19: at most 127 entries — the count the node accepts in sub-index 00h and the
        // bound its loops over the array count to (Codex on #133). A described sub-index above
        // 7Fh cannot be an entry of this array and is reported below.
        const byte maxEntries = CanOpenCobId.MaxNodeId;
        byte count = 0;
        foreach (var entry in entries)
        {
            if (entry.Subindex == 0)
            {
                count = (byte)Math.Min(maxEntries, ParseUnsigned(entry, out _) ?? (uint)entries.Count(e => e.Subindex != 0));
                continue;
            }
            if (entry.Subindex <= maxEntries) count = Math.Max(count, entry.Subindex);
        }
        for (int s = 1; s <= count; s++)
        {
            if (!_od.TryGet(Co.ConsumerHeartbeat, (byte)s, out _))
                _od.Declare(Co.ConsumerHeartbeat, (byte)s, OdDataType.Unsigned32, OdAccess.ReadWrite, new byte[4], pdoMappable: false);
        }
        _od.WriteUnsigned(Co.ConsumerHeartbeat, 0x00, count);
        loaded++;
        foreach (var entry in entries.Where(e => e.Subindex != 0))
        {
            if (entry.Subindex > count)
            {
                findings.Add(new DeviceDescriptionFinding(Co.ConsumerHeartbeat, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                    entry.Subindex > maxEntries
                        ? "1016h holds at most 127 entries (CiA 301 §7.5.2.19); this sub-index is not created"
                        : "beyond the array size sub-index 00h announces", entry.Value));
                continue;
            }
            _od.Declare(Co.ConsumerHeartbeat, entry.Subindex, OdDataType.Unsigned32, MapAccess(entry.Access), new byte[4], pdoMappable: false);
            loaded++;
            ApplyManagedValue(Co.ConsumerHeartbeat, entry.Subindex, OdDataType.Unsigned32, entry, findings);
        }
        return loaded;
    }

    private int ApplyPdoCommunicationRecord(ushort index, bool isTpdo, List<DescribedEntry> entries,
        List<DeviceDescriptionFinding> findings, List<(ushort, uint, string)> pendingPdoCreates)
    {
        // Allocation already includes the highest PDO declared by this description.
        int loaded = 0;
        var described = new Dictionary<byte, DescribedEntry>();
        foreach (var entry in entries) described[entry.Subindex] = entry;

        // The sub-indices the node implements for this record; the description says which of
        // them exist on this device (sub-index 00h announces the highest one).
        byte[] implemented = isTpdo ? new byte[] { 1, 2, 3, 5, 6 } : new byte[] { 1, 2, 3, 5 };
        byte highest = 0;
        foreach (var sub in implemented)
        {
            if (!described.TryGetValue(sub, out var entry))
            {
                _od.Remove(index, sub);
                continue;
            }
            if (!_od.TryGet(index, sub, out var current)) continue;
            _od.Declare(index, sub, current.DataType, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
            loaded++;
            highest = Math.Max(highest, sub);
        }
        _od.WriteUnsigned(index, 0x00, highest);
        foreach (var entry in entries.Where(e => e.Subindex != 0 && Array.IndexOf(implemented, e.Subindex) < 0))
        {
            findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                entry.Subindex == 4
                    ? "sub-index 04h is reserved and shall not be implemented (CiA 301 §7.5.2.37)"
                    : "the node implements no behaviour behind this sub-index", entry.Value));
        }

        // Values, with the PDO still destroyed: transmission type, inhibit time, event timer.
        foreach (var sub in implemented.Where(s => s != 1 && described.ContainsKey(s) && _od.TryGet(index, s, out _)))
        {
            _od.TryGet(index, sub, out var current);
            ApplyManagedValue(index, sub, current!.DataType, described[sub], findings);
        }
        // The COB-ID word last, and only after every mapping record is in (step 5).
        bool hasCobId = described.TryGetValue(1, out var cobId);
        if (hasCobId && !string.IsNullOrEmpty(cobId.Value) && ParseUnsigned(cobId, out var unreadable) is null)
        {
            findings.Add(new DeviceDescriptionFinding(index, 0x01, DeviceDescriptionOutcome.PdoDisabled,
                "the COB-ID word could not be read as UNSIGNED32; the PDO stays destroyed on its default COB-ID", unreadable));
        }
        else if (hasCobId && ParseUnsigned(cobId, out var raw) is { } word)
        {
            if ((word & CanOpenCobId.InvalidBit) != 0)
            {
                // Described as destroyed: the CAN-ID part is still recorded (validated) so the
                // master reads what the file says.
                if (!_od.TryWriteRaw(index, 0x01, ObjectDictionary.EncodeU32(word), out var abort))
                    findings.Add(new DeviceDescriptionFinding(index, 0x01, DeviceDescriptionOutcome.Corrected,
                        "the COB-ID word was rejected; the default COB-ID is kept", raw, abort));
            }
            else
            {
                pendingPdoCreates.Add((index, word, raw ?? ""));
            }
        }
        return loaded;
    }

    /// <summary>1301h–1340h (CiA DSP 304 §8.4.2.2): sub-indices 1, 2, 3, 5 and 6 are mandatory, 4 is
    /// the constant 254. The values go in with the SRDO deleted — times first, then COB-ID 1
    /// before COB-ID 2 — and the direction is applied last, in a deferred step, because it
    /// creates the SRDO.</summary>
    private static int ApplySrdoCommunicationRecord(ObjectDictionary od, byte nodeId, int srdoCount, ushort index,
        List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings, List<(int Srdo, byte Direction, string Raw)> pendingSrdoCreates)
    {
        int n = index - SrdoRecords.CommunicationBase;
        if (n > srdoCount) return 0; // cannot happen: srdoCount covers every declared record
        int loaded = 0;
        var described = new Dictionary<byte, DescribedEntry>();
        foreach (var entry in entries) described[entry.Subindex] = entry;
        foreach (byte sub in new byte[] { 1, 2, 3, 5, 6 })
        {
            if (!described.TryGetValue(sub, out var entry))
            {
                findings.Add(new DeviceDescriptionFinding(index, sub, DeviceDescriptionOutcome.SuppliedDefault,
                    "CiA DSP 304 §8.4.2.2 makes this sub-index mandatory; the node keeps its default"));
                continue;
            }
            if (!od.TryGet(index, sub, out var current)) continue;
            od.Declare(index, sub, current.DataType, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
            loaded++;
        }
        // Sub-index 4 is the constant 254: a description that says so promises nothing the node does not keep.
        foreach (var entry in entries.Where(e => e.Subindex is > 6 or 4 && e.Subindex != 0
                     && !(e.Subindex == 4 && ParseUnsigned(nodeId, e, out _) == SrdoRecords.TransmissionType)))
            findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                entry.Subindex == 4 ? "the transmission type is the constant 254 (CiA DSP 304 §8.4.2.2)" : "no such sub-index in an SRDO communication parameter record", entry.Value));
        // Values with the SRDO deleted: times first, then the ids (COB-ID 1 before COB-ID 2 — sub6 is validated against sub5).
        od.WriteUnsigned(index, 0x01, 0);
        foreach (byte sub in new byte[] { 2, 3, 5, 6 })
        {
            if (!described.TryGetValue(sub, out var entry) || !od.TryGet(index, sub, out var current)) continue;
            ApplyManagedValue(od, nodeId, index, sub, current.DataType, entry, findings);
        }
        if (described.TryGetValue(1, out var direction) && !string.IsNullOrEmpty(direction.Value))
        {
            var value = ParseUnsigned(nodeId, direction, out var raw);
            if (value is null)
                findings.Add(new DeviceDescriptionFinding(index, 0x01, DeviceDescriptionOutcome.Corrected, "the direction could not be read as UNSIGNED8; the SRDO stays deleted", raw));
            else if (value.Value > byte.MaxValue)
                findings.Add(new DeviceDescriptionFinding(index, 0x01, DeviceDescriptionOutcome.Corrected, "the direction does not fit UNSIGNED8; the SRDO stays deleted", raw));
            else if (value.Value != 0)
                pendingSrdoCreates.Add((n, (byte)value.Value, raw ?? ""));
        }
        return loaded;
    }

    /// <summary>1381h–13C0h: the entries go in with the SRDO deleted and the count at 0, then the
    /// count (CiA DSP 304 §8.4.2.2: plain and inverted object alternate; at most 16 sub-indices here,
    /// byte-aligned entries in 8 bytes, where the specification allows 2, 4–128).</summary>
    private static int ApplySrdoMappingRecord(ObjectDictionary od, byte nodeId, ushort index, List<DescribedEntry> entries,
        List<DeviceDescriptionFinding> findings, HashSet<ushort> failedMappings)
    {
        int n = index - SrdoRecords.MappingBase;
        // The communication record exists: records 1..13FFh:00 always do (§8.4.2.2), whether the
        // description declares them or not.
        int loaded = 0;
        var byIndex = entries.ToDictionary(e => e.Subindex);
        foreach (var entry in entries)
        {
            if (entry.Subindex > SrdoRecords.MappingSubindices)
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                    $"a byte-aligned SRDO mapping holds at most {SrdoMapping.MaxEntries} objects (16 sub-indices); this sub-index is not created", entry.Value));
                continue;
            }
            if (!od.TryGet(index, entry.Subindex, out var current)) continue;
            od.Declare(index, entry.Subindex, current.DataType, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
            loaded++;
        }
        od.WriteUnsigned(SrdoRecords.CommIndex(n), 0x01, 0); // the mapping is written with the SRDO deleted
        uint count = 0;
        bool failed = false;
        if (byIndex.TryGetValue(0, out var sub0) && !string.IsNullOrEmpty(sub0.Value))
        {
            if (ParseUnsigned(nodeId, sub0, out _) is { } parsed) count = parsed;
            else { findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected, "the mapping count could not be read as UNSIGNED8; the mapping stays disabled", sub0.Value)); failed = true; }
        }
        od.WriteUnsigned(index, 0x00, 0);
        for (byte s = 1; s <= Math.Min(count, (uint)SrdoRecords.MappingSubindices); s++)
        {
            if (!byIndex.TryGetValue(s, out var entry) || string.IsNullOrEmpty(entry.Value)) continue;
            var value = ParseUnsigned(nodeId, entry, out var raw);
            if (value is null) { findings.Add(new DeviceDescriptionFinding(index, s, DeviceDescriptionOutcome.Corrected, "the mapping entry could not be read as UNSIGNED32; the slot stays empty and the mapping stays disabled", raw)); failed = true; continue; }
            if (!od.TryWriteRaw(index, s, ObjectDictionary.EncodeU32(value.Value), out var abort))
            {
                // 0604 0041h covers several rules: the finding names the one the validator applied.
                string why = SrdoMappingEntryRefusal(od, value.Value, SrdoDirection.None) is { } refusal ? $" ({refusal.Reason})" : "";
                findings.Add(new DeviceDescriptionFinding(index, s, DeviceDescriptionOutcome.Corrected, $"the mapping entry was rejected{why}; the slot stays empty and the mapping stays disabled", raw, abort));
                failed = true;
            }
        }
        // The count is read as UNSIGNED32 and stored as UNSIGNED8: above 16 it is refused here,
        // before the cast could turn 0x104 into 4 (at most 16 sub-indices here: byte-aligned entries in
        // 8 bytes; §8.4.2.2 allows 2, 4–128).
        if (count > SrdoRecords.MappingSubindices)
        {
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                $"an SRDO mapping has at most {SrdoRecords.MappingSubindices} sub-indices (byte-aligned entries in 8 bytes; CiA DSP 304 §8.4.2.2 allows 2, 4–128); the mapping stays disabled", sub0.Value));
            failed = true;
        }
        if (!failed && count > 0 && !od.TryWriteRaw(index, 0x00, new[] { (byte)count }, out var countAbort))
        {
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected, "the mapping count was rejected; the mapping stays disabled", sub0.Value, countAbort));
            failed = true;
        }
        if (failed) failedMappings.Add(index);
        return loaded;
    }

    /// <summary>13FFh: one UNSIGNED16 signature per SRDO. Sub-index 00h stays the node's SRDO count;
    /// a sub-index beyond it cannot be an entry of this array.</summary>
    private int ApplySafetyChecksumArray(List<DescribedEntry> entries, List<DeviceDescriptionFinding> findings)
    {
        int loaded = 0;
        foreach (var entry in entries)
        {
            if (entry.Subindex == 0 || entry.Subindex > _srdoCount)
            {
                if (entry.Subindex != 0)
                    findings.Add(new DeviceDescriptionFinding(Co.SrdoChecksum, entry.Subindex, DeviceDescriptionOutcome.Omitted, $"the node holds {_srdoCount} SRDO checksum(s)", entry.Value));
                continue;
            }
            if (!_od.TryGet(Co.SrdoChecksum, entry.Subindex, out var current)) continue;
            _od.Declare(Co.SrdoChecksum, entry.Subindex, current.DataType, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
            loaded++;
            ApplyManagedValue(Co.SrdoChecksum, entry.Subindex, current.DataType, entry, findings);
        }
        return loaded;
    }

    private int ApplyPdoMappingRecord(ushort index, List<DescribedEntry> entries,
        List<DeviceDescriptionFinding> findings, HashSet<ushort> failedMappings)
    {
        // Allocation already includes the highest PDO declared by this description.
        // A PDO exists only with both records (objects overview, footnote *): a mapping record
        // whose communication record — or its COB-ID sub-index — the description does not
        // declare cannot form one, and the validation of a mapping write reads that COB-ID.
        // The record is not created; the finding says why (Bugbot on #135).
        var commIndex = (ushort)(index - 0x200);
        if (!_od.TryGet(commIndex, 0x01, out _))
        {
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Omitted,
                $"the description declares no COB-ID (0x{commIndex:X4}:01) for this PDO; a PDO exists only with both records, so the mapping record is not created"));
            RemoveObject(index);
            failedMappings.Add(index);
            return 0;
        }
        int loaded = 0;
        var byIndex = entries.ToDictionary(e => e.Subindex);
        foreach (var entry in entries)
        {
            if (entry.Subindex > Pdo.PdoMapping.MaxEntries)
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                    $"a PDO mapping holds at most {Pdo.PdoMapping.MaxEntries} entries; this sub-index is not created", entry.Value));
                continue;
            }
            if (!_od.TryGet(index, entry.Subindex, out var current)) continue;
            _od.Declare(index, entry.Subindex, current.DataType, MapAccess(entry.Access), current.GetRawValue(), pdoMappable: false);
            loaded++;
        }

        // The mapping itself, in the order of §7.5.2.38 steps 2 to 4 (the PDO is destroyed). A
        // value that cannot be read is a finding like a value that is rejected (Bugbot on #135):
        // an empty value is a 0, a garbled one leaves the slot empty and the mapping disabled.
        bool failed = false;
        uint count = 0;
        if (byIndex.TryGetValue(0, out var sub0) && !string.IsNullOrEmpty(sub0.Value))
        {
            if (ParseUnsigned(sub0, out _) is { } parsedCount) count = parsedCount;
            else
            {
                findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                    "the mapping count could not be read as UNSIGNED8; the mapping stays disabled", sub0.Value));
                failed = true;
            }
        }
        _od.WriteUnsigned(index, 0x00, 0);
        for (byte s = 1; s <= (count >= 0xFE ? 0 : Math.Min(count, (uint)Pdo.PdoMapping.MaxEntries)); s++)
        {
            if (!byIndex.TryGetValue(s, out var entry) || string.IsNullOrEmpty(entry.Value)) continue;
            var value = ParseUnsigned(entry, out var raw);
            if (value is null)
            {
                findings.Add(new DeviceDescriptionFinding(index, s, DeviceDescriptionOutcome.Corrected,
                    "the mapping entry could not be read as UNSIGNED32; the slot stays empty and the mapping stays disabled", raw));
                failed = true;
                continue;
            }
            if (!_od.TryWriteRaw(index, s, ObjectDictionary.EncodeU32(value.Value), out var abort))
            {
                findings.Add(new DeviceDescriptionFinding(index, s, DeviceDescriptionOutcome.Corrected,
                    "the mapping entry was rejected; the slot stays empty and the mapping stays disabled", raw, abort));
                failed = true;
            }
        }
        if (count > (uint)Pdo.PdoMapping.MaxEntries && count is not (0xFE or 0xFF))
        {
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                $"a PDO mapping holds at most {Pdo.PdoMapping.MaxEntries} entries; the mapping stays disabled", sub0.Value));
            failed = true;
        }
        if (!failed && count > 0 && !_od.TryWriteRaw(index, 0x00, new[] { (byte)count }, out var countAbort))
        {
            findings.Add(new DeviceDescriptionFinding(index, 0, DeviceDescriptionOutcome.Corrected,
                "the mapping count was rejected; the mapping stays disabled", sub0.Value, countAbort));
            failed = true;
        }
        if (failed) failedMappings.Add(index);
        return loaded;
    }

    private void ApplyManagedValue(ushort index, byte subindex, OdDataType type, DescribedEntry entry,
        List<DeviceDescriptionFinding> findings)
        => ApplyManagedValue(_od, _nodeId, index, subindex, type, entry, findings);

    private static void ApplyManagedValue(ObjectDictionary od, byte nodeId, ushort index, byte subindex, OdDataType type, DescribedEntry entry,
        List<DeviceDescriptionFinding> findings)
    {
        if (string.IsNullOrEmpty(entry.Value)) return;
        byte[]? bytes;
        try
        {
            bytes = ToBytes(type, CanOpenValueConverter.Parse(entry.Value!, TypeCode(type), nodeId));
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or NotSupportedException or ArgumentException or InvalidCastException)
        {
            findings.Add(new DeviceDescriptionFinding(index, subindex, DeviceDescriptionOutcome.Corrected,
                $"the value could not be read as {type}: {ex.Message}; the default is kept", entry.Value));
            return;
        }
        if (bytes is null) return;
        if (!od.TryWriteRaw(index, subindex, bytes, out var abort))
        {
            findings.Add(new DeviceDescriptionFinding(index, subindex, DeviceDescriptionOutcome.Corrected,
                "the value was rejected by the rule an SDO download would hit; the default is kept", entry.Value, abort));
        }
        else if (index == Co.ErrorRegister && od.ReadRaw(index, subindex) is var stored && !stored.SequenceEqual(bytes))
        {
            // ReadRaw, not TryReadRaw: nothing can remove 1001h between the write above and this read.
            // This branch runs only for the node's own dictionary, from ApplyDeviceDescription in the
            // constructor (ApplyDescribedObject → ApplyManagedVariable(index, …)): on the constructing
            // thread, before AttachApplications hands any application the host and before the node is
            // returned to anyone who could call ObjectDictionary.Remove. The static loader of a safety
            // peer's objects (LoadPeerSafetyConfiguration) applies no 1001h. Should that change, this
            // must become TryReadRaw.
            // Accepted with reserved bit 6 cleared, as every write of 1001h is (#566): the file said
            // something the node does not hold.
            findings.Add(new DeviceDescriptionFinding(index, subindex, DeviceDescriptionOutcome.Corrected,
                $"bit 6 of the error register is reserved and always 0 (CiA 301 v4.2.0 §7.5.2.2, Table 54); stored as {stored[0]:X2}h",
                entry.Value));
        }
    }

    private bool DeclareDescribedEntry(ushort index, DescribedEntry entry, List<DeviceDescriptionFinding> findings)
        => DeclareDescribedEntry(_od, _nodeId, index, entry, findings);

    private static bool DeclareDescribedEntry(ObjectDictionary od, byte nodeId, ushort index, DescribedEntry entry, List<DeviceDescriptionFinding> findings)
    {
        var type = MapType(entry.DataType);
        if (type is null)
        {
            findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Omitted,
                entry.DataType is { } code
                    ? $"data type 0x{code:X4} ({CanOpenDataType.GetName(code) ?? "unknown"}) is not one the dictionary represents"
                    : "no data type is declared", entry.Value));
            return false;
        }
        byte[] value;
        if (string.IsNullOrEmpty(entry.Value) || type == OdDataType.Domain)
        {
            value = ZeroOf(type.Value);
        }
        else
        {
            try
            {
                value = ToBytes(type.Value, CanOpenValueConverter.Parse(entry.Value!, TypeCode(type.Value), nodeId)) ?? ZeroOf(type.Value);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or NotSupportedException or ArgumentException or InvalidCastException)
            {
                findings.Add(new DeviceDescriptionFinding(index, entry.Subindex, DeviceDescriptionOutcome.Corrected,
                    $"the value could not be read as {type}: {ex.Message}; the entry starts at zero", entry.Value));
                value = ZeroOf(type.Value);
            }
        }
        // Mandatory placeholders (1000h, 1018h) are replaced; everything else in the file is new.
        od.Declare(index, entry.Subindex, type.Value, MapAccess(entry.Access), value,
            pdoMappable: entry.PdoMappable && (!IsCommunicationProfileArea(index) || IsCommunicationPdoTarget(index, entry.Subindex)));
        if (od.TryGet(index, entry.Subindex, out var declared)) declared.SrdoMappable = entry.SrdoMappable;
        return true;
    }

    // -----------------------------------------------------------------------------------------
    // Conversions.
    // -----------------------------------------------------------------------------------------

    private uint? ParseUnsigned(DescribedEntry entry, out string? raw) => ParseUnsigned(_nodeId, entry, out raw);

    private static bool IsNodeIdFormula(string? value)
        => !string.IsNullOrEmpty(value) && value!.IndexOf("$NODEID", StringComparison.OrdinalIgnoreCase) >= 0;

    private static uint? ParseUnsigned(byte nodeId, DescribedEntry entry, out string? raw)
    {
        raw = entry.Value;
        if (string.IsNullOrEmpty(entry.Value)) return null;
        try
        {
            return Convert.ToUInt32(CanOpenValueConverter.Parse(entry.Value!, CanOpenDataType.Unsigned32, nodeId), System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or NotSupportedException or ArgumentException or InvalidCastException)
        {
            return null;
        }
    }

    private static OdAccess MapAccess(AccessType access) => access switch
    {
        AccessType.WriteOnly => OdAccess.WriteOnly,
        AccessType.ReadWrite or AccessType.ReadWriteInput or AccessType.ReadWriteOutput => OdAccess.ReadWrite,
        _ => OdAccess.ReadOnly, // ro and const are the same thing on the bus
    };

    private static OdDataType? MapType(ushort? code) => code switch
    {
        CanOpenDataType.Boolean => OdDataType.Boolean,
        CanOpenDataType.Integer24 => OdDataType.Integer24,
        CanOpenDataType.Integer40 => OdDataType.Integer40,
        CanOpenDataType.Integer48 => OdDataType.Integer48,
        CanOpenDataType.Integer56 => OdDataType.Integer56,
        CanOpenDataType.Unsigned24 => OdDataType.Unsigned24,
        CanOpenDataType.Unsigned40 => OdDataType.Unsigned40,
        CanOpenDataType.Unsigned48 => OdDataType.Unsigned48,
        CanOpenDataType.Unsigned56 => OdDataType.Unsigned56,

        CanOpenDataType.Integer8 => OdDataType.Integer8,
        CanOpenDataType.Integer16 => OdDataType.Integer16,
        CanOpenDataType.Integer32 => OdDataType.Integer32,
        CanOpenDataType.Unsigned8 => OdDataType.Unsigned8,
        CanOpenDataType.Unsigned16 => OdDataType.Unsigned16,
        CanOpenDataType.Unsigned32 => OdDataType.Unsigned32,
        CanOpenDataType.Real32 => OdDataType.Real32,
        CanOpenDataType.VisibleString => OdDataType.VisibleString,
        CanOpenDataType.OctetString => OdDataType.OctetString,
        CanOpenDataType.UnicodeString => OdDataType.UnicodeString,
        CanOpenDataType.Domain => OdDataType.Domain,
        CanOpenDataType.Real64 => OdDataType.Real64,
        CanOpenDataType.Integer64 => OdDataType.Integer64,
        CanOpenDataType.Unsigned64 => OdDataType.Unsigned64,
        _ => null,
    };

    private static ushort TypeCode(OdDataType type) => (ushort)type;

    private static byte[] ZeroOf(OdDataType type)
    {
        int size = OdEntryLayout.FixedSize(type);
        return size > 0 ? new byte[size] : Array.Empty<byte>();
    }

    private static byte[]? ToBytes(OdDataType type, object value)
    {
        switch (type)
        {
            case OdDataType.Boolean: return new[] { (byte)((bool)value ? 1 : 0) };
            case OdDataType.Integer24: return LittleEndian(unchecked((ulong)Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)), 3);
            case OdDataType.Integer40: return LittleEndian(unchecked((ulong)Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)), 5);
            case OdDataType.Integer48: return LittleEndian(unchecked((ulong)Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)), 6);
            case OdDataType.Integer56: return LittleEndian(unchecked((ulong)Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)), 7);
            case OdDataType.Unsigned24: return LittleEndian(Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture), 3);
            case OdDataType.Unsigned40: return LittleEndian(Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture), 5);
            case OdDataType.Unsigned48: return LittleEndian(Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture), 6);
            case OdDataType.Unsigned56: return LittleEndian(Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture), 7);

            case OdDataType.Integer8: return new[] { unchecked((byte)(sbyte)value) };
            case OdDataType.Unsigned8: return new[] { (byte)value };
            case OdDataType.Integer16: return LittleEndian(unchecked((ulong)(short)value), 2);
            case OdDataType.Unsigned16: return LittleEndian((ushort)value, 2);
            case OdDataType.Integer32: return LittleEndian(unchecked((ulong)(int)value), 4);
            case OdDataType.Unsigned32: return LittleEndian((uint)value, 4);
            case OdDataType.Integer64: return LittleEndian(unchecked((ulong)(long)value), 8);
            case OdDataType.Unsigned64: return LittleEndian((ulong)value, 8);
            case OdDataType.Real32: return LittleEndian(BitConverter.GetBytes((float)value));
            case OdDataType.Real64: return LittleEndian(BitConverter.GetBytes((double)value));
            case OdDataType.VisibleString: return Encoding.ASCII.GetBytes((string)value);
            case OdDataType.UnicodeString: return Encoding.Unicode.GetBytes((string)value);
            case OdDataType.OctetString: return (byte[])value;
            case OdDataType.Domain: return null;
            default: return null;
        }
    }

    private static byte[] LittleEndian(ulong value, int width)
    {
        var bytes = new byte[width];
        for (int i = 0; i < width; i++) bytes[i] = (byte)(value >> (8 * i));
        return bytes;
    }

    private static byte[] LittleEndian(byte[] hostOrder)
    {
        if (!BitConverter.IsLittleEndian) Array.Reverse(hostOrder);
        return hostOrder;
    }
}
