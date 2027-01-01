using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliAttentionJsonQueryCommand
{
    internal static bool IsAttentionJsonCommand(IReadOnlyList<string> args) =>
        args.Count is 2 or 3 or 4 && args[0].Equals("attention", StringComparison.OrdinalIgnoreCase) &&
        (args.Count == 2 && args[1] == "--json" ||
         args.Count == 3 && args[1].Equals("list", StringComparison.OrdinalIgnoreCase) && args[2] == "--json" ||
         IsSummaryCommand(args)) &&
        !CliCommandHelp.IsCommandSpecificHelp(args);

    private static bool IsSummaryCommand(IReadOnlyList<string> args) =>
        args.Count == 4 && args[1].Equals("list", StringComparison.OrdinalIgnoreCase) &&
        (args[2] == "--summary" && args[3] == "--json" || args[2] == "--json" && args[3] == "--summary");

    internal static void Execute(IReadOnlyList<string> args, IOrchestratorStateQueries stateQueries,
        OrchestratorWorkspace workspace, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        var summary = IsSummaryCommand(args);
        var context = AttentionJsonReadContext.ReadAsync(stateQueries, workspace,
            (time ?? TimeProvider.System).GetUtcNow(), new AttentionProjectionReadOptions(!summary),
            cancellationToken).GetAwaiter().GetResult();
        var unlinkedGoals = UnlinkedGoalAttentionView.Rows(context.GoalFacts, workspace.PortfolioStorePath);
        var costGoalOutcomes = CostGoalOutcomeAttentionView.Read(
            (context.GoalFacts ?? []).Where(goal => goal.Status == GoalStatus.Completed).Select(goal => goal.GoalId),
            workspace.OrchestratorDirectory);
        Console.WriteLine(summary
            ? AttentionAgentReadView.RenderSummary(context.Waits, context.Items, time,
                context.ProviderHolds, context.OwnerQuestions, context.PostLandingDuties, context.Goals, context.AmendmentHolds,
                unlinkedGoals, costGoalOutcomes)
            : RenderList(context, time, unlinkedGoals, costGoalOutcomes, compact: true));
    }

    internal static string RenderList(AttentionJsonReadContext context, TimeProvider? time,
        object[] unlinkedGoals, IReadOnlyList<CostGoalOutcomeAttentionView.Row> costGoalOutcomes, bool compact)
    {
        var compaction = compact ? GlobalAttentionJsonCompaction.Compute(context) : null;
        return AttentionAgentReadView.Render(compaction?.Waits ?? context.Waits, context.Items, time,
            context.ProviderHolds, goals: context.Goals, gateEvidence: compaction?.GateEvidence ?? context.GateEvidence,
            ownerQuestions: context.OwnerQuestions, postLandingDuties: context.PostLandingDuties,
            amendmentHolds: context.AmendmentHolds, unlinkedGoals: unlinkedGoals, costGoalOutcomes: costGoalOutcomes,
            compaction: compaction, evidenceTranscriptionHolds: context.EvidenceTranscriptionHolds,
            evidenceTranscriptionReleases: context.EvidenceTranscriptionReleases);
    }
}
