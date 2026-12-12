using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Emcy;
using CanKit.Pro.CANopen.Sdo;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510TransportLifecycleTests
{
    [Fact]
    public async Task ClientSendTimeoutAbortsEvenWhenAResponseArrived()
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[8]);
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool, TimeSpan.FromMilliseconds(20));
        tool.SendHandler = (message, token) => message.Payload.Span[0] == 0x60
            ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        var error = await Assert.ThrowsAsync<SdoAbortException>(() => client.UploadAsync(42, 0x2000));
        Assert.Equal((uint)SdoAbortCode.SdoProtocolTimedOut, error.AbortCode);
        Assert.Equal(0x80, tool.Sent.Last().Payload.Span[0]);
        tool.SendHandler = null;
        Assert.Equal(new byte[8], await client.UploadAsync(42, 0x2000));
    }

    [Fact]
    public void AutomaticSendFailureIsReportedAndClearsTheServerSession()
    {
        using var ecu = new Cia510TestNode();
        var od = Dictionary();
        using var server = new Cia510Server(ecu, od);
        Exception? observed = null;
        server.BackgroundExceptionOccurred += (_, error) => observed = error;
        ecu.SendHandler = (_, _) => Task.FromException(new InvalidOperationException("transport"));
        Receive(ecu, new byte[] { 0x21, 0, 0x20, 0, 8, 0, 0, 0 });
        Assert.Equal("transport", observed?.Message);
        ecu.SendHandler = null;
        Receive(ecu, new byte[] { 0x2F, 0, 0x20, 0, 7, 0, 0, 0 });
        Assert.Equal(new byte[] { 7 }, od.ReadRaw(0x2000, 0));
        Assert.Equal(0x60, ecu.Sent.Last().Payload.Span[0]);
    }

    [Fact]
    public async Task PeerAbortCancelsAnInFlightServerResponseAndDrainsTheNextRequest()
    {
        using var ecu = new Cia510TestNode();
        using var server = new Cia510Server(ecu, Dictionary());
        var cancelled = Signal(); var nextResponse = Signal();
        int failures = 0;
        server.BackgroundExceptionOccurred += (_, _) => Interlocked.Increment(ref failures);
        ecu.SendHandler = async (message, token) =>
        {
            if (message.Payload.Span[0] == 0xA4)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { cancelled.TrySetResult(true); }
            }
            else nextResponse.TrySetResult(true);
        };
        Receive(ecu, new byte[] { 0xC6, 0, 0x20, 0, 8, 0, 0, 0 });
        Receive(ecu, new byte[] { 0x80, 0, 0x20, 0, 0, 0, 0, 0 });
        Receive(ecu, new byte[] { 0x40, 0, 0x20, 0, 0, 0, 0, 0 });
        await nextResponse.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref failures));
        Assert.Equal(new byte[] { 0xA4, 0x4F }, ecu.Sent.Select(m => m.Payload.Span[0]));
    }

    [Fact]
    public async Task DisposingTheServerCancelsQueuedEmergencySends()
    {
        using var ecu = new Cia510TestNode();
        using var server = new Cia510Server(ecu, Dictionary());
        var cancelled = Signal();
        ecu.SendHandler = async (_, token) =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.TrySetResult(true); }
        };
        server.PublishEmergency(new EmcyMessage(0, 0x5010, 0x21));
        server.Dispose();
        Assert.True(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(ecu.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomDictionariesReceiveOneCompleteValueWithoutRequiringPreflight(bool block)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        var dictionary = new RecordingDictionary();
        using var server = new Cia510Server(ecu, dictionary);
        using var client = new Cia510Client(tool);
        var value = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
        await client.DownloadAsync(42, 0x2000, 0, value, block ? SdoTransferMode.Block : SdoTransferMode.Auto);
        Assert.Equal(1, dictionary.Writes);
        Assert.True(dictionary.SizeIndicated);
        Assert.Equal(value, dictionary.Value);
    }

    private sealed class RecordingDictionary : ICia510DataDictionary
    {
        internal int Writes;
        internal bool SizeIndicated;
        internal byte[] Value = Array.Empty<byte>();
        public byte[] Upload(ushort index, byte subindex) => Value.ToArray();
        public void Download(ushort index, byte subindex, ReadOnlyMemory<byte> value, bool sizeIndicated)
        { Writes++; SizeIndicated = sizeIndicated; Value = value.ToArray(); }
    }
    private static ObjectDictionary Dictionary()
    { var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, new byte[] { 99 }); return od; }
    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Receive(Cia510TestNode ecu, byte[] bytes) => Cia510SegmentedTests.Receive(ecu, bytes);
}
