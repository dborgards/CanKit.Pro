using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// One real node (2Ah), raw peers and a single ordered transcript across both SDO roles.
// Literal frames in the tests are independent of the production codecs.
internal sealed class SdoReplay : IDisposable
{
    internal static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    internal const int Client = 0x611;
    internal const int Server = 0x5AA;
    private readonly ManualTimeSource _clock = new();
    private readonly ControllableBus _bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("cia301-sdo"));
    private readonly Channel<string> _wire = Channel.CreateUnbounded<string>();
    private readonly SemaphoreSlim _sync = new(0);
    private int _step;

    internal CanOpenNode Node { get; }

    internal SdoReplay(byte blockSize = 3, bool crc = true)
    {
        _bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID != 0x72A) // boot-up
                _wire.Writer.TryWrite($"{frame.ID:X3} {Hex(frame.Data.ToArray())}");
        };
        Node = new CanOpenNode(new CanBusService(_bus), 0x2A, new CanOpenNodeOptions
        {
            SdoBlockSize = blockSize,
            SdoBlockCrcSupported = crc,
            SdoServerTimeout = TimeSpan.FromMilliseconds(100),
            SdoTimeout = TimeSpan.FromMilliseconds(100)
        }, ownsService: true, timeSource: _clock);
        PeerSdoLaboratory.Bind(Node, 0x11);
        Node.SyncReceived += (_, _) => _sync.Release();
    }

    internal static string Hex(byte[] data) => BitConverter.ToString(data).Replace("-", "");

    internal static byte[] Bytes(string hex) => Enumerable.Range(0, hex.Length / 2)
        .Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();

    internal Task FromClientAsync(string request, params string[] replies) =>
        ReceiveAsync(0x62A, request, Server, replies);

    internal Task FromServerAsync(string response, params string[] requests) =>
        ReceiveAsync(0x591, response, Client, requests);

    private async Task ReceiveAsync(int id, string input, int outputId, string[] outputs)
    {
        input.Length.Should().Be(16);
        using var frame = CanFrame.Classic(id, Bytes(input));
        _bus.RaiseObserved(frame, isEcho: false);
        if (outputs.Length == 0)
        {
            // The asynchronous reader may not yet have posted the SDO to the actor.
            // A following SYNC fences that reader before we assert silence.
            using var witness = CanFrame.Classic(0x80, Array.Empty<byte>());
            _bus.RaiseObserved(witness, isEcho: false);
            await _sync.WaitAsync().WithTimeoutAsync(Guard);
        }
        await ExpectAsync($"{id:X3} {input}", outputId, outputs);
    }

    internal Task AdvanceAsync(int ms, int id = 0, params string[] outputs)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(ms));
        return ExpectAsync($"+{ms} ms", id, outputs);
    }

    internal async Task ExpectAsync(string action, int id, params string[] outputs)
    {
        string where = $"step {++_step} after {action}";
        foreach (var output in outputs)
        {
            string expected = $"{id:X3} {output}";
            using var guard = new CancellationTokenSource(Guard);
            try
            {
                var actual = await _wire.Reader.ReadAsync(guard.Token);
                actual.Should().Be(expected, "wire at {0}", where);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"{where}: missing {expected}");
            }
        }
        await CanOpenTransmitBarrier.DrainAsync(Node);
        if (_wire.Reader.TryRead(out var extra))
            Assert.Fail($"{where}: unexpected {extra}");
    }

    internal static async Task AbortedAsync(Task transfer, uint code, SdoAbortOrigin origin = SdoAbortOrigin.Local)
    {
        var error = await Assert.ThrowsAsync<SdoAbortException>(() => transfer.WithTimeoutAsync(Guard));
        error.Index.Should().Be(0x2001);
        error.Subindex.Should().Be(2);
        error.AbortCode.Should().Be(code);
        error.Origin.Should().Be(origin);
    }

    public void Dispose()
    {
        Node.Dispose();
        _bus.Dispose();
        _sync.Dispose();
    }
}
