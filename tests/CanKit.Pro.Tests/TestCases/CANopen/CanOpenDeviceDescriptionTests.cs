using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Tests.Infrastructure;
using EdsDcfNet;
using EdsDcfNet.Exceptions;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// The device-description loader (FR-CO-025 … FR-CO-028): an EDS or DCF shapes the node's object
/// dictionary and, through it, its runtime; what the node cannot take as written is corrected in
/// the dictionary and reported. The descriptions are files under <c>Fixtures/</c>, read from disk
/// as an application would read them.
/// </summary>
public class CanOpenDeviceDescriptionTests : IClassFixture<VirtualAdapterFixture>
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);

    private const byte Device = 0x11;
    private const byte Master = 0x01;

    private static string NewSession() => VirtualAdapterFixture.NewSession("canopen-eds");

    private static ICanBus Open(string session, int channel) => VirtualAdapterFixture.Open(session, channel);

    internal static string Fixture(string name)
        => Path.Combine(AppContext.BaseDirectory, "TestCases", "CANopen", "Fixtures", name);

    private static CanOpenDeviceDescription DeviceEds() => CanOpenDeviceDescription.Load(Fixture("device.eds"));

    [Fact]
    public void DescriptionFactoriesRejectMissingModelsOrDiagnostics()
    {
        var eds = CanOpenFile.Eds.ReadStringWithDiagnostics("[DeviceInfo]");
        var dcf = CanOpenFile.Dcf.ReadStringWithDiagnostics("[DeviceInfo]");
        Assert.Throws<ArgumentNullException>("eds", () => CanOpenDeviceDescription.FromEds(null!, eds.Diagnostics));
        Assert.Throws<ArgumentNullException>("dcf", () => CanOpenDeviceDescription.FromDcf(null!, dcf.Diagnostics));
        Assert.Throws<ArgumentNullException>("diagnostics", () => CanOpenDeviceDescription.FromEds(eds.Model, null!));
        Assert.Throws<ArgumentNullException>("diagnostics", () => CanOpenDeviceDescription.FromDcf(dcf.Model, null!));
    }

    private static Task<byte[]> UploadAsync(ICanOpenNode client, ushort index, byte subindex)
    {
        PeerSdoLaboratory.Bind(client, Device);
        return client.SdoUploadAsync(Device, index, subindex).WithTimeoutAsync(ShortTimeout);
    }

    private static async Task<uint> UploadUnsignedAsync(ICanOpenNode client, ushort index, byte subindex)
    {
        var raw = await UploadAsync(client, index, subindex);
        uint value = 0;
        for (int i = raw.Length - 1; i >= 0; i--) value = (value << 8) | raw[i];
        return value;
    }

    private static Task DownloadAsync(ICanOpenNode client, ushort index, byte subindex, byte[] data)
    {
        PeerSdoLaboratory.Bind(client, Device);
        return client.SdoDownloadAsync(Device, index, subindex, data).WithTimeoutAsync(ShortTimeout);
    }

    private static byte[] U32(uint value) => new[]
    {
        (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF), (byte)((value >> 16) & 0xFF), (byte)((value >> 24) & 0xFF),
    };

    private static async Task WaitForStateAsync(ICanOpenNode node, NmtState state)
    {
        var deadline = DateTime.UtcNow + ShortTimeout;
        while (node.State != state)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Node 0x{node.NodeId:X2} did not reach {state}; it is in {node.State}.");
            await Task.Delay(5);
        }
    }

    /// <summary>Records the data frames a bus observes, per COB-ID.</summary>
    private sealed class FrameTap
    {
        private readonly object _gate = new();
        private readonly Dictionary<uint, List<byte[]>> _frames = new();
        private readonly SemaphoreSlim _arrived = new(0);

        public FrameTap(ICanBus bus)
        {
            bus.FrameObserved += (_, e) =>
            {
                var frame = e.CanFrame;
                if (frame.IsExtendedFrame || frame.IsRemoteFrame) return;
                var data = frame.Data.ToArray();
                lock (_gate)
                {
                    if (!_frames.TryGetValue((uint)frame.ID, out var list)) _frames[(uint)frame.ID] = list = new List<byte[]>();
                    list.Add(data);
                }
                _arrived.Release();
            };
        }

        public int Count(uint cobId)
        {
            lock (_gate) return _frames.TryGetValue(cobId, out var list) ? list.Count : 0;
        }

        public byte[][] Payloads(uint cobId)
        {
            lock (_gate) return _frames.TryGetValue(cobId, out var list) ? list.ToArray() : Array.Empty<byte[]>();
        }

        public async Task WaitForCountAsync(uint cobId, int count)
        {
            using var deadline = new CancellationTokenSource(ShortTimeout);
            while (Count(cobId) < count)
            {
                if (!await _arrived.WaitAsync(ShortTimeout, deadline.Token).ConfigureAwait(false))
                    throw new TimeoutException($"Only {Count(cobId)} of {count} frames arrived on 0x{cobId:X3} within {ShortTimeout}.");
            }
        }
    }

    private sealed class BootupWatch
    {
        private readonly TaskCompletionSource<bool> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _third = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _seen;

        public BootupWatch(ICanOpenNode observer, byte producer)
        {
            observer.HeartbeatReceived += (_, e) =>
            {
                if (e.ProducerNodeId != producer || e.State != NmtState.Initializing) return;
                switch (Interlocked.Increment(ref _seen))
                {
                    case 1: _first.TrySetResult(true); break;
                    case 2: _second.TrySetResult(true); break;
                    case 3: _third.TrySetResult(true); break;
                }
            };
        }

        public Task First => _first.Task.WithTimeoutAsync(ShortTimeout);
        public Task Second => _second.Task.WithTimeoutAsync(ShortTimeout);
        public Task Third => _third.Task.WithTimeoutAsync(ShortTimeout);
    }

    // =========================================================================================
    // FR-CO-025 — the description shapes the dictionary and, through it, the runtime.
    // =========================================================================================

    [Fact]
    public async Task A_Description_Shapes_The_Dictionary_And_The_Runtime()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2);
        var tap = new FrameTap(busC);
        using var master = CanOpen.OpenNode(busA, Master);
        using var device = CanOpen.OpenNode(busB, Device, DeviceEds());
        var od = device.ObjectDictionary;

        var report = device.DeviceDescription!;
        report.Should().NotBeNull();
        report.IsExact.Should().BeTrue("every entry of device.eds is one the node implements as written:\n"
            + string.Join("\n", report.Findings.Select(f => f.ToString())));
        report.NodeId.Should().Be(Device);
        report.EntriesLoaded.Should().BeGreaterThan(20);

        // Mandatory and identity objects carry the file's values, not the placeholders.
        od.ReadUnsigned(0x1000, 0x00).Should().Be(0x00030191u);
        od.ReadUnsigned(0x1018, 0x00).Should().Be(4u);
        od.ReadUnsigned(0x1018, 0x01).Should().Be(0x100u);
        od.ReadUnsigned(0x1018, 0x04).Should().Be(0x2Au);

        // Application objects: type, access, mappability and value from the file.
        od.TryGet(0x2000, 0x00, out var processValue).Should().BeTrue();
        processValue.DataType.Should().Be(OdDataType.Unsigned16);
        processValue.Access.Should().Be(OdAccess.ReadWrite);
        processValue.PdoMappable.Should().BeTrue("PDOMapping=1");
        od.ReadUnsigned(0x2000, 0x00).Should().Be(0x1234u);
        od.TryGet(0x2002, 0x00, out var label).Should().BeTrue();
        label.DataType.Should().Be(OdDataType.VisibleString);
        label.Access.Should().Be(OdAccess.ReadOnly);
        label.PdoMappable.Should().BeFalse("PDOMapping=0");
        Encoding.ASCII.GetString(od.ReadRaw(0x2002, 0x00)).Should().Be("abc");
        Encoding.ASCII.GetString(od.ReadRaw(0x1008, 0x00)).Should().Be("Test device");

        // The managed communication objects took the file's values through the validated path.
        od.ReadUnsigned(0x1005, 0x00).Should().Be(0x4000_0080u);
        od.ReadUnsigned(0x1006, 0x00).Should().Be(100_000u);
        od.ReadUnsigned(0x1014, 0x00).Should().Be(0x080u + Device, "$NODEID+0x80");
        od.ReadUnsigned(0x1016, 0x00).Should().Be(2u);
        od.ReadUnsigned(0x1016, 0x01).Should().Be(0x0012_0064u);
        od.ReadUnsigned(0x1017, 0x00).Should().Be(200u);
        od.ReadUnsigned(0x1800, 0x00).Should().Be(5u);
        od.ReadUnsigned(0x1800, 0x01).Should().Be(0x180u + Device, "$NODEID+0x180, created (bit 31 clear)");
        od.ReadUnsigned(0x1800, 0x02).Should().Be(254u);
        od.ReadUnsigned(0x1800, 0x03).Should().Be(10u);
        od.ReadUnsigned(0x1800, 0x05).Should().Be(100u);
        od.ReadUnsigned(0x1A00, 0x00).Should().Be(1u);
        od.ReadUnsigned(0x1A00, 0x01).Should().Be(0x2000_0010u);
        od.ReadUnsigned(0x1400, 0x00).Should().Be(2u);
        od.ReadUnsigned(0x1400, 0x01).Should().Be(0x200u + Device);
        od.ReadUnsigned(0x1600, 0x00).Should().Be(1u);
        od.ReadUnsigned(0x1600, 0x01).Should().Be(0x2001_0008u);
        // A PDO the file does not declare does not exist (§7.3.3).
        od.ContainsIndex(0x1801).Should().BeFalse();
        od.ContainsIndex(0x1A01).Should().BeFalse();
        od.ContainsIndex(0x1401).Should().BeFalse();
        (await Assert.ThrowsAsync<SdoAbortException>(() => UploadAsync(master, 0x1801, 0x01)))
            .AbortCode.Should().Be((uint)SdoAbortCode.ObjectDoesNotExist);

        // The runtime follows: the heartbeat producer (1017h) and the SYNC producer
        // (1005h bit 30 + 1006h) are running; the TPDO and the RPDO the file created work.
        await tap.WaitForCountAsync(CanOpenCobId.Heartbeat(Device), 3);
        await tap.WaitForCountAsync(CanOpenCobId.Sync, 2);

        var actuated = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        device.RpdoReceived += (_, e) =>
        {
            if (e.CobId == 0x200u + Device) actuated.TrySetResult(e.Payload);
        };
        await master.SendNmtCommandAsync(NmtCommand.Start, Device);
        await WaitForStateAsync(device, NmtState.Operational);

        await device.TriggerTpdoAsync(1);
        await tap.WaitForCountAsync(0x180u + Device, 1);
        tap.Payloads(0x180u + Device)[0].Should().Equal(0x34, 0x12);

        busC.Transmit(CanFrame.Classic((int)(0x200u + Device), new byte[] { 0x09 }, isExtendedFrame: false));
        await actuated.Task.WithTimeoutAsync(ShortTimeout);
        od.ReadUnsigned(0x2001, 0x00).Should().Be(9u);
    }

    // =========================================================================================
    // FR-CO-026 — what the node cannot take as written is corrected in the dictionary and reported.
    // =========================================================================================

    [Fact]
    public void Degradations_Are_Corrected_In_The_Dictionary_And_Reported()
    {
        var session = NewSession();
        using var busB = Open(session, 1);
        using var device = CanOpen.OpenNode(busB, Device, CanOpenDeviceDescription.Load(Fixture("quirky.eds")));
        var od = device.ObjectDictionary;
        var report = device.DeviceDescription!;
        report.IsExact.Should().BeFalse();

        DeviceDescriptionFinding Finding(ushort index, byte subindex)
            => report.Findings.SingleOrDefault(f => f.Index == index && f.Subindex == subindex)
               ?? throw new Xunit.Sdk.XunitException($"no finding for 0x{index:X4}:{subindex:X2}; findings:\n"
                   + string.Join("\n", report.Findings.Select(f => f.ToString())));

        // The missing identity object keeps its placeholder.
        Finding(0x1018, 0x00).Outcome.Should().Be(DeviceDescriptionOutcome.SuppliedDefault);
        od.ReadUnsigned(0x1018, 0x00).Should().Be(1u);
        od.ReadUnsigned(0x1018, 0x01).Should().Be(0u);

        // A reserved transmission type: the rule an SDO download hits, the default kept.
        var reserved = Finding(0x1800, 0x02);
        reserved.Outcome.Should().Be(DeviceDescriptionOutcome.Corrected);
        reserved.AbortCode.Should().Be(SdoAbortCode.ValueRangeExceeded);
        reserved.DescribedValue.Should().Be("0xF5");
        od.ReadUnsigned(0x1800, 0x02).Should().Be(254u);
        od.ReadUnsigned(0x1800, 0x01).Should().Be(0x180u + Device, "TPDO1 itself is created; only its transmission type was corrected");

        // Extended PDO identifiers are now implemented, and are kept as described.
        od.ReadUnsigned(0x1801, 0x01).Should().Be(0x20000281);
        report.Findings.Should().NotContain(f => f.Index == 0x1801 && f.Subindex == 1);

        // A mapping onto an object that does not exist: the mapping stays disabled, the PDO destroyed.
        Finding(0x1A02, 0x01).AbortCode.Should().Be(SdoAbortCode.ObjectDoesNotExist);
        Finding(0x1802, 0x01).Outcome.Should().Be(DeviceDescriptionOutcome.PdoDisabled);
        od.ReadUnsigned(0x1A02, 0x00).Should().Be(0u);
        (od.ReadUnsigned(0x1802, 0x01) & CanOpenCobId.InvalidBit).Should().Be(CanOpenCobId.InvalidBit);

        // The highest declared PDO raises the runtime allocation; a disabled fifth exists.
        od.ContainsIndex(0x1804).Should().BeTrue();
        od.ContainsIndex(0x1A04).Should().BeTrue();
        od.ReadUnsigned(0x1804, 1).Should().Be(0x80000181);

        // TIME: created as data, reported as behaviourless.
        Finding(0x1012, 0x00).Outcome.Should().Be(DeviceDescriptionOutcome.NotImplemented);
        od.ReadUnsigned(0x1012, 0x00).Should().Be(0x100u);

        // Native 24-bit values are represented at their exact width.
        od.ReadRaw(0x2003, 0).Should().Equal(0x56, 0x34, 0x12);
        od.TryGet(0x2003, 0, out var integer24).Should().BeTrue();
        integer24.DataType.Should().Be(OdDataType.Integer24);

        // A second consumer entry for the same producer: 0604 0043h, the slot stays unused.
        var duplicate = Finding(0x1016, 0x02);
        duplicate.Outcome.Should().Be(DeviceDescriptionOutcome.Corrected);
        duplicate.AbortCode.Should().Be(SdoAbortCode.GeneralParameterIncompatibility);
        od.ReadUnsigned(0x1016, 0x01).Should().Be(0x0012_0064u);
        od.ReadUnsigned(0x1016, 0x02).Should().Be(0u);

        // A sub-index above 7Fh: 1016h holds at most 127 entries, so it is not created and the
        // count stays what sub-index 00h announces (a larger count would be refused, and the
        // node's loops over the array count to it).
        Finding(0x1016, 0x80).Outcome.Should().Be(DeviceDescriptionOutcome.Omitted);
        od.TryGet(0x1016, 0x80, out _).Should().BeFalse();
        od.ReadUnsigned(0x1016, 0x00).Should().Be(2u);

        // 1200h is const at the default server's COB-IDs; a different described value is reported
        // and not exposed, the matching one is silently the same.
        Finding(0x1200, 0x01).Outcome.Should().Be(DeviceDescriptionOutcome.NotImplemented);
        od.ReadUnsigned(0x1200, 0x01).Should().Be(0x600u + Device);
        report.Findings.Should().NotContain(f => f.Index == 0x1200 && f.Subindex == 0x02);

        // 1010h beyond sub-index 01h: not implemented, not created.
        Finding(0x1010, 0x02).Outcome.Should().Be(DeviceDescriptionOutcome.Omitted);
        od.TryGet(0x1010, 0x02, out _).Should().BeFalse();

        // A COB-ID and a mapping entry the parser cannot read are findings like values it
        // rejects, not silence (#135 review): the PDO stays destroyed on its default COB-ID, the
        // slot stays empty and the mapping disabled.
        var unreadableCobId = Finding(0x1401, 0x01);
        unreadableCobId.Outcome.Should().Be(DeviceDescriptionOutcome.PdoDisabled);
        unreadableCobId.DescribedValue.Should().Be("notanumber");
        od.ReadUnsigned(0x1401, 0x01).Should().Be(CanOpenCobId.InvalidBit | CanOpenCobId.RpdoDefault(Device, 2));
        var unreadableEntry = Finding(0x1601, 0x01);
        unreadableEntry.Outcome.Should().Be(DeviceDescriptionOutcome.Corrected);
        unreadableEntry.DescribedValue.Should().Be("garbled");
        od.ReadUnsigned(0x1601, 0x00).Should().Be(0u);
        od.ReadUnsigned(0x1601, 0x01).Should().Be(0u);

        // A mapping record whose communication record the file does not declare cannot form a
        // PDO: it is not created and the node still opens (#135 review).
        Finding(0x1603, 0x00).Outcome.Should().Be(DeviceDescriptionOutcome.Omitted);
        od.ContainsIndex(0x1603).Should().BeFalse();
        od.ContainsIndex(0x1403).Should().BeFalse();
    }

    // FR-CO-019 / FR-CO-028 (#135 review) — without a description the node has no power-on source
    // for the placeholders 1000h/1018h and the application objects: what the application put
    // there stays across a reset — of either kind, and after a "save" too — while the
    // communication objects restore. The description is what makes them restorable.
    [Theory]
    [InlineData(NmtCommand.ResetCommunication)]
    [InlineData(NmtCommand.ResetNode)]
    public async Task Without_A_Description_A_Reset_Leaves_Placeholders_And_Application_Objects_Alone(NmtCommand reset)
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var master = CanOpen.OpenNode(busA, Master);
        var bootups = new BootupWatch(master, Device);
        using var device = CanOpen.OpenNode(busB, Device);
        var od = device.ObjectDictionary;
        od.AddU32(0x1000, 0x00, 0x0002_0191, OdAccess.ReadOnly);
        od.AddU32(0x1018, 0x02, 0x0000_1234, OdAccess.ReadOnly);
        od.AddU16(0x2000, 0x00, 0x0001);
        od.WriteUnsigned(0x1017, 0x00, 100);
        device.StoreParameters();
        od.WriteUnsigned(0x2000, 0x00, 0x0002);
        od.WriteUnsigned(0x1017, 0x00, 300);
        await bootups.First;

        await master.SendNmtCommandAsync(reset, Device);
        await bootups.Second;
        (await UploadUnsignedAsync(master, 0x1017, 0x00)).Should().Be(100u, "the communication object restores to the stored value");
        (await UploadUnsignedAsync(master, 0x1000, 0x00)).Should().Be(0x0002_0191u, "the replaced placeholder is not reset to zero");
        (await UploadUnsignedAsync(master, 0x1018, 0x02)).Should().Be(0x0000_1234u);
        (await UploadUnsignedAsync(master, 0x2000, 0x00)).Should().Be(0x0002u, "the live process value is not reverted to the stored one");
    }

    // =========================================================================================
    // FR-CO-028 — with a description the application objects have power-on values: Reset Node
    // restores them, Reset Communication restores the communication profile area only.
    // =========================================================================================

    [Fact]
    public async Task Reset_Node_Restores_Application_Objects_And_Reset_Communication_Does_Not()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var master = CanOpen.OpenNode(busA, Master);
        var bootups = new BootupWatch(master, Device);
        using var device = CanOpen.OpenNode(busB, Device, DeviceEds());
        var od = device.ObjectDictionary;
        await bootups.First;

        od.WriteUnsigned(0x2000, 0x00, 1);
        od.WriteUnsigned(0x1017, 0x00, 300);

        await master.SendNmtCommandAsync(NmtCommand.ResetCommunication, Device);
        await bootups.Second;
        (await UploadUnsignedAsync(master, 0x1017, 0x00)).Should().Be(200u, "1017h is in the communication profile area");
        (await UploadUnsignedAsync(master, 0x2000, 0x00)).Should().Be(1u, "Reset Communication leaves the application objects alone");

        await master.SendNmtCommandAsync(NmtCommand.ResetNode, Device);
        await bootups.Third;
        (await UploadUnsignedAsync(master, 0x2000, 0x00)).Should().Be(0x1234u, "Reset Node restores the described value");
    }

    // FR-CO-028: the described values are the defaults a "load" returns to — not the node's
    // built-in ones.
    [Fact]
    public async Task The_Described_Values_Are_The_Defaults_A_Load_Restores()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var master = CanOpen.OpenNode(busA, Master);
        var bootups = new BootupWatch(master, Device);
        using var device = CanOpen.OpenNode(busB, Device, DeviceEds());
        await bootups.First;

        device.ObjectDictionary.WriteUnsigned(0x1017, 0x00, 300);
        device.StoreParameters();
        device.RestoreDefaultParameters();
        await master.SendNmtCommandAsync(NmtCommand.ResetCommunication, Device);
        await bootups.Second;

        (await UploadUnsignedAsync(master, 0x1017, 0x00)).Should().Be(200u, "the file's value, not the built-in 0");
    }

    // =========================================================================================
    // FR-CO-027 — the description's access rights govern the bus: records it declares rw are
    // writable by a master without the WritableCommunicationParameters option.
    // =========================================================================================

    [Fact]
    public async Task A_Master_May_Write_The_Pdo_Records_The_Description_Declares_Writable()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var master = CanOpen.OpenNode(busA, Master);
        using var device = CanOpen.OpenNode(busB, Device, DeviceEds());
        device.Options.WritableCommunicationParameters.Should().BeFalse("the file decides, not the option");

        await DownloadAsync(master, 0x1800, 0x01, U32(CanOpenCobId.InvalidBit | (0x180u + Device)));
        await DownloadAsync(master, 0x1A00, 0x00, new byte[] { 0x00 });
        await DownloadAsync(master, 0x1A00, 0x01, U32(0x2001_0008u));
        await DownloadAsync(master, 0x1A00, 0x00, new byte[] { 0x01 });
        await DownloadAsync(master, 0x1800, 0x01, U32(0x180u + Device));
        (await UploadUnsignedAsync(master, 0x1A00, 0x01)).Should().Be(0x2001_0008u);

        // What the file declares read-only stays read-only: 2002h.
        (await Assert.ThrowsAsync<SdoAbortException>(() => DownloadAsync(master, 0x2002, 0x00, new byte[] { 0x41 })))
            .AbortCode.Should().Be((uint)SdoAbortCode.AttemptWriteReadOnly);
    }

    /// <summary>
    /// #342: <c>quirky.eds</c> declares <c>[1801]</c> with sub-indices 0–2 only — CiA 301
    /// Table 71 makes the inhibit time (03h) and the event timer (05h) optional, and the loader
    /// removes what the file does not declare. <c>ConfigureTpdo(2)</c> used to write both
    /// unconditionally and die mid-sequence with a <see cref="KeyNotFoundException"/>, after
    /// step 1 had destroyed the PDO.
    /// </summary>
    [Fact]
    public void ConfigureTpdo_Tolerates_A_Described_Record_Without_Inhibit_Time_Or_Event_Timer()
    {
        var session = NewSession();
        using var busB = Open(session, 1);
        using var device = CanOpen.OpenNode(busB, Device, CanOpenDeviceDescription.Load(Fixture("quirky.eds")));
        var od = device.ObjectDictionary;
        od.TryGet(0x1801, 0x03, out _).Should().BeFalse("the fixture declares no inhibit time");
        od.TryGet(0x1801, 0x05, out _).Should().BeFalse("the fixture declares no event timer");

        device.ConfigureTpdo(2, new PdoMapping().Add(0x2000, 0, 16));

        od.ReadUnsigned(0x1801, 0x01).Should().Be(CanOpenCobId.TpdoDefault(Device, 2), "the PDO is created again on the default COB-ID");
        od.ReadUnsigned(0x1801, 0x02).Should().Be(0xFEu);
        od.ReadUnsigned(0x1A01, 0x00).Should().Be(1u);
        od.ReadUnsigned(0x1A01, 0x01).Should().Be(0x2000_0010u);
        od.TryGet(0x1801, 0x03, out _).Should().BeFalse("configuring does not re-create what the file omits");
        od.TryGet(0x1801, 0x05, out _).Should().BeFalse();
    }

    /// <summary>
    /// #342: a value that needs an absent optional sub-index is refused with the documented
    /// <see cref="ArgumentException"/> before step 1 — the record is left exactly as the file
    /// shaped it, not destroyed with half a new configuration in it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfigureTpdo_Refuses_A_Value_For_An_Optional_Sub_Index_The_Description_Omits(bool inhibit)
    {
        var session = NewSession();
        using var busB = Open(session, 1);
        using var device = CanOpen.OpenNode(busB, Device, CanOpenDeviceDescription.Load(Fixture("quirky.eds")));
        var od = device.ObjectDictionary;
        uint cobIdBefore = od.ReadUnsigned(0x1801, 0x01);
        (cobIdBefore & CanOpenCobId.InvalidBit).Should().Be(0u, "the fixture creates TPDO2");

        var mapping = new PdoMapping().Add(0x2000, 0, 16);
        var ex = Assert.Throws<ArgumentException>(() =>
        {
            if (inhibit) device.ConfigureTpdo(2, mapping, inhibitTime: TimeSpan.FromMilliseconds(1));
            else device.ConfigureTpdo(2, mapping, TpdoTransmission.EventTimer, eventTimerInterval: TimeSpan.FromMilliseconds(10));
        });
        ex.Message.Should().Contain(inhibit ? "inhibit time" : "event timer");

        od.ReadUnsigned(0x1801, 0x01).Should().Be(cobIdBefore, "nothing was written: the PDO still exists on its described COB-ID");
        od.ReadUnsigned(0x1A01, 0x00).Should().Be(0u);
    }

    /// <summary>
    /// #342 (related): <c>quirky.eds</c> declares no <c>[1803]</c>, so the loader removes TPDO4's
    /// records (CiA 301 §7.3.3). Configuring it is the documented <see cref="ArgumentException"/>,
    /// not a <see cref="KeyNotFoundException"/> from the dictionary.
    /// </summary>
    [Fact]
    public void ConfigureTpdo_On_A_Pdo_The_Description_Does_Not_Declare_Is_An_ArgumentException()
    {
        var session = NewSession();
        using var busB = Open(session, 1);
        using var device = CanOpen.OpenNode(busB, Device, CanOpenDeviceDescription.Load(Fixture("quirky.eds")));
        device.ObjectDictionary.ContainsIndex(0x1803).Should().BeFalse("the fixture does not declare TPDO4");

        var ex = Assert.Throws<ArgumentException>(() => device.ConfigureTpdo(4, new PdoMapping().Add(0x2000, 0, 16), cobId: 0x381));
        ex.Message.Should().Contain("not declared");
    }

    /// <summary>
    /// #358 (test gap): a PDO communication record whose sub-index 00h disagrees with the
    /// sub-indices the file lists. <c>quirky.eds</c> declares <c>[1801]</c> with sub-indices 0–2;
    /// here its sub-index 00h claims 1 (fewer) or 5 (more). The node's <c>1801h:00</c> is the
    /// highest sub-index it actually implements from the file, 02h, whatever the file wrote there.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void A_Comm_Record_Sub_Index_00h_Is_The_Highest_Sub_Index_The_File_Lists(int claimed)
    {
        string text = File.ReadAllText(Fixture("quirky.eds"));
        int section = text.IndexOf("[1801sub0]", StringComparison.Ordinal);
        int value = text.IndexOf("DefaultValue=2", section, StringComparison.Ordinal);
        section.Should().BeGreaterThan(0);
        value.Should().BeLessThan(text.IndexOf("[1801sub1]", StringComparison.Ordinal), "the value belongs to [1801sub0]");
        string edited = text.Substring(0, value) + $"DefaultValue={claimed}" + text.Substring(value + "DefaultValue=2".Length);

        var session = NewSession();
        using var busB = Open(session, 1);
        using var device = CanOpen.OpenNode(busB, Device, CanOpenDeviceDescription.ParseEds(edited));
        var od = device.ObjectDictionary;

        od.ReadUnsigned(0x1801, 0x00).Should().Be(2u);
        od.TryGet(0x1801, 0x02, out _).Should().BeTrue("the file lists sub-index 02h");
        od.TryGet(0x1801, 0x03, out _).Should().BeFalse("nothing the file does not list is created, whatever sub-index 00h claims");
    }

    // =========================================================================================
    // FR-CO-025 — a DCF is a commissioned device: its NodeID is the node's, its ParameterValue
    // overrides the DefaultValue of the EDS it was made from.
    // =========================================================================================

    [Fact]
    public void A_Dcf_Supplies_The_NodeId_And_Its_Parameter_Values()
    {
        var dcf = CanOpenDeviceDescription.Load(Fixture("device.dcf"));
        dcf.IsConfigurationFile.Should().BeTrue();
        dcf.NodeId.Should().Be(5);

        var session = NewSession();
        using var busB = Open(session, 1);
        using var device = CanOpen.OpenNode(busB, dcf);
        device.NodeId.Should().Be(5);
        device.DeviceDescription!.NodeId.Should().Be(5);
        device.ObjectDictionary.ReadUnsigned(0x2000, 0x00).Should().Be(0x0777u, "ParameterValue takes precedence over DefaultValue");
        device.ObjectDictionary.ReadUnsigned(0x1800, 0x01).Should().Be(0x185u, "$NODEID resolved to the commissioned node-id");
        device.ObjectDictionary.ReadUnsigned(0x1014, 0x00).Should().Be(0x085u);

        Action edsWithoutNodeId = () => CanOpen.OpenNode(busB, DeviceEds());
        edsWithoutNodeId.Should().Throw<ArgumentException>("an EDS describes a device type and carries no node-id");
    }

    [Fact]
    public void Load_And_Parse_Read_A_Description_And_Record_The_Parsers_Diagnostics()
    {
        var eds = CanOpenDeviceDescription.Load(Fixture("device.eds"));
        eds.Eds.Should().NotBeNull();
        eds.Dcf.Should().BeNull();
        eds.IsConfigurationFile.Should().BeFalse();
        eds.NodeId.Should().BeNull();
        eds.DeviceInfo.VendorNumber.Should().Be(0x100u);
        eds.ParseDiagnostics.Should().BeEmpty("device.eds is a clean file");

        var parsed = CanOpenDeviceDescription.ParseEds(File.ReadAllText(Fixture("device.eds")));
        parsed.Objects.Objects.Keys.Should().BeEquivalentTo(eds.Objects.Objects.Keys);

        var dcf = CanOpenDeviceDescription.ParseDcf(File.ReadAllText(Fixture("device.dcf")));
        dcf.Dcf.Should().NotBeNull();
        dcf.NodeId.Should().Be(5);
    }

    // Only the $NODEID failure is wrapped: a NotSupportedException from elsewhere in the read,
    // such as opening a file by an unsupported path syntax, keeps its type.
    [Fact]
    public void An_Unrelated_NotSupportedException_Is_Not_Turned_Into_A_Parse_Failure()
    {
        FluentActions.Invoking(() => CanOpenDeviceDescription.Read<int>(
                () => throw new NotSupportedException("The given path's format is not supported.")))
            .Should().Throw<NotSupportedException>();
    }

    // Null content is the caller's error, reported before the parser is reached and not folded
    // into the parse failure below (#220).
    [Fact]
    public void Null_Input_Is_An_ArgumentNullException_On_Every_Way_In()
    {
        FluentActions.Invoking(() => CanOpenDeviceDescription.ParseEds(null!))
            .Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => CanOpenDeviceDescription.ParseDcf(null!))
            .Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => CanOpenDeviceDescription.Load(null!))
            .Should().Throw<ArgumentNullException>();
    }

    // EdsDcfNet 1.15 no longer throws for a $NODEID formula in an integer header entry on a
    // lenient read (eds-dcf-net#610): the model comes back and the formula is a diagnostic.
    // Strict parsing still throws EdsParseException. The cause is the NotSupportedException from
    // eds-dcf-net#577 (there is no node ID to evaluate the formula with); the reader keeps that
    // as an inner exception (#220). Covered on every way in: EDS and DCF, content and file. The
    // rows also cover the forms around it: the bare name, an offset, and a dangling "+" the
    // standard's grammar does not allow.
    [Theory]
    [InlineData("$NODEID", false)]
    [InlineData("$NODEID+0x10", false)]
    [InlineData("$NODEID+", false)]
    [InlineData("$NODEID+0x10", true)]
    public void A_NodeId_Formula_In_An_Integer_Header_Entry_Is_Reported_As_A_Parse_Failure(string vendorNumber, bool isDcf)
    {
        var text = Regex.Replace(File.ReadAllText(Fixture(isDcf ? "device.dcf" : "device.eds")),
            "(?m)^VendorNumber=.*$", "VendorNumber=" + vendorNumber);
        text.Should().Contain("VendorNumber=" + vendorNumber, "the replacement must have taken effect");

        var strict = new CanOpenFileOptions { StrictParsing = true };
        Action parse = () => _ = isDcf
            ? CanOpenDeviceDescription.ParseDcf(text, strict)
            : CanOpenDeviceDescription.ParseEds(text, strict);
        var thrown = parse.Should().Throw<EdsParseException>().Which;
        thrown.Message.Should().Contain("$NODEID");
        OriginalNodeIdFailure(thrown).Should().BeOfType<NotSupportedException>("the original is kept");

        var path = Path.GetTempPath() + Guid.NewGuid().ToString("N") + (isDcf ? ".dcf" : ".eds");
        File.WriteAllText(path, text);
        try
        {
            Action load = () => _ = CanOpenDeviceDescription.Load(path, strict);
            var loaded = load.Should().Throw<EdsParseException>().Which;
            OriginalNodeIdFailure(loaded).Should().BeOfType<NotSupportedException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    // EdsDcfNet wraps the NotSupportedException in EdsParseException before it attaches the
    // section and the diagnostic code, so the original is not the immediate InnerException.
    private static Exception? OriginalNodeIdFailure(Exception thrown)
    {
        Exception? cause = thrown;
        while (cause is not null && cause is not NotSupportedException)
            cause = cause.InnerException;
        return cause;
    }
}
