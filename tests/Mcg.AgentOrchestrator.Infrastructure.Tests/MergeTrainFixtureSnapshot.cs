using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class MergeTrainFixtureSnapshot<TTestClass> : IDisposable
{
    private readonly CohortCandidateTemplate template = new(IsCheckoutFile);
    private int preparedRepositories;

    internal CohortCandidateTemplate.PreparedRepository Open(string recipe, int candidateCount,
        Action<string, GoalId[]> prepare) =>
        template.Copy(recipe, candidateCount, (repo, ids) =>
        {
            prepare(repo, ids);
            preparedRepositories++;
        });

    internal CohortCandidateTemplate.PreparedRepository Open(string recipe, int candidateCount,
        Action<string, GoalId[]> prepare, Func<string> createRepository) =>
        template.Copy(recipe, candidateCount, (repo, ids) =>
        {
            prepare(repo, ids);
            preparedRepositories++;
        }, createRepository);

    internal string OpenSeed(string recipe, Func<string> createRepository, Action<string>? prepare = null) =>
        Open(recipe, 0, (repo, _) => prepare?.Invoke(repo), createRepository).Repo;

    private static bool IsCheckoutFile(string relativePath) =>
        // Only checkout files have timestamps recorded in a Git index.
        !relativePath.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
        !relativePath.StartsWith(".orchestrator" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
        Path.GetFileName(relativePath) != ".git";

    public void Dispose()
    {
        template.Dispose();
        var testClass = typeof(TTestClass).FullName!;
        var attribution = LaunchLockTelemetry.Attribution;
        var gitStarts = attribution.ImageSnapshot().GetValueOrDefault(testClass)?[0]; // git image bucket
        var createWorkspaceSite = $"{nameof(GoalWorktrees)}.{nameof(GoalWorktrees.CreateMergeTrainWorkspace)}";
        var trainWorktreeAdds = attribution.SiteSnapshot().Where(row =>
            row.Key == testClass && row.Site.Site == createWorkspaceSite &&
            row.Site.Git == "worktree").Sum(row => row.Launches);
        var summary = gitStarts.HasValue
            ? FormattableString.Invariant($"train_worktree_adds={trainWorktreeAdds} git_starts={gitStarts}")
            : "train_worktree_adds=unavailable git_starts=unavailable";
        Console.Error.WriteLine(FormattableString.Invariant(
            $"MERGE_TRAIN_FIXTURE_COUNTS class={testClass} prepared_repositories={preparedRepositories} {summary}"));
    }
}
