namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CostGoalOutcomeBackScore
{
    private const string ProcessLaunches = "process-launches";
    private const string GateTestCpuSeconds = "gate-test-cpu-seconds";
    private const string BaselineUnavailable = "baseline-unavailable";
    private const string Marker = "back-scored";
    private const string WholeGateReason = "whole-gate totals";

    internal static bool HasEligibleLine(CostGoalOutcomeRecord record) => EligibleFinals(record).Any();

    internal static CostGoalOutcomeRecord Recover(CostGoalOutcomeRecord record,
        IReadOnlyList<OutcomeGateObservation> gates)
    {
        var eligible = EligibleFinals(record).ToArray();
        if (eligible.Length == 0) return record;

        var baselines = record.Filing.Baselines;
        var recomputed = CostGoalOutcomeMetric.BaselinesAt(
            eligible.Select(result => baselines[result.LineIndex].Line).ToArray(), gates, record.Filing.FiledAt);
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

    internal static CostGoalOutcomeResult DescribeScope(CostGoalOutcomeResult replacement)
    {
        if (replacement.State == CostGoalOutcomeState.Pending || replacement.Line.Class is not null)
            return replacement;

        return replacement with
        {
            Reason = replacement.Reason is { } reason ? $"{reason} ({WholeGateReason})" : WholeGateReason
        };
    }

    private static IEnumerable<CostGoalOutcomeResult> EligibleFinals(CostGoalOutcomeRecord record) =>
        record.FinalVerdicts.Where(result =>
            result is { State: CostGoalOutcomeState.InsufficientData, Reason: BaselineUnavailable } &&
            record.Filing.Baselines[result.LineIndex] is
                { Line.Name: ProcessLaunches or GateTestCpuSeconds, Value: null, Reason: "no-gate-source" or BaselineUnavailable } &&
            !record.BackScored.Any(entry => entry.LineIndex == result.LineIndex));
}
