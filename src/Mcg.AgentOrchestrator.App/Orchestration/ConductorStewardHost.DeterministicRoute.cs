using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorStewardHost
{
    private readonly ConductorStewardDeterministicRoute _deterministicRoute;

    private Task<string> StartRound(ConductorStewardTrigger trigger, string worktree)
    {
        var output = ApplyDeterministicRoute(_kernel!, trigger, worktree);
        return output is null
            ? Task.Run(() => _model.DispatchAsync(trigger, worktree, _shutdown.Token), _shutdown.Token)
            : Task.FromResult(output);
    }

    internal string? ApplyDeterministicRoute(
        AgentOrchestratorKernel kernel, ConductorStewardTrigger trigger, string worktree)
    {
        var goal = trigger.Kind == ConductorStewardTriggerKind.PlannerOutputContractRejected
            ? kernel.Goals.FirstOrDefault(item => item.Id.Value == trigger.GoalId)
            : null;
        var brief = goal?.AuthoritativeBrief.Text;
        if (goal is null || brief is null ||
            _deterministicRoute.TryBuildBriefRevision(trigger, worktree, brief) is not { } revision)
            return _deterministicRoute.TryBuild(trigger, worktree);

        try
        {
            kernel.ReviseGoalBrief(goal.Id, brief + "\n\n" + revision.BriefLine, "Steward planned test classes");
        }
        catch (Exception error) when (error is GoalBriefRevisionNotAllowedException or
            GoalBriefRevisionNoChangeException or RenderedPromptPlaceholderBriefException)
        {
            Record(trigger, "brief-revision", "brief-revision-refused", null);
            return revision.FallbackOutput;
        }
        Record(trigger, "brief-revision", "brief-revised", null);
        return revision.RouteOutput;
    }
}
