using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class GroupedGateSupport
{
    internal static ConductorGroupedGateAttempt SaveAttempt(
        ConductorGroupedGateAttemptCoordinator coordinator, string root, string kind)
    {
        var attempt = coordinator.Create(kind, [], new string('a', 40), new string('b', 40),
            "manifest", "test-gate", root, ConductorAutonomyPolicy.Conservative) with
        {
            OwnerProcessId = 222, OwnerProcessStartedAt = DateTimeOffset.UnixEpoch,
            OwnerExecutablePath = "C:\\dotnet.exe"
        };
        ConductorGroupedGateAttemptCoordinator.Save(attempt);
        return attempt;
    }

    internal static ConductorDriver LandingDriver(Action? onDispatch = null)
    {
        var landedIds = new HashSet<string>(StringComparer.Ordinal);
        return ConductorBatchLoopTestsShared.MakeDriver(
            dispatchAndStart: _ => { onDispatch?.Invoke(); return DispatchStartOutcome.Started(); },
            getFacts: goal => landedIds.Contains(goal.Id.Value)
                ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                : new GoalLifecycleFacts(WorkspaceExists: true),
            land: goal =>
            {
                landedIds.Add(goal.Id.Value);
                return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                    new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ => ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"]);
    }

    internal static ConductorSelfRelaunchResult Handoff() =>
        new(true, null, null, ConductorLoopHandoffResult.StartedProcess(333, "out", "err"));
}
