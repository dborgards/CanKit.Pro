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

internal static class ReplayRunner
{
    internal static async Task RunAsync<TInput, TObservation>(ReplayRegister register, string rule, string vector,
        Func<IReplayAdapter<TInput, TObservation>> create, ReplayStep<TInput, TObservation>[] steps,
        string? failureDirectory = null, TimeSpan? watchdog = null)
    {
        _ = register[rule];
        if (string.IsNullOrWhiteSpace(vector) || steps.Length == 0) throw new ArgumentException("Empty replay.");

        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        int step = 0;
        ReplayFailure<TInput, TObservation>? best = null;

        async Task<ReplayFailure<TInput, TObservation>?> Execute(ReplayStep<TInput, TObservation>[] script)
        {
            using var adapter = create();
            for (int i = 0; i < script.Length; i++)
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
                return new ReplayFailure<TInput, TObservation>(register.Scope, register.Version, rule, vector,
                    script.Take(i + 1).ToArray(), i + 1, j + 1, difference, actual);
            }
            return null;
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
                var retry = await Execute(candidate);
                if (retry == null || retry.Prefix.Length != candidate.Length ||
                    retry.Observation != first.Observation || !retry.Actual.SequenceEqual(first.Actual)) continue;
                prefix = candidate;
                Volatile.Write(ref best, first with { Prefix = prefix });
                i = -1;
            }
        }

        // Bound setup, synchronous Poll, disposal and reduction together. The worker owns the adapter.
        var limit = Task.Delay(watchdog ?? TimeSpan.FromSeconds(5), token);
        var worker = Task.Run(ReplayAndReduce, token);
        bool timedOut = await Task.WhenAny(worker, limit) != worker;
        stop.Cancel();
        var failure = Volatile.Read(ref best);
        if (failure == null)
        {
            if (timedOut) throw new TimeoutException($"{rule}/{vector}: watchdog at step {Volatile.Read(ref step)}.");
            await worker;
            return;
        }
        // A failed or timed-out reduction must never hide the original disagreement.
        var reductionError = worker.Exception;
        string folder = failureDirectory ?? Path.Combine(AppContext.BaseDirectory, "artifacts", "replay");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"{Guid.NewGuid():N}.json");
        using (var stream = File.Create(file))
            new DataContractJsonSerializer(failure.GetType()).WriteObject(stream, failure);
        throw new InvalidOperationException($"{rule}/{vector} step {failure.OriginalStep}, observation " +
            $"{failure.Observation}: {failure.Difference}. Replay: {file}", reductionError);
    }
}
