using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Pro.Actor;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.CANopenFd;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using CanKit.Pro.Tests.TestCases.CANopen.Lss;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopenFd;

// FR-COFD-005, FR-COFD-006. What the USDO registers of the replay contract do not reach: what the
// calls hand to the application, what becomes of a transfer when the bus fails, and what is left
// of server and client when the device is disposed. No test here waits for time: the device runs
// on a clock the test moves, or the test waits for a signal under a hang guard.
public class CanOpenFdUsdoTests
{
    private const byte Id = 0x0A, Server = 0x05;
    private const uint Requests = 0x600u + Id, Responses = 0x580u + Id;

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TxConfirmation Confirmed = new() { Confirmed = true, IsApproximated = true };

    private static byte[] Bytes(string hex) => [.. Enumerable.Range(0, hex.Length / 2).Select(at => Convert.ToByte(hex.Substring(at * 2, 2), 16))];

    private static string Hex(byte[] data) => BitConverter.ToString(data).Replace("-", "");

    // A frame the bus took at an instant of the device's clock; 1 is long before any deadline.
    private static CanFrameEvent Frame(uint canId, string data, long arrival = 1) =>
        new(new CanFrameView(CanFrameType.CanFd, (int)canId, Bytes(data), FrameFlags.None), false, TimeSpan.Zero, arrival);

    private static async Task SettleAsync(CanOpenFdNode node, int held = 0)
    {
        using var guard = new CancellationTokenSource(Guard);
        await node.SettleForTestsAsync(() => held, guard.Token);
    }

    // A device on a clock the test moves, and what it hands to a bus that confirms everything
    // unless the test has it answer otherwise.
    private sealed class Rig : IDisposable
    {
        internal readonly VirtualClock Clock = new();
        internal readonly LssTestService Service = new();
        internal readonly ProtocolActor Actor;
        internal readonly CanOpenFdNode Node;
        internal readonly List<(uint Id, string Data)> Sent = new();
        internal readonly List<Exception> Reported = new();
        private readonly List<ManualResetEventSlim> _gates = new();

        // What the bus answers a USDO frame of the device with. The boot-up message is confirmed.
        internal Func<Task<TxConfirmation>>? Answer;

        // parkReader: the device's reader never gets to run, so what the bus takes for the
        // device stays in the subscription until the device fetches it itself.
        internal Rig(CanOpenFdNodeOptions? options = null, bool parkReader = false)
        {
            Service.Subscription.ParkReader = parkReader;
            // Zero is how a transport says it has no time stamp.
            Clock.Advance(TimeSpan.FromSeconds(1));
            Service.Send = frame =>
            {
                uint id = (uint)frame.ID;
                lock (Sent) Sent.Add((id, Hex(frame.Data.ToArray())));
                return id > 0x700 ? Task.FromResult(Confirmed) : Answer?.Invoke() ?? Task.FromResult(Confirmed);
            };
            Actor = Clock.NewActor();
            Node = new CanOpenFdNode(Service, Id, options ?? new CanOpenFdNodeOptions(), ownsService: false, Actor);
            Node.ObjectDictionary.AddU32(0x2000, 0x01, 0x12345678);
            Node.BackgroundExceptionOccurred += (_, error) => { lock (Reported) Reported.Add(error); };
        }

        // The USDO frames the device handed to the bus.
        internal (uint Id, string Data)[] Usdo()
        {
            lock (Sent) return [.. Sent.Where(static frame => frame.Id < 0x700)];
        }

        internal async Task UpAsync()
        {
            _ = Node.StartAsync();
            await SettleAsync(Node);
            Node.State.Should().Be(NmtState.PreOperational);
        }

        internal async Task ReceiveAsync(uint canId, string data, int held = 0, long arrival = 1)
        {
            await Service.Subscription.Enqueue(Frame(canId, data, arrival)).WaitAsync(Guard);
            await SettleAsync(Node, held);
        }

        // Holds the actor up until the returned gate is set: what arrives meanwhile queues there.
        // The gate is the rig's to dispose: the actor is still in its wait when the test sets it.
        internal ManualResetEventSlim HoldActor()
        {
            var gate = new ManualResetEventSlim();
            _gates.Add(gate);
            using var blocked = new ManualResetEventSlim();
            Actor.Post(() =>
            {
                blocked.Set();
                gate.Wait(Guard).Should().BeTrue("the test lets the actor go on");
            });
            blocked.Wait(Guard).Should().BeTrue("the actor has taken the blocking work");
            return gate;
        }

        public void Dispose()
        {
            Node.Dispose();
            Service.Dispose();
            Clock.Dispose();
            foreach (var gate in _gates) gate.Dispose();
        }
    }

    // A call that is expected to fail, under the hang guard: one that does not fail waits for a
    // response nobody sends.
    private static Func<Task> Guarded(Func<Task> call) => () => call().WaitAsync(Guard);

    // ---- The options and the types ----

