namespace Mcg.AgentOrchestrator.Core;

public static class DriverUsageReportScope
{
    public static DriverUsageReport Create(string context, DriverUsageInterval window, IReadOnlyList<DriverSessionUsage> sessions,
        IEnumerable<DriverUsageLanding> landings, IReadOnlyList<DriverUsageLandingLink> links, IReadOnlyList<string> landingLimitations,
        IReadOnlySet<string>? ambiguousLabels = null)
    {
        var registrationGaps = new List<DriverUsageGap>();
        var cursor = window.From;
        foreach (var span in sessions.Select(session => session.Association.Interval).OrderBy(span => span.From))
        {
            if (DriverUsageInterval.Intersect(span, window) is not { } overlap) continue;
            if (cursor < overlap.From) registrationGaps.Add(new(new(cursor, overlap.From), "no registered driving interval"));
            if (cursor < overlap.To) cursor = overlap.To;
        }
        if (cursor < window.To) registrationGaps.Add(new(new(cursor, window.To), "no registered driving interval"));

        var linksByGoal = links.ToLookup(link => link.GoalId, StringComparer.OrdinalIgnoreCase);
        var accepted = landings.Where(landing => landing.LandedAt >= window.From && landing.LandedAt < window.To)
            .GroupBy(landing => landing.GoalId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(landing => landing.LandedAt).First())
            .OrderBy(landing => landing.LandedAt).ThenBy(landing => landing.GoalId, StringComparer.Ordinal)
            .Select(landing =>
            {
                var labels = linksByGoal[landing.GoalId].Where(link => link.FirstIntentAt <= landing.LandedAt)
                    .Select(link => link.DriverSessionId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                return landing with
                {
                    DriverSessionIds = labels.Where(label => ambiguousLabels?.Contains(label) != true).ToArray(),
                    AmbiguousDriverSessionIds = labels.Where(label => ambiguousLabels?.Contains(label) == true).ToArray()
                };
            }).ToArray();
        var coverage = sessions.All(session => session.Coverage == DriverUsageCoverage.Unavailable) ? DriverUsageCoverage.Unavailable :
            registrationGaps.Count > 0 || sessions.Any(session => session.Coverage != DriverUsageCoverage.Complete)
                ? DriverUsageCoverage.Partial : DriverUsageCoverage.Complete;
        return new(context, window, coverage, sessions, registrationGaps, accepted, landingLimitations);
    }
}
