using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerConsoleLandingBlockerText
{
    internal static string? Board(Goal goal, DateTimeOffset now, int? queuePosition = null) =>
        Board(goal, now, queuePosition, out _);

    internal static string? Board(Goal goal, DateTimeOffset now, int? queuePosition, out string[]? dependencyIds)
    {
        dependencyIds = null;
        if (goal.Status is not (GoalStatus.Verified or GoalStatus.Verifying) || goal.LandingBlocker is not { } blocker)
            return null;

        dependencyIds = DependencyIds(blocker.Kind);
        if (dependencyIds is not null) return DependencyWait(dependencyIds);

        var label = OwnerConsoleHoldPhrase.TryKnown(blocker.Kind, queuePosition) ?? UsableHoldReason(blocker.Detail) ?? "held";
        return $"{label}, {Age(blocker.Since, now)}";
    }

    internal static string DependencyWait(IEnumerable<string> ids, Func<string, string?>? dependencyStatus = null) =>
        string.Join("; ", ids.Select(id =>
            $"waiting on {id[..Math.Min(8, id.Length)]} ({dependencyStatus?.Invoke(id) ?? "status unavailable"})"));

    internal static string? UsableHoldReason(string? detail)
    {
        var reason = OwnerHoldReason.FirstLine(detail);
        return string.Equals(reason, "none", StringComparison.OrdinalIgnoreCase) ? null : reason;
    }

    private static string[]? DependencyIds(string kind)
    {
        if (!ConductorLandingBlockerRecorder.IsDependencyWaitKind(kind)) return null;

        var ids = kind[ConductorLandingBlockerRecorder.DependencyWaitStagePrefix.Length..kind.LastIndexOf('/')].Split(',');
        return ids.All(id => !string.IsNullOrWhiteSpace(id) && !id.Contains('/')) ? ids : null;
    }

    internal static string Age(DateTimeOffset since, DateTimeOffset now)
    {
        var minutes = (long)Math.Max(0, Math.Floor((now - since).TotalMinutes));
        return minutes < 60 ? FormattableString.Invariant($"{minutes}m") :
            FormattableString.Invariant($"{minutes / 60}h{minutes % 60}m");
    }

    internal static string? Detail(Goal goal, TimeZoneInfo zone)
    {
        if (goal.Status is not (GoalStatus.Verified or GoalStatus.Verifying) || goal.LandingBlocker is not { } blocker)
            return null;
        var since = TimeZoneInfo.ConvertTime(blocker.Since, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        var owner = blocker.Kind.StartsWith("untyped/", StringComparison.Ordinal) ? "; owner: " + blocker.Kind[8..] : "";
        var next = blocker.NextActor == "unmapped" ? "not mapped" : blocker.NextActor + " " + blocker.NextVerb;
        return $"{blocker.Kind} since {since}{owner}; next: {next}; detail: {blocker.Detail.Replace('\r', ' ').Replace('\n', ' ')}";
    }
}
