using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
using CanKit.Pro.Actor;
using CanKit.Pro.Addressing;
using CanKit.Pro.J1939;
using CanKit.Pro.J1939Tp;
using CanKit.Pro.RawCan;
using CanKit.Pro.Reliability;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

/// <summary>
/// Virtual-loopback integration tests for the SAE J1939 application-layer node
/// (<c>CanKit.Pro.J1939</c>), covering SRS FR-J1939-001..006 Must and FR-J1939-007 Should.
/// </summary>
public class J1939NodeTests : IClassFixture<VirtualAdapterFixture>
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);
    // A frame the node's actor has sent still crosses the service and the virtual hub on their
    // own threads; a negative check on the wire waits this long for one already on its way.
    private static readonly TimeSpan WireWindow = TimeSpan.FromMilliseconds(200);

    private static string NewSession() => $"j1939-{Guid.NewGuid():N}";

    private static ICanBus Open(string session, int channel) => CanBus.Open(
        $"virtual://{session}/{channel}",
        cfg => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(VirtualAdapterFixture.Bitrate));

    /// <summary>Constructs a NAME parameterized by a caller-controlled identity number so
    /// tests can force a deterministic winner in a claim conflict (numerically-lower NAME
    /// wins per SAE J1939-81 §4.4.3.2).</summary>
    private static J1939Name Name(uint identity, ushort manufacturerCode = 0x100) =>
        new J1939Name(
            identityNumber: identity,
            manufacturerCode: manufacturerCode,
            ecuInstance: 0,
            functionInstance: 0,
            function: 0x81,
            reserved: false,
            vehicleSystem: 0,
            vehicleSystemInstance: 0,
            industryGroup: 0,
            arbitraryAddressCapable: false);

    private static async Task<J1939Message> WaitForMessageAsync(
        IJ1939Node node,
        Func<J1939Message, bool> predicate,
        TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<J1939Message> handler = (_, msg) =>
        {
            if (predicate(msg)) tcs.TrySetResult(msg);
        };
        node.MessageReceived += handler;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            using (cts.Token.Register(() => tcs.TrySetCanceled()))
            {
                return await tcs.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            node.MessageReceived -= handler;
        }
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-001: PGN send/receive with 29-bit Priority/PF/PS/SA encode/decode.
    // ---------------------------------------------------------------------------------------

    // PDU2 (broadcast) PGN round-trip. Payload arrives on the receiver with the correct PGN,
    // priority and source address decoded back out of the 29-bit ID.
    [Fact]
    public async Task Pdu2_SingleFrameRoundtrip_DecodesPgnPriorityAndSa()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var sender = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        using var receiver = J1939Node.Open(busB, new J1939NodeOptions(Name(2)));

        await sender.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        await receiver.ClaimAddressAsync(0x22).WithTimeout(ShortTimeout);

        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var message = new J1939Message(pgn: 0xFEF1u, payload: payload, priority: 5,
            destinationAddress: 0xFF); // PDU2, DA ignored

        var receiveTask = WaitForMessageAsync(receiver, m => m.Pgn == 0xFEF1u, ShortTimeout);
        await sender.SendAsync(message).WithTimeout(ShortTimeout);

        var received = await receiveTask;
        received.Pgn.Should().Be(0xFEF1u);
        received.Priority.Should().Be(5);
        received.SourceAddress.Should().Be(0x11);
        received.DestinationAddress.Should().Be(0xFF);
        received.Payload.ToArray().Should().Equal(payload);
        received.WasMultiFrame.Should().BeFalse();
    }

    // PDU1 (peer-to-peer) PGN round-trip. Destination address is preserved and the PGN group
    // extension is stripped correctly (PDU1 PS is a destination, not part of the PGN).
    [Fact]
    public async Task Pdu1_SingleFrameRoundtrip_DecodesDestinationAddress()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var sender = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        using var receiver = J1939Node.Open(busB, new J1939NodeOptions(Name(2)));

        await sender.ClaimAddressAsync(0x33).WithTimeout(ShortTimeout);
        await receiver.ClaimAddressAsync(0x44).WithTimeout(ShortTimeout);

        // 0xEF00 is a PDU1 PGN (PF=0xEF < 240). The wire ID encodes destination in PS.
        var payload = new byte[] { 0xAA, 0xBB, 0xCC };
        var message = new J1939Message(pgn: 0xEF00u, payload: payload, priority: 6,
            destinationAddress: 0x44);

        var receiveTask = WaitForMessageAsync(receiver,
            m => m.Pgn == 0xEF00u && m.SourceAddress == 0x33, ShortTimeout);
        await sender.SendAsync(message).WithTimeout(ShortTimeout);

        var received = await receiveTask;
        received.Pgn.Should().Be(0xEF00u);
        received.SourceAddress.Should().Be(0x33);
        received.DestinationAddress.Should().Be(0x44);
        received.Payload.ToArray().Should().Equal(payload);
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-002: SPN scale/offset extraction.
    // ---------------------------------------------------------------------------------------

    // Well-known SPN 190 (Engine Speed, PGN 61444 / EEC1): 16-bit little-endian value at
    // byte offset 3, resolution 0.125 rpm/bit, offset 0. 8000 rpm ⇒ raw 64000 ⇒ 0x00 0xFA.
    [Fact]
    public void Spn_ExtractsScaleAndOffset()
    {
        var payload = new byte[8];
        // Byte 3 = 0x00, byte 4 = 0xFA (little-endian raw 64000).
        payload[3] = 0x00; payload[4] = 0xFA;
        var engineSpeed = J1939Spn.Extract(payload, byteOffset: 3, startBit: 0,
            bitLength: 16, resolution: 0.125, offset: 0.0);
        engineSpeed.IsValid.Should().BeTrue();
        engineSpeed.Value.Should().BeApproximately(8000.0, 0.001);
    }

    // Cross-byte-boundary 4-bit SPN with an offset (e.g. a temperature-style transform).
    [Fact]
    public void Spn_ExtractsCrossByteWithOffset()
    {
        var payload = new byte[] { 0b1111_0000, 0b0000_1010 };
        // Field spans byte 0 bits 4..7 and byte 1 bits 0..3 = 8 bits, little-endian.
        // = ( (0b0000_1010 & 0x0F) << 4 ) | ( (0b1111_0000 >> 4) & 0x0F ) = 0xAF = 175.
        var physical = J1939Spn.Extract(payload, byteOffset: 0, startBit: 4,
            bitLength: 8, resolution: 1.0, offset: -40.0);
        physical.Value.Should().Be(175 - 40.0);
    }

    // Round-trip via WriteRaw so encoders and decoders are consistent.
    [Fact]
    public void Spn_WriteRaw_RoundTripsWithExtract()
    {
        var payload = new byte[8];
        J1939Spn.WriteRaw(payload, byteOffset: 2, startBit: 3, bitLength: 12, rawValue: 0xABC);
        J1939Spn.ExtractRaw(payload, byteOffset: 2, startBit: 3, bitLength: 12).Should().Be(0xABC);
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-003: Address claiming with NAME arbitration (winner keeps address, loser goes
    // to Cannot-Claim).
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task AddressClaim_TwoNodes_SameAddress_LowerNameWins()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        // Lower identity number ⇒ lower 64-bit NAME ⇒ higher claim priority (§4.4.3.2).
        var winnerName = Name(identity: 0x0000AA);
        var loserName = Name(identity: 0x0000BB);

        // Shrink the arbitration window so the test finishes quickly (default is 250 ms).
        var optsWinner = new J1939NodeOptions(winnerName) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) };
        var optsLoser = new J1939NodeOptions(loserName) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) };

        using var winner = J1939Node.Open(busA, optsWinner);
        using var loser = J1939Node.Open(busB, optsLoser);

        // Both try 0x50 essentially concurrently; the actor loops each process the peer's
        // announcement and one of them yields.
        var winnerTask = winner.ClaimAddressAsync(0x50);
        var loserTask = loser.ClaimAddressAsync(0x50);

        // Winner (numerically-lower NAME) must succeed.
        await winnerTask.WithTimeout(ShortTimeout);
        winner.ClaimState.Should().Be(J1939ClaimState.Claimed);
        winner.Address.Should().Be((byte)0x50);

        // Loser must fault with J1939CannotClaimException per FR-J1939-004.
        Func<Task> act = () => loserTask.WithTimeout(ShortTimeout);
        var ex = (await act.Should().ThrowAsync<J1939CannotClaimException>()).Which;
        ex.PreferredAddress.Should().Be((byte)0x50);
        loser.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        loser.Address.Should().BeNull();
    }

    // Regression for #23: two nodes sharing one service must still arbitrate on a bus whose
    // echoes are flagged.
    //
    // `J1939Node.Open(ICanBusService, ...)` documents that nodes with different NAME identities
    // may share one service. On a flagging adapter every frame either node sends is marked
    // IsEcho, because the flag identifies the host and not the node. Withholding echoes therefore
    // hid each node's Address Claim from the other, and both would finish claiming the same
    // address without `HasHigherClaimPriorityThan` ever being consulted — the wrong result on
    // both nodes, with no error raised anywhere.
    //
    // The two-bus arbitration test above cannot catch that: with two buses there is no host echo.
    [Fact]
    public async Task Two_Nodes_Sharing_One_Service_Still_Arbitrate_On_A_Flagging_Echo_Bus()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);

        // Lower identity number ⇒ lower 64-bit NAME ⇒ higher claim priority (§4.4.3.2).
        var winnerOpts = new J1939NodeOptions(Name(identity: 0x0000AA))
        { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) };
        var loserOpts = new J1939NodeOptions(Name(identity: 0x0000BB))
        { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) };

        using var winner = J1939Node.Open(service, winnerOpts);
        using var loser = J1939Node.Open(service, loserOpts);

        var winnerTask = winner.ClaimAddressAsync(0x50);
        var loserTask = loser.ClaimAddressAsync(0x50);

        await winnerTask.WithTimeout(ShortTimeout);
        winner.ClaimState.Should().Be(J1939ClaimState.Claimed);
        winner.Address.Should().Be((byte)0x50);

        Func<Task> act = () => loserTask.WithTimeout(ShortTimeout);
        var ex = (await act.Should().ThrowAsync<J1939CannotClaimException>(
            "the sibling's Address Claim is arbitration input even though the host echo flag "
            + "marks it exactly like this node's own claim")).Which;
        ex.PreferredAddress.Should().Be((byte)0x50);
        loser.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // The transmit ledger is the Address Claim half of the self-traffic gap (#94, #168). The
    // subscription opts into echoes — the flag marks the host, not the node, or a sibling's
    // claim would vanish — so this node's own claim comes back on both kinds of echo bus, and
    // only the flagging one sets IsEcho. Equal NAME fails HasHigherClaimPriorityThan in both
    // directions, so a node that treated its own echo as a peer would take the "peer loses,
    // re-announce" branch against itself and re-announce for as long as the echo kept arriving.
    //
    // The two-node test above only shows that a *different* NAME is still arbitration input. It
    // says nothing about our own. Both worlds, because deleting the ledger match as "the echo
    // gate covers it" is green on a flagging bus and a re-announce loop on Virtual. A peer that
    // really does share this NAME is the next test: that one must not be dropped with the echo.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Node_Does_Not_Arbitrate_Against_Its_Own_Name(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });

        int ownClaims = 0;
        echo.Bus.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame || e.CanFrame.Data.Length < 8) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn) || fields.SourceAddress != 0x11) return;
            if (!e.CanFrame.Data.ToArray().SequenceEqual(nameBytes)) return;
            Interlocked.Increment(ref ownClaims);
        };

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);

        // The claim's echo was queued before the arbitration window started. A peer frame after
        // it has been through the reader once this message is raised, so any re-announce the
        // echo provoked is already on the wire. The waiter is attached before the inject: the
        // frame can otherwise be raised and gone before anyone is listening.
        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        echo.InjectPeerFrame(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await barrier;

        Volatile.Read(ref ownClaims).Should().Be(1,
            "the node's own Address Claim comes back as an echo and must not be re-announced");

        // And the ledger is not "ignore every claim". A worse NAME on our address still loses,
        // and we re-announce exactly once. The re-announce is a transmit, so it is counted when
        // it hits the wire; the following barrier is what says the reader has been through it.
        var worse = Name(0x000200).ToBytes();
        echo.InjectPeerFrame(AddressClaim(sourceAddress: 0x11, worse));
        var until = DateTime.UtcNow + ShortTimeout;
        while (Volatile.Read(ref ownClaims) < 2 && DateTime.UtcNow < until)
            await Task.Delay(5);
        const uint afterWorse = 0xFEF6u;
        var worseSeen = WaitForMessageAsync(node, m => m.Pgn == afterWorse, ShortTimeout);
        echo.InjectPeerFrame(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, afterWorse, sourceAddress: 0x33),
            new byte[] { 3 }, isExtendedFrame: true));
        await worseSeen;
        Volatile.Read(ref ownClaims).Should().Be(2,
            "a contending peer with a worse NAME is answered with one re-announcement, not a loop");
    }

    // #168. SAE J1939-81 §4.4.3.3 keeps the address only for the numerically lower NAME, by
    // retransmitting Address Claimed. An equal NAME is not lower for either CA, so that
    // retransmission would never stop, and the old "drop every frame that carries our NAME"
    // filter — the echo check — let both devices finish Claimed. The echo is the frame this
    // node sent; a second device with the same NAME is a contest, and the contest ends in
    // Cannot Claim. Both echo worlds: on a flagging bus the peer is not an echo, on Virtual
    // nothing is flagged and only the transmit ledger can tell them apart.
    //
    // Arbitrary addressing is on so a scan of 0x80..0xF7 would be visible. §4.4.3.3 offers
    // that recovery to the CA whose NAME lost, not to a tie, and a different address would
    // not make the NAME unique.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task Equal_Name_On_The_Same_Address_Goes_To_Cannot_Claim(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        int claimsAtOurAddress = 0;
        var cannotClaim = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        echo.Bus.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame || e.CanFrame.Data.Length < 8) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn)) return;
            if (fields.SourceAddress == J1939Pgn.NullAddress
                && e.CanFrame.Data.ToArray().SequenceEqual(nameBytes))
            {
                cannotClaim.TrySetResult(true);
                return;
            }
            if (fields.SourceAddress == 0x11 && e.CanFrame.Data.ToArray().SequenceEqual(nameBytes))
                Interlocked.Increment(ref claimsAtOurAddress);
        };

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        // The claim's echo has to leave the transmit ledger before the peer frame, or the peer
        // is the one frame we still owe ourselves and the real echo is what looks like the contest.
        // Either order ends in Cannot Claim; the barrier just makes the count below mean
        // "the inject, and no re-announce" rather than depending on which frame was swallowed.
        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        echo.InjectPeerFrame(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await barrier;
        Volatile.Read(ref claimsAtOurAddress).Should().Be(1);

        var lost = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(e);
        };
        echo.InjectPeerFrame(AddressClaim(sourceAddress: 0x11, nameBytes));
        var transition = await lost.Task.AsTaskWithTimeout(ShortTimeout);

        transition.ContendingSourceAddress.Should().Be((byte)0x11);
        transition.ContendingName.Should().Be(name);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull("an equal NAME is not sent off to the arbitrary-address field");

        await cannotClaim.Task.AsTaskWithTimeout(ShortTimeout);
        Volatile.Read(ref claimsAtOurAddress).Should().Be(2,
            "the peer's claim is on the bus, and we did not re-announce ours at them");
    }

    // The same bus, one claim: its grace handle is armed because a flagged echo might follow, and
    // it must leave the node's list when it fires. Without that every claim answered on a bus that
    // never echoes keeps one handle until Dispose (Codex on #287).
    [Fact]
    public async Task A_Fired_Claim_Echo_Grace_Handle_Is_Not_Kept()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.FlaggedEchoInNormalMode(NewSession());
        bus.EchoAcceptedFrames = false;
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(new CanBusService(bus), new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = announce,
        }, ownsService: true, actor);

        var claim = node.ClaimAddressAsync(0x11);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
        (await actor.PostAsync(() => node.ClaimEchoGraceCount)).Should().Be(1);

        await clock.AdvanceAsync(J1939NodeImpl.ClaimEchoGrace);
        (await actor.PostAsync(() => node.ClaimEchoGraceCount)).Should().Be(0);
    }

    // #355 (J-4): on an Echo-mode bus a confirmed claim's marker waits for the echo the service
    // has already matched, and had no grace: that echo normally reaches this node's
    // subscription as well. One dropped there -- a 1024-deep DropOldest buffer, so RX overload
    // does it -- left the marker live for ever, and the next peer claim with this NAME on that
    // address was swallowed as the echo. Here the confirmation comes without the frame ever
    // reaching the bus, which is the node's view of a lost echo; past the grace the peer is a
    // contest again.
    [Fact]
    public async Task An_Echo_Mode_Claim_Marker_Whose_Echo_Never_Arrives_Expires_After_The_Grace()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.ConfirmFirstClaimWithoutTransmit);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var name = Name(1);
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(name) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x11, announce);

        await clock.AdvanceAsync(J1939NodeImpl.ClaimEchoGrace);
        var lost = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(e); };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, name.ToBytes()), isEcho: false);

        (await lost.Task.AsTaskWithTimeout(ShortTimeout)).ContendingSourceAddress.Should().Be((byte)0x11,
            "the echo the marker waited for is a grace overdue, so this frame is a CA with our NAME");
    }

    // Codex on #397: the expiry above is judged when the frame arrived, not when the actor got to
    // it. An echo that arrived inside the grace and then waited on the actor behind a long
    // handler is the node's own, and taking it for a peer with our NAME would lose the address
    // to ourselves. The reader seam moves the clock past the grace between the two.
    [Fact]
    public async Task A_Claim_Echo_That_Arrived_Inside_The_Grace_Is_Ours_However_Late_The_Actor_Gets_To_It()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.ConfirmFirstClaimWithoutTransmit);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var name = Name(1);
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(name) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x11, announce);
        var lost = false;
        node.AddressClaimChanged += (_, e) => { if (e.State != J1939ClaimState.Claimed) lost = true; };

        var echo = AddressClaim(sourceAddress: 0x11, name.ToBytes());
        node.AfterFrameRead = canId => { if (canId == (uint)echo.ID) clock.Advance(J1939NodeImpl.ClaimEchoGrace); };
        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        bus.RaiseObserved(echo, isEcho: true);
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true), isEcho: false);
        await barrier;

        lost.Should().BeFalse("the echo arrived 80 ms after the confirmation, inside the grace");
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
    }

    // #355 (J-4), the other consequence: a timed-out claim's marker lingers and, at the end of its
    // grace, re-arms while an identical marker is still live -- that is a retry whose own echo
    // has not come back yet. A live marker whose echo was lost never stopped being live, so the
    // lingering one re-armed every second for ever. The retry's marker now expires a grace after
    // its confirmation, and the lingering one goes at the next grace after that.
    [Fact]
    public async Task A_Lingering_Claim_Marker_Stops_Rearming_Once_The_Live_One_Has_Expired()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.TimeoutFirstClaimThenConfirmWithoutTransmit);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var grace = J1939NodeImpl.ClaimEchoGrace;
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);

        Func<Task> timedOut = () => node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        await timedOut.Should().ThrowAsync<J1939NodeException>(); // its marker lingers, a grace armed
        await clock.WaitUntilTimerArmedAsync(actor, grace, ShortTimeout);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await ClaimOnClockAsync(node, clock, actor, 0x11, announce); // the retry: confirmed at +100 ms, never echoed

        await clock.AdvanceAsync(grace - TimeSpan.FromMilliseconds(180)); // +1000 ms: the retry's marker is live
        (await actor.PostAsync(() => node.ClaimEchoGraceCount)).Should().Be(1, "the lingering marker re-armed for the live retry");

        await clock.AdvanceAsync(grace); // +2000 ms: the retry's marker expired at +1100 ms
        (await actor.PostAsync(() => node.ClaimEchoGraceCount)).Should().Be(0, "nothing live is left to wait for");
    }

    // A bus that declares the echo capability outside Echo mode, but never delivers one (SocketCAN
    // and Kvaser in Normal mode): the claim is recorded in case a flagged echo follows (#249),
    // and that marker may only be spent by a flagged frame. A peer with our NAME is never
    // flagged, so it is still a contest, even while the marker is outstanding (#168).
    [Fact]
    public async Task A_Peer_With_Our_Name_Is_Not_Spent_On_A_Flagged_Only_Marker()
    {
        using var bus = ControllableBus.FlaggedEchoInNormalMode(NewSession());
        bus.EchoAcceptedFrames = false;
        var name = Name(1);
        using var node = J1939Node.Open(bus, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);

        var lost = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(e);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, name.ToBytes()), isEcho: false);

        var transition = await lost.Task.AsTaskWithTimeout(ShortTimeout);
        transition.ContendingSourceAddress.Should().Be((byte)0x11);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // Two CAs, one NAME, one SA (#168). The single-node inject above cannot see the case the
    // early return was papering over: each side's claim is the other's peer, and each side's
    // echo — when the bus has one — is its own. Neither NAME wins §4.4.3.3, so both finish
    // Cannot Claim rather than re-announcing.
    //
    // #355: on a clock the test holds, so neither window can close before the other side's
    // claim is heard, and AssertEqualNameContest can insist on the claim faulting. The NAME's
    // backoff is zero, so the Cannot Claim each owes goes out without the clock moving.
    [Fact]
    public async Task AddressClaim_TwoNodes_SameAddress_EqualName_CannotClaim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var serviceA = new CanBusService(busA);
        using var serviceB = new CanBusService(busB);

        var name = Name(identity: 0x00005F); // backoff 0
        var optsA = new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200),
            EnableArbitraryAddressClaiming = true,
        };
        var optsB = new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200),
            EnableArbitraryAddressClaiming = true,
        };

        using var nodeA = new J1939NodeImpl(serviceA, optsA, ownsService: false, clock.NewActor());
        using var nodeB = new J1939NodeImpl(serviceB, optsB, ownsService: false, clock.NewActor());

        var taskA = nodeA.ClaimAddressAsync(0x50);
        var taskB = nodeB.ClaimAddressAsync(0x50);

        AssertEqualNameContest(nodeA, await ObserveClaim(taskA));
        AssertEqualNameContest(nodeB, await ObserveClaim(taskB));
    }

    // Same contest on one service. On a flagging adapter every frame either node sends is
    // marked IsEcho, because the flag identifies the host and not the node — the reason the
    // echo cannot be filtered out by that bit, and the reason equal NAME used to be dropped
    // along with it (#23, #168).
    [Fact]
    public async Task Two_Nodes_Sharing_One_Service_Equal_Name_Cannot_Claim()
    {
        using var clock = new VirtualClock(); // as above (#355)
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);

        var name = Name(identity: 0x00005F); // backoff 0
        var optsA = new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200),
            EnableArbitraryAddressClaiming = true,
        };
        var optsB = new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200),
            EnableArbitraryAddressClaiming = true,
        };

        using var nodeA = new J1939NodeImpl(service, optsA, ownsService: false, clock.NewActor());
        using var nodeB = new J1939NodeImpl(service, optsB, ownsService: false, clock.NewActor());

        var taskA = nodeA.ClaimAddressAsync(0x50);
        var taskB = nodeB.ClaimAddressAsync(0x50);
        AssertEqualNameContest(nodeA, await ObserveClaim(taskA));
        AssertEqualNameContest(nodeB, await ObserveClaim(taskB));
    }

    // A rejected claim on an echo-mode bus used to leave its marker in the transmit ledger.
    // The retry's echo then spent that stale marker, and the retry's own marker was left for
    // a real peer with the same NAME — who was swallowed as the echo we still owed ourselves,
    // so the node stayed Claimed. The failed send has to drop its own marker.
    [Fact]
    public async Task A_Failed_Claim_Transmit_Drops_Its_Echo_Marker()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        var name = Name(1);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        var first = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        scripted.Release(ScriptedClaimBus.ReleaseKind.Rejected);

        Func<Task> failed = () => first.WithTimeout(ShortTimeout);
        var thrown = await failed.Should().ThrowAsync<J1939NodeException>();
        thrown.Which.Should().NotBeOfType<J1939CannotClaimException>();
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        var lost = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(e);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, name.ToBytes()), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull();
    }

    // SendConfirmedAsync timing out is not the same as a reject: the frame may already be on the
    // wire. Dropping its marker makes that late echo a remembered equal NAME, and the retry
    // of the same address loses before anyone is actually contending. The echo has to be
    // spent on the send that timed out. The peer after the retry is a real contest.
    [Fact]
    public async Task A_Timed_Out_Claim_Echo_Does_Not_Poison_The_Retry()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        var first = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        scripted.Release(ScriptedClaimBus.ReleaseKind.Timeout);

        Func<Task> failed = () => first.WithTimeout(ShortTimeout);
        var thrown = await failed.Should().ThrowAsync<J1939NodeException>();
        thrown.Which.Should().NotBeOfType<J1939CannotClaimException>();
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);

        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, nameBytes));

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        var lost = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(e);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, nameBytes), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull();
    }

    // No echo follows the timeout. The marker has to leave on its own, or the retry's echo
    // is spent on it and the next real peer is swallowed as the echo still outstanding.
    [Fact]
    public async Task A_Timed_Out_Claim_Marker_Expires_Without_Swallowing_The_Next_Peer()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var name = Name(1);
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        var first = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        scripted.Release(ScriptedClaimBus.ReleaseKind.Timeout);
        Func<Task> failed = () => first.WithTimeout(ShortTimeout);
        await failed.Should().ThrowAsync<J1939NodeException>();

        await clock.WaitUntilTimerArmedAsync(actor, J1939NodeImpl.ClaimEchoGrace, ShortTimeout);
        await clock.AdvanceAsync(J1939NodeImpl.ClaimEchoGrace);

        var retry = node.ClaimAddressAsync(0x11);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await retry.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, name.ToBytes()), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // The grace elapses while the retry is still waiting for its own echo. Retiring the
    // timed-out marker at that instant lets the predecessor's late echo take the retry's,
    // and the parked echo is then an equal-NAME peer.
    [Fact]
    public async Task A_Retry_During_Claim_Echo_Grace_Is_Not_Stolen_By_The_Late_Echo()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.DeferredEchoCapable(NewSession());
        var confirmationActor = clock.NewActor();
        using var raw = new ClockedCanBusService(bus, confirmationActor);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        var first = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        scripted.Release(ScriptedClaimBus.ReleaseKind.Timeout);
        Func<Task> failed = () => first.WithTimeout(ShortTimeout);
        await failed.Should().ThrowAsync<J1939NodeException>();

        // Start the retry inside the predecessor's grace, so that grace can expire while
        // its real one-second confirmation deadline is still in the future.
        var halfGrace = TimeSpan.FromTicks(J1939NodeImpl.ClaimEchoGrace.Ticks / 2);
        await clock.WaitUntilTimerArmedAsync(actor, J1939NodeImpl.ClaimEchoGrace, ShortTimeout);
        await clock.AdvanceAsync(halfGrace);

        var retry = node.ClaimAddressAsync(0x11);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(confirmationActor, TimeSpan.FromSeconds(1), ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, halfGrace, ShortTimeout);
        await clock.AdvanceAsync(halfGrace);
        await clock.WaitUntilTimerArmedAsync(confirmationActor, halfGrace, ShortTimeout);

        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, nameBytes));
        bus.DeferredEchoes.ReleaseAll().Should().Be(1);

        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await retry.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);
    }

    // A re-announce whose confirm times out is the same kind of send. Its late echo is ours;
    // treated as a peer, it would take the address the node already holds.
    [Fact]
    public async Task A_Timed_Out_Reannounce_Does_Not_Lose_To_Its_Own_Late_Echo()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.TimeoutAfterFirstClaim);
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var timedOut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, _) => timedOut.TrySetResult(true);
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, Name(0x000200).ToBytes()), isEcho: false);
        await timedOut.Task.AsTaskWithTimeout(ShortTimeout);
        await DrainActorAsync(node, bus);

        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, nameBytes));
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, nameBytes), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // The echo can be delivered while SendConfirmedAsync is still parked. The timeout that follows
    // has nothing to linger: putting the marker back would swallow the next real peer.
    [Fact]
    public async Task A_Claim_Echo_That_Beats_The_Timeout_Is_Not_Put_Back()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        var first = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, nameBytes));
        scripted.Release(ScriptedClaimBus.ReleaseKind.Timeout);

        Func<Task> failed = () => first.WithTimeout(ShortTimeout);
        var thrown = await failed.Should().ThrowAsync<J1939NodeException>();
        thrown.Which.Should().NotBeOfType<J1939CannotClaimException>();
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, nameBytes), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // Two confirms time out before either echo. One late frame is the older send. The newer
    // marker stays until its own grace, and is not what a later peer is matched against.
    [Fact]
    public async Task Two_Timed_Out_Claims_Do_Not_Share_One_Late_Echo()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.TimeoutFirstTwoClaims);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        var first = node.ClaimAddressAsync(0x11);
        Func<Task> awaitFirst = () => first.WithTimeout(ShortTimeout);
        await awaitFirst.Should().ThrowAsync<J1939NodeException>();
        var second = node.ClaimAddressAsync(0x11);
        Func<Task> awaitSecond = () => second.WithTimeout(ShortTimeout);
        await awaitSecond.Should().ThrowAsync<J1939NodeException>();
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);

        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, nameBytes));
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed,
            "the late echo is the older timed-out send, not a contending peer");

        await clock.WaitUntilTimerArmedAsync(actor, J1939NodeImpl.ClaimEchoGrace, ShortTimeout);
        await clock.AdvanceAsync(J1939NodeImpl.ClaimEchoGrace);

        var retry = node.ClaimAddressAsync(0x11);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await retry.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, nameBytes), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // Frames that are not the claim we are waiting to hear back must not spend its marker.
    // A different address, a different NAME, and a longer payload are each someone else.
    [Fact]
    public async Task A_Non_Matching_Frame_Does_Not_Spend_The_Outstanding_Claim_Echo()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        var name = Name(1);
        var nameBytes = name.ToBytes();
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        var claim = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);

        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x22, Name(0x000200).ToBytes()));
        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, Name(0x000200).ToBytes()));
        var longer = new byte[12];
        Name(0x000200).ToBytes().CopyTo(longer, 0);
        await DrainObservedAsync(node, bus, CanFrame.Fd(
            (int)J1939Id.ComposePgn(6, J1939Pgn.AddressClaimed, sourceAddress: 0x11),
            longer, isExtendedFrame: true));

        scripted.Release(ScriptedClaimBus.ReleaseKind.Confirmed);
        await DrainObservedAsync(node, bus, AddressClaim(sourceAddress: 0x11, nameBytes));
        await claim.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, nameBytes), isEcho: false);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // Dispose while a re-announce is still parked. The timeout lands on an actor that is
    // already gone; the marker is simply dropped with it.
    [Fact]
    public async Task A_Timed_Out_Reannounce_After_Dispose_Drops_Its_Marker()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldAfterFirstClaim);
        var name = Name(1);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var background = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => background.TrySetResult(ex);
        bus.RaiseObserved(AddressClaim(sourceAddress: 0x11, Name(0x000200).ToBytes()), isEcho: false);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);

        node.Dispose();
        scripted.Release(ScriptedClaimBus.ReleaseKind.Timeout);

        var thrown = await background.Task.AsTaskWithTimeout(ShortTimeout);
        thrown.Should().BeOfType<J1939NodeException>();
        thrown.Should().NotBeOfType<ObjectDisposedException>();
    }

    // A timed-out claim still has its grace when the node is disposed. That timer has to be
    // cancelled with the node.
    [Fact]
    public async Task Disposing_Cancels_A_Timed_Out_Claim_Echo()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });

        var claim = node.ClaimAddressAsync(0x11);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        scripted.Release(ScriptedClaimBus.ReleaseKind.Timeout);
        Func<Task> failed = () => claim.WithTimeout(ShortTimeout);
        await failed.Should().ThrowAsync<J1939NodeException>();

        node.Dispose();
    }

    private static async Task DrainObservedAsync(IJ1939Node node, ControllableBus bus, CanFrame frame)
    {
        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        bus.RaiseObserved(frame, isEcho: false);
        bus.RaiseObserved(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true), isEcho: false);
        await barrier;
    }

    private static async Task DrainActorAsync(IJ1939Node node, ControllableBus bus)
    {
        const uint barrierPgn = 0xFEF5u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        bus.RaiseObserved(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true), isEcho: false);
        await barrier;
    }

    // Address-claim markers used to share the 64-entry application-frame ledger. More Request
    // for Address Claimed replies than that, sent before any echo is delivered, evict the
    // claim marker; its echo then looks like a peer with our NAME and the node Cannot Claims
    // itself. The echoes stay parked until every reply has been handed to the driver.
    [Fact]
    public async Task Address_Claim_Echo_Markers_Survive_A_Request_Burst()
    {
        // The application-frame ledger holds 64. The claim occupies one slot, so the 64th
        // reply is what used to evict it.
        const int requestBurst = 64;
        using var bus = ControllableBus.DeferredEchoCapable(NewSession());
        using var service = new CanBusService(bus);
        using var node = J1939Node.Open(service, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        var claim = node.ClaimAddressAsync(0x11);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout);

        var request = CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: J1939Pgn.GlobalAddress),
            new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true);
        for (int i = 0; i < requestBurst; i++)
            bus.RaiseObserved(request, isEcho: false);

        await bus.DeferredEchoes.WaitForEnqueuedAsync(1 + requestBurst, ShortTimeout);
        bus.DeferredEchoes.ReleaseAll().Should().Be(1 + requestBurst);

        await claim.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);

        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        bus.RaiseObserved(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true), isEcho: false);
        await barrier;
        node.ClaimState.Should().Be(J1939ClaimState.Claimed,
            "the claim's own echo, delivered after the request burst, is not a contending peer");
        node.Address.Should().Be((byte)0x11);
    }

    // Hearing our NAME on 0x11, then claiming 0x12, used to leave that observation in place.
    // A later claim of 0x11 lost immediately, even though the frame was a one-shot inject and
    // nobody was still on the address. The observation only covers the claim that was already
    // queued behind the frame.
    [Fact]
    public async Task An_Equal_Name_Heard_On_Another_Address_Does_Not_Poison_A_Later_Claim()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        var name = Name(1);
        using var node = J1939Node.Open(busA, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        busB.Transmit(AddressClaim(sourceAddress: 0x11, name.ToBytes()));
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await barrier;

        await node.ClaimAddressAsync(0x12).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x12);

        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x11);
    }

    // The equal NAME arrived before this claim was pending. It is the same address, so the
    // announce does not finish uncontested: §4.4.3.3 will not make the other CA retransmit.
    //
    // #355 (J-7): the observation counts for one announce window. On a clock the test holds,
    // so a slow host between the barrier and the claim cannot outlast it; the NAME's backoff is
    // zero, so the loss completes without the clock moving.
    [Fact]
    public async Task An_Equal_Name_Already_Heard_On_That_Address_Cannot_Claim()
    {
        var (clock, _, node, busB) = NodeOnClockWithPeer(out var name, out var disposables);
        using var _clock = clock;
        using var _disposables = disposables;
        await HearOurNameOnAsync(node, busB, name, 0x11);

        Func<Task> claim = () => node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        var thrown = await claim.Should().ThrowAsync<J1939CannotClaimException>();
        thrown.Which.PreferredAddress.Should().Be((byte)0x11);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull();
    }

    // #355 (J-7): heard while no claim ran, the observation used to persist until the next claim
    // of that address, however much later: an hour on, the claim announced and lost at once to
    // a CA that may long have gone. It belongs to a claim queued behind the frame, which starts
    // within one announce window; one that starts after it claims normally.
    [Fact]
    public async Task An_Equal_Name_Heard_Longer_Ago_Than_The_Announce_Window_Does_Not_Lose_A_Claim()
    {
        var (clock, actor, node, busB) = NodeOnClockWithPeer(out var name, out var disposables);
        using var _clock = clock;
        using var _disposables = disposables;
        await HearOurNameOnAsync(node, busB, name, 0x11);

        await clock.AdvanceAsync(node.Options.ClaimAnnounceTimeout + TimeSpan.FromMilliseconds(1));
        await ClaimOnClockAsync(node, clock, actor, 0x11, node.Options.ClaimAnnounceTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
    }

    // Codex on #397: the age of the observation is the time from the frame to the claim's start,
    // not to its announcement. Between the two the round raises AddressClaimChanged and rebinds
    // the transport -- application code and thread joins, either of which can outlast the window
    // by itself -- and a claim queued right behind the frame was then judged stale and claimed
    // the address of a CA that will not retransmit. Here the Claiming handler costs more than the
    // window on the clock the test holds.
    [Fact]
    public async Task An_Equal_Name_Heard_Just_Before_A_Claim_Loses_It_However_Long_The_Claim_Takes_To_Announce()
    {
        var (clock, _, node, busB) = NodeOnClockWithPeer(out var name, out var disposables);
        using var _clock = clock;
        using var _disposables = disposables;
        await HearOurNameOnAsync(node, busB, name, 0x11);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claiming)
                clock.Advance(node.Options.ClaimAnnounceTimeout + TimeSpan.FromMilliseconds(1));
        };

        Func<Task> claim = () => node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        await claim.Should().ThrowAsync<J1939CannotClaimException>();
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
    }

    // Codex on #397: the observation's age runs from when its frame arrived, not from when the
    // actor got to it. A frame that waited on the actor for longer than the window is that old
    // already, and a claim after it is not lost to a CA that may have gone.
    [Fact]
    public async Task An_Equal_Name_Frame_That_Waited_On_The_Actor_Ages_From_Its_Arrival()
    {
        var (clock, actor, node, busB) = NodeOnClockWithPeer(out var name, out var disposables);
        using var _clock = clock;
        using var _disposables = disposables;
        var equalName = AddressClaim(sourceAddress: 0x11, name.ToBytes());
        node.AfterFrameRead = canId =>
        {
            if (canId == (uint)equalName.ID) clock.Advance(node.Options.ClaimAnnounceTimeout + TimeSpan.FromMilliseconds(1));
        };
        await HearOurNameOnAsync(node, busB, name, 0x11);
        node.AfterFrameRead = null;

        await ClaimOnClockAsync(node, clock, actor, 0x11, node.Options.ClaimAnnounceTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
    }

    private static (VirtualClock Clock, ProtocolActor Actor, J1939NodeImpl Node, ICanBus PeerBus) NodeOnClockWithPeer(
        out J1939Name name, out CompositeDisposable disposables)
    {
        var clock = new VirtualClock();
        var session = NewSession();
        var busA = Open(session, 0);
        var busB = Open(session, 1);
        var service = new CanBusService(busA);
        name = Name(0x00005F); // backoff 0: a loss completes without the clock moving
        var actor = clock.NewActor();
        var node = new J1939NodeImpl(service, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);
        disposables = new CompositeDisposable(node, service, busB, busA);
        return (clock, actor, node, busB);
    }

    private static async Task HearOurNameOnAsync(IJ1939Node node, ICanBus peerBus, J1939Name name, byte address)
    {
        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        peerBus.Transmit(AddressClaim(sourceAddress: address, name.ToBytes()));
        peerBus.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await barrier;
    }

    private sealed class CompositeDisposable : IDisposable
    {
        private readonly IDisposable[] _items;
        public CompositeDisposable(params IDisposable[] items) => _items = items;
        public void Dispose() { foreach (var item in _items) item.Dispose(); }
    }

    // Our NAME was remembered on 0x81 while we still hold 0x80. An equal NAME on 0x80 is the
    // contest; the memory of 0x81 is a different address and is not this loss.
    [Fact]
    public async Task An_Equal_Name_Remembered_On_Another_Address_Does_Not_Clear_The_Contest()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        var name = Name(1);
        using var node = J1939Node.Open(busA, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });

        await node.ClaimAddressAsync(0x80).WithTimeout(ShortTimeout);

        const uint barrierPgn = 0xFEF4u;
        var remembered = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        busB.Transmit(AddressClaim(sourceAddress: 0x81, name.ToBytes()));
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await remembered;

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        busB.Transmit(AddressClaim(sourceAddress: 0x80, name.ToBytes()));
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull();
    }

    // Heard on 0x81, then unseated from 0x80 into a backoff aimed at 0x81. The equal NAME
    // arrives again before that round announces. It is the address we are about to claim,
    // so the backoff must not finish as an uncontested claim.
    [Fact]
    public async Task An_Equal_Name_Heard_Again_During_Backoff_Cannot_Claim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var backoff = TimeSpan.FromMilliseconds(150);
        var name = Name(0x000158);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(name)
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        var claim = node.ClaimAddressAsync(0x80);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
        node.Address.Should().Be((byte)0x80);

        const uint barrierPgn = 0xFEF4u;
        var remembered = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        busB.Transmit(AddressClaim(sourceAddress: 0x81, name.ToBytes()));
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await remembered;

        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claiming && e.Address == 0x81) backingOff.TrySetResult(true);
        };
        busB.Transmit(AddressClaim(sourceAddress: 0x80, Name(0x000010).ToBytes()));
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);

        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true);
        };
        const uint secondBarrierPgn = 0xFEF5u;
        var contested = WaitForMessageAsync(node, m => m.Pgn == secondBarrierPgn, ShortTimeout);
        busB.Transmit(AddressClaim(sourceAddress: 0x81, name.ToBytes()));
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, secondBarrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        await contested;
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull();

        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        await clock.AdvanceAsync(backoff);
    }

    private static async Task<Exception?> ObserveClaim(Task claim)
    {
        try
        {
            await claim.WithTimeout(ShortTimeout);
            return null;
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            return ex;
        }
    }

    // Neither CA wins an equal NAME (§4.4.3.3), so the claim faults and the address is empty.
    // A scanned fallback (0x80..) would show up as Claimed at some other SA. Both callers run
    // their nodes on a clock that never moves, so the window cannot close before the tie is
    // seen: the outcome is the fault, and "claimed, then unseated" -- which this used to accept
    // too, unable to tell a tie lost in the window from one lost afterwards -- is a failure
    // (#355).
    private static void AssertEqualNameContest(IJ1939Node node, Exception? outcome)
    {
        outcome.Should().BeOfType<J1939CannotClaimException>("the tie is seen inside a window that cannot close")
            .Which.PreferredAddress.Should().Be((byte)0x50);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim, "the claim lost the tie");
        node.Address.Should().BeNull();
    }

    private static CanFrame AddressClaim(byte sourceAddress, byte[] nameBytes) =>
        CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.AddressClaimed, sourceAddress),
            nameBytes, isExtendedFrame: true);

    // ---------------------------------------------------------------------------------------
    // FR-J1939-004: Cannot-Claim broadcasts SA=0xFE.
    // ---------------------------------------------------------------------------------------

    // A node whose preferred address is contested by a peer with a lower NAME MUST broadcast
    // Cannot Claim Address (PGN 0xEE00, SA=0xFE) per SAE J1939-81 §4.4.3.4. We observe the
    // raw frame on the bus so the assertion is independent of the node's own transitions.
    [Fact]
    public async Task CannotClaim_BroadcastsWithNullSourceAddress()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator

        var cannotClaimSeen = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress)
                cannotClaimSeen.TrySetResult((uint)e.CanFrame.ID);
        };

        var winnerOpts = new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) };
        var loserOpts = new J1939NodeOptions(Name(0x000020)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) };

        using var winner = J1939Node.Open(busA, winnerOpts);
        using var loser = J1939Node.Open(busB, loserOpts);

        var winnerTask = winner.ClaimAddressAsync(0x60);
        var loserTask = loser.ClaimAddressAsync(0x60);

        await winnerTask.WithTimeout(ShortTimeout);
        Func<Task> act = () => loserTask.WithTimeout(ShortTimeout);
        await act.Should().ThrowAsync<J1939CannotClaimException>();

        var canId = await cannotClaimSeen.Task.AsTaskWithTimeout(ShortTimeout);
        var decomposed = J1939Id.Decompose(canId);
        decomposed.SourceAddress.Should().Be(J1939Pgn.NullAddress);
        decomposed.PduSpecific.Should().Be(J1939Pgn.GlobalAddress);
        J1939Pgn.IsAddressClaim(decomposed.Pgn).Should().BeTrue();
    }

    // #58 (SAE J1939-81 §4.4.4.3): a node that lost arbitration sends its Cannot Claim after a
    // pseudo-random 0..153 ms derived from its NAME -- the low byte of the bytes' sum, times
    // 0.6 ms -- so two nodes colliding on an address do not answer in lockstep. The loser's
    // NAME here sums to exactly 255, the 153 ms endpoint that a modulo 255 would have mapped
    // to zero (Codex on #153); the gap between the winner's re-announcement, which is what the
    // loser answers, and the Cannot Claim is at least that, a lower bound a loaded host only
    // raises.
    [Fact]
    public async Task CannotClaim_Is_Sent_After_The_Names_Pseudo_Random_Backoff()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator

        long reannouncedAt = 0, cannotClaimedAt = 0;
        var winnerClaimed = new[] { false };
        var cannotClaimSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn)) return;
            if (fields.SourceAddress == 0x60 && Interlocked.Read(ref reannouncedAt) == 0 && Volatile.Read(ref winnerClaimed[0]))
                Interlocked.Exchange(ref reannouncedAt, Stopwatch.GetTimestamp());
            if (fields.SourceAddress == J1939Pgn.NullAddress)
            {
                Interlocked.Exchange(ref cannotClaimedAt, Stopwatch.GetTimestamp());
                cannotClaimSeen.TrySetResult(true);
            }
        };

        var loserName = Name(0x00015D); // byte sum 255: the 153 ms endpoint
        loserName.ToBytes().Sum(b => (int)b).Should().Be(255, "the NAME was chosen for it");
        var loserBackoff = TimeSpan.FromMilliseconds(153);

        using var winner = J1939Node.Open(busA, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) });
        using var loser = J1939Node.Open(busB, new J1939NodeOptions(loserName) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) });

        await winner.ClaimAddressAsync(0x60).WithTimeout(ShortTimeout);
        Volatile.Write(ref winnerClaimed[0], true);
        Func<Task> act = () => loser.ClaimAddressAsync(0x60).WithTimeout(ShortTimeout);
        await act.Should().ThrowAsync<J1939CannotClaimException>();
        await cannotClaimSeen.Task.AsTaskWithTimeout(ShortTimeout);

        Interlocked.Read(ref reannouncedAt).Should().NotBe(0, "the winner re-announced its claim, which is what the loser lost to");
        var gap = TimeSpan.FromSeconds((Interlocked.Read(ref cannotClaimedAt) - Interlocked.Read(ref reannouncedAt)) / (double)Stopwatch.Frequency);
        gap.Should().BeGreaterThanOrEqualTo(loserBackoff - TimeSpan.FromMilliseconds(5),
            "the Cannot Claim waited the NAME's backoff after the claim it lost to");
    }

    // Codex and Bugbot on #153: an arbitrary-address node unseated from a claimed address loses
    // the address the instant the winning claim is heard; only its next claim waits the
    // backoff.
    //
    // #362: this used to be measured on the wall clock, from the winner's claim frame to the
    // node's Claiming transition, against 75 ms -- and that span is a reader, an actor post and
    // an event, all of which a loaded host stretches. The node now runs on a clock the test
    // holds, and the clock does not move between the winning claim and the checks: a node that
    // invalidated only when the delayed round ran would still hold the address, because on this
    // clock the 150 ms backoff never elapses. What it must have done instead is lose the address
    // and arm exactly that backoff for the reclaim.
    [Fact]
    public async Task An_Unseated_Node_Loses_The_Address_At_Once_And_Waits_Only_To_Reclaim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x40;

        var ownerName = Name(0x000158); // backoff 150 ms
        ((ownerName.ToBytes().Sum(b => (int)b) & 0xFF) * 0.6).Should().Be(backoff.TotalMilliseconds);
        using var owner = new J1939NodeImpl(service, new J1939NodeOptions(ownerName)
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010))
        {
            ClaimAnnounceTimeout = announce,
        });

        var ownerClaim = owner.ClaimAddressAsync(contended);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await ownerClaim.WithTimeout(ShortTimeout);
        owner.Address.Should().Be(contended);

        // What the handler reads is read in the actor's step that made the transition; read
        // after the await, the address could be a later one (macOS CI on #153).
        var claiming = new TaskCompletionSource<byte?>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.Claiming) claiming.TrySetResult(owner.Address); };
        var lostAt = clock.Elapsed;

        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);

        // The reclaim waits the backoff: once that timer is armed, the loss has been handled.
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        clock.Elapsed.Should().Be(lostAt, "nothing in this test moves the clock after the winning claim");
        claiming.Task.IsCompleted.Should().BeTrue(
            "the node is Claiming its next candidate from the instant the winning claim was heard, not after the backoff");
        (await claiming.Task).Should().BeNull("the address is the winner's from the instant its claim was heard");
        owner.Address.Should().BeNull();
    }

    // #355 (J-3): an arbitrary-address node unseated by a conforming peer moves on its own, and
    // a failure of that unattended round is reported through BackgroundExceptionOccurred. A
    // `using` scope ending during the move is not such a failure, but the disposal faults every
    // claim in hand with ObjectDisposedException, and the automatic round's report forwarded it
    // -- the outcome A_Cannot_Claim_Handoff_That_Arrives_After_Dispose_Is_Dropped rules out.
    // Held in the backoff on a clock the test owns; the report runs on the pool, so the test
    // waits for it instead of for a quiet interval.
    [Fact]
    public async Task Disposing_During_An_Automatic_Move_Reports_No_Background_Failure()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x40;

        using var owner = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158)) // backoff 150 ms
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await ClaimOnClockAsync(owner, clock, actor, contended, announce);

        var reported = new List<Exception>();
        owner.BackgroundExceptionOccurred += (_, ex) => { lock (reported) reported.Add(ex); };
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout); // the automatic round is in hand
        var report = owner.UnattendedClaimReported;
        report.Should().NotBeNull();

        owner.Dispose();

        await report!.WithTimeout(ShortTimeout); // ran: the round did fault, with the disposal
        lock (reported) reported.Should().BeEmpty("disposing the node is not a failure of the move it interrupted");
    }

    // #355 (J-5, decided on #397 as option (b)): the automatic move after an unseat is the claim
    // in hand, and nothing awaits it. A ClaimAddressAsync meanwhile used to fault, with advice to
    // wait for AddressClaimChanged that left the application nothing to do but poll. It replaces
    // the move instead, in its backoff and in its announcement window alike: the node claims the
    // address the application asked for, the move's candidate is never committed nor claimed
    // again, and the replaced move is no failure to report. The sibling below pins the
    // user-initiated case, which still faults.
    [Theory]
    [InlineData(false)] // replaced while the move waits its backoff
    [InlineData(true)]  // replaced once the move has announced its candidate
    public async Task A_Claim_During_An_Automatic_Move_Replaces_The_Move(bool moveAnnounced)
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x40;
        const byte moveCandidate = 0x80; // the scan's first candidate from an address outside the field
        const byte asked = 0x90;

        using var owner = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158)) // backoff 150 ms
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await ClaimOnClockAsync(owner, clock, actor, contended, announce);

        var reported = new List<Exception>();
        owner.BackgroundExceptionOccurred += (_, ex) => { lock (reported) reported.Add(ex); };
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout); // the move is the claim in hand
        var moveReport = owner.UnattendedClaimReported;
        moveReport.Should().NotBeNull();
        if (moveAnnounced)
        {
            await clock.AdvanceAsync(backoff);
            await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout); // 0x80 announced, its window open
            await clock.AdvanceAsync(TimeSpan.FromMilliseconds(30)); // the move's window now ends 50 ms away
        }

        var states = new List<J1939ClaimEventArgs>();
        owner.AddressClaimChanged += (_, e) => { lock (states) states.Add(e); };
        var claim = owner.ClaimAddressAsync(asked);
        // Exactly the announce window away: the move's own timer, backoff or window, is gone.
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
        owner.Address.Should().Be(asked);

        await clock.AdvanceAsync(backoff + announce); // past anything the move could still have armed
        owner.Address.Should().Be(asked, "the replaced move must not resume and take the node elsewhere");
        lock (states)
            states.Should().NotContain(e => e.Address == moveCandidate,
                "once replaced, the move neither claims its candidate again nor commits it");
        await moveReport!.ContinueWith(_ => { }).WithTimeout(ShortTimeout);
        moveReport.IsCanceled.Should().BeTrue("the move's task is cancelled, not faulted, so its failure report never runs");
        lock (reported) reported.Should().BeEmpty("a move the application replaced did not fail");
    }

    // Codex and Bugbot on #414, a consequence of the replacement above: the move's announcement
    // may still be waiting for its confirmation when a ClaimAddressAsync for the same address
    // replaces it, and the confirmation callbacks matched the claim in hand by address only. A
    // late failure of the move's frame then faulted the caller's claim, and a late success armed
    // the caller's window before the caller's own announcement was confirmed. Every claim send
    // after the first is held, and each is settled by hand: settling one runs the node's
    // continuation on the settling thread, which posts to the actor, so settling the clock after
    // it proves the actor has handled it.
    [Theory]
    [InlineData(false)] // the move's announcement fails late
    [InlineData(true)]  // the move's announcement is confirmed late
    public async Task A_Late_Confirmation_Of_A_Replaced_Move_Does_Not_Settle_The_Claim_That_Replaced_It(bool moveConfirmed)
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var inner = new CanBusService(busA);
        var service = new HeldClaimSendsService(inner);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x40;
        const byte moveCandidate = 0x80;

        using var owner = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158)) // backoff 150 ms
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await ClaimOnClockAsync(owner, clock, actor, contended, announce); // the first claim send goes through

        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        await clock.AdvanceAsync(backoff);
        await service.WaitForHeldAsync(1, ShortTimeout); // the move announces its candidate, unconfirmed

        var claim = owner.ClaimAddressAsync(moveCandidate);
        await service.WaitForHeldAsync(2, ShortTimeout); // the caller's own announcement, unconfirmed

        service.Settle(0, moveConfirmed);
        await clock.SettleAsync();
        claim.IsCompleted.Should().BeFalse("the replaced move's announcement is not the caller's");
        owner.ClaimState.Should().Be(J1939ClaimState.Claiming);
        (await actor.NextTimerDelayAsync()).Should().BeNull(
            "the caller's window opens on the caller's own confirmation, which has not come");

        service.Settle(1, confirmed: true);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
        owner.Address.Should().Be(moveCandidate);
    }

    // Codex and Bugbot on #153: a ClaimAddressAsync during the backoff before a re-claim meets
    // the in-flight guard -- the claim in hand stays registered through the backoff -- and the
    // re-claim completes for its caller.
    //
    // The Claiming event for the next candidate is raised before that claim is registered, and
    // its continuation runs on the pool. A wall-clock test that claims again from that event
    // can miss the guard: on a slow runner the 150 ms backoff and the announce window both
    // elapse before the second ClaimAddressAsync is processed, the first claim completes, and
    // the second call succeeds. The clock stays put until the backoff timer is armed, which is
    // after the claim is registered, and only then is the second call issued.
    [Fact]
    public async Task A_Claim_During_The_Backoff_Before_A_Reclaim_Faults_And_The_Reclaim_Completes()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);
        var announce = TimeSpan.FromMilliseconds(80);
        const byte contended = 0x81;

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158))
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.Claiming && e.Address == contended + 1) backingOff.TrySetResult(true); };

        var first = node.ClaimAddressAsync(contended); // lost to the winner; the scan moves on after the backoff
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        Func<Task> second = () => node.ClaimAddressAsync(0x90).WithTimeout(ShortTimeout);
        await second.Should().ThrowAsync<InvalidOperationException>();

        await clock.AdvanceAsync(backoff);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await first.WithTimeout(ShortTimeout);
        node.Address.Should().Be((byte)(contended + 1));
    }

    // Codex and Bugbot on #153: a loser that claims again before its delayed Cannot Claim went
    // out does not have it go out -- the new claim's announcement is the newer word on the bus.
    //
    // #171: the loser's actor runs on a VirtualClock so "past the backoff, with room" no longer
    // trusts a wall-clock sleep to have outrun a ~153 ms pseudo-random backoff -- it moves the
    // clock past it deterministically instead.
    [Fact]
    public async Task A_Delayed_Cannot_Claim_Is_Dropped_Once_A_New_Claim_Has_Started()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator
        using var serviceB = new CanBusService(busB);
        var loserActor = clock.NewActor();

        int cannotClaims = 0;
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress) Interlocked.Increment(ref cannotClaims);
        };

        var announce = TimeSpan.FromMilliseconds(80);
        using var winner = J1939Node.Open(busA, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        using var loser = new J1939NodeImpl(serviceB, new J1939NodeOptions(Name(0x000158))
        { ClaimAnnounceTimeout = announce }, ownsService: false, loserActor); // backoff 150 ms
        await winner.ClaimAddressAsync(0x60).WithTimeout(ShortTimeout);

        var lossSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loser.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.CannotClaim) lossSeen.TrySetResult(true); };

        // The claim faults only once its Cannot Claim is on the bus, so the loss is awaited
        // through the state change here -- the exception would come too late to claim inside
        // the backoff it is waiting for. The loss itself is a real wire round trip with
        // `winner` (a wall-clock node), not something blocked on the frozen clock, so it is
        // awaited on the wall clock -- advancing the virtual clock here instead would race
        // ahead of winner's real defensive re-announce and let the loser think it is
        // uncontested. Only the second claim's own completion is blocked on the loser's clock.
        var lost = loser.ClaimAddressAsync(0x60);
        await lossSeen.Task.AsTaskWithTimeout(ShortTimeout);
        var second = loser.ClaimAddressAsync(0x61); // within the backoff, and through the new arbitration
        await clock.RunUntilAsync(second, step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);

        Func<Task> awaitLost = () => lost.WithTimeout(ShortTimeout);
        await awaitLost.Should().ThrowAsync<J1939CannotClaimException>("dropping the Cannot Claim settles the loss that owed it");

        // Past the backoff, with room: the dropped Cannot Claim must never appear. A frame the
        // actor did send still crosses the service and the hub on their own threads, so the
        // negative gets a wall window for it (Bugbot on #185).
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(300));
        await clock.SettleAsync();
        await Task.Delay(WireWindow);
        Volatile.Read(ref cannotClaims).Should().Be(0, "the Cannot Claim was overtaken by the new claim");
        loser.Address.Should().Be(0x61);
    }

    // Codex on #153: the delayed Cannot Claim belongs to the loss that scheduled it. A second
    // claim cancels the first's; when the second loses too, its Cannot Claim waits a full
    // backoff from its own loss rather than the remainder of the first's. Measured on the
    // clock the node schedules against: a wall-clock gap went negative on net48 when the
    // host took the first 150 ms to start the second claim, and the first frame was then
    // scored against the second loss.
    [Fact]
    public async Task A_Second_Loss_Waits_Its_Own_Full_Backoff_Before_Cannot_Claim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x61).WithTimeout(ShortTimeout);

        int cannotClaims = 0;
        var cannotClaimSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress
                && Interlocked.Increment(ref cannotClaims) == 1)
                cannotClaimSeen.TrySetResult(true);
        };

        using var loser = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) }, ownsService: false, actor);

        int losses = 0;
        var firstLoss = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLoss = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loser.AddressClaimChanged += (_, e) =>
        {
            if (e.State != J1939ClaimState.CannotClaim) return;
            if (Interlocked.Increment(ref losses) == 1) firstLoss.TrySetResult(true);
            else secondLoss.TrySetResult(true);
        };

        var first = loser.ClaimAddressAsync(0x61);
        await firstLoss.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        Volatile.Read(ref cannotClaims).Should().Be(0, "the first loss's backoff has not elapsed");

        var second = loser.ClaimAddressAsync(0x61);
        await secondLoss.Task.AsTaskWithTimeout(ShortTimeout);
        Func<Task> awaitFirst = () => first.WithTimeout(ShortTimeout);
        await awaitFirst.Should().ThrowAsync<J1939CannotClaimException>("the second claim drops the first loss's Cannot Claim");

        // A timer left at the remainder of the first backoff would be 50 ms, not 150.
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(149));
        Volatile.Read(ref cannotClaims).Should().Be(0, "the second loss waits its own full backoff");
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        await cannotClaimSeen.Task.AsTaskWithTimeout(ShortTimeout);
        Volatile.Read(ref cannotClaims).Should().Be(1);
        Func<Task> awaitSecond = () => second.WithTimeout(ShortTimeout);
        await awaitSecond.Should().ThrowAsync<J1939CannotClaimException>();
    }

    // Codex on #153: a round waiting its backoff has announced nothing, and answers a Request
    // for Address Claimed by starting -- one announcement, now -- rather than by an
    // announcement of its own with the round's to follow.
    //
    // #171: node's actor runs on a VirtualClock so "past the backoff" is a deterministic advance
    // rather than a 300 ms wall-clock sleep racing a ~153 ms pseudo-random backoff.
    [Fact]
    public async Task A_Request_During_The_Backoff_Starts_The_Round_With_A_Single_Announcement()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var serviceA = new FrameConsumptionCountingBusService(new CanBusService(busA));
        var nodeActor = clock.NewActor();
        const byte contended = 0x81;

        var announce = TimeSpan.FromMilliseconds(80);
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        using var node = new J1939NodeImpl(serviceA, new J1939NodeOptions(Name(0x000158)) // backoff 150 ms
        {
            ClaimAnnounceTimeout = announce,
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, nodeActor);

        int candidateClaims = 0;
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == contended + 1) Interlocked.Increment(ref candidateClaims);
        };
        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.Claiming && e.Address == contended + 1) backingOff.TrySetResult(true); };

        // The initial loss is a real wire round trip with `winner` (a wall-clock node), not
        // something blocked on the frozen clock -- advancing the virtual clock while waiting for
        // it would race ahead of winner's real defensive re-announce. Only the request-driven
        // claim that follows is blocked on node's own clock.
        var claim = node.ClaimAddressAsync(contended);
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        // The request must reach the node's actor before the clock moves, or the claim can
        // finish on its original backoff and prove nothing about the request path (Bugbot on
        // #185): the node's reader hands it over, and a round trip behind that post has run it.
        var requestTaken = serviceA.WaitUntilConsumedAsync(e =>
            J1939Id.Decompose((uint)e.Frame.ID).Pgn == J1939Pgn.Request);
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: J1939Pgn.GlobalAddress),
            new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true));
        await requestTaken.WaitAsync(ShortTimeout);
        await nodeActor.PostAsync(() => 0);

        await clock.RunUntilAsync(claim, step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);
        node.Address.Should().Be((byte)(contended + 1));

        // Past the backoff: a round that still fired would announce again, and its frame would
        // still be crossing the hub when the actor settles, hence the wall window.
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(300));
        await clock.SettleAsync();
        await Task.Delay(WireWindow);
        Volatile.Read(ref candidateClaims).Should().Be(1, "the request started the round, whose announcement is the answer, and nothing announced twice");
    }

    // Codex on #153: the Cannot Claim of a loss is delayed, the exception was not, and a caller
    // that ends a `using` scope on that exception disposed the node inside the backoff -- the
    // frame the loss owed the bus was then never sent at all. ClaimAddressAsync now faults
    // once the frame has gone out, so the loser here disposes as soon as it can and the
    // spectator still sees it.
    //
    // #171: the loser's actor runs on a VirtualClock (the actor is caller-injected, so disposing
    // the node does not dispose it) so "a backoff that survived the dispose would have fired by
    // now" is a deterministic advance instead of a 300 ms wall-clock sleep.
    [Fact]
    public async Task A_Lost_Claim_Faults_Only_Once_Its_Cannot_Claim_Is_On_The_Bus()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator: it outlives the loser
        using var serviceB = new CanBusService(busB);
        var loserActor = clock.NewActor();

        int cannotClaims = 0;
        using var cannotClaimSeen = new SemaphoreSlim(0);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress)
            {
                Interlocked.Increment(ref cannotClaims);
                cannotClaimSeen.Release();
            }
        };

        var announce = TimeSpan.FromMilliseconds(80);
        using var winner = J1939Node.Open(busA, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        using (var loser = new J1939NodeImpl(serviceB, new J1939NodeOptions(Name(0x00015D))
        { ClaimAnnounceTimeout = announce }, ownsService: false, loserActor)) // backoff 153 ms
        {
            var lossSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            loser.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.CannotClaim) lossSeen.TrySetResult(true); };

            // The loss is a real wire round trip with `winner` (a wall-clock node), not
            // something blocked on the frozen clock -- advancing the virtual clock while
            // waiting for it would race ahead of winner's real defensive re-announce. Only the
            // Cannot Claim that follows the loss is blocked on the loser's own backoff timer.
            var claim = loser.ClaimAddressAsync(0x63);
            await lossSeen.Task.AsTaskWithTimeout(ShortTimeout);
            Func<Task> act = () => clock.RunUntilAsync(claim, step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);
            await act.Should().ThrowAsync<J1939CannotClaimException>();
        } // the using a caller ends on the exception

        // The claim faulted once its Cannot Claim was handed to the driver; the spectator's copy
        // still crosses the hub on its own thread, so it is awaited from the observer (Codex on
        // #185).
        (await cannotClaimSeen.WaitAsync(ShortTimeout)).Should().BeTrue(
            "the claim faulted only after its Cannot Claim went out, so disposing on the exception cannot suppress it");

        // A backoff that survived the dispose would have fired by now; its frame gets the same
        // hub crossing, as a wall window after the clock has moved.
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(300));
        await clock.SettleAsync();
        (await cannotClaimSeen.WaitAsync(WireWindow)).Should().BeFalse(
            "a disposed node's backoff must not send a second Cannot Claim");
        Volatile.Read(ref cannotClaims).Should().Be(1);
    }

    // Codex on #153: a Cannot Claim carries the null address, so two nodes answering the same
    // global Request for Address Claimed at the same instant put identical CAN IDs with
    // different NAMEs on the bus. The answer a losing node owes therefore waits the same
    // §4.4.4.3 backoff as the Cannot Claim of the loss itself -- and a request arriving inside
    // that backoff is answered by that one frame, not by an immediate second copy.
    //
    // #171: the loser's actor runs on a VirtualClock. Rather than inferring "the request did not
    // shortcut the backoff" from a Stopwatch delta after the fact, the backoff is bracketed from
    // both sides directly: not yet due one tick short of it, due on the tick itself.
    [Fact]
    public async Task A_Request_During_The_Cannot_Claim_Backoff_Is_Answered_By_That_One_Frame()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var serviceA = new FrameConsumptionCountingBusService(new CanBusService(busA));
        var loserActor = clock.NewActor();
        const byte contended = 0x62;

        int cannotClaims = 0;
        using var cannotClaimSeen = new SemaphoreSlim(0);
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress)
            {
                Interlocked.Increment(ref cannotClaims);
                cannotClaimSeen.Release();
            }
        };
        // The actor's decision is settled by the clock, but the frame it sends still crosses the
        // service and the hub on their own threads (Codex on #185): a positive is awaited from the
        // observer, and each negative gets WireWindow for a frame already on its way.

        var announce = TimeSpan.FromMilliseconds(80);
        var backoff = TimeSpan.FromMilliseconds(153); // this NAME's §4.4.4.3 backoff
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        using var loser = new J1939NodeImpl(serviceA, new J1939NodeOptions(Name(0x00015D))
        { ClaimAnnounceTimeout = announce }, ownsService: false, loserActor);

        var lossSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loser.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.CannotClaim) lossSeen.TrySetResult(true); };

        // The claim's exception arrives with the Cannot Claim itself, so the request has to be
        // sent from the loss, which is the instant the backoff starts. The loss is a real wire
        // round trip with `winner` (a wall-clock node), not something blocked on the frozen
        // clock -- advancing the virtual clock while waiting for it would race ahead of
        // winner's real defensive re-announce.
        var lost = loser.ClaimAddressAsync(contended);
        await lossSeen.Task.AsTaskWithTimeout(ShortTimeout);
        // Arm before you advance: prove the Cannot Claim really is scheduled for this NAME's
        // backoff before the request is allowed to race it.
        await clock.WaitUntilTimerArmedAsync(loserActor, backoff, ShortTimeout);

        // The request must be on the loser's actor before the clock moves, or it could be
        // handled after the Cannot Claim and prove nothing (Bugbot on #185): the node's reader
        // hands it over, which the counting subscription sees, and a round trip behind that
        // post has run it.
        var requestTaken = serviceA.WaitUntilConsumedAsync(e =>
            J1939Id.Decompose((uint)e.Frame.ID).Pgn == J1939Pgn.Request);
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: J1939Pgn.GlobalAddress),
            new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true));
        await requestTaken.WaitAsync(ShortTimeout);
        await loserActor.PostAsync(() => 0);

        // Bracket the backoff from both sides: the request must not shortcut it.
        var epsilon = TimeSpan.FromMilliseconds(1);
        await clock.AdvanceAsync(backoff - epsilon);
        await clock.SettleAsync();
        (await cannotClaimSeen.WaitAsync(WireWindow)).Should().BeFalse("the request did not shortcut the backoff");

        await clock.AdvanceAsync(epsilon);
        await clock.SettleAsync();
        (await cannotClaimSeen.WaitAsync(ShortTimeout)).Should().BeTrue("the backoff has now elapsed and the answer is on the bus");
        Volatile.Read(ref cannotClaims).Should().Be(1);

        Func<Task> awaitLost = () => lost.WithTimeout(ShortTimeout);
        await awaitLost.Should().ThrowAsync<J1939CannotClaimException>();

        // With room for a second copy to show up: the request must not have queued a duplicate.
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        await clock.SettleAsync();
        (await cannotClaimSeen.WaitAsync(WireWindow)).Should().BeFalse("the answer already waiting is the answer to the request");
        Volatile.Read(ref cannotClaims).Should().Be(1);
    }

    // #58: a second ClaimAddressAsync while one is in arbitration faults instead of silently
    // cancelling the first, whose caller is waiting on it.
    [Fact]
    public async Task A_Second_Claim_During_Arbitration_Faults_And_Leaves_The_First_Alone()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var node = J1939Node.Open(bus, new J1939NodeOptions(Name(0x000030)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(200) });

        var first = node.ClaimAddressAsync(0x70);
        Func<Task> second = () => node.ClaimAddressAsync(0x71).WithTimeout(ShortTimeout);
        await second.Should().ThrowAsync<InvalidOperationException>();

        await first.WithTimeout(ShortTimeout);
        node.Address.Should().Be(0x70);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
    }

    // The in-flight guard's other arm: a claim whose caller already cancelled it, whose cancel
    // has not yet been applied on the loop, is over. Claiming again sweeps it instead of
    // faulting. Both posts are made from the loop, so the new claim is queued ahead of the
    // cancel and runs while the cancelled task is already complete and the announce has not
    // been confirmed -- the pending claim's deadline is still null.
    [Fact]
    public async Task A_Cancelled_Claim_Not_Yet_Confirmed_Is_Swept_When_Claiming_Again()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var raw = new CanBusService(busA);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        using var cts = new CancellationTokenSource();

        var first = node.ClaimAddressAsync(0x10, cts.Token);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);

        var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? second = null;
        node.MessageReceived += (_, msg) =>
        {
            if (msg.Pgn != 0xFEE9u || second is not null) return;
            second = node.ClaimAddressAsync(0x11); // queued ahead of the cancel
            cts.Cancel();
            ran.TrySetResult(true);
        };
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, 0xFEE9u, sourceAddress: 0x22),
            new byte[] { 0x11, 0x22 }, isExtendedFrame: true));

        await ran.Task.AsTaskWithTimeout(ShortTimeout);
        await second!.WithTimeout(ShortTimeout);
        node.Address.Should().Be(0x11);
        Func<Task> awaitFirst = () => first.WithTimeout(ShortTimeout);
        await awaitFirst.Should().ThrowAsync<OperationCanceledException>();
        scripted.ReleaseConfirmed();
    }

    // Same sweep once the cancelled claim is the one waiting out a re-claim backoff, so the
    // deadline in hand is the backoff timer rather than null.
    [Fact]
    public async Task A_Cancelled_Claim_Waiting_Out_Its_Backoff_Is_Swept_When_Claiming_Again()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        const byte contended = 0x81;

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        using var node = J1939Node.Open(busA, new J1939NodeOptions(Name(0x000158))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });
        using var cts = new CancellationTokenSource();

        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? second = null;
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claiming && e.Address == contended + 1)
                backingOff.TrySetResult(true);
        };
        node.MessageReceived += (_, msg) =>
        {
            if (msg.Pgn != 0xFEE9u || second is not null) return;
            second = node.ClaimAddressAsync(0x40);
            cts.Cancel();
            ran.TrySetResult(true);
        };

        var first = node.ClaimAddressAsync(contended, cts.Token);
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        // The Claiming transition is raised before the backoff claim is registered. The frame
        // is handled on a later turn, which is the first moment the deadline is the backoff.
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, 0xFEE9u, sourceAddress: 0x22),
            new byte[] { 0x11, 0x22 }, isExtendedFrame: true));

        await ran.Task.AsTaskWithTimeout(ShortTimeout);
        await second!.WithTimeout(ShortTimeout);
        node.Address.Should().Be(0x40);
        Func<Task> awaitFirst = () => first.WithTimeout(ShortTimeout);
        await awaitFirst.Should().ThrowAsync<OperationCanceledException>();
    }

    // A Request for Address Claimed while a round is in arbitration -- announced, not waiting
    // out a backoff -- is answered by sending that claim again.
    [Fact]
    public async Task A_Request_During_Arbitration_Is_Answered_By_Reannouncing_The_Claim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var timeout = TimeSpan.FromMilliseconds(200);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = timeout }, ownsService: false, actor);

        const byte preferred = 0x40;
        int claims = 0;
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn) || fields.SourceAddress != preferred) return;
            var n = Interlocked.Increment(ref claims);
            if (n == 1) first.TrySetResult(true);
            if (n == 2) second.TrySetResult(true);
        };

        var claim = node.ClaimAddressAsync(preferred);
        await first.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, timeout, ShortTimeout);
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: J1939Pgn.GlobalAddress),
            new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true));
        await second.Task.AsTaskWithTimeout(ShortTimeout);
        Volatile.Read(ref claims).Should().Be(2, "the request re-announced the claim already in arbitration");

        await clock.AdvanceAsync(timeout);
        await claim.WithTimeout(ShortTimeout);
        node.Address.Should().Be(preferred);
    }

    // A peer that claims the candidate we are backing off toward, and loses the NAME comparison,
    // starts that round now. The announcement is on the bus while the backoff timer is still
    // armed, which a round that waited the backoff out would not have sent yet.
    [Fact]
    public async Task A_Weaker_Claim_During_The_Backoff_Starts_The_Round()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x81;

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);

        var nodeName = Name(0x000158); // backoff 150 ms
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(nodeName)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claiming && e.Address == contended + 1) backingOff.TrySetResult(true);
        };
        var announced = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == contended + 1
                && e.CanFrame.Data.Length >= 8
                && J1939Name.FromBytes(e.CanFrame.Data.ToArray()).Value == nodeName.Value)
                announced.TrySetResult(true);
        };

        var claim = node.ClaimAddressAsync(contended);
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);

        var weaker = Name(0x000400); // numerically higher: loses to nodeName
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.AddressClaimed, sourceAddress: (byte)(contended + 1), destinationAddress: J1939Pgn.GlobalAddress),
            weaker.ToBytes(), isExtendedFrame: true));

        await announced.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, TimeSpan.FromMilliseconds(80), ShortTimeout);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(80));
        await claim.WithTimeout(ShortTimeout);
        node.Address.Should().Be((byte)(contended + 1));
    }

    // Disposing during the backoff leaves the timer armed on an injected actor. When it fires,
    // the node is already disposed and the Cannot Claim is not sent.
    [Fact]
    public async Task A_Backoff_That_Fires_After_Dispose_Sends_No_Cannot_Claim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);

        int cannotClaims = 0;
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress)
                Interlocked.Increment(ref cannotClaims);
        };

        Task claim;
        using (var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) }, ownsService: false, actor))
        {
            var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true); };
            claim = node.ClaimAddressAsync(0x63);
            await lost.Task.AsTaskWithTimeout(ShortTimeout);
            await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
        }

        await clock.AdvanceAsync(backoff);
        Volatile.Read(ref cannotClaims).Should().Be(0, "a backoff that fires after dispose does not send the Cannot Claim");
        Func<Task> awaitClaim = () => claim.WithTimeout(ShortTimeout);
        await awaitClaim.Should().ThrowAsync<J1939CannotClaimException>();
    }

    // The announce's confirmation is a failure: the claim faults and the address is not taken.
    [Fact]
    public async Task A_Rejected_Address_Claim_Transmit_Faults_The_Claim()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.RejectClaims);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        Func<Task> act = () => node.ClaimAddressAsync(0x10).WithTimeout(ShortTimeout);
        var thrown = await act.Should().ThrowAsync<J1939NodeException>();
        thrown.Which.Should().NotBeOfType<J1939CannotClaimException>();
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);
        node.Address.Should().BeNull();
    }

    // The announce's confirmation throws: the claim faults with that exception wrapped.
    [Fact]
    public async Task A_Throwing_Address_Claim_Transmit_Faults_The_Claim()
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.ThrowOnClaims);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        Func<Task> act = () => node.ClaimAddressAsync(0x10).WithTimeout(ShortTimeout);
        var thrown = await act.Should().ThrowAsync<J1939NodeException>();
        thrown.Which.InnerException.Should().BeOfType<InvalidOperationException>();
        node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);
    }

    // The confirmation arrives after the node has been disposed: posting it back finds no loop.
    [Theory]
    [InlineData(ScriptedClaimBus.ReleaseKind.Confirmed)]
    [InlineData(ScriptedClaimBus.ReleaseKind.Rejected)]
    [InlineData(ScriptedClaimBus.ReleaseKind.Throw)]
    public async Task A_Claim_Confirmation_That_Arrives_After_Dispose_Is_Dropped(ScriptedClaimBus.ReleaseKind release)
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var raw = new CanBusService(bus);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldFirstClaim);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        var claim = node.ClaimAddressAsync(0x10);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        node.Dispose();
        scripted.Release(release);
        Func<Task> act = () => claim.WithTimeout(ShortTimeout);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    // Codex on #153: the loss must not fault on the same actor turn that only started the
    // Cannot Claim. SendConfirmedAsync here does not return until released, so the handoff has not
    // happened. A post queued behind that turn sees the claim still incomplete -- completing
    // it beside the fire-and-forget start would already have faulted it. Releasing forwards
    // the frame, and only then does the claim fault.
    [Fact]
    public async Task A_Lost_Claim_Faults_Only_After_The_Cannot_Claim_Handoff()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2);
        using var raw = new CanBusService(busA);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldCannotClaim);
        using var actor = new ProtocolActor();

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(Name(0x00005F)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) }, ownsService: false, actor);

        var onBus = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reclaimed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn)) return;
            if (fields.SourceAddress == J1939Pgn.NullAddress) onBus.TrySetResult(true);
            else if (fields.SourceAddress == 0x11) reclaimed.TrySetResult(true);
        };

        var claim = node.ClaimAddressAsync(0x63);
        await scripted.Held.AsTaskWithTimeout(ShortTimeout);
        // The turn that started the send has finished: a loss completed beside that start is
        // already faulted, and one completed from the send's continuation is not.
        await actor.PostAsync(() => { }).WithTimeout(ShortTimeout);
        claim.IsCompleted.Should().BeFalse("the loss is not faulted while the Cannot Claim handoff is still pending");

        // A claim started while that handoff is outstanding does not answer the loss either.
        // Answering it here would let the caller dispose on the exception and suppress the frame.
        var reclaim = node.ClaimAddressAsync(0x11);
        await reclaimed.Task.AsTaskWithTimeout(ShortTimeout);
        claim.IsCompleted.Should().BeFalse("a claim started during the handoff does not fault the loss");

        scripted.ReleaseConfirmed();
        await onBus.Task.AsTaskWithTimeout(ShortTimeout);
        Func<Task> act = () => claim.WithTimeout(ShortTimeout);
        await act.Should().ThrowAsync<J1939CannotClaimException>();
        await reclaim.WithTimeout(ShortTimeout);
    }

    // Codex and Bugbot on #153: the handoff continuation must fault the loss that started
    // that send. Claim B is allowed while A's Cannot Claim is still inside SendConfirmedAsync,
    // and B can lose — and park its own Cannot Claim — before A's send returns. Releasing
    // A completes A only; B stays incomplete until its own send is released.
    //
    // #362: the node's 80 ms announce window used to run on the wall clock, and B loses only
    // when the winner's defence reaches it. A host that delayed that defence past the window
    // let B claim the address on its own timer -- and then lose it to the defence, which sends
    // a second Cannot Claim all the same -- so B was complete where the test says it waits. On
    // a clock the test holds and never moves, the window cannot close: every outcome here is
    // driven by frames and by the releases, which is what the test is about.
    [Fact]
    public async Task A_Second_Loss_During_The_First_Cannot_Claim_Handoff_Faults_Each_Claim_On_Its_Own_Send()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2);
        using var raw = new CanBusService(busA);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldCannotClaim);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        using var node = new J1939NodeImpl(scripted, new J1939NodeOptions(Name(0x00005F)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) }, // backoff 0
            ownsService: false, clock.NewActor());

        int cannotClaims = 0;
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress)
                Interlocked.Increment(ref cannotClaims);
        };

        var first = node.ClaimAddressAsync(0x63);
        await scripted.WaitForCannotClaimsAsync(1, ShortTimeout);
        first.IsCompleted.Should().BeFalse();

        var second = node.ClaimAddressAsync(0x63);
        await scripted.WaitForCannotClaimsAsync(2, ShortTimeout);
        first.IsCompleted.Should().BeFalse("A's handoff has not finished");
        second.IsCompleted.Should().BeFalse("B is waiting on its own Cannot Claim, not A's");

        scripted.ReleaseConfirmed();
        Func<Task> awaitFirst = () => first.WithTimeout(ShortTimeout);
        await awaitFirst.Should().ThrowAsync<J1939CannotClaimException>();
        second.IsCompleted.Should().BeFalse("releasing A's send must not fault B");
        Volatile.Read(ref cannotClaims).Should().Be(1);

        scripted.ReleaseConfirmed();
        Func<Task> awaitSecond = () => second.WithTimeout(ShortTimeout);
        await awaitSecond.Should().ThrowAsync<J1939CannotClaimException>();
        Volatile.Read(ref cannotClaims).Should().Be(2);
    }

    // The handoff posts back onto the actor. Disposing the node while SendConfirmedAsync is still
    // parked tears that actor down; the post finds nothing to tell and must not escape the
    // fire-and-forget send. Dispose itself still settles the waiting claim.
    [Fact]
    public async Task A_Cannot_Claim_Handoff_That_Arrives_After_Dispose_Is_Dropped()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var raw = new CanBusService(busA);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldCannotClaim);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(0x00005F)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        Exception? background = null;
        node.BackgroundExceptionOccurred += (_, ex) => background = ex;

        var claim = node.ClaimAddressAsync(0x63);
        await scripted.WaitForCannotClaimsAsync(1, ShortTimeout);
        node.Dispose();
        scripted.ReleaseConfirmed();

        Func<Task> act = () => claim.WithTimeout(ShortTimeout);
        await act.Should().ThrowAsync<J1939CannotClaimException>();
        (background is ObjectDisposedException).Should().BeFalse("a disposed actor is not a failed transmit");
    }

    // Bugbot on #153: once a second loss has started its own Cannot Claim, `_lostClaim` no
    // longer points at the first. Dispose used to settle only that field, and the first
    // continuation never runs once the actor is gone. Both callers still have to finish.
    [Fact]
    public async Task A_Dispose_During_Overlapping_Cannot_Claim_Handoffs_Settles_Both_Claims()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var raw = new CanBusService(busA);
        using var scripted = new ScriptedClaimBus(raw, ScriptedClaimBus.Script.HoldCannotClaim);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(0x00005F)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        Exception? background = null;
        node.BackgroundExceptionOccurred += (_, ex) => background = ex;

        var first = node.ClaimAddressAsync(0x63);
        await scripted.WaitForCannotClaimsAsync(1, ShortTimeout);
        var second = node.ClaimAddressAsync(0x63);
        await scripted.WaitForCannotClaimsAsync(2, ShortTimeout);
        first.IsCompleted.Should().BeFalse();
        second.IsCompleted.Should().BeFalse();

        node.Dispose();
        scripted.ReleaseConfirmed();
        scripted.ReleaseConfirmed();

        Func<Task> awaitFirst = () => first.WithTimeout(ShortTimeout);
        Func<Task> awaitSecond = () => second.WithTimeout(ShortTimeout);
        await awaitFirst.Should().ThrowAsync<J1939CannotClaimException>();
        await awaitSecond.Should().ThrowAsync<J1939CannotClaimException>();
        (background is ObjectDisposedException).Should().BeFalse("a disposed actor is not a failed transmit");
    }

    // The callback is the second line: every transition disposes the backoff before it
    // leaves CannotClaim, so this runs only when the callback was already due. Moving the
    // state on the actor, with the deadline still armed, is that interleaving. Neither
    // Claimed nor Claiming may still put SA 0xFE on the bus; the waiting loss is settled.
    [Theory]
    [InlineData(J1939ClaimState.Claimed)]
    [InlineData(J1939ClaimState.Claiming)]
    public async Task A_Cannot_Claim_Backoff_That_Fires_After_The_Node_Moved_On_Sends_Nothing(J1939ClaimState movedTo)
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);

        int cannotClaims = 0;
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress)
                Interlocked.Increment(ref cannotClaims);
        };

        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x000158)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) }, ownsService: false, actor);
        var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.CannotClaim) lost.TrySetResult(true); };

        var claim = node.ClaimAddressAsync(0x63);
        await lost.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);

        var state = typeof(J1939NodeImpl).GetField("_claimStateStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await actor.PostAsync(() => state.SetValue(node, (int)movedTo));
        await clock.AdvanceAsync(backoff);

        Volatile.Read(ref cannotClaims).Should().Be(0, "a Cannot Claim after the node moved on would retract the newer claim");
        Func<Task> awaitClaim = () => claim.WithTimeout(ShortTimeout);
        await awaitClaim.Should().ThrowAsync<J1939CannotClaimException>();
    }

    // The delayed round runs only while it is still the claim in hand and its caller has not
    // already finished. Both exits are the second line for a deadline Dispose lost to: the
    // timer fires anyway. Each is forced on the actor before the clock moves, so the round
    // must not announce.
    [Fact]
    public async Task A_Backoff_Round_Does_Not_Start_Once_Its_Claim_Is_No_Longer_In_Hand()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x81;

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);

        var nodeName = Name(0x000158);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(nodeName)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        int announcements = 0;
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == contended + 1
                && e.CanFrame.Data.Length >= 8
                && J1939Name.FromBytes(e.CanFrame.Data.ToArray()).Value == nodeName.Value)
                Interlocked.Increment(ref announcements);
        };

        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claiming && e.Address == contended + 1) backingOff.TrySetResult(true);
        };

        var claim = node.ClaimAddressAsync(contended);
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);

        var pendingField = typeof(J1939NodeImpl).GetField("_pendingClaim", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = pendingField.GetValue(node)!;
        var tcs = (TaskCompletionSource<object?>)pending.GetType().GetProperty("Tcs")!.GetValue(pending)!;
        await actor.PostAsync(() => pendingField.SetValue(node, null));
        await clock.AdvanceAsync(backoff);
        Volatile.Read(ref announcements).Should().Be(0, "the round in hand is no longer the one the backoff was armed for");
        tcs.TrySetCanceled();
        Func<Task> awaitClaim = () => claim.WithTimeout(ShortTimeout);
        await awaitClaim.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_Backoff_Round_Does_Not_Start_Once_Its_Caller_Has_Finished()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var backoff = TimeSpan.FromMilliseconds(150);
        const byte contended = 0x81;

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);

        var nodeName = Name(0x000158);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(nodeName)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        }, ownsService: false, actor);

        int announcements = 0;
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == contended + 1
                && e.CanFrame.Data.Length >= 8
                && J1939Name.FromBytes(e.CanFrame.Data.ToArray()).Value == nodeName.Value)
                Interlocked.Increment(ref announcements);
        };

        var backingOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claiming && e.Address == contended + 1) backingOff.TrySetResult(true);
        };

        var claim = node.ClaimAddressAsync(contended);
        await backingOff.Task.AsTaskWithTimeout(ShortTimeout);
        await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);

        var pending = typeof(J1939NodeImpl).GetField("_pendingClaim", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(node)!;
        var tcs = (TaskCompletionSource<object?>)pending.GetType().GetProperty("Tcs")!.GetValue(pending)!;
        await actor.PostAsync(() => tcs.TrySetCanceled());
        await clock.AdvanceAsync(backoff);
        Volatile.Read(ref announcements).Should().Be(0, "the caller has already finished; the delayed round must not announce");
        Func<Task> awaitClaim = () => claim.WithTimeout(ShortTimeout);
        await awaitClaim.Should().ThrowAsync<OperationCanceledException>();
    }

    // A Cannot Claim is fire-and-forget. A driver that rejects it, or throws, surfaces on the
    // background channel; the claim itself still faults as a loss.
    [Theory]
    [InlineData(ScriptedClaimBus.Script.RejectCannotClaim, typeof(J1939NodeException))]
    [InlineData(ScriptedClaimBus.Script.ThrowOnCannotClaim, typeof(InvalidOperationException))]
    public async Task A_Failed_Cannot_Claim_Transmit_Surfaces_In_The_Background(ScriptedClaimBus.Script script, Type exceptionType)
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var raw = new CanBusService(busA);
        using var scripted = new ScriptedClaimBus(raw, script);

        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });
        await winner.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        using var node = J1939Node.Open(scripted, new J1939NodeOptions(Name(0x00005F)) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) }); // backoff 0

        var background = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => background.TrySetResult(ex);

        Func<Task> act = () => node.ClaimAddressAsync(0x63).WithTimeout(ShortTimeout);
        await act.Should().ThrowAsync<J1939CannotClaimException>();
        var surfaced = await background.Task.AsTaskWithTimeout(ShortTimeout);
        surfaced.Should().BeOfType(exceptionType);
    }

    // ---------------------------------------------------------------------------------------
    // #34 (SAE J1939-81 §4.2.2): a Request for PGN 0xEE00 is answered by the node itself —
    // with its Address Claimed while it holds an address, with Cannot-Claim (SA 0xFE) while it
    // holds none — so a network-management tool scanning the bus sees it. The request still
    // reaches the application through MessageReceived.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task RequestForAddressClaimed_IsAnsweredWithTheClaim_OrCannotClaimWhenUnclaimed()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // the scanning tool
        var nodeName = Name(0x0000CC);
        using var node = J1939Node.Open(busA, new J1939NodeOptions(nodeName) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        var claims = Channel.CreateUnbounded<(byte Sa, ulong Name)>();
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && e.CanFrame.Data.Length >= 8)
                claims.Writer.TryWrite((fields.SourceAddress, BitConverter.ToUInt64(e.CanFrame.Data.ToArray(), 0)));
        };
        async Task<(byte Sa, ulong Name)> NextClaimAsync()
            => await claims.Reader.ReadAsync(new CancellationTokenSource(ShortTimeout).Token);
        void Request() => busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: J1939Pgn.GlobalAddress),
            new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true));

        // Unclaimed: Cannot-Claim.
        var seen = WaitForMessageAsync(node, m => J1939Pgn.IsRequest(m.Pgn), ShortTimeout);
        Request();
        (await NextClaimAsync()).Should().Be((J1939Pgn.NullAddress, nodeName.Value), "a node without an address answers Cannot-Claim");
        (await seen).SourceAddress.Should().Be((byte)0x20, "the request still reaches the application");

        // Claimed: the claim itself.
        await node.ClaimAddressAsync(0x80).WithTimeout(ShortTimeout);
        while (claims.Reader.TryRead(out _)) { } // the claim announcement of the arbitration
        Request();
        (await NextClaimAsync()).Should().Be(((byte)0x80, nodeName.Value), "a node with an address answers with its Address Claimed");
    }

    // #355 (the previous review's M4): every Request above is global. SAE J1939-21 lets a Request
    // be addressed to one CA, and a tool that saw this node's claim asks it by its address; the
    // node answers that one the same way. Counted rather than read in order, so the arbitration's
    // own announcement cannot be mistaken for the answer.
    [Fact]
    public async Task A_Request_For_Address_Claimed_Directed_At_The_Claimed_Address_Is_Answered()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // the scanning tool
        var nodeName = Name(0x0000CC);
        using var node = J1939Node.Open(busA, new J1939NodeOptions(nodeName) { ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80) });

        int claimsAt80 = 0;
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame || e.CanFrame.Data.Length < 8) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == 0x80
                && BitConverter.ToUInt64(e.CanFrame.Data.ToArray(), 0) == nodeName.Value)
                Interlocked.Increment(ref claimsAt80);
        };
        await node.ClaimAddressAsync(0x80).WithTimeout(ShortTimeout);
        await WaitForAnnouncesAsync(() => Volatile.Read(ref claimsAt80), 1); // the arbitration's announcement

        var seen = WaitForMessageAsync(node, m => J1939Pgn.IsRequest(m.Pgn), ShortTimeout);
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: 0x80),
            new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true));

        await WaitForAnnouncesAsync(() => Volatile.Read(ref claimsAt80), 2);
        (await seen).DestinationAddress.Should().Be((byte)0x80, "the directed request still reaches the application");
    }

    // #355 (J-2), the open half pinned: a Request for Address Claimed directed at the address the
    // node is still arbitrating for is not answered, because the node holds no address in that
    // window. Whether SAE J1939-81 wants it answered is open (the review cited §4.2.2 from
    // memory; the text has not been checked), so the behaviour stays and the README says so --
    // this test makes a change to it a deliberate one. The directed request is followed by a
    // global one, which is answered; both are handled on the actor in the order they arrived, and
    // an answer's transmit starts inside the turn that decides it, so when the global request
    // reaches MessageReceived every answer either request got has been counted.
    [Fact]
    public async Task A_Request_For_Address_Claimed_Directed_At_The_Address_In_Arbitration_Is_Not_Answered()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // the scanning tool
        using var inner = new CanBusService(busA);
        var service = new ClaimSendCountingService(inner);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        const byte pending = 0x80;
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(0x0000CC)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);

        var claim = node.ClaimAddressAsync(pending);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout); // announced and confirmed; the window is open
        node.ClaimState.Should().Be(J1939ClaimState.Claiming);
        service.ClaimSends.Should().Be(1, "the arbitration's own announcement");

        var atGlobalRequest = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.MessageReceived += (_, m) =>
        {
            if (J1939Pgn.IsRequest(m.Pgn) && m.DestinationAddress == J1939Pgn.GlobalAddress)
                atGlobalRequest.TrySetResult(service.ClaimSends);
        };
        foreach (var destination in new[] { pending, J1939Pgn.GlobalAddress })
        {
            busB.Transmit(CanFrame.Classic(
                (int)J1939Id.ComposePgn(6, J1939Pgn.Request, sourceAddress: 0x20, destinationAddress: destination),
                new byte[] { 0x00, 0xEE, 0x00 }, isExtendedFrame: true));
        }

        (await atGlobalRequest.Task.AsTaskWithTimeout(ShortTimeout)).Should().Be(2,
            "the global request is answered by re-announcing the claim, the directed one before it is not answered at all");

        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
    }

    // #355 (J12, decided on #397 as option (b)): ReceiveBufferCapacity sized an inbox no public
    // member read, so a node retained up to that many payloads for nobody. The inbox is gone, and
    // the option is [Obsolete] until 2.0 removes it (#299). It is still validated: a
    // configuration that was refused is not quietly accepted now.
    [Fact]
    public void ReceiveBufferCapacity_Is_Obsolete_And_Still_Validated()
    {
        var obsolete = typeof(J1939NodeOptions).GetProperty("ReceiveBufferCapacity")!.GetCustomAttribute<ObsoleteAttribute>();
        obsolete.Should().NotBeNull();
        obsolete!.Message.Should().Contain("MessageReceived").And.Contain("2.0");

#pragma warning disable CS0618 // the obsolete option is what is under test
        var refused = new J1939NodeOptions(Name(1)) { ReceiveBufferCapacity = 0 };
#pragma warning restore CS0618
        Action validate = () => refused.Validate();
        validate.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("ReceiveBufferCapacity");
    }

    // ---------------------------------------------------------------------------------------
    // #35 (SAE J1939-81 §4.5): a node that loses its address after a successful claim moves to
    // another address when it is arbitrary-address capable — the same scan a contested first
    // claim runs — instead of going Cannot-Claim and silent. The peer contests 0x80 only.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task LosingAClaimedAddress_ArbitraryCapableNodeClaimsAnotherOne()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        var nodeName = Name(0x0000BB);
        var peerName = Name(0x000001); // numerically lower: wins
        using var node = J1939Node.Open(busA, new J1939NodeOptions(nodeName)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        });
        var claimed81 = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) =>
        {
            if (e.State == J1939ClaimState.Claimed && e.Address == 0x81) claimed81.TrySetResult(e);
        };
        var cannotClaims = 0;
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == J1939Pgn.NullAddress) Interlocked.Increment(ref cannotClaims);
        };

        await node.ClaimAddressAsync(0x80).WithTimeout(ShortTimeout);
        node.Address.Should().Be((byte)0x80);

        // A higher-priority NAME takes 0x80 after the fact.
        busB.Transmit(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, J1939Pgn.AddressClaimed, 0x80, J1939Pgn.GlobalAddress),
            BitConverter.GetBytes(peerName.Value), isExtendedFrame: true));

        await claimed81.Task.AsTaskWithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x81, "the node moved to the next free address of the arbitrary field");
        Volatile.Read(ref cannotClaims).Should().Be(0, "it never went Cannot-Claim");
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-004 (arbitrary-address fallback, J1939-81 §4.5): after losing the preferred
    // address to a higher-priority NAME, an arbitrary-capable node retries with the next
    // candidate from the arbitrary field and claims it instead of going Cannot-Claim.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task AddressClaim_ArbitraryFallback_ClaimsNextFreeAddress()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        var nodeName = Name(0x0000BB);
        var peerName = Name(0x000001); // numerically lower ⇒ wins every contest it enters
        var opts = new J1939NodeOptions(nodeName)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        };
        using var node = J1939Node.Open(busA, opts);

        // Fake peer: contest only the preferred address 0x80 (claims it with a lower NAME),
        // stay silent on every other candidate.
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0x80 || !J1939Pgn.IsAddressClaim(fields.Pgn)) return;
            if (e.CanFrame.Data.Length < 8) return;
            var claimerName = J1939Name.Decompose(BitConverter.ToUInt64(e.CanFrame.Data.ToArray(), 0));
            if (claimerName.Value != nodeName.Value) return;
            busB.Transmit(CanFrame.Classic(
                (int)J1939Id.ComposePgn(6, 0xEE00u, 0x80, J1939Pgn.GlobalAddress),
                BitConverter.GetBytes(peerName.Value), isExtendedFrame: true));
        };

        await node.ClaimAddressAsync(0x80).WithTimeout(ShortTimeout);

        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x81,
            "after losing 0x80 the node must retry with the next arbitrary-field candidate (J1939-81 §4.5)");
    }

    // #355 (the previous review's M5): every test above sets EnableArbitraryAddressClaiming. Left
    // null, the option defers to the NAME's Arbitrary Address Capable bit (J1939-81 §4.5.1), and
    // a NAME carrying it moves on after a lost contest instead of going Cannot Claim. On a clock
    // the test holds: the contest is put on the wire once the window is armed, so the window
    // cannot close first.
    [Fact]
    public async Task A_Name_With_The_Arbitrary_Address_Capable_Bit_Scans_Without_The_Option()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var nodeName = new J1939Name(identityNumber: 0x0000BB, manufacturerCode: 0x100, ecuInstance: 0,
            functionInstance: 0, function: 0x81, reserved: false, vehicleSystem: 0, vehicleSystemInstance: 0,
            industryGroup: 0, arbitraryAddressCapable: true);
        var backoff = TimeSpan.FromMilliseconds((nodeName.ToBytes().Sum(b => (int)b) & 0xFF) * 0.6);
        var options = new J1939NodeOptions(nodeName) { ClaimAnnounceTimeout = announce };
        options.EnableArbitraryAddressClaiming.Should().BeNull("the NAME bit is what is under test");
        using var node = new J1939NodeImpl(service, options, ownsService: false, actor);
        var moving = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.Claiming && e.Address == 0x81) moving.TrySetResult(true); };

        var claim = node.ClaimAddressAsync(0x80);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        busB.Transmit(AddressClaim(sourceAddress: 0x80, Name(0x000001).ToBytes()));
        await moving.Task.AsTaskWithTimeout(ShortTimeout);

        if (backoff > TimeSpan.Zero)
        {
            await clock.WaitUntilTimerArmedAsync(actor, backoff, ShortTimeout);
            await clock.AdvanceAsync(backoff);
        }
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
        node.Address.Should().Be((byte)0x81, "the NAME is arbitrary-address capable, so the lost contest moves it on");
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-004 (SRS verification "all addresses taken"): a peer that contests EVERY
    // candidate drives the arbitrary-address scan to exhaustion — the node must then signal
    // Cannot-Claim (SA=0xFE) exactly as if no fallback existed.
    // ---------------------------------------------------------------------------------------
    //
    // #362: each of the scan's rounds is lost only when the fake peer's contest reaches the
    // node, and on the wall clock the node's 80 ms announce window ran meanwhile -- a host
    // stall of that length in any one of the rounds let the node claim the candidate instead.
    // The node now runs on a clock the test holds and never moves, so no window can close and
    // the scan is driven by the contests alone, as the subject requires. The run takes tens of
    // milliseconds; 15 s bounds a hang, not the scan.
    [Fact]
    public async Task AddressClaim_ArbitraryFallback_ExhaustsField_ThenCannotClaim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator for the final Cannot-Claim broadcast
        using var service = new CanBusService(busA);

        // A NAME whose §4.4.4.3 backoff is zero (the bytes sum to 256, low byte 0): the scan
        // pays the backoff before every one of its 120 rounds, and this test's subject is the
        // exhaustion, not the delay -- with a 56 ms backoff it took 13 s more (#153). On the
        // frozen clock a non-zero backoff would never elapse at all.
        var nodeName = Name(0x00005F);
        var peerName = Name(0x000001);
        var opts = new J1939NodeOptions(nodeName)
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            EnableArbitraryAddressClaiming = true,
        };
        using var node = new J1939NodeImpl(service, opts, ownsService: false, clock.NewActor());

        var cannotClaimSeen = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimsPerAddress = new int[256];
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn)) return;
            if (fields.SourceAddress == J1939Pgn.NullAddress)
                cannotClaimSeen.TrySetResult(null);
            else if (e.CanFrame.Data.ToArray().SequenceEqual(nodeName.ToBytes()))
                Interlocked.Increment(ref claimsPerAddress[fields.SourceAddress]);
        };

        // Fake peer: contest EVERY address in the arbitrary field the node tries.
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (!J1939Pgn.IsAddressClaim(fields.Pgn)) return;
            var sa = fields.SourceAddress;
            if (sa is < 0x80 or > 0xF7) return;
            if (e.CanFrame.Data.Length < 8) return;
            var claimerName = J1939Name.Decompose(BitConverter.ToUInt64(e.CanFrame.Data.ToArray(), 0));
            if (claimerName.Value != nodeName.Value) return;
            busB.Transmit(CanFrame.Classic(
                (int)J1939Id.ComposePgn(6, 0xEE00u, sa, J1939Pgn.GlobalAddress),
                BitConverter.GetBytes(peerName.Value), isExtendedFrame: true));
        };

        Func<Task> act = () => node.ClaimAddressAsync(0x80).WithTimeout(TimeSpan.FromSeconds(15));
        var ex = (await act.Should().ThrowAsync<J1939CannotClaimException>()).Which;
        // The address the caller asked for, not the last candidate the scan tried (0xF7): it
        // read 0x80 before #355 only because the scan wrapped round and lost 0x80 a second time.
        ex.PreferredAddress.Should().Be((byte)0x80);
        node.ClaimState.Should().Be(J1939ClaimState.CannotClaim);
        node.Address.Should().BeNull();

        await cannotClaimSeen.Task.AsTaskWithTimeout(ShortTimeout);

        // #355 (J-6): one claim per address of the field, the lost 0x80 included -- the scan
        // starts from the address it lost and does not wrap round to claim it a second time.
        // The spectator saw the Cannot Claim, sent after the last round's claim, so every claim
        // has been counted.
        Enumerable.Range(0x80, 0xF7 - 0x80 + 1).Select(sa => Volatile.Read(ref claimsPerAddress[sa]))
            .Should().OnlyContain(n => n == 1, "the scan tries each of the 120 field addresses exactly once");
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-005: Request-PGN (PGN 0xEA00) send/receive.
    // ---------------------------------------------------------------------------------------

    // A requester sends Request-PGN(0xFEF1) to the global address; the responder application
    // observes the request on MessageReceived and answers with the requested PGN. The
    // requester's inbox then sees the answer.
    [Fact]
    public async Task RequestPgn_ResponderReceivesAndAppReplies()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        using var requester = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        using var responder = J1939Node.Open(busB, new J1939NodeOptions(Name(2)));

        await requester.ClaimAddressAsync(0x71).WithTimeout(ShortTimeout);
        await responder.ClaimAddressAsync(0x72).WithTimeout(ShortTimeout);

        const uint requestedPgn = 0xFEF1u;
        var answerPayload = new byte[] { 0x01, 0x02, 0x03 };

        // Responder listens for Request-PGN and answers with the requested PGN.
        responder.MessageReceived += async (_, msg) =>
        {
            if (msg.Pgn != J1939Pgn.Request) return;
            if (msg.Payload.Length < 3) return;
            uint askedFor = (uint)(msg.Payload.Span[0]
                | (msg.Payload.Span[1] << 8)
                | (msg.Payload.Span[2] << 16));
            if (askedFor != requestedPgn) return;
            try
            {
                await responder.SendAsync(new J1939Message(requestedPgn, answerPayload));
            }
            catch { /* observed via BackgroundExceptionOccurred */ }
        };

        var answerTask = WaitForMessageAsync(requester,
            m => m.Pgn == requestedPgn && m.SourceAddress == 0x72,
            ShortTimeout);

        await requester.RequestPgnAsync(requestedPgn).WithTimeout(ShortTimeout);
        var answer = await answerTask;
        answer.Payload.ToArray().Should().Equal(answerPayload);
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-006: > 8-byte payload routes through J1939-TP; <= 8-byte payload is direct.
    // ---------------------------------------------------------------------------------------

    // A ≤ 8-byte payload MUST NOT trigger any TP.CM/TP.DT frame on the bus; instead exactly
    // one direct 29-bit frame carries the PGN.
    [Fact]
    public async Task Send_SmallPayload_UsesSingleFramePath()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var spectator = Open(session, 2);

        using var sender = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        await sender.ClaimAddressAsync(0x81).WithTimeout(ShortTimeout);

        int tpFrames = 0;
        int singleFrames = 0;
        spectator.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0x81) return;
            if (J1939Pgn.IsTransportCm(fields.Pgn) || J1939Pgn.IsTransportDt(fields.Pgn))
                Interlocked.Increment(ref tpFrames);
            else if (fields.Pgn == 0xFEF2u)
                Interlocked.Increment(ref singleFrames);
        };

        await sender.SendAsync(new J1939Message(0xFEF2u, new byte[] { 1, 2, 3, 4, 5, 6 }))
            .WithTimeout(ShortTimeout);

        // Wait deterministically for exactly one single-frame observation instead of relying
        // on a fixed 50 ms sleep (Copilot 3600424648): the fixed delay was flaky on slow CI
        // runners, and the previous `> 0` assertion silently accepted duplicates.
        var deadline = DateTime.UtcNow + ShortTimeout;
        while (Volatile.Read(ref singleFrames) < 1 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Volatile.Read(ref tpFrames).Should().Be(0,
            "a ≤ 8-byte payload must not use J1939-TP");
        Volatile.Read(ref singleFrames).Should().Be(1,
            "exactly one direct 29-bit frame must carry the PGN");
    }

    [Fact]
    public async Task Send_InvalidPriority_ThrowsBeforeRouting()
    {
        var session = NewSession();
        using var busA = Open(session, 0);

        using var node = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        await node.ClaimAddressAsync(0x82).WithTimeout(ShortTimeout);

        var payloads = new[]
        {
            new byte[] { 1, 2, 3 },
            new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 },
        };

        foreach (var payload in payloads)
        {
            Func<Task> send = () => node.SendAsync(new J1939Message(0xFEF2u, payload, priority: 8));
            var ex = (await send.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which;
            ex.ParamName.Should().Be("Priority");
        }
    }

    // A > 8-byte payload broadcast MUST use J1939-TP.BAM. We watch for TP.CM frames from the
    // sender on the bus and require the receiver's application PGN to arrive on
    // MessageReceived (proving the whole TP session ran through and reassembled).
    [Fact]
    public async Task Send_LargePayload_UsesJ1939TpBamPath()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var spectator = Open(session, 2);

        // Shorten Th so the multi-frame test runs in <1s while still exercising the timer.
        var senderOpts = new J1939NodeOptions(Name(1))
        {
            TransportOptions = new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(5)),
        };
        var receiverOpts = new J1939NodeOptions(Name(2))
        {
            TransportOptions = new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(5)),
        };

        using var sender = J1939Node.Open(busA, senderOpts);
        using var receiver = J1939Node.Open(busB, receiverOpts);

        await sender.ClaimAddressAsync(0x91).WithTimeout(ShortTimeout);
        await receiver.ClaimAddressAsync(0x92).WithTimeout(ShortTimeout);

        int tpCmSeen = 0;
        spectator.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0x91) return;
            if (J1939Pgn.IsTransportCm(fields.Pgn)) Interlocked.Increment(ref tpCmSeen);
        };

        var payload = new byte[20];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0x40 + i);

        var recvTask = WaitForMessageAsync(receiver,
            m => m.Pgn == 0xFECAu && m.Payload.Length == 20, ShortTimeout);

        await sender.SendAsync(new J1939Message(0xFECAu, payload,
            destinationAddress: 0xFF)).WithTimeout(ShortTimeout);

        var received = await recvTask;
        received.Payload.ToArray().Should().Equal(payload);
        received.SourceAddress.Should().Be(0x91);
        received.WasMultiFrame.Should().BeTrue();
        Volatile.Read(ref tpCmSeen).Should().BeGreaterThan(0,
            ">8-byte payload must route through J1939-TP (a TP.CM announce must appear on the bus)");
    }

    // A > 8-byte payload to one destination MUST run as a connection-mode session (TP.CM RTS
    // to that address, not a BAM), on the node's shared channel, and reassemble at the peer.
    // The BAM test above leaves this branch of the multi-frame path unmeasured (#368).
    [Fact]
    public async Task Send_LargePayload_Directed_UsesJ1939TpCmPath()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var spectator = Open(session, 2);

        using var sender = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        using var receiver = J1939Node.Open(busB, new J1939NodeOptions(Name(2)));

        await sender.ClaimAddressAsync(0x91).WithTimeout(ShortTimeout);
        await receiver.ClaimAddressAsync(0x92).WithTimeout(ShortTimeout);

        int rtsToReceiver = 0, bams = 0;
        spectator.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame || e.CanFrame.Data.Length < 1) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0x91 || !J1939Pgn.IsTransportCm(fields.Pgn)) return;
            if (J1939Pgn.IsBamControlByte(e.CanFrame.Data.Span[0])) Interlocked.Increment(ref bams);
            else if (fields.DestinationAddress == 0x92) Interlocked.Increment(ref rtsToReceiver);
        };

        var payload = new byte[20];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0x60 + i);

        var recvTask = WaitForMessageAsync(receiver,
            m => m.Pgn == 0xEF00u && m.Payload.Length == 20 && m.SourceAddress == 0x91, ShortTimeout);

        await sender.SendAsync(new J1939Message(0xEF00u, payload,
            destinationAddress: 0x92)).WithTimeout(ShortTimeout);

        var received = await recvTask;
        received.Payload.ToArray().Should().Equal(payload);
        received.DestinationAddress.Should().Be(0x92);
        received.WasMultiFrame.Should().BeTrue();
        Volatile.Read(ref rtsToReceiver).Should().BeGreaterThan(0,
            "a directed >8-byte payload opens a TP.CM session addressed to the receiver");
        Volatile.Read(ref bams).Should().Be(0, "a directed payload is not broadcast");
    }

    // #355: a PDU2 PGN carries no destination in its identifier, and a single frame of one goes
    // out global whatever DestinationAddress says. The multi-frame path routes on it all the
    // same: a PDU2 payload over 8 bytes with a specific destination is a TP.CM session to that
    // address (SAE J1939-21 allows a PDU2 parameter group to be sent with the destination-
    // specific transport protocol), not a BAM -- which J1939Message used to say it never was.
    [Fact]
    public async Task Send_LargePdu2Payload_ToASpecificDestination_UsesJ1939TpCmPath()
    {
        const uint pdu2Pgn = 0xFECAu; // PF 0xFE >= 240
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var spectator = Open(session, 2);

        using var sender = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        using var receiver = J1939Node.Open(busB, new J1939NodeOptions(Name(2)));
        await sender.ClaimAddressAsync(0x93).WithTimeout(ShortTimeout);
        await receiver.ClaimAddressAsync(0x94).WithTimeout(ShortTimeout);

        int rtsToReceiver = 0, bams = 0;
        spectator.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame || e.CanFrame.Data.Length < 1) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0x93 || !J1939Pgn.IsTransportCm(fields.Pgn)) return;
            if (J1939Pgn.IsBamControlByte(e.CanFrame.Data.Span[0])) Interlocked.Increment(ref bams);
            else if (fields.DestinationAddress == 0x94) Interlocked.Increment(ref rtsToReceiver);
        };

        var payload = new byte[20];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0x70 + i);
        var recvTask = WaitForMessageAsync(receiver,
            m => m.Pgn == pdu2Pgn && m.Payload.Length == 20 && m.SourceAddress == 0x93, ShortTimeout);

        await sender.SendAsync(new J1939Message(pdu2Pgn, payload, destinationAddress: 0x94)).WithTimeout(ShortTimeout);

        var received = await recvTask;
        received.Payload.ToArray().Should().Equal(payload);
        received.DestinationAddress.Should().Be(0x94);
        Volatile.Read(ref rtsToReceiver).Should().BeGreaterThan(0, "the destination routes the session even for a PDU2 PGN");
        Volatile.Read(ref bams).Should().Be(0);
    }

    // ---------------------------------------------------------------------------------------
    // Bugbot 3600377721 regression: after a successful address claim the node MUST accept
    // directed TP.CM traffic to the claimed SA. Before the fix J1939NodeImpl kept its internal
    // IJ1939TpChannel bound to the 0xFE placeholder SA even after ClaimState==Claimed, so
    // J1939TpChannel's `destination == SA || 0xFF` filter dropped every directed CM to the
    // claimed address.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task DirectedTpCm_ToClaimedAddress_IsReceivedAfterClaim()
    {
        var session = NewSession();
        using var busA = Open(session, 0); // peer: raw J1939-TP sender
        using var busB = Open(session, 1); // node under test

        // The receiver is a J1939 node — the whole point is to verify the *node* reassembles
        // and surfaces the directed multi-frame PDU on MessageReceived.
        using var receiver = J1939Node.Open(busB, new J1939NodeOptions(Name(2))
        {
            TransportOptions = new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(5)),
        });
        await receiver.ClaimAddressAsync(0xA0).WithTimeout(ShortTimeout);
        receiver.ClaimState.Should().Be(J1939ClaimState.Claimed);
        receiver.Address.Should().Be((byte)0xA0);

        // Peer sends a directed TP.CM (>8 bytes) targeting the claimed SA 0xA0. Uses a raw
        // J1939-TP channel from a different SA so the frames actually travel across the
        // virtual bus and hit the node's transport RX filter.
        using var peerTp = CanKit.Pro.J1939Tp.J1939Tp.Open(busA, sourceAddress: 0x55,
            new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(5)));

        var payload = new byte[24];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0xB0 + i);

        var recvTask = WaitForMessageAsync(receiver,
            m => m.Pgn == 0xEF00u && m.Payload.Length == payload.Length && m.SourceAddress == 0x55,
            ShortTimeout);

        await peerTp.SendCmAsync(pgn: 0xEF00u, destinationAddress: 0xA0, payload)
            .WithTimeout(ShortTimeout);

        var received = await recvTask;
        received.Payload.ToArray().Should().Equal(payload);
        received.SourceAddress.Should().Be(0x55);
        received.DestinationAddress.Should().Be(0xA0);
        received.WasMultiFrame.Should().BeTrue();
    }

    // ---------------------------------------------------------------------------------------
    // Bugbot 3600440955 regression: cancelling ClaimAddressAsync during the arbitration
    // window MUST tear down the pending claim on the actor and prevent the arbitration timer
    // from later committing the address. Before the fix, the cancellation registration only
    // called TrySetCanceled on the returned task; OnClaimAnnounceElapsed still fired and
    // moved ClaimState to Claimed, silently contradicting the observed cancellation.
    //
    // Two details decide whether this test can still see that regression, and both are easy
    // to get wrong (this one did, twice -- once by polling, once by cancelling too early):
    //
    //   * WHEN to cancel. BeginClaimRound publishes Claiming *before* it registers the pending
    //     claim, and the arbitration deadline is armed later still, by
    //     OnClaimAnnounceTxConfirmed once the announcement is confirmed on the wire. That
    //     method returns early if the claim task is already completed -- so cancelling on the
    //     Claiming transition means no deadline is ever armed, OnClaimAnnounceElapsed never
    //     runs, and there is nothing left to commit the address. The test would pass against
    //     the very regression it exists for. So the cancel waits for the announcement frame
    //     itself, observed on a spectator bus: that is the event whose confirmation arms the
    //     window, and it cannot be reached before the pending claim is registered.
    //
    //   * WHAT to assert. `NotBe(Claimed)` is satisfied by a node wedged in Claiming, which is
    //     exactly what a missing teardown leaves behind if the deadline never armed. The
    //     terminal state after a cancel inside the window is NotClaimed, so that is what is
    //     asserted -- it catches the regression through the state machine even on a run where
    //     the sequencing above lost its race, rather than relying on the timer having fired.
    //
    // Verified by restoring the regression (dropping both the teardown post and the
    // already-completed guard in OnClaimAnnounceElapsed): this test fails, as the version
    // before the timing rework did.
    //
    // #171: node's actor runs on a VirtualClock, so "wait past the original arbitration window"
    // is a deterministic advance rather than a 700 ms wall-clock sleep racing a 500 ms window.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task ClaimAddressAsync_CancelDuringArbitration_TearsDownPendingClaim()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // spectator: sees the announcement on the wire
        using var service = new CanBusService(busA);
        var actor = clock.NewActor();

        // Long arbitration window so the test can cancel comfortably in the middle.
        var announceTimeout = TimeSpan.FromMilliseconds(500);
        var opts = new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = announceTimeout,
        };
        using var node = new J1939NodeImpl(service, opts, ownsService: false, actor);

        // The announcement leaving the bus is the signal that the arbitration window is about
        // to be armed -- see the note above on why the Claiming transition is too early and a
        // bounded poll loop is too late (the poll this replaces gave itself twenty
        // Task.Delay(10) hops inside a 500 ms window and overran it on a loaded runner, #92).
        var announced = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress == 0x33)
                announced.TrySetResult(true);
        };

        {
            using var cts = new CancellationTokenSource();
            var claimTask = node.ClaimAddressAsync(0x33, cts.Token);

            await announced.Task.WithTimeout(ShortTimeout);
            // Arm before you advance: prove the arbitration deadline really is scheduled before
            // the cancel is allowed to race it.
            await clock.WaitUntilTimerArmedAsync(actor, announceTimeout, ShortTimeout);

            cts.Cancel();

            // The task itself must complete as cancelled. This is also the causal witness
            // that the cancel landed inside the arbitration window: had the window expired
            // first, the claim would have completed successfully instead.
            Func<Task> awaitClaim = () => claimTask.WithTimeout(ShortTimeout);
            await awaitClaim.Should().ThrowAsync<TaskCanceledException>();

            // Move the clock past the original arbitration window so any surviving timer would
            // have fired.
            await clock.AdvanceAsync(announceTimeout + TimeSpan.FromMilliseconds(200));
            await clock.SettleAsync();

            // NotClaimed specifically, not merely "not Claimed": a missing teardown leaves the
            // node wedged in Claiming, which NotBe(Claimed) would wave through. This is the
            // assertion that catches the regression whether or not the deadline was armed.
            node.ClaimState.Should().Be(J1939ClaimState.NotClaimed);
            node.Address.Should().BeNull();

            // A fresh claim must still work (i.e. teardown left the state machine consistent).
            var fresh = node.ClaimAddressAsync(0x44);
            await clock.RunUntilAsync(fresh, step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);
            node.ClaimState.Should().Be(J1939ClaimState.Claimed);
            node.Address.Should().Be((byte)0x44);
        }
    }

    // ---------------------------------------------------------------------------------------
    // Bugbot 3600614141 regression: when cts.Cancel() lands *at or after* the arbitration
    // deadline expires, OnClaimAnnounceElapsed can hit its "TCS already completed" early-
    // return branch (the token registration set TrySetCanceled before the cancel post
    // reached the actor) and the subsequent CancelPendingClaimOnLoop can then find
    // `_pendingClaim` already null. Before the fix, that pair left ClaimState stuck at
    // Claiming with no address and TP still bound to 0xFE — an unrecoverable-except-via-
    // BeginClaim state that both the caller (who saw TaskCanceled) and any observer
    // (who polls ClaimState) were told nothing about.
    //
    // The invariant this test enforces: regardless of which side of the deadline/cancel
    // race won on a given iteration, the settled ClaimState must NEVER remain at Claiming
    // (only NotClaimed or Claimed are legal terminal states after a canceled claim).
    // We use CancellationTokenSource.CancelAfter with the arbitration timeout so the two
    // timers (System.Threading.Timer for CT and DeadlineScheduler for the announce) race
    // on nearly the same wall-clock instant, spread over many iterations to sample both
    // sides of the race.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task ClaimAddressAsync_CancelAtArbitrationDeadline_NeverLeavesStateStuckInClaiming()
    {
        var session = NewSession();
        using var busA = Open(session, 0);

        // Tight arbitration window so CancelAfter and the announce deadline collide with
        // minimum jitter separation. Repeated iterations vary the exact interleave
        // through natural CI scheduling jitter across ThreadPool and the actor loop.
        var arbitrationTimeout = TimeSpan.FromMilliseconds(30);
        var opts = new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = arbitrationTimeout,
        };
        using var node = J1939Node.Open(busA, opts);

        for (int iter = 0; iter < 40; iter++)
        {
            byte preferred = (byte)(0x30 + (iter % 0x50));
            using var cts = new CancellationTokenSource();

            // Fire the cancel via System.Threading.Timer at (approximately) the same
            // instant the arbitration deadline fires on the actor loop. That maximises
            // the chance of catching the "OnClaimAnnounceElapsed observes a canceled
            // TCS" interleave the fix targets.
            cts.CancelAfter(arbitrationTimeout);

            var claimTask = node.ClaimAddressAsync(preferred, cts.Token);
            try
            {
                await claimTask.WithTimeout(ShortTimeout);
            }
            catch (OperationCanceledException) { /* cancel raced ahead of the deadline */ }
            // If claimTask completed successfully the deadline won and we ended up
            // Claimed at `preferred`; either outcome is acceptable — the invariant we
            // care about is that ClaimState never remains at Claiming after settle.

            // Give the actor loop time to fully unwind both callbacks (Fire and cancel
            // post). The invariant is that the state *settles* out of Claiming, not that it
            // does so inside any particular number of milliseconds, so poll for it: on a
            // loaded runner the teardown can trail the awaited task by far more than the
            // deadline itself. A test that fails only because a shared runner was busy tests
            // the runner.
            var settleDeadline = DateTime.UtcNow + ShortTimeout;
            while (node.ClaimState == J1939ClaimState.Claiming && DateTime.UtcNow < settleDeadline)
                await Task.Delay(10);

            node.ClaimState.Should().NotBe(J1939ClaimState.Claiming,
                $"iteration {iter}: cancelling at the arbitration deadline must never leave the node stuck in Claiming");
            if (node.ClaimState == J1939ClaimState.NotClaimed)
                node.Address.Should().BeNull(
                    $"iteration {iter}: NotClaimed after cancel must have a null address");
        }

        // After the stress loop, the node's state machine must still be responsive: a
        // fresh uncancelled claim on a new SA must go through cleanly no matter which
        // race outcome dominated the loop above.
        await node.ClaimAddressAsync(0x50).WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x50);
    }

    // ---------------------------------------------------------------------------------------
    // Bugbot 3600377725 regression: starting a fresh ClaimAddressAsync on an already-claimed
    // node MUST invalidate the old SA immediately. SendAsync must reject application traffic
    // (throw J1939NoAddressException) until the new claim reaches Claimed again, otherwise the
    // node keeps transmitting with the old SA while its address-claim frame advertises a
    // different preferred one on the wire.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task ReClaim_RejectsSendUntilNewClaimSucceeds()
    {
        // On a virtual clock (#171): the re-claim's arbitration window only ends when the test
        // moves the clock, so the mid-claim send below is inside it however slowly the host
        // gets there -- on the wall clock it had to land within 500 ms. What the spectator
        // saw is awaited as a frame, not read after a 50 ms sleep.
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // spectator: watches which SAs appear on the wire
        using var serviceA = new CanBusService(busA);
        var actor = clock.NewActor();

        var announce = TimeSpan.FromMilliseconds(500);
        using var node = new J1939NodeImpl(serviceA, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = announce,
        }, ownsService: false, actor);

        var seen = new System.Collections.Concurrent.ConcurrentDictionary<uint, TaskCompletionSource<byte>>();
        Task<byte> SourceOf(uint pgn)
            => seen.GetOrAdd(pgn, _ => new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        busB.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (seen.TryGetValue(fields.Pgn, out var source)) source.TrySetResult(fields.SourceAddress);
        };

        // Initial claim -> we hold 0x11.
        await clock.RunUntilAsync(node.ClaimAddressAsync(0x11), step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);

        // A send with the initial claim succeeds; SA on the wire must be 0x11.
        var first = SourceOf(0xFEF3u);
        await node.SendAsync(new J1939Message(0xFEF3u, new byte[] { 1, 2, 3 })).WithTimeout(ShortTimeout);
        (await first.AsTaskWithTimeout(ShortTimeout)).Should().Be((byte)0x11);

        // Start a re-claim to a different preferred SA -- do NOT await yet so we can inspect
        // the mid-claim behavior. Its arbitration window armed means BeginClaim has run.
        var reclaimTask = node.ClaimAddressAsync(0x22);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        node.ClaimState.Should().NotBe(J1939ClaimState.Claimed,
            "starting a new claim must clear the previous Claimed state so old-SA traffic is gated off");
        node.Address.Should().BeNull(
            "the previous claimed address must be invalidated before the new preferred SA is announced");

        // SendAsync MUST reject application traffic while the claim is in-flight. Before the
        // fix, SendCoreAsync only checked _addressStore >= 0, so this send would silently go
        // out with the *previous* SA (0x11) while claim frames advertised 0x22.
        Func<Task> sendMidClaim = () => node.SendAsync(new J1939Message(0xFEF4u, new byte[] { 4, 5, 6 }));
        await sendMidClaim.Should().ThrowAsync<J1939NoAddressException>();

        // Once the new claim completes, application traffic MUST resume on the new SA.
        await clock.AdvanceAsync(announce);
        await reclaimTask.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x22);

        var post = SourceOf(0xFEF5u);
        await node.SendAsync(new J1939Message(0xFEF5u, new byte[] { 7, 8, 9 }))
            .WithTimeout(ShortTimeout);
        (await post.AsTaskWithTimeout(ShortTimeout)).Should().Be((byte)0x22);
    }

    // ---------------------------------------------------------------------------------------
    // Bugbot 3600591973 behavior lock: RebindTransportOnLoop MUST dispose the previous
    // IJ1939TpChannel synchronously on the actor loop BEFORE opening a new channel. Before
    // the fix, the old channel's Dispose was fire-and-forget while a fresh channel was
    // simultaneously opened, so both channels could remain briefly subscribed to the bus
    // and both accepted broadcast TP.BAM (DA = 0xFF). Reassembly and MessageReceived then
    // fired once per surviving channel, delivering the same BAM twice.
    //
    // The pre-fix window between Open and Task.Run(Dispose) is sub-millisecond on the
    // virtual bus, so this test cannot deterministically reproduce the race on every run;
    // it pins the correctness invariant across many claim/re-claim cycles under continuous
    // broadcast BAM traffic. The synchronous-dispose fix makes the invariant hold by
    // construction.
    //
    // Two separate invariants, each carried by its own traffic, because they need opposite
    // things from the test:
    //
    //   * "never twice" needs *concurrent* traffic — a BAM must be in flight while a rebind
    //     happens for the two-live-channels window to be hit at all. That is the background
    //     stream below. It is free-running, and nothing is asserted about how much of it
    //     arrives; only that no sequence number arrives more than once.
    //
    //   * "still delivering" needs *quiet* traffic — one BAM sent after a rebind has finished,
    //     with no further rebind due until the test issues the next claim, so it cannot be
    //     straddled and its delivery is guaranteed rather than probable. That is the probe.
    //
    // Trying to get both from one free-running stream is what made this test fail on Windows CI
    // and pass everywhere else. It asserted a delivery floor of sent/2 over the background
    // stream, and how much of that stream survives is a ratio of two unrelated clocks: the
    // rebind cadence (ClaimAnnounceTimeout, 40 ms) against how long one BAM occupies the wire
    // (Th between DT frames). A BAM that straddles a rebind is dropped by the disposed channel
    // — that is by design, reassembly state is not carried across a rebind — so as the BAM
    // period approaches the rebind spacing, *every* BAM straddles one and delivery collapses.
    // Measured on this suite by stretching Th, which is what a runner with coarse timer
    // granularity does to the peer's requested 2 ms:
    //
    //     Th =  2 ms  ->  118 sent, 101 delivered, losses in 15 runs of at most 2
    //     Th = 16 ms  ->   17 sent,   2 delivered, losses in 2 runs, longest 12
    //     Th = 32 ms  ->    8 sent,   0 delivered, one run of 8
    //
    // No duplicate was ever observed, in any of those. The floor was measuring the runner, not
    // the node — so it is gone, replaced by the probe, which is exact (all 8 arrive) and holds
    // however slow the machine is.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task RebindTransport_DoesNotDeliverBamMoreThanOncePerRebind()
    {
        const uint backgroundPgn = 0xFED1u;
        const uint probePgn = 0xFED2u;
        const int claims = 8;

        var session = NewSession();
        using var busPeer = Open(session, 0);
        using var busNode = Open(session, 1);
        using var busProbe = Open(session, 2);

        // Short arbitration window so many rebinds happen while peer traffic is in flight;
        // small Th so a single BAM takes a couple of ms end-to-end.
        //
        // The node's TP channels run on the wall clock, and two of their limits are ones a
        // loaded host can reach while a probe is on its way (#195): T1, if the probe's own DT
        // gap stretches past it, and the receive inbox, which drops its oldest datagram when
        // the node's reader falls a full inbox of background BAMs behind (32 by default).
        // Neither is what this test is about, so both are set beyond ShortTimeout -- 4096 BAMs
        // cannot complete in under 16 s, each one waiting out two 2 ms spacings -- and a stall
        // long enough to reach them fails the probe's wait first, and says so.
        var opts = new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(40),
            TransportOptions = new J1939TpOptions().With(
                bamPacketSpacing: TimeSpan.FromMilliseconds(2),
                t1: ShortTimeout + ShortTimeout,
                receiveBufferCapacity: 4096),
        };
        using var node = J1939Node.Open(busNode, opts);

        // Every delivered BAM is recorded as (PGN, sequence number), so a duplicate is
        // identifiable as such instead of only showing up as "one more than expected".
        var delivered = new List<(uint Pgn, int Seq)>();
        var deliveredGate = new object();
        TaskCompletionSource<int>? probeArrived = null;
        node.MessageReceived += (_, m) =>
        {
            if (m.Pgn != backgroundPgn && m.Pgn != probePgn) return;
            var seq = BitConverter.ToInt32(m.Payload.Span.Slice(0, 4));
            lock (deliveredGate) delivered.Add((m.Pgn, seq));
            if (m.Pgn == probePgn) probeArrived?.TrySetResult(seq);
        };

        static byte[] Datagram(int seq)
        {
            // 12 bytes, so still a genuine multi-frame BAM; the first four carry the sequence
            // number and the rest is the same filler as before.
            var payload = new byte[12];
            BitConverter.TryWriteBytes(payload.AsSpan(0, 4), seq);
            for (int b = 4; b < payload.Length; b++) payload[b] = (byte)(0xE0 + b);
            return payload;
        }

        using var peerTp = CanKit.Pro.J1939Tp.J1939Tp.Open(busPeer, sourceAddress: 0x77,
            new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(2)));
        // A second source address for the probes: one SA may only run one BAM session at a
        // time, and the probe must not have to queue behind the background stream.
        using var probeTp = CanKit.Pro.J1939Tp.J1939Tp.Open(busProbe, sourceAddress: 0x78,
            new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(2)));

        int sent = 0;
        using var sentSignal = new SemaphoreSlim(0);
        using var peerCts = new CancellationTokenSource();
        var peerTask = Task.Run(async () =>
        {
            try
            {
                while (!peerCts.IsCancellationRequested)
                {
                    await peerTp.SendBamAsync(backgroundPgn, Datagram(Volatile.Read(ref sent)), peerCts.Token)
                        .ConfigureAwait(false);
                    Interlocked.Increment(ref sent);
                    sentSignal.Release();
                }
            }
            catch (OperationCanceledException) { /* expected on cancel */ }
            catch { /* channel disposed during shutdown */ }
        });

        // Cycle re-claims to a new SA every iteration. Each ClaimAddressAsync triggers two
        // RebindTransportOnLoop calls (unbind to 0xFE, then rebind to the new SA) — that is
        // where the old/new channel overlap window lived pre-fix.
        //
        // Each cycle first waits until the background stream has completed at least one BAM per
        // claim so far, so the stream is demonstrably running across the rebinds however slowly
        // the host paces it. This replaced a floor on the number of BAMs sent in the time the
        // eight claims happened to take (`finalSent > 5`), which a host with coarse timers or
        // under load could miss without anything being wrong with the node (#362): how much
        // traffic a fixed span of wall time produces is the runner's property, not the node's.
        for (int i = 0; i < claims; i++)
        {
            while (Volatile.Read(ref sent) <= i)
            {
                if (!await sentSignal.WaitAsync(ShortTimeout))
                    throw new TimeoutException($"The background stream completed only {Volatile.Read(ref sent)} BAM(s) before claim {i}.");
            }

            byte sa = (byte)(0x30 + i);
            await node.ClaimAddressAsync(sa).WithTimeout(ShortTimeout);
            node.ClaimState.Should().Be(J1939ClaimState.Claimed);

            // The probe, sent the moment the rebind is done. Two things ride on it: the node
            // must still receive broadcasts through the channel it just opened (asserted right
            // here, so a build that stops delivering fails at the first claim rather than in an
            // aggregate at the end), and this is also the instant a fire-and-forget-disposed
            // predecessor would still be subscribed — so a duplicate is most likely exactly
            // here, where the uniqueness check below will see it.
            probeArrived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            await probeTp.SendBamAsync(probePgn, Datagram(i)).WithTimeout(ShortTimeout);
            (await probeArrived.Task.AsTaskWithTimeout(ShortTimeout)).Should().Be(i,
                "the node must still receive broadcast BAM after rebinding to a new source address");
        }

        peerCts.Cancel();
        try { await peerTask.WithTimeout(ShortTimeout); } catch { /* peer cancel/dispose */ }

        // Let any in-flight reassembly surface before the final duplicate check. This is a
        // settle for a negative assertion — there is no event that says "no duplicate is
        // coming" — so it is a delay by necessity, not by convenience.
        await Task.Delay(150);

        int finalSent = Volatile.Read(ref sent);
        List<(uint Pgn, int Seq)> got;
        lock (deliveredGate) got = new List<(uint, int)>(delivered);

        // Sanity: the background stream exists to put a BAM in flight across the rebinds, so
        // the uniqueness assertion below is only meaningful if it actually produced traffic.
        // The loop above waited for it, one BAM per claim; this states the outcome.
        finalSent.Should().BeGreaterThanOrEqualTo(claims,
            "the background stream must generate BAM traffic across the rebind windows");

        // The actual invariant. Before the fix, the fire-and-forget Dispose of the previous
        // channel overlapped a freshly-opened one and both subscriptions delivered the same
        // reassembled datagram — which shows up here as the same (PGN, sequence) twice.
        got.Should().OnlyHaveUniqueItems(
            "no broadcast TP.BAM may be surfaced twice, and each carries its own sequence number");
        // NotContain rather than OnlyContain: how much of the background stream survives is
        // exactly what this test refuses to assert, and OnlyContain fails on an empty
        // collection — which would smuggle "at least one background BAM arrived" back in as a
        // hidden throughput assumption. Stated as a negative, it holds at any delivery rate
        // including zero, while still catching a corrupted or invented sequence number.
        //
        // The bound is <= finalSent, not <: `sent` is incremented only after SendBamAsync
        // completes, so cancelling the peer leaves the in-flight BAM uncounted while its DT
        // frames may already be on the wire. The settle above exists precisely so that
        // datagram can still reassemble, and its sequence is then equal to finalSent — a
        // cancelled send that got through, not a corrupt payload. (Carried over from
        // 2b13918, which found this on the previous form of the assertion; it applies
        // unchanged here.)
        got.Where(d => d.Pgn == backgroundPgn).Should()
            .NotContain(d => d.Seq < 0 || d.Seq > finalSent,
                "every delivered datagram must be one the peer actually sent, reassembled intact");

        // Exact, and independent of how fast the runner is: one probe per claim, all delivered.
        // Loss in the background stream is expected and deliberately not asserted on — a BAM
        // straddling a rebind is dropped by design — but a node that stops receiving after a
        // rebind cannot get all eight probes through.
        got.Where(d => d.Pgn == probePgn).Select(d => d.Seq).Should()
            .Equal(Enumerable.Range(0, claims),
                "each rebind must be followed by a delivered probe, exactly once, in order");
    }

    // ---------------------------------------------------------------------------------------
    // #195: one aborted reassembly must not end the node's multi-frame receive path. The
    // channel reports an abort both through BackgroundExceptionOccurred and as a fault in
    // ReceiveAllAsync, and the node's transport reader used to take that fault as the end of
    // the channel: it stopped, and every later BAM or TP.CM was dropped until the next rebind.
    //
    // Before the fix, this is how RebindTransport_DoesNotDeliverBamMoreThanOncePerRebind can
    // fail the way it did on macOS in run 36407937076 -- the probe sent, and never delivered:
    // its background stream is in flight across every rebind, and one aborted background BAM
    // is enough. In that test only a loaded runner aborts one, most plainly by stretching a
    // TP.DT gap past T1's 750 ms. Here the abort is a TP.DT out of sequence instead, which
    // aborts at once and needs no clock at all.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task A_Broadcast_After_An_Aborted_Reassembly_Is_Still_Delivered()
    {
        const byte peerSa = 0x77;
        const uint abortedPgn = 0xFED3u;
        const uint followingPgn = 0xFED4u;

        var session = NewSession();
        using var busNode = Open(session, 0);
        using var busPeer = Open(session, 1);
        using var node = J1939Node.Open(busNode, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(50),
        });
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        var aborts = new List<J1939TpAbortException>();
        var firstAbort = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) =>
        {
            if (ex is not J1939TpAbortException abort) return;
            lock (aborts) aborts.Add(abort);
            firstAbort.TrySetResult(true);
        };
        var following = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.MessageReceived += (_, m) =>
        {
            if (m.Pgn == followingPgn) following.TrySetResult(m);
        };

        var cmId = unchecked((int)J1939Id.ComposePgn(7, J1939Pgn.TpCm, peerSa));
        var dtId = unchecked((int)J1939Id.ComposePgn(7, J1939Pgn.TpDt, peerSa));
        var payload = new byte[12];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0xA0 + i);
        int packets = J1939TpFrames.TotalPackets(payload.Length);

        // A BAM whose first TP.DT carries sequence number 2: the session is aborted on the spot.
        busPeer.Transmit(CanFrame.Classic(cmId,
            J1939TpFrames.BuildBam(payload.Length, packets, abortedPgn), isExtendedFrame: true));
        busPeer.Transmit(CanFrame.Classic(dtId,
            J1939TpFrames.BuildDt(sn: 2, payload, J1939TpFrames.DtDataBytes), isExtendedFrame: true));
        await firstAbort.Task.AsTaskWithTimeout(ShortTimeout);

        // Then a complete, well-formed BAM from the same peer.
        busPeer.Transmit(CanFrame.Classic(cmId,
            J1939TpFrames.BuildBam(payload.Length, packets, followingPgn), isExtendedFrame: true));
        for (int i = 0; i < packets; i++)
        {
            busPeer.Transmit(CanFrame.Classic(dtId,
                J1939TpFrames.BuildDt((byte)(i + 1), payload, i * J1939TpFrames.DtDataBytes),
                isExtendedFrame: true));
        }

        var message = await following.Task.AsTaskWithTimeout(ShortTimeout);
        message.SourceAddress.Should().Be(peerSa);
        message.Payload.ToArray().Should().Equal(payload,
            "an aborted transfer from a peer ends that transfer, not the node's multi-frame receive path");

        // Read after the delivery on purpose: the reader meets the abort's fault in the inbox
        // before the datagram queued behind it, so a second report would already be here.
        lock (aborts)
        {
            aborts.Should().ContainSingle(
                "the abort is reported once, by the channel; the reader stepping over it must not repeat it")
                .Which.Reason.Should().Be(J1939TpAbortReason.BadSequenceNumber);
        }
    }

    // ---------------------------------------------------------------------------------------
    // #195: the transport reader's remaining exits, each driven by a scripted TP channel (the
    // node's openTransport seam) so the datagram arrives exactly where the path is -- the
    // real channel only gets there by a race.
    // ---------------------------------------------------------------------------------------

    private static (J1939NodeImpl Node, List<ScriptedTpChannel> Channels, List<uint> Emitted) NodeOnScriptedTransport(
        ICanBusService service, ProtocolActor? actor = null)
    {
        var channels = new List<ScriptedTpChannel>();
        var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(50),
        }, ownsService: false, actor, openTransport: sa =>
        {
            var channel = new ScriptedTpChannel(sa);
            lock (channels) channels.Add(channel);
            return channel;
        });
        var emitted = new List<uint>();
        node.MessageReceived += (_, m) => { lock (emitted) emitted.Add(m.Pgn); };
        return (node, channels, emitted);
    }

    // A fault that is not a reassembly abort is not one peer's transfer ending: the reader
    // reports it and stops, as it did before the abort got its own path.
    [Fact]
    public async Task A_Transport_Fault_That_Is_Not_An_Abort_Is_Reported()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        var (node, channels, _) = NodeOnScriptedTransport(service);
        using var _node = node;
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => reported.TrySetResult(ex);

        var transport = channels.Single();
        await transport.WaitForRequestAsync(1, ShortTimeout);
        var fault = new InvalidOperationException("the channel broke");
        transport.Fail(fault);

        (await reported.Task.AsTaskWithTimeout(ShortTimeout)).Should().BeSameAs(fault);
        await transport.Ended.Task.AsTaskWithTimeout(ShortTimeout);
    }

    // The actor is gone while the reader has a datagram in hand: the post throws, and that is
    // the reader's end -- quietly, as the single-frame reader stops posting after dispose. Not
    // a background exception: nothing went wrong but the timing.
    [Fact]
    public async Task A_Datagram_In_Hand_When_The_Actor_Is_Gone_Ends_The_Reader_Quietly()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor(); // disposed early below, on purpose; Dispose is idempotent
        var (node, channels, emitted) = NodeOnScriptedTransport(service, actor);
        using var _node = node; // likewise
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, ex) => { lock (reported) reported.Add(ex); };

        var transport = channels.Single();
        await transport.WaitForRequestAsync(1, ShortTimeout);
        actor.Dispose();
        transport.Deliver(0xFED5u);

        await transport.Ended.Task.AsTaskWithTimeout(ShortTimeout);
        // The enumeration ends before the reader's handler runs; disposing the node waits for
        // the reader itself, so whatever it was going to report has been reported by then.
        node.Dispose();
        lock (reported) reported.Should().BeEmpty("a node disposed under its reader is not a fault");
        lock (emitted) emitted.Should().BeEmpty();
    }

    // A datagram still queued on a channel the node has already replaced: the reader drops it
    // and stops reading that channel, rather than draining it to the end.
    [Fact]
    public async Task A_Datagram_Queued_On_A_Replaced_Channel_Is_Dropped_And_Ends_Its_Reader()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, emitted) = NodeOnScriptedTransport(service, actor);
        using var _node = node;

        var placeholder = channels.Single();
        await placeholder.WaitForRequestAsync(1, ShortTimeout);
        // Queued, but not read before the claim replaces the channel.
        placeholder.Pause();
        placeholder.Deliver(0xFED6u);
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);
        lock (channels) channels.Should().HaveCount(2, "the claim rebinds the transport to 0x31");
        placeholder.Resume();

        // The reader lets go at that datagram: it does not come back for another. (The channel
        // is completed by the rebind, so draining it would end the reader too, one request
        // later -- the post's own check would still drop what it read.)
        await placeholder.Ended.Task.AsTaskWithTimeout(ShortTimeout);
        placeholder.Requests.Should().Be(1, "the reader stops at the first datagram from a replaced channel");
        await actor.PostAsync(() => { });
        lock (emitted) emitted.Should().BeEmpty("the datagram came from a channel the node no longer uses");
    }

    // The emit is already posted when a rebind overtakes it on the actor: the post sees the
    // channel replaced and drops the datagram.
    [Fact]
    public async Task A_Datagram_Whose_Emit_Is_Overtaken_By_A_Rebind_Is_Dropped()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, emitted) = NodeOnScriptedTransport(service, actor);
        using var _node = node;

        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);
        ScriptedTpChannel claimed;
        lock (channels) claimed = channels.Last();
        claimed.SourceAddress.Should().Be(0x31);
        await claimed.WaitForRequestAsync(1, ShortTimeout);

        // Hold the actor, and queue the re-claim -- which rebinds to 0xFE first -- ahead of
        // the emit the datagram below posts.
        using var holding = new ManualResetEventSlim();
        actor.Post(() => holding.Wait());
        var reclaim = node.ClaimAddressAsync(0x32);
        claimed.Deliver(0xFED7u);
        await claimed.WaitForRequestAsync(2, ShortTimeout); // the emit is posted: the reader is back for more
        holding.Set();

        await reclaim.WithTimeout(ShortTimeout);
        await actor.PostAsync(() => { });
        lock (emitted) emitted.Should().BeEmpty("the rebind ran first; the datagram is from the replaced channel");
    }

    // ---------------------------------------------------------------------------------------
    // #375 (J10): the TP channel is the actor's -- RebindTransportOnLoop replaces it there,
    // after checking _disposed once. Dispose used to tear the channel down from its own thread:
    // with a rebind past that check still inside the old channel's Dispose, it disposed the old
    // channel and never saw the one the rebind then opened, whose subscription, reader and actor
    // ran on. A `using` scope ending right after a loss is enough.
    //
    // Forced, not sampled: the actor is held inside the rebind (BeforeTransportRebind) and let go
    // only once the disposal has either finished or queued its teardown behind that rebind
    // (AfterTeardownPosted) -- whichever the build under test does first.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task A_Dispose_During_A_Rebind_Also_Disposes_The_Channel_That_Rebind_Opens()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        using var release = new ManualResetEventSlim();
        var inRebind = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BeforeTransportRebind = () => { inRebind.TrySetResult(true); release.Wait(); };
        node.AfterTeardownPosted = release.Set;

        var reclaim = node.ClaimAddressAsync(0x32); // unbinds to the 0xFE placeholder first: held there
        await inRebind.Task.AsTaskWithTimeout(ShortTimeout);
        var dispose = Task.Run(node.Dispose);
        var released = dispose.ContinueWith(_ => release.Set(), TaskScheduler.Default);
        await dispose.WithTimeout(ShortTimeout);
        await released.WithTimeout(ShortTimeout);

        (await ObserveClaim(reclaim)).Should().BeOfType<ObjectDisposedException>();
        await actor.PostAsync(() => { }); // whatever the rebind queued behind itself has run
        lock (channels)
        {
            channels.Select(c => c.SourceAddress).Should().Equal(new byte[] { 0xFE, 0x31, 0xFE },
                "the held rebind opened a placeholder after the claim's channel");
            channels.Should().OnlyContain(c => c.Disposed,
                "a disposed node leaves no channel running, including the one a rebind opened during the disposal");
        }
    }

    // The actor does not get to the teardown within its bound -- held here by the test, in
    // production by a callback that does not return. Dispose does not wait for ever: it disposes
    // the channel it can see, and the teardown still queued disposes the one the rebind opens.
    [Fact]
    public async Task A_Dispose_The_Actor_Cannot_Serve_In_Time_Still_Leaves_No_Channel_Running()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        using var release = new ManualResetEventSlim();
        var inRebind = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BeforeTransportRebind = () => { inRebind.TrySetResult(true); release.Wait(); };
        node.TransportTeardownTimeout = TimeSpan.Zero;

        var reclaim = node.ClaimAddressAsync(0x32);
        await inRebind.Task.AsTaskWithTimeout(ShortTimeout);
        node.Dispose(); // the actor is held, so the wait for it gives up at once
        lock (channels)
        {
            channels.Should().HaveCount(2);
            channels[1].Disposed.Should().BeTrue("the channel the disposing thread can see is disposed from there");
        }

        release.Set();
        (await ObserveClaim(reclaim)).Should().BeOfType<ObjectDisposedException>();
        await actor.PostAsync(() => { });
        lock (channels)
        {
            channels.Should().HaveCount(3);
            channels.Should().OnlyContain(c => c.Disposed, "the queued teardown disposes what the rebind opened");
        }
    }

    // The same late teardown, on a channel that throws when it gets there. The Dispose that
    // queued it has stopped waiting and returned, so the failure is reported through
    // BackgroundExceptionOccurred -- it used to stay on the queued task, which nobody observes.
    [Fact]
    public async Task A_Teardown_The_Dispose_Stopped_Waiting_For_Reports_A_Channel_That_Throws()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var failure = new InvalidOperationException("the channel the rebind opened would not close");
        var channels = new List<ScriptedTpChannel>();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(50),
        }, ownsService: false, actor, openTransport: sa =>
        {
            var channel = new ScriptedTpChannel(sa);
            lock (channels)
            {
                // The third channel: the placeholder the held rebind opens once it is released.
                if (channels.Count == 2) channel.DisposeFailure = failure;
                channels.Add(channel);
            }
            return channel;
        });
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => { if (ReferenceEquals(ex, failure)) reported.TrySetResult(ex); };
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        using var release = new ManualResetEventSlim();
        var inRebind = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BeforeTransportRebind = () => { inRebind.TrySetResult(true); release.Wait(); };
        node.TransportTeardownTimeout = TimeSpan.Zero;

        var reclaim = node.ClaimAddressAsync(0x32);
        await inRebind.Task.AsTaskWithTimeout(ShortTimeout);
        node.Dispose(); // gives up on the held actor at once; the teardown stays queued
        release.Set();

        (await ObserveClaim(reclaim)).Should().BeOfType<ObjectDisposedException>();
        (await reported.Task.AsTaskWithTimeout(ShortTimeout)).Should().BeSameAs(failure,
            "the queued teardown's failure reaches the node's background channel");
        lock (channels) channels.Should().HaveCount(3).And.OnlyContain(c => c.Disposed);
    }

    // #375, noted in the #368 review: a reopen that fails leaves the channel it just disposed in
    // place, still carrying its address. A re-claim of that same address then found the
    // "channel already on this SA" shortcut true, and the node went Claimed on a disposed
    // channel -- its multi-frame path dead while Address looked valid. The unbind to 0xFE is the
    // reopen that fails here; the commit back to the address must reopen, not shortcut.
    [Fact]
    public async Task A_Reclaim_After_A_Failed_Reopen_Does_Not_Commit_On_The_Disposed_Channel()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        var channels = new List<ScriptedTpChannel>();
        int failNextOpen = 0;
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(50),
        }, ownsService: false, openTransport: sa =>
        {
            if (Interlocked.Exchange(ref failNextOpen, 0) != 0)
                throw new InvalidOperationException("the channel could not be opened");
            var channel = new ScriptedTpChannel(sa);
            lock (channels) channels.Add(channel);
            return channel;
        });
        var reported = new BackgroundReports();
        node.BackgroundExceptionOccurred += reported.Add;

        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);
        Volatile.Write(ref failNextOpen, 1);
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        // Delivered on the thread pool (#356, T-2): awaited, then nothing else came before it.
        await reported.WaitForAsync(ex => ex.Message == "the channel could not be opened");
        reported.Seen.Should().ContainSingle();
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        lock (channels)
        {
            channels.Select(c => c.SourceAddress).Should().Equal(new byte[] { 0xFE, 0x31, 0x31 },
                "the commit reopens the address rather than keeping the channel the failed unbind disposed");
            channels.Last().Disposed.Should().BeFalse("the node is Claimed on a live channel");
        }
    }

    // #375, a consequence of the fix above: the teardown now waits for the node's actor, and the
    // TP channel raised a transport fault -- a reassembly abort -- on its own actor. Forwarded
    // from there, a handler that disposed the node made the channel's actor wait for the node's,
    // which was disposing the channel and so joining the very thread waiting for it: Dispose
    // stalled for the actors' shutdown bound. #375 forwarded the fault from the node's actor, where
    // a Dispose tears down in place; since #356 (T-2) neither layer raises it on an actor at all,
    // and a Dispose from the handler waits for the teardown like any other caller's. The wait is
    // unbounded here, so a handler back on either actor would hang this test rather than return
    // after the bound.
    [Fact]
    public async Task Disposing_The_Node_From_A_Transport_Fault_Handler_Does_Not_Stall()
    {
        const byte peerSa = 0x77;
        var session = NewSession();
        using var busNode = Open(session, 0);
        using var busPeer = Open(session, 1);
        var node = new J1939NodeImpl(new CanBusService(busNode), new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(50),
        }, ownsService: true)
        {
            TransportTeardownTimeout = Timeout.InfiniteTimeSpan,
        };
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        int posted = 0;
        node.AfterTeardownPosted = () => Interlocked.Increment(ref posted);
        var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) =>
        {
            if (ex is not J1939TpAbortException) return;
            node.Dispose();
            disposed.TrySetResult(true);
        };

        // A BAM whose first TP.DT carries sequence number 2: aborted on the channel's actor.
        var payload = new byte[12];
        busPeer.Transmit(CanFrame.Classic(unchecked((int)J1939Id.ComposePgn(7, J1939Pgn.TpCm, peerSa)),
            J1939TpFrames.BuildBam(payload.Length, J1939TpFrames.TotalPackets(payload.Length), 0xFED3u), isExtendedFrame: true));
        busPeer.Transmit(CanFrame.Classic(unchecked((int)J1939Id.ComposePgn(7, J1939Pgn.TpDt, peerSa)),
            J1939TpFrames.BuildDt(sn: 2, payload, J1939TpFrames.DtDataBytes), isExtendedFrame: true));

        await disposed.Task.AsTaskWithTimeout(ShortTimeout + ShortTimeout);
        Volatile.Read(ref posted).Should().Be(1,
            "the handler ran off the node's actor, so the teardown was queued there and waited for");
    }

    // From the review of #397: a fault that ends one of the node's readers was raised on that
    // reader, and a handler that disposed the node made the disposal wait for the reader -- its
    // own task -- for the whole 2 s join bound. Raised through the dispatcher on the thread pool
    // (#356 T-2; #414 hopped onto the node's actor), the reader has returned when it is joined. The
    // join is made unbounded here, so waiting for itself is a hang the test sees rather than a
    // stall it would have to time.
    [Fact]
    public async Task Disposing_The_Node_From_A_Frame_Reader_Fault_Handler_Does_Not_Wait_For_That_Reader()
    {
        using var bus = Open(NewSession(), 0);
        using var inner = new CanBusService(bus);
        var service = new FaultingFramesService(inner);
        var (node, _, _) = NodeOnScriptedTransport(service);
        using var _node = node;
        node.ReaderJoinTimeout = Timeout.InfiniteTimeSpan;
        var fault = new InvalidOperationException("the subscription broke");
        var disposeReturned = DisposeOnFault(node, fault);

        service.Fault(fault);

        await disposeReturned.Task.AsTaskWithTimeout(ShortTimeout);
        await node.DisposeAsync().AsTask().WithTimeout(ShortTimeout);
    }

    // The same for the transport reader, whose fault -- one that is not a reassembly abort --
    // ends it the same way.
    [Fact]
    public async Task Disposing_The_Node_From_A_Transport_Reader_Fault_Handler_Does_Not_Wait_For_That_Reader()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        var (node, channels, _) = NodeOnScriptedTransport(service);
        using var _node = node;
        node.ReaderJoinTimeout = Timeout.InfiniteTimeSpan;
        var fault = new InvalidOperationException("the channel broke");
        var disposeReturned = DisposeOnFault(node, fault);

        var transport = channels.Single();
        await transport.WaitForRequestAsync(1, ShortTimeout);
        transport.Fail(fault);

        await disposeReturned.Task.AsTaskWithTimeout(ShortTimeout);
        await node.DisposeAsync().AsTask().WithTimeout(ShortTimeout);
    }

    private static TaskCompletionSource<bool> DisposeOnFault(J1939NodeImpl node, Exception fault)
    {
        var disposeReturned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) =>
        {
            if (!ReferenceEquals(ex, fault)) return;
            node.Dispose();
            disposeReturned.TrySetResult(true);
        };
        return disposeReturned;
    }

    // From the review of #397: the node took its handler off its own actor's
    // BackgroundExceptionOccurred before disposing that actor, and the actor's Dispose is where
    // it reports a callback that outlived its shutdown bound. The node's subscribers never heard
    // of it. A callback is held on the actor across the disposal, so the bound is exceeded by
    // construction; the actor's bound is short and the node's own wait for the teardown is driven
    // to zero through its seam, so nothing here waits on a clock for the outcome.
    [Fact]
    public async Task The_Shutdown_Timeout_Of_The_Nodes_Own_Actor_Reaches_Its_Subscribers()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var release = new ManualResetEventSlim(); // declared first, so it outlives the node
        var actor = new ProtocolActor(ActorExecutionMode.DedicatedThread, null, null, shutdownTimeout: TimeSpan.FromMilliseconds(50));
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false, actor,
            openTransport: sa => new ScriptedTpChannel(sa), ownsActor: true); // disposes the actor it owns
        node.TransportTeardownTimeout = TimeSpan.Zero;
        // Reported on the thread pool (#356, T-2), so possibly after Dispose has returned: awaited
        // on a signal. A report the node never forwards leaves the signal unset and the wait fails.
        var timedOut = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => { if (ex is TimeoutException) timedOut.TrySetResult(ex); };

        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            actor.Post(() =>
            {
                held.TrySetResult(true);
                release.Wait(ShortTimeout);
            });
            await held.Task.AsTaskWithTimeout(ShortTimeout);
            node.Dispose(); // the actor's join gives up on the held callback and reports it

            (await timedOut.Task.AsTaskWithTimeout(ShortTimeout)).Should().BeOfType<TimeoutException>(
                "the node owns that actor, and its shutdown timeout is a background failure of the node's");
        }
        finally
        {
            release.Set();
        }
    }

    // The same forwarding with an injected actor its owner has already disposed: there is no
    // loop to hand the fault to, and it is still reported, from where it arrived.
    [Fact]
    public async Task A_Transport_Fault_Is_Still_Reported_Once_The_Injected_Actor_Is_Gone()
    {
        const byte peerSa = 0x77;
        var session = NewSession();
        using var busNode = Open(session, 0);
        using var busPeer = Open(session, 1);
        using var service = new CanBusService(busNode);
        using var actor = new ProtocolActor(); // disposed early below, on purpose; Dispose is idempotent
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false, actor);
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => reported.TrySetResult(ex);
        actor.Dispose();

        var payload = new byte[12];
        busPeer.Transmit(CanFrame.Classic(unchecked((int)J1939Id.ComposePgn(7, J1939Pgn.TpCm, peerSa)),
            J1939TpFrames.BuildBam(payload.Length, J1939TpFrames.TotalPackets(payload.Length), 0xFED3u), isExtendedFrame: true));
        busPeer.Transmit(CanFrame.Classic(unchecked((int)J1939Id.ComposePgn(7, J1939Pgn.TpDt, peerSa)),
            J1939TpFrames.BuildDt(sn: 2, payload, J1939TpFrames.DtDataBytes), isExtendedFrame: true));

        (await reported.Task.AsTaskWithTimeout(ShortTimeout)).Should().BeOfType<J1939TpAbortException>();
    }

    // A channel that throws when a rebind disposes it: the rebind reports that and goes on to open
    // the next channel, so the claim it belongs to still completes. (The rebind's own disposal
    // path, which #375 restructured; a throwing channel at the node's teardown is the next test.)
    [Fact]
    public async Task A_Channel_That_Throws_When_A_Rebind_Disposes_It_Is_Reported_And_Replaced()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        await node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);
        var failure = new InvalidOperationException("the channel would not close");
        lock (channels) channels.Last().DisposeFailure = failure;
        var reported = new BackgroundReports();
        node.BackgroundExceptionOccurred += reported.Add;

        await node.ClaimAddressAsync(0x32).WithTimeout(ShortTimeout);

        // Delivered on the thread pool (#356, T-2): awaited, then nothing else came before it.
        await reported.WaitForAsync(ex => ReferenceEquals(ex, failure));
        reported.Seen.Should().ContainSingle();
        lock (channels) channels.Select(c => c.SourceAddress).Should().Equal(new byte[] { 0xFE, 0x31, 0xFE, 0x32 },
            "the failed disposal did not stop the rebinds the re-claim makes");
        node.Address.Should().Be((byte)0x32);
    }

    // Codex on #397: a Dispose from a handler the actor raises in the middle of a transition --
    // AddressClaimChanged for Claiming, before the round has registered its claim. Run inside
    // that turn, the teardown found no claim to answer; the turn then registered one and sent its
    // announcement, the owned actor was gone, and the claim's task never completed. Queued behind
    // the turn, as the claim cleanup was before #375, the teardown answers it.
    [Fact]
    public async Task Disposing_From_A_Claiming_Handler_Still_Answers_The_Claim()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(50),
        }, ownsService: false);
        node.AddressClaimChanged += (_, e) => { if (e.State == J1939ClaimState.Claiming) node.Dispose(); };

        Func<Task> claim = () => node.ClaimAddressAsync(0x31).WithTimeout(ShortTimeout);

        await claim.Should().ThrowAsync<ObjectDisposedException>("the claim in hand when the node was disposed is answered");
    }

    // The same teardown from a callback of the actor runs after that callback's turn, and nobody
    // is left waiting for it: a channel that throws there is reported as a background failure,
    // not lost.
    [Fact]
    public async Task A_Channel_That_Throws_On_A_Dispose_From_The_Actor_Is_Reported()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        var failure = new InvalidOperationException("the channel would not close");
        channels.Single().DisposeFailure = failure;
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, ex) => reported.TrySetResult(ex);

        await actor.PostAsync(node.Dispose); // returns: the teardown is queued behind this turn

        (await reported.Task.AsTaskWithTimeout(ShortTimeout)).Should().BeSameAs(failure);
        channels.Single().Disposed.Should().BeTrue();
        // Bugbot on #397: the failure is the disposal's, also for a caller who asks later.
        (await Assert.ThrowsAsync<InvalidOperationException>(() => node.DisposeAsync().AsTask())).Should().BeSameAs(failure);
        service.SubscriptionCount.Should().Be(0, "the rest of the queued disposal ran all the same");
    }

    // A Dispose on the actor of an injected actor its owner has just disposed -- the owner's
    // Dispose ran inside this turn. Nothing can be queued on it any more, so the disposal runs in
    // place, and the channel is not left running.
    [Fact]
    public async Task A_Dispose_On_An_Actor_Already_Disposed_Runs_In_Place()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;

        await actor.PostAsync(() =>
        {
            actor.Dispose(); // reentrant: the loop ends after this turn
            node.Dispose();
        });

        channels.Single().Disposed.Should().BeTrue();
        await node.DisposeAsync(); // complete, and not failed
    }

    // Bugbot on #397: with the teardown queued behind the actor's turn, a node that owns its bus
    // service disposed that service first, in DisposeCore, and the channel still using it lost
    // its subscription and its sends from under it before its own teardown ran. The owned
    // service goes after the channel on this path too, as it does off the actor.
    [Fact]
    public async Task A_Dispose_From_The_Actor_Disposes_An_Owned_Service_After_The_Channel()
    {
        using var bus = Open(NewSession(), 0);
        using var inner = new CanBusService(bus);
        var service = new ParkingSendService(inner);
        service.Release();
        using var actor = new ProtocolActor();
        var channels = new List<ScriptedTpChannel>();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: true, actor,
            openTransport: sa =>
            {
                var channel = new ScriptedTpChannel(sa);
                lock (channels) channels.Add(channel);
                return channel;
            });
        var channelGoneFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Disposed = () => { lock (channels) channelGoneFirst.TrySetResult(channels.Single().Disposed); };

        await actor.PostAsync(node.Dispose);

        (await channelGoneFirst.Task.AsTaskWithTimeout(ShortTimeout)).Should().BeTrue(
            "the channel is torn down before the service it uses");
    }

    // Codex on #397: the disposal started on the actor returns before its queued teardown has
    // run, but the disposal is not over until it has. A DisposeAsync from elsewhere meanwhile
    // waits for that teardown -- it used to complete at once, the channel still running.
    // Forced: the turn that disposed holds the actor, so the teardown cannot run until released.
    [Fact]
    public async Task A_DisposeAsync_During_A_Teardown_Queued_On_The_Actor_Waits_For_It()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        using var hold = new ManualResetEventSlim();
        var disposedOnActor = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.Post(() =>
        {
            node.Dispose();
            disposedOnActor.TrySetResult(true);
            hold.Wait();
        });
        await disposedOnActor.Task.AsTaskWithTimeout(ShortTimeout);

        var later = node.DisposeAsync().AsTask();
        later.IsCompleted.Should().BeFalse("the teardown is queued behind the turn still holding the actor");
        channels.Single().Disposed.Should().BeFalse();

        hold.Set();
        await later.WithTimeout(ShortTimeout);
        channels.Single().Disposed.Should().BeTrue("the disposal completed once the teardown had run");
    }

    // An injected actor its owner disposed first: the teardown cannot be queued, and the channel
    // is the node's own, so it is disposed in place.
    [Fact]
    public async Task A_Dispose_After_The_Injected_Actor_Is_Gone_Still_Disposes_The_Channel()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor(); // disposed early below, on purpose; Dispose is idempotent
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node; // likewise
        var channel = channels.Single();
        await channel.WaitForRequestAsync(1, ShortTimeout);

        actor.Dispose();
        node.Dispose();

        channel.Disposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Reader_Cancellation_Callback_Failure_Is_Observable_After_Node_Teardown(bool asynchronously)
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        var cancellation = (CancellationTokenSource)typeof(J1939NodeImpl)
            .GetField("_readerCts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(node)!;
        var failure = new InvalidOperationException("reader cancellation callback failed");
        using var registration = cancellation.Token.Register(() => throw failure);

        var reported = asynchronously
            ? await Assert.ThrowsAsync<AggregateException>(() => node.DisposeAsync().AsTask())
            : Assert.Throws<AggregateException>(node.Dispose);

        reported.InnerExceptions.Should().ContainSingle().Which.Should().BeSameAs(failure);
        channels.Single().Disposed.Should().BeTrue("cancellation failure must not skip transport teardown");
        service.SubscriptionCount.Should().Be(0, "the node still releases its subscription");
        (await Assert.ThrowsAsync<AggregateException>(() => node.DisposeAsync().AsTask())).Should().BeSameAs(reported);
    }

    // A channel whose Dispose throws fails the disposal with that exception, as it did when the
    // disposing thread called it itself: the teardown's wait does not wrap it.
    [Fact]
    public async Task A_Channel_That_Throws_On_Dispose_Fails_The_Disposal_With_That_Exception()
    {
        using var bus = Open(NewSession(), 0);
        using var service = new CanBusService(bus);
        using var actor = new ProtocolActor();
        var (node, channels, _) = NodeOnScriptedTransport(service, actor);
        using var _node = node;
        var failure = new InvalidOperationException("the channel would not close");
        channels.Single().DisposeFailure = failure;
        service.SubscriptionCount.Should().Be(1, "the node's own subscription; the scripted channel holds none");

        Action dispose = node.Dispose;
        dispose.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(failure);
        var reported = await Assert.ThrowsAsync<InvalidOperationException>(() => node.DisposeAsync().AsTask());
        reported.Should().BeSameAs(failure);
        // Codex and Bugbot on #397: the rest of the teardown still ran. The node is marked
        // disposed either way, so nothing could release the subscription later.
        service.SubscriptionCount.Should().Be(0, "the failed channel does not keep the node's subscription alive");
    }

    // ---------------------------------------------------------------------------------------
    // Bugbot 3600591980 regression: SendCoreAsync checks ClaimState/address once before
    // awaiting the wire I/O. A concurrent ClaimAddressAsync running on the actor loop can
    // clear or move the SA mid-flight, and before the fix the send task completed
    // successfully — the frame went out on the previous SA while the wire simultaneously
    // advertised a different preferred address (or the multi-frame session was interrupted
    // by RebindTransportOnLoop with an internal ObjectDisposedException surfacing). The
    // send MUST fail with J1939NoAddressException so the failure mode matches the pre-send
    // gate on ClaimState==Claimed.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task Send_InFlightAcrossReclaim_FailsWithNoAddressException()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var spectator = Open(session, 1);

        // The gap after the announce is what keeps the send in flight. A short spacing lets
        // a slow runner finish every TP.DT before ClaimAddressAsync reaches the actor, and
        // the send then succeeds on the address it captured. The spacing is not slept: the
        // re-claim starts once the BAM is on the wire, while the next DT is still waiting.
        var opts = new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
            TransportOptions = new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromSeconds(30)),
        };
        using var node = J1939Node.Open(busA, opts);
        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);
        node.Address.Should().Be((byte)0x11);

        var bamOnWire = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        spectator.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame || e.CanFrame.Data.Length < 1) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress == 0x11 && J1939Pgn.IsBam(fields.Pgn, e.CanFrame.Data.Span[0]))
                bamOnWire.TrySetResult(true);
        };

        // Multi-frame BAM: 60 bytes is nine TP.DT frames. None of them are due until the
        // spacing above, so the session observed by the BAM is still the one in hand.
        var payload = new byte[60];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i;
        var sendTask = node.SendAsync(new J1939Message(0xFED2u, payload, destinationAddress: 0xFF));
        await bamOnWire.Task.AsTaskWithTimeout(ShortTimeout);
        sendTask.IsCompleted.Should().BeFalse(
            "the BAM has gone out and the next TP.DT is still a packet-spacing away");

        // Kick off a reclaim to a different preferred address. BeginClaim clears the
        // captured address, and (with the Bugbot 3600591973 fix) synchronously disposes the
        // shared TP channel — either way SendCoreAsync must not report success.
        var reclaimTask = node.ClaimAddressAsync(0x22);

        Func<Task> awaitSend = () => sendTask.WithTimeout(ShortTimeout);
        await awaitSend.Should().ThrowAsync<J1939NoAddressException>(
            "an in-flight send whose captured SA was invalidated by a concurrent " +
            "ClaimAddressAsync must surface the same J1939NoAddressException as the pre-send gate");

        // The reclaim itself must still complete cleanly on the new SA — the send failure
        // does not tear down the claim state machine.
        await reclaimTask.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be((byte)0x22);
    }

    // ---------------------------------------------------------------------------------------
    // #347 (J9): a multi-frame send passes the claim gate, and a stronger peer's claim for the
    // same address is processed on the actor before the send picks up the TP channel -- the
    // actor has cleared the address and rebound the channel to 0xFE by then. The channel the
    // send finds carries 0xFE, not the address it captured. Before the fix that opened a
    // single-use channel on the captured address and sent the whole BAM session under it,
    // which is the peer's address from the moment its claim was processed (SAE J1939-81);
    // HasReclaimCrossed threw only once the session had gone out. The send must refuse, and
    // nothing of a TP session from that address may reach the wire.
    //
    // The window is one actor turn on the sender's thread, so the sender is held in it
    // (J1939NodeImpl.AfterSendGate) while the loss is driven through the wire: forced, not
    // sampled.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task Send_MultiFrame_AdmittedBeforeALoss_SendsNoSessionUnderTheLostAddress()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // the peer that unseats the owner
        using var busC = Open(session, 2); // spectator: watches for TP traffic from the lost SA
        using var serviceA = new CanBusService(busA);

        // Owner's NAME is numerically higher -> lower priority -> unseated by the peer's claim
        // for the same SA (SAE J1939-81 §4.4.3.2).
        var announce = TimeSpan.FromMilliseconds(80);
        using var owner = new J1939NodeImpl(serviceA, new J1939NodeOptions(Name(0x000200))
        {
            ClaimAnnounceTimeout = announce,
        }, ownsService: false);
        using var peer = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010))
        {
            ClaimAnnounceTimeout = announce,
        });

        const byte contendedSa = 0x50;
        await owner.ClaimAddressAsync(contendedSa).WithTimeout(ShortTimeout);
        owner.ClaimState.Should().Be(J1939ClaimState.Claimed);
        owner.Address.Should().Be(contendedSa);

        using var tpFromLostSaSeen = new SemaphoreSlim(0);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != contendedSa) return;
            if (J1939Pgn.IsTransportCm(fields.Pgn) || J1939Pgn.IsTransportDt(fields.Pgn))
                tpFromLostSaSeen.Release();
        };

        var lost = new TaskCompletionSource<J1939ClaimEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.AddressClaimChanged += (_, e) =>
        {
            if (e.State != J1939ClaimState.Claimed) lost.TrySetResult(e);
        };

        // Hold the sender once it is past the gate: the loss below lands in the window
        // between the gate's verdict and the send's read of the TP channel.
        var atGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        owner.AfterSendGate = () =>
        {
            atGate.TrySetResult(true);
            release.Wait(ShortTimeout);
        };

        // 60 bytes is a BAM of nine TP.DT frames. SendAsync runs synchronously up to the hold,
        // so it is started off this thread.
        var payload = new byte[60];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i;
        var sendTask = Task.Run(() => owner.SendAsync(new J1939Message(0xFED2u, payload, destinationAddress: 0xFF)));
        await atGate.Task.AsTaskWithTimeout(ShortTimeout);

        // The peer's claim unseats the owner: address cleared, channel rebound to 0xFE, state
        // left Claimed -- all on the actor, while the sender is still held past its gate.
        await peer.ClaimAddressAsync(contendedSa).WithTimeout(ShortTimeout);
        peer.Address.Should().Be(contendedSa);
        (await lost.Task.AsTaskWithTimeout(ShortTimeout)).State.Should().NotBe(J1939ClaimState.Claimed);
        owner.Address.Should().BeNull();

        release.Set();
        Func<Task> awaitSend = () => sendTask.WithTimeout(ShortTimeout);
        await awaitSend.Should().ThrowAsync<J1939NoAddressException>(
            "the address the send captured is the peer's since its claim was processed");

        // A session the send had started would already be on its way across the hub when the
        // send completed, so the negative gets WireWindow for it.
        (await tpFromLostSaSeen.WaitAsync(WireWindow)).Should().BeFalse(
            "no TP.CM or TP.DT may go out under an address the node has lost");
    }

    // ---------------------------------------------------------------------------------------
    // #347, the interval inside the loss itself (Codex on #368). Every loss path clears the
    // address before RebindTransportOnLoop retires the channel, so between the two the channel
    // still carries the lost address and is not yet disposed. A send that passed the gate before
    // the loss and reaches the channel in that interval finds SourceAddress equal to the address
    // it captured, so the sender-side comparison lets it through; only the channel, reading the
    // node's address again on its own loop where the session starts, can refuse it.
    //
    // Forced, not sampled: the sender is held past its gate (AfterSendGate), the actor is held
    // in the loss between clearing the address and disposing the channel (BeforeTransportRebind),
    // and only then is the sender let go. The send has to fail while the actor is still held --
    // the refusal must not depend on the retirement it precedes -- and nothing of a TP session
    // from the lost address may reach the wire.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task Send_MultiFrame_ReachingTheChannelInsideTheLoss_SendsNoSessionUnderTheLostAddress()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1); // the peer that unseats the owner
        using var busC = Open(session, 2); // spectator: watches for TP traffic from the lost SA
        using var serviceA = new CanBusService(busA);

        // Owner's NAME is numerically higher -> lower priority -> unseated by the peer's claim
        // for the same SA (SAE J1939-81 §4.4.3.2).
        var announce = TimeSpan.FromMilliseconds(80);
        using var owner = new J1939NodeImpl(serviceA, new J1939NodeOptions(Name(0x000200))
        {
            ClaimAnnounceTimeout = announce,
        }, ownsService: false);
        using var peer = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010))
        {
            ClaimAnnounceTimeout = announce,
        });

        const byte contendedSa = 0x50;
        await owner.ClaimAddressAsync(contendedSa).WithTimeout(ShortTimeout);
        owner.ClaimState.Should().Be(J1939ClaimState.Claimed);

        using var tpFromLostSaSeen = new SemaphoreSlim(0);
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != contendedSa) return;
            if (J1939Pgn.IsTransportCm(fields.Pgn) || J1939Pgn.IsTransportDt(fields.Pgn))
                tpFromLostSaSeen.Release();
        };

        var atGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSender = new ManualResetEventSlim();
        owner.AfterSendGate = () =>
        {
            atGate.TrySetResult(true);
            releaseSender.Wait(ShortTimeout);
        };
        // Installed after the claim, so the first rebind it sees is the loss's. Held once.
        var inLoss = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseActor = new ManualResetEventSlim();
        owner.BeforeTransportRebind = () =>
        {
            if (!inLoss.TrySetResult(true)) return;
            releaseActor.Wait(ShortTimeout);
        };

        try
        {
            // 60 bytes is a BAM of nine TP.DT frames. SendAsync runs synchronously up to the
            // hold, so it is started off this thread.
            var payload = new byte[60];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i;
            var sendTask = Task.Run(() => owner.SendAsync(new J1939Message(0xFED2u, payload, destinationAddress: 0xFF)));
            await atGate.Task.AsTaskWithTimeout(ShortTimeout);

            // The peer's claim reaches the owner's actor, which clears the address and stops in
            // the rebind with the channel still on the lost address.
            var peerClaim = peer.ClaimAddressAsync(contendedSa);
            await inLoss.Task.AsTaskWithTimeout(ShortTimeout);
            owner.Address.Should().BeNull("the loss clears the address before it retires the channel");

            releaseSender.Set();
            Func<Task> awaitSend = () => sendTask.WithTimeout(ShortTimeout);
            await awaitSend.Should().ThrowAsync<J1939NoAddressException>(
                "the channel refuses a session whose address the node lost before it started");

            releaseActor.Set();
            await peerClaim.WithTimeout(ShortTimeout);
            peer.Address.Should().Be(contendedSa);

            // A session the channel had started would be on its way across the hub by now; the
            // negative gets WireWindow for it.
            (await tpFromLostSaSeen.WaitAsync(WireWindow)).Should().BeFalse(
                "no TP.CM or TP.DT may go out under an address the node has lost");
        }
        finally
        {
            releaseSender.Set();
            releaseActor.Set();
        }
    }

    // ---------------------------------------------------------------------------------------
    // FR-J1939-007: periodic single-frame PGN send. Every periodic PGN flows through the
    // node's SendAsync / actor loop (L2 scheduling) — the previous dual `IPeriodicTx` path
    // was collapsed to a single implementation (PR #33) so error handling and claim-gate
    // semantics are uniform across payload sizes.
    //
    // #171 (audit "still tight" budget): this test used to run on the wall clock, deliberately
    // NOT asserting grid alignment because the required measurement resolution was not
    // achievable there -- see StartPeriodicSend_MultiFrame_Emits_On_An_Exact_Grid_On_A_Clock_
    // The_Test_Drives's doc comment for why. The exact-grid pattern that sibling test earns
    // through a measured per-frame send cost applies just as well to a single frame, whose
    // emission is one CAN frame rather than a TP session: on a clock this test drives, "on the
    // grid" is exact, so this is now the same, stronger assertion the multi-frame sibling
    // makes, rather than a weaker mean-gap heuristic sized against a 10.56 s wall-clock budget
    // a 3x-loaded runner could still exhaust (the property the audit flagged).
    // ---------------------------------------------------------------------------------------
    // #251: a schedule disposed from the actor (a callback of the node) must not wait for an
    // emission that is stuck: the join is for a thread that can wait, and the actor is the one
    // thing an emission awaiting the bus would be waiting for. The transmit below blocks its pool
    // thread until the test lets go, so the emission cannot end by itself.
    [Fact]
    public async Task A_Periodic_Schedule_Disposed_From_The_Actor_Does_Not_Wait_For_Its_Emission()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var senderActor = clock.NewActor();
        using var sender = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false, senderActor)
        {
            PeriodicEmissionJoinTimeout = TimeSpan.FromMinutes(10),
        };
        await clock.RunUntilAsync(sender.ClaimAddressAsync(0xC1),
            step: TimeSpan.FromMilliseconds(50), giveUpAfter: ShortTimeout);

        const uint targetPgn = 0xFEE5u;
        using var release = new ManualResetEventSlim();
        var stuck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.OnTransmitting = frame =>
        {
            if (!frame.IsExtendedFrame) return;
            if (J1939Id.Decompose((uint)frame.ID).Pgn != targetPgn) return;
            stuck.TrySetResult(true);
            release.Wait();
        };
        var handle = sender.StartPeriodicSend(
            new J1939Message(targetPgn, new byte[] { 1, 2, 3, 4 }, priority: 6, destinationAddress: 0xFF),
            TimeSpan.FromMilliseconds(100));

        try
        {
            await clock.RunUntilAsync(stuck.Task, step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);

            // A mistaken join cannot finish within the hang guard: the emission stays held,
            // and its test-only join timeout is ten minutes. Host scheduling has no 1.5 s margin.
            await senderActor.PostAsync(handle.Dispose).WithTimeout(ShortTimeout);
            release.IsSet.Should().BeFalse("the actor returned before the emission was released");
        }
        finally
        {
            release.Set();
        }

        // Let go, the emission ends (the token it carries was cancelled by the disposal), counts
        // itself and releases the token source the disposal left to it.
        var deadline = DateTime.UtcNow + ShortTimeout;
        while (sender.PeriodicEmissionsCompleted < 1)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The stuck emission never ended.");
            await Task.Delay(5);
        }
    }

    // The emission waits for its confirmation, which the bus holds back: disposing the schedule
    // off the actor cancels the token the emission carries, and the emission ends quietly with
    // it. Without the cancellation it would run into the bus's confirm timeout (one second) and
    // report that as a failure. The outcome is judged, not a stopwatch: how long a cancellation
    // takes to be observed varies by hundreds of milliseconds between hosts (it took 620 ms on a
    // Windows runner), more than any bound that would still tell it from the timeout.
    [Fact]
    public async Task Disposing_A_Periodic_Schedule_Cancels_An_Emission_Waiting_For_Its_Confirmation()
    {
        using var bus = ControllableBus.DeferredEchoCapable(NewSession());
        using var node = J1939Node.Open(bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        var failures = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, ex) => { lock (failures) failures.Add(ex); };
        var claim = node.ClaimAddressAsync(0x11);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout);
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        await claim.WithTimeout(ShortTimeout);

        using var handle = node.StartPeriodicSend(
            new J1939Message(0xFEE5u, new byte[] { 1, 2, 3 }, priority: 6, destinationAddress: J1939Pgn.GlobalAddress),
            TimeSpan.FromMilliseconds(50));
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout); // the emission waits for its echo

        handle.Dispose();

        // The emission has ended by the time the confirm timeout would have: let it run past it.
        var impl = (J1939NodeImpl)node;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (impl.PeriodicEmissionsCompleted < 1)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The emission never ended.");
            await Task.Delay(5);
        }
        await Task.Delay(TimeSpan.FromSeconds(1.5)); // past the confirm timeout, for a failure to be reported
        lock (failures) failures.Should().BeEmpty("a cancelled emission ends quietly; an uncancelled one reports the confirm timeout");
    }

    // A teardown step that throws (the owned service's Dispose here) is the disposal's failure,
    // and DisposeAsync tells its caller.
    [Fact]
    public async Task DisposeAsync_Reports_A_Teardown_That_Threw()
    {
        var starved = new StarvedReaderBusService { DisposeFault = new InvalidOperationException("the service would not dispose") };
        var node = new J1939NodeImpl(starved, new J1939NodeOptions(Name(1)), ownsService: true);

        var disposal = node.DisposeAsync().AsTask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => disposal);
    }

    [Fact]
    public async Task DisposeAsync_On_The_Actor_After_A_Failed_Disposal_Reports_The_Failure()
    {
        using var actor = new ProtocolActor();
        var starved = new StarvedReaderBusService { DisposeFault = new InvalidOperationException("the service would not dispose") };
        var node = new J1939NodeImpl(starved, new J1939NodeOptions(Name(1)), ownsService: true, actor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.DisposeAsync().AsTask());

        var onActor = await actor.PostAsync(() => node.DisposeAsync().AsTask());

        await Assert.ThrowsAsync<InvalidOperationException>(() => onActor);
    }

    // Two DisposeAsync calls at once are one disposal: both return the same task, so neither
    // completes before the disposal has.
    [Fact]
    public async Task Concurrent_DisposeAsync_Calls_Return_One_Disposal()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false);

        var first = node.DisposeAsync().AsTask();
        var second = node.DisposeAsync().AsTask();

        // The same completion, and one that has not been handed out before the disposal ended.
        second.Should().BeSameAs(first);
        if (await Task.WhenAny(first, Task.Delay(ShortTimeout)) != first)
            throw new TimeoutException("The disposal did not finish.");
        await first;
    }

    // DisposeAsync does not hold the caller's thread while the node waits for its readers, and from
    // the actor it runs in place.
    [Fact]
    public async Task DisposeAsync_Completes_From_Outside_And_From_The_Actor()
    {
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        using var outside = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false);
        var outsideDisposal = outside.DisposeAsync().AsTask();
        if (await Task.WhenAny(outsideDisposal, Task.Delay(ShortTimeout)) != outsideDisposal)
            throw new TimeoutException("DisposeAsync did not finish.");
        await outsideDisposal;

        using var actor = new ProtocolActor();
        var inside = new J1939NodeImpl(service, new J1939NodeOptions(Name(2)), ownsService: false, actor);
        await actor.PostAsync(() =>
        {
            // The real teardown is queued behind this turn, so waiting for it here would
            // wait for this very callback. Inspect the returned task before leaving the actor.
            var disposal = inside.DisposeAsync();
            disposal.IsCompleted.Should().BeTrue("an actor caller cannot await its queued teardown");
            disposal.GetAwaiter().GetResult();
        }).WithTimeout(ShortTimeout);
        await inside.DisposeAsync().AsTask().WithTimeout(ShortTimeout);
        Action use = () => _ = inside.ClaimState;
        use.Should().NotThrow(); // a disposed node still reports its last state
    }

    [Fact]
    public async Task StartPeriodicSend_SingleFrame_FiresAtConfiguredPeriod()
    {
        var period = TimeSpan.FromMilliseconds(120);
        const int requiredEmissions = 6;

        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var senderActor = clock.NewActor();
        using var sender = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false, senderActor);

        // The claim waits out its contention window on the same clock, so it needs the clock
        // moved before it can succeed -- it is a precondition here, not the subject.
        await clock.RunUntilAsync(sender.ClaimAddressAsync(0xC1),
            step: TimeSpan.FromMilliseconds(50), giveUpAfter: ShortTimeout);

        // A send costs virtual time from here on, as in the multi-frame sibling: on a clock
        // where sending is free, a send-then-delay loop lands on the same grid as an anchored
        // schedule and the slot assertions below could not tell them apart (Bugbot on #185).
        var perFrameCost = TimeSpan.FromMilliseconds(1);
        bus.OnTransmitting = _ => clock.Advance(perFrameCost);

        const uint targetPgn = 0xFEE5u; // PDU2, PS=0xE5 (arbitrary), well-known-ish
        var stamps = new List<TimeSpan>();
        var stampsLock = new object();
        bus.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0xC1) return;
            if (fields.Pgn != targetPgn) return;
            lock (stampsLock) stamps.Add(clock.Elapsed);
        };

        int Count() { lock (stampsLock) return stamps.Count; }

        var payload = new byte[] { 0x11, 0x22, 0x33, 0x44 };
        var message = new J1939Message(targetPgn, payload, priority: 6, destinationAddress: 0xFF);

        // The virtual resolution the period is bracketed to.
        var Step = TimeSpan.FromMilliseconds(1);

        var startedAt = clock.Elapsed;
        using (var handle = sender.StartPeriodicSend(message, period))
        {
            handle.Should().NotBeNull();

            for (var slot = 1; slot <= requiredEmissions; slot++)
            {
                var slotPoint = startedAt + TimeSpan.FromTicks(period.Ticks * slot);

                // Which period the schedule is actually on is decided here, by asking the actor
                // which instant its next tick is armed for -- see the multi-frame sibling's doc
                // comment for why the wire cannot answer it and a jump straight to the slot is
                // not sufficient on its own.
                var remaining = slotPoint - clock.Elapsed;
                await clock.WaitUntilTimerArmedAsync(senderActor, remaining, ShortTimeout, Step);
                var armed = await senderActor.NextTimerDelayAsync();
                var lateBy = armed is { } delay && delay > remaining ? delay - remaining : TimeSpan.Zero;

                // One tick short of the slot: corroboration on the wire that the tick armed
                // above has not fired early. It is the barrier, not this, that pins the period.
                await clock.AdvanceToAsync(slotPoint - Step);
                await clock.SettleAsync();
                Count().Should().Be(slot - 1,
                    "the clock is one tick short of slot {0}, so that emission is not due yet",
                    slot);

                await clock.AdvanceToAsync(slotPoint);
                if (lateBy > TimeSpan.Zero)
                    await clock.AdvanceAsync(lateBy);
                await WaitForAnnouncesAsync(Count, slot);

                // The frame on the wire is not the end of the emission: OnTick drops a tick
                // whose predecessor is still in flight, and that state clears on the node's own
                // loop. Waiting for the node to say so is what keeps the next slot's assertion
                // about the grid rather than about a race.
                await WaitForAnnouncesAsync(() => sender.PeriodicEmissionsCompleted, slot);
            }
        }

        // Post-dispose. Every emission above was waited out to completion, so nothing is in
        // flight: the schedule must have left no tick armed, and period after period -- one at a
        // time, since a single jump would let a live schedule coalesce its ticks into one --
        // must add no frame (Codex on #185).
        var countAtDispose = Count();
        (await senderActor.NextTimerDelayAsync()).Should().BeNull(
            "disposing the handle cancels the schedule's tick");
        for (var quiet = 0; quiet < 3; quiet++)
        {
            await clock.AdvanceAsync(period);
            await clock.SettleAsync();
        }
        sender.PeriodicEmissionsCompleted.Should().Be(requiredEmissions, "no tick started a send after Dispose");
        Count().Should().Be(countAtDispose, "disposing the handle must stop the periodic loop");

        List<TimeSpan> snapshot;
        lock (stampsLock) snapshot = new List<TimeSpan>(stamps);
        snapshot.Count.Should().BeGreaterThanOrEqualTo(requiredEmissions);

        // Every emission sits on its slot -- no earlier, and not on a later one either (which a
        // schedule that restarted its period after each send would have drifted onto).
        for (var i = 0; i < requiredEmissions; i++)
        {
            var slotPoint = startedAt + TimeSpan.FromTicks(period.Ticks * (i + 1));
            snapshot[i].Should().BeGreaterThanOrEqualTo(slotPoint,
                "emission {0} is triggered by the clock reaching its slot", i + 1);
            snapshot[i].Should().BeLessThan(slotPoint + period,
                "emission {0} belongs to slot {0} and not to a later one", i + 1);
        }
    }

    /// <summary>
    /// #92 step 2, J1939 half: the same fixed-rate property, on a clock the test drives.
    ///
    /// The wall-clock version calibrated a period from a measured send, then allowed gaps
    /// 30 % off the grid — a tolerance picked to survive the slowest runner seen so far, which is
    /// the shape #92 says gets widened again next time. It is gone: host latency is not a
    /// property the schedule promises, so nothing here gates on it. The node schedules against a clock
    /// only this test moves, so "on the grid" is exact.
    ///
    /// <b>The trap this test had to avoid.</b> A virtual clock makes work free, and this test
    /// distinguishes anchor scheduling from a send-then-delay loop <em>only because a send takes
    /// time</em>. Two things restore that. The bus double charges virtual time for every frame it
    /// transmits, so an emission costs what a real one would; and each round advances to an
    /// absolute grid slot rather than by one period, so drift is not carried along with the
    /// goalposts. Under send-then-delay the next emission falls due a whole send-cost past the
    /// slot and so does not happen at all while the clock sits on it, which this reports as the
    /// emission never arriving.
    ///
    /// Both halves were needed, and finding that out took a wrong mutation first: rescheduling
    /// from "now" <em>inside OnTick</em> changes nothing, because OnTick runs before the send has
    /// cost anything. The hypothesis this guards against is structural — a loop that awaits the
    /// send and only then starts its delay — and only a mutation shaped like that discriminates.
    /// </summary>
    [Fact]
    public async Task StartPeriodicSend_MultiFrame_Emits_On_An_Exact_Grid_On_A_Clock_The_Test_Drives()
    {
        var period = TimeSpan.FromMilliseconds(200);
        var perFrameCost = TimeSpan.FromMilliseconds(1);
        const int requiredEmissions = 6;

        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);

        // Every transmitted frame costs virtual time, so a BAM emission is not free: a 60-byte
        // payload is one TP.CM announce plus nine TP.DT frames.
        bus.OnTransmitting = _ => clock.Advance(perFrameCost);

        var nodeOptions = new J1939NodeOptions(Name(1))
        {
            TransportOptions = new J1939TpOptions().With(bamPacketSpacing: TimeSpan.FromMilliseconds(1)),
        };
        var senderActor = clock.NewActor();
        using var sender = new J1939NodeImpl(service, nodeOptions, ownsService: false, senderActor);

        // The claim waits out its contention window on the same clock, so it needs the clock
        // moved before it can succeed -- it is a precondition here, not the subject.
        await clock.RunUntilAsync(sender.ClaimAddressAsync(0xC1),
            step: TimeSpan.FromMilliseconds(50), giveUpAfter: ShortTimeout);

        const uint targetPgn = 0xFEE6u;
        var announces = new List<TimeSpan>();
        var announcesLock = new object();
        var dataFrames = 0;
        bus.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.SourceAddress != 0xC1) return;
            // Data frames of the transfer: counted so a round can wait for the whole emission,
            // not just its announce. A tick arriving while the previous emission is still in
            // flight is dropped by design (one TP session per schedule), so advancing early
            // would be testing that rule instead of the grid.
            if (J1939Pgn.IsTransportDt(fields.Pgn)) { Interlocked.Increment(ref dataFrames); return; }
            if (!J1939Pgn.IsTransportCm(fields.Pgn)) return;
            var data = e.CanFrame.Data.Span;
            if (data.Length < 8 || data[0] != J1939TpFrames.ControlBam) return;
            if (J1939TpFrames.ReadDataPgn(data) != targetPgn) return;
            lock (announcesLock) announces.Add(clock.Elapsed);
        };

        var payload = Enumerable.Range(0, 60).Select(i => (byte)(i & 0xFF)).ToArray();
        var message = new J1939Message(targetPgn, payload, priority: 6, destinationAddress: 0xFF);

        int Count() { lock (announcesLock) return announces.Count; }

        // 60 bytes over 7-byte data frames is 9 per emission.
        const int dataFramesPerEmission = 9;

        // The virtual resolution the period is bracketed to.
        var Step = TimeSpan.FromMilliseconds(1);

        var startedAt = clock.Elapsed;
        using (sender.StartPeriodicSend(message, period))
        {
            for (var slot = 1; slot <= requiredEmissions; slot++)
            {
                var slotPoint = startedAt + TimeSpan.FromTicks(period.Ticks * slot);

                // Which period the schedule is actually on is decided here, by asking the
                // actor which instant its next tick is armed for. A shorter period arms a nearer
                // one, and no jump this loop makes can turn that into a match.
                //
                // The wire cannot answer it. A jump straight to the slot passes over the earlier
                // deadline of a shorter period, Reschedule coalesces the missed anchors, and
                // exactly one emission comes out either way -- Codex found that on the first
                // revision, and halving the period confirmed it. The one-tick-short probe below
                // was the first answer and is not sufficient on its own either: SettleAsync ends
                // the actor callback, not the send it hands to the thread pool, so an early
                // emission can still be off the wire when Count() reads (Bugbot on #113).
                var remaining = slotPoint - clock.Elapsed;
                await clock.WaitUntilTimerArmedAsync(senderActor, remaining, ShortTimeout, Step);
                // DueTimestamp reads the clock again after the delay was computed. One send-cost
                // between those reads arms the tick a step past the slot; the grid assertion below
                // still requires the announce on that slot, give or take this one step.
                var armed = await senderActor.NextTimerDelayAsync();
                var lateBy = armed is { } delay && delay > remaining ? delay - remaining : TimeSpan.Zero;

                // One tick short of the slot: corroboration on the wire that the tick armed above
                // has not fired early. It is the barrier, not this, that pins the period.
                await clock.AdvanceToAsync(slotPoint - Step);
                await clock.SettleAsync();
                Count().Should().Be(slot - 1,
                    "the clock is one tick short of slot {0}, so that emission is not due yet",
                    slot);

                await clock.AdvanceToAsync(slotPoint);
                if (lateBy > TimeSpan.Zero)
                    await clock.AdvanceAsync(lateBy);
                await WaitForAnnouncesAsync(Count, slot);
                await WaitForAnnouncesAsync(() => Volatile.Read(ref dataFrames),
                    slot * dataFramesPerEmission);

                // The last data frame on the wire is not the end of the emission: OnTick drops a
                // tick whose predecessor is still in flight, and that state clears on the
                // transport's own loop. Waiting for the node to say so is what keeps the next
                // slot's assertion about the grid rather than about a race (Bugbot on #113).
                await WaitForAnnouncesAsync(() => sender.PeriodicEmissionsCompleted, slot);
            }
        }

        List<TimeSpan> snapshot;
        lock (announcesLock) snapshot = new List<TimeSpan>(announces);

        // Every announce sits on its slot. The send cost that accrued before it is exactly what a
        // send-then-delay loop would have added to the next due point, and it does not move these.
        for (var i = 0; i < requiredEmissions; i++)
        {
            var slotPoint = startedAt + TimeSpan.FromTicks(period.Ticks * (i + 1));
            snapshot[i].Should().BeGreaterThanOrEqualTo(slotPoint,
                "emission {0} is triggered by the clock reaching its slot", i + 1);
            snapshot[i].Should().BeLessThan(slotPoint + period,
                "emission {0} belongs to slot {0} and not to a later one: a schedule that "
                + "restarted its period after each send would have drifted past it", i + 1);
        }
    }

    // #95 -- a node must not raise its own transmissions as peer traffic. Run in both echo
    // worlds (#94) because the two answers to "does the adapter flag its echo?" reach the guard
    // by different routes, and the default test adapter only reaches one of them.
    //
    // The guard is an unconditional source-address check on application PGNs, matching what
    // J1939TpChannel already does. It sits after the Address Claim branch in HandleIncomingFrame,
    // so arbitration -- which runs on PGN 0xEE00 and is what has to see a peer wrongly using our
    // address -- is untouched by it. That is what dissolves the trade-off #95 left open: the
    // conjunction with IsEcho would have been precise on a flagging adapter and inert on every
    // other one.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Node_Does_Not_Raise_Its_Own_Broadcast_As_Peer_Traffic(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        const uint ownPgn = 0xFEF3u;
        const uint peerPgn = 0xFEF4u;

        // Our own broadcast first, the peer's second, both on the one bus this node reads. The
        // order is the barrier: a single subscription delivers in arrival order, so once the
        // peer's message has been raised, ours has already been through the reader and either
        // dropped or delivered. No wait for an absence, and nothing timing-dependent.
        await node.SendAsync(new J1939Message(ownPgn, new byte[] { 1, 2, 3 },
            destinationAddress: J1939Pgn.GlobalAddress)).WithTimeout(ShortTimeout);

        var peerFrame = CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, peerPgn, sourceAddress: 0x22),
            new byte[] { 4, 5, 6 }, isExtendedFrame: true);
        echo.InjectPeerFrame(peerFrame);

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == peerPgn)) break; }
            await Task.Delay(5);
        }

        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);

        snapshot.Should().Contain(m => m.Pgn == peerPgn,
            "a peer's broadcast must still be delivered -- the guard drops our own source "
            + "address, not everything that arrives");
        snapshot.Should().NotContain(m => m.SourceAddress == 0x11,
            "the node sent this itself, and an echo bus hands it straight back");
    }

    // #119 found that a frame this node transmitted under the address it is giving up walks past
    // the guard above during a re-claim -- BeginClaimRound clears the address before announcing
    // the new one -- and #121 found that the marker #119 added for it was bounded by the
    // arbitration window, not by the transmission it existed for: an echo delivered after the
    // claim completed passed both guards. The node now recognises its own frames by content,
    // against a ledger of what it transmitted, so the echo is recognised whenever it arrives.
    //
    // Reproduced without a wall-clock margin: the bus parks every echo, the echo of the frame
    // sent under the old address is withheld until the claim for the new one has completed, and
    // only then delivered. A peer's frame after it is the barrier that it was processed.
    [Fact]
    public async Task An_Echo_Sent_Under_The_Vacated_Address_Is_Not_Raised_Even_After_The_Claim_Completed()
    {
        using var bus = ControllableBus.DeferredEchoCapable(NewSession());
        using var node = J1939Node.Open(bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        var claimA = node.ClaimAddressAsync(0x11);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout);
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        await claimA.WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        // A broadcast under 0x11 whose echo the bus holds back -- this is the late echo.
        const uint ownPgn = 0xFEF3u;
        var ownFrame = CanFrame.Classic((int)J1939Id.ComposePgn(6, ownPgn, sourceAddress: 0x11),
            new byte[] { 1, 2, 3 }, isExtendedFrame: true);
        var ownSend = node.SendAsync(new J1939Message(ownPgn, new byte[] { 1, 2, 3 },
            destinationAddress: J1939Pgn.GlobalAddress));
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout);

        // Re-claim to 0x22: its announcement is the third parked echo. Withhold the broadcast's
        // echo for good on the bus (it is delivered by hand below), release the claim's, and let
        // the claim complete.
        var claimB = node.ClaimAddressAsync(0x22);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(3, ShortTimeout);
        bus.DeferredEchoes.DiscardNext().Should().BeTrue();  // the broadcast's echo, held back
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();  // the claim's
        await claimB.WithTimeout(ShortTimeout);
        node.ClaimState.Should().Be(J1939ClaimState.Claimed);
        node.Address.Should().Be(0x22);

        // The late echo, after the claim completed; then a peer's frame as the barrier.
        bus.RaiseObserved(ownFrame, isEcho: true);
        const uint peerPgn = 0xFEF4u;
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, peerPgn, sourceAddress: 0x33),
            new byte[] { 4, 5, 6 }, isExtendedFrame: true), isEcho: false);

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == peerPgn)) break; }
            await Task.Delay(5);
        }
        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);
        snapshot.Should().Contain(m => m.Pgn == peerPgn, "a peer is heard whatever else arrived");
        snapshot.Should().NotContain(m => m.SourceAddress == 0x11,
            "the node sent this frame itself; its echo is recognised by content, not by an "
            + "address the node happens to hold when the echo is finally processed");

        // The broadcast's own confirmation never came (its echo was withheld): the send faults,
        // which is the bus's doing and not the ledger's.
        await Assert.ThrowsAnyAsync<Exception>(() => ownSend.WithTimeout(ShortTimeout));
    }

    // #121, the other direction, and the one the marker got wrong by construction: a frame this
    // node did *not* send is a peer's, whatever address it carries and whatever the node is
    // doing with that address. The marker treated every frame under the vacated address as the
    // node's own echo for the length of the arbitration window; the ledger only ever matches what
    // the node transmitted, so a peer transmitting under the old address -- with or without a
    // claim of its own -- is heard even while the re-claim is in flight.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Frame_This_Node_Did_Not_Send_Is_Heard_Under_The_Vacated_Address_During_A_Reclaim(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromSeconds(2),
        });
        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        var reclaim = node.ClaimAddressAsync(0x22);
        var claiming = DateTime.UtcNow + ShortTimeout;
        while (node.ClaimState == J1939ClaimState.Claimed && DateTime.UtcNow < claiming)
            await Task.Delay(5);
        node.ClaimState.Should().NotBe(J1939ClaimState.Claimed,
            "the rest of this test is about the window where the node has no address");

        const uint underVacated = 0xFEF3u;
        echo.InjectPeerFrame(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, underVacated, sourceAddress: 0x11),
            new byte[] { 1, 2, 3 }, isExtendedFrame: true));

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == underVacated)) break; }
            await Task.Delay(5);
        }
        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);
        snapshot.Should().Contain(m => m.Pgn == underVacated && m.SourceAddress == 0x11,
            "this node never transmitted this frame, so it is a peer's -- the address it carries "
            + "being one this node is giving up does not make it the node's own echo");

        await reclaim.WithTimeout(ShortTimeout);
    }

    // Bugbot on #140: an echo the source-address guard drops has still come back, and its ledger
    // entry must go with it -- otherwise a peer sending the identical frame under that address
    // after a re-claim would match the stale entry and be dropped as an echo. Both echo worlds:
    // the source-address guard is what catches the echo here, the same in both.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task An_Echo_Dropped_By_The_Source_Address_Guard_Still_Leaves_The_Ledger(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        // Sent under 0x11, echoed at once, dropped by the source-address guard.
        const uint pgn = 0xFEF9u;
        await node.SendAsync(new J1939Message(pgn, new byte[] { 7, 7, 7 },
            destinationAddress: J1939Pgn.GlobalAddress)).WithTimeout(ShortTimeout);
        // Barrier: a peer frame after it has been processed once it is raised.
        const uint barrierPgn = 0xFEFAu;
        echo.InjectPeerFrame(CanFrame.Classic((int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));
        var barrier = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < barrier)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == barrierPgn)) break; }
            await Task.Delay(5);
        }

        // Move away from 0x11; a peer then sends the very same frame under it.
        await node.ClaimAddressAsync(0x22).WithTimeout(ShortTimeout);
        echo.InjectPeerFrame(CanFrame.Classic((int)J1939Id.ComposePgn(6, pgn, sourceAddress: 0x11),
            new byte[] { 7, 7, 7 }, isExtendedFrame: true));

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == pgn)) break; }
            await Task.Delay(5);
        }
        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);
        snapshot.Should().Contain(m => m.Pgn == pgn && m.SourceAddress == 0x11,
            "our own echo of this frame came back long ago and left the ledger; what arrives now is a peer's");
    }

    // #355 (J-1): the ledger on a bus that does not echo at all (SocketCAN or Kvaser in Normal
    // mode). The entry the send recorded never meets its echo; it used to stay until 64 newer
    // sends pushed it out, and a conforming peer that later took the vacated address and sent
    // the same frame -- an all-0xFF "not available" payload is the ordinary case -- was dropped
    // as this node's echo. The entry now lives ClaimEchoGrace past the send, as a claim marker
    // does. On a clock the test holds, so "past the grace" is a step, not a sleep.
    [Fact]
    public async Task A_Ledger_Entry_On_A_Bus_That_Does_Not_Echo_Expires_After_The_Grace()
    {
        const uint pgn = 0xFEF1u;
        var notAvailable = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);

        await node.SendAsync(new J1939Message(pgn, notAvailable)).WithTimeout(ShortTimeout);
        await ClaimOnClockAsync(node, clock, actor, 0x32, announce);
        await clock.AdvanceAsync(J1939NodeImpl.ClaimEchoGrace);

        var heard = WaitForMessageAsync(node, m => m.Pgn == pgn && m.SourceAddress == 0x31, ShortTimeout);
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, pgn, sourceAddress: 0x31), notAvailable,
            isExtendedFrame: true), isEcho: false);
        (await heard).Payload.ToArray().Should().Equal(notAvailable,
            "nothing echoes on this bus, so past the grace the frame under the vacated address is the peer's");
    }

    // Codex on #397, the ledger's half: an echo of an application frame that arrived inside the
    // grace is the node's own even when the actor gets to it after the grace -- here after the
    // node moved to another address, where the frame would otherwise be raised as a peer's.
    [Fact]
    public async Task A_Ledger_Echo_That_Arrived_Inside_The_Grace_Is_Ours_However_Late_The_Actor_Gets_To_It()
    {
        const uint pgn = 0xFEF1u;
        var data = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);
        await node.SendAsync(new J1939Message(pgn, data)).WithTimeout(ShortTimeout);
        await ClaimOnClockAsync(node, clock, actor, 0x32, announce);

        var raised = new List<J1939Message>();
        node.MessageReceived += (_, m) => { lock (raised) raised.Add(m); };
        var echo = CanFrame.Classic((int)J1939Id.ComposePgn(6, pgn, sourceAddress: 0x31), data, isExtendedFrame: true);
        node.AfterFrameRead = canId => { if (canId == (uint)echo.ID) clock.Advance(J1939NodeImpl.ClaimEchoGrace); };
        const uint barrierPgn = 0xFEF4u;
        var barrier = WaitForMessageAsync(node, m => m.Pgn == barrierPgn, ShortTimeout);
        bus.RaiseObserved(echo, isEcho: true);
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true), isEcho: false);
        await barrier;

        lock (raised) raised.Should().NotContain(m => m.Pgn == pgn,
            "the echo arrived 80 ms after the send returned, inside the grace, so it is the node's own");
    }

    // The same bus, a send the driver refused: nothing was handed over, so no echo can come and
    // the entry goes at once -- the peer under the vacated address is heard without any grace.
    [Fact]
    public async Task A_Rejected_Send_Leaves_No_Ledger_Entry()
    {
        const uint pgn = 0xFEF1u;
        var notAvailable = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);

        bus.AcceptTransmit = false;
        Func<Task> send = () => node.SendAsync(new J1939Message(pgn, notAvailable)).WithTimeout(ShortTimeout);
        (await send.Should().ThrowAsync<J1939NodeException>()).Which.Message.Should().Contain("Rejected");
        bus.AcceptTransmit = true;
        await ClaimOnClockAsync(node, clock, actor, 0x32, announce);

        var heard = WaitForMessageAsync(node, m => m.Pgn == pgn && m.SourceAddress == 0x31, ShortTimeout);
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, pgn, sourceAddress: 0x31), notAvailable,
            isExtendedFrame: true), isEcho: false);
        (await heard).SourceAddress.Should().Be(0x31, "a rejected send never reached the wire and owes no echo");
    }

    private static async Task ClaimOnClockAsync(J1939NodeImpl node, VirtualClock clock, ProtocolActor actor,
        byte address, TimeSpan announce)
    {
        var claim = node.ClaimAddressAsync(address);
        await clock.WaitUntilTimerArmedAsync(actor, announce, ShortTimeout);
        await clock.AdvanceAsync(announce);
        await claim.WithTimeout(ShortTimeout);
        node.Address.Should().Be(address);
    }

    // Bugbot on #140: the carve-out that serves a frame directed to this node needs an address to
    // be directed to. While the node holds none (a re-claim in flight), -1 cast to a byte is the
    // global address, and a broadcast echo -- a Request this node sent to everyone -- would read
    // as directed to us and be raised. Reproduced with the echo withheld until the address is gone.
    [Fact]
    public async Task A_Broadcast_Echo_Arriving_While_The_Node_Holds_No_Address_Is_Still_Dropped()
    {
        using var bus = ControllableBus.DeferredEchoCapable(NewSession());
        using var node = J1939Node.Open(bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        var claimA = node.ClaimAddressAsync(0x11);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout);
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        await claimA.WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        // A broadcast Request (PDU1 to 0xFF) whose echo the bus holds back.
        var request = node.RequestPgnAsync(0xFEEEu, destinationAddress: J1939Pgn.GlobalAddress);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout);

        // Re-claim: the address is cleared for the arbitration window. Deliver the request's echo
        // now, while the node holds no address, then let the claim finish.
        var claimB = node.ClaimAddressAsync(0x22);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(3, ShortTimeout);
        node.Address.Should().BeNull();
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();  // the request's echo, arriving while unclaimed
        // The request's own task faults: its address was invalidated in flight, the rule
        // Send_InFlightAcrossReclaim_FailsWithNoAddressException pins. The frame was on the wire.
        await Assert.ThrowsAsync<J1939NoAddressException>(() => request.WithTimeout(ShortTimeout));
        const uint barrierPgn = 0xFEFAu;
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true), isEcho: false);
        var barrier = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < barrier)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == barrierPgn)) break; }
            await Task.Delay(5);
        }
        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);
        snapshot.Should().Contain(m => m.Pgn == barrierPgn);
        snapshot.Should().NotContain(m => J1939Pgn.IsRequest(m.Pgn),
            "the node sent this request itself; a broadcast is not directed to a node that holds no address");

        bus.DeferredEchoes.ReleaseAll();
        await claimB.WithTimeout(ShortTimeout);
    }

    // #121 across claim rounds: a re-claim cancelled while in flight, then completed for a third
    // address, and the echo of the frame sent under the first address still arrives after all of
    // it. The ledger is not touched by claim rounds at all, so nothing here can forget the frame;
    // the test pins that the cancellation does not either (#119 had a marker that a second round
    // wiped). Since #58 a second claim no longer replaces one in flight -- it faults -- so the
    // first is cancelled by its caller here.
    [Fact]
    public async Task An_Echo_Sent_Under_The_Vacated_Address_Is_Not_Raised_After_A_Cancelled_Reclaim()
    {
        using var bus = ControllableBus.DeferredEchoCapable(NewSession());
        using var node = J1939Node.Open(bus, new J1939NodeOptions(Name(1))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        var claimA = node.ClaimAddressAsync(0x11);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(1, ShortTimeout);
        bus.DeferredEchoes.ReleaseNext().Should().BeTrue();
        await claimA.WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        const uint ownPgn = 0xFEF7u;
        var ownFrame = CanFrame.Classic((int)J1939Id.ComposePgn(6, ownPgn, sourceAddress: 0x11),
            new byte[] { 1, 2, 3 }, isExtendedFrame: true);
        var ownSend = node.SendAsync(new J1939Message(ownPgn, new byte[] { 1, 2, 3 },
            destinationAddress: J1939Pgn.GlobalAddress));
        await bus.DeferredEchoes.WaitForEnqueuedAsync(2, ShortTimeout);

        using var cancel = new CancellationTokenSource();
        var superseded = node.ClaimAddressAsync(0x22, cancel.Token);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(3, ShortTimeout);
        cancel.Cancel();
        Func<Task> awaitSuperseded = () => superseded.WithTimeout(ShortTimeout);
        await awaitSuperseded.Should().ThrowAsync<TaskCanceledException>();
        var reclaim = node.ClaimAddressAsync(0x23);
        await bus.DeferredEchoes.WaitForEnqueuedAsync(4, ShortTimeout);

        bus.DeferredEchoes.DiscardNext().Should().BeTrue();  // the broadcast's echo, held back
        bus.DeferredEchoes.ReleaseAll();                     // both claims' announcements
        await reclaim.WithTimeout(ShortTimeout);
        node.Address.Should().Be(0x23);

        bus.RaiseObserved(ownFrame, isEcho: true);
        const uint peerPgn = 0xFEF8u;
        bus.RaiseObserved(CanFrame.Classic((int)J1939Id.ComposePgn(6, peerPgn, sourceAddress: 0x33),
            new byte[] { 4, 5, 6 }, isExtendedFrame: true), isEcho: false);

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == peerPgn)) break; }
            await Task.Delay(5);
        }
        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);
        snapshot.Should().Contain(m => m.Pgn == peerPgn);
        snapshot.Should().NotContain(m => m.SourceAddress == 0x11,
            "0x11 is the address this node transmitted the frame under; two claim rounds later "
            + "its echo is still its own");

        await Assert.ThrowsAnyAsync<Exception>(() => ownSend.WithTimeout(ShortTimeout));
    }

    // The other half of the guard above: the memory of a vacated address must expire. Without the
    // claim-in-flight condition it does not, and a node that lost its address goes deaf for good
    // to whoever now holds it -- which is worse than the defect the memory fixes, and which
    // nothing caught until this test existed.
    //
    // Two real nodes rather than the echo fixture, because the state this needs is a node
    // *unseated by contention*: address cleared, claim no longer in flight, and the peer that won
    // now transmitting from that very address.
    [Fact]
    public async Task A_Vacated_Address_Stops_Being_Ours_Once_The_Claim_Is_Over()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        const byte contended = 0x40;
        using var owner = J1939Node.Open(busA, new J1939NodeOptions(Name(0x000200))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });
        // Lower NAME wins arbitration, so this peer takes the address off the owner.
        using var winner = J1939Node.Open(busB, new J1939NodeOptions(Name(0x000010))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        });

        await owner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        owner.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        await winner.ClaimAddressAsync(contended).WithTimeout(ShortTimeout);
        var lost = DateTime.UtcNow + ShortTimeout;
        while (owner.ClaimState == J1939ClaimState.Claimed && DateTime.UtcNow < lost)
            await Task.Delay(5);
        owner.ClaimState.Should().NotBe(J1939ClaimState.Claimed);
        owner.Address.Should().BeNull();

        const uint pgn = 0xFEF6u;
        await winner.SendAsync(new J1939Message(pgn, new byte[] { 9, 9, 9 },
            destinationAddress: J1939Pgn.GlobalAddress)).WithTimeout(ShortTimeout);

        var deadline = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == pgn)) break; }
            await Task.Delay(5);
        }

        List<J1939Message> snapshot;
        lock (seenLock) snapshot = new List<J1939Message>(seen);
        snapshot.Should().Contain(m => m.Pgn == pgn && m.SourceAddress == contended,
            "arbitration is over and this address belongs to the peer that won it; the unseated "
            + "node must hear its traffic rather than keep mistaking it for its own echo");
    }

    // #119, Codex: the self-source drop is unconditional, and RequestPgnAsync accepts this node's
    // own address as the destination. On an echo bus that is a working loopback -- the request
    // comes back and the application's responder serves it -- and it worked before the guard
    // existed, because nothing filtered self traffic at all. The echo carries sa == myAddr *and*
    // da == myAddr, so it was dropped before ever reaching the PDU1 destination check.
    //
    // Same rule the CANopen guard states for 0x600 + id: a frame explicitly directed at this node
    // is ours to serve whoever sent it.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Request_Addressed_To_This_Node_Survives_The_Self_Drop(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(Name(1)));
        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var arrived = WaitForMessageAsync(node,
            m => m.Pgn == J1939Pgn.Request && m.DestinationAddress == 0x11, ShortTimeout);

        await node.RequestPgnAsync(0xFEE5u, destinationAddress: 0x11).WithTimeout(ShortTimeout);

        var request = await arrived;
        request.SourceAddress.Should().Be(0x11,
            "the loopback is this node asking itself, so the source address is its own");
        request.Payload.ToArray().Should().Equal(0xE5, 0xFE, 0x00);
    }

    // The other half of the same carve-out, so it cannot be widened into "never drop anything with
    // our source address". A *broadcast* this node sent is still its own echo and must stay
    // dropped -- da is 0xFF there, never our address, and a PDU2 frame has no destination at all.
    [Theory]
    [MemberData(nameof(EchoWorldFixture.Both), MemberType = typeof(EchoWorldFixture))]
    public async Task A_Broadcast_Request_Is_Still_Dropped_As_Our_Own(EchoWorld world)
    {
        using var echo = EchoWorldFixture.Create(world, NewSession());
        using var node = J1939Node.Open(echo.Bus, new J1939NodeOptions(Name(1)));
        await node.ClaimAddressAsync(0x11).WithTimeout(ShortTimeout);

        var seen = new List<J1939Message>();
        var seenLock = new object();
        node.MessageReceived += (_, m) => { lock (seenLock) seen.Add(m); };

        await node.RequestPgnAsync(0xFEE5u).WithTimeout(ShortTimeout);

        // The barrier: a peer frame sent after ours on the one bus this node reads. A single
        // subscription delivers in arrival order, so this arriving proves ours has already been
        // through the reader.
        const uint barrierPgn = 0xFEFDu;
        echo.InjectPeerFrame(CanFrame.Classic(
            (int)J1939Id.ComposePgn(6, barrierPgn, sourceAddress: 0x33),
            new byte[] { 1 }, isExtendedFrame: true));

        var until = DateTime.UtcNow + ShortTimeout;
        while (DateTime.UtcNow < until)
        {
            lock (seenLock) { if (seen.Any(m => m.Pgn == barrierPgn)) break; }
            await Task.Delay(5);
        }

        lock (seenLock)
        {
            seen.Should().Contain(m => m.Pgn == barrierPgn);
            seen.Should().NotContain(m => m.Pgn == J1939Pgn.Request,
                "a broadcast request carries da == 0xFF, so it is this node's own echo and not "
                + "something addressed to it");
        }
    }

    // #113 -- the same ownership contract as the ISO-TP channel, at both of the node's exits.
    // A node opens its transport channel first and subscribes for itself second, so failing the
    // first Subscribe and failing the second reach different catch blocks; both had never run.
    // Codecov is what noticed, after I had asserted the rule repeatedly in review.
    //
    // Both halves are observed, and the second one only because Codex pointed out that the first
    // revision could not fail: it watched a subscription count that is zero whether or not the
    // node's own actor was disposed. RunningLoopCount is what a leaked actor moves.
    [Theory]
    // failOnCall 1 is the transport channel's own subscription, reaching the first catch;
    // 2 is the node's, reaching the second, which also disposes the transport it had opened.
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task A_Failed_Construction_Never_Disposes_An_Injected_Actor(
        int failOnCall, bool inject)
    {
        var session = NewSession();
        using var bus = Open(session, 0);
        using var inner = new CanBusService(bus);

        using var clock = new VirtualClock();
        var injected = inject ? clock.NewActor() : null;
        var failing = new ThrowingSubscribeService(inner, failOnCall);

        // Taken after the injected actor exists, so it is the baseline the failed construction
        // must come back to whichever row this is.
        var loopsBefore = ProtocolActor.RunningLoopCount;

        Action construct = () => new J1939NodeImpl(failing, new J1939NodeOptions(Name(1)),
            ownsService: false, injected);
        construct.Should().Throw<InvalidOperationException>();

        failing.SubscribeCalls.Should().Be(failOnCall,
            "the construction must have reached exactly the subscription this case fails");
        inner.SubscriptionCount.Should().Be(0,
            "a construction that failed must not leave a subscription behind");

        // Dispose joins the loop before returning, so no wait belongs here: a count still above
        // the baseline is a leak, not a loop that has yet to notice.
        ProtocolActor.RunningLoopCount.Should().Be(loopsBefore,
            "every actor the failed construction created -- the node's own and the transport "
            + "channel's -- must be disposed on the way out");

        if (injected is not null)
            (await injected.PostAsync(() => 42).WaitAsync(ShortTimeout)).Should().Be(42,
                "an injected actor belongs to the caller and must survive a failed construction");
    }

    /// <summary>
    /// Waits for a frame count to reach <paramref name="target"/>. A wait for an effect, not an
    /// assertion about how long it took: a slow runner delays this rather than failing it.
    /// </summary>
    private static async Task WaitForAnnouncesAsync(Func<int> count, int target)
    {
        var deadline = DateTime.UtcNow + ShortTimeout;
        while (count() < target)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Expected {target} frames, saw {count()}.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public void Updatable_Periodic_Send_Requires_A_Local_Claimed_Node_And_Valid_Payload()
    {
        var period = TimeSpan.FromMilliseconds(20);
        var message = new J1939Message(0xF004, new byte[8]);
        Assert.Throws<ArgumentNullException>(() => J1939Node.StartUpdatablePeriodicSend(null!, message, period));
        using var external = new CANopen.Cia510.Cia510TestNode();
        Assert.Throws<NotSupportedException>(() => external.StartUpdatablePeriodicSend(message, period));
        using var bus = ControllableBus.Plain(NewSession());
        using var node = J1939Node.Open(bus, new J1939NodeOptions(Name(1)));
        Assert.Throws<J1939NoAddressException>(() => node.StartUpdatablePeriodicSend(message, period));
        Assert.Throws<ArgumentOutOfRangeException>(() => node.StartUpdatablePeriodicSend(message, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            node.StartUpdatablePeriodicSend(new J1939Message(message.Pgn, new byte[1786]), period));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Periodic_Send_Uses_Only_Explicitly_Published_Payloads(bool updatable)
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, node.Options.ClaimAnnounceTimeout);

        var frames = new List<(uint Id, byte[] Payload)>();
        bus.OnTransmitting = frame => frames.Add(((uint)frame.ID, frame.Data.ToArray()));
        var period = TimeSpan.FromMilliseconds(20);
        var bytes = new byte[] { 1, 2 };
        var message = new J1939Message(0xEF00, bytes, priority: 3, destinationAddress: 0x42);
        using IDisposable schedule = updatable
            ? node.StartUpdatablePeriodicSend(message, period)
            : node.StartPeriodicSend(message, period);
        if (schedule is J1939PeriodicSend live)
        {
            // The first worker has its message but SendAsync has not yet copied its
            // bytes. Updating in place here would change the first emission too.
            node.AfterSendGate = () =>
            {
                node.AfterSendGate = null;
                live.UpdatePayload(new byte[] { 9, 9 });
            };
        }
        bytes[0] = 3;
        await clock.AdvanceAsync(period);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 1);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(7));
        if (updatable)
        {
            var handle = (J1939PeriodicSend)schedule;
            handle.UpdatePayload(bytes);
            bytes[1] = 4;
            handle.UpdatePayload(bytes);
            Assert.Throws<ArgumentOutOfRangeException>(() => handle.UpdatePayload(new byte[1786]));
        }
        bytes[0] = bytes[1] = 0;
        var remaining = TimeSpan.FromMilliseconds(13);
        await clock.WaitUntilTimerArmedAsync(actor, remaining, ShortTimeout);
        await clock.AdvanceAsync(remaining);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 2);

        Assert.Equal(2, frames.Count);
        Assert.All(frames, frame => Assert.Equal(J1939Id.ComposePgn(3, message.Pgn, 0x31, 0x42), frame.Id));
        Assert.Equal(new byte[] { 1, 2 }, frames[0].Payload);
        Assert.Equal(updatable ? new byte[] { 3, 4 } : new byte[] { 1, 2 }, frames[1].Payload);
        schedule.Dispose();
        if (updatable)
            Assert.Throws<ObjectDisposedException>(() => ((J1939PeriodicSend)schedule).UpdatePayload(bytes));
        Assert.Null(await actor.NextTimerDelayAsync());
        await clock.AdvanceAsync(period);
        Assert.Equal(2, node.PeriodicEmissionsStarted);
    }

    [Fact]
    public async Task Updatable_Periodic_Bam_Pins_Both_Packets_And_Skips_Busy_Ticks()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var transportActor = clock.NewActor();
        var spacing = TimeSpan.FromMilliseconds(60);
        var options = new J1939NodeOptions(Name(1))
        {
            TransportOptions = new J1939TpOptions().With(bamPacketSpacing: spacing),
        };
        using var node = new J1939NodeImpl(service, options, ownsService: false, actor,
            sa => new J1939TpChannel(service, sa, options.TransportOptions, ownsService: false, transportActor));
        await ClaimOnClockAsync(node, clock, actor, 0x31, options.ClaimAnnounceTimeout);

        var packets = new List<byte[]>();
        bus.OnTransmitting = frame =>
        {
            if (J1939Pgn.IsTransportDt(J1939Id.Decompose((uint)frame.ID).Pgn))
                packets.Add(frame.Data.ToArray());
        };
        var first = Enumerable.Range(1, 14).Select(n => (byte)n).ToArray();
        var next = Enumerable.Range(51, 14).Select(n => (byte)n).ToArray();
        var period = TimeSpan.FromMilliseconds(100);
        using var schedule = node.StartUpdatablePeriodicSend(new J1939Message(0xFEE6, first), period);
        await clock.AdvanceAsync(period);
        for (int emission = 1; emission <= 2; emission++)
        {
            // BAM at 100/300 ms, DT #1 at 160/360, busy tick at 200/400, DT #2 at 220/420.
            await clock.WaitUntilTimerArmedAsync(transportActor, spacing, ShortTimeout);
            await clock.AdvanceAsync(spacing);
            await clock.WaitUntilTimerArmedAsync(transportActor, spacing, ShortTimeout);
            if (emission == 1)
            {
                var scratch = next.ToArray();
                schedule.UpdatePayload(scratch);
                Array.Clear(scratch, 0, scratch.Length);
            }
            await clock.AdvanceAsync(period - spacing);
            Assert.Equal(emission, node.PeriodicEmissionsStarted);
            await clock.AdvanceAsync(spacing + spacing - period);
            await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, emission);
            var untilNext = TimeSpan.FromMilliseconds(80);
            await clock.WaitUntilTimerArmedAsync(actor, untilNext, ShortTimeout);
            if (emission == 1) await clock.AdvanceAsync(untilNext);
        }
        Assert.Equal(4, packets.Count);
        Assert.Equal(first.Concat(next), packets.SelectMany(packet => packet.Skip(1)));

        // The next BAM is announced but its first data packet is still waiting
        // on the frozen transport clock. Cancellation must end that wait.
        schedule.UpdatePayload(new byte[J1939TpFrames.MaxTpPayloadLength]);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(80));
        await clock.WaitUntilTimerArmedAsync(transportActor, spacing, ShortTimeout);
        await actor.PostAsync(schedule.Dispose).WithTimeout(ShortTimeout);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 3);
        Assert.Null(await actor.NextTimerDelayAsync());
        Assert.Null(await transportActor.NextTimerDelayAsync());
        await clock.AdvanceAsync(period);
        Assert.Equal(4, packets.Count);
    }

    [Fact]
    public async Task Updatable_Periodic_Send_Resumes_With_The_Latest_Payload_And_New_Address()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(2)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);
        var frames = new List<(byte Address, byte Value)>();
        bus.OnTransmitting = frame =>
        {
            var fields = J1939Id.Decompose((uint)frame.ID);
            if (fields.Pgn == 0xFEE6) frames.Add((fields.SourceAddress, frame.Data.Span[0]));
        };
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.BackgroundExceptionOccurred += (_, error) => failed.TrySetResult(error);
        var period = TimeSpan.FromMilliseconds(200);
        using var schedule = node.StartUpdatablePeriodicSend(new J1939Message(0xFEE6, new byte[] { 1 }), period);
        await clock.AdvanceAsync(period);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 1);
        await DrainObservedAsync(node, bus, AddressClaim(0x31, Name(1).ToBytes()));
        Assert.Null(node.Address);
        schedule.UpdatePayload(new byte[] { 2 });
        await clock.AdvanceAsync(period);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 2);
        Assert.IsType<J1939NoAddressException>(await failed.Task.WaitAsync(ShortTimeout));
        Assert.Single(frames);

        await ClaimOnClockAsync(node, clock, actor, 0x32, announce);
        await clock.AdvanceAsync(period - announce);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 3);
        Assert.Equal(new (byte, byte)[] { (0x31, 1), (0x32, 2) }, frames);
        node.Dispose();
        Assert.Throws<ObjectDisposedException>(() => schedule.UpdatePayload(new byte[] { 3 }));
        Assert.Null(await actor.NextTimerDelayAsync());
    }

    // #355: a periodic handle the application never disposed, on a node it did. With the node's
    // own actor the tick goes with that actor; with an injected one (the test seam) it outlived
    // the node, and the schedule ticked for ever -- each emission throwing on the disposed node,
    // each tick re-arming the next. The node's teardown, on the actor and so after any tick in
    // progress there, cancels the armed tick (Codex on #397: a check in the tick itself left a
    // Dispose between that check and the re-arm one period of retention).
    [Fact]
    public async Task A_Periodic_Schedule_Stops_Ticking_Once_Its_Node_Is_Disposed()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var period = TimeSpan.FromMilliseconds(100);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);

        using var schedule = node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1, 2, 3 }), period);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        node.Dispose();

        (await actor.NextTimerDelayAsync()).Should().BeNull("the node's teardown cancelled the schedule's armed tick");
        await clock.AdvanceAsync(period);
        node.PeriodicEmissionsCompleted.Should().Be(0, "no tick fired on the disposed node");
    }

    [Fact]
    public async Task Disposing_A_Periodic_Send_During_Its_Tick_Prevents_Rearming()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.EchoCapable(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)), ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, node.Options.ClaimAnnounceTimeout);

        var period = TimeSpan.FromMilliseconds(20);
        using var handle = node.StartUpdatablePeriodicSend(new J1939Message(0xF004, new byte[8]), period);
        node.BeforePeriodicRearm = handle.Dispose;
        await clock.AdvanceAsync(period);
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 1);
        Assert.Null(await actor.NextTimerDelayAsync());
        await clock.AdvanceAsync(period);
        Assert.Equal(1, node.PeriodicEmissionsStarted);
    }

    [Fact]
    public async Task A_Periodic_Cancellation_Callback_Failure_Is_Observable_After_Stopping_The_Timer()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var period = TimeSpan.FromMilliseconds(100);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);
        using var schedule = node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1 }), period);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        var cancellation = (CancellationTokenSource)schedule.GetType()
            .GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(schedule)!;
        var failure = new InvalidOperationException("periodic cancellation callback failed");
        using var registration = cancellation.Token.Register(() => throw failure);

        Assert.Throws<AggregateException>(schedule.Dispose).InnerExceptions.Should().ContainSingle()
            .Which.Should().BeSameAs(failure);
        (await actor.NextTimerDelayAsync()).Should().BeNull("the tick was stopped before cancellation");
        Action readToken = () => _ = cancellation.Token;
        readToken.Should().Throw<ObjectDisposedException>("cleanup releases the CTS despite the failing callback");
    }

    [Fact]
    public async Task A_Failed_Periodic_Start_Cleans_Up_Before_Any_Tick_Was_Armed()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        using var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);
        actor.Dispose();

        Action start = () => node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1 }), TimeSpan.FromMilliseconds(100));
        start.Should().Throw<ObjectDisposedException>("arming failed and cleanup must preserve that failure");
    }

    [Fact]
    public async Task A_Periodic_Emission_Can_Release_Its_Cts_Before_Dispose_Cancels_It()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var inner = new CanBusService(bus);
        using var parking = new ParkingSendService(inner);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var period = TimeSpan.FromMilliseconds(100);
        using var node = new J1939NodeImpl(parking, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);
        using var schedule = node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1 }), period);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        await clock.AdvanceAsync(period);
        await WaitForAnnouncesAsync(() => parking.Parked, 1);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        var tickField = schedule.GetType().GetField("_tick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tick = (IDeadline)tickField.GetValue(schedule)!;
        var send = (Task)schedule.GetType().GetField("_sendTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(schedule)!;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        tickField.SetValue(schedule, new PauseOnDisposeDeadline(tick, () =>
        {
            entered.TrySetResult(true);
            release.Wait();
        }));

        var disposal = Task.Run(schedule.Dispose);
        try
        {
            await entered.Task.WaitAsync(ShortTimeout);
            parking.Release();
            await send.WaitAsync(ShortTimeout); // its finally released the schedule's CTS
        }
        finally
        {
            parking.Release();
            release.Set();
            await disposal.WaitAsync(ShortTimeout);
        }
        node.PeriodicEmissionsCompleted.Should().Be(1);
        (await actor.NextTimerDelayAsync()).Should().BeNull("the schedule was stopped despite the CTS race");
    }

    private sealed class PauseOnDisposeDeadline : IDeadline
    {
        private readonly IDeadline _inner;
        private readonly Action _pause;
        public PauseOnDisposeDeadline(IDeadline inner, Action pause) { _inner = inner; _pause = pause; }
        public bool IsExpired => _inner.IsExpired;
        public bool IsCompleted => _inner.IsCompleted;
        public bool IsCancelled => _inner.IsCancelled;
        public bool Rearm(TimeSpan timeout) => _inner.Rearm(timeout);
        public bool Complete() => _inner.Complete();
        public void Dispose() { _inner.Dispose(); _pause(); }
    }

    // The other order (Codex on #397): a Dispose that lands while StartPeriodicSend is between its
    // own disposed check and registering the schedule. The teardown's list cannot hold it, so
    // StartPeriodicSend stops it itself and reports the disposal, as its first check would have.
    [Fact]
    public async Task A_Periodic_Schedule_Started_Across_A_Disposal_Is_Stopped()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);

        node.AfterPeriodicScheduleStarted = node.Dispose;
        Action start = () => node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1, 2, 3 }), TimeSpan.FromMilliseconds(100));

        start.Should().Throw<ObjectDisposedException>();
        (await actor.NextTimerDelayAsync()).Should().BeNull("no tick of the refused schedule is left armed");
    }

    // #355 (the previous review's M1): a tick whose previous emission is still in flight is
    // dropped, not queued -- a multi-frame PGN holds one TP session per send, and two of the same
    // schedule must not overlap. The grid tests wait each emission out before the next slot, so
    // none of them ever had one in flight at a tick. Here the first emission is parked in the
    // service across the second tick; the third, after it has finished, emits again.
    [Fact]
    public async Task A_Periodic_Tick_While_The_Previous_Emission_Is_In_Flight_Is_Dropped()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var inner = new CanBusService(bus);
        var parking = new ParkingSendService(inner);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var period = TimeSpan.FromMilliseconds(100);
        using var node = new J1939NodeImpl(parking, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);

        using var schedule = node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1, 2, 3 }), period);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        await clock.AdvanceAsync(period);
        await WaitForAnnouncesAsync(() => parking.Parked, 1); // the first emission waits on the service

        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        await clock.AdvanceAsync(period);
        node.PeriodicEmissionsStarted.Should().Be(1, "the second tick found the first emission still in flight");

        parking.Release();
        await WaitForAnnouncesAsync(() => node.PeriodicEmissionsCompleted, 1);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        await clock.AdvanceAsync(period);
        node.PeriodicEmissionsStarted.Should().Be(2, "with the first emission finished, the third tick emits");
    }

    // #355 (the previous review's M2): ticks that fell behind are coalesced, not burst out -- the
    // anchor advances by whole periods until it is in the future again. One jump of the clock
    // over three and a half periods fires one tick, which starts one emission and arms the next
    // tick at the next point of the grid, half a period away.
    [Fact]
    public async Task Periodic_Ticks_That_Fell_Behind_Are_Coalesced_Into_One()
    {
        using var clock = new VirtualClock();
        using var bus = ControllableBus.Plain(NewSession());
        using var service = new CanBusService(bus);
        var actor = clock.NewActor();
        var announce = TimeSpan.FromMilliseconds(80);
        var period = TimeSpan.FromMilliseconds(100);
        using var node = new J1939NodeImpl(service, new J1939NodeOptions(Name(1)) { ClaimAnnounceTimeout = announce },
            ownsService: false, actor);
        await ClaimOnClockAsync(node, clock, actor, 0x31, announce);

        using var schedule = node.StartPeriodicSend(new J1939Message(0xFEF1u, new byte[] { 1, 2, 3 }), period);
        await clock.WaitUntilTimerArmedAsync(actor, period, ShortTimeout);
        await clock.AdvanceAsync(TimeSpan.FromTicks(period.Ticks * 7 / 2));

        node.PeriodicEmissionsStarted.Should().Be(1, "three slots passed in one step, and they are one tick");
        await clock.WaitUntilTimerArmedAsync(actor, TimeSpan.FromTicks(period.Ticks / 2), ShortTimeout);
    }

    // The single-frame periodic path MUST refuse to start before ClaimAddressAsync completes,
    // mirroring SendAsync's pre-flight gate (Bugbot 3600377725) so no periodic traffic leaks
    // out with an invalid SA.
    [Fact]
    public async Task StartPeriodicSend_SingleFrame_BeforeClaim_ThrowsNoAddress()
    {
        var session = NewSession();
        using var busA = Open(session, 0);

        using var node = J1939Node.Open(busA, new J1939NodeOptions(Name(1)));
        node.ClaimState.Should().NotBe(J1939ClaimState.Claimed);

        var message = new J1939Message(0xFEE6u, new byte[] { 1, 2, 3 }, priority: 6,
            destinationAddress: 0xFF);

        Action act = () => node.StartPeriodicSend(message, TimeSpan.FromMilliseconds(50));
        act.Should().Throw<J1939NoAddressException>();

        // A subsequent successful claim + StartPeriodicSend must work.
        await node.ClaimAddressAsync(0xC2).WithTimeout(ShortTimeout);
        using var handle = node.StartPeriodicSend(message, TimeSpan.FromMilliseconds(80));
        handle.Should().NotBeNull();
    }

    // Bugbot 3603876664 regression: once the owning node loses its claim (a higher-priority
    // peer unseats it and it transitions to CannotClaim), the periodic schedule MUST stop
    // putting stale-SA frames on the wire. With the unified SendAsync path (PR #33),
    // SendAsync's pre-flight claim gate throws J1939NoAddressException on every subsequent
    // tick, so no CAN frame is emitted while the node is un-claimed. Assert the wire goes
    // quiet after unseating.
    //
    // #171: owner's actor runs on a VirtualClock, so both "the schedule really was running"
    // and "~2 periods of quiet after the loss" are deterministic advances instead of
    // wall-clock polling and a 130 ms sleep.
    [Fact]
    public async Task StartPeriodicSend_SingleFrame_StopsAfterAddressLoss()
    {
        using var clock = new VirtualClock();
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator: counts periodic emissions
        using var serviceA = new CanBusService(busA);
        var ownerActor = clock.NewActor();

        // Owner has a HIGHER numeric NAME → lower priority → will be unseated when the
        // peer with a lower NAME claims the same SA per SAE J1939-81 §4.4.3.2.
        var announce = TimeSpan.FromMilliseconds(80);
        var ownerOpts = new J1939NodeOptions(Name(0x000200)) { ClaimAnnounceTimeout = announce };
        var peerOpts = new J1939NodeOptions(Name(0x000010)) { ClaimAnnounceTimeout = announce };

        using var owner = new J1939NodeImpl(serviceA, ownerOpts, ownsService: false, ownerActor);
        using var peer = J1939Node.Open(busB, peerOpts);

        const byte contendedSa = 0x50;
        await clock.RunUntilAsync(owner.ClaimAddressAsync(contendedSa),
            step: TimeSpan.FromMilliseconds(20), giveUpAfter: ShortTimeout);
        owner.ClaimState.Should().Be(J1939ClaimState.Claimed);
        owner.Address.Should().Be(contendedSa);

        // Watch for the periodic PGN on the spectator bus so the schedule's "still emitting"
        // assertion is independent of the owner node's internal state and matches what
        // downstream ECUs actually observe.
        const uint targetPgn = 0xFEE7u;
        var count = 0;
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.Pgn != targetPgn) return;
            if (fields.SourceAddress != contendedSa) return;
            Interlocked.Increment(ref count);
        };

        var period = TimeSpan.FromMilliseconds(40);
        var message = new J1939Message(targetPgn, new byte[] { 0xA1, 0xA2 }, priority: 6,
            destinationAddress: 0xFF);
        using var handle = owner.StartPeriodicSend(message, period);

        // Move the clock through three ticks so the "stop" assertion below is meaningful (the
        // schedule really was running), each one proven armed before the clock advances past it.
        for (var i = 0; i < 3; i++)
        {
            await clock.WaitUntilTimerArmedAsync(ownerActor, period, ShortTimeout, TimeSpan.FromMilliseconds(2));
            await clock.AdvanceAsync(period);
            await WaitForAnnouncesAsync(() => Volatile.Read(ref count), i + 1);
            // The spectator may see the frame before its confirmation releases the schedule's
            // single-flight gate. Do not advance the next tick while that send is still busy.
            await WaitForAnnouncesAsync(() => owner.PeriodicEmissionsCompleted, i + 1);
        }

        // Peer with lower NAME claims the same SA. HandleIncomingAddressClaim's
        // "already claimed at SA + peer wins" branch flips the owner to CannotClaim and
        // clears its address, so subsequent SendAsync calls from the periodic loop fail
        // fast at the claim gate — no more frames go out under the previous SA.
        await peer.ClaimAddressAsync(contendedSa).WithTimeout(ShortTimeout);
        peer.Address.Should().Be(contendedSa);

        // Wait for the owner's state machine to observe the contest. This is a real wire round
        // trip with `peer` (a wall-clock node) landing on the owner's actor loop, not something
        // blocked on the frozen clock, so it stays a category-1 poll on the wall clock.
        var lossDeadline = DateTime.UtcNow + ShortTimeout;
        while (owner.ClaimState == J1939ClaimState.Claimed && DateTime.UtcNow < lossDeadline)
            await Task.Delay(10);
        owner.ClaimState.Should().NotBe(J1939ClaimState.Claimed);
        owner.Address.Should().BeNull();

        // Give the schedule a few more ticks to observe the state transition and let each
        // dispatched SendAsync (successful or gated) drain. Peer traffic on `contendedSa` is
        // filtered by NAME (owner's Name(0x200) ≠ peer's Name(0x010)), so any frames on
        // `contendedSa` that arrive here originate from the owner's periodic loop *not yet
        // stopping* -- that is exactly the bug we are guarding against.
        //
        // PeriodicEmissionsCompleted increments whether SendAsync succeeded or was gated (it
        // is bumped in OnTick's finally), so waiting for it here -- rather than merely settling
        // the actor -- is what proves each tick's send has actually run its course on the
        // thread pool before the wire count below is sampled.
        // Not armed-checked: the loss also schedules its own Cannot Claim backoff, which can
        // legitimately be the actor's nearer timer now, so "the periodic tick is the next
        // thing due" is no longer a safe assumption to check for -- only that enough ticks of
        // it have gone by.
        var countAfterLoss = Volatile.Read(ref count);
        var completedBeforeQuiet = owner.PeriodicEmissionsCompleted;
        for (var i = 0; i < 3; i++)
        {
            await clock.AdvanceAsync(period);
            await WaitForAnnouncesAsync(() => owner.PeriodicEmissionsCompleted, completedBeforeQuiet + i + 1);
        }
        // A completed send has handed its frame to the driver; the hub still delivers it on its
        // own thread, so the count gets a wall window before it is read (Bugbot on #185).
        await Task.Delay(WireWindow);
        var countAfterQuiet = Volatile.Read(ref count);

        // We tolerate at most one already-in-flight emission slipping past the state
        // transition. Anything more means the loop kept sending under a stale SA.
        (countAfterQuiet - countAfterLoss).Should().BeLessThanOrEqualTo(1,
            "the periodic loop must stop putting frames on the wire within ~2 periods " +
            "after the owner loses its claim; otherwise stale-SA frames would keep going " +
            "out under the previous address (Bugbot 3603876664)");
    }

    // Bugbot 3604386825 regression: send failures inside the periodic loop MUST reach the
    // application via BackgroundExceptionOccurred. Now that every periodic PGN uses the
    // SendAsync-based PeriodicSchedule (PR #33), that means: after the owner loses its
    // claim, SendAsync's pre-flight gate throws J1939NoAddressException on the next tick
    // and the schedule surfaces the exception. The earlier dual-path implementation had a
    // silent-error hole when the L1 fallback swallowed Transmit exceptions; this test
    // guards against that regression coming back.
    [Fact]
    public async Task StartPeriodicSend_SingleFrame_SurfacesSendErrors()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);

        var ownerOpts = new J1939NodeOptions(Name(0x000200))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        };
        var peerOpts = new J1939NodeOptions(Name(0x000010))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        };

        using var owner = J1939Node.Open(busA, ownerOpts);
        using var peer = J1939Node.Open(busB, peerOpts);

        var backgroundExceptions = new List<Exception>();
        var exLock = new object();
        owner.BackgroundExceptionOccurred += (_, ex) =>
        {
            lock (exLock) backgroundExceptions.Add(ex);
        };

        const byte contendedSa = 0x53;
        await owner.ClaimAddressAsync(contendedSa).WithTimeout(ShortTimeout);
        owner.Address.Should().Be(contendedSa);

        var period = TimeSpan.FromMilliseconds(40);
        var message = new J1939Message(0xFEE9u, new byte[] { 0xC1, 0xC2 }, priority: 6,
            destinationAddress: 0xFF);
        using var handle = owner.StartPeriodicSend(message, period);

        // Peer unseats the owner → SendAsync's claim gate starts throwing
        // J1939NoAddressException on every scheduled emission. PeriodicSchedule.LoopAsync
        // catches non-cancellation exceptions and forwards them to
        // BackgroundExceptionOccurred so applications observe the failure.
        await peer.ClaimAddressAsync(contendedSa).WithTimeout(ShortTimeout);
        var lossDeadline = DateTime.UtcNow + ShortTimeout;
        while (owner.ClaimState == J1939ClaimState.Claimed && DateTime.UtcNow < lossDeadline)
            await Task.Delay(10);
        owner.ClaimState.Should().NotBe(J1939ClaimState.Claimed);

        // Give the schedule a few periods to attempt emissions under the lost claim.
        var seenDeadline = DateTime.UtcNow + ShortTimeout;
        while (true)
        {
            bool seen;
            lock (exLock) seen = backgroundExceptions.Exists(e => e is J1939NoAddressException);
            if (seen) break;
            if (DateTime.UtcNow >= seenDeadline)
                throw new TimeoutException(
                    "Expected the schedule to surface J1939NoAddressException via " +
                    "BackgroundExceptionOccurred after address loss — periodic send " +
                    "errors must not be silently swallowed (Bugbot 3604386825).");
            await Task.Delay(10);
        }
    }

    // Optional coverage for the reclaim-with-new-SA path: after the schedule stops on
    // address loss, a subsequent successful claim (potentially on a different SA) MUST
    // re-arm the periodic emission and the wire ID MUST carry the new SA.
    [Fact]
    public async Task StartPeriodicSend_SingleFrame_ReclaimResumesUnderNewSa()
    {
        var session = NewSession();
        using var busA = Open(session, 0);
        using var busB = Open(session, 1);
        using var busC = Open(session, 2); // spectator

        var ownerOpts = new J1939NodeOptions(Name(0x000200))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        };
        var peerOpts = new J1939NodeOptions(Name(0x000010))
        {
            ClaimAnnounceTimeout = TimeSpan.FromMilliseconds(80),
        };

        using var owner = J1939Node.Open(busA, ownerOpts);
        using var peer = J1939Node.Open(busB, peerOpts);

        const byte firstSa = 0x51;
        const byte secondSa = 0x52;
        await owner.ClaimAddressAsync(firstSa).WithTimeout(ShortTimeout);

        const uint targetPgn = 0xFEE8u;
        var newSaStamps = 0;
        busC.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame) return;
            var fields = J1939Id.Decompose((uint)e.CanFrame.ID);
            if (fields.Pgn != targetPgn) return;
            if (fields.SourceAddress == secondSa) Interlocked.Increment(ref newSaStamps);
        };

        var period = TimeSpan.FromMilliseconds(40);
        var message = new J1939Message(targetPgn, new byte[] { 0xB1 }, priority: 6,
            destinationAddress: 0xFF);
        using var handle = owner.StartPeriodicSend(message, period);

        // Peer contests the first SA; owner is unseated → schedule tears down.
        await peer.ClaimAddressAsync(firstSa).WithTimeout(ShortTimeout);
        var lossDeadline = DateTime.UtcNow + ShortTimeout;
        while (owner.ClaimState == J1939ClaimState.Claimed && DateTime.UtcNow < lossDeadline)
            await Task.Delay(10);
        owner.ClaimState.Should().NotBe(J1939ClaimState.Claimed);

        // Owner reclaims on a different SA. The SendAsync path composes the 29-bit ID
        // from the currently-claimed SA on every tick, so the periodic emission naturally
        // resumes under the new SA without any explicit rebind.
        await owner.ClaimAddressAsync(secondSa).WithTimeout(ShortTimeout);
        owner.Address.Should().Be(secondSa);

        // Wait for a handful of frames under the new SA to confirm the schedule resumed.
        var readyDeadline = DateTime.UtcNow + ShortTimeout;
        while (Volatile.Read(ref newSaStamps) < 3 && DateTime.UtcNow < readyDeadline)
            await Task.Delay(10);
        Volatile.Read(ref newSaStamps).Should().BeGreaterThanOrEqualTo(3,
            "the schedule must resume under the reclaimed SA so downstream ECUs continue " +
            "to observe the PGN under the new (correct) source address");
    }
    /// <summary>
    /// A bus service that holds every application send -- anything but an Address Claim --
    /// until <see cref="Release"/>, so a send can be kept in flight across whatever the test
    /// does next. Released sends, and every send after the release, go straight through.
    /// </summary>
    private sealed class ParkingSendService : ICanBusService
    {
        private readonly ICanBusService _inner;
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _parked;

        public ParkingSendService(ICanBusService inner) => _inner = inner;

        /// <summary>How many sends have been held.</summary>
        public int Parked => Volatile.Read(ref _parked);

        public void Release() => _release.TrySetResult(true);

        public ICanBus Bus => _inner.Bus;
        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => _inner.BackgroundExceptionOccurred += value;
            remove => _inner.BackgroundExceptionOccurred -= value;
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(predicate, bufferCapacity, includeEcho);

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(filter, bufferCapacity, includeEcho);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
            => _inner.FindOverlappingFilterSubscriptions();

        public async Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (!J1939Pgn.IsAddressClaim(J1939Id.Decompose((uint)frame.ID).Pgn) && !_release.Task.IsCompleted)
            {
                Interlocked.Increment(ref _parked);
                await _release.Task.ConfigureAwait(false);
            }
            return await _inner.SendConfirmedAsync(frame, timeout, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Runs when the node disposes this service (it does when it owns it).</summary>
        public Action? Disposed { get; set; }

        public void Dispose() => Disposed?.Invoke(); // the test owns the inner service
    }

    /// <summary>
    /// Forwards to a real service and counts the Address Claim / Cannot Claim transmits handed to
    /// it. The count moves inside <see cref="SendConfirmedAsync"/>'s synchronous part, which the
    /// node runs in the actor turn that decides to send, so a handler on the actor reads it exact.
    /// </summary>
    private sealed class ClaimSendCountingService : ICanBusService
    {
        private readonly ICanBusService _inner;
        private int _claimSends;

        public ClaimSendCountingService(ICanBusService inner) => _inner = inner;

        public int ClaimSends => Volatile.Read(ref _claimSends);

        public ICanBus Bus => _inner.Bus;
        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => _inner.BackgroundExceptionOccurred += value;
            remove => _inner.BackgroundExceptionOccurred -= value;
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(predicate, bufferCapacity, includeEcho);

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(filter, bufferCapacity, includeEcho);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
            => _inner.FindOverlappingFilterSubscriptions();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (frame.IsExtendedFrame && J1939Pgn.IsAddressClaim(J1939Id.Decompose((uint)frame.ID).Pgn))
                Interlocked.Increment(ref _claimSends);
            return _inner.SendConfirmedAsync(frame, timeout, cancellationToken);
        }

        public void Dispose() { /* the test owns the inner service */ }
    }

    /// <summary>
    /// Forwards the first Address Claim and every Cannot Claim to a real service, and holds every
    /// later Address Claim -- untransmitted -- until <see cref="Settle"/> settles it as confirmed
    /// or rejected. Settling completes the send's task on the calling thread, so the node's
    /// continuation, which posts the outcome to its actor, has run when <see cref="Settle"/> returns.
    /// </summary>
    private sealed class HeldClaimSendsService : ICanBusService
    {
        private readonly ICanBusService _inner;
        private readonly List<TaskCompletionSource<TxConfirmation>> _held = new();
        private int _claims;

        public HeldClaimSendsService(ICanBusService inner) => _inner = inner;

        public async Task WaitForHeldAsync(int count, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                lock (_held) if (_held.Count >= count) return;
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"Fewer than {count} claim sends were held.");
                await Task.Delay(1);
            }
        }

        public void Settle(int index, bool confirmed)
        {
            TaskCompletionSource<TxConfirmation> held;
            lock (_held) held = _held[index];
            held.SetResult(new TxConfirmation
            {
                Confirmed = confirmed,
                IsApproximated = true,
                Timestamp = DateTime.UtcNow,
                FailureReason = confirmed ? TxConfirmFailureReason.None : TxConfirmFailureReason.Rejected,
            });
        }

        public ICanBus Bus => _inner.Bus;
        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => _inner.BackgroundExceptionOccurred += value;
            remove => _inner.BackgroundExceptionOccurred -= value;
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(predicate, bufferCapacity, includeEcho);

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => _inner.Subscribe(filter, bufferCapacity, includeEcho);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
            => _inner.FindOverlappingFilterSubscriptions();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (frame.IsExtendedFrame)
            {
                var fields = J1939Id.Decompose((uint)frame.ID);
                if (J1939Pgn.IsAddressClaim(fields.Pgn) && fields.SourceAddress != J1939Pgn.NullAddress
                    && Interlocked.Increment(ref _claims) > 1)
                {
                    // Not RunContinuationsAsynchronously: Settle runs the node's continuation.
                    var held = new TaskCompletionSource<TxConfirmation>();
                    lock (_held) _held.Add(held);
                    return held.Task;
                }
            }
            return _inner.SendConfirmedAsync(frame, timeout, cancellationToken);
        }

        public void Dispose() { /* the test owns the inner service */ }
    }

    /// <summary>
    /// A service whose subscriptions yield nothing and end by throwing what <see cref="Fault"/> is
    /// given: the frame reader of a node built on it faults when the test says so.
    /// </summary>
    private sealed class FaultingFramesService : ICanBusService
    {
        private readonly ICanBusService _inner;
        private readonly TaskCompletionSource<Exception> _fault = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FaultingFramesService(ICanBusService inner) => _inner = inner;

        public void Fault(Exception error) => _fault.TrySetResult(error);

        public ICanBus Bus => _inner.Bus;
        public int SubscriptionCount => _inner.SubscriptionCount;

        public event EventHandler<Exception>? BackgroundExceptionOccurred
        {
            add => _inner.BackgroundExceptionOccurred += value;
            remove => _inner.BackgroundExceptionOccurred -= value;
        }

        public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
            => new FaultingSubscription(_fault.Task);

        public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
            => new FaultingSubscription(_fault.Task);

        public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
            => _inner.FindOverlappingFilterSubscriptions();

        public Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => _inner.SendConfirmedAsync(frame, timeout, cancellationToken);

        public void Dispose() { /* the test owns the inner service */ }

        private sealed class FaultingSubscription : ISubscription
        {
            private readonly Task<Exception> _fault;

            public FaultingSubscription(Task<Exception> fault) => _fault = fault;

            public IAsyncEnumerable<CanFrameEvent> Frames => Stream();

            private async IAsyncEnumerable<CanFrameEvent> Stream(
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                var error = await _fault.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (error is not null) throw error;
                yield break;
            }

            public bool TryRead(out CanFrameEvent frameEvent)
            {
                frameEvent = default;
                return false;
            }

            public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Reconfigure(CanIdFilter filter) { }

            public void Reconfigure(Func<CanFrameEvent, bool>? predicate) { }

            public void Dispose() { }
        }
    }

    /// <summary>
    /// A TP channel the test feeds by hand (#195): what <see cref="ReceiveAllAsync"/> yields,
    /// and when, is the test's to decide. It can be held after an item has arrived and before it
    /// is read -- a datagram queued on a channel -- and it reports each time its reader comes
    /// back for more, and when that reader has let go.
    /// </summary>
    private sealed class ScriptedTpChannel : IJ1939TpChannel
    {
        private readonly Channel<object> _items = Channel.CreateUnbounded<object>();
        private TaskCompletionSource<bool>? _paused;
        private int _requests;

        public ScriptedTpChannel(byte sourceAddress) => SourceAddress = sourceAddress;

        public byte SourceAddress { get; }
        public J1939TpOptions Options { get; } = new();

        /// <summary>Completes when the reader stops enumerating this channel.</summary>
        public TaskCompletionSource<bool> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>How often the reader has asked for an item.</summary>
        public int Requests => Volatile.Read(ref _requests);

        public void Deliver(uint pgn)
            => _items.Writer.TryWrite(new J1939TpDatagram(pgn, 0x77, J1939Pgn.GlobalAddress, J1939TpKind.Bam, new byte[9]));

        public void Fail(Exception error) => _items.Writer.TryWrite(error);

        public void Pause() => Volatile.Write(ref _paused, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Resume() => Volatile.Read(ref _paused)?.TrySetResult(true);

        /// <summary>Waits until the reader has asked for an item <paramref name="count"/> times.</summary>
        public async Task WaitForRequestAsync(int count, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref _requests) < count)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"The reader asked {Volatile.Read(ref _requests)} times, not {count}.");
                await Task.Delay(1);
            }
        }

        public async IAsyncEnumerable<J1939TpDatagram> ReceiveAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                while (true)
                {
                    Interlocked.Increment(ref _requests);
                    if (!await _items.Reader.WaitToReadAsync(cancellationToken)) yield break;
                    // Held here: the item has arrived, and is not read until the test says so.
                    var paused = Volatile.Read(ref _paused);
                    if (paused is not null) await paused.Task.WaitAsync(cancellationToken);
                    if (!_items.Reader.TryRead(out var item)) continue;
                    if (item is Exception error) throw error;
                    yield return (J1939TpDatagram)item;
                }
            }
            finally
            {
                Ended.TrySetResult(true);
            }
        }

        public Task<J1939TpDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SendBamAsync(uint pgn, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SendCmAsync(uint pgn, byte destinationAddress, ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public event EventHandler<J1939TpDatagram>? DatagramReceived { add { } remove { } }
        public event EventHandler<Exception>? BackgroundExceptionOccurred { add { } remove { } }

        /// <summary>Whether <see cref="Dispose"/> has been called.</summary>
        public bool Disposed => Volatile.Read(ref _disposed) != 0;

        private int _disposed;

        /// <summary>When set, what <see cref="Dispose"/> throws once it has completed the inbox.</summary>
        public Exception? DisposeFailure { get; set; }

        // As the real channel: the inbox is completed, what is queued in it can still be read.
        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            _items.Writer.TryComplete();
            if (DisposeFailure is { } failure) throw failure;
        }
    }
}

