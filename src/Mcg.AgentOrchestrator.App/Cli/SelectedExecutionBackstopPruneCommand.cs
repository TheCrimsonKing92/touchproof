using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class SelectedExecutionBackstopPruneCommand
{
    internal static bool? TryExecute(string command, IReadOnlyList<string> parts, CliExecutionContext context)
    {
        if (command != "selected-execution-backstop-prune")
            return null;

        var confirm = parts.Count == 2 && CliCommandHandlers.HasCliConfirmation(parts, "--confirm-prune");
        if (parts.Count != 1 && !confirm)
            throw new ArgumentException(CliCommandHelp.SelectedExecutionBackstopPruneUsage);

        var dbPath = context.Workspace.RunEventStorePath;
        var pruner = new SelectedExecutionBackstopSnapshotPruner(new(dbPath, ensureSchema: false));
        if (!confirm)
        {
            var plan = pruner.BuildAsync().GetAwaiter().GetResult();
            Console.WriteLine("selected-execution-backstop-prune status=preview");
            Console.WriteLine($"db={dbPath}");
            Console.WriteLine($"snapshotRows={plan.SnapshotRows} snapshotPayloadBytes={plan.SnapshotPayloadBytes} retainedSequence={plan.RetainedSequence?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
            Console.WriteLine($"prunableSnapshotRows={plan.PrunableRows} prunablePayloadBytes={plan.PrunablePayloadBytes}");
            Console.WriteLine(plan.NothingToPrune ? "nothing-to-prune" : "Re-run with --confirm-prune to apply.");
            return false;
        }

        var committedRows = 0;
        var committedPayloadBytes = 0L;
        SelectedExecutionBackstopSnapshotPrunePlan appliedPlan;
        RunEventTypePruneResult result;
        try
        {
            (appliedPlan, result) = pruner.ApplyAsync(batch =>
            {
                committedRows += batch.RowsDeleted;
                committedPayloadBytes += batch.PayloadBytes;
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"selected-execution-backstop-prune status=failed prunedRows={committedRows} prunedPayloadBytes={committedPayloadBytes}");
            throw new InvalidOperationException($"Backstop snapshot prune failed: {ex.Message}", ex);
        }

        Console.WriteLine($"selected-execution-backstop-prune status=applied prunedRows={result.RowsDeleted} prunedPayloadBytes={result.PayloadBytes} batches={result.BatchesCompleted} retainedSequence={appliedPlan.RetainedSequence?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
        if (result.RowsDeleted == 0)
            Console.WriteLine("nothing-to-prune");
        return false;
    }
}
