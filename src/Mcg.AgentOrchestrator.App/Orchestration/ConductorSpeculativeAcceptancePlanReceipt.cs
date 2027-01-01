using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum ConductorSpeculativeUpstreamExclusionReason
{
    LiveAcceptanceAttempt,
    CohortGateMember,
    DependencyHold,
    PersistedAcceptanceEscalation,
    VerificationIncomplete,
    LifecycleRetired,
    OtherUpstreamFilter
}

internal sealed record ConductorSpeculativeUpstreamExclusion(
    GoalId GoalId,
    ConductorSpeculativeUpstreamExclusionReason Reason);

internal sealed record ConductorSpeculativeCohortReceiptContext(
    IReadOnlyList<ConductorSpeculativeUpstreamExclusion> UpstreamExclusions,
    int? OccupiedWidth = null,
    IReadOnlyList<string>? Occupants = null);

internal sealed partial record ConductorSpeculativeAcceptancePlan
{
    internal sealed record PlanEntry(string Prefix, string Disposition, int? Position = null,
        string? Reason = null, string? RequestId = null, string? Token = null);

    internal sealed record ParsedReceipt(int Tick, string? Capacity, int? Omitted, bool Truncated,
        IReadOnlyList<PlanEntry> Entries)
    {
        internal PlanEntry? Locate(string goalId)
        {
            var prefix = Prefix(new GoalId(goalId));
            var matches = Entries.Where(entry => entry.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
    }

    internal static ParsedReceipt? ParseReceipt(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5 || fields[0] != "SPECULATIVE_COHORT_PLAN" ||
            !fields[1].StartsWith("tick=", StringComparison.Ordinal) || !int.TryParse(fields[1][5..], out var tick) ||
            fields[2] != "advisory=true" || !fields[3].StartsWith("ready=", StringComparison.Ordinal) ||
            !fields[4].StartsWith("members=", StringComparison.Ordinal))
            return null;

        var truncated = fields[^1] == "truncated=true";
        var entries = new List<PlanEntry>();
        string? capacity = null;
        int? omitted = null;
        for (var i = 4; i < fields.Length; i++)
        {
            var parts = fields[i].Split('=', 2);
            if (parts.Length != 2) return null;
            var value = parts[1];
            var cut = truncated && i == fields.Length - 2;
            if (parts[0] == "capacity" && !cut)
                capacity = value;
            if (parts[0] == "omitted" && !cut && int.TryParse(value, out var count))
                omitted = count;
            if (value == "none" || parts[0] is not ("members" or "exclusions" or "deferred"))
                continue;

            // Paths can contain commas. Only a comma outside evidence starts a new token.
            var depth = 0;
            var start = 0;
            for (var end = 0; end <= value.Length; end++)
            {
                if (end < value.Length)
                {
                    if (value[end] == '(') depth++;
                    if (value[end] == ')') depth--;
                    if (depth < 0) break;
                    if (value[end] != ',' || depth != 0) continue;
                }
                else if (cut || depth != 0) break;

                var token = value[start..end];
                start = end + 1;
                if (parts[0] == "members")
                {
                    if (token.Length is 0 or > 8) break;
                    entries.Add(new(token, "member", entries.Count + 1));
                    continue;
                }
                var colon = token.IndexOf(':');
                if (colon is < 1 or > 8 || colon == token.Length - 1) break;
                var evidence = token[(colon + 1)..];
                var reason = evidence.Split('(', 2)[0];
                if (reason.Length == 0 || reason.Contains('=') || !evidence.EndsWith(')') && evidence.Contains('('))
                    break;
                var request = evidence.StartsWith(reason + "(request=", StringComparison.Ordinal)
                    ? evidence[(reason.Length + "(request=".Length)..^1] : null;
                entries.Add(new(token[..colon], parts[0] == "deferred" ? "deferred" : "excluded",
                    Reason: reason, RequestId: request, Token: evidence));
            }
        }
        return omitted is null && !truncated ? null : new(tick, capacity, omitted, truncated, entries);
    }

    internal string FormatReceipt(int tick, ConductorSpeculativeCohortReceiptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.UpstreamExclusions.Count == 0 && context.OccupiedWidth is null)
        {
            return FormatReceipt(tick);
        }

        const int maxRenderedOutcomes = 8;
        const int maxReceiptLength = 1024;
        var members = Cohorts.Count == 0
            ? "none"
            : string.Join(',', Cohorts[0].Members.Select(member => Prefix(member.GoalId)));
        var capacity = context.OccupiedWidth is { } width
            ? $" capacity=AcceptanceWidthOccupied(width={width},occupants={Bound(string.Join('+', context.Occupants ?? []))})"
            : string.Empty;

        // Keep the plan-level cause and proposed members ahead of all bounded outcomes.
        var deferrals = Dispositions.OfType<ConductorSpeculativeAcceptanceDisposition.Deferred>()
            .Select(item => (Kind: "deferred", Token: $"{Prefix(item.GoalId)}:{item.Reason}"));
        var exclusions = Dispositions.OfType<ConductorSpeculativeAcceptanceDisposition.Excluded>()
            .Select(item => (Kind: "exclusion", Token: $"{Prefix(item.GoalId)}:{Render(item.Evidence)}"));
        var upstream = context.UpstreamExclusions
            .Select(item => (Kind: "exclusion", Token: $"{Prefix(item.GoalId)}:{item.Reason}"));
        var outcomes = deferrals.Concat(exclusions).Concat(upstream).ToArray();
        var renderedCount = Math.Min(maxRenderedOutcomes, outcomes.Length);

        string Compose(int count)
        {
            var shown = outcomes.Take(count).ToArray();
            var shownExclusions = shown.Where(item => item.Kind == "exclusion").Select(item => item.Token).ToArray();
            var shownDeferrals = shown.Where(item => item.Kind == "deferred").Select(item => item.Token).ToArray();
            return $"SPECULATIVE_COHORT_PLAN tick={tick} advisory=true ready={ReadyCandidateCount} members={members}{capacity} " +
                $"exclusions={(shownExclusions.Length == 0 ? "none" : string.Join(',', shownExclusions))} " +
                $"deferred={(shownDeferrals.Length == 0 ? "none" : string.Join(',', shownDeferrals))} " +
                $"omitted={outcomes.Length - count}";
        }

        var receipt = Compose(renderedCount);
        while (receipt.Length > maxReceiptLength && renderedCount > 0)
        {
            receipt = Compose(--renderedCount);
        }

        if (receipt.Length <= maxReceiptLength)
        {
            return receipt;
        }

        const string suffix = " truncated=true";
        return receipt[..(maxReceiptLength - suffix.Length)] + suffix;
    }
}
