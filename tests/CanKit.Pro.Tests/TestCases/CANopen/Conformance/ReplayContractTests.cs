using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using static CanKit.Pro.CANopen.Safety.ForeignSrdoCaptureQuality;
using static CanKit.Pro.CANopen.Safety.ForeignSrdoStatus;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplay;
using SdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay.Observation>;
using SrdoStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplay.Observation>;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<int, int>;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// Strict subsets of cia301-download-replay.md, cia301-sdo-replay.md and cia304-srdo-replay.md.
// Identifiers are stable within each scope. Change the version when obligations change.
internal static class CanOpenRules
{
    internal static readonly ReplayRegister Sdo = new("cia301.server.segmented", 1,
    [
        new("DL-INIT", RuleKind.Normative, "CiA 301", "4.2.0", "7.2.4.3.3", "SDO server",
            "Idle writable DOMAIN 2235h:03h", "Initiate an eight-byte download",
            "60h with the same multiplexer and four zero bytes", "None", "FR-CO-003"),
        new("P-IDLE.SERVER", RuleKind.Policy, "CiA 301", "4.2.0", "7.2.4.3.17 / SdoServerTimeout", "SDO server",
            "Segmented download open, timeout 100 ms", "Advance to 99 ms, then 100 ms without progress",
            "Silent at 99 ms, abort 05040000h at 100 ms, old value intact", "None", "FR-CO-003")
    ]);

    internal static readonly ReplayRegister Srdo = new("cia304.passive.single", 1,
    [
        new("INV.MATCH", RuleKind.Normative, "EN 50325-5", "2010", "7.1.1", "Passive SRDO observer",
            "11h pending, both windows open", "Capture EEh", "Pair decodes to 11h", "None", "FR-CO-061"),
        new("P-RACE.SRVT", RuleKind.Policy, "EN 50325-5", "2010", "7.1.2 / ForeignSrdoMonitor", "Passive SRDO observer",
            "11h pending, SRVT 10 ms, SCT 30 ms", "Capture EEh exactly at SRVT",
            "Validation expires before the inverse, out of order, no current value", "None", "FR-CO-061")
    ]);
}

public class ReplayContractTests
{
    private static SdoReplay Server()
    {
        var replay = new SdoReplay();
        replay.Node.ObjectDictionary.AddDomain(0x2235, 3, SdoReplay.Bytes("ABCD"));
        return replay;
    }

    private static SdoStep Initiate() =>
        new(new SdoReplay.Receive(0x62A, "2135220308000000"), new SdoReplay.Wire(0x5AA, "6035220300000000"));

