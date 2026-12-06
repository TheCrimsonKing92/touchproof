using System.Globalization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class DriverUsageReportTextView
{
    internal static void Write(TextWriter output, DriverUsageReport report, long contextTarget)
    {
        output.WriteLine($"Driver token usage for {report.Context} {Bounds(report.Window)}. Direct coverage {report.Coverage}.");
        output.WriteLine("Delegated coverage: not included. Counts cover allocated observations only. Unavailable fields and intervals are unknown; no estimates or proration.");
        foreach (var gap in report.RegistrationGaps) WriteGap(output, gap);

        foreach (var session in report.Sessions)
        {
            var association = session.Association;
            output.WriteLine($"{association.DriverSessionId} / {association.Surface} / {association.SourceSessionId} ({session.AssociationId})");
            output.WriteLine($"  Registered {Bounds(association.Interval)}. Coverage {session.Coverage}. Basis {association.Basis}.");
            output.WriteLine($"  Registered model {association.ReportedModel ?? "unknown"}. Source models displayed as reported, including aliases.");
            output.WriteLine($"  Source {association.SourcePath}. Version {session.SourceVersion ?? "unknown"}. " +
                $"Originator {session.Originator ?? "unavailable"}. Parent {session.ObservedParent ?? association.ParentSourceSessionId ?? "none reported"}.");
            output.WriteLine(association.Surface == DriverSurface.ClaudeCode
                ? "  Input is fresh; cache reads and writes are additional. Reasoning is not reported separately from output."
                : "  Input includes cache reads. Output includes reasoning. Inclusion of cache writes is unknown when reported.");
            foreach (var limitation in session.Limitations) output.WriteLine($"  Limitation: {limitation}");
            foreach (var gap in session.Gaps) WriteGap(output, gap);

            if (session.Segments.Count == 0) output.WriteLine("  Token usage unknown.");
            foreach (var segment in CombineConsecutive(session.Segments))
            {
                var counts = segment.Tokens;
                output.WriteLine($"  {Bounds(segment.Span)} model={segment.Model ?? "unknown"} source-precision={segment.Precision:c} " +
                    $"input={Count(counts.Input)} fresh-input={Count(counts.FreshInput(association.Surface))} cached-input={Count(counts.CachedInput)} " +
                    $"cache-write={Count(counts.CacheWrite)} output={Count(counts.Output)} reasoning={Count(counts.Reasoning)} " +
                    $"combined={Count(segment.CacheWriteOverlapUnknown ? null : counts.Combined(association.Surface))}");
            }
            WriteContextPerCall(output, session, contextTarget);
        }

        if (report.Sessions.Count == 0) output.WriteLine("Direct token usage unknown. No associated sessions in the requested context and interval.");
        var sessionsInContext = report.Sessions.Select(session => session.Association.DriverSessionId).ToHashSet(StringComparer.Ordinal);
        var related = report.Landings.Count(landing => landing.DriverSessionIds.Any(sessionsInContext.Contains));
        var landingCount = report.LandingLimitations.Count == 0 ? $"{related}" : $"at least {related}";
        output.WriteLine($"Accepted landings linked to the report's sessions: {landingCount}. Workspace events in interval: {report.Landings.Count} observed.");
        foreach (var landing in report.Landings)
        {
            var link = landing.DriverSessionIds.Count switch
            {
                0 => "unlinked (attribution uncertain)",
                1 => sessionsInContext.Contains(landing.DriverSessionIds[0]) ? "linked" : "linked outside report sessions",
                _ => landing.DriverSessionIds.Any(sessionsInContext.Contains) ? "shared" : "shared outside report sessions"
            };
            var confirmedLabels = string.Join(", ", landing.DriverSessionIds);
            var ambiguous = landing.AmbiguousDriverSessionIds.Count == 0 ? "" :
                $" ambiguous labels (multiple source sessions): {string.Join(", ", landing.AmbiguousDriverSessionIds)}";
            output.WriteLine($"  {landing.GoalId} {landing.LandedAt:O} commit={landing.Commit ?? "unknown"} {link} {confirmedLabels}".TrimEnd() + ambiguous);
        }
        foreach (var limitation in report.LandingLimitations) output.WriteLine($"  Landing evidence: {limitation}");
    }

    private static IEnumerable<DriverUsageSegment> CombineConsecutive(IReadOnlyList<DriverUsageSegment> segments)
    {
        DriverUsageSegment? current = null;
        foreach (var segment in segments)
        {
            if (current is not null && current.Model == segment.Model && current.Precision == segment.Precision &&
                current.Span.From <= segment.Span.From)
            {
                var to = current.Span.To > segment.Span.To ? current.Span.To : segment.Span.To;
                current = current with { Span = new(current.Span.From, to), Tokens = current.Tokens.Add(segment.Tokens),
                    CacheWriteOverlapUnknown = current.CacheWriteOverlapUnknown || segment.CacheWriteOverlapUnknown };
                continue;
            }
            if (current is not null) yield return current;
            current = segment;
        }
        if (current is not null) yield return current;
    }

    private static void WriteContextPerCall(TextWriter output, DriverSessionUsage session, long target)
    {
        if (session.Association.Surface != DriverSurface.ClaudeCode)
        {
            output.WriteLine($"  Context per call: not reported for {session.Association.Surface}.");
            return;
        }

        var summary = DriverContextPerCallSummary.Create(session.Segments, target);
        var median = summary.Median?.ToString("0.#", CultureInfo.InvariantCulture) ?? "unknown";
        var maximum = summary.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        output.WriteLine(FormattableString.Invariant(
            $"  Context per call (fresh input + cache reads + cache writes, allocated segments only): calls={summary.Calls} median={median} max={maximum} target={summary.Target} above-target={Count(summary.AboveTarget)} unknown-segments={summary.UnknownSegments}"));
    }

    private static string Count(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
    private static string Bounds(DriverUsageInterval interval) => $"[{interval.From:O}, {interval.To:O})";
    private static void WriteGap(TextWriter output, DriverUsageGap gap) => output.WriteLine($"  Unallocated {Bounds(gap.Span)} ({gap.Reason}).");
}
