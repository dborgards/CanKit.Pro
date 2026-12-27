using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

[DataContract]
internal sealed record ReplayStep<TInput, TObservation>(
    [property: DataMember] TInput Input, [property: DataMember] params TObservation[] Expected);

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
    // CI uploads artifacts/test-results from every leg, also when a test has failed.
    internal static string Failures => Under(Repository(), "artifacts", "test-results", "replay");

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
    // How long a cancelled adapter may take to unwind. A hang guard like the watchdog, it asserts nothing about time.
    private static readonly TimeSpan Unwind = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync<TInput, TObservation>(ReplayRegister register, string rule, string vector,
        Func<IReplayAdapter<TInput, TObservation>> create, ReplayStep<TInput, TObservation>[] steps,
        string? failureDirectory = null, TimeSpan? watchdog = null)
    {
        _ = register[rule];
        if (string.IsNullOrWhiteSpace(vector) || steps.Length == 0) throw new ArgumentException("Empty replay.");

        // Released by the worker's continuation below, never before the adapter has let go of the token.
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        int step = 0;
        ReplayFailure<TInput, TObservation>? best = null;

        async Task<ReplayFailure<TInput, TObservation>?> Execute(ReplayStep<TInput, TObservation>[] script)
        {
            var adapter = create();
            ReplayFailure<TInput, TObservation>? failure = null;
            try
            {
                for (int i = 0; i < script.Length && failure == null; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Volatile.Write(ref step, i + 1);
                    var actual = await adapter.ApplyAsync(script[i].Input, token);
                    var expected = script[i].Expected;
                    int j = 0;
                    while (j < expected.Length && j < actual.Length &&
                        EqualityComparer<TObservation>.Default.Equals(expected[j], actual[j])) j++;
                    if (j == expected.Length && j == actual.Length) continue;

                    string difference = j == actual.Length ? $"missing {expected[j]}" :
                        j == expected.Length ? $"unexpected {actual[j]}" : $"expected {expected[j]}, got {actual[j]}";
                    failure = new ReplayFailure<TInput, TObservation>(register.Scope, register.Version, rule, vector,
                        script.Take(i + 1).ToArray(), i + 1, j + 1, difference, actual);
                }
            }
            finally
            {
                try
                {
                    adapter.Dispose();
                }
                catch (Exception) when (failure != null)
                {
                    // An adapter may assert on disposal. That must not replace an earlier step difference.
                }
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
            if (timedOut)
                throw new TimeoutException($"{id}: watchdog at step {Volatile.Read(ref step)}" +
                    (running ? ". The adapter ignored cancellation and is still running." : "."));
            if (await settled is Exception error)
                throw new InvalidOperationException($"{id} step {Volatile.Read(ref step)}: {error.Message}", error);
            return;
        }
        // A timed-out reduction must never hide the original disagreement.
        string folder = failureDirectory ?? ReplayPaths.Failures;
        Directory.CreateDirectory(folder);
        string name = new string($"{register.Scope}.v{register.Version}.{id}".Select(c =>
            char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_').ToArray());
        string file = ReplayPaths.Under(folder, $"{name}.{Guid.NewGuid():N}.json");
        using (var stream = File.Create(file))
            new DataContractJsonSerializer(failure.GetType()).WriteObject(stream, failure);
        throw new InvalidOperationException($"{id} step {failure.OriginalStep}, observation " +
            $"{failure.Observation}: {failure.Difference}. Replay: {file}");
    }
}
