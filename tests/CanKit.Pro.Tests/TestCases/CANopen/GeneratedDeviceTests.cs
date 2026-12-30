using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Tests.Infrastructure;
using TestDevices;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

// Compile the selected fixtures with the actual analyzer. Exercise the generated API as a consumer.
public sealed class GeneratedDeviceTests : IClassFixture<VirtualAdapterFixture>
{
    [Fact]
    public async Task VendorSdoRequiresAnExplicitMatchingBindingBeforeAnyRequest()
    {
        // FR-CO-002, FR-CO-029, FR-CO-087
        var session = VirtualAdapterFixture.NewSession("generated-peer");
        using var a = VirtualAdapterFixture.Open(session, 0);
        using var b = VirtualAdapterFixture.Open(session, 1);
        // The count is taken on the server's channel, by a handler that subscribes before the
        // server node does. The virtual adapter calls a channel's handlers in that order, on the
        // thread of the send, so a request is counted before the server has seen it, and with
        // that before any answer can complete the client's call (#756).
        int requests = 0;
        b.FrameObserved += (_, e) =>
        {
            if (!e.CanFrame.IsExtendedFrame && (uint)e.CanFrame.ID == CanOpenCobId.SdoRx(17))
                Interlocked.Increment(ref requests);
        };
        using var client = CanOpen.OpenNode(a, 1);
        using var server = CanOpen.OpenNode(b, 17, Vendor.CreateDescription());

        var peer = new Vendor.Peer(client, 17);
        var absent = await Assert.ThrowsAsync<PeerSdoAccessException>(() => peer.ReadTemperatureAsync());
        Assert.False(absent.PeerDescriptionLoaded);
        var other = PeerSdoLaboratory.Variables(0x2010);
        client.BindPeerDeviceDescription(17, other);
        var missing = await Assert.ThrowsAsync<PeerSdoAccessException>(() => new Vendor.Peer(client, 17).ReadTemperatureAsync());
        Assert.True(missing.PeerDescriptionLoaded);
        await Assert.ThrowsAsync<PeerSdoAccessException>(() => peer.WriteOffsetAsync(-2));
        Assert.Same(other, client.GetPeerDeviceDescription(17));
        // A refused call returns without waiting for a send, so a request that went out all the
        // same could still be on its way: the barrier ends once every send the client decided has
        // reached the bus, where it is counted.
        await CanOpenTransmitBarrier.DrainAsync((CanOpenNode)client);
        Assert.Equal(0, Volatile.Read(ref requests));

        var matching = CanOpenDeviceDescription.Load(CanOpenDeviceDescriptionTests.Fixture("Vendor.eds"));
        client.BindPeerDeviceDescription(17, matching);
        var timeout = TimeSpan.FromSeconds(5);
        Assert.Equal((short)-250, await peer.ReadTemperatureAsync().WithTimeoutAsync(timeout));
        Assert.Equal(1, Volatile.Read(ref requests));
        await peer.WriteOffsetAsync(-2).WithTimeoutAsync(timeout);
        Assert.Equal(new byte[] { 0xFE, 0xFF }, server.ObjectDictionary.ReadRaw(Vendor.Objects.Offset.Index, 0));
        Assert.Equal((short)-2, await peer.ReadOffsetAsync().WithTimeoutAsync(timeout));
        await peer.WriteCounterAsync(ulong.MaxValue).WithTimeoutAsync(timeout);
        Assert.Equal(ulong.MaxValue, await peer.ReadCounterAsync().WithTimeoutAsync(timeout));
        Assert.Same(matching, client.GetPeerDeviceDescription(17));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(17)]
    public void OpenedDcfMatchesTheFileAtTheEffectiveLocalNodeId(byte id)
    {
        // FR-CO-025, FR-CO-026, FR-CO-027, FR-CO-028, FR-CO-088
        var generated = Commissioned.CreateDescription();
        var loaded = CanOpenDeviceDescription.Load(CanOpenDeviceDescriptionTests.Fixture("Commissioned.dcf"));
        Assert.Equal((byte)5, generated.NodeId);
        using var a = VirtualAdapterFixture.Open(VirtualAdapterFixture.NewSession("generated-dcf"), 0);
        using var b = VirtualAdapterFixture.Open(VirtualAdapterFixture.NewSession("loaded-dcf"), 0);
        using var actual = id == 5 ? CanOpen.OpenNode(a, generated) : CanOpen.OpenNode(a, id, generated);
        using var expected = CanOpen.OpenNode(b, id, loaded);
        Assert.Equal(id, actual.NodeId);
        Assert.Equal(expected.DeviceDescription!.EntriesLoaded, actual.DeviceDescription!.EntriesLoaded);
        Assert.Equal(expected.DeviceDescription.Findings.Select(f => f.ToString()), actual.DeviceDescription.Findings.Select(f => f.ToString()));
        Assert.Contains(actual.DeviceDescription.Findings, f => f.Index == 0x2004 && f.Outcome == DeviceDescriptionOutcome.Corrected);
        Assert.DoesNotContain(actual.DeviceDescription.Findings, f => f.Outcome == DeviceDescriptionOutcome.PdoDisabled);
        var od = actual.ObjectDictionary;
        Assert.Equal(expected.ObjectDictionary.GetAddresses(), od.GetAddresses());
        foreach (var address in od.GetAddresses())
        {
            Assert.True(expected.ObjectDictionary.TryGet(address.Index, address.Subindex, out var before));
            Assert.True(od.TryGet(address.Index, address.Subindex, out var after));
            Assert.Equal((before.DataType, before.Access, before.PdoMappable, before.SrdoMappable),
                (after.DataType, after.Access, after.PdoMappable, after.SrdoMappable));
            Assert.Equal(before.GetRawValue(), after.GetRawValue());
        }
        Assert.Equal(new byte[] { 0, 0 }, od.ReadRaw(0x2000, 0));
        Assert.Equal(0xA5u, od.ReadUnsigned(0x2002, 1));
        Assert.Equal(0x100u + id, od.ReadUnsigned(0x2003, 0));
        Assert.Equal(0u, od.ReadUnsigned(0x2004, 0));
        Assert.True(od.TryGet(0x2000, 0, out var omitted) && omitted.SrdoMappable);
        Assert.True(od.TryGet(0x2001, 0, out var denied) && !denied.SrdoMappable);
        Assert.True(od.TryGet(0x2002, 1, out var sub) && !sub.SrdoMappable);
        Assert.Equal(0x180u + id, od.ReadUnsigned(0x1800, 1));
        Assert.Equal(0x20000010u, od.ReadUnsigned(0x1A00, 2));
        Assert.Equal(0x20000010u, od.ReadUnsigned(0x1600, 1));
        Assert.Throws<ArgumentException>(() => actual.BindPeerDeviceDescription(9, generated));
        Assert.Null(actual.GetPeerDeviceDescription(9));
    }

