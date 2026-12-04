using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Pro.CANopen;

/// <summary>
/// Reads the PDO configuration of another node once, so that its payloads can be split without a
/// bus access per frame (<see cref="ForeignPdoConfiguration.Decode(uint, ReadOnlySpan{byte}, IForeignPdoSink, ForeignPdoMatch)"/>).
/// The reads are those of <see cref="ObserveForeignPdoAsync"/>, plus the transmission type,
/// inhibit time and event timer of each record, in one snapshot of the peer.
/// </summary>
internal sealed partial class CanOpenNode
{
    /// <summary>See <see cref="CanOpenNodeExtensions.ReadForeignPdoConfigurationAsync"/>.</summary>
    internal async Task<ForeignPdoConfiguration> ReadForeignPdoConfigurationAsync(byte peerNodeId,
        CanOpenDeviceDescription peerDescription, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (peerDescription is null) throw new ArgumentNullException(nameof(peerDescription));
        if (peerNodeId is < CanOpenCobId.MinNodeId or > CanOpenCobId.MaxNodeId)
            throw new ArgumentOutOfRangeException(nameof(peerNodeId), peerNodeId,
                $"CANopen node-id must be in [{CanOpenCobId.MinNodeId}, {CanOpenCobId.MaxNodeId}].");

        var configuration = await InForeignPdoSnapshotAsync(peerNodeId,
            upload => ReadForeignPdoConfigurationCoreAsync(peerNodeId, peerDescription, upload, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        // The read only returns its result, so the last check comes after its last upload (FR-CO-081).
        ThrowIfEnded(cancellationToken);
        return configuration;
    }

    private static async Task<ForeignPdoConfiguration> ReadForeignPdoConfigurationCoreAsync(byte peerNodeId,
        CanOpenDeviceDescription description, LiveUpload upload, CancellationToken cancellationToken)
    {
        int count = Math.Max(4, DescribedPdoCount(description));
        var records = new List<ForeignPdoRecord>();
        foreach (var kind in new[] { ForeignPdoKind.Tpdo, ForeignPdoKind.Rpdo })
        {
            for (int n = 1; n <= count; n++)
            {
                var record = await ReadForeignPdoRecordAsync(peerNodeId, description, kind, n, upload, cancellationToken)
                    .ConfigureAwait(false);
                if (record is not null) records.Add(record);
            }
        }
        return new ForeignPdoConfiguration(peerNodeId, records);
    }

    private const string UnusableCobIdReason =
        "the COB-ID names no usable CAN-ID, so no frame can carry this PDO and its other entries were not read";

    private static async Task<ForeignPdoRecord?> ReadForeignPdoRecordAsync(byte peerNodeId,
        CanOpenDeviceDescription description, ForeignPdoKind kind, int number, LiveUpload upload,
        CancellationToken cancellationToken)
    {
        bool tpdo = kind == ForeignPdoKind.Tpdo;
        var commIndex = (ushort)((tpdo ? Co.TpdoComm : Co.RpdoComm) + number - 1);
        var pdo = new DescribedPdo(kind, number, (ushort)((tpdo ? Co.TpdoMap : Co.RpdoMap) + number - 1));

        var cobId = await ReadPdoParameterAsync(description, peerNodeId, commIndex, 0x01, upload, cancellationToken)
            .ConfigureAwait(false);
        if (cobId is null) return null;
        if (PdoFrameKeyOf(cobId.Value.Value) is null)
        {
            return new ForeignPdoRecord(kind, number, commIndex, pdo.MapIndex, cobId.Value, null, null, null,
                null, default, 0, UnusableCobIdReason);
        }
        var transmissionType = await ReadPdoParameterAsync(description, peerNodeId, commIndex, 0x02, upload, cancellationToken)
            .ConfigureAwait(false);
        var inhibitTime = tpdo
            ? await ReadPdoParameterAsync(description, peerNodeId, commIndex, 0x03, upload, cancellationToken).ConfigureAwait(false)
            : null;
        var eventTimer = await ReadPdoParameterAsync(description, peerNodeId, commIndex, 0x05, upload, cancellationToken)
            .ConfigureAwait(false);
        var mapping = await ResolveMappingAsync(peerNodeId, description, pdo, upload, cancellationToken).ConfigureAwait(false);

        return new ForeignPdoRecord(kind, number, commIndex, pdo.MapIndex, cobId.Value, transmissionType,
            inhibitTime, eventTimer, mapping.Mapping, mapping.Origin, mapping.Mode, mapping.Failure);
    }

    private static async Task<ForeignPdoParameter?> ReadPdoParameterAsync(CanOpenDeviceDescription description,
        byte peerNodeId, ushort commIndex, byte subindex, LiveUpload upload, CancellationToken cancellationToken)
    {
        int width = subindex switch
        {
            0x01 => 4,
            0x02 => 1,
            _ => 2,
        };
        byte[]? raw;
        try
        {
            raw = await upload(commIndex, subindex, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsLiveReadUnavailable(ex))
        {
            raw = null;
        }
        if (raw is not null && (subindex == 0x01 ? raw.Length >= 4 : raw.Length == width))
        {
            uint value = 0;
            for (int i = width - 1; i >= 0; i--) value = (value << 8) | raw[i];
            return new ForeignPdoParameter(value, ForeignPdoParameterOrigin.Device);
        }

        if (!TryDescribedObject(description, commIndex, out var record)) return null;
        if (!TryDescribedValue(record, subindex, out var text)) return null;
        if (ParseDescribedUnsigned(text, peerNodeId) is not { } described) return null;
        if (width < 4 && described > (1u << (8 * width)) - 1) return null;
        return new ForeignPdoParameter(described, ForeignPdoParameterOrigin.DeviceDescription);
    }

    /// <summary>The frame key of a COB-ID word whatever its bit 31 says: the 11-bit ID, or the
    /// 29-bit ID with bit 29 set; null when the word names no usable CAN-ID (CiA 301 §7.3.5).</summary>
    internal static uint? PdoFrameKeyOf(uint word) => IsUsablePdoCobIdWord(word) ? PdoFrameKey(word) : null;
}
