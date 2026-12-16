using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class StartupBuildLagRelaunchDetector
{
    internal static ConductorLandingReceipt? Detect(
        string executionDirectory, string integrationBranch, string? runningCommit, IEnumerable<string> knownGoalIds,
        PendingSelfRelaunchState.HeadSuppression? headSuppression = null)
    {
        var identifier = runningCommit?.Trim();
        if (identifier is null || identifier.Length is < 7 or > 64 || !identifier.All(Uri.IsHexDigit))
            return null;

        var main = RequireSuccess(RunGit("rev-parse", "--verify", $"refs/heads/{integrationBranch}"));
        if (identifier.Equals(main, StringComparison.OrdinalIgnoreCase) || headSuppression?.Contains(main) == true) return null;
        if (identifier.Length < main.Length)
        {
            var objects = RequireSuccess(RunGit("rev-parse", $"--disambiguate={identifier}"));
            if (objects.Length != main.Length || !objects.All(Uri.IsHexDigit)) return null;
            identifier = objects;
        }
        else if (identifier.Length != main.Length)
        {
            return null;
        }

        var resolved = RunGit("rev-parse", "--verify", "--quiet", $"{identifier}^{{commit}}");
        if (resolved.ExitCode == 1) return null;
        var running = RequireSuccess(resolved);
        if (running == main) return null;

        var ancestry = RunGit("merge-base", "--is-ancestor", running, main);
        if (ancestry.ExitCode == 1) return null;
        RequireSuccess(ancestry);

        var history = RequireSuccess(RunGit("log", "--topo-order", "--format=%H%x00%P%x00%ct%x00%s", $"{running}..{main}", "--"));
        var integration = FindNewestIntegration(history);
        if (integration is null) return null;

        var files = LandingExecutor.TryResolveRecoveredChangedFiles(executionDirectory, running, main)
            ?? throw new InvalidOperationException("Could not resolve changed files for the running build and local main.");
        var matchingIds = knownGoalIds.Where(id => id.StartsWith(integration.GoalToken, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        var goalId = matchingIds.Length == 1 ? matchingIds[0] : integration.GoalToken;
        return new ConductorLandingReceipt(goalId, files, LandingSha: main, PreviousMainSha: running);

        GitCli.GitResult RunGit(params string[] args)
        {
            var result = GitCli.RunForRepository(executionDirectory, args);
            if (!result.ProcessStarted || result.DrainTimedOut)
                throw new InvalidOperationException($"Git {args[0]} did not complete: {result.Error}");
            return result;
        }

        static string RequireSuccess(GitCli.GitResult result) => result.Succeeded
            ? result.Output.Trim()
            : throw new InvalidOperationException($"Git startup build comparison failed: {result.Error}");
    }

    private static GoalIntegrationEvidenceResolver.IntegrationCommitCandidate? FindNewestIntegration(string history)
    {
        var integrationAncestors = new HashSet<string>(StringComparer.Ordinal);
        GoalIntegrationEvidenceResolver.IntegrationCommitCandidate? newest = null;
        long newestTimestamp = 0;
        foreach (var row in history.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = row.Split('\0', 4);
            var sha = fields[0];
            if (!integrationAncestors.Remove(sha))
            {
                var candidate = GoalIntegrationEvidenceResolver.ParseCandidates($"{sha}\t{fields[3]}")
                    .FirstOrDefault(match => match.GoalToken.Length >= 8 && match.GoalToken.All(Uri.IsHexDigit));
                if (candidate is null) continue;

                var timestamp = long.Parse(fields[2], CultureInfo.InvariantCulture);
                if (newest is null || timestamp > newestTimestamp ||
                    (timestamp == newestTimestamp && string.CompareOrdinal(sha, newest.Sha) > 0))
                {
                    newest = candidate;
                    newestTimestamp = timestamp;
                }
            }

            // The topological walk visits children before parents. Carry the mark through ordinary commits too.
            foreach (var parent in fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                integrationAncestors.Add(parent);
        }

        return newest;
    }
}
