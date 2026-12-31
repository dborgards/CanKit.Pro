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

    // Runner tests keep their evidence and failures out of the uploaded folder.
    private sealed class Scratch : IDisposable
    {
        internal ReplayLog Log { get; } = new(Directory.CreateDirectory(
            ReplayPaths.Under(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName);

        internal string[] Saved => Directory.GetFiles(Log.Folder)
            .Where(file => !Path.GetFileName(file).StartsWith("evidence.", StringComparison.Ordinal)).ToArray();

        internal ReplayEvidence Last => Log.Evidence().Last();

        public void Dispose() => Directory.Delete(Log.Folder, true);
    }

    [Fact]
    public async Task Server_Replays_Wire_Silence_Timeout_And_Dictionary_From_Clean_State()
    {
        SdoStep[] steps = [Initiate(), new SdoStep(new SdoReplay.Advance(99 * Ms)).Act(),
            new SdoStep(new SdoReplay.Advance(Ms), new SdoReplay.Wire(0x5AA, "8035220300000405")).Act(),
            new SdoStep(new SdoReplay.ReadDomain(0x2235, 3), new SdoReplay.Domain("ABCD")).Check()];
        for (int run = 0; run < 2; run++)
        {
            await ReplayRunner.RunAsync(CanOpenRules.SdoServer, "DL-INIT", "accept", Server, new[] { Initiate().Act() });
            await ReplayRunner.RunAsync(CanOpenRules.SdoServer, "P-IDLE.SERVER", "idle-100", Server, steps);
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
        SrdoStep[] valid = [normal, new SrdoStep(new Capture(2 * Ms, 0x102, 0xEE)).Act(),
            new SrdoStep(new PollAt(3 * Ms), pending, new Item(2 * Ms, 1, Valid, 2, 0x11, Contiguous),
                new Snapshot(3 * Ms, 1, Valid, 2 * Ms, true, 0x11, Contiguous), summary).Check()];
        SrdoStep[] expired = [normal, new SrdoStep(new Capture(11 * Ms, 0x102, 0xEE)).Act(),
            new SrdoStep(new PollAt(11 * Ms), pending, new Item(11 * Ms, 1, ValidationTimeExpired, null, null, Contiguous),
                new Item(11 * Ms, 1, OutOfOrder, 2, null, Contiguous),
                new Snapshot(11 * Ms, 1, OutOfOrder, null, false, null, Contiguous), summary).Check()];
        for (int run = 0; run < 2; run++)
        {
            await ReplayRunner.RunAsync(CanOpenRules.Srdo, "INV.MATCH", $"pair-{batch}", () => Monitor(batch), valid);
            await ReplayRunner.RunAsync(CanOpenRules.Srdo, "P-RACE.SRVT", $"expiry-{batch}", () => Monitor(batch), expired);
        }
    }

    [Fact]
    public void Register_Rejects_Duplicates_Incomplete_Metadata_And_Broken_Links()
    {
        var rule = CanOpenRules.SdoServer["DL-INIT"];
        Assert.Throws<ArgumentException>(() => new ReplayRegister("test", 0, [rule]));
        Assert.Throws<ArgumentException>(() => new ReplayRegister("test", 1, [rule, rule]));
        ReplayRule[] invalid = [rule with { Id = "" }, rule with { Specification = " " }, rule with { Edition = "" },
            rule with { Clause = "" }, rule with { Role = "" }, rule with { When = "" }, rule with { Act = "" },
            rule with { Expect = "" }, rule with { Alternatives = "" }, rule with { Srs = rule.Srs.Replace("003", "999") },
            rule with { Kind = (RuleKind)99 }, rule with { Excluded = " " }];
        foreach (var bad in invalid)
            Assert.Throws<ArgumentException>(() => new ReplayRegister("test", 1, [bad]));
        foreach (string scope in new[] { "", "Test", "a b", "a/b" }) // The scope names the published file.
            Assert.Throws<ArgumentException>(() => new ReplayRegister(scope, 1, [rule]));
        Assert.Equal(RuleKind.Normative, CanOpenRules.SdoServer["DL-INIT"].Kind);
        Assert.Equal(RuleKind.Policy, CanOpenRules.Srdo["P-RACE.SRVT"].Kind);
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
        SdoStep[] vector = [new(new SdoReplay.Advance(0)), new SdoStep(Initiate().Input, wrong).Act(),
            new SdoStep(new SdoReplay.ReadDomain(0x2235, 3)).Check()];
        using var scratch = new Scratch();
        Task Run(SdoStep[] steps) => ReplayRunner.RunAsync(CanOpenRules.SdoServer, "DL-INIT", "bad-ack", Server, steps, scratch.Log);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(vector));
        var failure = ReplayFailure<SdoReplay.Input, SdoReplay.Observation>.Load(Assert.Single(scratch.Saved));
        Assert.Equal(2, failure.OriginalStep);
        Assert.Equal(ReplayPhase.Act, Assert.Single(failure.Prefix).Phase);
        Assert.Equal(difference == "missing" ? 2 : 1, failure.Observation);
        Assert.Equal(difference == "expected" ? "expected 5AB 6035220300000000, got 5AA 6035220300000000" :
            $"{difference} 5AA 6035220300000000", failure.Difference);
        Assert.Equal(ack, Assert.Single(failure.Actual));
        Assert.Equal((ReplayEvidence.Failed, 2, failure.Observation, failure.Difference),
            (scratch.Last.Outcome, scratch.Last.Step, scratch.Last.Observation, scratch.Last.Difference));
        var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(failure.Prefix));
        Assert.Contains(failure.Difference, repeated.Message);
    }

    [Fact]
    public async Task Reordered_Observer_Events_Preserve_The_Necessary_Captures()
    {
        SrdoStep[] wrong = [new(new Capture(Ms, 0x101, 0x11)), new SrdoStep(new Capture(2 * Ms, 0x102, 0xEE)).Act(),
            new SrdoStep(new PollAt(3 * Ms), new Item(2 * Ms, 1, Valid, 2, 0x11, Contiguous),
                new Item(Ms, 1, WaitingForInverted, 1, null, Contiguous),
                new Snapshot(3 * Ms, 1, Valid, 2 * Ms, true, 0x11, Contiguous), new Summary(0, 0, Contiguous)).Check()];
        using var scratch = new Scratch();
        Task Run(SrdoStep[] steps) => ReplayRunner.RunAsync(CanOpenRules.Srdo, "INV.MATCH", "reversed-1",
            () => Monitor(1), steps, scratch.Log);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(wrong));
        var failure = ReplayFailure<Input, Observation>.Load(Assert.Single(scratch.Saved));
        Assert.Equal(3, failure.Prefix.Length);
        Assert.Equal(1, failure.Observation);
        Assert.Equal(WaitingForInverted, Assert.IsType<Item>(failure.Actual[0]).Status);
        var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(failure.Prefix));
        Assert.Contains(failure.Difference, repeated.Message);
    }

    // Runner behaviour that no healthy adapter shows. The rule is a stand-in with real metadata.
    private static readonly ReplayRegister Probes = new("test.probe", 1, [CanOpenRules.SdoServer["DL-INIT"] with { Id = "PROBE" }]);

    private sealed class Probe(Func<int, CancellationToken, Task<int[]>> apply, Action? dispose = null) : IReplayAdapter<int, int>
    {
        public Task<int[]> ApplyAsync(int input, CancellationToken stop) => apply(input, stop);

        public void Dispose() => dispose?.Invoke();
    }

    private static Task Run(string vector, Func<Probe> create, Scratch scratch, params Step[] steps) =>
        ReplayRunner.RunAsync(Probes, "PROBE", vector, create, steps, scratch.Log, TimeSpan.FromMilliseconds(100));

    private static Probe Echo() => new((x, _) => Task.FromResult(new[] { x }));

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Watchdog_Waits_For_A_Cancelled_Adapter_To_Unwind()
    {
        var cancelled = Signal();
        var release = Signal();
        int disposed = 0;
        using var scratch = new Scratch();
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
        }, () => Volatile.Write(ref disposed, 1)), scratch, new Step(1).Act());

        await cancelled.Task.WithTimeoutAsync(SdoReplay.Guard);
        Assert.False(run.IsCompleted);
        release.SetResult(true);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => run);
        Assert.Equal("PROBE/stalled: watchdog at step 1.", error.Message);
        Assert.Equal(1, Volatile.Read(ref disposed));
        Assert.Equal((ReplayEvidence.Error, 1, "watchdog"), (scratch.Last.Outcome, scratch.Last.Step, scratch.Last.Difference));
    }

    // Costs the unwind budget once: the adapter returns only after the runner has given up on it.
    [Fact]
    public async Task Watchdog_Names_An_Adapter_That_Ignores_Cancellation_And_Leaves_Its_Token_Usable()
    {
        var release = Signal();
        var late = Signal();
        using var scratch = new Scratch();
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
        }), scratch, new Step(1).Act()));

        Assert.EndsWith("still running.", error.Message);
        release.SetResult(true);
        Assert.True(await late.Task.WithTimeoutAsync(SdoReplay.Guard));
    }

    [Fact]
    public async Task Disposal_Failure_Yields_To_A_Step_Difference_And_Fails_A_Matching_Replay()
    {
        Probe Transmitting() => new((x, _) => Task.FromResult(new[] { x }), () => throw new InvalidDataException("transmitted"));
        using var scratch = new Scratch();
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Run("dispose", Transmitting, scratch, new Step(1, 2).Act()));
        Assert.StartsWith("PROBE/dispose step 1, observation 1: expected 2, got 1.", mismatch.Message);
        string file = Assert.Single(scratch.Saved);
        Assert.StartsWith("test.probe.v1.PROBE_dispose.", Path.GetFileName(file));
        Assert.EndsWith(file, mismatch.Message);

        var matching = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Run("dispose", Transmitting, scratch, new Step(1, 1).Act()));
        Assert.Equal("PROBE/dispose step 1: transmitted", matching.Message);
        Assert.IsType<InvalidDataException>(matching.InnerException);
        Assert.Equal(file, Assert.Single(scratch.Saved));
        Assert.Equal((ReplayEvidence.Error, 1, "transmitted"), (scratch.Last.Outcome, scratch.Last.Step, scratch.Last.Difference));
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
        using var scratch = new Scratch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("order", Ordered, scratch,
            new Step(1, 1), new Step(2, 2), new Step(5, 5), new Step(9, 9).Act()));
        var failure = ReplayFailure<int, int>.Load(Assert.Single(scratch.Saved));
        Assert.Equal([1, 2, 9], failure.Prefix.Select(step => step.Input));
        Assert.Equal(4, failure.OriginalStep);
        Assert.Equal("expected 9, got 7", failure.Difference);

        // 1 can go only once 2 has gone, so the search starts over after each deletion.
        File.Delete(Assert.Single(scratch.Saved));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("restart", Ordered, scratch,
            new Step(1, 1), new Step(2, 2), new Step(5, 6).Act()));
        failure = ReplayFailure<int, int>.Load(Assert.Single(scratch.Saved));
        Assert.Equal(5, Assert.Single(failure.Prefix).Input);
        Assert.Equal(3, failure.OriginalStep);
    }

    [Fact]
    public async Task Reduction_Keeps_The_Action_So_The_Reduced_Vector_Is_Still_Evidence()
    {
        using var scratch = new Scratch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("keep", Echo, scratch,
            new Step(1, 1), new Step(2, 2).Act(), new Step(3, 4).Check()));
        var failure = ReplayFailure<int, int>.Load(Assert.Single(scratch.Saved));
        Assert.Equal([(2, ReplayPhase.Act), (3, ReplayPhase.Expect)], failure.Prefix.Select(step => (step.Input, step.Phase)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("keep", Echo, scratch, failure.Prefix));
        Assert.Equal((ReplayEvidence.Failed, 2), (scratch.Last.Outcome, scratch.Last.Step));
    }

    // #700: a vector is evidence for its rule only once the action has been applied and compared.
    [Fact]
    public async Task Evidence_Tells_Exercised_Rules_From_Unestablished_Preconditions()
    {
        using var scratch = new Scratch();
        await Run("pass", Echo, scratch, new Step(1, 1), new Step(2, 2).Act(), new Step(3, 3).Check());
        var passed = scratch.Last;
        Assert.Equal(new ReplayEvidence("test.probe", 1, "PROBE", "pass", ReplayEvidence.Passed, 1, 1, 1, null, null, null,
            passed.Runtime), passed);
        Assert.False(string.IsNullOrWhiteSpace(passed.Runtime));

        // A wrong implementation still exercises the rule: at the action, or at a later check.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("act", Echo, scratch, new Step(1, 1), new Step(2, 9).Act()));
        Assert.Equal((ReplayEvidence.Failed, 2, 1, "expected 9, got 2"),
            (scratch.Last.Outcome, scratch.Last.Step, scratch.Last.Observation, scratch.Last.Difference));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Run("check", Echo, scratch, new Step(1, 1).Act(), new Step(2, 9).Check()));
        Assert.Equal((ReplayEvidence.Failed, 2), (scratch.Last.Outcome, scratch.Last.Step));

        // A difference before the action, or a vector without one, establishes nothing.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("early", Echo, scratch, new Step(1, 9), new Step(2, 2).Act()));
        Assert.Equal((ReplayEvidence.Unestablished, 1), (scratch.Last.Outcome, scratch.Last.Step));
        await Run("untagged", Echo, scratch, new Step(1, 1), new Step(2, 2));
        Assert.Equal((ReplayEvidence.Unestablished, null), (scratch.Last.Outcome, scratch.Last.Step));

        Assert.Equal(["pass", "act", "check", "early", "untagged"], scratch.Log.Evidence().Select(e => e.Vector));
    }

    // #784: a step may leave the order of its observations open. Everything else stays expected.
    private static Probe Says(params int[] observations) => new((_, _) => Task.FromResult(observations));

    [Fact]
    public async Task A_Step_In_Any_Order_Takes_Its_Observations_In_Whatever_Order_They_Come()
    {
        using var scratch = new Scratch();
        await Run("swapped", () => Says(2, 1, 2), scratch, new Step(0, 1, 2, 2).InAnyOrder().Act());
        await Run("as-listed", () => Says(1, 2, 2), scratch, new Step(0, 1, 2, 2).InAnyOrder().Act());
        Assert.All(scratch.Log.Evidence(), evidence => Assert.Equal(ReplayEvidence.Passed, evidence.Outcome));
        Assert.Empty(scratch.Saved);

        // Without the mark the same observations are a difference, as before.
        var strict = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("strict", () => Says(2, 1, 2), scratch, new Step(0, 1, 2, 2).Act()));
        Assert.Contains("observation 1: expected 1, got 2", strict.Message);
    }

    [Theory]
    [InlineData("one-too-few", new[] { 2, 1 }, 3, "missing 2")]
    [InlineData("none", new int[0], 1, "missing 1")]
    [InlineData("one-too-many", new[] { 2, 1, 2, 2 }, 4, "unexpected 2")]
    [InlineData("another", new[] { 2, 3, 1 }, 2, "unexpected 3")]
    [InlineData("the-wrong-one-twice", new[] { 1, 1, 2 }, 2, "unexpected 1")]
    public async Task A_Step_In_Any_Order_Still_Expects_Each_Observation_As_Often_As_Listed(string vector, int[] said, int at, string difference)
    {
        using var scratch = new Scratch();
        Task Replay(Step[] steps) => Run(vector, () => Says(said), scratch, steps);
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Replay([new Step(0, 1, 2, 2).InAnyOrder().Act()]));
        Assert.Contains($"observation {at}: {difference}", thrown.Message);
        Assert.Equal((ReplayEvidence.Failed, at, difference), (scratch.Last.Outcome, scratch.Last.Observation, scratch.Last.Difference));

        // The saved failure carries the mark, so the replay from the file differs in the same place.
        var failure = ReplayFailure<int, int>.Load(Assert.Single(scratch.Saved));
        Assert.True(Assert.Single(failure.Prefix).AnyOrder);
        Assert.Equal(ReplayPhase.Act, failure.Prefix[0].Phase);
        var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => Replay(failure.Prefix));
        Assert.Contains($"observation {at}: {difference}", repeated.Message);
    }

    [Fact]
    public async Task A_Step_With_Fewer_Than_Two_Observations_Has_No_Order_To_Leave_Open()
    {
        using var scratch = new Scratch();
        await Assert.ThrowsAsync<ArgumentException>(() => Run("one", Echo, scratch, new Step(1, 1).InAnyOrder().Act()));
        await Assert.ThrowsAsync<ArgumentException>(() => Run("none", Echo, scratch, new Step(1).InAnyOrder().Act()));
        Assert.Empty(scratch.Log.Evidence());
    }

    [Fact]
    public async Task Phases_Run_From_Precondition_Through_Action_To_Checks()
    {
        using var scratch = new Scratch();
        await Assert.ThrowsAsync<ArgumentException>(() => Run("order", Echo, scratch, new Step(1, 1).Act(), new Step(2, 2)));
        await Assert.ThrowsAsync<ArgumentException>(() => Run("order", Echo, scratch, new Step(1, 1).Check(), new Step(2, 2).Act()));
        Assert.Empty(scratch.Log.Evidence());
    }

    [Fact]
    public async Task Excluded_Rules_Are_Published_With_Their_Reason_And_Take_No_Vectors()
    {
        var rule = CanOpenRules.SdoServer["DL-INIT"];
        var register = new ReplayRegister("test.excluded", 3,
            [rule, rule with { Id = "P-LATER", Kind = RuleKind.Policy, Excluded = "Not implemented." }]);
        using var scratch = new Scratch();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => ReplayRunner.RunAsync(register, "P-LATER", "v",
            Echo, [new Step(1, 1).Act()], scratch.Log));
        Assert.Equal("P-LATER is excluded from test.excluded: Not implemented.", error.Message);
        Assert.Empty(scratch.Log.Evidence());

        string file = scratch.Log.Publish(register);
        Assert.Equal("register.test.excluded.json", Path.GetFileName(file));
        string json = File.ReadAllText(file);
        Assert.StartsWith("{\"scope\":\"test.excluded\",\"version\":3,\"rules\":[{\"id\":\"DL-INIT\",\"kind\":\"Normative\",", json);
        Assert.Contains("\"srs\":\"FR-CO-003\",\"excluded\":null},{\"id\":\"P-LATER\",\"kind\":\"Policy\",", json);
        Assert.EndsWith("\"excluded\":\"Not implemented.\"}]}\n", json);
    }

    private static class Twice
    {
        internal static readonly ReplayRegister First = new("test.twice", 1, []);
        internal static readonly ReplayRegister Second = new("test.twice", 2, []);
    }

    // The denominator: found by reflection, so it does not depend on any vector being discovered or run.
    [Fact]
    public async Task Uploaded_Log_Holds_Every_Catalogued_Register_And_The_Evidence_Of_Default_Runs()
    {
        Assert.Contains(CanOpenRules.SdoServer, ReplayCatalog.Registers);
        Assert.Contains(CanOpenRules.Srdo, ReplayCatalog.Registers);
        Assert.Equal(Probes, Assert.Single(ReplayCatalog.In(typeof(ReplayContractTests))));
        Assert.Throws<InvalidOperationException>(() => ReplayCatalog.In(typeof(Twice)));

        var log = ReplayLog.Shared;
        Assert.Equal(ReplayPaths.Under(ReplayPaths.Repository(), "artifacts", "test-results", "replay"), log.Folder);
        foreach (var register in ReplayCatalog.Registers)
        {
            string json = File.ReadAllText(ReplayPaths.Under(log.Folder, $"register.{register.Scope}.json"));
            Assert.All(register.Rules, rule => Assert.Contains($"\"id\":\"{rule.Id}\"", json));
        }

        await ReplayRunner.RunAsync(CanOpenRules.SdoServer, "DL-INIT", "uploaded", Server, [Initiate().Act()]);
        Assert.Contains(log.Evidence(), e => (e.Scope, e.Version, e.Rule, e.Vector, e.Outcome, e.When, e.Act, e.Expect) ==
            ("cia301.sdo.server", CanOpenRules.SdoServer.Version, "DL-INIT", "uploaded", ReplayEvidence.Passed, 0, 1, 0));
    }
}
