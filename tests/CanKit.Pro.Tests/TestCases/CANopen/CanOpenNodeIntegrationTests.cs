using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// Virtual-loopback integration tests for the CiA 301 MVP implementation in
/// <c>CanKit.Pro.CANopen</c> (SRS FR-CO-001..012). Two nodes attach to the same Virtual bus so
/// they can exchange NMT / SDO / PDO / SYNC / EMCY / heartbeat traffic exactly like on a real
/// bus, without any hardware.
/// </summary>
public class CanOpenNodeIntegrationTests : IClassFixture<VirtualAdapterFixture>
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);

    private static string NewSession() => $"canopen-{Guid.NewGuid():N}";

    private static ICanBus Open(string session, int channel) => CanBus.Open(
        $"virtual://{session}/{channel}",
        cfg => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(VirtualAdapterFixture.Bitrate));

    // The barrier for "the NMT Start each node was just sent has been dequeued off its bus and
    // applied by ApplyNmtTransition": ICanOpenNode.State round-trips through the node's actor
    // (CanOpenNode.State getter posts to the actor and returns what it reads there), so polling
    // it cannot observe a state the actor has not actually reached yet. It replaces a fixed
    // Task.Delay that only ever guessed how long the dequeue-and-apply hop would take.
    private static async Task WaitUntilOperationalAsync(params ICanOpenNode[] nodes)
    {
        var deadline = DateTime.UtcNow + ShortTimeout;
        while (true)
        {
            if (nodes.All(node => node.State == NmtState.Operational)) return;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Node(s) did not reach Operational within {ShortTimeout}.");
            await Task.Delay(5);
        }
    }

    /// <summary>
    /// Counts the boot-up frames (<c>00h</c> on <c>700h + producer</c>) one node sees from another.
    /// A node sends one when it is opened and one on every NMT reset; a test that waits for the
    /// reset's boot-up first consumes the opening one, so the two cannot be confused. The observer
    /// must be opened before the producer so that the first one is guaranteed to be seen.
    /// </summary>
    private sealed class BootupWatch
    {
        private readonly TaskCompletionSource<bool> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
                }
            };
        }

        public Task First => _first.Task.WithTimeoutAsync(ShortTimeout);

        public Task Second => _second.Task.WithTimeoutAsync(ShortTimeout);
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-002 — SDO expedited upload/download over two nodes on the same virtual bus.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Sdo_Expedited_Upload_ReturnsServerOdValue()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        slave.ObjectDictionary.AddU32(0x1000, 0x00, 0x00030191u, OdAccess.ReadOnly);

        var raw = await master.SdoUploadAsync(serverNodeId: 0x11, index: 0x1000, subindex: 0x00)
            .WithTimeoutAsync(ShortTimeout);

        raw.Should().Equal(0x91, 0x01, 0x03, 0x00); // little-endian U32
    }

    // The removed Expedited (1) and Segmented (2) members left their numeric values behind. An
    // assembly still compiled against 1.2.x supplies those literals, and so would a caller
    // following an out-of-date migration note. Both entry points route "not Block" to the classic
    // client, so such a value used to pick a transport silently — the wrong failure for an
    // argument that can only arrive from a bug. It must throw instead.
    [Theory]
    [InlineData(1)]   // the value Expedited carried in 1.2.x
    [InlineData(2)]   // the value Segmented carried in 1.2.x
    [InlineData(99)]  // never defined at all
    public void Sdo_Transfer_With_An_Undefined_Mode_Throws_Rather_Than_Picking_A_Transport(int rawMode)
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);

        var mode = (SdoTransferMode)rawMode;

        // Deliberately Action rather than the async overload: the rejection must happen
        // synchronously, before a Task is handed back, so it cannot be missed by a caller that
        // never awaits.
        Action upload = () => _ = master.SdoUploadAsync(serverNodeId: 0x11, index: 0x1000,
            subindex: 0x00, mode);
        Action download = () => _ = master.SdoDownloadAsync(serverNodeId: 0x11, index: 0x2000,
            subindex: 0x00, new byte[] { 0x01 }, mode);

        upload.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("mode");
        download.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("mode");
    }

    [Fact]
    public async Task Sdo_Expedited_Download_UpdatesServerOd()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        slave.ObjectDictionary.AddU32(0x2000, 0x00, 0u);

        await master.SdoDownloadAsync(serverNodeId: 0x11, index: 0x2000, subindex: 0x00,
            new byte[] { 0x78, 0x56, 0x34, 0x12 }).WithTimeoutAsync(ShortTimeout);

        slave.ObjectDictionary.ReadUnsigned(0x2000, 0x00).Should().Be(0x12345678u);
    }

    // FR-CO-001 — SDO write into a mismatched fixed-width slot must yield the CiA 301 "length"
    // abort, not silently succeed.
    [Fact]
    public async Task Sdo_Expedited_Download_TypeMismatch_Aborts()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        slave.ObjectDictionary.AddU16(0x2001, 0x00, 0);

        var ex = await Assert.ThrowsAsync<SdoAbortException>(() =>
            master.SdoDownloadAsync(serverNodeId: 0x11, index: 0x2001, subindex: 0x00,
                new byte[] { 0x01, 0x02, 0x03, 0x04 }).WithTimeoutAsync(ShortTimeout));

        ex.AbortCode.Should().Be((uint)SdoAbortCode.LengthTooHigh);
    }

    // FR-CO-001 — SDO read of a missing entry must produce ObjectDoesNotExist, not hang.
    [Fact]
    public async Task Sdo_Upload_MissingEntry_Aborts()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        var ex = await Assert.ThrowsAsync<SdoAbortException>(() =>
            master.SdoUploadAsync(serverNodeId: 0x11, index: 0x2222, subindex: 0x00)
                .WithTimeoutAsync(ShortTimeout));

        ex.AbortCode.Should().Be((uint)SdoAbortCode.ObjectDoesNotExist);
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-003 — SDO segmented upload + download, both directions.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Sdo_Segmented_Upload_RoundTrip()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        byte[] vin = Encoding.ASCII.GetBytes("WBADT43452G296403"); // 17 bytes, > 4 → segmented
        slave.ObjectDictionary.AddDomain(0x1008, 0x00, vin, OdAccess.ReadOnly);

        var result = await master.SdoUploadAsync(serverNodeId: 0x11, index: 0x1008, subindex: 0x00)
            .WithTimeoutAsync(ShortTimeout);

        result.Should().Equal(vin);
    }

    [Fact]
    public async Task Sdo_Segmented_Download_RoundTrip()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        // Space for 20 bytes; segmented DL because payload > 4.
        slave.ObjectDictionary.AddDomain(0x2100, 0x00, new byte[20]);

        byte[] payload = Enumerable.Range(0, 20).Select(i => (byte)(0x40 + i)).ToArray();
        await master.SdoDownloadAsync(serverNodeId: 0x11, index: 0x2100, subindex: 0x00, payload)
            .WithTimeoutAsync(ShortTimeout);

        slave.ObjectDictionary.ReadRaw(0x2100, 0x00).Should().Equal(payload);
    }

    // Regression for the "expedited initiate leaves stale server session" bug: a partially
    // opened segmented download must not leak into a subsequent unrelated segmented transfer
    // after an expedited initiate has been serviced against the same SDO server. We prove
    // this two ways:
    //   1) segmented → expedited → segmented sequential transfers via the high-level client
    //      still complete correctly (happy-path smoke).
    //   2) a stray in-flight segment frame delivered *after* an expedited initiate — with a
    //      previous segmented session still nominally "open" on the server — must NOT be
    //      applied to the abandoned buffer or committed to the OD. Prior to the fix the
    //      expedited path did not clear _sdoServer, so the stale download session would still
    //      accept and commit those segment frames.
    //
    // Part (2) is observed on the wire rather than by waiting: "0x3000 is still all zeros" is
    // equally true of a server that rejected the stray segments and of one that never received
    // them, so the fixed Task.Delay this used to sit on decided which behaviour was being
    // asserted. A third bus watches the slave's SDO TX, and the test waits for the server's own
    // responses — the session ack, then one CommandSpecifierInvalid abort per stray segment.
    // That the aborts arrive is the proof the segments were delivered and refused.
    [Fact]
    public async Task Sdo_ExpeditedInitiate_ClearsStaleSegmentedServerSession()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busObserver = Open(session, 2);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        // Three OD slots on the server: two segmented-sized domains and one expedited-sized
        // U16. All three must stay individually consistent across the sequence.
        slave.ObjectDictionary.AddDomain(0x2100, 0x00, new byte[20]);
        slave.ObjectDictionary.AddU16(0x2001, 0x00, 0);
        slave.ObjectDictionary.AddDomain(0x2200, 0x00, new byte[17]);

        // --- Part (1): sequential segmented → expedited → segmented all round-trip.
        byte[] seg1 = Enumerable.Range(0, 20).Select(i => (byte)(0x40 + i)).ToArray();
        byte[] seg2 = Enumerable.Range(0, 17).Select(i => (byte)(0x80 + i)).ToArray();

        await master.SdoDownloadAsync(0x11, 0x2100, 0x00, seg1).WithTimeoutAsync(ShortTimeout);
        await master.SdoDownloadAsync(0x11, 0x2001, 0x00, new byte[] { 0x34, 0x12 })
            .WithTimeoutAsync(ShortTimeout);
        await master.SdoDownloadAsync(0x11, 0x2200, 0x00, seg2).WithTimeoutAsync(ShortTimeout);

        slave.ObjectDictionary.ReadRaw(0x2100, 0x00).Should().Equal(seg1);
        slave.ObjectDictionary.ReadUnsigned(0x2001, 0x00).Should().Be((uint)0x1234);
        slave.ObjectDictionary.ReadRaw(0x2200, 0x00).Should().Equal(seg2);

        // --- Part (2): craft a stray segmented-DL init + segment frames on the raw wire so
        // the client-side abort/timeout that master.SdoDownloadAsync always emits cannot mask
        // the stale-session leak. If the fix regresses, the two segment frames below get
        // routed to the still-open segmented session (index 0x3000) and commit the payload
        // [0xAA×7, 0xBB] to 0x3000:00. With the fix, the expedited initiate for 0x2001 that
        // ran right before clears _sdoServer, so the segment frames hit an empty session and
        // are rejected with SdoAbortCode.CommandSpecifierInvalid instead.
        slave.ObjectDictionary.AddDomain(0x3000, 0x00, new byte[8]);

        // Watch what the slave itself puts on the wire (COB-ID 0x580 + 0x11 = 0x591) from a
        // third bus, so the slave's responses are distinguishable from the master's requests.
        var sessionInstalled = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var straysRejected = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejections = new List<byte[]>();
        busObserver.FrameObserved += (_, e) =>
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame || (uint)frame.ID != 0x580u + 0x11u) return;
            var data = frame.Data.ToArray();
            if (data.Length < 8) return;

            // scs=0x60 for (0x3000, 0x00): the server acknowledged the segmented initiate, so
            // the session this test needs to be superseded is now genuinely installed.
            if (data[0] == 0x60 && data[1] == 0x00 && data[2] == 0x30 && data[3] == 0x00)
                sessionInstalled.TrySetResult(data);

            if (data[0] != 0x80) return; // not an abort
            uint code = (uint)(data[4] | (data[5] << 8) | (data[6] << 16) | (data[7] << 24));
            // Only CommandSpecifierInvalid says anything about the stray segments.
            if (code != (uint)SdoAbortCode.CommandSpecifierInvalid) return;
            lock (rejections)
            {
                rejections.Add(data);
                if (rejections.Count == 2) straysRejected.TrySetResult(null);
            }
        };

        // Segmented download initiate (cs=0x21) for 0x3000:00, declared length 8.
        var initFrame = new byte[8]
        {
            0x21,               // ccs=1 (init DL), segmented (s=1, e=0)
            0x00, 0x30, 0x00,   // index 0x3000, subindex 0x00
            0x08, 0x00, 0x00, 0x00, // little-endian declared total length = 8
        };
        busA.Transmit(CanFrame.Classic(0x600 + 0x11, initFrame, isExtendedFrame: false));

        // Wait for the server's own ack rather than a delay: the segmented session for 0x3000
        // is installed exactly when that ack goes out.
        await sessionInstalled.Task.WithTimeoutAsync(ShortTimeout);

        // Expedited SDO download to 0x2001 (an unrelated U16 slot). With the fix, this
        // supersedes the still-open 0x3000 segmented session and clears _sdoServer.
        await master.SdoDownloadAsync(0x11, 0x2001, 0x00, new byte[] { 0x78, 0x56 })
            .WithTimeoutAsync(ShortTimeout);

        // Stray segment frames for the now-orphaned 0x3000 transfer. Toggle 0 first, then
        // toggle 1 + last-segment bit.
        // cs bit layout for a download-segment frame: base 0x00, toggle bit 0x10, unused-n in
        // bits 1..3 shifted from n, and continue-bit 0x01 for "no more segments".
        // Segment 1: toggle=0, n=0 (7 bytes valid), last=false → cs=0x00, data [0xAA×7].
        var seg1Frame = new byte[8] { 0x00, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA };
        // Segment 2: toggle=1, n=6 (1 byte valid), last=true → cs = 0x10 | (6<<1) | 0x01 = 0x1D.
        var seg2Frame = new byte[8] { 0x1D, 0xBB, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        busA.Transmit(CanFrame.Classic(0x600 + 0x11, seg1Frame, isExtendedFrame: false));
        busA.Transmit(CanFrame.Classic(0x600 + 0x11, seg2Frame, isExtendedFrame: false));

        // Both segment frames reached the server and were refused as "no such transfer is
        // open". This is the load-bearing wait: without it, every assertion below would also
        // hold for a run in which the strays never arrived at all.
        await straysRejected.Task.WithTimeoutAsync(ShortTimeout);
        lock (rejections)
        {
            rejections.Should().HaveCount(2,
                "each stray segment must be individually rejected, not silently absorbed");
        }

        // Verification:
        //   * With the fix: 0x3000:00 stays untouched (all zeros) because the expedited
        //     initiate cleared the segmented session before either segment frame arrived.
        //   * Without the fix (regression): the segment frames commit [0xAA×7, 0xBB] to
        //     0x3000:00, failing this assertion.
        slave.ObjectDictionary.ReadRaw(0x3000, 0x00).Should().Equal(new byte[8]);

        // And the expedited value we wrote must still be visible.
        slave.ObjectDictionary.ReadUnsigned(0x2001, 0x00).Should().Be((uint)0x5678);
    }

    // #735: a new SDO initiate ends the previously open server session and is answered, and
    // nothing else goes on the wire (CiA 301 §7.2.4.3.2 / §7.2.4.3.5). The server used to send an
    // abort naming the superseded object first (Bugbot comment 3600499105 asked for it). The
    // one client of the SDO has only its new initiate outstanding by then and takes an abort as
    // the answer to it (§7.2.4.2.16), so a retry of the same object failed there.
    [Fact]
    public async Task Sdo_ServerSupersede_AnswersOnlyTheNewInitiate()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busObserver = Open(session, 2);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        // Server-side OD: a segmented-sized slot (to be "abandoned") plus an unrelated U16
        // slot the master will supersede it with.
        slave.ObjectDictionary.AddDomain(0x2100, 0x00, new byte[20]);
        slave.ObjectDictionary.AddU16(0x2001, 0x00, 0);

        // Observe every SDO frame the slave emits (COB-ID 0x580+0x11 = 0x591) on a third bus
        // so we can distinguish the slave's own transmits from anything the master sends.
        var slaveSdoTx = new List<byte[]>();
        var sessionInstalled = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newAckSeen = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var strayRefused = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        busObserver.FrameObserved += (_, e) =>
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame) return;
            if ((uint)frame.ID != 0x580u + 0x11u) return;
            var data = frame.Data.ToArray();
            lock (slaveSdoTx) slaveSdoTx.Add(data);
            // scs=0x60 for (0x2100, 0x00): the server acknowledged the segmented initiate, so
            // the session this test needs to be superseded is now genuinely installed.
            if (data.Length >= 4 && data[0] == 0x60 && data[1] == 0x00 && data[2] == 0x21 && data[3] == 0x00)
                sessionInstalled.TrySetResult(data);
            // scs=0x60 for (0x2001, 0x00): the answer to the superseding initiate. The observer
            // sees the slave's frames in wire order, so an abort sent first is in the list by now.
            if (data.Length >= 4 && data[0] == 0x60 && data[1] == 0x01 && data[2] == 0x20 && data[3] == 0x00)
                newAckSeen.TrySetResult(data);
            // 0504 0001h naming no object: a segment that found no session to belong to.
            if (data.Length >= 8 && data[0] == 0x80 && data[1] == 0x00 && data[2] == 0x00 && data[3] == 0x00)
                strayRefused.TrySetResult(data);
        };

        // Push a raw segmented-download initiate for 0x2100:00 onto the wire from busA so the
        // slave installs a server-side segmented session against that (index, subindex) — the
        // transfer that the next initiate supersedes (CiA 301 §7.2.4.3.2 / §7.2.4.3.5).
        var priorInit = new byte[8]
        {
            0x21,                   // ccs=1 (init download, segmented)
            0x00, 0x21, 0x00,       // index 0x2100, subindex 0x00
            0x14, 0x00, 0x00, 0x00, // declared total length = 20
        };
        busA.Transmit(CanFrame.Classic(0x600 + 0x11, priorInit, isExtendedFrame: false));

        // Wait for the server's own ack rather than a delay: the segmented session for 0x2100
        // is installed exactly when that ack goes out.
        await sessionInstalled.Task.WithTimeoutAsync(ShortTimeout);

        // Now supersede: master runs an expedited download to an unrelated (index, subindex)
        // on the same server. The slave answers that download and sends nothing else.
        await master.SdoDownloadAsync(0x11, 0x2001, 0x00, new byte[] { 0x78, 0x56 })
            .WithTimeoutAsync(ShortTimeout);
        await newAckSeen.Task.WithTimeoutAsync(ShortTimeout);
        byte[][] sent;
        lock (slaveSdoTx) sent = slaveSdoTx.ToArray();
        sent.Select(frame => frame[0]).Should().Equal(new byte[] { 0x60, 0x60 },
            "the two initiate responses, and no abort for the superseded transfer between them");
        slave.ObjectDictionary.ReadUnsigned(0x2001, 0x00).Should().Be((uint)0x5678);

        // The superseded session is gone, not merely silent: a segment of the old download
        // finds nothing to belong to and the old object keeps its value.
        busA.Transmit(CanFrame.Classic(0x600 + 0x11, new byte[] { 0x00, 1, 2, 3, 4, 5, 6, 7 }, isExtendedFrame: false));
        var refusal = await strayRefused.Task.WithTimeoutAsync(ShortTimeout);
        uint code = (uint)(refusal[4] | (refusal[5] << 8) | (refusal[6] << 16) | (refusal[7] << 24));
        code.Should().Be((uint)SdoAbortCode.CommandSpecifierInvalid);
        slave.ObjectDictionary.ReadRaw(0x2100, 0x00).Should().Equal(new byte[20]);
    }

    // Regression for Copilot 3600429177: a real ECU that strips trailing zeros (DLC < 8) from
    // an SDO server response must not leave our client hanging until its SDO timeout. The
    // client pads short SDO frames back to 8 bytes and lets SdoFrames decode them.
    [Fact]
    public async Task Sdo_ClientResponseWithShortDlc_IsAcceptedAndCompletes()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        // No slave node on busB — just a raw wire we control so we can craft a short-DLC
        // SDO server response and observe how the master's client reacts.
        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);

        // Wait for the master's own upload-init request to be on the wire, rather than guessing
        // how long that takes: COB-ID 0x600+0x11 is where the master's SDO client transmits.
        var initOnWire = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busB.FrameObserved += (_, e) =>
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame || (uint)frame.ID != 0x600u + 0x11u) return;
            initOnWire.TrySetResult(true);
        };

        // Master initiates an expedited upload from a phantom server 0x11 at (0x2500, 0x00).
        // We do NOT open a slave; instead we fake the server response on busB.
        var uploadTask = master.SdoUploadAsync(serverNodeId: 0x11, index: 0x2500, subindex: 0x00);

        await initOnWire.Task.WithTimeoutAsync(ShortTimeout);

        // Fake a 5-byte SDO expedited upload response: cs=0x4F selects size-indicated with
        // n=3 (one valid byte), followed by index (0x2500), subindex (0x00), and one payload
        // byte 0xAA. A strict "DLC must be 8" implementation would drop this and leave the
        // client waiting until its own SDO timeout fires.
        var shortResponse = new byte[] { 0x4F, 0x00, 0x25, 0x00, 0xAA };
        busB.Transmit(CanFrame.Classic(0x580 + 0x11, shortResponse, isExtendedFrame: false));

        var raw = await uploadTask.WithTimeoutAsync(ShortTimeout);
        raw.Should().Equal(0xAA);
    }

    // #500: an empty value — clearing a VISIBLE_STRING — is a legal write. The expedited
    // encoding cannot carry it (n = 4 - length cannot tell 0 bytes from 4), the segmented one
    // can, and SdoDownloadAsync used to refuse it with ArgumentException instead of sending it so.
    // Both nodes run on a clock nothing moves, so a stalled runner cannot turn the 1 s SDO
    // timeout into the failure (#92).
    [Fact]
    public async Task Sdo_EmptyDownload_Clears_A_VisibleString_On_The_Server()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = new CanOpenNode(new CanBusService(busA), 0x01, new CanOpenNodeOptions(),
            ownsService: true, timeSource: new ManualTimeSource());
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = new CanOpenNode(new CanBusService(busB), 0x11, new CanOpenNodeOptions(),
            ownsService: true, timeSource: new ManualTimeSource());
        PeerSdoLaboratory.Bind(slave, 0x11);
        slave.ObjectDictionary.AddRaw(0x2600, 0x00, OdDataType.VisibleString, Encoding.ASCII.GetBytes("abcd"));

        await master.SdoDownloadAsync(0x11, 0x2600, 0x00, ReadOnlyMemory<byte>.Empty)
            .WithTimeoutAsync(ShortTimeout);

        slave.ObjectDictionary.ReadRaw(0x2600, 0x00).Should().BeEmpty();
    }

    // Regression for Copilot 3600429187: an empty OD value must NOT be served via the
    // expedited response, because expedited cannot represent length 0 (it would decode as
    // four zero bytes on the peer). The server routes empty values through the segmented
    // path, and the client faithfully hands back Array.Empty<byte>().
    [Fact]
    public async Task Sdo_UploadOfEmptyOdValue_ReturnsEmptyArray_ViaSegmented()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        // Empty domain (0 bytes). If the server took the expedited branch, the client would
        // observe 4 zero bytes; via the segmented branch it observes an empty payload.
        slave.ObjectDictionary.AddDomain(0x2700, 0x00, Array.Empty<byte>(), OdAccess.ReadOnly);

        var raw = await master.SdoUploadAsync(serverNodeId: 0x11, index: 0x2700, subindex: 0x00)
            .WithTimeoutAsync(ShortTimeout);
        raw.Should().BeEmpty();
    }

    // Regression for PR #30 Bugbot High 3600644166: the server-side segmented-download path
    // must cap the initiator's 32-bit declared length before doing `new byte[declaredLen]`. A
    // hostile / buggy peer can otherwise coax the server into an unbounded allocation (up to
    // 4 GiB) purely by choosing the size bytes in the init frame. With the fix the server
    // replies with the CiA 301 "out of memory" abort code (0x05040005) instead of allocating.
    [Fact]
    public async Task Sdo_ServerSegmentedDownload_OverMaxTransferBytes_AbortsOutOfMemory()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        // Tight per-node cap so the test doesn't have to move megabytes to trip the limit.
        var opts = new CanOpenNodeOptions().With(maxSdoTransferBytes: 1024);
        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11, opts);
        PeerSdoLaboratory.Bind(slave, 0x11);

        // Domain slot with generous local capacity; we still expect the initiate to be aborted
        // solely because the declared *transfer* length exceeds the option cap.
        slave.ObjectDictionary.AddDomain(0x2800, 0x00, new byte[2048]);

        // Payload comfortably exceeds the cap and forces the segmented path (> 4 bytes).
        var payload = new byte[opts.MaxSdoTransferBytes + 1];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i;

        var ex = await Assert.ThrowsAsync<SdoAbortException>(() =>
            master.SdoDownloadAsync(0x11, 0x2800, 0x00, payload).WithTimeoutAsync(ShortTimeout));
        ex.AbortCode.Should().Be((uint)SdoAbortCode.OutOfMemory);
    }

    // Regression for PR #30 Bugbot High 3600644166: the client-side segmented-upload response
    // path must cap the server's 32-bit declared length before doing `new byte[declared]`. A
    // hostile / buggy server can otherwise drive the client into an unbounded allocation via
    // the segmented upload-init response's 32-bit size field. We fake such a response on the
    // raw wire (no real slave) so we can pin the declared length above the cap without also
    // having to allocate the underlying OD entry.
    [Fact]
    public async Task Sdo_ClientSegmentedUploadResponse_OverMaxTransferBytes_AbortsOutOfMemory()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        var opts = new CanOpenNodeOptions().With(maxSdoTransferBytes: 1024);
        using var master = CanOpen.OpenNode(busA, nodeId: 0x01, opts);
        PeerSdoLaboratory.Bind(master, 0x11);

        // Observe the abort the master emits on 0x600+0x11 so we can also assert the wire
        // side of the fix (the master must abort the transfer back to the peer, not silently
        // fail its own task).
        var abortSeen = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initOnWire = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busB.FrameObserved += (_, e) =>
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame) return;
            if ((uint)frame.ID != 0x600u + 0x11u) return;
            var data = frame.Data.ToArray();
            if (data.Length >= 8 && data[0] == 0x80) abortSeen.TrySetResult(data);
            else initOnWire.TrySetResult(true);
        };

        var uploadTask = master.SdoUploadAsync(serverNodeId: 0x11, index: 0x2900, subindex: 0x00);

        // Wait for the master's upload-init request to be on the wire, rather than guessing.
        await initOnWire.Task.WithTimeoutAsync(ShortTimeout);

        // Fake a segmented upload-init response: cs=0x41 (size-indicated), then (index,
        // subindex), then a little-endian 32-bit declared length way above the cap. The client
        // must abort with OutOfMemory instead of allocating that many bytes.
        uint declared = (uint)opts.MaxSdoTransferBytes + 4096u;
        var response = new byte[8]
        {
            0x41,               // scs=2 (init upload response), size-indicated
            0x00, 0x29, 0x00,   // index 0x2900, subindex 0x00
            (byte)(declared & 0xFF),
            (byte)((declared >> 8) & 0xFF),
            (byte)((declared >> 16) & 0xFF),
            (byte)((declared >> 24) & 0xFF),
        };
        busB.Transmit(CanFrame.Classic(0x580 + 0x11, response, isExtendedFrame: false));

        var ex = await Assert.ThrowsAsync<SdoAbortException>(() =>
            uploadTask.WithTimeoutAsync(ShortTimeout));
        ex.AbortCode.Should().Be((uint)SdoAbortCode.OutOfMemory);

        var abort = await abortSeen.Task.WithTimeoutAsync(ShortTimeout);
        abort[1].Should().Be((byte)0x00);
        abort[2].Should().Be((byte)0x29);
        abort[3].Should().Be((byte)0x00);
        uint wireCode = (uint)(abort[4] | (abort[5] << 8) | (abort[6] << 16) | (abort[7] << 24));
        wireCode.Should().Be((uint)SdoAbortCode.OutOfMemory);
    }

    // Regression for PR #30 Bugbot Medium 3600644170: TPDO emission used to call
    // OdEntry.GetRawValue() outside the ObjectDictionary lock, letting a concurrent WriteRaw
    // swap the backing array between the length read and the byte-copy inside GetRawValue.
    //
    //   public byte[] GetRawValue()
    //   {
    //       var copy = new byte[_value.Length];                      // read A
    //       Buffer.BlockCopy(_value, 0, copy, 0, _value.Length);     // read B + read C
    //       return copy;
    //   }
    //
    // If the reference _value is atomically swapped between read A and read C, and the two
    // snapshots have DIFFERENT lengths, either (a) the pre-swap length gets copied out of a
    // post-swap array that is too short, throwing ArgumentException from Buffer.BlockCopy, or
    // (b) the returned buffer is a stale-length slice of the fresh array. This test ping-pongs
    // the OD entry between a 4-byte and a 12-byte Domain value while firing the TPDO from a
    // separate thread, and asserts that (i) EmitTpdo never propagates an exception (no torn
    // copy crash), (ii) the actor never raises a BackgroundExceptionOccurred out of the OD
    // path, and (iii) every observed RPDO payload equals the current-length whole-value
    // pattern rather than an interleaved mix. With the fix, ObjectDictionary.TryReadRaw takes
    // the OD's internal lock so a whole-value snapshot is always returned.
    [Fact]
    public async Task Tpdo_Emission_UnderConcurrentOdWrites_NeverTears()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var producer = CanOpen.OpenNode(busA, nodeId: 0x11);
        using var consumer = CanOpen.OpenNode(busB, nodeId: 0x01);

        // Domain slot on the producer side that we will resize between iterations to force
        // GetRawValue's length-read vs. byte-read race to become observable. Mapping declares
        // 8 bytes (64 bits, MVP's mapping cap) so both patterns fit inside a single mapped
        // slot; the OD entry itself gets swapped between two DIFFERENT-length byte[] values.
        producer.ObjectDictionary.AddDomain(0x2A00, 0x00, new byte[8]);
        consumer.ObjectDictionary.AddDomain(0x2B00, 0x00, new byte[8]);

        var producerCobId = CanOpenCobId.TpdoDefault(nodeId: 0x11, pdoIndex: 1);
        producer.ConfigureTpdo(1, new PdoMapping().Add(0x2A00, 0x00, 64));
        consumer.ConfigureRpdo(1, new PdoMapping().Add(0x2B00, 0x00, 64), cobId: producerCobId);

        await consumer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x11);
        await producer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x01);
        await WaitUntilOperationalAsync(producer, consumer);

        var shortPattern = Enumerable.Repeat((byte)0xAA, 2).ToArray();  // 2 bytes
        var longPattern = Enumerable.Repeat((byte)0xBB, 8).ToArray();   // 8 bytes
        producer.ObjectDictionary.WriteRaw(0x2A00, 0x00, shortPattern);

        // Prefix layout of an untorn TPDO payload:
        //   * shortPattern in the slot -> 2 bytes 0xAA, then 6 bytes of default zero (slot's
        //     unused window is zero-filled by the payload allocation in EmitTpdo).
        //   * longPattern in the slot  -> 8 bytes 0xBB filling the whole slot.
        var expectedShortPayload = new byte[8];
        Buffer.BlockCopy(shortPattern, 0, expectedShortPayload, 0, shortPattern.Length);
        var expectedLongPayload = longPattern;

        int observedCount = 0;
        int tornCount = 0;
        consumer.RpdoReceived += (_, e) =>
        {
            if (e.CobId != producerCobId) return;
            Interlocked.Increment(ref observedCount);
            if (!e.Payload.SequenceEqual(expectedShortPayload)
                && !e.Payload.SequenceEqual(expectedLongPayload))
            {
                Interlocked.Increment(ref tornCount);
            }
        };

        int backgroundExceptions = 0;
        producer.BackgroundExceptionOccurred += (_, __) => Interlocked.Increment(ref backgroundExceptions);

        using var cts = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            var flip = false;
            while (!cts.IsCancellationRequested)
            {
                producer.ObjectDictionary.WriteRaw(0x2A00, 0x00, flip ? shortPattern : longPattern);
                flip = !flip;
            }
        });

        // Fire the TPDO from the test thread on the actor loop. With the pre-fix (unlocked)
        // GetRawValue this loop reliably surfaces the tear as either an
        // ArgumentException from Buffer.BlockCopy (short-copy from too-small source) or a
        // partially-populated payload observed on the consumer side.
        int emitCrashes = 0;
        for (int i = 0; i < 2000; i++)
        {
            try { await producer.TriggerTpdoAsync(1); }
            catch (Exception) { Interlocked.Increment(ref emitCrashes); }
        }

        // Give the RPDO event pump time to drain before we sample counts. A wall window on
        // purpose, not a flush barrier (#171): every WriteRaw above also emits a change-of-state
        // TPDO, so how many frames are still in flight is unknown, and EmitTpdo sends each one
        // through its own Task.Run, so a later TPDO can overtake an earlier one on the wire
        // (Codex on #188). Nothing that is sent can mark "everything before me has arrived".
        await Task.Delay(200);
        cts.Cancel();
        await writer;

        observedCount.Should().BeGreaterThan(0,
            "the consumer must have observed at least one TPDO frame to make the tear check meaningful");
        emitCrashes.Should().Be(0,
            "with the OD-lock fix TPDO emission never sees a mid-swap byte[] state, so BlockCopy inside GetRawValue never observes a length/array mismatch");
        backgroundExceptions.Should().Be(0,
            "the actor's background exception channel must stay silent when the tear race is closed by the OD lock");
        tornCount.Should().Be(0,
            "TPDO emission snapshots the OD value under lock, so payloads must always equal one of the two whole-value patterns");
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-007 + FR-CO-008 — NMT master command transitions the slave and the slave's next
    // heartbeat carries the new state.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Nmt_StartRemoteNode_TransitionsSlaveToOperational()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        // The state-change heartbeat belongs to the heartbeat protocol (CiA 301 §7.2.8.3.2.2): it
        // announces the transition only while 1017h is non-zero, so the slave runs the producer.
        slave.StartHeartbeatProducer(TimeSpan.FromMilliseconds(500));

        var observed = new TaskCompletionSource<NmtState>(TaskCreationOptions.RunContinuationsAsynchronously);
        master.HeartbeatReceived += (s, e) =>
        {
            if (e.ProducerNodeId == 0x11 && e.State == NmtState.Operational)
                observed.TrySetResult(e.State);
        };

        await master.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x11);
        var state = await observed.Task.WithTimeoutAsync(ShortTimeout);

        state.Should().Be(NmtState.Operational);
        slave.State.Should().Be(NmtState.Operational);
    }

    [Fact]
    public async Task Nmt_Broadcast_TransitionsAllNodes()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        using var slave1 = CanOpen.OpenNode(busB, nodeId: 0x11);
        using var slave2 = CanOpen.OpenNode(busC, nodeId: 0x12);

        await master.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0); // broadcast
        await WaitUntilOperationalAsync(slave1, slave2);
        slave1.State.Should().Be(NmtState.Operational);
        slave2.State.Should().Be(NmtState.Operational);
    }

    // FR-CO-007: Stop then EnterPre-Op state-machine coverage.
    //
    // Each transition waits for the heartbeat the slave emits to announce its new state, not for
    // a fixed 30 ms. The slave applies the command and sends that heartbeat in the same actor-loop
    // work item, so the heartbeat's arrival is proof the transition happened — whereas 30 ms was
    // only ever a guess that happened to hold on an unloaded machine, and three of them in a row
    // gave the test three chances to fail under CI load for reasons unrelated to NMT.
    [Fact]
    public async Task Nmt_StopAndPreOp_TransitionsWork()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        // The state-change heartbeat belongs to the heartbeat protocol (CiA 301 §7.2.8.3.2.2): it
        // announces the transition only while 1017h is non-zero, so the slave runs the producer.
        slave.StartHeartbeatProducer(TimeSpan.FromMilliseconds(500));

        // One handler for the whole test: each step arms the state it is waiting for. The slave
        // also emits an unsolicited boot-up heartbeat, which no step waits for and which the
        // state match therefore ignores.
        TaskCompletionSource<NmtState>? pending = null;
        NmtState expected = default;
        master.HeartbeatReceived += (_, e) =>
        {
            if (e.ProducerNodeId == 0x11 && e.State == expected) pending?.TrySetResult(e.State);
        };

        async Task CommandAndAwaitState(NmtCommand command, NmtState state)
        {
            expected = state;
            pending = new TaskCompletionSource<NmtState>(TaskCreationOptions.RunContinuationsAsynchronously);
            await master.SendNmtCommandAsync(command, targetNodeId: 0x11);
            await pending.Task.WithTimeoutAsync(ShortTimeout);
            slave.State.Should().Be(state);
        }

        await CommandAndAwaitState(NmtCommand.Start, NmtState.Operational);
        await CommandAndAwaitState(NmtCommand.Stop, NmtState.Stopped);
        await CommandAndAwaitState(NmtCommand.EnterPreOperational, NmtState.PreOperational);
    }

    // FR-CO-007: reset node causes a bootup frame (0x00 on 0x700+id) to be re-emitted.
    [Fact]
    public async Task Nmt_ResetNode_EmitsBootup()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        var bootups = new BootupWatch(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);

        // Consume the initial bootup before the reset's own, so the two cannot be confused.
        await bootups.First;

        await master.SendNmtCommandAsync(NmtCommand.ResetNode, targetNodeId: 0x11);
        await bootups.Second;
    }

    // FR-CO-007: ResetCommunication (0x82) follows the same re-init path as ResetNode —
    // bootup frame is re-emitted and the node settles in Pre-Operational.
    [Fact]
    public async Task Nmt_ResetCommunication_EmitsBootup_And_Settles_In_PreOperational()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        var bootups = new BootupWatch(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);

        await bootups.First; // consume the initial bootup

        await master.SendNmtCommandAsync(NmtCommand.ResetCommunication, targetNodeId: 0x11);
        await bootups.Second;
        // PerformNmtReset sets _state = PreOperational before it emits the boot-up frame, on the
        // slave's own actor: by the time master's HeartbeatReceived for that boot-up has fired
        // (bootups.Second), the slave has already reached PreOperational -- no further wait needed.
        slave.State.Should().Be(NmtState.PreOperational);
    }

    // FR-CO-003 (negative): a segmented download whose first segment carries the wrong
    // toggle bit must be rejected with a ToggleBitNotAlternated (0x05030000) abort.
    [Fact]
    public async Task Sdo_Segmented_Download_Wrong_Toggle_Aborts()
    {
        var session = NewSession();
        using var busB = Open(session, 1);
        using var rawBus = Open(session, 2);

        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        slave.ObjectDictionary.AddDomain(0x2100, 0x00, new byte[20]);

        var sdoTxCobId = CanOpenCobId.SdoTx(0x11);
        var initAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rawBus.FrameObserved += (_, e) =>
        {
            var frame = e.CanFrame;
            if (frame.IsExtendedFrame || (uint)frame.ID != sdoTxCobId) return;
            var data = frame.Data;
            // scs=0x60 for (0x2100, 0x00): the segmented download initiate was acknowledged, so
            // the session the wrong-toggle segment below must land against is genuinely open.
            if (data.Length >= 4 && data.Span[0] == 0x60 && data.Span[1] == 0x00 && data.Span[2] == 0x21 && data.Span[3] == 0x00)
                initAck.TrySetResult(true);
        };

        // Segmented download initiate (cs = 0x21), then the FIRST segment with the wrong
        // toggle bit (0x10 set instead of 0x00 expected).
        rawBus.Transmit(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoRx(0x11)),
            new byte[] { 0x21, 0x00, 0x21, 0x00, 0x14, 0x00, 0x00, 0x00 }));
        await initAck.Task.WithTimeoutAsync(ShortTimeout); // the init-ack, not a guess at its timing
        rawBus.Transmit(CanFrame.Classic(unchecked((int)CanOpenCobId.SdoRx(0x11)),
            new byte[] { 0x10, 1, 2, 3, 4, 5, 6, 7 }));

        using var cts = new CancellationTokenSource(ShortTimeout);
        while (true)
        {
            var frame = (await rawBus.ReceiveAsync(1, 2000, cts.Token))[0];
            try
            {
                var data = frame.CanFrame.Data;
                if ((uint)frame.CanFrame.ID != sdoTxCobId || data.Length < 8 || data.Span[0] != 0x80)
                {
                    continue;
                }
                var code = (uint)(data.Span[4] | (data.Span[5] << 8) | (data.Span[6] << 16) | (data.Span[7] << 24));
                code.Should().Be((uint)SdoAbortCode.ToggleBitNotAlternated,
                    "CiA 301 requires rejecting a segment whose toggle bit did not alternate");
                return;
            }
            finally
            {
                frame.CanFrame.Dispose();
            }
        }
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-008 — heartbeat producer + consumer timeout.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Heartbeat_Producer_Consumer_ObservesLiveNode()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);

        var seen = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);
        master.HeartbeatReceived += (s, e) =>
        {
            if (e.ProducerNodeId == 0x11) seen.TrySetResult(e.ProducerNodeId);
        };

        slave.StartHeartbeatProducer(TimeSpan.FromMilliseconds(50));
        (await seen.Task.WithTimeoutAsync(ShortTimeout)).Should().Be((byte)0x11);
    }

    [Fact]
    public async Task Heartbeat_Consumer_FiresTimeoutWhenPeerGoesSilent()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        var bootups = new BootupWatch(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);

        // Consume the initial bootup so the consumer arms cleanly.
        await bootups.First;

        var timeout = new TaskCompletionSource<HeartbeatTimeoutEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        master.HeartbeatTimeout += (s, e) =>
        {
            if (e.ProducerNodeId == 0x11) timeout.TrySetResult(e);
        };
        master.AddHeartbeatConsumer(producerNodeId: 0x11, timeout: TimeSpan.FromMilliseconds(150));
        master.HearOnce(0x11);

        // Slave never emits another heartbeat -> consumer should fire.
        var evt = await timeout.Task.WithTimeoutAsync(ShortTimeout);
        evt.Timeout.Should().Be(TimeSpan.FromMilliseconds(150));
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-010 — SYNC producer/consumer.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Sync_Producer_TriggersReceiver()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);

        int syncCount = 0;
        var enough = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        slave.SyncReceived += (s, e) =>
        {
            if (Interlocked.Increment(ref syncCount) >= 3) enough.TrySetResult(syncCount);
        };

        master.StartSyncProducer(TimeSpan.FromMilliseconds(20));
        (await enough.Task.WithTimeoutAsync(ShortTimeout)).Should().BeGreaterThanOrEqualTo(3);

        master.StopSyncProducer();
    }

    // Regression for #23, now in both echo worlds (#94). A node that produces SYNC must still
    // see its own SYNC.
    //
    // `ICanOpenNode.SyncReceived` promises delivery "either from a remote producer or from this
    // node's own producer if echo is on", and `HandleSync` is the only path that raises it and
    // emits the synchronous TPDOs — `ScheduleSyncProducerTick` only transmits. #23's default of
    // withholding echoes therefore silenced a node that is both SYNC producer and
    // synchronous-TPDO producer. Nothing caught it: `Sync_Producer_TriggersReceiver` above
    // asserts on the *remote* consumer, and the Virtual adapter does not flag its echoes, so on
    // it the gate is a no-op and the old behaviour survives by accident.
    //
    // The original pin, Sync_Producer_Still_Sees_Its_Own_Sync_On_A_Flagging_Echo_Bus, used
    // ControllableBus because that is the world where the gate can bite. The same assertion on
    // the unflagged adapter is the other row: there the echo arrives without IsEcho, which is
    // what let the bug hide in Sync_Producer_TriggersReceiver. Which world is under test is the
    // parameter.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task Sync_Producer_Still_Sees_Its_Own_Sync(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var producer = CanOpen.OpenNode(echo.Bus, nodeId: 0x01);

        int syncCount = 0;
        var enough = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.SyncReceived += (_, _) =>
        {
            if (Interlocked.Increment(ref syncCount) >= 3) enough.TrySetResult(syncCount);
        };

        producer.StartSyncProducer(TimeSpan.FromMilliseconds(20));
        (await enough.Task.WithTimeoutAsync(ShortTimeout)).Should().BeGreaterThanOrEqualTo(
            3,
            "the SYNC producer's own echo is the only path that raises SyncReceived and emits "
            + "synchronous TPDOs on the producing node");

        producer.StopSyncProducer();
    }

    // #95 -- a node must not raise its own EMCY or heartbeat as a peer's. Both echo worlds (#94),
    // because the flag the gate reads is an adapter detail and the default adapter never sets it.
    //
    // The rule is narrow on purpose, and the narrowness is the point: drop only where the COB-ID
    // identifies *us as the source* by construction -- EMCY 0x080+id, and a heartbeat data frame
    // at 0x700+id. Not SYNC or NMT, which carry no node id and which a node is documented to act
    // on from its own producer; not 0x600+id, where the id names the destination; and not an RPDO,
    // whose COB-ID the application configured explicitly and may deliberately point at our own
    // TPDO. #93 narrowed by COB-ID once already and cut off all sibling traffic doing it.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Node_Does_Not_Raise_Its_Own_Emcy_Or_Heartbeat_As_A_Peers(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = CanOpen.OpenNode(echo.Bus, nodeId: 0x01);

        var emcyProducers = new List<byte>();
        var heartbeatProducers = new List<byte>();
        var gate = new object();
        node.EmcyReceived += (_, e) => { lock (gate) emcyProducers.Add(e.Message.ProducerNodeId); };
        node.HeartbeatReceived += (_, e) => { lock (gate) heartbeatProducers.Add(e.ProducerNodeId); };

        // Ours first, the peer's second, on the one bus this node reads. Arrival order on a single
        // subscription is the barrier: once the peer's frame has been raised, ours has already
        // been through the dispatch and was either dropped or delivered.
        await node.SendEmcyAsync(errorCode: 0x8110, errorRegister: 0x01,
            manufacturerSpecific: new byte[] { 0xAA, 0xBB, 0xCC });
        node.StartHeartbeatProducer(TimeSpan.FromMilliseconds(20));

        echo.InjectPeerFrame(CanFrame.Classic(
            (int)CanOpenCobId.Emcy(0x11),
            new byte[] { 0x10, 0x81, 0x02, 0, 0, 0, 0, 0 }));
        echo.InjectPeerFrame(CanFrame.Classic(
            (int)CanOpenCobId.Heartbeat(0x12), new byte[] { (byte)NmtState.Operational }));

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (gate)
            {
                if (emcyProducers.Contains((byte)0x11) && heartbeatProducers.Contains((byte)0x12))
                    break;
            }
            await Task.Delay(5);
        }

        node.StopHeartbeatProducer();

        List<byte> emcy, heartbeats;
        lock (gate) { emcy = new List<byte>(emcyProducers); heartbeats = new List<byte>(heartbeatProducers); }

        emcy.Should().Contain((byte)0x11, "a peer's EMCY must still be delivered");
        heartbeats.Should().Contain((byte)0x12, "a peer's heartbeat must still be delivered");
        emcy.Should().NotContain((byte)0x01, "the node raised this EMCY itself");
        heartbeats.Should().NotContain((byte)0x01, "the node produced this heartbeat itself");
    }

    // #119, Codex on the heartbeat self-drop: both AddHeartbeatConsumer and
    // StartNodeGuardingConsumer accept the local node id, and on an echo bus that is a working
    // configuration -- the node's own producer feeds its own consumer. A blanket drop of
    // 0x700 + our id starves it, and the deadline fires despite the frames arriving.
    //
    // Same principle the dispatch already records for RPDOs: an explicitly configured consumer
    // outranks a guess about who sent the frame. I wrote that down and then did not apply it one
    // branch further up.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Heartbeat_Consumer_Configured_For_This_Node_Still_Gets_Fed(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = CanOpen.OpenNode(echo.Bus, nodeId: 0x01);

        var beats = new List<byte>();
        var gate = new object();
        node.HeartbeatReceived += (_, e) => { lock (gate) beats.Add(e.ProducerNodeId); };

        // The application asks, explicitly, to consume its own node's heartbeat.
        node.AddHeartbeatConsumer(producerNodeId: 0x01, timeout: TimeSpan.FromSeconds(5));
        node.StartHeartbeatProducer(TimeSpan.FromMilliseconds(20));

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (gate) { if (beats.Count(b => b == 0x01) >= 2) break; }
            await Task.Delay(5);
        }

        node.StopHeartbeatProducer();

        List<byte> snapshot;
        lock (gate) snapshot = new List<byte>(beats);
        snapshot.Should().Contain((byte)0x01,
            "a consumer registered for this node's own id was asked for on purpose; the "
            + "self-traffic guard must not starve it");
    }

    // The node-guarding half of the same finding, and the one Codex named first. On an echo bus a
    // consumer registered for this node's own id is a closed loop: the consumer's RTR comes back
    // to us, HandleNodeGuardingRtrForSelf answers, and that answer must reach
    // HandleNodeGuardingResponse. The guard dropped it, so the consumer was starved.
    //
    // What is asserted is *delivery* and content, never the deadline. The first revision also
    // asserted that NodeGuardingTimeout had not fired, and macOS CI failed on exactly that, in
    // both worlds. The quantity the host perturbs is the wall-clock distance from arming the
    // life-time deadline to the first accepted reply: two timer fires and four actor hops, each of
    // which a starved scheduler can stretch arbitrarily. Against that, guardTime 30 ms x
    // lifeTimeFactor 3 = 90 ms is not a margin, so the deadline is not measurable here and this
    // test does not gate on it (#92). Reproduced under 8 burners on 4 cores: 8 failures in 8,
    // against 2 of 2 passing unloaded.
    //
    // #43 was eating the first reply back then, halving even that budget. It is fixed now, and
    // the assertion still does not come back: 90 ms was never measurable on its own.
    //
    // Dropping it costs no evidence. The defect Codex found -- the guard swallowing the frames --
    // produces no NodeGuardingReceived at all, which the assertions below still catch; the timeout
    // was a second symptom of the same cause, measured through a clock.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_NodeGuarding_Consumer_Configured_For_This_Node_Still_Gets_Fed(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = CanOpen.OpenNode(echo.Bus, nodeId: 0x01);

        var replies = new List<(bool Toggle, NmtState State)>();
        var enough = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.NodeGuardingReceived += (_, e) =>
        {
            if (e.ProducerNodeId != 0x01) return;
            lock (replies)
            {
                replies.Add((e.Toggle, e.State));
                if (replies.Count >= 3) enough.TrySetResult(true);
            }
        };

        node.StartNodeGuardingConsumer(producerNodeId: 0x01,
            guardTime: TimeSpan.FromMilliseconds(30), lifeTimeFactor: 3);

        var settled = await Task.WhenAny(enough.Task, Task.Delay(ShortTimeout));
        node.StopNodeGuardingConsumer(0x01);

        settled.Should().BeSameAs(enough.Task,
            "a node-guarding consumer registered for this node's own id was asked for on "
            + "purpose; the self-traffic guard must not starve it");

        List<(bool Toggle, NmtState State)> snapshot;
        lock (replies) snapshot = new List<(bool, NmtState)>(replies);
        // Every accepted frame must be a guarding reply carrying the node's actual state. This
        // assertion was impossible until #43: the bootup this node sends on OpenNode shares the
        // COB-ID, carries 0x00, and was raised as a reply reporting NmtState.Initializing.
        snapshot.Should().AllSatisfy(r => r.State.Should().Be(NmtState.PreOperational),
            "a guarding reply reports the producer's current state, and the boot-up frame that "
            + "shares this COB-ID is not a reply at all");
        // HandleNodeGuardingResponse only raises an event when the toggle flips, so both values
        // appearing is evidence that separate frames went through it rather than one being
        // reported repeatedly.
        snapshot.Select(r => r.Toggle).Should().Contain(true).And.Contain(false,
            "each accepted reply alternates the toggle, so these are genuine guarding responses");
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-011 — EMCY encode + receive event.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Emcy_Send_TriggersReceiveEventOnPeer()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);

        var received = new TaskCompletionSource<EmcyMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        master.EmcyReceived += (s, e) => received.TrySetResult(e.Message);

        await slave.SendEmcyAsync(errorCode: 0x8110, errorRegister: 0x01,
            manufacturerSpecific: new byte[] { 0xAA, 0xBB, 0xCC });

        var msg = await received.Task.WithTimeoutAsync(ShortTimeout);
        msg.ProducerNodeId.Should().Be((byte)0x11);
        msg.ErrorCode.Should().Be((ushort)0x8110);
        msg.ErrorRegister.Should().Be((byte)0x01);
        msg.ManufacturerSpecific.Should().Equal(0xAA, 0xBB, 0xCC, 0x00, 0x00);
    }

    // #357 C-11: CiA 301 §7.2.7.3.1, Figure 38 lays an EMCY out over bytes 0..7. A shorter frame
    // is not padded into an EmcyReceived -- that would invent its register or manufacturer bytes --
    // but it is no longer dropped without a trace either: the first one from each producer is
    // reported on BackgroundExceptionOccurred, and further ones from that producer are not, so a
    // device that keeps sending them does not flood the report. Each channel has its own ordering
    // witness, so the test does not depend on how BackgroundExceptionOccurred is delivered
    // relative to EmcyReceived: the well-formed EMCY is the last frame on EmcyReceived, and the
    // short EMCY of a third producer sent after it is the last report, which arrives only after
    // the reports of every frame the actor handled before it.
    [Fact]
    public async Task An_Emcy_Shorter_Than_Eight_Bytes_Is_Reported_Once_Per_Producer_And_Not_Raised()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var rawBus = Open(session, 1);
        using var node = CanOpen.OpenNode(busA, nodeId: 0x01);

        var reports = new List<Exception>();
        var emergencies = new List<EmcyMessage>();
        var gate = new object();
        var witness = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportWitness = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) =>
        {
            lock (gate) reports.Add(ex);
            if (ex.Message.Contains("0x0A3", StringComparison.Ordinal)) reportWitness.TrySetResult(true);
        };
        node.EmcyReceived += (_, e) =>
        {
            lock (gate) emergencies.Add(e.Message);
            if (e.Message.ErrorCode == 0x1000) witness.TrySetResult(true);
        };

        void SendEmcy(byte producer, params byte[] data)
            => rawBus.Transmit(CanFrame.Classic(unchecked((int)CanOpenCobId.Emcy(producer)), data, isExtendedFrame: false));

        SendEmcy(0x21, 0x10, 0x81, 0x02);                         // DLC 3
        SendEmcy(0x21, 0x10, 0x81, 0x02, 0, 0, 0, 0);             // DLC 7, same producer
        SendEmcy(0x22, 0x00, 0x50);                               // DLC 2, another producer
        SendEmcy(0x21, 0x00, 0x10, 0x01, 0, 0, 0, 0, 0);          // DLC 8: the EmcyReceived witness
        SendEmcy(0x23, 0x00);                                     // DLC 1: the report witness
        await witness.Task.WithTimeoutAsync(ShortTimeout);
        await reportWitness.Task.WithTimeoutAsync(ShortTimeout);

        lock (gate)
        {
            emergencies.Should().ContainSingle("only the eight-byte frame is an EMCY to report")
                .Which.ProducerNodeId.Should().Be((byte)0x21);
            var shortEmcy = reports.Where(r => r.Message.StartsWith("EMCY on COB-ID", StringComparison.Ordinal)).ToList();
            shortEmcy.Should().HaveCount(3, "one report per producer, not one per frame");
            shortEmcy.Should().AllBeOfType<CanOpenTransportException>();
            shortEmcy[0].Message.Should().Contain("0x0A1").And.Contain("3 byte(s)");
            shortEmcy[1].Message.Should().Contain("0x0A2").And.Contain("2 byte(s)");
            shortEmcy[2].Message.Should().Contain("0x0A3").And.Contain("1 byte(s)");
        }
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-005 + FR-CO-006 — TPDO event-triggered mapping + SYNC-triggered TPDO.
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task Tpdo_EventDriven_Emits_MappedOdValues()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var producer = CanOpen.OpenNode(busA, nodeId: 0x11);
        using var consumer = CanOpen.OpenNode(busB, nodeId: 0x01);

        producer.ObjectDictionary.AddU16(0x2000, 0x00, 0xBEEF);
        producer.ObjectDictionary.AddU16(0x2000, 0x01, 0xDEAD);

        consumer.ObjectDictionary.AddU16(0x2100, 0x00, 0);
        consumer.ObjectDictionary.AddU16(0x2100, 0x01, 0);

        var producerCobId = CanOpenCobId.TpdoDefault(nodeId: 0x11, pdoIndex: 1);

        var producerMapping = new PdoMapping()
            .Add(0x2000, 0x00, 16)
            .Add(0x2000, 0x01, 16);
        producer.ConfigureTpdo(pdoIndex: 1, producerMapping);

        var consumerMapping = new PdoMapping()
            .Add(0x2100, 0x00, 16)
            .Add(0x2100, 0x01, 16);
        consumer.ConfigureRpdo(pdoIndex: 1, consumerMapping, cobId: producerCobId);

        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.RpdoReceived += (s, e) =>
        {
            if (e.CobId == producerCobId) received.TrySetResult(e.Payload);
        };

        // Bring producer and consumer into Operational — CiA 301 disables PDO outside
        // Operational on both ends (RPDO unpack gated in HandleRpdo).
        await consumer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x11);
        await producer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x01);
        await WaitUntilOperationalAsync(producer, consumer);
        await producer.TriggerTpdoAsync(1);

        var payload = await received.Task.WithTimeoutAsync(ShortTimeout);
        payload.Should().Equal(0xEF, 0xBE, 0xAD, 0xDE);

        consumer.ObjectDictionary.ReadUnsigned(0x2100, 0x00).Should().Be((uint)0xBEEF);
        consumer.ObjectDictionary.ReadUnsigned(0x2100, 0x01).Should().Be((uint)0xDEAD);
    }

    // A mapping entry that names an object the OD does not hold is rejected when the mapping is
    // written, with the abort code CiA 301 §7.5.2.38 step 3 prescribes (0602 0000h) -- through
    // ConfigureTpdo exactly as over SDO, because both are writes to the same 1A00h record. The
    // earlier behaviour (emit zeros for the missing slot) is what Bugbot 3600571636 on PR #30
    // patched around; a mapping the OD cannot serve is a configuration error, not a frame layout.
    [Fact]
    public void Tpdo_Mapping_Of_A_Missing_Object_Is_Rejected_At_Configuration()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var producer = CanOpen.OpenNode(busA, nodeId: 0x11);
        producer.ObjectDictionary.AddU16(0x2000, 0x01, 0xDEAD);

        var mapping = new PdoMapping()
            .Add(0x2000, 0x00, 16)   // absent from the producer's OD
            .Add(0x2000, 0x01, 16);

        Action configure = () => producer.ConfigureTpdo(pdoIndex: 1, mapping);

        configure.Should().Throw<ArgumentException>()
            .Which.Message.Should().Contain("06020000", "the rejection names the SDO abort code the same write would produce on the bus");
        // The PDO stays destroyed rather than half-configured (bit 31 of 1800h:01 set).
        (producer.ObjectDictionary.ReadUnsigned(0x1800, 0x01) & CanOpenCobId.InvalidBit).Should().Be(CanOpenCobId.InvalidBit);
    }

    // FR-CO-005 -- dummy mapping (CiA 301 §7.5.2.36): an entry on one of the static data types
    // 0002h..0007h occupies its bytes without an OD object behind it. The second slot must land at
    // its configured byte offset; if the offset were not advanced the payload would read
    // [0xAD, 0xDE, 0x00, 0x00].
    [Fact]
    public async Task Tpdo_DummyMapping_KeepsSubsequentSlotOffsets()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var producer = CanOpen.OpenNode(busA, nodeId: 0x11);
        using var consumer = CanOpen.OpenNode(busB, nodeId: 0x01);

        producer.ObjectDictionary.AddU16(0x2000, 0x01, 0xDEAD);
        consumer.ObjectDictionary.AddU16(0x2100, 0x00, 0);
        consumer.ObjectDictionary.AddU16(0x2100, 0x01, 0);

        var producerCobId = CanOpenCobId.TpdoDefault(nodeId: 0x11, pdoIndex: 1);
        producer.ConfigureTpdo(pdoIndex: 1, new PdoMapping()
            .Add(0x0006, 0x00, 16)   // dummy UNSIGNED16: two bytes of padding
            .Add(0x2000, 0x01, 16)); // must land at byte offset 2, not 0
        consumer.ConfigureRpdo(pdoIndex: 1, new PdoMapping()
            .Add(0x0006, 0x00, 16)   // the consumer skips the padding the same way
            .Add(0x2100, 0x01, 16), cobId: producerCobId);

        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.RpdoReceived += (s, e) =>
        {
            if (e.CobId == producerCobId) received.TrySetResult(e.Payload);
        };

        await consumer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x11);
        await producer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x01);
        await WaitUntilOperationalAsync(producer, consumer);
        await producer.TriggerTpdoAsync(1);

        var payload = await received.Task.WithTimeoutAsync(ShortTimeout);
        payload.Should().Equal(0x00, 0x00, 0xAD, 0xDE);

        consumer.ObjectDictionary.ReadUnsigned(0x2100, 0x00).Should().Be((uint)0x0000);
        consumer.ObjectDictionary.ReadUnsigned(0x2100, 0x01).Should().Be((uint)0xDEAD);
    }

    [Fact]
    public async Task Tpdo_SyncTriggered_FiresEverySync()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var producer = CanOpen.OpenNode(busA, nodeId: 0x11);
        using var consumer = CanOpen.OpenNode(busB, nodeId: 0x01);

        producer.ObjectDictionary.AddU32(0x2200, 0x00, 0xCAFEBABE);
        consumer.ObjectDictionary.AddU32(0x2300, 0x00, 0);

        var producerCobId = CanOpenCobId.TpdoDefault(nodeId: 0x11, pdoIndex: 1);
        producer.ConfigureTpdo(1, new PdoMapping().Add(0x2200, 0x00, 32),
            transmission: TpdoTransmission.Synchronous);
        consumer.ConfigureRpdo(1, new PdoMapping().Add(0x2300, 0x00, 32), cobId: producerCobId);

        // Bring producer Operational.
        await consumer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x11);
        await producer.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x01);
        await WaitUntilOperationalAsync(producer, consumer);

        int rpdoCount = 0;
        var enough = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.RpdoReceived += (s, e) =>
        {
            if (e.CobId == producerCobId && Interlocked.Increment(ref rpdoCount) >= 2)
                enough.TrySetResult(rpdoCount);
        };

        // Trigger three SYNC frames from the consumer (acting as SYNC producer on our virtual
        // bus). The Synchronous TPDO should fire on each.
        await consumer.SendSyncAsync();
        await consumer.SendSyncAsync();
        await consumer.SendSyncAsync();

        (await enough.Task.WithTimeoutAsync(ShortTimeout)).Should().BeGreaterThanOrEqualTo(2);
        consumer.ObjectDictionary.ReadUnsigned(0x2300, 0x00).Should().Be(0xCAFEBABEu);
    }

    // -----------------------------------------------------------------------------------------
    // FR-CO-012 — L2 demux: master runs SDO client + NMT + heartbeat producer traffic
    // simultaneously against the same shared bus service, without any of the three subscriptions
    // starving each other. (We share one ICanBusService between three logical clients on the
    // master side and prove they all still see their events.)
    // -----------------------------------------------------------------------------------------
    [Fact]
    public async Task L2Demux_MultipleCanOpenNodes_ShareOneBusServiceCleanly()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var master = CanOpen.OpenNode(busA, nodeId: 0x01);
        PeerSdoLaboratory.Bind(master, 0x11);
        using var slave = CanOpen.OpenNode(busB, nodeId: 0x11);
        PeerSdoLaboratory.Bind(slave, 0x11);

        // Push some OD state and drive a mix of traffic through the master.
        slave.ObjectDictionary.AddU32(0x2000, 0x00, 0xABCDEF01);
        var sdoRead = master.SdoUploadAsync(serverNodeId: 0x11, index: 0x2000, subindex: 0x00);
        var nmt = master.SendNmtCommandAsync(NmtCommand.Start, targetNodeId: 0x11);
        var sync = master.SendSyncAsync();

        await Task.WhenAll(nmt, sync).WithTimeoutAsync(ShortTimeout);
        var raw = await sdoRead.WithTimeoutAsync(ShortTimeout);
        raw.Should().Equal(0x01, 0xEF, 0xCD, 0xAB);
    }
}

internal static class CanOpenTestExtensions
{
    public static async Task<T> WithTimeoutAsync<T>(this Task<T> task, TimeSpan timeout)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        if (completed != task) throw new TimeoutException($"Operation timed out after {timeout}.");
        return await task.ConfigureAwait(false);
    }

    public static async Task WithTimeoutAsync(this Task task, TimeSpan timeout)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        if (completed != task) throw new TimeoutException($"Operation timed out after {timeout}.");
        await task.ConfigureAwait(false);
    }
}
