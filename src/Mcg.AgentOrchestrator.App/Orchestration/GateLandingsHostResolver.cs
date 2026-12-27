namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateLandingsHostResolver
{
    internal static GateHostHeadroomReport.Gate? Resolve(
        IReadOnlyDictionary<string, GateHostHeadroomReport.Gate> hosts, string? attemptId,
        IEnumerable<string> members, DateTimeOffset? startedAt, DateTimeOffset? reconciledAt)
    {
        if (hosts.TryGetValue(attemptId ?? "", out var exact))
            return exact;
        if (startedAt is not { } start || reconciledAt is not { } end || start > end)
            return null;

        var prefixes = members.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id[..Math.Min(8, id.Length)] + "-gate-").ToArray();
        return hosts.Values
            .Where(gate => gate.ObservedAt is { } at && start <= at && at <= end &&
                prefixes.Any(prefix => gate.AttemptId.StartsWith(prefix, StringComparison.Ordinal)))
            .OrderByDescending(gate => gate.ObservedAt)
            .ThenBy(gate => gate.AttemptId, StringComparer.Ordinal)
            .FirstOrDefault();
    }
}
