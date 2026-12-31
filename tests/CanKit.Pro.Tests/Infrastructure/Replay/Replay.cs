using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Pro.Tests.Infrastructure.Replay;

// The adapter owns synchronization. It never sees the oracle or the expected count.
internal interface IReplayAdapter<TInput, TObservation> : IDisposable
{
    Task<TObservation[]> ApplyAsync(TInput input, CancellationToken stop);
}

// What a step contributes as evidence for the rule its vector names (#700).
internal enum ReplayPhase { When, Act, Expect }

[DataContract]
internal sealed record ReplayStep<TInput, TObservation>(
    [property: DataMember] TInput Input, [property: DataMember] params TObservation[] Expected)
{
    // Steps establish the precondition unless marked. Every step is compared, whatever its phase.
    [DataMember]
    internal ReplayPhase Phase { get; init; }

    internal ReplayStep<TInput, TObservation> Act() => this with { Phase = ReplayPhase.Act };

    internal ReplayStep<TInput, TObservation> Check() => this with { Phase = ReplayPhase.Expect };

    // The observations of the step in any order, each as often as it is listed. For a step whose
    // observations are of kinds the device under test does not order among themselves: two frames
    // that leave on different paths, say. What is ordered stays in a step of its own (#784).
    [DataMember]
    internal bool AnyOrder { get; init; }

    internal ReplayStep<TInput, TObservation> InAnyOrder() => this with { AnyOrder = true };
}

[DataContract]
internal sealed record ReplayFailure<TInput, TObservation>(
    [property: DataMember] string Scope, [property: DataMember] int Version,
    [property: DataMember] string Rule, [property: DataMember] string Vector,
    [property: DataMember] ReplayStep<TInput, TObservation>[] Prefix,
    [property: DataMember] int OriginalStep, [property: DataMember] int Observation, [property: DataMember] string Difference,
    [property: DataMember] TObservation[] Actual)
{
    internal static ReplayFailure<TInput, TObservation> Load(string file)
    {
        using var stream = File.OpenRead(file);
        return (ReplayFailure<TInput, TObservation>)new DataContractJsonSerializer(
            typeof(ReplayFailure<TInput, TObservation>)).ReadObject(stream)!;
    }
}

// Fixed segments below one root, joined as in PublicApiSurfaceTests.
internal static class ReplayPaths
{
    internal static string Under(string root, params string[] segments) =>
        string.Join(Path.DirectorySeparatorChar.ToString(), new[]
        {
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        }.Concat(segments));

    internal static string Repository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && directory.GetFiles("CanKit.Pro.sln").Length == 0)
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Cannot locate the repository root.");
    }
}

internal static class ReplayRunner
{
    // Where the observations of a step first differ from what it expects, counted from 1, and how.
    // Null when they agree.
    private static (int At, string Text)? Difference<TInput, TObservation>(ReplayStep<TInput, TObservation> step, TObservation[] actual)
    {
        var equal = EqualityComparer<TObservation>.Default;
        var expected = step.Expected;
        if (!step.AnyOrder)
        {
            int j = 0;
            while (j < expected.Length && j < actual.Length && equal.Equals(expected[j], actual[j])) j++;
            if (j == expected.Length && j == actual.Length) return null;
            return (j + 1, j == actual.Length ? $"missing {expected[j]}" :
                j == expected.Length ? $"unexpected {actual[j]}" : $"expected {expected[j]}, got {actual[j]}");
        }

        // Each observation takes one of the expected ones still open. The first that finds none is
        // the difference; if all found one, the first expected one left over is.
        var open = expected.ToList();
        for (int j = 0; j < actual.Length; j++)
        {
            int partner = open.FindIndex(candidate => equal.Equals(candidate, actual[j]));
            if (partner < 0) return (j + 1, $"unexpected {actual[j]}");
            open.RemoveAt(partner);
        }
        return open.Count == 0 ? null : (actual.Length + 1, $"missing {open[0]}");
    }