    [Fact]
    public void OpenedSafetyDcfRetainsTheCommunicationAndMappingRecords()
    {
        // FR-CO-043, FR-CO-088
        using var a = VirtualAdapterFixture.Open(VirtualAdapterFixture.NewSession("generated-safety"), 0);
        using var b = VirtualAdapterFixture.Open(VirtualAdapterFixture.NewSession("loaded-safety"), 0);
        using var actual = CanOpen.OpenNode(a, SafetyDevice.CreateDescription());
        using var expected = CanOpen.OpenNode(b, CanOpenDeviceDescription.Load(CanOpenDeviceDescriptionTests.Fixture("safety.dcf")));
        Assert.Equal(4u, actual.ObjectDictionary.ReadUnsigned(0x1381, 0));
        Assert.Equal(0x20010008u, actual.ObjectDictionary.ReadUnsigned(0x1381, 3));
        foreach (var address in expected.ObjectDictionary.GetAddresses().Where(a => a.Index is >= 0x1300 and <= 0x13FF))
            Assert.Equal(expected.ObjectDictionary.ReadRaw(address.Index, address.Subindex),
                actual.ObjectDictionary.ReadRaw(address.Index, address.Subindex));
        Assert.Equal(expected.DeviceDescription!.Findings.Select(f => f.ToString()), actual.DeviceDescription!.Findings.Select(f => f.ToString()));
    }

    [Fact]
    public void PayloadUsesMappingOrderAndLittleEndianSignedBitsAtOffsetOne()
    {
        // FR-CO-005, FR-CO-006, FR-CO-089. Ready at bit zero, then 0xFFFE, then 0xA5 at bit 17.
        var tpdo = new Commissioned.Tpdo1 { Ready = true, Offset = -2, Flags = 0xA5 };
        Assert.Equal(new byte[] { 0xFD, 0xFF, 0x4B, 0x01 }, tpdo.Encode());
        var decoded = Commissioned.Tpdo1.Decode(new byte[] { 0x00, 0x00, 0x55, 0x01 });
        Assert.False(decoded.Ready);
        Assert.Equal(short.MinValue, decoded.Offset);
        Assert.Equal(0xAA, decoded.Flags);
        Assert.Equal(0x191u, Commissioned.Tpdo1.DefaultCobId(17));
        Assert.Equal(0x205u, Commissioned.Rpdo1.DefaultCobId(5));
        Assert.Equal(new byte[] { 0x34, 0xF2 }, new Commissioned.Rpdo1 { Offset = unchecked((short)0xF234) }.Encode());
        Assert.Equal((short)-1, Commissioned.Rpdo1.Decode(new byte[] { 0xFF, 0xFF }).Offset);
        Assert.Equal(new ushort[] { 0x2001, 0x2000, 0x2002 }, Commissioned.Tpdo1.CreateMapping().Entries.Select(e => e.Index));
        var shortBuffer = new byte[] { 1, 2, 3 };
        Assert.Throws<ArgumentException>(() => Commissioned.Tpdo1.Decode(shortBuffer));
        Assert.Throws<ArgumentException>(() => tpdo.Encode(shortBuffer));
        Assert.Equal(new byte[] { 1, 2, 3 }, shortBuffer);
    }
}
