using System.Collections.Immutable;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleViewModelBuilder(IOrchestratorStateQueries state,
    IOwnerQuestionSource questions, IConductorLiveness liveness, IOwnerGoalEpicLookup epics, TimeProvider clock,
    Func<OwnerConductEvent, OwnerActivityTestEvidence?>? testEvidence = null, Func<string, string?>? gateMotion = null,
    Func<DateTimeOffset?>? latestTick = null,
    Func<IReadOnlyDictionary<string, string>, OwnerConsoleGateProgress?>? gateProgress = null,
    OwnerConsoleRefreshGoalSnapshots? snapshots = null,
    Func<Goal, (string? Candidate, IReadOnlyList<GoalOperationJournalEntry> Attempts)?>? candidateGate = null,
    Func<string?>? decisionsMarker = null, Func<string?>? boardMarker = null,
    Func<string?>? epicMarker = null, OwnerConsoleRefreshPolicy? policy = null, OwnerConsoleLoopOptions? options = null)
{
    internal const int MaxActivityItems = 100;
    internal const int RecentTerminalTitleRows = 200;
    internal const int TitlePrefixChars = 1024;
    private readonly OwnerConsoleGoalTitleCache _titles = new();
    private IReadOnlyDictionary<string, AgentRole> _roles = new Dictionary<string, AgentRole>();
    private IReadOnlyDictionary<string, Goal> _goals = new Dictionary<string, Goal>();
    private readonly object _observationGate = new();
    private readonly OwnerNeedsYouLedger _attention = new();
    private readonly Dictionary<string, bool> _previousHolds = new();
    private readonly List<OwnerConductEvent> _observed = [];
    private readonly OwnerConsoleDecisionProjection _decisionProjection = new();
    private readonly OwnerConsoleDecisionMarker _decisionMarker = new(decisionsMarker);
    private ImmutableArray<OwnerConsoleEscalationRow> _escalations = [];
    private string? _boardVersion;
    private IReadOnlyList<GoalSummary>? _metadata;
    private IReadOnlyCollection<Goal>? _boardGoals;
    private (Goal Goal, OwnerConsoleBoardSortKey Key, string Title)[]? _ranked;
    private string? _epicVersion;
    private string[] _epicIds = [];
    private IReadOnlyDictionary<string, string>? _epicTitles;
    internal (int Goals, int Roles, int Numbers, int Holds, int Titles) Retained =>
        (_goals.Count, _roles.Count, _decisionProjection.RetainedNumbers, _previousHolds.Count, _titles.Titles.Count);

    internal Task<(ImmutableArray<OwnerConsoleDecision> Decisions, int Hidden)> ReadDecisionsAsync(
        CancellationToken cancellationToken, bool force = false, bool independent = false) =>
        // Independent reads precede the board generation and validate their own
        // source observation. Shared-generation callers retain the earlier-board guard.
        _decisionProjection.ReadAsync(questions, independent ? new(decisionsMarker) : _decisionMarker, cancellationToken, force, live =>
        {
            lock (_observationGate) _attention.Observe(live, clock.GetUtcNow());
        });

    internal OwnerConsoleViewModel WithDecisions(OwnerConsoleViewModel model,
        ImmutableArray<OwnerConsoleDecision> decisions, int hidden) =>
        OwnerConsoleDecisionProjection.Apply(model, decisions, hidden, _escalations);

    internal async Task<OwnerConsoleViewModel> BuildAsync(OwnerConsoleViewInputs inputs,
        CancellationToken cancellationToken = default)
    {
        var mode = ObservePolicy();
        var (decisions, hidden) = await ReadDecisionsAsync(cancellationToken);
        var model = await BuildBoardAsync(cancellationToken, false, mode);
        var evidence = new OwnerActivityEvidenceLoader(testEvidence).Resolve(inputs.RecentEvents);
        return WithActivity(WithDecisions(model, decisions, hidden), inputs, evidence);
    }

    internal ConductorBoardFillMode? ObservePolicy() => policy?.Observe();

    internal Task<OwnerConsoleViewModel> BuildBoardAsync(CancellationToken cancellationToken = default, bool force = false) =>
        BuildBoardAsync(cancellationToken, force, ObservePolicy());

    internal async Task<OwnerConsoleViewModel> BuildBoardAsync(CancellationToken cancellationToken, bool force,
        ConductorBoardFillMode? mode)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _decisionMarker.BeforeBoard();
        var version = boardMarker?.Invoke();
        var reuse = !force && version is not null && version == _boardVersion && _metadata is not null && _boardGoals is not null;
        if (!reuse)
        {
            _boardVersion = null;
            if (boardMarker is not null) snapshots?.Invalidate();
        }
        var metadata = reuse ? _metadata! : await state.ListGoalBoardRowsAsync(
            new(RecentTerminalTitleRows, TitlePrefixChars, BacklogIntakePlanner.TargetScopeHeadingLine), cancellationToken);
        if (!reuse)
        {
            _titles.Merge(metadata, force: boardMarker is not null);
            _titles.Retain(metadata.Select(row => row.Id), MaxActivityItems);
        }
        var now = clock.GetUtcNow();
        OwnerConsoleGateProgress? gate = null;
        try { gate = gateProgress?.Invoke(_titles.Titles); }
        catch { /* A failed observation must not block the board refresh. */ }
        var ids = metadata.Where(item => Enum.TryParse<GoalStatus>(item.Status, true, out var status) &&
                (IsActive(status) || status is GoalStatus.Failed or GoalStatus.Parked &&
                    (!DateTimeOffset.TryParse(item.UpdatedAt, out var updated) || now - updated <= TimeSpan.FromHours(24))))
            .Select(item => new GoalId(item.Id)).ToArray();
        snapshots?.Observe(metadata.Where(item => ids.Any(id => id.Value == item.Id)).ToArray());
        var board = ImmutableArray.CreateBuilder<OwnerConsoleBoardRow>();
        if (ids.Length > 0)
        {
            var loaded = reuse ? _boardGoals! : snapshots is null ? (await state.LoadGoalsAsync(ids, cancellationToken)).Goals :
                (await snapshots.LoadAsync(ids, cancellationToken)).Goals;
            if (!reuse)
            {
                // Retain roles for the tail's final read after a goal leaves the board.
                var goals = loaded.Concat(_goals.Values).DistinctBy(goal => goal.Id.Value)
                    .Take(loaded.Count + MaxActivityItems).ToDictionary(goal => goal.Id.Value);
                var roles = new Dictionary<string, AgentRole>();
                foreach (var task in goals.Values.SelectMany(goal => goal.Tasks))
                    roles[task.Id.Value] = task.RequiredRole;
                _roles = roles;
                _goals = goals;
                lock (_observationGate)
                {
                    foreach (var goal in loaded)
                    {
                        var hasHold = goal.CurrentHold is not null;
                        if (_previousHolds.GetValueOrDefault(goal.Id.Value) && !hasHold)
                            Observe(new(clock.GetUtcNow(), "owner-hold-cleared", goal.Id.Value, ""));
                        _previousHolds[goal.Id.Value] = hasHold;
                    }
                }
            }
            foreach (var id in _previousHolds.Keys.Where(id => !ids.Any(goal => goal.Value == id)).ToArray())
                _previousHolds.Remove(id);
            var rankedSource = reuse && _ranked is not null ? _ranked : loaded
                .Select(goal => (Goal: goal, Key: OwnerConsoleBoardSortKey.For(goal), Title: OwnerGoalTitle.Full(goal.Objective)))
                .OrderBy(item => item.Key).ToArray();
            var ranked = rankedSource.Where(item => ids.Contains(item.Goal.Id))
                .Where(item => IsActive(item.Goal.Status) || item.Key.Rank == OwnerConsoleAttention.RecentTerminal &&
                    item.Key.Since is { } at && now - at <= TimeSpan.FromHours(24)).ToArray();
            var epicIds = ranked.Select(item => item.Goal.Id.Value).ToArray();
            var epicVersion = epicMarker?.Invoke();
            var reuseEpics = !force && epicVersion is not null && epicVersion == _epicVersion &&
                _epicTitles is not null && _epicIds.SequenceEqual(epicIds);
            if (!reuseEpics) _epicVersion = null;
            var epicTitles = reuseEpics ? _epicTitles! :
                epicIds.Length == 0 ? new Dictionary<string, string>() : await epics.GetTitlesAsync(epicIds, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _epicVersion = epics.CanReuse && epicVersion is not null && epicVersion == epicMarker?.Invoke() ? epicVersion : null;
            _epicIds = epicIds;
            _epicTitles = epicTitles;
            _boardGoals = loaded;
            _ranked = rankedSource;
            var queuePosition = 0;
            var dependencyWaits = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (goal, key, title) in ranked)
            {
                var waitingForGate = key.Rank == OwnerConsoleAttention.WaitingForGate &&
                    gate?.ForAcceptanceQueueMember(goal.Id.Value) is null;
                var stage = OwnerConsoleStageDescriber.Describe(goal, key,
                    waitingForGate ? queuePosition + 1 : null,
                    now, gate, candidateGate, out var dependencyIds);
                if (dependencyIds is not null) dependencyWaits.Add(goal.Id.Value, dependencyIds);
                var passedHeld = stage.StartsWith("passed gate, held:", StringComparison.Ordinal) ||
                    stage.StartsWith("gate passed, landing held:", StringComparison.Ordinal);
                if (waitingForGate && !passedHeld) queuePosition++;
                if (key.Rank == OwnerConsoleAttention.GateRunning && (gate is null || gate.ForMember(goal.Id.Value) is not null) &&
                    gateMotion?.Invoke(goal.Id.Value) is { } motion &&
                    !string.IsNullOrWhiteSpace(motion)) stage += ", " + motion;
                var row = new OwnerConsoleBoardRow(Prefix(goal.Id.Value), epicTitles.GetValueOrDefault(goal.Id.Value, ""),
                    title, goal.Status.ToString(), stage,
                    Age(goal.Timeline.MaxBy(item => item.OccurredAt)?.OccurredAt), goal.Id.Value,
                    key.Rank == OwnerConsoleAttention.RecentTerminal, OwnerConsolePriorityText.Column(goal),
                    OwnerConsolePriorityText.Warning(goal, []))
                    { SortKey = key, StageWithoutQuestion = stage, IsPassedGateHeld = passedHeld };
                foreach (var line in stage.Split('\n'))
                    board.Add(row with { Stage = line, StageWithoutQuestion = line });
            }
            OwnerConsoleStageDescriber.ResolveDependencyStages(board, loaded, dependencyWaits, now, gate, candidateGate);
        }
        else
        {
            _boardGoals = []; _ranked = []; _previousHolds.Clear();
            _goals = _goals.Values.Take(MaxActivityItems).ToDictionary(goal => goal.Id.Value);
            _roles = _goals.Values.SelectMany(goal => goal.Tasks).DistinctBy(task => task.Id.Value)
                .ToDictionary(task => task.Id.Value, task => task.RequiredRole);
        }
        cancellationToken.ThrowIfCancellationRequested();
        _metadata = metadata;
        _boardVersion = version is not null && version == boardMarker?.Invoke() ? version : null;
        DateTimeOffset? tick = null;
        try { tick = latestTick?.Invoke(); }
        catch { /* An unavailable tick must not prevent status refresh or produce a stale alarm. */ }
        return new(new(liveness.IsRunning(), board.Where(row => !row.Dimmed).Select(row => row.GoalId).Distinct().Count(), 0, 0, null, 0,
            board.Count(row => row.Dimmed && row.State == nameof(GoalStatus.Failed)), tick, BoardFillMode: mode), [], board.ToImmutable(), [], Gate: gate);
    }

    internal OwnerConsoleViewModel WithPanes(OwnerConsoleViewModel model, OwnerConsoleViewInputs inputs) =>
        OwnerConsolePaneRefresh.Apply(model, inputs, clock, _titles.Titles, gateProgress, latestTick, liveness, gateMotion);

    internal OwnerConsoleViewModel WithActivity(OwnerConsoleViewModel model, OwnerConsoleViewInputs inputs,
        IReadOnlyDictionary<OwnerConductEvent, OwnerActivityTestEvidence?>? evidence = null)
    {
        var planned = OwnerConsoleStopClassifier.Classify(inputs.RecentEvents);
        OwnerConductEvent[] observed;
        OwnerAttentionObservation[] attention;
        lock (_observationGate) { observed = _observed.ToArray(); attention = _attention.Snapshot(); }
        var routing = new OwnerOperatorEscalationRouting(clock.GetUtcNow(),
            (options ?? OwnerConsoleLoopOptions.Default).OperatorEscalationBound, liveness.IsRunning() == ConductorLiveness.NotRunning);
        var activity = OwnerActivityNarrator.Narrate(inputs.RecentEvents.Concat(observed)
            .Select(item => OwnerGoalLifecycleEvent.WithRole(item, _roles)), Title, out var restart, out var routedEscalations,
            evidence is null ? null : item => evidence.GetValueOrDefault(item), attention, item =>
            {
                var matches = _goals.Values.Where(goal => item.GoalId is not null &&
                    goal.Id.Value.StartsWith(item.GoalId, StringComparison.OrdinalIgnoreCase)).ToArray();
                return matches.Length == 1 ? OwnerConsoleGoalDetailFormatter.Finding(matches[0], item) : null;
            }, inputs.RestartContext, routing).ToImmutableArray();
        // Narration visits the oldest escalation first.
        _escalations = routedEscalations.Select(item => (Prefix: OwnerEventFields.Prefix(item.GoalId), item.Timestamp))
            .Where(item => item.Prefix.Length > 0)
            .DistinctBy(item => item.Prefix, StringComparer.OrdinalIgnoreCase)
            .Select(item => new OwnerConsoleEscalationRow(item.Prefix,
                $"{item.Prefix} operator escalation unhandled {OwnerConsoleLandingBlockerText.Age(item.Timestamp, routing.Now)}"))
            .ToImmutableArray();
        model = OwnerConsoleDecisionProjection.WithEscalations(model, _escalations);
        return model with { Activity = activity,
            Board = model.Board.Select(row => !row.IsForeign && !row.IsDiagnostic && _goals.TryGetValue(row.GoalId, out var goal)
                ? row with { Priority = OwnerConsolePriorityText.Column(goal),
                    PriorityWarning = OwnerConsolePriorityText.Warning(goal, inputs.RecentEvents) } : row).ToImmutableArray(),
            Status = model.Status with
            { LastEventAge = Age(inputs.LastConductEvent), PlannedStopReason = planned?.Reason,
                PlannedStopAt = planned?.At, LandedToday = inputs.LandedToday, Restart = restart } };
    }

    private void Observe(OwnerConductEvent item)
    {
        _observed.Add(item);
        if (_observed.Count > MaxActivityItems) _observed.RemoveAt(0);
    }

    internal OwnerConductEvent EnrichEvent(OwnerConductEvent item) => OwnerGoalLifecycleEvent.WithRole(item, _roles);

    private string Title(string? id) => _titles.Title(id);

    internal static string Prefix(string id) => id[..Math.Min(8, id.Length)];

    private TimeSpan? Age(DateTimeOffset? timestamp) => timestamp is null ? null :
        TimeSpan.FromTicks(Math.Max(0, (clock.GetUtcNow() - timestamp.Value).Ticks));

    private static bool IsActive(GoalStatus status) => status is not
        (GoalStatus.Parked or GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded);
}
