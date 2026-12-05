using System.Text;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceArtifactOwnerBackfillReport
{
    internal static string Render(AcceptanceArtifactOwnerBackfill.Outcome outcome)
    {
        var inventory = outcome.Inventory;
        var attributable = outcome.Attributable;
        var share = inventory.Files == 0 ? 0m : attributable.Files * 100m / inventory.Files;
        var report = new StringBuilder("acceptance-artifact-owner-backfill\n");
        AppendTotal("inventory", inventory);
        AppendTotal("attributable", attributable);
        report.Append(FormattableString.Invariant($"attributable-share={share:0.00}%\n"));
        AppendTotal("published", outcome.Published);
        AppendTotal("already-recorded", outcome.AlreadyRecorded);
        AppendTotal("unattributable", outcome.Unattributable);
        AppendTotal("unattributable ambiguous-declared", outcome.AmbiguousDeclared);
        AppendTotal("unattributable undeclared", outcome.Undeclared);
        AppendTotal("unattributable failed", outcome.Failed);
        AppendTotal("conflicting-records", new AcceptanceArtifactOwnerBackfill.CategoryTotal(
            outcome.ConflictingRecords.Count, outcome.ConflictingRecords.Sum(record => record.AllocatedBytes)));
        foreach (var record in outcome.ConflictingRecords)
            report.Append(FormattableString.Invariant(
                $"conflicting-record allocated-bytes={record.AllocatedBytes} path={record.Path}\n"));

        return report.ToString();

        void AppendTotal(string label, AcceptanceArtifactOwnerBackfill.CategoryTotal total) =>
            report.Append(FormattableString.Invariant($"{label} files={total.Files} allocated-bytes={total.AllocatedBytes}\n"));
    }
}
