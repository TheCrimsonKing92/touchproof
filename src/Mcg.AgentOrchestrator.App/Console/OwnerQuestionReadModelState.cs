using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed record OwnerQuestionStateSnapshot(IReadOnlyDictionary<string, GoalStatus> Goals,
    IReadOnlySet<string> AwaitingVerification, IReadOnlyList<OwnerQuestionCandidate> Candidates,
    IReadOnlyDictionary<string, AuthorOwnerQuestionHold?> AuthorHolds);

internal sealed record OwnerQuestionCandidate(
    OwnerQuestion Question, DateTimeOffset CreatedAt, bool BlocksActiveWork = true);

internal sealed class OwnerQuestionReadModelState(
    IOrchestratorStateQueries state, OwnerConsoleRefreshGoalSnapshots? snapshots, Action<int>? goalSnapshotsLoaded = null)
{
    private readonly Dictionary<string, string> _terminalUpdatedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OwnerQuestionCandidate> _terminalHolds = new(StringComparer.OrdinalIgnoreCase);
    internal int TerminalHoldCount => _terminalHolds.Count;
    private sealed record RetainedGoalFact(string UpdatedAt, bool HadOpenRequest, OwnerQuestionGoalFact Fact);
    private Dictionary<string, RetainedGoalFact> _goalFacts = new(StringComparer.Ordinal);
    internal IReadOnlyCollection<string> RetainedGoalFactIds => _goalFacts.Keys;
    internal void ClearGoalFacts() => _goalFacts.Clear();

    internal void ClearTerminalHolds()
    {
        _terminalHolds.Clear();
        _terminalUpdatedAt.Clear();
    }

    // State questions depend only on the state store. Collaboration-only commits must
    // not hydrate every goal again on the independent decision-first refresh path.
    internal async Task<OwnerQuestionStateSnapshot> ReadAsync(
        IReadOnlyList<GoalSummary> metadata, CancellationToken cancellationToken)
    {
        var terminal = metadata.Where(item => IsTerminal(item.Status)).ToArray();
        var active = metadata.Where(item => !IsTerminal(item.Status)).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var requests = await state.ListOpenHumanInputRequestsAsync(cancellationToken);
        var requestGoals = requests.Select(request => request.GoalId).ToHashSet(StringComparer.Ordinal);
        await RefreshTerminalHoldsAsync(terminal, cancellationToken);
        var facts = await ReadGoalFactsAsync(active, requestGoals, cancellationToken);
        var eligible = facts is null ? active.Keys.Select(id => new GoalId(id)).ToArray() :
            SelectGoalIds(metadata, requestGoals, facts);
        var kernel = snapshots is not null ? null : eligible.Length == 0 ? new AgentOrchestratorKernel() :
            await state.LoadGoalsAsync(eligible, cancellationToken);
        if (kernel is not null && eligible.Length > 0)
            goalSnapshotsLoaded?.Invoke(kernel.Goals.Count(goal => !goal.IsMetadataOnly));
        var loaded = snapshots is null ? null : await snapshots.LoadAsync(eligible, cancellationToken);
        var loadedIds = eligible.Select(id => id.Value).ToHashSet(StringComparer.Ordinal);
        // Terminal questions continue to use the terminal projection and detached requests.
        loadedIds.ExceptWith(terminal.Select(item => item.Id));
        var loadedGoals = (loaded?.Goals ?? kernel!.Goals).Where(goal => loadedIds.Contains(goal.Id.Value)).ToArray();
        var goalsById = loadedGoals.ToDictionary(goal => goal.Id.Value, StringComparer.OrdinalIgnoreCase);
        var goals = goalsById.ToDictionary(pair => pair.Key, pair => pair.Value.Status, StringComparer.OrdinalIgnoreCase);
        var awaitingVerificationGoals = loadedGoals
            .Where(goal => GoalLifecycle.ResolveState(goal) == GoalLifecycleState.AwaitingVerification)
            .Select(goal => goal.Id.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (facts is not null)
        {
            foreach (var item in metadata)
            {
                if (loadedIds.Contains(item.Id) || !facts.TryGetValue(item.Id, out var fact)) continue;
                var status = fact.StatusAfterWaitRepair ?? Enum.Parse<GoalStatus>(item.Status, ignoreCase: true);
                goals.Add(item.Id, status);
                if (fact.AllTasksCompleted && status is GoalStatus.Active or GoalStatus.Parked)
                    awaitingVerificationGoals.Add(item.Id);
            }
        }
        foreach (var item in terminal) goals[item.Id] = Enum.Parse<GoalStatus>(item.Status, ignoreCase: true);
        var candidates = new List<OwnerQuestionCandidate>();
        // The hydrated kernel owns request repair/sweeping for non-terminal goals. Detached rows
        // supply terminal and orphan requests, while retaining main's stable request order and ties.
        var detached = requests.Where(request => !loadedIds.Contains(request.GoalId)).ToArray();
        var detachedKernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([], detached));
        var authorHolds = ReadAuthorHolds(loadedGoals, facts?.Values);
        var open = (loaded?.Requests ?? kernel!.HumanInputRequests).Where(request => !request.IsCompleted && loadedIds.Contains(request.GoalId.Value))
            .Concat(detachedKernel.HumanInputRequests.Where(request => !request.IsCompleted))
            .Select(request => RequestCandidate(request, authorHolds.GetValueOrDefault(request.GoalId.Value),
                goalsById.GetValueOrDefault(request.GoalId.Value)))
            .ToDictionary(candidate => candidate.Question.ItemId, StringComparer.Ordinal);
        var ordered = requests.Select(request => request.Id).Concat(open.Keys).Distinct(StringComparer.Ordinal);
        candidates.AddRange(ordered.Where(open.ContainsKey).Select(id => open[id]));
        foreach (var goal in loadedGoals)
        {
            if (goal.CurrentHold is { } hold &&
                hold.State.Equals("steward-owner-question", StringComparison.OrdinalIgnoreCase))
                candidates.Add(new OwnerQuestionCandidate(new OwnerQuestion(hold.Identity, goal.Id.Value,
                    OwnerQuestionKind.StewardHold, StewardQuestionText(hold.Blocker)), hold.StartedAt));
        }
        candidates.AddRange(_terminalHolds.Values);
        return new(goals, awaitingVerificationGoals, candidates, authorHolds);
    }

    private static Dictionary<string, AuthorOwnerQuestionHold?> ReadAuthorHolds(
        IReadOnlyList<Goal> loadedGoals, IEnumerable<OwnerQuestionGoalFact>? projected)
    {
        var holds = loadedGoals.ToDictionary(goal => goal.Id.Value,
            goal => AuthorOwnerQuestionHold.TryParse(goal.CurrentHold), StringComparer.OrdinalIgnoreCase);
        foreach (var fact in projected ?? [])
            if (AuthorOwnerQuestionHold.TryParseBlocker(fact.AuthorOwnerQuestionBlocker) is { } hold)
                holds.TryAdd(fact.GoalId, hold);
        return holds;
    }

    private async Task<Dictionary<string, OwnerQuestionGoalFact>?> ReadGoalFactsAsync(
        Dictionary<string, GoalSummary> active, HashSet<string> requestGoals, CancellationToken cancellationToken)
    {
        // Rebuild from current membership so departed, terminal and missing rows leave no entry.
        var retained = new Dictionary<string, RetainedGoalFact>(StringComparer.Ordinal);
        var changed = new List<GoalId>();
        foreach (var (id, row) in active)
        {
            // An open request masks a waiting task in the SQLite projection.
            if (_goalFacts.TryGetValue(id, out var entry) && entry.UpdatedAt == row.UpdatedAt &&
                entry.HadOpenRequest == requestGoals.Contains(id))
                retained.Add(id, entry);
            else
                changed.Add(new GoalId(id));
        }

        var facts = retained.ToDictionary(pair => pair.Key, pair => pair.Value.Fact, StringComparer.Ordinal);
        if (changed.Count > 0)
        {
            var projected = await state.ListOwnerQuestionGoalFactsAsync(changed, cancellationToken);
            if (projected is null)
            {
                ClearGoalFacts();
                return null;
            }
            foreach (var fact in projected)
            {
                facts.Add(fact.GoalId, fact);
                // Repair uses completed requests too, which the open list cannot validate.
                if (fact.StatusAfterWaitRepair is null)
                    retained.Add(fact.GoalId, new(active[fact.GoalId].UpdatedAt, requestGoals.Contains(fact.GoalId), fact));
            }
        }
        _goalFacts = retained;
        return facts;
    }

    private GoalId[] SelectGoalIds(IReadOnlyList<GoalSummary> metadata,
        HashSet<string> requestGoals, IReadOnlyDictionary<string, OwnerQuestionGoalFact> facts)
    {
        return metadata.Where(item => requestGoals.Contains(item.Id) || _terminalHolds.ContainsKey(item.Id) ||
                facts.TryGetValue(item.Id, out var fact) && (fact.HasStewardOwnerQuestion || fact.HasRepairableHumanWait))
            .Select(item => new GoalId(item.Id)).Distinct().ToArray();
    }

    private async Task RefreshTerminalHoldsAsync(IReadOnlyList<GoalSummary> terminal,
        CancellationToken cancellationToken)
    {
        var terminalIds = terminal.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in _terminalUpdatedAt.Keys.Where(id => !terminalIds.Contains(id)).ToArray())
            _terminalUpdatedAt.Remove(id);
        foreach (var id in _terminalHolds.Keys.Where(id => !terminalIds.Contains(id)).ToArray())
            _terminalHolds.Remove(id);
        var changedTerminalIds = terminal.Where(item =>
                !_terminalUpdatedAt.TryGetValue(item.Id, out var updatedAt) || updatedAt != item.UpdatedAt)
            .Select(item => item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changedTerminalIds.Count > 0)
        {
            // Unchanged terminal goals reuse the session cache; changed rows replace even removed holds.
            var holds = await state.ListTerminalOwnerQuestionHoldsAsync(
                changedTerminalIds.Select(id => new GoalId(id)).ToArray(), cancellationToken);
            foreach (var id in changedTerminalIds) _terminalHolds.Remove(id);
            foreach (var hold in holds.Where(hold => changedTerminalIds.Contains(hold.GoalId)))
                _terminalHolds[hold.GoalId] = new OwnerQuestionCandidate(new OwnerQuestion(hold.Identity, hold.GoalId,
                    OwnerQuestionKind.StewardHold, StewardQuestionText(hold.Blocker)), hold.StartedAt);
            foreach (var item in terminal.Where(item => changedTerminalIds.Contains(item.Id)))
                _terminalUpdatedAt[item.Id] = item.UpdatedAt;
        }
    }

    private static bool IsTerminal(string status) =>
        Enum.TryParse<GoalStatus>(status, ignoreCase: true, out var parsed) &&
        parsed is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded;

    private static OwnerQuestionCandidate RequestCandidate(HumanInputRequest request, AuthorOwnerQuestionHold? author, Goal? goal)
    {
        var matches = author?.Names(OperatorAnswerTargetKind.HumanInput, request.Id.Value) == true;
        return new(new OwnerQuestion(request.Id.Value, request.GoalId.Value, OwnerQuestionKind.HumanInput,
            request.Question, BlastRadius: matches ? author!.BlastRadius : null,
            ProposedDefault: matches && string.IsNullOrWhiteSpace(request.SuggestedDefaultAnswer)
                ? author!.Recommendation : request.SuggestedDefaultAnswer,
            AuthorPending: !matches && goal is not null && ConductorAuthorItems.IsAuthorOfferedHumanInput(request, goal),
            AuthorReason: matches ? author!.Reason : null), request.RequestedAt,
            HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind));
    }

    private static string StewardQuestionText(string blocker)
    {
        const string marker = "question=";
        var start = blocker.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return blocker;
        start += marker.Length;
        var end = blocker.IndexOf(" evidence=[", start, StringComparison.Ordinal);
        return (end < 0 ? blocker[start..] : blocker[start..end]).Trim();
    }
}
