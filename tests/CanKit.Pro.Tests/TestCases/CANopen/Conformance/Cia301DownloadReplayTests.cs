using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-003, #697. See cia301-download-replay.md for the rule register.
public class Cia301DownloadReplayTests
{
    private static byte[] InitialValue() => new byte[] { 0xBA, 0x5E, 0x11, 0x4E, 0x00 };

    public static TheoryData<int, int, bool> Histories
    {
        get
        {
            var cases = new TheoryData<int, int, bool>();
            for (int prefix = 1; prefix <= 2; prefix++)
                for (int tail = 1; tail <= 7; tail++)
                {
                    cases.Add(prefix, tail, false);
                    cases.Add(prefix, tail, true);
                }
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Histories))]
    public async Task Replay_Sized_Domain_Download(int prefix, int tail, bool repeat)
    {
        string id = $"DL-{prefix}-{tail}-{(repeat ? "repeat" : "valid")}";
        var oracle = new SegmentedDownloadOracle(InitialValue());
        using var bus = ControllableBus.EchoCapable(VirtualAdapterFixture.NewSession("cia301-download"));
        using var replies = new BlockingCollection<byte[]>();
        bus.OnTransmitting = frame =>
        {
            if ((uint)frame.ID == 0x5AA) replies.Add(frame.Data.ToArray());
        };
        using var server = new CanOpenNode(new CanBusService(bus), 0x2A, new CanOpenNodeOptions(),
            ownsService: true, timeSource: new ManualTimeSource());
        server.ObjectDictionary.AddDomain(0x2134, 2, InitialValue());

        int step = 0;
        async Task ReplayAsync(byte[] request)
        {
            var expected = oracle.Step(request);
            string where = $"{id} step {++step} {expected.Rule} RX={BitConverter.ToString(request)}";
            using var frame = CanFrame.Classic(0x62A, request);
            bus.RaiseObserved(frame, isEcho: false);
            // Wall time is only a deadlock guard. The protocol clock never advances.
            if (!replies.TryTake(out var actual, TimeSpan.FromSeconds(5)))
                throw new TimeoutException($"{where}: missing response on 0x5AA.");
            await CanOpenTransmitBarrier.DrainAsync(server);
            replies.Count.Should().Be(0, "exactly one response at {0}", where);
            actual.Should().Equal(expected.Response, "wire response at {0}", where);
            server.ObjectDictionary.ReadRaw(0x2134, 2).Should().Equal(expected.Value, "visible OD at {0}", where);
        }

        byte[] payload = Enumerable.Range(1, 7 * prefix + tail).Select(i => (byte)i).ToArray();
        var history = Download(payload, repeat).ToArray();
        history.Length.Should().Be(prefix + 2);
        // Verify the target precondition independently of both the model and the result.
        history[1][0].Should().Be(0);
        if (prefix == 2) history[2][0].Should().Be(0x10);
        int targetToggle = (history[prefix + 1][0] >> 4) & 1;
        targetToggle.Should().Be(repeat ? (prefix - 1) % 2 : prefix % 2);
        foreach (var request in history) await ReplayAsync(request);

        if (repeat)
        {
            server.ObjectDictionary.ReadRaw(0x2134, 2).Should().Equal(InitialValue(), "DL-IGNORE in {0}", id);
            // P-RESTART uses the same server, channel and object, with a different value.
            payload = new byte[] { 90, 91, 92, 93, 94, 95, 96, 97 };
            foreach (var request in Download(payload, false)) await ReplayAsync(request);
        }
        server.ObjectDictionary.ReadRaw(0x2134, 2).Should().Equal(payload, "complete value in {0}", id);
    }

    private static IEnumerable<byte[]> Download(byte[] data, bool repeat)
    {
        yield return new byte[] { 0x21, 0x34, 0x21, 2, checked((byte)data.Length), 0, 0, 0 };
        byte toggle = 0;
        for (int offset = 0; offset < data.Length; offset += 7)
        {
            int length = Math.Min(7, data.Length - offset);
            bool last = offset + length == data.Length;
            var frame = new byte[8];
            frame[0] = (byte)(toggle | ((7 - length) << 1) | (last ? 1 : 0));
            if (last && repeat) frame[0] ^= 0x10;
            Array.Copy(data, offset, frame, 1, length);
            yield return frame;
            toggle ^= 0x10;
        }
    }

    [Theory]
    [InlineData(0x1D, 0x30)]
    [InlineData(0x0D, 0x80)]
    public void Literal_Eight_Byte_Transfer_Pins_The_Oracle_And_Generator(int finalCommand, int answer)
    {
        byte[] value = { 1, 2, 3, 4, 5, 6, 7, 8 };
        byte[][] requests =
        {
            new byte[] { 0x21, 0x34, 0x21, 2, 8, 0, 0, 0 },
            new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 },
            new byte[] { (byte)finalCommand, 8, 0, 0, 0, 0, 0, 0 }
        };
        var generated = Download(value, answer == 0x80).ToArray();
        generated.Length.Should().Be(requests.Length);
        for (int i = 0; i < requests.Length; i++) generated[i].Should().Equal(requests[i]);

        var oracle = new SegmentedDownloadOracle(InitialValue());
        oracle.Step(requests[0]).Response.Should().Equal(0x60, 0x34, 0x21, 2, 0, 0, 0, 0);
        var prefix = oracle.Step(requests[1]);
        prefix.Response.Should().Equal(0x20, 0, 0, 0, 0, 0, 0, 0);
        prefix.Value.Should().Equal(InitialValue());
        var end = oracle.Step(requests[2]);
        if (answer == 0x80)
        {
            end.Response.Should().Equal(0x80, 0x34, 0x21, 2, 0, 0, 3, 5);
            end.Value.Should().Equal(InitialValue());
        }
        else
        {
            end.Response.Should().Equal(0x30, 0, 0, 0, 0, 0, 0, 0);
            end.Value.Should().Equal(value);
        }
    }
}
