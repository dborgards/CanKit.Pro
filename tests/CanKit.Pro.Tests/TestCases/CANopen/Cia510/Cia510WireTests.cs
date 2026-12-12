using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Addressing;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510WireTests
{
    [Fact]
    public async Task CamAndCemCrossRealJ1939NodesOnTheVirtualCanBus()
    {
        var session = VirtualAdapterFixture.NewSession("cia510-wire");
        using var toolBus = VirtualAdapterFixture.Open(session, 0);
        using var deviceBus = VirtualAdapterFixture.Open(session, 1);
        using var tool = J1939Node.Open(toolBus, new J1939NodeOptions(new J1939Name(1, 0x100, 0, 0, 0x81, false, 0, 0, 0, false)));
        using var device = J1939Node.Open(deviceBus, new J1939NodeOptions(new J1939Name(2, 0x100, 0, 0, 0x81, false, 0, 0, 0, false)));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await tool.ClaimAddressAsync(200, guard.Token);
        await device.ClaimAddressAsync(42, guard.Token);
        var od = new ObjectDictionary(); od.AddU16(0x2000, 0, 0x1234);
        using var server = new Cia510Server(device, od);
        using var client = new Cia510Client(tool, TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 0x34, 0x12 }, await client.UploadAsync(42, 0x2000, cancellationToken: guard.Token));
        await client.DownloadAsync(42, 0x2000, 0, new byte[] { 0x78, 0x56 }, guard.Token);
        Assert.Equal(0x5678u, od.ReadUnsigned(0x2000, 0));
        od.AddRaw(0x2001, 0, OdDataType.Domain, Array.Empty<byte>());
        foreach (var mode in new[] { SdoTransferMode.Auto, SdoTransferMode.Block })
        {
            var value = Enumerable.Range(0, mode == SdoTransferMode.Auto ? 19 : 900).Select(i => (byte)i).ToArray();
            await client.DownloadAsync(42, 0x2001, 0, value, mode, guard.Token);
            Assert.Equal(value, od.ReadRaw(0x2001, 0));
            Assert.Equal(value, await client.UploadAsync(42, 0x2001, 0, mode, guard.Token));
        }
        var emergency = new TaskCompletionSource<EmcyMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.EmergencyReceived += (_, message) => emergency.TrySetResult(message);
        using var registration = guard.Token.Register(() => emergency.TrySetCanceled());
        await server.SendEmergencyAsync(new EmcyMessage(0, 0x5010, 0x21), guard.Token);
        var received = await emergency.Task;
        Assert.Equal(42, received.ProducerNodeId);
        Assert.Equal(0x5010, received.ErrorCode);
    }
}
