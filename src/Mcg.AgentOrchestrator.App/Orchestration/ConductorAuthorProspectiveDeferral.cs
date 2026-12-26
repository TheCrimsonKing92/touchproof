using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Attempts = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorAuthorProspectiveDeferral
{
    internal static void Complete(ConductorAuthorItem item, ConductorAuthorClaimStore claims, ConductEventLogWriter conduct)
    {
        if (item.ForkKind != ConductorAuthorItems.ProspectiveEvidenceFork || item.EvidenceBasis is null)
            throw new InvalidOperationException($"Missing prospective evidence basis for {item.Identity}.");

        claims.Complete(item.Identity, "deferred");
        conduct.Append("author", item.GoalId,
            $"item={item.Identity} kind=defer reason=evidence-not-yet-available basis={item.EvidenceBasis}");
    }

    internal static string Basis(Goal goal, OrchestratorWorkspace? workspace = null)
    {
        string? head = null;
        if (workspace is not null && GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id) is { } worktree)
            head = ConductorDriver.TryResolveGitHead(worktree);
        head ??= goal.Tasks.SelectMany(task => task.DispatchHistory)
            .Where(record => !string.IsNullOrWhiteSpace(record.ResultCommit))
            .MaxBy(record => record.DispatchedAt)?.ResultCommit;

        var latest = Receipts(goal, workspace)
            .OrderByDescending(receipt => receipt.Time)
            .ThenByDescending(receipt => receipt.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        return $"{head ?? "none"}:{latest.Id ?? "none"}";
    }

    private static IEnumerable<(DateTimeOffset Time, string Id)> Receipts(Goal goal, OrchestratorWorkspace? workspace)
    {
        foreach (var task in goal.Tasks)
        {
            foreach (var review in task.PreReviewEvidenceHistory)
                if ((review.SourceAttemptId ?? review.EvidencePointer) is { Length: > 0 } id)
                    yield return (review.RecordedAt, id);
            foreach (var verification in task.VerificationHistory)
                foreach (var receipt in verification.FindingEvidenceReceipts ?? [])
                    yield return (verification.CompletedAt, receipt.ReceiptId);
        }

        foreach (var duty in goal.CriterionEvidenceObligations.Where(d => d.Owner == CriterionEvidenceOwner.Acceptance))
        {
            if (duty.ReceiptId is { } id)
                yield return (duty.RecordedAt, id);
            foreach (var prior in duty.PriorReceipts ?? [])
                if (prior.Owner == CriterionEvidenceOwner.Acceptance)
                    yield return (prior.RecordedAt, prior.ReceiptId);
        }
        if (goal.LatestAcceptanceFailure is { AttemptId: { } attemptId } failure)
            yield return (failure.OccurredAt, attemptId);

        if (workspace is null) yield break;
        var trainPath = Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db");
        if (File.Exists(trainPath))
            foreach (var receipt in MergeTrainAcceptanceStore.OpenReadOnly(trainPath).ReadReceiptsForGoal(goal.Id))
                yield return (receipt.CompletedAt, receipt.ReceiptId);

        var cohortPath = Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db");
        if (File.Exists(cohortPath))
            foreach (var receipt in CohortReceipts(cohortPath, goal.Id))
                yield return receipt;

        foreach (var family in new[] { "acceptance-gate-attempts", "pre-review-evidence-attempts" })
        {
            var directory = Path.Combine(workspace.OrchestratorDirectory, family, goal.Id.Value);
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*.attempt.json"))
            {
                var attempt = ReadAttempt(path);
                if (attempt is { CompletedAt: { } completed, Kind: Attempts.GateDispatchKind or Attempts.PreReviewEvidenceDispatchKind }
                    && attempt.GoalId == goal.Id.Value && Path.GetFileName(path) == $"{attempt.AttemptId}.attempt.json")
                    yield return (completed, attempt.FocusedEvidenceReceiptId ?? attempt.AttemptId);
            }
        }
    }

    // The landing query filters out failed and invalidated receipts, which can still answer a question.
    private static IEnumerable<(DateTimeOffset, string)> CohortReceipts(string path, GoalId goalId)
    {
        using var connection = SqliteStoreConnectionPolicy.Open(
            path, readOnly: true, durability: SqliteStoreDurability.PreserveDefaults,
            foreignKeys: false, operationTag: nameof(ConductorAuthorProspectiveDeferral));
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.completed_at, r.receipt_id FROM cohort_receipts r
            JOIN cohort_members m ON m.cohort_id = r.cohort_id WHERE m.goal_id = $goal
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetString(1));
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ConductorParallelAcceptanceAttempt? ReadAttempt(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"Cannot read Author evidence metadata {path}: {ex.Message}");
            return null;
        }
    }
}