    private static SrdoReplay Monitor(int batch) => new(batch, 8,
        new ForeignSrdoConfiguration(5, 1, 0x101, 0x102, [new PdoMappingEntry(0x2000, 1, 8)],
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30), "DCF 2000"));

    private static string Scratch() =>
        Directory.CreateDirectory(ReplayPaths.Under(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task Server_Replays_Wire_Silence_Timeout_And_Dictionary_From_Clean_State()
    {
        SdoStep[] steps = [Initiate(), new(new SdoReplay.Advance(99 * Ms)),
            new(new SdoReplay.Advance(Ms), new SdoReplay.Wire(0x5AA, "8035220300000405")),
            new(new SdoReplay.ReadDomain(0x2235, 3), new SdoReplay.Domain("ABCD"))];
        for (int run = 0; run < 2; run++)
        {
            await ReplayRunner.RunAsync(CanOpenRules.Sdo, "DL-INIT", "accept", Server, new[] { Initiate() });
            await ReplayRunner.RunAsync(CanOpenRules.Sdo, "P-IDLE.SERVER", "idle-100", Server, steps);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public async Task Observer_Replays_Ordered_Events_And_Final_State_Across_Batches(int batch)
    {
        var normal = new SrdoStep(new Capture(Ms, 0x101, 0x11));
        var pending = new Item(Ms, 1, WaitingForInverted, 1, null, Contiguous);
        var summary = new Summary(0, 0, Contiguous);
        SrdoStep[] valid = [normal, new(new Capture(2 * Ms, 0x102, 0xEE)),
            new(new PollAt(3 * Ms), pending, new Item(2 * Ms, 1, Valid, 2, 0x11, Contiguous),
                new Snapshot(3 * Ms, 1, Valid, 2 * Ms, true, 0x11, Contiguous), summary)];
        SrdoStep[] expired = [normal, new(new Capture(11 * Ms, 0x102, 0xEE)),
            new(new PollAt(11 * Ms), pending, new Item(11 * Ms, 1, ValidationTimeExpired, null, null, Contiguous),
                new Item(11 * Ms, 1, OutOfOrder, 2, null, Contiguous),
                new Snapshot(11 * Ms, 1, OutOfOrder, null, false, null, Contiguous), summary)];
        for (int run = 0; run < 2; run++)
        {
            await ReplayRunner.RunAsync(CanOpenRules.Srdo, "INV.MATCH", $"pair-{batch}", () => Monitor(batch), valid);
            await ReplayRunner.RunAsync(CanOpenRules.Srdo, "P-RACE.SRVT", $"expiry-{batch}", () => Monitor(batch), expired);
        }
    }

    [Fact]
    public void Register_Rejects_Duplicates_Incomplete_Metadata_And_Broken_Links()
    {
        var rule = CanOpenRules.Sdo["DL-INIT"];
        Assert.Throws<ArgumentException>(() => new ReplayRegister("test", 0, [rule]));
        Assert.Throws<ArgumentException>(() => new ReplayRegister("test", 1, [rule, rule]));
        ReplayRule[] invalid = [rule with { Id = "" }, rule with { Specification = " " }, rule with { Edition = "" },
            rule with { Clause = "" }, rule with { Role = "" }, rule with { When = "" }, rule with { Act = "" },
            rule with { Expect = "" }, rule with { Alternatives = "" }, rule with { Srs = rule.Srs.Replace("003", "999") },
            rule with { Kind = (RuleKind)99 }];
        foreach (var bad in invalid)
            Assert.Throws<ArgumentException>(() => new ReplayRegister("test", 1, [bad]));
        Assert.Single(CanOpenRules.Sdo.Rules, r => r.Kind == RuleKind.Normative);
        Assert.Single(CanOpenRules.Srdo.Rules, r => r.Kind == RuleKind.Policy);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unexpected")]
    [InlineData("expected")]
    public async Task First_Divergence_RoundTrips_Without_The_Unexecuted_Tail(string difference)
    {
        var ack = new SdoReplay.Wire(0x5AA, "6035220300000000");
        SdoReplay.Observation[] wrong = difference switch
        {
            "missing" => [ack, ack],
            "unexpected" => [],
            _ => [ack with { Id = 0x5AB }]
        };
        SdoStep[] vector = [new(new SdoReplay.Advance(0)), new(Initiate().Input, wrong),
            new(new SdoReplay.ReadDomain(0x2235, 3))];
        string directory = Scratch();
        try
        {
            Task Run(SdoStep[] steps) => ReplayRunner.RunAsync(CanOpenRules.Sdo, "DL-INIT", "bad-ack", Server, steps, directory);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(vector));
            var failure = ReplayFailure<SdoReplay.Input, SdoReplay.Observation>.Load(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal(2, failure.OriginalStep);
            Assert.Single(failure.Prefix);
            Assert.Equal(difference == "missing" ? 2 : 1, failure.Observation);
            Assert.Equal(difference == "expected" ? "expected 5AB 6035220300000000, got 5AA 6035220300000000" :
                $"{difference} 5AA 6035220300000000", failure.Difference);
            Assert.Equal(ack, Assert.Single(failure.Actual));
            var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(failure.Prefix));
            Assert.Contains(failure.Difference, repeated.Message);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Reordered_Observer_Events_Preserve_The_Necessary_Captures()
    {
        SrdoStep[] wrong = [new(new Capture(Ms, 0x101, 0x11)), new(new Capture(2 * Ms, 0x102, 0xEE)),
            new(new PollAt(3 * Ms), new Item(2 * Ms, 1, Valid, 2, 0x11, Contiguous),
                new Item(Ms, 1, WaitingForInverted, 1, null, Contiguous),
                new Snapshot(3 * Ms, 1, Valid, 2 * Ms, true, 0x11, Contiguous), new Summary(0, 0, Contiguous))];
        string directory = Scratch();
        try
        {
            Task Run(SrdoStep[] steps) => ReplayRunner.RunAsync(CanOpenRules.Srdo, "INV.MATCH", "reversed-1",
                () => Monitor(1), steps, directory);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(wrong));
            var failure = ReplayFailure<Input, Observation>.Load(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal(3, failure.Prefix.Length);
            Assert.Equal(1, failure.Observation);
            Assert.Equal(WaitingForInverted, Assert.IsType<Item>(failure.Actual[0]).Status);
            var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(failure.Prefix));
            Assert.Contains(failure.Difference, repeated.Message);
        }
        finally { Directory.Delete(directory, true); }
    }

    // Runner behaviour that no healthy adapter shows. The rule is a stand-in with real metadata.
    private static readonly ReplayRegister Probes = new("test.probe", 1, [CanOpenRules.Sdo["DL-INIT"] with { Id = "PROBE" }]);

    private sealed class Probe(Func<int, CancellationToken, Task<int[]>> apply, Action? dispose = null) : IReplayAdapter<int, int>
    {
        public Task<int[]> ApplyAsync(int input, CancellationToken stop) => apply(input, stop);

        public void Dispose() => dispose?.Invoke();
    }

    private static Task Run(string vector, Func<Probe> create, string? directory, params Step[] steps) =>
        ReplayRunner.RunAsync(Probes, "PROBE", vector, create, steps, directory, TimeSpan.FromMilliseconds(100));

    private static Probe Echo() => new((x, _) => Task.FromResult(new[] { x }));

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Watchdog_Waits_For_A_Cancelled_Adapter_To_Unwind()
    {
        var cancelled = Signal();
        var release = Signal();
        int disposed = 0;
        var run = Run("stalled", () => new Probe(async (_, stop) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, stop);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult(true);
                await release.Task;
                throw;
            }
            return [];
        }, () => Volatile.Write(ref disposed, 1)), null, new Step(1));

        await cancelled.Task.WithTimeoutAsync(SdoReplay.Guard);
        Assert.False(run.IsCompleted);
        release.SetResult(true);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => run);
        Assert.Equal("PROBE/stalled: watchdog at step 1.", error.Message);
        Assert.Equal(1, Volatile.Read(ref disposed));
    }

    // Costs the unwind budget once: the adapter returns only after the runner has given up on it.
    [Fact]
    public async Task Watchdog_Names_An_Adapter_That_Ignores_Cancellation_And_Leaves_Its_Token_Usable()
    {
        var release = Signal();
        var late = Signal();
        var error = await Assert.ThrowsAsync<TimeoutException>(() => Run("deaf", () => new Probe(async (_, stop) =>
        {
            await release.Task;
            try
            {
                late.SetResult(stop.WaitHandle.WaitOne(0)); // The handle throws once the source is disposed.
            }
            catch (ObjectDisposedException e)
            {
                late.SetException(e);
            }
            return [];
        }), null, new Step(1)));

        Assert.EndsWith("still running.", error.Message);
        release.SetResult(true);
        Assert.True(await late.Task.WithTimeoutAsync(SdoReplay.Guard));
    }

    [Fact]
    public async Task Disposal_Failure_Yields_To_A_Step_Difference_And_Fails_A_Matching_Replay()
    {
        Probe Transmitting() => new((x, _) => Task.FromResult(new[] { x }), () => throw new InvalidDataException("transmitted"));
        string directory = Scratch();
        try
        {
            var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Run("dispose", Transmitting, directory, new Step(1, 2)));
            Assert.StartsWith("PROBE/dispose step 1, observation 1: expected 2, got 1.", mismatch.Message);
            string file = Assert.Single(Directory.GetFiles(directory));

            var matching = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Run("dispose", Transmitting, directory, new Step(1, 1)));
            Assert.Equal("PROBE/dispose step 1: transmitted", matching.Message);
            Assert.IsType<InvalidDataException>(matching.InnerException);
            Assert.Equal(file, Assert.Single(Directory.GetFiles(directory)));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Reduction_Skips_Shorter_Scripts_The_Adapter_Rejects()
    {
        // 2 needs 1 before it. 9 answers 7 only after 2. 5 changes nothing.
        Probe Ordered()
        {
            var seen = new HashSet<int>();
            return new Probe((x, _) =>
            {
                if (x == 2 && !seen.Contains(1)) throw new InvalidDataException("2 before 1");
                seen.Add(x);
                return Task.FromResult(new[] { x == 9 && seen.Contains(2) ? 7 : x });
            });
        }
        string directory = Scratch();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("order", Ordered, directory,
                new Step(1, 1), new Step(2, 2), new Step(5, 5), new Step(9, 9)));
            var failure = ReplayFailure<int, int>.Load(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal([1, 2, 9], failure.Prefix.Select(step => step.Input));
            Assert.Equal(4, failure.OriginalStep);
            Assert.Equal("expected 9, got 7", failure.Difference);

            // 1 can go only once 2 has gone, so the search starts over after each deletion.
            File.Delete(Assert.Single(Directory.GetFiles(directory)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("restart", Ordered, directory,
                new Step(1, 1), new Step(2, 2), new Step(5, 6)));
            failure = ReplayFailure<int, int>.Load(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal(5, Assert.Single(failure.Prefix).Input);
            Assert.Equal(3, failure.OriginalStep);
        }
        finally { Directory.Delete(directory, true); }
    }

    // The folder is the one ci.yml uploads as test results. A vector left in bin/ is lost with the runner.
    [Fact]
    public async Task Failure_Lands_In_The_Uploaded_Test_Results_By_Default()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("ci", Echo, null, new Step(1, 2)));
        string file = error.Message.Substring(error.Message.IndexOf("Replay: ", StringComparison.Ordinal) + 8);
        try
        {
            Assert.Equal(ReplayPaths.Under(ReplayPaths.Repository(), "artifacts", "test-results", "replay"),
                Path.GetDirectoryName(file));
            Assert.StartsWith("test.probe.v1.PROBE_ci.", Path.GetFileName(file));
            Assert.Equal("ci", ReplayFailure<int, int>.Load(file).Vector);
        }
        finally { File.Delete(file); }
    }
}