    // How long a cancelled adapter may take to unwind. A hang guard like the watchdog, it asserts nothing about time.
    private static readonly TimeSpan Unwind = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync<TInput, TObservation>(ReplayRegister register, string rule, string vector,
        Func<IReplayAdapter<TInput, TObservation>> create, ReplayStep<TInput, TObservation>[] steps,
        ReplayLog? log = null, TimeSpan? watchdog = null)
    {
        if (register[rule].Excluded is { } reason)
            throw new ArgumentException($"{rule} is excluded from {register.Scope}: {reason}");
        if (string.IsNullOrWhiteSpace(vector) || steps.Length == 0) throw new ArgumentException("Empty replay.");
        if (steps.Zip(steps.Skip(1), (earlier, later) => earlier.Phase > later.Phase).Any(backwards => backwards))
            throw new ArgumentException("Expected the precondition steps, then the action, then the checks.");
        if (steps.Any(s => s.AnyOrder && s.Expected.Length < 2))
            throw new ArgumentException("A step with fewer than two observations has no order to leave open.");
        log ??= ReplayLog.Shared;

        // A vector exercises its rule once the action has been applied and compared. A difference
        // before that only shows that the precondition was never established.
        int act = Array.FindIndex(steps, s => s.Phase == ReplayPhase.Act);
        void Record(string outcome, int? at, int? observation, string? difference) => log.Record(new ReplayEvidence(
            register.Scope, register.Version, rule, vector, outcome, steps.Count(s => s.Phase == ReplayPhase.When),
            steps.Count(s => s.Phase == ReplayPhase.Act), steps.Count(s => s.Phase == ReplayPhase.Expect),
            at, observation, difference, RuntimeInformation.FrameworkDescription));

        // Released by the worker's continuation below, never before the adapter has let go of the token.
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        int step = 0;
        ReplayFailure<TInput, TObservation>? best = null;

        async Task<ReplayFailure<TInput, TObservation>?> Execute(ReplayStep<TInput, TObservation>[] script)
        {
            ReplayFailure<TInput, TObservation>? failure = null;
            try
            {
                using var adapter = create();
                for (int i = 0; i < script.Length && failure == null; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Volatile.Write(ref step, i + 1);
                    var actual = await adapter.ApplyAsync(script[i].Input, token);
                    if (Difference(script[i], actual) is not { } found) continue;
                    failure = new ReplayFailure<TInput, TObservation>(register.Scope, register.Version, rule, vector,
                        script.Take(i + 1).ToArray(), i + 1, found.At, found.Text, actual);
                }
            }
            catch (Exception) when (failure != null)
            {
                // Only disposal runs once a difference is found. An adapter may assert there,
                // and that must not replace the earlier step difference.
            }
            return failure;
        }

        // Re-run from clean state. Keep the failing action and the same first difference.
        // Restart after each deletion, since a previously necessary step may now be redundant.
        async Task ReplayAndReduce()
        {
            var first = await Execute(steps);
            if (first == null) return;
            Volatile.Write(ref best, first);
            var prefix = first.Prefix;
            for (int i = 0; i < prefix.Length - 1; i++)
            {
                token.ThrowIfCancellationRequested();
                if (prefix[i].Phase == ReplayPhase.Act) continue; // Without its action a vector is no evidence.
                var candidate = prefix.Where((_, index) => index != i).ToArray();
                ReplayFailure<TInput, TObservation>? retry;
                try
                {
                    retry = await Execute(candidate);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    continue; // The adapter rejects this shorter script. It reproduces nothing.
                }
                if (retry == null || retry.Prefix.Length != candidate.Length ||
                    retry.Observation != first.Observation || !retry.Actual.SequenceEqual(first.Actual)) continue;
                prefix = candidate;
                Volatile.Write(ref best, first with { Prefix = prefix });
                i = -1;
            }
        }

        // Bound setup, synchronous Poll, disposal and reduction together. The worker owns the adapter.
        var worker = Task.Run(ReplayAndReduce, token);
        bool timedOut = await Task.WhenAny(worker, Task.Delay(watchdog ?? TimeSpan.FromSeconds(5), token)) != worker;
        stop.Cancel();
        // Let a cancelled adapter unwind before the next replay starts.
        var settled = worker.ContinueWith(done =>
        {
            stop.Dispose();
            return done.IsCanceled ? new OperationCanceledException("The replay was cancelled.") :
                done.Exception?.GetBaseException();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        bool running = !settled.IsCompleted && await Task.WhenAny(settled, Task.Delay(Unwind)) != settled;
        string id = $"{rule}/{vector}";
        var failure = Volatile.Read(ref best);
        if (failure == null)
        {
            int at = Volatile.Read(ref step);
            if (timedOut)
            {
                Record(ReplayEvidence.Error, at, null, "watchdog");
                throw new TimeoutException($"{id}: watchdog at step {at}" +
                    (running ? ". The adapter ignored cancellation and is still running." : "."));
            }
            if (await settled is Exception error)
            {
                Record(ReplayEvidence.Error, at, null, error.Message);
                throw new InvalidOperationException($"{id} step {at}: {error.Message}", error);
            }
            Record(act < 0 ? ReplayEvidence.Unestablished : ReplayEvidence.Passed, null, null, null);
            return;
        }
        // A timed-out reduction must never hide the original disagreement.
        Record(act >= 0 && failure.OriginalStep > act ? ReplayEvidence.Failed : ReplayEvidence.Unestablished,
            failure.OriginalStep, failure.Observation, failure.Difference);
        throw new InvalidOperationException($"{id} step {failure.OriginalStep}, observation " +
            $"{failure.Observation}: {failure.Difference}. Replay: {log.Save(failure)}");
    }
}
