namespace Mcg.AgentOrchestrator.App.Cli;

internal enum CliCommandCapability
{
    QueryOnly,
    Execution
}

internal static class CliCommandCapabilities
{
    private static readonly HashSet<string> QueryCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "tasks", "task", "verifications", "agents", "finding", "status", "goals", "monitor-goal", "monitor",
        "brief-export", "planner-evidence",
        "failure-clusters",
        "storage-health",
        "gate-stats",
        "build-attribution",
        "impact-replay",
        "intent-coverage",
        "remote-executors",
        "provider-connections",
        "round-value",
        "logs", "doctor", "tenant",
        "board-simulate",
        "epic-outcome-proposals",
        "epic-plan",
        "architecture", "config", "model-outcomes",
        "loop-health", "operator-inbox", "durations", "dispatch-value", "brief", "provenance",
        "backlog-list", "backlog-show", "backlog-similar", "goal-events", "why", "timeline",
        "owner-digest", "context-usage", "branch-report", "next", "readiness"
    };

    internal static IReadOnlySet<string> QueryOnlyVerbs => QueryCommands;

    public static CliCommandCapability Classify(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return CliCommandCapability.Execution;

        if (CliProviderConnectionsCommand.IsCommand(args))
            return CliProviderConnectionsCommand.IsListing(args) ? CliCommandCapability.QueryOnly : CliCommandCapability.Execution;

        return QueryCommands.Contains(args[0]) ||
               CliDriverUsageCommand.IsQuery(args) ||
               CliExperimentReplayCommand.IsQuery(args) ||
               CliFleetAttentionQueryCommand.IsCommand(args) ||
               CliFleetCapacityQueryCommand.IsCommand(args) ||
               CliGateStatusJsonQueryCommand.IsGateStatusJsonCommand(args) ||
               CliAttentionShowJsonQueryCommand.IsAttentionShowJsonCommand(args) ||
               CliAttentionJsonQueryCommand.IsAttentionJsonCommand(args) ||
               args.Count == 3 && args[0] == "conductor" && args[1] == "setup" && args[2] == "--plan" ||
               CliCommandHelp.IsCommandSpecificHelp(args)
            ? CliCommandCapability.QueryOnly
            : CliCommandCapability.Execution;
    }

}
