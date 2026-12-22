using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum TesterFindingTargetReason
{
    NoUpstreamDeveloper,
    MultipleOwners,
    NoDispatchOwner,
    UniqueOwner,
}

internal sealed record TesterFindingTargetDiagnosis(
    TesterFindingTargetReason Reason,
    string? ReviewedCommit,
    string? OutputCommit,
    IReadOnlyList<(TaskId Developer, string? LastResultCommit, bool Owns)> Developers)
{
    internal static TesterFindingTargetDiagnosis Diagnose(Goal goal, TaskSpec tester, string? repositoryPath)
    {
        var reviewedCommit = tester.LastVerification?.ReviewedCommit;
        var outputCommit = TesterFindingDeveloperTargetPolicy.ResolveOutputCommit(reviewedCommit, repositoryPath);
        var developers = TesterFindingDeveloperTargetPolicy.UpstreamDevelopers(goal, tester)
            .Select(developer => (
                Developer: developer.Id,
                LastResultCommit: developer.LastDispatch?.ResultCommit,
                Owns: TesterFindingDeveloperTargetPolicy.HasCandidateOutput(goal, developer, tester, reviewedCommit, outputCommit)))
            .ToArray();
        var reason = (developers.Length, developers.Count(developer => developer.Owns)) switch
        {
            (0, _) => TesterFindingTargetReason.NoUpstreamDeveloper,
            (_, 0) => TesterFindingTargetReason.NoDispatchOwner,
            (_, 1) => TesterFindingTargetReason.UniqueOwner,
            _ => TesterFindingTargetReason.MultipleOwners,
        };
        return new(reason, reviewedCommit, outputCommit, developers);
    }

    internal string Describe()
    {
        var trimmedCommit = ReviewedCommit?.Trim();
        var reviewedCommit = PreDispatchIntegrationReceipt.IsCommitSha(trimmedCommit) ? trimmedCommit : "unavailable";
        var owners = Developers.Where(developer => developer.Owns).Select(developer => ShortId(developer.Developer)).ToArray();
        var reason = Reason switch
        {
            TesterFindingTargetReason.NoUpstreamDeveloper => "no upstream Developer task precedes Tester task",
            TesterFindingTargetReason.NoDispatchOwner => $"no Developer dispatch owns reviewed commit {reviewedCommit}",
            TesterFindingTargetReason.MultipleOwners =>
                $"{owners.Length} upstream Developer tasks own reviewed commit {reviewedCommit} ({string.Join(", ", owners)})",
            TesterFindingTargetReason.UniqueOwner => "owner evidence changed after selection",
            _ => throw new InvalidOperationException($"Unexpected Tester finding target reason {Reason}"),
        };
        var lastResults = Developers.Count == 0
            ? "none"
            : string.Join(", ", Developers.Select(developer =>
                $"{ShortId(developer.Developer)}={CommitOrUnavailable(developer.LastResultCommit)}"));
        return $"{reason}. reviewed_commit={reviewedCommit} first_parent_output_commit={CommitOrUnavailable(OutputCommit)} " +
            $"developer_last_result_commits=[{lastResults}].";
    }

    private static string ShortId(TaskId id) => id.Value[..Math.Min(id.Value.Length, 8)];

    private static string CommitOrUnavailable(string? commit) =>
        string.IsNullOrWhiteSpace(commit) ? "unavailable" : commit.Trim();
}
