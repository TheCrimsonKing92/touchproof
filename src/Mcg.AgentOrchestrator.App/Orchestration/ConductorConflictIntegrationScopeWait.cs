namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorConflictIntegrationScopeWait
{
    internal sealed record OutsidePathStat(string Path, string Added, string Deleted, bool InBriefScope)
    {
        internal string Stat => Added == "-" && Deleted == "-" ? "binary" : $"+{Added} -{Deleted}";
    }

    internal static string Render(string goalId, string roundId, string originalHead, string mainSha,
        string candidate, string preservedRef, IReadOnlyList<OutsidePathStat> outside)
    {
        var paths = string.Join("\n", outside.Select(path =>
            $"- {path.Path} | {path.Stat} vs original merge tree | brief scope: {(path.InBriefScope ? "inside" : "outside")}"));
        var command = $"integration-scope {goalId} {roundId} {originalHead} {mainSha}";
        var pathArguments = string.Join(" ", outside.Select(path => "--path '" + path.Path.Replace("'", "''") + "'"));
        return $"Integration scope confirmation required for candidate {candidate} preserved at {preservedRef}.\n" +
            paths + "\n" +
            $"To adopt the candidate, use {command} approve {pathArguments} --text-file <reason> --idempotency-key <key>.\n" +
            $"To keep the original head, use {command} original-only --text-file <reason> --idempotency-key <key>.";
    }
}
