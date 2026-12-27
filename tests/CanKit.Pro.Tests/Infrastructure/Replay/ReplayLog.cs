using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace CanKit.Pro.Tests.Infrastructure.Replay;

// One line per replayed vector, read by eng/spec-coverage.py. The outcome says how far the vector
// got as evidence: passed and failed vectors exercised their rule, the other two did not.
[DataContract]
internal sealed record ReplayEvidence(
    [property: DataMember(Name = "scope", Order = 0)] string Scope,
    [property: DataMember(Name = "version", Order = 1)] int Version,
    [property: DataMember(Name = "rule", Order = 2)] string Rule,
    [property: DataMember(Name = "vector", Order = 3)] string Vector,
    [property: DataMember(Name = "outcome", Order = 4)] string Outcome,
    [property: DataMember(Name = "when", Order = 5)] int When,
    [property: DataMember(Name = "act", Order = 6)] int Act,
    [property: DataMember(Name = "expect", Order = 7)] int Expect,
    [property: DataMember(Name = "step", Order = 8)] int? Step,
    [property: DataMember(Name = "observation", Order = 9)] int? Observation,
    [property: DataMember(Name = "difference", Order = 10)] string? Difference,
    [property: DataMember(Name = "runtime", Order = 11)] string Runtime)
{
    internal const string Passed = "passed";
    internal const string Failed = "failed";
    internal const string Unestablished = "unestablished"; // Never reached its action, or has none.
    internal const string Error = "error"; // Watchdog or adapter exception.
}

[DataContract]
internal sealed record PublishedRule(
    [property: DataMember(Name = "id", Order = 0)] string Id,
    [property: DataMember(Name = "kind", Order = 1)] string Kind,
    [property: DataMember(Name = "specification", Order = 2)] string Specification,
    [property: DataMember(Name = "edition", Order = 3)] string Edition,
    [property: DataMember(Name = "clause", Order = 4)] string Clause,
    [property: DataMember(Name = "role", Order = 5)] string Role,
    [property: DataMember(Name = "when", Order = 6)] string When,
    [property: DataMember(Name = "act", Order = 7)] string Act,
    [property: DataMember(Name = "expect", Order = 8)] string Expect,
    [property: DataMember(Name = "alternatives", Order = 9)] string Alternatives,
    [property: DataMember(Name = "srs", Order = 10)] string Srs,
    [property: DataMember(Name = "excluded", Order = 11)] string? Excluded);

[DataContract]
internal sealed record PublishedRegister(
    [property: DataMember(Name = "scope", Order = 0)] string Scope,
    [property: DataMember(Name = "version", Order = 1)] int Version,
    [property: DataMember(Name = "rules", Order = 2)] PublishedRule[] Rules);

// Marks a class whose static ReplayRegister fields are published as coverage denominators.
[AttributeUsage(AttributeTargets.Class)]
internal sealed class ReplayCatalogAttribute : Attribute;

internal static class ReplayCatalog
{
    // Found by reflection, so a register counts whether or not any vector names it.
    internal static ReplayRegister[] Registers => In(typeof(ReplayCatalog).Assembly.GetTypes()
        .Where(type => type.IsDefined(typeof(ReplayCatalogAttribute), false)).ToArray());

    internal static ReplayRegister[] In(params Type[] types)
    {
        var registers = types
            .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(field => field.FieldType == typeof(ReplayRegister))
            .Select(field => (ReplayRegister)field.GetValue(null)!)
            .OrderBy(register => register.Scope, StringComparer.Ordinal).ToArray();
        var twice = registers.GroupBy(register => register.Scope, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (twice != null) throw new InvalidOperationException($"Two catalogued registers share the scope {twice.Key}.");
        return registers;
    }
}

// Where replays leave what the coverage report reads: every catalogued register, one evidence
// line per run and, on a disagreement, the reduced vector.
internal sealed class ReplayLog
{
    private static readonly object Gate = new();

    // CI uploads artifacts/test-results from every leg, also when a test has failed. Files of an
    // earlier local run stay there: delete the folder before reading a local report.
    private static readonly Lazy<ReplayLog> Uploaded = new(() =>
    {
        var log = new ReplayLog(ReplayPaths.Under(ReplayPaths.Repository(), "artifacts", "test-results", "replay"));
        foreach (var register in ReplayCatalog.Registers) log.Publish(register);
        return log;
    });

    internal static ReplayLog Shared => Uploaded.Value;

    internal string Folder { get; }

    internal ReplayLog(string folder) => Folder = folder;

    private string EvidenceFile
    {
        get
        {
            using var process = Process.GetCurrentProcess();
            return ReplayPaths.Under(Folder, $"evidence.{process.Id}.jsonl");
        }
    }

    internal void Record(ReplayEvidence evidence)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            File.AppendAllText(EvidenceFile, Json(evidence) + "\n");
        }
    }

    // What this process has recorded here so far.
    internal ReplayEvidence[] Evidence()
    {
        lock (Gate)
        {
            if (!File.Exists(EvidenceFile)) return [];
            var serializer = new DataContractJsonSerializer(typeof(ReplayEvidence));
            return File.ReadAllLines(EvidenceFile).Select(line =>
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line));
                return (ReplayEvidence)serializer.ReadObject(stream)!;
            }).ToArray();
        }
    }

    internal string Publish(ReplayRegister register)
    {
        var published = new PublishedRegister(register.Scope, register.Version, register.Rules.Select(r =>
            new PublishedRule(r.Id, r.Kind.ToString(), r.Specification, r.Edition, r.Clause, r.Role, r.When, r.Act,
                r.Expect, r.Alternatives, r.Srs, r.Excluded)).ToArray());
        string file = ReplayPaths.Under(Folder, $"register.{register.Scope}.json");
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(file, Json(published) + "\n");
        }
        return file;
    }

    internal string Save<TInput, TObservation>(ReplayFailure<TInput, TObservation> failure)
    {
        string name = new string($"{failure.Scope}.v{failure.Version}.{failure.Rule}/{failure.Vector}".Select(c =>
            char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_').ToArray());
        string file = ReplayPaths.Under(Folder, $"{name}.{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(Folder);
        File.WriteAllText(file, Json(failure));
        return file;
    }

    private static string Json<T>(T value)
    {
        using var stream = new MemoryStream();
        new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
