using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class ReviewerEvidenceMainIntegrationRange
{
    private const int GitTimeoutMilliseconds = 10_000;

    [ModuleInitializer]
    internal static void Register() => ReviewerEvidenceMainIntegration.Register(
        static (directory, expected, reviewed) => IsMainOnlyIntegration(directory, expected, reviewed));

    public static bool IsMainOnlyIntegration(string directory, string expectedCommit, string reviewedCommit,
        string integrationBranch = TrunkBranchName.Default)
    {
        if (!Directory.Exists(directory) || string.IsNullOrWhiteSpace(integrationBranch) ||
            string.IsNullOrWhiteSpace(expectedCommit) || string.IsNullOrWhiteSpace(reviewedCommit)) return false;

        expectedCommit = expectedCommit.Trim();
        reviewedCommit = reviewedCommit.Trim();
        if (!IsObjectId(expectedCommit) || !IsObjectId(reviewedCommit)) return false;

        try
        {
            if (!Resolve(directory, expectedCommit, out var expected) ||
                !Resolve(directory, reviewedCommit, out var reviewed) ||
                !IsUsable(GitCli.Run(directory, GitTimeoutMilliseconds, "merge-base", "--is-ancestor", expected, reviewed)) ||
                !Resolve(directory, $"refs/heads/{integrationBranch}", out var integration) ||
                !MergeBase(directory, integration, expected, out var expectedBase) ||
                !MergeBase(directory, integration, reviewed, out var reviewedBase)) return false;

            return GoalWorktrees.TryComputeStablePatchId(directory, expectedBase, expected, out var expectedPatch, out _) &&
                GoalWorktrees.TryComputeStablePatchId(directory, reviewedBase, reviewed, out var reviewedPatch, out _) &&
                string.Equals(expectedPatch, reviewedPatch, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // Unavailable Git evidence cannot establish that a review covers the bound candidate.
            return false;
        }
    }

    private static bool Resolve(string directory, string revision, out string sha) =>
        ReadCommit(directory, ["rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}"], out sha);

    private static bool MergeBase(string directory, string integration, string revision, out string sha) =>
        ReadCommit(directory, ["merge-base", "--all", integration, revision], out sha);

    private static bool ReadCommit(string directory, string[] arguments, out string sha)
    {
        var result = GitCli.Run(directory, GitTimeoutMilliseconds, arguments);
        sha = result.Output.TrimEnd('\r', '\n');
        return IsUsable(result) && sha.Length == 40 && IsObjectId(sha);
    }

    private static bool IsObjectId(string value) => value.Length is >= 7 and <= 64 && value.All(Uri.IsHexDigit);

    private static bool IsUsable(GitCli.GitResult result) =>
        result.Succeeded && result.ProcessStarted && !result.DrainTimedOut;
}
