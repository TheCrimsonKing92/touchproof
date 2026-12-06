using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class RecoveryFailureSourceVerdictMemo
{
    private readonly ConcurrentDictionary<GoalId, (Key Key, bool Verdict)> _latest = new();

    internal readonly record struct RevisionPair(string Candidate, string IntegrationTip);

    private sealed record Key(
        GoalId GoalId,
        string CandidateRevision,
        string IntegrationBaseRevision,
        string Projects,
        string Identities)
    {
        internal static Key Create(
            GoalId goalId,
            string candidateRevision,
            string integrationBaseRevision,
            IReadOnlyList<string> rootProjects,
            IReadOnlyList<string> worktreeProjects,
            IReadOnlyList<string> identities) =>
            new(goalId, candidateRevision, integrationBaseRevision,
                JsonSerializer.Serialize(new[] { OrderedProjects(rootProjects), OrderedProjects(worktreeProjects) }),
                JsonSerializer.Serialize(identities.Select(identity => identity?.Trim() ?? string.Empty)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

        private static IEnumerable<string> OrderedProjects(IReadOnlyList<string> projects) =>
            projects.Select(project => project.ToUpperInvariant()).Order(StringComparer.Ordinal);
    }

    internal bool GetVerdict(
        GoalId goalId,
        string sourceRoot,
        string? goalWorktree,
        IReadOnlyList<FindingEvidenceSelection> selections,
        IReadOnlyList<string> identities,
        Func<IReadOnlyList<string>> getChangedPaths,
        Func<string, AcceptanceTestSourceResolver.Request> openCheckout,
        RevisionPair? observedRevisions,
        Func<RevisionPair?>? readRevisions)
    {
        var rootProjects = RecoveryFailureSourceChangedPathResolver.ResolveProjects(sourceRoot, selections);
        var worktreeProjects = goalWorktree is null ? []
            : RecoveryFailureSourceChangedPathResolver.ResolveProjects(goalWorktree, selections);
        var revisions = observedRevisions ?? readRevisions?.Invoke();
        var key = revisions is { } pair
            ? Key.Create(goalId, pair.Candidate, pair.IntegrationTip, rootProjects, worktreeProjects, identities)
            : null;
        if (key is not null && _latest.TryGetValue(goalId, out var entry) && entry.Key == key)
            return entry.Verdict;

        // Caller observations can precede the diff. Verify a miss still uses that pair before publishing it.
        var canStore = key is not null &&
            (observedRevisions is null || readRevisions is null || readRevisions() == observedRevisions);
        var verdict = RecoveryFailureSourceChangedPathResolver.EveryIdentityDeclaredInChangedFiles(
            sourceRoot, goalWorktree, rootProjects, worktreeProjects, getChangedPaths(), identities, openCheckout);
        // A movement during the diff or source reads must not publish a verdict for the old pair.
        if (canStore && (readRevisions is null || readRevisions() == revisions))
            _latest[goalId] = (key!, verdict);
        return verdict;
    }

    internal static RevisionPair? ReadRevisions(
        string? worktree,
        string? integrationBranch,
        Func<string?>? readCandidate,
        Func<string, string>? readBase)
    {
        if (worktree is null) return null;
        if (integrationBranch is null)
        {
            // Delegate-only fixtures must explicitly supply both revisions to use the memo.
            if (readBase is null || readCandidate is null) return null;
            var candidate = readCandidate();
            var integrationBase = readBase(worktree);
            return string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(integrationBase)
                ? null : new(candidate, integrationBase);
        }

        // The integration tip and HEAD are the inputs to the existing three-dot comparison.
        // Read its refs directly, leaving merge-base discovery and Git fallback to the diff on a miss.
        return GitRefFileResolver.TryResolve(worktree, "HEAD", out var head) &&
            GitRefFileResolver.TryResolve(worktree, integrationBranch, out var integration)
            ? new(head, integration) : null;
    }
}
