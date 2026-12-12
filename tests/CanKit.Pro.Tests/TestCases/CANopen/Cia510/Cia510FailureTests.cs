using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510FailureTests
{
    [Fact]
    public async Task ClientMatchesBothAddressesAndMultiplexerBeforeCompleting()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var client = new Cia510Client(tool);
        tool.OnSend = request =>
        {
            var bytes = new byte[] { 0x4F, 0, 0x20, 1, 99, 0, 0, 0 };
            tool.Receive(new J1939Message(0x600, bytes, sourceAddress: 41, destinationAddress: 200));
            tool.Receive(new J1939Message(0x600, bytes, sourceAddress: 42, destinationAddress: 199));
            bytes[3] = 2;
            tool.Receive(new J1939Message(0x600, bytes, sourceAddress: 42, destinationAddress: 200));
            bytes[3] = 1; bytes[4] = 7;
            tool.Receive(new J1939Message(0x600, bytes, sourceAddress: 42, destinationAddress: 200));
            return Task.CompletedTask;
        };
        Assert.Equal(new byte[] { 7 }, await client.UploadAsync(42, 0x2000, 1));
    }

    [Fact]
    public async Task UnsupportedResponseIsLocallyAbortedAndNextRequestCanRun()
    {
        using var tool = new Cia510TestNode();
        using var client = new Cia510Client(tool);
        tool.OnSend = request =>
        {
            if (request.Payload.Span[0] != 0x80)
                tool.Receive(new J1939Message(0x600, new byte[] { 0x41, 0, 0x20, 0, 5, 0, 0, 0 }, sourceAddress: 1, destinationAddress: 42));
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(1, 0x2000));
        Assert.Equal(SdoAbortOrigin.Local, error.Origin);
        Assert.Equal((uint)SdoAbortCode.CommandSpecifierInvalid, error.AbortCode);
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
        tool.OnSend = _ => throw new InvalidOperationException("transport failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadAsync(1, 0x2000));
    }

    [Fact]
    public async Task DisposeCancelsActiveAndQueuedRequests()
    {
        using var tool = new Cia510TestNode();
        using var client = new Cia510Client(tool);
        var first = client.UploadAsync(1, 0x2000);
        var queued = client.UploadAsync(2, 0x2000);
        Assert.Single(tool.Sent);
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
    }

    [Fact]
    public void ServerUsesDeclaredWidthForSizeUnspecifiedDownloadAndRejectsBadWidths()
    {
        using var node = new Cia510TestNode();
        var od = new ObjectDictionary(); od.AddU16(0x2000, 0, 0);
        using var server = new Cia510Server(node, od);
        void Receive(byte cs) => node.Receive(new J1939Message(0x500,
            new byte[] { cs, 0, 0x20, 0, 0x34, 0x12, 0x99, 0x99 }, sourceAddress: 200, destinationAddress: 42));
        Receive(0x22);
        Assert.Equal(0x1234u, od.ReadUnsigned(0x2000, 0));
        Assert.Equal(0x60, node.Sent.Last().Payload.Span[0]);
        Receive(0x23);
        Assert.Equal((uint)SdoAbortCode.LengthTooHigh, BitConverter.ToUInt32(node.Sent.Last().Payload.ToArray(), 4));
        Receive(0x2F);
        Assert.Equal((uint)SdoAbortCode.LengthTooLow, BitConverter.ToUInt32(node.Sent.Last().Payload.ToArray(), 4));
    }

    [Fact]
    public async Task CemUsesSourceAddressAndDisposedClientDetaches()
    {
        using var ecu = new Cia510TestNode { Address = 220 };
        using var tool = new Cia510TestNode { Address = 200 }; ecu.Other = tool;
        using var server = new Cia510Server(ecu, new ObjectDictionary());
        using var client = new Cia510Client(tool);
        EmcyMessage? received = null;
        client.EmergencyReceived += (_, message) => received = message;
        await server.SendEmergencyAsync(new EmcyMessage(0, 0x5010, 0x21));
        Assert.NotNull(received); Assert.Equal(220, received.ProducerNodeId); Assert.Equal(0x5010, received.ErrorCode);
        client.Dispose(); received = null;
        await server.SendEmergencyAsync(new EmcyMessage(0, 0, 0));
        Assert.Null(received);
    }

    [Fact]
    public void UnexpectedDictionaryAndAutomaticTransportFailuresAreReported()
    {
        using var node = new Cia510TestNode();
        using var server = new Cia510Server(node, new BrokenDictionary());
        int failures = 0; server.BackgroundExceptionOccurred += (_, _) => failures++;
        node.Receive(new J1939Message(0x500, new byte[] { 0x40, 0, 0x20, 0, 0, 0, 0, 0 }, sourceAddress: 1, destinationAddress: 42));
        Assert.Equal(1, failures);
        Assert.Equal((uint)SdoAbortCode.General, BitConverter.ToUInt32(node.Sent.Last().Payload.ToArray(), 4));
        node.OnSend = _ => throw new InvalidOperationException("send failure");
        server.PublishEmergency(new EmcyMessage(0, 0x5010, 0x21));
        Assert.Equal(2, failures);
        server.Dispose();
        Assert.Throws<ObjectDisposedException>(() => server.PublishEmergency(new EmcyMessage(0, 0, 0)));
    }

    [Fact]
    public void FailingErrorSubscriberDoesNotBlockOtherSubscribers()
    {
        using var node = new Cia510TestNode();
        using var server = new Cia510Server(node, new BrokenDictionary());
        server.BackgroundExceptionOccurred += (_, _) => throw new InvalidOperationException("subscriber failure");
        Exception? observed = null;
        server.BackgroundExceptionOccurred += (_, failure) => observed = failure;
        node.Receive(new J1939Message(0x500, new byte[] { 0x40, 0, 0x20, 0, 0, 0, 0, 0 }, sourceAddress: 1, destinationAddress: 42));
        Assert.Equal("sensor access failed", observed?.Message);
        Assert.Equal((uint)SdoAbortCode.General, BitConverter.ToUInt32(node.Sent.Last().Payload.ToArray(), 4));
    }

    [Fact]
    public async Task FailedAbortSendPreservesOriginalTimeout()
    {
        using var node = new Cia510TestNode();
        node.OnSend = request => request.Payload.Span[0] == 0x80
            ? throw new InvalidOperationException("abort transport failed") : Task.CompletedTask;
        using var client = new Cia510Client(node, TimeSpan.FromMilliseconds(20));
        var failure = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(1, 0x2000));
        Assert.Equal((uint)SdoAbortCode.SdoProtocolTimedOut, failure.AbortCode);
        Assert.Equal(SdoAbortOrigin.Local, failure.Origin);
        Assert.Equal(2, node.Sent.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task InvalidExpectedWidthIsRefusedBeforeSending(int size)
    {
        using var node = new Cia510TestNode();
        using var client = new Cia510Client(node);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.UploadAsync(1, 0x2000, 0, size));
        Assert.Empty(node.Sent);
    }

    private sealed class BrokenDictionary : ICia510DataDictionary
    {
        public byte[] Upload(ushort index, byte subindex) => throw new InvalidOperationException("sensor access failed");
        public void Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated) => throw new NotSupportedException();
    }
}
