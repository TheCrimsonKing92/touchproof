using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CostGoalOutcomeBackScore
{
    private const string ProcessLaunches = "process-launches";
    private const string GateTestCpuSeconds = "gate-test-cpu-seconds";
    private const string BaselineUnavailable = "baseline-unavailable";
    private const string Marker = "back-scored";
    private const string ClassRescoreMarker = "class-rescored";
    private const string WholeGateReason = "whole-gate totals";
    private static readonly Regex Heading = new(@"^##[ \t]+([^\r\n]+)", RegexOptions.CultureInvariant);

    internal static bool HasEligibleLine(CostGoalOutcomeRecord record, bool classlessOnly = false) =>
        EligibleFinals(record).Any(result => !classlessOnly || record.Filing.Baselines[result.LineIndex].Line.Class is null);

    internal static CostGoalOutcomeRecord Recover(CostGoalOutcomeRecord record,
        IReadOnlyList<OutcomeGateObservation> gates, string? brief = null)
    {
        var eligible = EligibleFinals(record).ToArray();
        if (eligible.Length == 0) return record;

        var baselines = record.Filing.Baselines;
        var lines = eligible.Select(result => baselines[result.LineIndex].Line).ToArray();
        if (!string.IsNullOrWhiteSpace(brief) && lines.Any(line => line.Class is null) &&
            ClassNamedInBrief(brief, CandidateClasses(gates, record.Filing.FiledAt)) is { } inferred)
        {
            for (var i = 0; i < lines.Length; i++)
                if (lines[i].Class is null)
                    lines[i] = lines[i] with { Class = inferred };
        }

        var recomputed = CostGoalOutcomeMetric.BaselinesAt(lines, gates, record.Filing.FiledAt);
        var recovered = new Dictionary<int, CostGoalOutcomeBackScoreEntry>();
        for (var i = 0; i < eligible.Length; i++)
        {
            if (recomputed[i].Value is null) continue;
            var original = eligible[i];
            recovered.Add(original.LineIndex,
                new(original.LineIndex, original, baselines[original.LineIndex], recomputed[i], Marker));
        }

        if (recovered.Count == 0) return record;
        return record with
        {
            Filing = record.Filing with
            {
                Baselines = baselines.Select((baseline, index) =>
                    recovered.TryGetValue(index, out var entry) ? entry.Recomputed : baseline).ToArray()
            },
            FinalVerdicts = record.FinalVerdicts.Where(result => !recovered.ContainsKey(result.LineIndex)).ToArray(),
            EmittedLines = record.EmittedLines.Where(index => !recovered.ContainsKey(index)).ToArray(),
            PendingResults = record.PendingResults.Where(result => !recovered.ContainsKey(result.LineIndex)).ToArray(),
            BackScored = [.. record.BackScored, .. recovered.Values]
        };
    }

    internal static bool HasFinalWholeGateLine(CostGoalOutcomeRecord record) =>
        FinalWholeGateEntries(record).Any();

    internal static CostGoalOutcomeRecord RescoreOnClass(CostGoalOutcomeRecord record,
        IReadOnlyList<OutcomeGateObservation> gates, string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return record;
        var candidates = FinalWholeGateEntries(record).ToArray();
        if (candidates.Length == 0 ||
            ClassNamedInBrief(brief, CandidateClasses(gates, record.Filing.FiledAt)) is not { } inferred)
            return record;

        var baselines = record.Filing.Baselines;
        var lines = candidates.Select(entry => baselines[entry.LineIndex].Line with { Class = inferred }).ToArray();
        var recomputed = CostGoalOutcomeMetric.BaselinesAt(lines, gates, record.Filing.FiledAt);
        var rescored = new Dictionary<int, CostGoalOutcomeBackScoreEntry>();
        for (var i = 0; i < candidates.Length; i++)
        {
            if (recomputed[i].Value is null) continue;
            var prior = candidates[i];
            var index = prior.LineIndex;
            var final = record.FinalVerdicts.Single(result => result.LineIndex == index);
            rescored.Add(index, new(index, final, baselines[index], recomputed[i], ClassRescoreMarker, Prior: prior));
        }

        if (rescored.Count == 0) return record;
        return record with
        {
            Filing = record.Filing with
            {
                Baselines = baselines.Select((baseline, index) =>
                    rescored.TryGetValue(index, out var entry) ? entry.Recomputed : baseline).ToArray()
            },
            FinalVerdicts = record.FinalVerdicts.Where(result => !rescored.ContainsKey(result.LineIndex)).ToArray(),
            EmittedLines = record.EmittedLines.Where(index => !rescored.ContainsKey(index)).ToArray(),
            PendingResults = record.PendingResults.Where(result => !rescored.ContainsKey(result.LineIndex)).ToArray(),
            BackScored = record.BackScored.Select(entry => rescored.GetValueOrDefault(entry.LineIndex, entry)).ToArray()
        };
    }

    private static IEnumerable<CostGoalOutcomeBackScoreEntry> FinalWholeGateEntries(CostGoalOutcomeRecord record) =>
        record.BackScored.Where(entry =>
            entry is { Prior: null, Recomputed.Line: { Class: null, Name: ProcessLaunches or GateTestCpuSeconds },
                OriginalBaseline.Line.Class: null } &&
            record.Filing.Baselines[entry.LineIndex].Line is
                { Class: null, Name: ProcessLaunches or GateTestCpuSeconds } &&
            record.FinalVerdicts.Any(result => result.LineIndex == entry.LineIndex));

    internal static bool HasPendingWholeGateLine(CostGoalOutcomeRecord record) =>
        PendingWholeGateEntries(record).Any();

    internal static CostGoalOutcomeRecord Rescope(CostGoalOutcomeRecord record,
        IReadOnlyList<OutcomeGateObservation> gates, string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return record;
        var candidates = PendingWholeGateEntries(record).ToArray();
        if (candidates.Length == 0 ||
            ClassNamedInBrief(brief, CandidateClasses(gates, record.Filing.FiledAt)) is not { } inferred)
            return record;

        var baselines = record.Filing.Baselines;
        var lines = candidates.Select(entry => baselines[entry.LineIndex].Line with { Class = inferred }).ToArray();
        var recomputed = CostGoalOutcomeMetric.BaselinesAt(lines, gates, record.Filing.FiledAt);
        var rescoped = new Dictionary<int, CostGoalOutcomeBackScoreEntry>();
        for (var i = 0; i < candidates.Length; i++)
        {
            if (recomputed[i].Value is null) continue;
            var entry = candidates[i];
            rescoped.Add(entry.LineIndex, entry with { Recomputed = recomputed[i] });
        }

        if (rescoped.Count == 0) return record;
        return record with
        {
            Filing = record.Filing with
            {
                Baselines = baselines.Select((baseline, index) =>
                    rescoped.TryGetValue(index, out var entry) ? entry.Recomputed : baseline).ToArray()
            },
            PendingResults = record.PendingResults.Where(result => !rescoped.ContainsKey(result.LineIndex)).ToArray(),
            BackScored = record.BackScored.Select(entry => rescoped.GetValueOrDefault(entry.LineIndex, entry)).ToArray()
        };
    }

    private static IEnumerable<CostGoalOutcomeBackScoreEntry> PendingWholeGateEntries(CostGoalOutcomeRecord record) =>
        record.BackScored.Where(entry =>
            entry is { Replacement: null, Recomputed.Line.Class: null } &&
            record.Filing.Baselines[entry.LineIndex].Line is
                { Class: null, Name: ProcessLaunches or GateTestCpuSeconds } &&
            !record.FinalVerdicts.Any(result => result.LineIndex == entry.LineIndex));

    internal static string? ClassNamedInBrief(string? markdown, IReadOnlyCollection<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(markdown) || candidates.Count == 0) return null;

        var prose = new List<string>();
        var inOutcomeSection = false;
        foreach (var (text, _) in AuthorBriefDraftChecks.UnfencedLines(markdown))
        {
            var heading = Heading.Match(text);
            if (heading.Success)
                inOutcomeSection = heading.Groups[1].Value.Trim().Equals("Outcome metric",
                    StringComparison.OrdinalIgnoreCase);
            if (!inOutcomeSection) prose.Add(text);
        }

        string? match = null;
        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            if (candidate.Length == 0 || !prose.Any(line => ContainsClassName(line, candidate))) continue;
            if (match is not null) return null;
            match = candidate;
        }
        return match;
    }

    private static bool ContainsClassName(string text, string candidate)
    {
        var start = 0;
        while ((start = text.IndexOf(candidate, start, StringComparison.Ordinal)) >= 0)
        {
            var end = start + candidate.Length;
            if ((start == 0 || !IsIdentifierCharacter(text[start - 1])) &&
                (end == text.Length || !IsIdentifierCharacter(text[end])))
                return true;
            start++;
        }
        return false;
    }

    private static bool IsIdentifierCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';

    // A gate recorded before filing has finished writing its summaries, so its class set never changes.
    // The sweep re-asks for the same gates every tick; reading them once per process is exact.
    private static readonly ConcurrentDictionary<string, string[]> GateClasses = new(StringComparer.Ordinal);

    private static HashSet<string> CandidateClasses(IReadOnlyList<OutcomeGateObservation> gates, DateTimeOffset filedAt)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gate in gates.Where(gate => gate.RecordedAt < filedAt).DistinctBy(gate => gate.Id, StringComparer.Ordinal))
            candidates.UnionWith(GateClasses.GetOrAdd(gate.Id, ReadGateClasses));
        return candidates;
    }

    private static string[] ReadGateClasses(string gateId)
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in CostGoalLaunchSampleReader.Discover(gateId))
        {
            if (CostGoalLaunchSampleReader.ReadLines(file.Path) is not { } lines) continue;
            foreach (var line in lines)
            {
                if (line.StartsWith(CostGoalLaunchSampleReader.ClassMarker, StringComparison.Ordinal) &&
                    CostGoalLaunchSampleReader.TryParseClass(line, out var launch))
                    classes.Add(string.Intern(launch.Class));
                else if (line.StartsWith(CostGoalCpuSampleReader.ClassMarker, StringComparison.Ordinal) &&
                    CostGoalCpuSampleReader.TryParse(line, out var cpu))
                    classes.Add(string.Intern(cpu.Class));
            }
        }
        return [.. classes];
    }

    internal static CostGoalOutcomeResult DescribeScope(CostGoalOutcomeResult replacement,
        CostGoalOutcomeBackScoreEntry entry)
    {
        if (replacement.State == CostGoalOutcomeState.Pending)
            return replacement;

        var scope = WholeGateReason;
        if (replacement.Line.Class is { } className)
        {
            if (entry.Prior is null) return replacement;
            scope = $"class {className}";
        }

        return replacement with
        {
            Reason = replacement.Reason is { } reason ? $"{reason} ({scope})" : scope
        };
    }

    private static IEnumerable<CostGoalOutcomeResult> EligibleFinals(CostGoalOutcomeRecord record) =>
        record.FinalVerdicts.Where(result =>
            result is { State: CostGoalOutcomeState.InsufficientData, Reason: BaselineUnavailable } &&
            record.Filing.Baselines[result.LineIndex] is
                { Line.Name: ProcessLaunches or GateTestCpuSeconds, Value: null, Reason: "no-gate-source" or BaselineUnavailable } &&
            !record.BackScored.Any(entry => entry.LineIndex == result.LineIndex));
}
