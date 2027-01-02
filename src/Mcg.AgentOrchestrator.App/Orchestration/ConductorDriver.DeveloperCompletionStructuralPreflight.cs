using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    private readonly DeveloperCompletionStructuralPreflightMemo _structuralPreflightMemo = new();
    private Func<string, DeveloperCompletionStructuralFindings> _runDeveloperCompletionStructuralPreflight =
        path => DeveloperCompletionStructuralPreflight.Evaluate(path);
    private Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, RetryCorrectionObligation?, TaskSpec>? _retryDeveloperAfterStructuralPreflight;
    private AgentOrchestratorKernel? _testerCompletionKernel;
    private Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec> RetryDeveloperWithAcceptedFeedback =>
        _retryDeveloperAfterStructuralPreflight is { } retry
            ? (goalId, taskId, message, kind, cause) => retry(goalId, taskId, message, kind, cause, null) : _retryTask;
    private Func<string, string, string, TestFirstScopeResult> _readTestFirstScope = TestFirstScopeCheck.Read;
    internal void OverrideTestFirstScopeReaderForTests(Func<string, string, string, TestFirstScopeResult> read) =>
        _readTestFirstScope = read ?? throw new ArgumentNullException(nameof(read));
    private TimeSpan _developerCompletionStructuralPreflightBound = BoundedStructuralPreflight.DefaultBound;
    internal void ConfigureDeveloperCompletionStructuralPreflightRetry(AgentOrchestratorKernel kernel, ConductorConflictIntegration? integration = null)
    {
        _testerCompletionKernel = kernel;
        _retryDeveloperAfterStructuralPreflight = (goalId, taskId, message, retryRoundKind, cause, obligation) =>
            kernel.RetryTaskAutomatically(goalId, taskId, message, cause,
                retryRoundKind: retryRoundKind, authoritativeRetryFeedback: true, obligation: obligation);
        if (integration is null) return;
        _conflictIntegration = integration;
        _integrateMainBeforeDeveloperDispatch = integration.IntegrateMainBeforeDeveloperDispatch;
    }

    internal void OverrideDeveloperCompletionStructuralPreflightForTests(
        Func<string, DeveloperCompletionStructuralFindings> run,
        TimeSpan bound)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (bound <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(bound), bound, "The pre-check bound must be positive.");

        _runDeveloperCompletionStructuralPreflight = run;
        _developerCompletionStructuralPreflightBound = bound;
    }

    internal bool TryRunDeveloperCompletionStructuralPreflight(
        Goal goal,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState,
        out ConductorAdvanceResult result)
    {
        result = default!;
        if (fromState != GoalLifecycleState.WorkspaceReady || _executionDirectory is null) return false;

        if (TestFirstScopeCheck.SelectCheckpoint(goal) is { } checkpoint)
        {
            var author = goal.Tasks.First(task => task.RequiredRole == AgentRole.Developer);
            var scope = ConductorTickStepLedger.MeasureWalkSubstep("candidate-test-first-scope", () => _readTestFirstScope(GoalWorktrees.WorktreePath(_executionDirectory, goal.Id), _integrationBranch, author.Id.Value));
            if (scope.Outcome != TestFirstScopeCheck.ScopeOutcome.Skipped)
                scope = TestFirstScopeCheck.Evaluate(checkpoint.Kind, scope.AuthorChanges, scope.ImplementerTouchedAuthoredPaths);
            var repeat = TestFirstScopeCheck.IsRepeat(goal, checkpoint.Developer.Id);
            var scopeNote = $"test-first scope check {scope.Outcome.ToString().ToLowerInvariant()}: {scope.Message}";
            _recordTaskNote(goal.Id, checkpoint.Developer.Id, scopeNote);
            if (scope.Outcome == TestFirstScopeCheck.ScopeOutcome.Failed)
            {
                if (!repeat) return RetryDeveloperAfterPreflight(goal, checkpoint.Developer, scopeNote, goalPrefix, policy, out result);
                var decision = scope.RepeatedDecision(checkpoint.Developer.Id);
                var escalated = Escalate(goal, goalPrefix, policy, fromState, decision.Reason);
                result = escalated with { Outcome = ((ConductorAdvanceOutcome.Escalated)escalated.Outcome) with { Decision = decision } };
                return true;
            }
        }

        if (TesterStageApplicability.FindPreflightTasks(goal) is not { } preflightTasks) return false;
        var (testerTask, developerTask) = preflightTasks;
        if (ConductorTickStepLedger.MeasureWalkSubstep("candidate-conflict-validate", () => _conflictIntegration?.Validate(goal)) is { } conflictReason)
        { result = Escalate(goal, goalPrefix, policy, fromState, conflictReason); return true; }

        var worktreePath = GoalWorktrees.WorktreePath(_executionDirectory, goal.Id);
        if (!Directory.Exists(worktreePath)) return false;

        var candidateSha = ConductorTickStepLedger.ObserveWalkSubstepCandidate(_getPreReviewCandidateSha(goal)?.Trim());
        if (ConductorTickStepLedger.MeasureWalkSubstep("candidate-pretester-evidence-index", () => PreTesterEvidenceIndexLines.Latest(goal, testerTask.Id, candidateSha))?.Outcome == "started")
        {
            return TryRunPreTesterDeferredEvidence(
                goal, developerTask, testerTask, worktreePath, candidateSha!, goalPrefix, policy, fromState, out result);
        }

        var (requiresMainRetry, mainDiagnostic) = ConductorTickStepLedger.MeasureWalkSubstep("candidate-main-drift-check", () => MainDriftDeveloperRoute.CheckDispatchedMain(goal, developerTask.Id, worktreePath, candidateSha));
        if (requiresMainRetry)
        {
            _recordTaskNote(goal.Id, developerTask.Id, mainDiagnostic);
            return RetryDeveloperAfterPreflight(goal, developerTask, mainDiagnostic, goalPrefix, policy, out result);
        }

        DeveloperCompletionStructuralFindings findings;
        try
        {
            findings = _structuralPreflightMemo.Run(goal.Id, worktreePath, _integrationBranch,
                _cohortWorkspace?.ProjectHomeDirectoryOrNull, () => _runDeveloperCompletionStructuralPreflight(worktreePath), _developerCompletionStructuralPreflightBound);
        }
        catch (Exception exception) when (exception is TimeoutException or JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = exception is TimeoutException
                ? $"exceeded {_developerCompletionStructuralPreflightBound.TotalMilliseconds:0} ms bound"
                : $"{exception.GetType().Name}: {exception.Message}";
            _recordTaskNote(goal.Id, developerTask.Id, $"developer-completion structural pre-check skipped: {reason}\n{mainDiagnostic}");
            return false;
        }

        var note = (findings.HasViolation ? "developer-completion structural pre-check failed: "
            : "developer-completion structural pre-check passed: ") + findings.Message;
        _recordTaskNote(goal.Id, developerTask.Id, note + "\n" + mainDiagnostic);
        if (!findings.HasViolation)
        {
            if (ConductorTickStepLedger.MeasureWalkSubstep("candidate-tester-not-applicable-complete", () => TesterStageApplicability.TryCompleteNotApplicable(
                    _testerCompletionKernel ?? _cohortKernel ?? _conductorTickKernel, goal, testerTask, worktreePath,
                    _integrationBranch, candidateSha, _utcNow)))
            {
                var refreshedGoal = GetCurrentGoal(goal);
                var nextState = GoalLifecycle.ResolveState(refreshedGoal, GetFacts(refreshedGoal));
                result = ExecuteDispatchAndStart(refreshedGoal, goalPrefix, policy, nextState);
                return true;
            }

            return TryRunPreTesterDeferredEvidence(
                goal, developerTask, testerTask, worktreePath, candidateSha,
                goalPrefix, policy, fromState, out result);
        }

        return RetryDeveloperAfterPreflight(goal, developerTask, note, goalPrefix, policy, out result, findings.CorrectionFor(candidateSha));
    }

    private bool RetryDeveloperAfterPreflight(Goal goal, TaskSpec developerTask, string note,
        string goalPrefix, ConductorAutonomyPolicy policy, out ConductorAdvanceResult result, RetryCorrectionObligation? obligation = null)
    {
        if (_retryDeveloperAfterStructuralPreflight is { } retry) retry(goal.Id, developerTask.Id, note, RetryRoundKind.Mechanical, RetryCause.NewSourceFinding, obligation);
        else _retryTask(goal.Id, developerTask.Id, note, RetryRoundKind.Mechanical, RetryCause.NewSourceFinding);
        var refreshedGoal = GetCurrentGoal(goal);
        var retryState = GoalLifecycle.ResolveState(refreshedGoal, GetFacts(refreshedGoal));
        result = ExecuteDispatchAndStart(refreshedGoal, goalPrefix, policy, retryState);
        return true;
    }
}
