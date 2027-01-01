using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliReadOnlyCommandRunner
{
    internal static bool IsReadOnlyCommand(IReadOnlyList<string> args) =>
        CliProviderConnectionsCommand.IsListing(args) ||
        CliFleetAttentionQueryCommand.IsCommand(args) ||
        CliFleetCapacityQueryCommand.IsCommand(args) ||
        EpicOutcomeMigrationProposals.IsCommand(args) ||
        CliFailureClustersQueryCommand.IsFailureClustersQueryCommand(args) ||
        CliStorageHealthQueryCommand.IsStorageHealthQueryCommand(args) ||
        CliGateStatsQueryCommand.IsGateStatsQueryCommand(args) ||
        CliBuildAttributionQueryCommand.IsBuildAttributionQueryCommand(args) ||
        CliOperatorIntentCoverageQueryCommand.IsIntentCoverageQueryCommand(args) ||
        CliRemoteExecutorsQueryCommand.IsCommand(args) ||
        CliRoundValueQueryCommand.IsRoundValueQueryCommand(args) ||
        CliBoardSimulateQueryCommand.IsBoardSimulateQueryCommand(args) ||
        GoalBoardCommand.IsBoardCommand(args) ||
        TrialCompareCliCommand.RequiresHistoricalState(args) ||
        CliTaskQueryCommand.IsTaskQueryCommand(args) ||
        CliFindingQueryCommand.IsFindingQueryCommand(args) ||
        CliTimelineQueryCommand.IsTimelineQueryCommand(args) ||
        CliGoalReportQueryCommand.IsGoalReportQueryCommand(args) ||
        CliSingleGoalReportQueryCommand.IsSingleGoalReportQueryCommand(args) ||
        CliStatusJsonQueryCommand.IsStatusJsonCommand(args) ||
        CliStatusQueryCommand.IsStatusQueryCommand(args) ||
        CliReadinessQueryCommand.IsReadinessQueryCommand(args) ||
        WhyCommand.IsCommand(args) ||
        CliGoalEventsQueryCommand.IsGoalEventsQueryCommand(args) ||
        CliGateStatusJsonQueryCommand.IsGateStatusJsonCommand(args) ||
        CliAttentionShowJsonQueryCommand.IsAttentionShowJsonCommand(args) ||
        CliAttentionJsonQueryCommand.IsAttentionJsonCommand(args) ||
        CliAttentionQueryCommand.IsAttentionQueryCommand(args) ||
        CliNextFullQueryCommand.IsNextFullQueryCommand(args) ||
        CliNextAutonomyQueryCommand.IsNextAutonomyQueryCommand(args) ||
        CliGoalsEpicQueryCommand.IsGoalsEpicQueryCommand(args) ||
        CliEpicPlanQueryCommand.IsEpicPlanQueryCommand(args) ||
        CliInspectionQueryCommand.IsInspectionQueryCommand(args) ||
        CliBacklogQueryCommand.IsBacklogQueryCommand(args) ||
        CliMonitorGoalQueryCommand.IsMonitorGoalQueryCommand(args) ||
        CliProvenanceQueryCommand.IsProvenanceQueryCommand(args) ||
        CliBoardSnapshotQueryCommand.IsBoardSnapshotQueryCommand(args) ||
        IsBoardSnapshotReportCommand(args);

    private static bool IsBoardSnapshotReportCommand(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || CliCommandHelp.IsCommandSpecificHelp(args))
            return false;

        return args[0].ToLowerInvariant() switch
        {
            "backlog-premise-check" => true,
            "cross-goal-start-plan" => args.Count == 1 ||
                (args.Count == 2 && args[1].Equals(
                    SubscriptionPromptCostGuard.CliConfirmationFlag, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    internal static bool TryExecute(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateRepository,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal,
        out bool changed,
        IClock? diagnosticsClock = null,
        Func<long?, IReadOnlyList<OrchestratorArtifactRegistry.Entry>>? storageHealthEntries = null)
    {
        if (CliProviderConnectionsCommand.IsListing(args))
        {
            Environment.ExitCode = CliProviderConnectionsCommand.ExecuteListingAsync(args, workerProfiles, stateRepository,
                new ProviderConnectionStatusAdapters(workspace.RootDirectory), Console.Out, Console.Error).GetAwaiter().GetResult();
            changed = false;
            return true;
        }
        if (CliFleetCapacityQueryCommand.IsCommand(args))
        {
            Environment.ExitCode = CliFleetCapacityQueryCommand.ExecuteAsync(args, workspace.RootDirectory,
                workspace.TenantName, Orchestration.OrchestratorProjectRegistry.CreateDefault(), Console.Out,
                workspace).GetAwaiter().GetResult();
            changed = false;
            return true;
        }
        if (CliFleetAttentionQueryCommand.IsCommand(args))
        {
            Environment.ExitCode = CliFleetAttentionQueryCommand.ExecuteAsync(args, workspace.RootDirectory,
                workspace.TenantName, Orchestration.OrchestratorProjectRegistry.CreateDefault(), Console.Out,
                workspace).GetAwaiter().GetResult();
            changed = false;
            return true;
        }
        if (EpicOutcomeMigrationProposals.IsCommand(args)) { EpicOutcomeMigrationProposals.Execute(args, workspace); changed = false; return true; }
        if (CliFailureClustersQueryCommand.IsFailureClustersQueryCommand(args)) { CliFailureClustersQueryCommand.Execute(args, workspace); changed = false; return true; }
        if (CliStorageHealthQueryCommand.IsStorageHealthQueryCommand(args))
        {
            CliStorageHealthQueryCommand.Execute(args, workspace, storageHealthEntries);
            changed = false;
            return true;
        }
        if (CliGateStatsQueryCommand.IsGateStatsQueryCommand(args)) { CliGateStatsQueryCommand.Execute(args, workspace); changed = false; return true; }
        if (CliBuildAttributionQueryCommand.IsBuildAttributionQueryCommand(args)) { CliBuildAttributionQueryCommand.Execute(args, workspace); changed = false; return true; }
        if (CliOperatorIntentCoverageQueryCommand.IsIntentCoverageQueryCommand(args)) { CliOperatorIntentCoverageQueryCommand.Execute(args, workspace); changed = false; return true; }
        if (CliRemoteExecutorsQueryCommand.IsCommand(args)) { CliRemoteExecutorsQueryCommand.Execute(args, workspace); changed = false; return true; }
        if (CliRoundValueQueryCommand.IsRoundValueQueryCommand(args)) { CliRoundValueQueryCommand.Execute(args, stateRepository, workspace); changed = false; return true; }
        if (CliBoardSimulateQueryCommand.IsBoardSimulateQueryCommand(args)) { CliBoardSimulateQueryCommand.Execute(args, workspace.OrchestratorDirectory, Console.Out, Console.Error, DateTimeOffset.UtcNow); changed = false; return true; }
        if (GoalBoardCommand.IsBoardCommand(args))
        {
            GoalBoardCommand.Run(args, stateRepository, workspace);
            changed = false;
            return true;
        }

        if (TrialCompareCliCommand.RequiresHistoricalState(args))
        {
            changed = ExecuteHistoricalTrialCompare(
                args,
                stateRepository,
                workspace,
                ref agents,
                providers,
                ref workerProfiles);
            return true;
        }

        if (CliFindingQueryCommand.IsFindingQueryCommand(args))
        {
            CliFindingQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            changed = false;
            return true;
        }

        if (CliTaskQueryCommand.IsTaskQueryCommand(args))
        {
            CliTaskQueryCommand.Execute(
                args,
                stateRepository,
                workspace,
                providers,
                ref agents,
                ref workerProfiles,
                ref currentGoal);
            changed = false;
            return true;
        }

        if (CliTimelineQueryCommand.IsTimelineQueryCommand(args))
        {
            CliTimelineQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            changed = false;
            return true;
        }

        if (CliGoalReportQueryCommand.IsGoalReportQueryCommand(args))
        {
            CliGoalReportQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            changed = false;
            return true;
        }

        if (CliSingleGoalReportQueryCommand.IsSingleGoalReportQueryCommand(args))
        {
            CliSingleGoalReportQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal, diagnosticsClock);
            changed = false;
            return true;
        }

        if (CliStatusJsonQueryCommand.IsStatusJsonCommand(args))
        {
            CliStatusJsonQueryCommand.Execute(args, stateRepository, workspace);
            changed = false;
            return true;
        }

        if (CliStatusQueryCommand.IsStatusQueryCommand(args))
        {
            CliStatusQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            changed = false;
            return true;
        }

        if (CliReadinessQueryCommand.IsReadinessQueryCommand(args))
        {
            CliReadinessQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            changed = false;
            return true;
        }

        if (WhyCommand.IsCommand(args))
        {
            WhyCommand.Execute(args, stateRepository, workspace, diagnosticsClock?.UtcNow);
            changed = false;
            return true;
        }

        if (CliGoalEventsQueryCommand.IsGoalEventsQueryCommand(args))
        {
            CliGoalEventsQueryCommand.Execute(args, stateRepository, workspace);
            changed = false;
            return true;
        }

        if (CliGateStatusJsonQueryCommand.IsGateStatusJsonCommand(args))
        {
            CliGateStatusJsonQueryCommand.Execute(workspace: workspace);
            changed = false;
            return true;
        }

        if (CliAttentionShowJsonQueryCommand.IsAttentionShowJsonCommand(args))
        {
            CliAttentionShowJsonQueryCommand.Execute(args, stateRepository, workspace);
            changed = false;
            return true;
        }

        if (CliAttentionJsonQueryCommand.IsAttentionJsonCommand(args))
        {
            CliAttentionJsonQueryCommand.Execute(args, stateRepository, workspace);
            changed = false;
            return true;
        }

        if (CliAttentionQueryCommand.IsAttentionQueryCommand(args) &&
            CliAttentionQueryCommand.TryExecute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal))
        {
            changed = false;
            return true;
        }

        if (CliNextFullQueryCommand.IsNextFullQueryCommand(args) &&
            CliNextFullQueryCommand.TryExecute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal, diagnosticsClock))
        {
            changed = false;
            return true;
        }

        if (CliNextAutonomyQueryCommand.IsNextAutonomyQueryCommand(args) &&
            CliNextAutonomyQueryCommand.TryExecute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal, diagnosticsClock))
        {
            changed = false;
            return true;
        }

        if (CliGoalsEpicQueryCommand.IsGoalsEpicQueryCommand(args))
        {
            CliGoalsEpicQueryCommand.Execute(args, workspace);
            changed = false;
            return true;
        }

        if (CliEpicPlanQueryCommand.IsEpicPlanQueryCommand(args))
        {
            CliEpicPlanQueryCommand.Execute(args, workspace);
            changed = false;
            return true;
        }

        if (CliInspectionQueryCommand.IsInspectionQueryCommand(args))
        {
            CliInspectionQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles);
            changed = false;
            return true;
        }

        if (CliBacklogQueryCommand.IsBacklogQueryCommand(args))
        {
            CliBacklogQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles);
            changed = false;
            return true;
        }

        if (CliMonitorGoalQueryCommand.IsMonitorGoalQueryCommand(args))
        {
            CliMonitorGoalQueryCommand.Execute(args, stateRepository, workspace, agents, workerProfiles, diagnosticsClock);
            changed = false;
            return true;
        }

        if (CliProvenanceQueryCommand.IsProvenanceQueryCommand(args))
        {
            CliProvenanceQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles);
            changed = false;
            return true;
        }

        if (CliBoardSnapshotQueryCommand.IsBoardSnapshotQueryCommand(args) || IsBoardSnapshotReportCommand(args))
        {
            CliBoardSnapshotQueryCommand.Execute(args, stateRepository, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            changed = false;
            return true;
        }

        changed = false;
        return false;
    }

    internal static bool ExecuteHistoricalTrialCompare(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateRepository,
        OrchestratorWorkspace workspace,
        ref IReadOnlyList<AgentDefinition> agents,
        IModelProviderRegistry providers,
        ref WorkerProfileCatalog workerProfiles)
    {
        var commandKernel = new AgentOrchestratorKernel();
        Goal? commandCurrentGoal = null;
        var changed = CliCommandDispatcher.ExecuteCommand(
            args,
            commandKernel,
            workspace,
            ref agents,
            providers,
            ref workerProfiles,
            ref commandCurrentGoal,
            reloadKernelForGoals: requestedGoalIds => stateRepository.LoadGoalsAsync(
                requestedGoalIds.Select(goalId => new GoalId(goalId)).ToArray()).GetAwaiter().GetResult());
        if (changed)
        {
            throw new InvalidOperationException("Historical trial comparison attempted to mutate orchestrator state through its read-only route.");
        }

        return false;
    }
}
