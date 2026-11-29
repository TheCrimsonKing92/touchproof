namespace Mcg.AgentOrchestrator.Core;

public static class DriverUsageReconciler
{
    public static DriverSessionUsage Reconcile(string id, DriverSessionAssociation association, DriverUsageInterval window,
        DriverUsageCollection? collection, IReadOnlySet<string>? inheritedRecordKeys = null, string? exclusion = null,
        IReadOnlySet<string>? unresolvedRecordKeys = null)
    {
        var segments = new List<DriverUsageSegment>();
        var gaps = new List<DriverUsageGap>();
        var limitations = new HashSet<string>(StringComparer.Ordinal);
        if (DriverUsageInterval.Intersect(window, association.Interval) is not { } scope)
            return new(id, association, DriverUsageCoverage.Unavailable, [], [], []);

        if (exclusion is not null) return Unavailable(id, association, scope, exclusion);
        if (association.MixedActivity) return Unavailable(id, association, scope, "registered interval contains mixed driver and other activity");
        if (collection is null) return Unavailable(id, association, scope, "source has not been collected");
        if (collection.SourceChanged) return Unavailable(id, association, scope, string.Join("; ", collection.Limitations));
        limitations.UnionWith(collection.Limitations);

        var parent = collection.ParentSourceSessionId ?? association.ParentSourceSessionId;
        if (parent is not null && (association.Surface != DriverSurface.ClaudeCode || inheritedRecordKeys is null))
            return Unavailable(id, association, scope, "fork lineage cannot be separated from inherited usage");

        var observations = collection.Observations.Where(item => inheritedRecordKeys?.Contains(item.RecordKey) != true)
            .OrderBy(item => item.Line).ToArray();
        if (observations.Length == 0)
            return new(id, association, DriverUsageCoverage.Unavailable, [], [new(scope, "no attributable usage records")], limitations.ToArray());

        var duplicateKeys = observations.GroupBy(item => item.RecordKey, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any()).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        DriverUsageObservation? previous = null;
        foreach (var observation in observations)
        {
            if (!seen.Add(observation.RecordKey)) continue;
            var current = observation;
            if (duplicateKeys.TryGetValue(current.RecordKey, out var duplicates))
                current = MergeRepeated(current, duplicates);

            var end = End(current);
            var span = new DriverUsageInterval(current.Timestamp, end);
            var tokens = current.Tokens;
            var reason = unresolvedRecordKeys?.Contains(current.RecordKey) == true
                ? "record identity also appears under an unrelated registered source session" : current.Limitation;
            var cacheWriteOverlapUnknown = false;
            if (current.Cumulative)
            {
                if (previous is { Limitation: null } && current.Tokens == previous.Tokens && current.Model == previous.Model &&
                    reason is null && !current.ContinuityBroken && !current.ModelTransition) continue;
                var prior = previous?.Timestamp ?? association.Interval.From;
                span = prior <= current.Timestamp ? new(prior, end) : new(current.Timestamp, previous is null ? end : End(previous));
                (tokens, reason) = ReconcileCumulative(previous, current, reason);
                cacheWriteOverlapUnknown = tokens.CacheWrite != 0 &&
                    (previous?.Tokens.CacheWrite is not null || current.Tokens.CacheWrite is not null || current.LastUsage?.CacheWrite is not null);
                previous = previous is not null && current.Timestamp < previous.Timestamp
                    ? current with { Limitation = "cumulative timestamps are out of order" } : current;
            }

            if (DriverUsageInterval.Intersect(span, scope) is not { } affected) continue;
            if (reason is not null || !tokens.HasValues || span.From < scope.From || span.To > scope.To)
            {
                gaps.Add(new(affected, reason ?? (!tokens.HasValues ? "usage fields unavailable" : "record crosses an interval boundary")));
                continue;
            }
            // A registration model is provenance for the association. A source record without a model stays unknown.
            if (string.IsNullOrWhiteSpace(current.Model)) limitations.Add("source model unavailable");
            segments.Add(new(current.Model, span, current.Precision, tokens, cacheWriteOverlapUnknown));
        }

        var first = observations.Min(item => item.Timestamp);
        var last = observations.Max(End);
        AddGap(new(scope.From, first), "before the first observed record");
        AddGap(new(last, scope.To), "after the last observed record");
        if (segments.Count == 0) gaps.Add(new(scope, "no usage allocated to this interval"));
        var coverage = segments.Count == 0 ? DriverUsageCoverage.Unavailable :
            gaps.Count > 0 || limitations.Count > 0 ? DriverUsageCoverage.Partial : DriverUsageCoverage.Complete;
        return new(id, association, coverage, segments, gaps, limitations.ToArray());

        void AddGap(DriverUsageInterval span, string reason)
        {
            if (DriverUsageInterval.Intersect(span, scope) is { } affected) gaps.Add(new(affected, reason));
        }
    }

    private static DriverUsageObservation MergeRepeated(DriverUsageObservation first, DriverUsageObservation[] records)
    {
        var merged = first;
        foreach (var item in records.Skip(1))
        {
            if (item.Model != first.Model || item.Cumulative != first.Cumulative || !merged.Tokens.AgreesWith(item.Tokens) ||
                (item.Cumulative && (item.Timestamp != first.Timestamp || item.LastUsage != first.LastUsage)))
                return first with { Limitation = "conflicting observations share a record identity", ContinuityBroken = true };
            var start = item.Timestamp < merged.Timestamp ? item.Timestamp : merged.Timestamp;
            var end = End(item) > End(merged) ? End(item) : End(merged);
            merged = merged with { Timestamp = start, Precision = end - start, Tokens = merged.Tokens.Merge(item.Tokens),
                Limitation = merged.Limitation ?? item.Limitation, ContinuityBroken = merged.ContinuityBroken || item.ContinuityBroken,
                ModelTransition = merged.ModelTransition || item.ModelTransition };
        }
        return merged;
    }

    private static (DriverTokenCounts Tokens, string? Reason) ReconcileCumulative(DriverUsageObservation? previous,
        DriverUsageObservation current, string? reason)
    {
        if (reason is not null) return (DriverTokenCounts.Unknown, reason);
        if (previous is null) return (DriverTokenCounts.Unknown, "initial cumulative snapshot is unallocated");
        if (previous.Limitation is not null || current.ContinuityBroken || current.Timestamp < previous.Timestamp)
            return (DriverTokenCounts.Unknown, "counter continuity unavailable");
        var delta = current.Tokens.Delta(previous.Tokens);
        if (delta.HasNegativeValue) return (DriverTokenCounts.Unknown, "cumulative counter reset");
        if (current.LastUsage is null || !delta.AgreesWith(current.LastUsage) ||
            delta.Input is null || delta.Output is null || current.LastUsage.Input is null || current.LastUsage.Output is null)
            return (DriverTokenCounts.Unknown, "cumulative delta has no matching last-usage evidence");
        if (current.Model != previous.Model || current.ModelTransition)
            return (DriverTokenCounts.Unknown, "model transition inside a cumulative interval");
        return (delta, null);
    }

    private static DateTimeOffset End(DriverUsageObservation item)
    {
        var remaining = DateTimeOffset.MaxValue.UtcTicks - item.Timestamp.UtcTicks;
        return new DateTimeOffset(item.Timestamp.UtcTicks + Math.Clamp(item.Precision.Ticks, 0, remaining), TimeSpan.Zero);
    }

    private static DriverSessionUsage Unavailable(string id, DriverSessionAssociation association, DriverUsageInterval scope, string reason) =>
        new(id, association, DriverUsageCoverage.Unavailable, [], [new(scope, reason)], [reason]);
}