/// <summary>
/// Test double over a real <see cref="CanBusService"/>: address-claim transmits can be rejected,
/// thrown, or parked until the test releases them. Everything else is forwarded.
/// </summary>
public sealed class ScriptedClaimBus : ICanBusService
{
    public enum Script
    {
        HoldFirstClaim,
        HoldCannotClaim,
        RejectClaims,
        ThrowOnClaims,
        RejectCannotClaim,
        ThrowOnCannotClaim,
        // The first Address Claim is forwarded. Every later one returns Timeout without
        // being transmitted, so a test can deliver that echo itself.
        TimeoutAfterFirstClaim,
        // The first Address Claim is forwarded. The next one is parked until Release.
        HoldAfterFirstClaim,
        // The first two Address Claims return Timeout without being transmitted.
        TimeoutFirstTwoClaims,
        // The first Address Claim is confirmed without being transmitted: the service saw its
        // echo, the node's subscription never does (#355, J-4). Later ones are forwarded.
        ConfirmFirstClaimWithoutTransmit,
        // The first Address Claim returns Timeout, every later one is confirmed without being
        // transmitted. Neither reaches the bus.
        TimeoutFirstClaimThenConfirmWithoutTransmit,
    }

    public enum ReleaseKind
    {
        Confirmed,
        Rejected,
        Throw,
        Timeout,
    }

