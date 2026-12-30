using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoardFillCliGoalIntake(
    OrchestratorWorkspace workspace, GoalCreationOperatorIntentHandler? goalCreation = null)
    : IBoardFillGoalIntake, IRevertedLandingGoalIntake
{
    public string? FindCreatedGoal(string requestKey)
    {
        var receipt = new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(requestKey);
        return receipt?.State == GoalIntakeRequestStates.Created && receipt.GoalId is { } id &&
            ReadGoals().Any(goal => goal.Id.Value == id) ? id : null;
    }

    public bool HasPendingCreation(string requestKey) =>
        new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(requestKey)?.State == GoalIntakeRequestStates.StillCommitting;

    public string? CommitRefusal(string requestKey) =>
        BoardFillCommitFailure.Refusal(new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(requestKey));

    public BoardFillIntakeResult File(BoardFillIntakeRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var store = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        var before = store.Get(request.RequestKey);
        Exception? failure = null;
        try { Execute(request.Arguments, allowTerminalSourceClaimTakeover: true, boardFillItem: request.CommitPrecondition); }
        catch (Exception exception) { failure = exception; }
        var receipt = store.Get(request.RequestKey);
        // Use the intake's own durable receipt, never Console.SetOut (which is process-wide).
        var stdout = receipt is null ? "" : JsonSerializer.Serialize(new
        {
            kind = "goal-intake-receipt", requestKey = receipt.RequestKey, state = receipt.State,
            createdAt = receipt.CreatedAt, updatedAt = receipt.UpdatedAt, goalId = receipt.GoalId,
            failureCode = receipt.FailureCode, failureDetail = receipt.FailureDetail,
            stdoutPath = receipt.StdoutPath, stderrPath = receipt.StderrPath
        });
        var created = receipt?.State == GoalIntakeRequestStates.Created && receipt.GoalId is not null &&
            ReadGoals().Any(goal => goal.Id.Value == receipt.GoalId);
        // A post-commit delivery exception does not undo a goal. Other faults (including payload
        // conflicts on an already-created key) must not be mistaken for a successful replay.
        if (created && (failure is null || before?.State != GoalIntakeRequestStates.Created &&
                failure.Message.StartsWith("GOAL_CREATE_DELIVERY_INCOMPLETE", StringComparison.Ordinal)))
            return new(before?.State == GoalIntakeRequestStates.Created ? "replayed" : "filed",
                receipt!.GoalId, stdout, failure?.ToString() ?? "", 0, failure is null ? "ok" : "delivery-incomplete");
        if (failure is null && receipt?.State == GoalIntakeRequestStates.StillCommitting)
            return new("pending", null, stdout, "", 0, "intake-pending");
        if (BoardFillCommitFailure.Refusal(receipt) is { } reason)
            return new("failed", null, stdout, failure?.ToString() ?? reason, 1, reason);
        return new("failed", null, stdout, failure?.ToString() ?? receipt?.FailureDetail ?? "No completed goal intake receipt.",
            1, "intake-failed");
    }

    bool IRevertedLandingGoalIntake.Apply(AgentOrchestratorKernel kernel, string requestKey,
        Func<RevertedLandingIntakeSource> resolveSource, out string summary)
    {
        // The workspace intent is already claimed by the tick. Submit its keyed creation
        // directly to the handler so it can commit and acknowledge the goal in this tick.
        var handler = goalCreation ?? throw new InvalidOperationException("Goal creation intent services are unavailable.");
        var requests = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        if (requests.Get(requestKey) is { State: GoalIntakeRequestStates.Created or GoalIntakeRequestStates.Failed } receipt)
        {
            return handler.Apply(kernel, new(requestKey, receipt.Fingerprint, "full", "", null,
                ["goal", "--request-key", requestKey], null, [], true), out summary);
        }

        var source = resolveSource();
        var agents = AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
        var briefPath = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("goal-creation"), $"{Guid.NewGuid():N}.txt");
        try
        {
            System.IO.File.WriteAllText(briefPath, source.Objective);
            IReadOnlyList<string> arguments = ["goal", "--brief-file", briefPath, "--request-key", requestKey];
            if (!string.IsNullOrWhiteSpace(source.BacklogItemId))
            {
                var coverage = source.Coverage ?? SourceBacklogCoverage.Full;
                arguments = [.. arguments, "--backlog-item", source.BacklogItemId,
                    "--backlog-coverage", coverage.ToString().ToLowerInvariant()];
            }

            var backlogItem = CliCommandHandlers.ResolveSourceBacklogItem(workspace, arguments, source.Objective);

            var portfolio = System.IO.File.Exists(workspace.PortfolioStorePath)
                ? PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath)
                : null;
            if (backlogItem is null || portfolio?.GetBacklogMembershipAsync(backlogItem.Id).GetAwaiter().GetResult() is null)
            {
                var epicId = portfolio?.GetGoalMembershipAsync(source.GoalId).GetAwaiter().GetResult()?.EpicId;
                if (epicId is null)
                    throw new RevertedLandingRefileApplier.RejectedException(
                        RevertedLandingRefileApplier.RejectionCode.SourceGoalEpicMissing,
                        $"goal={source.GoalId} backlogItem={backlogItem?.Id ?? "none"}");
                arguments = [.. arguments, "--epic", epicId];
            }

            var request = GoalIntakeRequestMapper.Map(arguments, workspace, agents)!;
            request.Reserve(requests);
            return handler.Apply(kernel, new(requestKey, request.Fingerprint, request.Mode, request.Objective,
                request.RequestedEpicId, arguments, null, agents, true), out summary);
        }
        finally
        {
            System.IO.File.Delete(briefPath);
        }
    }

    public BoardFillIntakeResult Depend(string goalId, string dependencyGoalId, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            Execute(["goal-depends", goalId, "--on", dependencyGoalId]);
            var applied = ReadGoals().Single(goal => goal.Id.Value == goalId)
                .DependsOn.Any(dependency => dependency.Value == dependencyGoalId);
            return new(applied ? "applied" : "failed", goalId,
                applied ? $"Dependency set: {BoardFillFiledEvent.Id8(goalId)} depends on {BoardFillFiledEvent.Id8(dependencyGoalId)}" : "",
                applied ? "" : "Dependency was not persisted.", applied ? 0 : 1);
        }
        catch (Exception exception) { return new("failed", goalId, "", exception.ToString(), 1); }
    }

    internal BoardFillGoalBoard ReadBoard()
    {
        var goals = ReadGoals();
        return new(goals.Count(goal => !goal.IsTerminal), goals.Where(goal => goal.SourceBacklogItemId is not null && !goal.IsTerminal)
            .Select(goal => goal.SourceBacklogItemId!).ToHashSet(StringComparer.Ordinal));
    }

    private IReadOnlyCollection<Goal> ReadGoals() => SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
        .LoadAsync().GetAwaiter().GetResult().Goals;

    private void Execute(IReadOnlyList<string> args, bool allowTerminalSourceClaimTakeover = false,
        BoardFillItemPrecondition? boardFillItem = null)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
        var profiles = WorkerProfileStore.Load(workspace.WorkerProfilePath);
        Goal? currentGoal = null;
        _ = CliPersistentStateRunner.ExecuteCommand(args, new SqliteOrchestratorStateRepository(workspace.SqliteStatePath),
            workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref currentGoal,
            allowTerminalSourceClaimTakeover: allowTerminalSourceClaimTakeover, boardFillItem: boardFillItem);
    }
}
