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
            IReadOnlyList<string> identities,
            IReadOnlyDictionary<string, IReadOnlyList<string>>? failureMessages) =>
            new(goalId, candidateRevision, integrationBaseRevision,
                JsonSerializer.Serialize(new[] { OrderedProjects(rootProjects), OrderedProjects(worktreeProjects) }),
                JsonSerializer.Serialize(identities.Select(identity => identity?.Trim() ?? string.Empty)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    .Select(identity => new
                    {
                        Identity = identity,
                        Messages = MessagesFor(identity, failureMessages)
                            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    })));

        private static IEnumerable<string> OrderedProjects(IReadOnlyList<string> projects) =>
            projects.Select(project => project.ToUpperInvariant()).Order(StringComparer.Ordinal);
    }

    internal bool? GetVerdict(
        GoalId goalId,
        string? executionDirectory,
        FindingEvidenceRequest request,
        IReadOnlyList<string> identities,
        Func<Func<IReadOnlyList<string>>> prepareChangedPaths,
        Func<string, AcceptanceTestSourceResolver.Request> openCheckout,
        RevisionPair? observedRevisions,
        string? integrationBranch,
        Func<string?>? readCandidate,
        Func<string, string>? readBase,
        RecoveryFailureSourceChangedPathReads? changedPathReads,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? failureMessages = null)
    {
        // The home change/source inventory cannot attribute failures in another repository.
        if (!FindingEvidenceRequestNormalization.IsHomeRepository(request.Repository) || identities.Count == 0)
            return false;

        var sourceRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(executionDirectory)
            ? Directory.GetCurrentDirectory() : executionDirectory);
        var goalWorktree = observedRevisions is null ? GoalWorktrees.TryResolve(sourceRoot, goalId)
            : GoalWorktrees.WorktreePath(sourceRoot, goalId);
        Func<RevisionPair?>? readRevisions =
            observedRevisions is not null && integrationBranch is null && (readCandidate is null || readBase is null)
                ? null : () => ReadRevisions(goalWorktree, integrationBranch, readCandidate, readBase);
        var rootProjects = RecoveryFailureSourceChangedPathResolver.ResolveProjects(sourceRoot, request.Selections);
        var worktreeProjects = goalWorktree is null ? []
            : RecoveryFailureSourceChangedPathResolver.ResolveProjects(goalWorktree, request.Selections);
        var revisions = observedRevisions ?? readRevisions?.Invoke();
        var read = changedPathReads?.Observe(goalId, revisions);
        var key = revisions is { } pair
            ? Key.Create(goalId, pair.Candidate, pair.IntegrationTip, rootProjects, worktreeProjects, identities, failureMessages)
            : null;
        if (key is not null && _latest.TryGetValue(goalId, out var entry) && entry.Key == key)
            return entry.Verdict;

        // Caller observations can precede the diff. Verify a miss still uses that pair before publishing it.
        var canStore = key is not null &&
            (observedRevisions is null || readRevisions is null || readRevisions() == observedRevisions);
        if (read is not null)
        {
            if (!canStore)
            {
                changedPathReads!.Discard(goalId, read);
                return null;
            }

            var declarations = changedPathReads!.TryRead(goalId, read, () =>
            {
                var readPaths = prepareChangedPaths();
                return () => RecoveryFailureSourceChangedPathResolver.CollectChangedDeclarations(
                    sourceRoot, goalWorktree, readPaths(), openCheckout);
            });
            if (declarations is null)
                return null;

            var verdict = RecoveryFailureSourceChangedPathResolver.EveryIdentityDeclared(
                declarations, rootProjects, worktreeProjects,
                IdentitiesWithoutMessageAttribution(declarations.Paths));
            // A movement during the diff or source reads must not publish a verdict for the old pair.
            if (readRevisions is not null && readRevisions() != revisions)
            {
                changedPathReads.Discard(goalId, read);
                return null;
            }

            return changedPathReads.TryPublish(goalId, read, () => _latest[goalId] = (key!, verdict))
                ? verdict : null;
        }

        var paths = prepareChangedPaths()();
        if (paths is null)
            return null;

        var synchronousVerdict = RecoveryFailureSourceChangedPathResolver.EveryIdentityDeclaredInChangedFiles(
            sourceRoot, goalWorktree, rootProjects, worktreeProjects, paths,
            IdentitiesWithoutMessageAttribution(paths), openCheckout);
        if (canStore && (readRevisions is null || readRevisions() == revisions))
            _latest[goalId] = (key!, synchronousVerdict);
        return synchronousVerdict;

        IReadOnlyList<string> IdentitiesWithoutMessageAttribution(IReadOnlyList<string> landingPaths)
        {
            if (failureMessages is not { Count: > 0 })
                return identities;

            var changedPaths = RecoveryFailureSourceChangedPathResolver.ExistingChangedPaths(
                goalWorktree ?? sourceRoot, landingPaths);
            return identities.Where(identity =>
                string.IsNullOrWhiteSpace(identity) ||
                AcceptanceTestSourceResolver.ExtractClassName(identity) is not { Length: > 0 } ||
                !MessagesFor(identity.Trim(), failureMessages).Any(message =>
                    ApparatusRedClassifier.MessageNamesCandidatePath(message, changedPaths))).ToArray();
        }
    }

    private static IReadOnlyList<string> MessagesFor(
        string identity, IReadOnlyDictionary<string, IReadOnlyList<string>>? failureMessages) =>
        failureMessages is not null && failureMessages.TryGetValue(identity, out var messages) ? messages : [];

    internal bool HasVerdictForTests(GoalId goalId) => _latest.ContainsKey(goalId);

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