    [Fact]
    public void By_Default_A_Client_Waits_One_Second_For_A_Response()
    {
        new CanOpenFdNodeOptions().UsdoResponseTimeout.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2147483648.0)]
    public void A_Response_Time_Out_Outside_Its_Range_Is_Refused_When_The_Device_Is_Opened(double milliseconds)
    {
        using var service = new LssTestService();
        var options = new CanOpenFdNodeOptions { UsdoResponseTimeout = TimeSpan.FromMilliseconds(milliseconds) };

        var open = () => CanOpenFd.OpenNode(service, Id, options);

        open.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be(nameof(CanOpenFdNodeOptions.UsdoResponseTimeout));
    }

    [Fact]
    public async Task The_Longest_Response_Time_Out_Is_Taken_And_A_Longer_One_Of_The_Call_Refused()
    {
        using var rig = new Rig(new CanOpenFdNodeOptions { UsdoResponseTimeout = TimeSpan.FromMilliseconds(int.MaxValue) });
        await rig.UpAsync();

        var refused = Guarded(() => rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(2147483648.0)));

        (await refused.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("timeout");
        rig.Usdo().Should().BeEmpty();
        // And the longest one is a time-out like any other: the request leaves, and waits.
        var longest = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(int.MaxValue));
        await SettleAsync(rig.Node);
        rig.Usdo().Should().Equal((Requests, "051101010020"));
        (await rig.Actor.NextTimerDelayAsync()).Should().Be(TimeSpan.FromMilliseconds(int.MaxValue));
        await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "78563412");
        (await longest.WaitAsync(Guard)).RawDataType.Should().Be(0x07);
    }

    [Fact]
    public void An_Abort_Says_Who_Aborted_What_And_Why()
    {
        var byServer = new UsdoAbortException(Server, 0x1018, 0x04, UsdoAbortCode.SubIndexDoesNotExist, byServer: true);
        var byClient = new UsdoAbortException(Server, 0x1018, 0x04, UsdoAbortCode.UnexpectedMultiplexer, byServer: false);

        byServer.ServerNodeId.Should().Be(Server);
        byServer.Index.Should().Be(0x1018);
        byServer.SubIndex.Should().Be(0x04);
        byServer.Code.Should().Be(UsdoAbortCode.SubIndexDoesNotExist);
        byServer.ByServer.Should().BeTrue();
        byServer.Message.Should().Contain("1018h").And.Contain("sub-index 04h").And.Contain("node 05h").And.Contain("by the server").And.Contain("34h");
        byClient.ByServer.Should().BeFalse();
        byClient.Message.Should().Contain("by the client").And.Contain("1Fh");
    }

    [Theory]
    [InlineData(0x34, UsdoAbortCode.SubIndexDoesNotExist)]
    [InlineData(0x10, UsdoAbortCode.Unknown)]
    [InlineData(0x1E, UsdoAbortCode.UnexpectedLength)]
    [InlineData(0x70, UsdoAbortCode.ServerBusy)]
    public void An_Abort_Code_Has_The_Value_Of_Table_31(byte onTheBus, UsdoAbortCode code)
    {
        ((byte)code).Should().Be(onTheBus);
    }

    // ---- What the calls hand to the application ----

    [Fact]
    public async Task An_Upload_Hands_Over_The_Data_And_The_Data_Type_The_Server_Indicated()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var typed = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node);
        await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "78563412");
        var untyped = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x02);
        await SettleAsync(rig.Node);
        await rig.ReceiveAsync(0x580u + Server, "0A3102020020" + "0002" + "AABB" + "0000");

        var first = await typed.WaitAsync(Guard);
        first.DataType.Should().Be(OdDataType.Unsigned32);
        first.RawDataType.Should().Be(0x07);
        first.Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
        var second = await untyped.WaitAsync(Guard);
        second.DataType.Should().BeNull();
        second.RawDataType.Should().Be(0x00);
        second.Data.ToArray().Should().Equal(0xAA, 0xBB);
    }

    [Fact]
    public async Task An_Abort_Reaches_The_Application_With_Server_Multiplexer_And_Code()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var upload = rig.Node.UsdoUploadAsync(Server, 0x1018, 0x04);
        await SettleAsync(rig.Node);
        await rig.ReceiveAsync(0x580u + Server, "0A7F01041810" + "34");

        var aborted = (await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<UsdoAbortException>()).Which;
        aborted.ServerNodeId.Should().Be(Server);
        aborted.Index.Should().Be(0x1018);
        aborted.SubIndex.Should().Be(0x04);
        aborted.Code.Should().Be(UsdoAbortCode.SubIndexDoesNotExist);
        aborted.ByServer.Should().BeTrue();
    }

    // The data of a segmented download is the device's own from the call on: what the caller
    // does with its buffer while the transfer runs does not reach the bus.
    [Fact]
    public async Task A_Segmented_Download_Sends_The_Data_As_It_Was_When_It_Was_Requested()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var data = new byte[70];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i + 1);
        string first = string.Concat(data.Take(60).Select(static value => $"{value:X2}"));

        var download = rig.Node.UsdoDownloadAsync(Server, 0x2000, 0x01, data, OdDataType.OctetString);
        await SettleAsync(rig.Node);
        Array.Clear(data, 0, data.Length);
        await rig.ReceiveAsync(0x580u + Server, "0A2201010020");
        await rig.ReceiveAsync(0x580u + Server, "0A230100");
        await rig.ReceiveAsync(0x580u + Server, "0A2401");

        await download.WaitAsync(Guard);
        rig.Usdo().Should().Equal(
            (Requests, "050201010020" + "0A00" + "46000000"),
            (Requests, "05030100" + first),
            (Requests, "0504010A" + "3D3E3F4041424344" + "4546" + "0000"));
    }

    [Fact]
    public async Task A_Download_Indicates_The_Data_Type_It_Is_Given()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var typed = rig.Node.UsdoDownloadAsync(Server, 0x2000, 0x01, new byte[] { 0xEF, 0xBE }, OdDataType.Unsigned16);
        await SettleAsync(rig.Node);
        var boolean = rig.Node.UsdoDownloadAsync(Server, 0x2000, 0x02, new byte[] { 0x01 }, OdDataType.Boolean);
        await SettleAsync(rig.Node);
        await rig.ReceiveAsync(0x580u + Server, "0A2101010020");
        await rig.ReceiveAsync(0x580u + Server, "0A2102020020");

        await typed.WaitAsync(Guard);
        await boolean.WaitAsync(Guard);
        // 0001h is reserved in CiA 1301: a BOOLEAN of this library is indicated as no data type.
        rig.Usdo().Should().Equal(
            (Requests, "050101010020" + "0602" + "EFBE" + "0000"),
            (Requests, "050102020020" + "0001" + "01" + "000000"));
    }

    [Fact]
    public async Task A_Token_That_Is_Cancelled_Already_Sends_Nothing()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        using var given = new CancellationTokenSource();
        given.Cancel();

        var upload = Guarded(() => rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, cancellationToken: given.Token));

        await upload.Should().ThrowAsync<OperationCanceledException>();
        await SettleAsync(rig.Node);
        rig.Usdo().Should().BeEmpty();
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_Cancelled_Transfer_Names_The_Token_Of_The_Caller()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        using var given = new CancellationTokenSource();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, cancellationToken: given.Token);
        await SettleAsync(rig.Node);

        given.Cancel();

        var cancelled = (await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>()).Which;
        cancelled.CancellationToken.Should().Be(given.Token);
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull("its time-out went with it");
    }

    // A transfer can end twice, here by the NMT state and then by its caller, who gave it up
    // before the actor got to either. In between, the session-ID it had goes to another transfer,
    // 256 requests later. The second end finds the first transfer gone and leaves the session-ID
    // to the one that has it now.
    [Fact]
    public async Task A_Transfer_That_Ended_Is_Not_Ended_Again_Under_A_Session_Id_Another_Has_By_Then()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        using var given = new CancellationTokenSource();
        var first = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, cancellationToken: given.Token);
        await SettleAsync(rig.Node);
        rig.Usdo().Should().Equal((Requests, "051101010020"));

        var gate = rig.HoldActor();
        var stopped = rig.Node.ApplyNmtCommandAsync(NmtCommand.Stop);
        var started = rig.Node.ApplyNmtCommandAsync(NmtCommand.Start);
        // 02h to FFh, 00h, and then 01h again.
        var others = Enumerable.Range(0, 255).Select(_ => rig.Node.UsdoUploadAsync(Server, 0x2001, 0x00)).ToArray();
        var second = rig.Node.UsdoUploadAsync(Server, 0x2002, 0x00);
        // Behind all of them on the actor: the caller of the first gives it up.
        given.Cancel();
        await Guarded(() => first).Should().ThrowAsync<OperationCanceledException>();
        gate.Set();
        await stopped.WaitAsync(Guard);
        await started.WaitAsync(Guard);
        await SettleAsync(rig.Node);

        rig.Usdo()[^1].Should().Be((Requests, "051101000220"));
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(256);
        await rig.ReceiveAsync(0x580u + Server, "0A3101000220" + "0501" + "2A" + "000000");
        (await second.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x2A);
        others.Should().AllSatisfy(other => other.IsCompleted.Should().BeFalse());
        rig.Reported.Should().BeEmpty();

        // They end with the device, and the test hears each of them out: a failed call nobody
        // awaits would be somebody else's unobserved failure later.
        rig.Node.Dispose();
        foreach (var other in others) await Guarded(() => other).Should().ThrowAsync<ObjectDisposedException>();
    }

    // ---- With all servers ----

    [Fact]
    public async Task A_Transfer_With_All_Servers_Hands_Over_What_Each_Server_Answered()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var upload = rig.Node.UsdoUploadAllAsync(0x2000, 0x01);
        await SettleAsync(rig.Node);
        await rig.ReceiveAsync(0x585, "0A3101010020" + "0704" + "78563412", arrival: rig.Clock.Elapsed.Ticks);
        await rig.ReceiveAsync(0x586, "0A7F01010020" + "33", arrival: rig.Clock.Elapsed.Ticks);
        await rig.ReceiveAsync(0x587, "0A2101010020", arrival: rig.Clock.Elapsed.Ticks);
        upload.IsCompleted.Should().BeFalse("nobody knows how many servers there are");
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        var answers = await upload.WaitAsync(Guard);

        answers.Select(static answer => answer.NodeId).Should().Equal(0x05, 0x06, 0x07);
        answers[0].Succeeded.Should().BeTrue();
        answers[0].AbortCode.Should().BeNull();
        answers[0].Data!.DataType.Should().Be(OdDataType.Unsigned32);
        answers[0].Data!.Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
        answers[1].Succeeded.Should().BeFalse();
        answers[1].AbortCode.Should().Be(UsdoAbortCode.ObjectDoesNotExist);
        answers[1].AbortedByServer.Should().BeTrue();
        answers[1].Data.Should().BeNull();
        // What the device could not take it aborted itself.
        answers[2].Succeeded.Should().BeFalse();
        answers[2].AbortCode.Should().Be(UsdoAbortCode.UnknownCommandSpecifier);
        answers[2].AbortedByServer.Should().BeFalse();
        rig.Usdo().Should().Equal((Requests, "001101010020"), (Requests, "077F01010020" + "13"));
    }

    [Fact]
    public async Task A_Download_With_All_Servers_Hands_Over_A_Confirmation_Without_Data()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var download = rig.Node.UsdoDownloadAllAsync(0x2000, 0x01, new byte[] { 0xEF, 0xBE }, OdDataType.Unsigned16, TimeSpan.FromMilliseconds(50));
        await SettleAsync(rig.Node);
        await rig.ReceiveAsync(0x585, "0A2101010020", arrival: rig.Clock.Elapsed.Ticks);
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50));
        var answers = await download.WaitAsync(Guard);

        answers.Should().ContainSingle();
        answers[0].NodeId.Should().Be(0x05);
        answers[0].Succeeded.Should().BeTrue();
        answers[0].Data.Should().BeNull();
        rig.Usdo().Should().Equal((Requests, "000101010020" + "0602" + "EFBE" + "0000"));
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
    }

    // The broadcast has the expedited transfer only, so 57 bytes are the caller's mistake, and
    // the refusal names the argument: without it the frame would still not be built, but with a
    // message about a span the caller never saw.
    [Fact]
    public async Task A_Download_Of_57_Bytes_With_All_Servers_Is_Refused_By_Its_Argument()
    {
        using var rig = new Rig();
        await rig.UpAsync();

        var refused = await FluentActions.Awaiting(() => rig.Node.UsdoDownloadAllAsync(0x2000, 0x01, new byte[57]))
            .Should().ThrowAsync<ArgumentException>();

        refused.Which.ParamName.Should().Be("data");
        rig.Usdo().Should().BeEmpty();
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
    }

    // A transfer with all servers needs a session-ID no transfer waits under. With a transfer
    // waiting under each of the 256, there is none.
    [Fact]
    public async Task A_Transfer_With_All_Servers_Is_Refused_When_No_Session_Id_Is_Free()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var waiting = Enumerable.Range(0, 256).Select(_ => rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01)).ToArray();
        await SettleAsync(rig.Node);
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(256);

        var refused = await Guarded(() => rig.Node.UsdoUploadAllAsync(0x2000, 0x01)).Should().ThrowAsync<InvalidOperationException>();
        refused.Which.Message.Should().Contain("No session-ID is free");
        rig.Usdo().Should().HaveCount(256, "nothing was sent for it");

        // One ends, and its session-ID is the one the transfer with all servers takes.
        await rig.ReceiveAsync(0x580u + Server, "0A3105010020" + "0704" + "78563412", arrival: rig.Clock.Elapsed.Ticks);
        (await waiting[4].WaitAsync(Guard)).Data.Length.Should().Be(4);
        var all = rig.Node.UsdoUploadAllAsync(0x2000, 0x01);
        await SettleAsync(rig.Node);
        rig.Usdo()[^1].Should().Be((Requests, "001105010020"));

        // They end with the device, and the test hears each of them out.
        rig.Node.Dispose();
        await Guarded(() => all).Should().ThrowAsync<ObjectDisposedException>();
        for (int i = 0; i < waiting.Length; i++)
        {
            if (i != 4) await Guarded(() => waiting[i]).Should().ThrowAsync<ObjectDisposedException>();
        }
    }

    // ---- The time-out, by the instants the bus gives ----

    // A response can be faster than the confirmation of its request. It waits for it, and the
    // confirmation then starts no time-out for a transfer that is over.
    [Fact]
    public async Task A_Response_Faster_Than_Its_Confirmation_Waits_For_It_And_Leaves_No_Time_Out()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = () => answer.Task;
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node, held: 1);

        await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "78563412", held: 1);
        upload.IsCompleted.Should().BeFalse("when the request was on the bus is not known yet");
        answer.SetResult(Confirmed);
        await SettleAsync(rig.Node);

        (await upload.WaitAsync(Guard)).RawDataType.Should().Be(0x07);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // A transfer its caller gave up before the bus confirmed the request: the confirmation finds
    // it gone and starts no time-out for it.
    [Fact]
    public async Task A_Confirmation_For_A_Transfer_That_Is_Over_Starts_No_Time_Out()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = () => answer.Task;
        using var given = new CancellationTokenSource();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, cancellationToken: given.Token);
        await SettleAsync(rig.Node, held: 1);
        given.Cancel();
        await Guarded(() => upload).Should().ThrowAsync<OperationCanceledException>();
        await SettleAsync(rig.Node, held: 1);
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);

        answer.SetResult(Confirmed);
        await SettleAsync(rig.Node);

        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // The confirmation says the request was transmitted 200 ms ago, and the time-out is 50 ms:
    // it has passed, and the transfer ends without another 50 ms from here.
    [Fact]
    public async Task A_Confirmation_That_Gets_Here_After_The_Deadline_Ends_The_Transfer_As_Timed_Out()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = () => answer.Task;
        long transmitted = rig.Clock.Elapsed.Ticks;
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
        await SettleAsync(rig.Node, held: 1);
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(200));

        answer.SetResult(new TxConfirmation { Confirmed = true, HostHandoffTimestamp = transmitted, HostTransmitTimestamp = transmitted });
        await SettleAsync(rig.Node);
        await rig.Clock.SettleAsync();

        // The transfer's own time-out, not the guard's.
        (await Guarded(() => upload).Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("No USDO response");
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
    }

    // A response the bus took before it was handed the request is not the response to it,
    // whatever session-ID it carries: it is left over from an earlier transfer with that server.
    // Once with the request confirmed at once, and once with the stale response and the real one
    // both there before the confirmation.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Response_From_Before_The_Request_Is_Not_Its_Response(bool confirmedLater)
    {
        using var rig = new Rig();
        await rig.UpAsync();
        long before = rig.Clock.Elapsed.Ticks;
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(10));
        long handedOver = rig.Clock.Elapsed.Ticks;
        var stamped = new TxConfirmation { Confirmed = true, HostHandoffTimestamp = handedOver, HostTransmitTimestamp = handedOver };
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = () => confirmedLater ? answer.Task : Task.FromResult(stamped);
        int held = confirmedLater ? 1 : 0;
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node, held);

        await rig.Service.Subscription.Enqueue(Frame(0x580u + Server, "0A3101010020" + "0704" + "11111111", before)).WaitAsync(Guard);
        await SettleAsync(rig.Node, held);
        upload.IsCompleted.Should().BeFalse();
        await rig.Service.Subscription.Enqueue(Frame(0x580u + Server, "0A3101010020" + "0704" + "78563412", handedOver)).WaitAsync(Guard);
        answer.TrySetResult(stamped);
        await SettleAsync(rig.Node);

        (await upload.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
    }

    // A bus that gives up on the request, by an echo that did not come or by bus-off, says when
    // its driver had the frame all the same. A response is held against that like against a
    // confirmation: the one from before the request is not its response, and with nothing else
    // there the transfer ends with what the bus said. The real one behind it is taken.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Response_From_Before_A_Request_The_Bus_Gave_Up_On_Is_Not_Its_Response(bool answered)
    {
        using var rig = new Rig();
        await rig.UpAsync();
        long before = rig.Clock.Elapsed.Ticks;
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(10));
        long handedOver = rig.Clock.Elapsed.Ticks;
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = () => answer.Task;
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node, held: 1);

        await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "11111111", held: 1, arrival: before);
        if (answered) await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "78563412", held: 1, arrival: handedOver);
        answer.SetResult(new TxConfirmation
        {
            Confirmed = false,
            FailureReason = TxConfirmFailureReason.Timeout,
            HostHandoffTimestamp = handedOver,
            HostTransmitTimestamp = handedOver,
        });
        await SettleAsync(rig.Node);

        if (answered) (await upload.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
        else await Guarded(() => upload).Should().ThrowAsync<CanOpenTransportException>();
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // A bus that fails the request without an instant gives nothing to hold a response against:
    // one that is here says by itself that the request was on the bus, and is taken, whenever
    // the bus took it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Response_To_A_Request_The_Bus_Failed_Without_An_Instant_Is_Taken(bool thrown)
    {
        using var rig = new Rig();
        await rig.UpAsync();
        long early = rig.Clock.Elapsed.Ticks;
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(10));
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = () => answer.Task;
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node, held: 1);

        await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "78563412", held: 1, arrival: early);
        if (thrown) answer.SetException(new InvalidOperationException("driver"));
        else answer.SetResult(new TxConfirmation { Confirmed = false, FailureReason = TxConfirmFailureReason.BusOff });
        await SettleAsync(rig.Node);

        (await upload.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
    }

    // A transport that stamps its confirmations and not what it receives: a response without an
    // instant cannot be told to be from before the request, or late, and is taken.
    [Fact]
    public async Task A_Response_Without_An_Instant_Is_Taken()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        long handedOver = rig.Clock.Elapsed.Ticks;
        rig.Answer = () => Task.FromResult(new TxConfirmation { Confirmed = true, HostHandoffTimestamp = handedOver, HostTransmitTimestamp = handedOver });
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node);

        await rig.ReceiveAsync(0x580u + Server, "0A3101010020" + "0704" + "78563412", arrival: 0);

        (await upload.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
    }

    // The window ends with the deadline: a response the bus took at that very instant is in
    // time, and one a tick later is not. The device gets to both only with its time-out, and
    // before it handles the time-out: nobody reads for it but the time-out itself, which brings
    // the response in first.
    //
    // No real time is in this (#809). The response is with the bus before the clock moves, so
    // an actor that wakes by itself in between finds a time-out that is not due. The test used
    // to move the clock first and enqueue the response behind it, which the actor could overtake
    // once more than the 50 ms of the time-out had passed in real time.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task The_Deadline_Itself_Is_In_Time_And_A_Tick_Later_Is_Not(long ticksAfter, bool taken)
    {
        using var rig = new Rig(parkReader: true);
        try
        {
            await rig.UpAsync();
            long transmitted = rig.Clock.Elapsed.Ticks;
            rig.Answer = () => Task.FromResult(new TxConfirmation { Confirmed = true, HostHandoffTimestamp = transmitted, HostTransmitTimestamp = transmitted });
            var timeout = TimeSpan.FromMilliseconds(50);
            var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, timeout);
            await SettleAsync(rig.Node);

            var read = rig.Service.Subscription.Enqueue(Frame(0x580u + Server, "0A3101010020" + "0704" + "78563412", transmitted + timeout.Ticks + ticksAfter));
            await SettleAsync(rig.Node);
            read.IsCompleted.Should().BeFalse("nobody reads the response");
            upload.IsCompleted.Should().BeFalse();

            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(60));
            await SettleAsync(rig.Node);

            read.IsCompleted.Should().BeTrue("the device fetched it when its time-out was due");
            if (taken) (await upload.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
            else (await Guarded(() => upload).Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("No USDO response");
        }
        finally
        {
            // The parked reader ends only when it is let go.
            rig.Service.Subscription.Release.TrySetResult(true);
        }
    }

    // The bus took the response in time, well before the deadline, and the device has not read it
    // when its time-out is due, because its reader did not get to run. The device brings in what
    // the bus holds for it before it decides.
    [Fact]
    public async Task A_Response_The_Bus_Took_In_Time_Is_Taken_Although_The_Device_Reads_It_Only_At_The_Deadline()
    {
        using var rig = new Rig(parkReader: true);
        try
        {
            await rig.UpAsync();
            var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(49));
            var taken = rig.Service.Subscription.Enqueue(Frame(0x580u + Server, "0A3101010020" + "0704" + "78563412", rig.Clock.Elapsed.Ticks));
            await SettleAsync(rig.Node);
            taken.IsCompleted.Should().BeFalse("nobody reads the response");
            upload.IsCompleted.Should().BeFalse();

            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await SettleAsync(rig.Node);

            (await upload.WaitAsync(Guard)).Data.ToArray().Should().Equal(0x78, 0x56, 0x34, 0x12);
            taken.IsCompleted.Should().BeTrue("the device fetched it when its time-out was due");
        }
        finally
        {
            // The parked reader ends only when it is let go.
            rig.Service.Subscription.Release.TrySetResult(true);
        }
    }

    // ---- The dictionary under the server ----

    // Bugbot and Codex on #805. The application may replace a data element while the device
    // runs. Here it does so while a download to that element is on its way into the dictionary:
    // it holds the dictionary, the server waits for it with the request in hand, and the element
    // is another one when the server gets in. What the server verifies is the element it writes.
    [Theory]
    // A read-only one of the same data type.
    [InlineData(OdDataType.Unsigned32, OdAccess.ReadOnly, "11223344", "0704", "057F07010020" + "32", "11223344")]
    // Another data type of the same length.
    [InlineData(OdDataType.Integer32, OdAccess.ReadWrite, "11223344", "0704", "057F07010020" + "36", "11223344")]
    // Another length, with no data type indicated that could tell.
    [InlineData(OdDataType.Unsigned16, OdAccess.ReadWrite, "1122", "0004", "057F07010020" + "15", "1122")]
    // One the request fits as well: it is written, into the new element.
    [InlineData(OdDataType.Unsigned32, OdAccess.ReadWrite, "11223344", "0704", "052107010020", "EFBEADDE")]
    public async Task A_Download_Is_Verified_Against_The_Data_Element_It_Is_Stored_In(
        OdDataType type, OdAccess access, string value, string typeAndSize, string answer, string holds)
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var dictionary = rig.Node.ObjectDictionary;
        using var inside = new ManualResetEventSlim();
        using var replace = new ManualResetEventSlim();
        var application = Task.Run(() => dictionary.Transaction(() =>
        {
            inside.Set();
            replace.Wait(Guard).Should().BeTrue("the test lets the application go on");
            dictionary.AddRaw(0x2000, 0x01, type, Bytes(value), access);
        }));
        inside.Wait(Guard).Should().BeTrue("the application holds the dictionary");

        await rig.Service.Subscription.Enqueue(Frame(0x600u + Server, "0A0107010020" + typeAndSize + "EFBEADDE")).WaitAsync(Guard);
        // The server has the request and waits for the dictionary: a signal of the dictionary,
        // not a guess at how long that takes.
        var deadline = DateTime.UtcNow + Guard;
        while (dictionary.WriteGateWaiters != 1)
        {
            (DateTime.UtcNow < deadline).Should().BeTrue("the server asks for the dictionary before it looks the element up");
            await Task.Yield();
        }
        replace.Set();
        await application.WaitAsync(Guard);
        await SettleAsync(rig.Node);

        rig.Usdo().Should().Equal((Responses, answer));
        Hex(dictionary.ReadRaw(0x2000, 0x01)).Should().Be(holds);
        rig.Reported.Should().BeEmpty();
    }

    // ---- What is not there yet ----

    // The options of the segmented transfers, and what they refuse.
    [Fact]
    public void The_Options_Of_The_Segmented_Transfers_Have_Their_Defaults_And_Their_Ranges()
    {
        var options = new CanOpenFdNodeOptions();
        options.UsdoServerTimeout.Should().Be(TimeSpan.FromSeconds(5));
        options.MaxUsdoServerTransfers.Should().Be(16);
        options.MaxUsdoTransferBytes.Should().Be(1024 * 1024);

        Open(new CanOpenFdNodeOptions { UsdoServerTimeout = TimeSpan.Zero }).Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("UsdoServerTimeout");
        Open(new CanOpenFdNodeOptions { MaxUsdoServerTransfers = 0 }).Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("MaxUsdoServerTransfers");
        Open(new CanOpenFdNodeOptions { MaxUsdoTransferBytes = 0 }).Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("MaxUsdoTransferBytes");
        using var smallest = new Rig(new CanOpenFdNodeOptions { MaxUsdoServerTransfers = 1, MaxUsdoTransferBytes = 1 });

        static Action Open(CanOpenFdNodeOptions options) => () => new Rig(options).Dispose();
    }

    // The time-out of a transfer the device serves is due while the next part of it is with the
    // bus, taken in time and not read yet. The server brings it in before it judges: a segment
    // request is answered, a last segment is stored, and the NMT command that ends the service
    // ends the transfer without the abort. Nobody reads for the device here but its time-outs.
    [Theory]
    [InlineData("a-segment-request")]
    [InlineData("a-last-segment")]
    [InlineData("the-end-of-the-service")]
    public async Task The_Server_Time_Out_Brings_In_What_The_Bus_Holds_Before_It_Aborts(string queued)
    {
        using var rig = new Rig(parkReader: true);
        try
        {
            rig.Node.ObjectDictionary.AddDomain(0x2001, 0x00, new byte[130]);
            rig.Node.ObjectDictionary.AddDomain(0x2002, 0x00, new byte[1]);
            await rig.UpAsync();
            // The request that begins the transfer reaches the device with the time-out of a
            // transfer of its own.
            bool download = queued == "a-last-segment";
            _ = rig.Service.Subscription.Enqueue(Frame(0x600u + Server, download ? "0A0207000220" + "0F00" + "FFFFFFFF" : "0A1107000120", 1));
            var own = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await Guarded(() => own).Should().ThrowAsync<TimeoutException>();
            (await rig.Node.UsdoServedForTestsAsync()).Should().Be(1);

            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(4999));
            await SettleAsync(rig.Node);
            var next = queued switch
            {
                "a-segment-request" => Frame(0x600u + Server, "0A130700", rig.Clock.Elapsed.Ticks),
                "a-last-segment" => Frame(0x600u + Server, "0A04070155", rig.Clock.Elapsed.Ticks),
                _ => Frame(0x000, "020A", rig.Clock.Elapsed.Ticks),
            };
            var taken = rig.Service.Subscription.Enqueue(next);
            await SettleAsync(rig.Node);
            taken.IsCompleted.Should().BeFalse("nobody reads it");

            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await SettleAsync(rig.Node);

            taken.IsCompleted.Should().BeTrue("the device fetched it when its time-out was due");
            var sent = rig.Usdo().Where(static frame => frame.Id == Responses).Select(static frame => frame.Data).ToArray();
            sent.Should().NotContain(static data => data.StartsWith("057F", StringComparison.Ordinal), "the part came in time");
            switch (queued)
            {
                case "a-segment-request":
                    sent[^1].Should().StartWith("05330700");
                    (await rig.Node.UsdoServedForTestsAsync()).Should().Be(1);
                    break;
                case "a-last-segment":
                    sent[^1].Should().Be("052407");
                    rig.Node.ObjectDictionary.ReadRaw(0x2002, 0x00).Should().Equal(0x55);
                    (await rig.Node.UsdoServedForTestsAsync()).Should().Be(0);
                    break;
                default:
                    rig.Node.State.Should().Be(NmtState.Stopped);
                    (await rig.Node.UsdoServedForTestsAsync()).Should().Be(0);
                    break;
            }
        }
        finally
        {
            // The parked reader ends only when it is let go.
            rig.Service.Subscription.Release.TrySetResult(true);
        }
    }

    // The first response of a segmented upload is with the bus, taken in time, when the time-out
    // of the request is due. The device fetches it then and goes on to the first segment: the
    // time-out that brought it in was the one of the request it answers, and is over with it.
    [Fact]
    public async Task A_Time_Out_That_Brings_In_The_Response_Does_Not_End_The_Next_Request()
    {
        using var rig = new Rig(parkReader: true);
        try
        {
            await rig.UpAsync();
            var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(49));
            _ = rig.Service.Subscription.Enqueue(Frame(0x580u + Server, "0A3201010020" + "0A00" + "3D000000", rig.Clock.Elapsed.Ticks));
            await SettleAsync(rig.Node);

            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await SettleAsync(rig.Node);

            upload.IsCompleted.Should().BeFalse("the transfer waits for its first segment");
            rig.Usdo().Should().Equal((Requests, "051101010020"), (Requests, "05130100"));
            (await rig.Actor.NextTimerDelayAsync()).Should().Be(TimeSpan.FromMilliseconds(50));
            // It ends with the device, and the test hears it out: a failed call nobody awaits
            // would be somebody else's unobserved failure later.
            rig.Node.ReaderShutdownTimeout = TimeSpan.FromMilliseconds(20);
            rig.Node.Dispose();
            await Guarded(() => upload).Should().ThrowAsync<ObjectDisposedException>();
        }
        finally
        {
            // The parked reader ends only when it is let go.
            rig.Service.Subscription.Release.TrySetResult(true);
        }
    }

    // What waited for the confirmation of one request is not held for the next. Here the bus
    // stamps nothing, so that no instant tells an old response from a new one: the first
    // response was taken once, and is not taken again as the answer to the segment request.
    [Fact]
    public async Task What_Was_Held_For_A_Request_Is_Not_Held_For_The_Next()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var first = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answers = new Queue<Task<TxConfirmation>>([first.Task, second.Task]);
        rig.Answer = () => answers.Dequeue();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node, held: 1);
        await rig.ReceiveAsync(0x580u + Server, "0A3201010020" + "0A00" + "3D000000", held: 1, arrival: 0);

        first.SetResult(Confirmed);
        await SettleAsync(rig.Node, held: 1);
        second.SetResult(Confirmed);
        await SettleAsync(rig.Node);

        upload.IsCompleted.Should().BeFalse("the transfer waits for its first segment");
        rig.Usdo().Should().Equal((Requests, "051101010020"), (Requests, "05130100"));
        // It ends with the device, and the test hears it out.
        rig.Node.Dispose();
        await Guarded(() => upload).Should().ThrowAsync<ObjectDisposedException>();
    }

    // A transfer in segments arms a time-out for each of its requests. None is left when the
    // transfer is over, and none of an earlier request while a later one waits.
    [Fact]
    public async Task A_Segmented_Transfer_Leaves_No_Time_Out_Behind()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node);
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(400));
        await rig.ReceiveAsync(0x580u + Server, "0A3201010020" + "0A00" + "3D000000", arrival: rig.Clock.Elapsed.Ticks);
        // The time-out of the second request, and not the one of the first, which is 400 ms older.
        (await rig.Actor.NextTimerDelayAsync()).Should().Be(TimeSpan.FromSeconds(1));
        await rig.ReceiveAsync(0x580u + Server, "0A330100" + new string('1', 120), arrival: rig.Clock.Elapsed.Ticks);
        await rig.ReceiveAsync(0x580u + Server, "0A34010122", arrival: rig.Clock.Elapsed.Ticks);

        (await upload.WaitAsync(Guard)).Data.Length.Should().Be(61);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // The time for the next part ends with the server's deadline, by the instant the bus took
    // the part: one it took at that very instant is in time, and one a tick later finds the
    // transfer timed out, although the device gets to it before it gets to its time-out.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task The_Servers_Deadline_Itself_Is_In_Time_And_A_Tick_Later_Is_Not(long ticksAfter, bool taken)
    {
        using var rig = new Rig(parkReader: true);
        try
        {
            rig.Node.ObjectDictionary.AddDomain(0x2001, 0x00, new byte[130]);
            await rig.UpAsync();
            _ = rig.Service.Subscription.Enqueue(Frame(0x600u + Server, "0A1107000120", 1));
            var own = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await Guarded(() => own).Should().ThrowAsync<TimeoutException>();
            // The wait for the first segment request began when the first response went out.
            long deadline = rig.Clock.Elapsed.Ticks + TimeSpan.FromSeconds(5).Ticks;

            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(4999));
            _ = rig.Service.Subscription.Enqueue(Frame(0x600u + Server, "0A130700", deadline + ticksAfter));
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await SettleAsync(rig.Node);

            string last = rig.Usdo().Last(static frame => frame.Id == Responses).Data;
            if (taken) last.Should().StartWith("05330700");
            else last.Should().Be("057F07000120" + "12");
            (await rig.Node.UsdoServedForTestsAsync()).Should().Be(taken ? 1 : 0);
        }
        finally
        {
            // The parked reader ends only when it is let go.
            rig.Service.Subscription.Release.TrySetResult(true);
        }
    }

    // A time-out brings in what the bus holds, and the application disposes the device in the
    // handler of an event that is among it, here the change of the NMT state. The time-out is
    // handled behind that, for a device that is gone: it sends no abort for the transfer it
    // served, none for the segmented transfer it had requested, and reports nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Time_Out_Handled_After_The_Device_Was_Disposed_On_The_Way_Sends_Nothing(bool served)
    {
        using var rig = new Rig(parkReader: true);
        try
        {
            rig.Node.ObjectDictionary.AddDomain(0x2001, 0x00, new byte[130]);
            rig.Node.ReaderShutdownTimeout = TimeSpan.FromMilliseconds(20);
            await rig.UpAsync();
            // Nobody reads for the device but its time-outs: the first one brings in the request
            // it serves, or the first response of the upload it requested.
            _ = rig.Service.Subscription.Enqueue(served
                ? Frame(0x600u + Server, "0A1107000120", 1)
                : Frame(0x580u + Server, "0A3201010020" + "0A00" + "82000000", 1));
            var own = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50));
            await SettleAsync(rig.Node);
            (await rig.Node.UsdoServedForTestsAsync()).Should().Be(served ? 1 : 0);
            (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(served ? 0 : 1);
            int sent = rig.Usdo().Length;

            rig.Node.NmtStateChanged += (_, _) => rig.Node.Dispose();
            _ = rig.Service.Subscription.Enqueue(Frame(0x000, "010A", rig.Clock.Elapsed.Ticks));
            await rig.Clock.AdvanceAsync(served ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(50));
            await rig.Clock.SettleAsync();

            rig.Node.State.Should().Be(NmtState.Operational, "the command was brought in, and its handler disposed the device");
            rig.Usdo().Should().HaveCount(sent);
            rig.Reported.Should().BeEmpty();
            await Guarded(() => own).Should().ThrowAsync<Exception>();
        }
        finally
        {
            // The parked reader ends only when it is let go.
            rig.Service.Subscription.Release.TrySetResult(true);
        }
    }

    // The server arms a time-out for each part it waits for. The one of an earlier wait is gone
    // when the next begins, and none is left when the transfer is over.
    [Fact]
    public async Task A_Served_Transfer_Leaves_No_Time_Out_Behind()
    {
        using var rig = new Rig();
        rig.Node.ObjectDictionary.AddDomain(0x2001, 0x00, new byte[61]);
        await rig.UpAsync();
        await rig.ReceiveAsync(0x600u + Server, "0A1107000120");
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(400));

        await rig.ReceiveAsync(0x600u + Server, "0A130700");
        // The time-out of the second wait, and not the one of the first, which is 400 ms older.
        (await rig.Actor.NextTimerDelayAsync()).Should().Be(TimeSpan.FromSeconds(5));
        await rig.ReceiveAsync(0x600u + Server, "0A130701");

        (await rig.Node.UsdoServedForTestsAsync()).Should().Be(0);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // On an actor the device shares, the time-out of a transfer it served is still due after the
    // disposal. Nothing is sent for it then.
    [Fact]
    public async Task The_Time_Out_Of_A_Served_Transfer_That_Is_Due_After_The_Disposal_Sends_Nothing()
    {
        using var rig = new Rig();
        rig.Node.ObjectDictionary.AddDomain(0x2001, 0x00, new byte[57]);
        await rig.UpAsync();
        await rig.ReceiveAsync(0x600u + Server, "0A1107000120");
        (await rig.Node.UsdoServedForTestsAsync()).Should().Be(1);
        int sent = rig.Usdo().Length;

        rig.Node.Dispose();
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));
        await rig.Clock.SettleAsync();

        rig.Usdo().Should().HaveCount(sent);
    }

    // ---- A bus that fails ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Request_The_Bus_Fails_Or_Cancels_Ends_The_Transfer_With_That(bool fails)
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var driver = new InvalidOperationException("driver");
        rig.Answer = () => fails ? Task.FromException<TxConfirmation>(driver) : Task.FromCanceled<TxConfirmation>(new CancellationToken(true));

        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);

        if (fails) (await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(driver);
        else await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<TaskCanceledException>();
        await SettleAsync(rig.Node);
        (await rig.Node.UsdoWaitingForTestsAsync()).Should().Be(0);
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull("no time-out runs for a request that never left");
        // It is the caller's failure and nobody else's.
        rig.Reported.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Response_The_Bus_Fails_Or_Cancels_Is_Reported(bool fails)
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var driver = new InvalidOperationException("driver");
        rig.Answer = () => fails ? Task.FromException<TxConfirmation>(driver) : Task.FromCanceled<TxConfirmation>(new CancellationToken(true));

        await rig.ReceiveAsync(0x600u + Server, "0A1107010020");
        await rig.ReceiveAsync(0x600u + Server, "0A1107020020");

        // The response and the abort, each handed to the bus once.
        rig.Usdo().Should().Equal(
            (Responses, "053107010020" + "0704" + "78563412"),
            (Responses, "057F07020020" + "34"));
        if (fails) rig.Reported.Should().HaveCount(2).And.AllSatisfy(error => error.Should().BeSameAs(driver));
        else rig.Reported.Should().HaveCount(2).And.AllBeOfType<TaskCanceledException>();
    }

    // ---- A device that is disposed ----

    [Fact]
    public async Task A_Transfer_That_Waits_Ends_With_The_Disposal_Of_The_Device()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        var download = rig.Node.UsdoDownloadAsync(Server, 0x2000, 0x01, new byte[] { 0x01 });
        await SettleAsync(rig.Node);

        rig.Node.Dispose();

        await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<ObjectDisposedException>();
        await FluentActions.Awaiting(() => download.WaitAsync(Guard)).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_Disposed_Device_Requests_Nothing()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        rig.Node.Dispose();

        await Guarded(() => rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01)).Should().ThrowAsync<ObjectDisposedException>();
        await Guarded(() => rig.Node.UsdoDownloadAsync(Server, 0x2000, 0x01, new byte[] { 0x01 })).Should().ThrowAsync<ObjectDisposedException>();
        rig.Usdo().Should().BeEmpty();
    }

    // On an actor the device shares, the time-out of a transfer that waited is still due after
    // the disposal. It touches nothing by then: a subscription that is gone refuses to be read,
    // and the refusal would be a failure on the actor for whoever else listens there.
    [Fact]
    public async Task A_Time_Out_That_Is_Due_After_The_Disposal_Reads_Nothing_And_Fails_Nothing()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var failed = new List<Exception>();
        rig.Actor.BackgroundExceptionOccurred += (_, error) => { lock (failed) failed.Add(error); };
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
        await SettleAsync(rig.Node);

        rig.Node.Dispose();
        rig.Service.Subscription.ReadFailure = new ObjectDisposedException("subscription");
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50));
        await rig.Clock.SettleAsync();

        await Guarded(() => upload).Should().ThrowAsync<ObjectDisposedException>();
        lock (failed) failed.Should().BeEmpty();
        (await rig.Actor.NextTimerDelayAsync()).Should().BeNull();
    }

    // A subscription that fails the read at the deadline for a reason of its own: that is its
    // failure, reported where the actor's are, and the transfer times out all the same. Its
    // caller is not left waiting for a device that reads no more.
    [Fact]
    public async Task A_Read_That_Fails_At_The_Deadline_Is_Reported_And_The_Transfer_Times_Out()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var failed = new List<Exception>();
        rig.Actor.BackgroundExceptionOccurred += (_, error) => { lock (failed) failed.Add(error); };
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01, TimeSpan.FromMilliseconds(50));
        await SettleAsync(rig.Node);

        // Not the device's own disposal: that one alone is nobody's failure.
        var broken = new ObjectDisposedException("subscription");
        rig.Service.Subscription.ReadFailure = broken;
        await rig.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(50));
        await rig.Clock.SettleAsync();

        (await Guarded(() => upload).Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("No USDO response");
        lock (failed) failed.Should().ContainSingle().Which.Should().BeSameAs(broken);
        rig.Service.Subscription.ReadFailure = null;
    }

    // The actor the device shares goes on after the disposal, and still does what it was given
    // before.
    [Fact]
    public async Task A_Request_The_Actor_Gets_To_After_The_Disposal_Is_Not_Sent()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var gate = rig.HoldActor();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        rig.Node.Dispose();
        gate.Set();

        await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<ObjectDisposedException>();
        await rig.Clock.SettleAsync();
        rig.Usdo().Should().BeEmpty();
    }

    [Fact]
    public async Task A_Frame_That_Was_Received_When_The_Device_Was_Disposed_Is_Neither_Answered_Nor_Aborted()
    {
        using var rig = new Rig();
        await rig.UpAsync();
        var upload = rig.Node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await SettleAsync(rig.Node);
        var gate = rig.HoldActor();
        // A request to the server, a download that would be written, and a response the client
        // would abort.
        await rig.Service.Subscription.Enqueue(Frame(0x600u + Server, "0A1107010020")).WaitAsync(Guard);
        await rig.Service.Subscription.Enqueue(Frame(0x600u + Server, "0A0108010020" + "0704" + "EFBEADDE")).WaitAsync(Guard);
        await rig.Service.Subscription.Enqueue(Frame(0x580u + Server, "0A2101010020")).WaitAsync(Guard);
        rig.Node.Dispose();
        gate.Set();
        await rig.Clock.SettleAsync();

        await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<ObjectDisposedException>();
        rig.Usdo().Should().Equal((Requests, "051101010020"));
        rig.Node.ObjectDictionary.ReadUnsigned(0x2000, 0x01).Should().Be(0x12345678);
        rig.Reported.Should().BeEmpty();
    }

    // The bus answers the request only after the disposal. On an actor the device shares the end
    // of the send still gets there, and starts no time-out for a device that is gone; on its own
    // actor there is nowhere left to get to.
    [Theory]
    [InlineData(false, "confirmed")]
    [InlineData(true, "confirmed")]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    public async Task A_Request_That_Ends_After_The_Disposal_Starts_Nothing_And_Reports_Nothing(bool ownActor, string ending)
    {
        using var clock = new VirtualClock();
        var answer = new TaskCompletionSource<TxConfirmation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new LssTestService();
        service.Send = frame =>
        {
            if ((uint)frame.ID > 0x700) return Task.FromResult(Confirmed);
            handed.TrySetResult(true);
            return answer.Task;
        };
        var shared = ownActor ? null : clock.NewActor();
        using var node = new CanOpenFdNode(service, Id, new CanOpenFdNodeOptions(), ownsService: false, shared);
        var reported = new List<Exception>();
        node.BackgroundExceptionOccurred += (_, error) => { lock (reported) reported.Add(error); };
        await node.StartAsync().WaitAsync(Guard);
        var upload = node.UsdoUploadAsync(Server, 0x2000, 0x01);
        await handed.Task.WaitAsync(Guard);

        node.Dispose();
        if (ending == "failed") answer.SetException(new InvalidOperationException("driver"));
        else answer.SetResult(Confirmed);
        await clock.SettleAsync();
        var deadline = DateTime.UtcNow + Guard;
        while (node.PendingForTests != 0)
        {
            (DateTime.UtcNow < deadline).Should().BeTrue("the request's path ends");
            await Task.Yield();
        }
        await clock.SettleAsync();

        await FluentActions.Awaiting(() => upload.WaitAsync(Guard)).Should().ThrowAsync<ObjectDisposedException>();
        reported.Should().BeEmpty();
        if (shared is not null) (await shared.NextTimerDelayAsync()).Should().BeNull();
    }
}
