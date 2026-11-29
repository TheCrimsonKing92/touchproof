using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairFindingRetirementPolicy
{
    private const string PartitionVerdict = "acceptance:partition-verdict";
    private const string PartitionAggregate = "acceptance:partition-verdict-cache";

    internal static bool IsOlderFinding(SoloRepairFinding finding, string candidate) =>
        !string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(finding.Candidate) &&
        !SameRevision(finding.Candidate, candidate) && !string.IsNullOrWhiteSpace(finding.Identity) &&
        !string.IsNullOrWhiteSpace(finding.Attempt);

    internal static bool IsExactReplacement(SoloRepairFinding replacement, IReadOnlyList<SoloRepairFinding> active,
        GateReadyCandidateRevisionPair current)
    {
        SoloRepairFinding[] replacements = [replacement];
        return active.Any(finding => SoloBaselineRepairStore.HasExactReplacement(finding, replacements,
                current.BranchRevision ?? string.Empty, current.MainRevision ?? string.Empty));
    }

    internal static IReadOnlyList<SoloRepairFindingRetirement> Decide(GoalOperationJournalSummary journal,
        GateReadyCandidateRevisionPair current, IReadOnlyList<SoloRepairFinding> findings)
    {
        if (current.BranchRevision is not { } candidate) return [];

        var entries = journal.Entries;
        var attempts = entries.Select((entry, index) => (Entry: entry, Index: index))
            .Where(item => !string.IsNullOrWhiteSpace(item.Entry.PartitionAttemptId))
            .ToLookup(item => item.Entry.PartitionAttemptId!, StringComparer.Ordinal);
        var pending = findings.Where(finding => IsOlderFinding(finding, candidate) &&
                attempts.Contains(finding.Attempt) && !IsExactReplacement(finding, findings, current))
            .ToList();
        if (pending.Count == 0) return [];

        var gateOutcomes = ReadGateOutcomes(journal);
        var retirements = new List<SoloRepairFindingRetirement>();
        for (var index = entries.Count - 1; index >= 0 && pending.Count > 0; index--)
        {
            if (!gateOutcomes.TryGetValue(index, out var outcome)) continue;
            var entry = entries[index];
            if (entry.PartitionAttemptId is not { } attempt || !IsPassingGate(entry, outcome)) continue;
            var gateEntries = attempts[attempt];
            if (gateEntries.Count(item => item.Entry.Operation == PartitionAggregate) != 1) continue;

            var eligible = pending.Where(finding => attempts[finding.Attempt].Last().Index < index).ToArray();
            if (eligible.Length == 0) continue;

            var paths = gateEntries.Where(item => item.Index < index && item.Entry.Operation == PartitionVerdict &&
                    item.Entry.GoalId == entry.GoalId && item.Entry.HasCandidate(entry.BranchHeadSha, entry.MainHeadSha) &&
                    item.Entry.PartitionPairKey == entry.PartitionPairKey)
                .SelectMany(item => item.Entry.PartitionTestResultPaths ?? [])
                .Distinct(StringComparer.Ordinal);
            var passed = ReadPassedIdentities(paths);
            foreach (var finding in eligible.Where(finding => passed.Contains(finding.Identity)))
            {
                retirements.Add(new(finding, attempt));
                pending.Remove(finding);
            }
        }
        return retirements;
    }

    private static Dictionary<int, GoalOperationJournalEntry> ReadGateOutcomes(GoalOperationJournalSummary journal)
    {
        // Acceptance outcomes can carry the gate's start timestamp. Use append order to bind
        // an outcome to its aggregate and the strict reader's order to compare gate attempts.
        var appendOrder = ReadAppendOrder(journal);
        var outcomes = new Dictionary<int, GoalOperationJournalEntry>();
        GoalOperationJournalEntry? outcome = null;
        for (var position = appendOrder.Length - 1; position >= 0; position--)
        {
            var index = appendOrder[position];
            var entry = journal.Entries[index];
            if (entry.Operation == PartitionAggregate)
            {
                if (outcome is not null) outcomes.Add(index, outcome);
                outcome = null;
            }
            else if (SoloBaselineRepairCoordinator.IsNormalAcceptance(entry) || !string.IsNullOrWhiteSpace(entry.AcceptanceOutcome))
            {
                outcome = entry;
            }
        }
        return outcomes;
    }

    private static int[] ReadAppendOrder(GoalOperationJournalSummary journal)
    {
        try
        {
            var rows = ReadJournalPositions(journal.Path).ToArray();
            if (rows.Length < journal.Entries.Count && !journal.Path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                rows = ReadJournalPositions(journal.Path + ".gz").Concat(rows).ToArray();
            if (rows.Length != journal.Entries.Count) return [];

            var chronological = rows.Select((row, position) => (row.Key, row.At, Position: position))
                .OrderBy(row => row.At).ToArray();
            var appendOrder = new int[rows.Length];
            for (var index = 0; index < rows.Length; index++)
            {
                var row = chronological[index];
                var entry = journal.Entries[index];
                if (row.Key != entry.IdempotencyKey || row.At != entry.At) return [];
                appendOrder[row.Position] = index;
            }
            return appendOrder;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    private static IEnumerable<(string? Key, DateTimeOffset At)> ReadJournalPositions(string path)
    {
        var lines = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? ReadCompressedLines(path)
            : SharedJsonlFile.ReadLines(path);
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            yield return (row.GetProperty("idempotencyKey").GetString(), row.GetProperty("at").GetDateTimeOffset());
        }
    }

    private static IEnumerable<string> ReadCompressedLines(string path)
    {
        using var input = File.OpenRead(path);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        while (reader.ReadLine() is { } line) yield return line;
    }

    private static bool IsPassingGate(GoalOperationJournalEntry aggregate, GoalOperationJournalEntry outcome) =>
        aggregate.Status == GoalOperationStatus.Completed && aggregate.HasCandidatePair &&
        string.Equals(aggregate.PartitionVerdict, "GREEN", StringComparison.OrdinalIgnoreCase) &&
        outcome.HasCandidatePair && outcome.GoalId == aggregate.GoalId &&
        SameRevision(outcome.MainHeadSha!, aggregate.MainHeadSha!) &&
        MatchesVerifyingCommit(aggregate, outcome.BranchHeadSha!) &&
        (outcome.PartitionAttemptId is null || outcome.PartitionAttemptId == aggregate.PartitionAttemptId) &&
        SoloBaselineRepairCoordinator.IsPassingNormalAcceptance(outcome);

    private static bool MatchesVerifyingCommit(GoalOperationJournalEntry aggregate, string branchHead)
    {
        // The structured branch field on the aggregate holds a tree, while the outcome holds a commit.
        const string prefix = "verifying_commit_sha=";
        var tokens = aggregate.Detail?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var commits = tokens.Where(token => token.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        return commits.Length == 1 && SameRevision(commits[0][prefix.Length..], branchHead);
    }

    private static bool SameRevision(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> ReadPassedIdentities(IEnumerable<string> paths)
    {
        var passed = new HashSet<string>(StringComparer.Ordinal);
        var other = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var path in paths)
            {
                using var stream = File.OpenRead(path);
                var document = XDocument.Load(stream);
                var definitions = document.Descendants().Where(item => item.Name.LocalName == "UnitTest")
                    .ToDictionary(item => (string?)item.Attribute("id") ?? "", StringComparer.Ordinal);
                foreach (var result in document.Descendants().Where(item => item.Name.LocalName == "UnitTestResult"))
                {
                    definitions.TryGetValue((string?)result.Attribute("testId") ?? "", out var definition);
                    if (AcceptanceTrxTestIdentityResolver.Resolve(result, definition) is not { } identity) continue;
                    var identities = (string?)result.Attribute("outcome") == "Passed" ? passed : other;
                    identities.Add(identity);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException or ArgumentException or NotSupportedException)
        {
            return [];
        }
        passed.ExceptWith(other);
        return passed;
    }
}
