using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CanKit.Pro.Tests.Infrastructure.Replay;

internal enum RuleKind { Normative, Policy }

internal sealed record ReplayRule(string Id, RuleKind Kind, string Specification, string Edition,
    string Clause, string Role, string When, string Act, string Expect, string Alternatives, string Srs);

// One immutable, bounded scope. Its membership is independent of vector discovery and results.
internal sealed class ReplayRegister
{
    private readonly Dictionary<string, ReplayRule> _rules = new(StringComparer.Ordinal);

    internal string Scope { get; }
    internal int Version { get; }
    internal IEnumerable<ReplayRule> Rules => _rules.Values;
    internal ReplayRule this[string id] => _rules[id];

    internal ReplayRegister(string scope, int version, IEnumerable<ReplayRule> rules)
    {
        if (string.IsNullOrWhiteSpace(scope) || version < 1)
            throw new ArgumentException("Expected a scope and a positive register version.");
        Scope = scope;
        Version = version;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "CanKit.Pro.sln")))
            directory = directory.Parent;
        if (directory == null) throw new InvalidOperationException("Cannot locate the repository SRS.");
        string file = Path.Combine(directory.FullName, "docs", "requirements", "SRS-CanKit.Pro-en.md");
        var ids = new HashSet<string>(File.ReadLines(file)
            .Where(line => line.StartsWith("| FR-", StringComparison.Ordinal) || line.StartsWith("| NFR-", StringComparison.Ordinal))
            .Select(line => line.Split('|')[1].Trim()).Where(id => !id.Contains("..")), StringComparer.Ordinal);

        foreach (var r in rules)
        {
            string[] fields = [r.Id, r.Specification, r.Edition, r.Clause, r.Role, r.When, r.Act, r.Expect, r.Alternatives, r.Srs];
            if (fields.Any(s => string.IsNullOrWhiteSpace(s) || s != s.Trim()) ||
                r.Kind is not (RuleKind.Normative or RuleKind.Policy) || !ids.Contains(r.Srs))
                throw new ArgumentException($"Incomplete rule or unknown SRS reference: {r.Id} ({r.Srs}).");
            _rules.Add(r.Id, r);
        }
    }
}
