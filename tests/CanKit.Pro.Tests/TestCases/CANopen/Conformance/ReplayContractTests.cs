using System;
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
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Task Run(SdoStep[] steps) => ReplayRunner.RunAsync(CanOpenRules.Sdo, "DL-INIT", "bad-ack", Server, steps, directory);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(vector));
            var failure = ReplayFailure<SdoReplay.Input, SdoReplay.Observation>.Load(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal(2, failure.OriginalStep);
            Assert.Single(failure.Prefix);
            Assert.Equal(difference == "missing" ? 2 : 1, failure.Observation);
            Assert.StartsWith(difference, failure.Difference);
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
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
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

    private sealed class Stalled : IReplayAdapter<int, int>
    {
        public async Task<int[]> ApplyAsync(int input, CancellationToken stop)
        {
            await Task.Delay(Timeout.Infinite, stop);
            return [];
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task Watchdog_Bounds_A_Stalled_Adapter() =>
        await Assert.ThrowsAsync<TimeoutException>(() => ReplayRunner.RunAsync(CanOpenRules.Sdo, "DL-INIT",
            "stalled", () => new Stalled(), new[] { new ReplayStep<int, int>(1) }, watchdog: TimeSpan.FromMilliseconds(100)));
}