    private readonly ICanBusService _inner;
    private readonly Script _script;
    private readonly TaskCompletionSource<bool> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<ReleaseKind> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _cannotHoldGate = new();
    private readonly List<TaskCompletionSource<bool>> _cannotHolds = new();
    private int _cannotHoldsEntered;
    private int _cannotHoldsReleased;
    private int _heldOnce;

    /// <summary>How many Cannot Claim sends are parked in <see cref="Script.HoldCannotClaim"/>.</summary>
    public int CannotClaimsWaiting => Volatile.Read(ref _cannotHoldsEntered);

    public ScriptedClaimBus(ICanBusService inner, Script script)
    {
        _inner = inner;
        _script = script;
    }

    public Task<bool> Held => _held.Task;

    public void Release(ReleaseKind how)
    {
        // Each parked Cannot Claim has its own gate. One release used to complete every
        // waiter, so the first handoff also finished a second loss's send.
        if (_script == Script.HoldCannotClaim)
        {
            ReleaseNextCannotHold();
            return;
        }
        _release.TrySetResult(how);
    }

    public void ReleaseConfirmed() => Release(ReleaseKind.Confirmed);

    /// <summary>Waits until <paramref name="count"/> Cannot Claim sends are parked.</summary>
    public async Task WaitForCannotClaimsAsync(int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (CannotClaimsWaiting < count)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(
                    $"Expected {count} Cannot Claim sends to be waiting; saw {CannotClaimsWaiting}.");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private Task WaitForCannotHoldAsync()
    {
        lock (_cannotHoldGate)
        {
            int index = _cannotHoldsEntered;
            while (_cannotHolds.Count <= index)
                _cannotHolds.Add(new TaskCompletionSource<bool>());
            var wait = _cannotHolds[index].Task;
            Volatile.Write(ref _cannotHoldsEntered, index + 1);
            _held.TrySetResult(true);
            return wait;
        }
    }

    private void ReleaseNextCannotHold()
    {
        lock (_cannotHoldGate)
        {
            int index = _cannotHoldsReleased++;
            while (_cannotHolds.Count <= index)
                _cannotHolds.Add(new TaskCompletionSource<bool>());
            _cannotHolds[index].TrySetResult(true);
        }
    }

    public ICanBus Bus => _inner.Bus;
    public int SubscriptionCount => _inner.SubscriptionCount;

    public event EventHandler<Exception>? BackgroundExceptionOccurred
    {
        add => _inner.BackgroundExceptionOccurred += value;
        remove => _inner.BackgroundExceptionOccurred -= value;
    }

    public ISubscription Subscribe(Func<CanFrameEvent, bool>? predicate = null, int? bufferCapacity = null, bool includeEcho = false)
        => _inner.Subscribe(predicate, bufferCapacity, includeEcho);

    public ISubscription Subscribe(CanIdFilter filter, int? bufferCapacity = null, bool includeEcho = false)
        => _inner.Subscribe(filter, bufferCapacity, includeEcho);

    public IReadOnlyList<FilterOverlap> FindOverlappingFilterSubscriptions()
        => _inner.FindOverlappingFilterSubscriptions();

    public async Task<TxConfirmation> SendConfirmedAsync(CanFrame frame, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (frame.IsExtendedFrame)
        {
            var fields = J1939Id.Decompose((uint)frame.ID);
            if (J1939Pgn.IsAddressClaim(fields.Pgn))
            {
                var outcome = Outcome(fields.SourceAddress);
                if (outcome == ClaimOutcome.Hold)
                {
                    _held.TrySetResult(true);
                    switch (await _release.Task.ConfigureAwait(false))
                    {
                        case ReleaseKind.Confirmed:
                            return Accepted();
                        case ReleaseKind.Rejected:
                            return Rejected();
                        case ReleaseKind.Timeout:
                            return TimedOut();
                        default:
                            throw new InvalidOperationException("address claim transmit failed");
                    }
                }
                if (outcome == ClaimOutcome.HoldThenForward)
                    await WaitForCannotHoldAsync().ConfigureAwait(false);
                if (outcome == ClaimOutcome.Reject) return Rejected();
                if (outcome == ClaimOutcome.ConfirmUnsent) return Accepted();
                if (outcome == ClaimOutcome.Timeout) return TimedOut();
                if (outcome == ClaimOutcome.Throw) throw new InvalidOperationException("address claim transmit failed");
            }
        }

        return await _inner.SendConfirmedAsync(frame, timeout, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() { /* the test owns the inner service */ }

    private ClaimOutcome Outcome(byte sourceAddress)
    {
        switch (_script)
        {
            case Script.HoldFirstClaim:
                return Interlocked.Exchange(ref _heldOnce, 1) == 0 ? ClaimOutcome.Hold : ClaimOutcome.Forward;
            case Script.HoldCannotClaim:
                return sourceAddress == J1939Pgn.NullAddress ? ClaimOutcome.HoldThenForward : ClaimOutcome.Forward;
            case Script.RejectClaims:
                return ClaimOutcome.Reject;
            case Script.ThrowOnClaims:
                return ClaimOutcome.Throw;
            case Script.RejectCannotClaim:
                return sourceAddress == J1939Pgn.NullAddress ? ClaimOutcome.Reject : ClaimOutcome.Forward;
            case Script.ThrowOnCannotClaim:
                return sourceAddress == J1939Pgn.NullAddress ? ClaimOutcome.Throw : ClaimOutcome.Forward;
            case Script.TimeoutAfterFirstClaim:
                if (sourceAddress == J1939Pgn.NullAddress) return ClaimOutcome.Forward;
                return Interlocked.Increment(ref _claimSends) == 1 ? ClaimOutcome.Forward : ClaimOutcome.Timeout;
            case Script.HoldAfterFirstClaim:
                if (sourceAddress == J1939Pgn.NullAddress) return ClaimOutcome.Forward;
                return Interlocked.Increment(ref _claimSends) == 1 ? ClaimOutcome.Forward : ClaimOutcome.Hold;
            case Script.TimeoutFirstTwoClaims:
                if (sourceAddress == J1939Pgn.NullAddress) return ClaimOutcome.Forward;
                return Interlocked.Increment(ref _claimSends) <= 2 ? ClaimOutcome.Timeout : ClaimOutcome.Forward;
            case Script.ConfirmFirstClaimWithoutTransmit:
                if (sourceAddress == J1939Pgn.NullAddress) return ClaimOutcome.Forward;
                return Interlocked.Increment(ref _claimSends) == 1 ? ClaimOutcome.ConfirmUnsent : ClaimOutcome.Forward;
            case Script.TimeoutFirstClaimThenConfirmWithoutTransmit:
                if (sourceAddress == J1939Pgn.NullAddress) return ClaimOutcome.Forward;
                return Interlocked.Increment(ref _claimSends) == 1 ? ClaimOutcome.Timeout : ClaimOutcome.ConfirmUnsent;
            default:
                return ClaimOutcome.Forward;
        }
    }

    private int _claimSends;

    private enum ClaimOutcome { Forward, Hold, HoldThenForward, Reject, Throw, Timeout, ConfirmUnsent }

    private static TxConfirmation Accepted() => new TxConfirmation
    {
        Confirmed = true,
        IsApproximated = true,
        Timestamp = DateTime.UtcNow,
        FailureReason = TxConfirmFailureReason.None,
    };

    private static TxConfirmation Rejected() => new TxConfirmation
    {
        Confirmed = false,
        IsApproximated = false,
        Timestamp = DateTime.UtcNow,
        FailureReason = TxConfirmFailureReason.Rejected,
    };

    private static TxConfirmation TimedOut() => new TxConfirmation
    {
        Confirmed = false,
        IsApproximated = false,
        Timestamp = DateTime.UtcNow,
        FailureReason = TxConfirmFailureReason.Timeout,
    };
}

internal static class J1939NodeTestExtensions
{
    public static async Task<T> AsTaskWithTimeout<T>(this Task<T> task, TimeSpan timeout)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        if (completed != task) throw new TimeoutException($"Operation timed out after {timeout}.");
        return await task;
    }

    public static async Task WithTimeout(this Task task, TimeSpan timeout)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        if (completed != task) throw new TimeoutException($"Operation timed out after {timeout}.");
        await task;
    }
}
