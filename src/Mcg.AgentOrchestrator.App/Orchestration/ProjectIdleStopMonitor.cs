using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ProjectIdleStopMonitor(TimeSpan window, TimeProvider clock)
{
    internal const string EventName = "PROJECT_IDLE_STOPPED";
    internal const string EventKind = "project-idle-stop";
    private readonly TimeSpan _window = window > TimeSpan.Zero
        ? window
        : throw new ArgumentOutOfRangeException(nameof(window));
    private long? _idleSince;
    private bool _requested;
    private TimeSpan? _pending;

    internal static ProjectIdleStopMonitor? CreateFor(
        OrchestratorWorkspace? workspace, TimeSpan window, TimeProvider clock, OrchestratorHome? home, bool watchingProject) =>
        watchingProject && workspace is { IsProjectScoped: true } &&
        (home ?? OrchestratorHome.ResolveForProcess()).IsRegisteredNonHome(workspace)
            ? new ProjectIdleStopMonitor(window, clock)
            : null;

    internal TimeSpan? Observe(int? nonTerminalGoals, int? readyBacklogItems, IReadOnlyList<string>? blockers)
    {
        if (_requested) return null;
        if (nonTerminalGoals != 0 || readyBacklogItems != 0 || blockers is not { Count: 0 })
        {
            _idleSince = null;
            return null;
        }

        if (_idleSince is not { } since)
        {
            _idleSince = clock.GetTimestamp();
            return null;
        }

        var elapsed = clock.GetElapsedTime(since);
        if (elapsed < _window) return null;
        _requested = true;
        return elapsed;
    }

    internal void ObserveTick(OrchestratorWorkspace workspace, AgentOrchestratorKernel kernel, ConductorDriver driver,
        bool stateReadable, Func<IReadOnlyList<string>> readBlockers, Func<string, bool>? recordIdleStop,
        Func<bool> observeDrain, Action writeDrain, Action<string> emit, int tick)
    {
        var goals = kernel.Goals.Count(goal => !ConductorWorkingSet.IsTerminalGoal(goal));
        var ready = stateReadable && goals == 0 ? ReadReadyBacklog(workspace, kernel, driver) : null;
        var blockers = ready == 0 ? readBlockers() : null;
        _pending = Observe(goals, ready, blockers) ?? _pending;
        if (_pending is not { } duration || blockers is not { Count: 0 }) return;

        var name = workspace.ProjectName;
        try
        {
            if (observeDrain()) return;
            var persisted = recordIdleStop is null
                ? OrchestratorProjectRegistry.CreateDefault().MarkIdleStopped(name)
                : recordIdleStop(name);
            if (!persisted) return;

            if (!observeDrain())
            {
                writeDrain();
                observeDrain();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            var warning = ConductorDiagnosticText.SanitizeReason($"Project idle stop for {name} will retry: {ex.Message}");
            emit($"POLICY_WARNING tick={tick} message={warning}");
            return;
        }

        _pending = null;
        emit(FormattableString.Invariant(
            $"{EventName} project={ConductorDiagnosticText.SanitizeField(name)} idleMinutes={duration.TotalMinutes} projectIdleStopMinutes={_window.TotalMinutes}"));
    }

    private static int? ReadReadyBacklog(OrchestratorWorkspace workspace, AgentOrchestratorKernel kernel, ConductorDriver driver)
    {
        try
        {
            var path = workspace.BacklogStorePath;
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { return 0; }
            catch (DirectoryNotFoundException) { return 0; }

            using var session = new SqliteReadSession(path);
            var backlog = BoardFillSchedulingSnapshot.Read(session.Connection, [], DateTimeOffset.UnixEpoch, []);
            var claims = new SourceBacklogClaimStore(workspace.SqliteStatePath);
            var goals = kernel.Goals.ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);
            BacklogPrerequisiteOwner FindOwner(string id)
            {
                try
                {
                    var owner = claims.ResolveClaim(kernel, id);
                    if (owner is null) return new(null);
                    if (goals.TryGetValue(owner.OwnerGoalId, out var goal)) return new(goal);
                    throw new InvalidDataException("A backlog prerequisite owner is missing from project state.");
                }
                catch (LegacySourceBacklogOwnerAmbiguousException) { return new(null, true); }
            }

            return BoardFillReadyItemSelector.EvaluateCandidates(backlog.Candidates, kernel.Goals.ToArray(),
                new HashSet<string>(StringComparer.Ordinal), item => BacklogDependencyReadiness.EvaluateWithPrerequisites(item,
                    id => goals.GetValueOrDefault(id),
                    id => backlog.Statuses.TryGetValue(id, out var status) ? (id, status) : null, FindOwner,
                    goal => GoalLifecycle.ResolveState(goal, driver.GetFacts(goal)).ToString()))
                .Count(candidate => candidate.Ready.Eligible);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or
            ArgumentException or InvalidOperationException or FormatException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
