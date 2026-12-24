using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class RevertedLandingRefileApplier(
    OrchestratorWorkspace workspace, IRevertedLandingGoalIntake intake)
{
    [JsonConverter(typeof(JsonStringEnumConverter<RejectionCode>))]
    internal enum RejectionCode
    {
        [JsonStringEnumMemberName("reverted-landing-refile-goal-missing")]
        SourceGoalMissing,
        [JsonStringEnumMemberName("reverted-landing-refile-goal-ambiguous")]
        SourceGoalAmbiguous,
        [JsonStringEnumMemberName("reverted-landing-refile-goal-not-completed")]
        SourceGoalNotCompleted,
        [JsonStringEnumMemberName("reverted-landing-refile-goal-epic-missing")]
        SourceGoalEpicMissing,
        [JsonStringEnumMemberName("reverted-landing-refile-payload-invalid")]
        InvalidPayload
    }

    internal sealed record Rejection(RejectionCode Code, string Diagnostic);

    internal sealed class RejectedException(RejectionCode code, string diagnostic) : Exception(diagnostic)
    {
        internal RejectionCode Code { get; } = code;
    }

    internal bool Apply(AgentOrchestratorKernel kernel, OperatorIntentRecord intent,
        out string summary, out string goalId, out string refiledEvent)
    {
        var payload = ReadPayload(intent);
        var requestKey = $"{OperatorIntentVerbs.RevertedLandingRefile}-{payload.FailedLandingCommit.Trim().ToLowerInvariant()}";
        try
        {
            var source = ResolveSource(kernel, payload.RevertedGoalPrefix);
            var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, integrationBranch: workspace.IntegrationBranch);
            var replacement = FindReplacement(writer.EventFilePath(source.Id), payload.FailedLandingCommit);
            bool replayed;
            if (replacement is not null)
            {
                goalId = replacement;
                summary = $"goal={goalId}.";
                replayed = true;
            }
            else
            {
                // A committed intake receipt skips this callback so a later tick can finish marking the source.
                replayed = intake.Apply(kernel, requestKey, () =>
                {
                    if (source.Status != GoalStatus.Completed)
                        throw new RejectedException(RejectionCode.SourceGoalNotCompleted, $"prefix={payload.RevertedGoalPrefix} status={source.Status}");
                    var objective = source.Objective + "\n\n## Reusable commits" +
                        string.Concat(payload.ReusableCommits.Select(commit => $"\n- {commit}"));
                    return new(source.Id.Value, objective, source.SourceBacklogItemId, source.SourceBacklogCoverage);
                }, out summary);
                goalId = ReadGoalId(summary);
                MarkSourceAwaitingDecision(kernel, writer, source.Id, payload, new GoalId(goalId));
            }
            refiledEvent = $"ACTIVATION_MAIN_REVERT_REFILED failedCommit={payload.FailedLandingCommit} revertedGoal={payload.RevertedGoalPrefix} newGoal={goalId}";
            return replayed;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            throw new GoalCreationIntentDeferredException(ex);
        }
    }

    private static string? FindReplacement(string path, string failedCommit)
    {
        if (!File.Exists(path))
            return null;

        foreach (var line in File.ReadLines(path))
        {
            if (!line.Contains("goal-landing-reverted", StringComparison.Ordinal))
                continue;
            using var document = JsonDocument.Parse(line);
            var entry = document.RootElement;
            if (entry.GetProperty("eventType").GetString() == "goal-landing-reverted" &&
                string.Equals(entry.GetProperty("failedLandingCommit").GetString()?.Trim(), failedCommit.Trim(), StringComparison.OrdinalIgnoreCase))
                return entry.GetProperty("replacementGoalId").GetString();
        }
        return null;
    }

    private void MarkSourceAwaitingDecision(AgentOrchestratorKernel kernel, IGoalLifecycleEventWriter writer,
        GoalId sourceId, RevertedLandingRefilePayload payload, GoalId replacementId)
    {
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var (state, change) = repository.TransactGoalStateAsync("RevertedLandingRefile", sourceId, MarkSource)
            .GetAwaiter().GetResult();

        if (kernel.Goals.Any(goal => goal.Id == sourceId))
            kernel.ReplaceGoalStateWithSnapshot(state.Goal, state.HumanInputRequests);
        if (change is { } committed)
            GoalStatusTransitionRecorder.Record(writer, committed.Change, committed.Site);
        if (state.Goal.Status == GoalStatus.WaitingForHuman)
            writer.AppendGoalLandingReverted(sourceId, payload.FailedLandingCommit, payload.RevertCommit, replacementId);

        Task<(bool, GoalStateSnapshot?, (GoalStateSnapshot, (GoalStatusChange Change, string Site)?))> MarkSource(
            GoalStateSnapshot? current, CancellationToken _)
        {
            if (current is null)
                throw new IOException("Reverted landing source disappeared during re-file.");

            // WaitingForHuman lets the operator reopen for re-landing or cancel to abandon the goal.
            (GoalStatusChange Change, string Site)? transition = null;
            var updated = current;
            if (current.Goal.Status == GoalStatus.Completed)
            {
                var goal = Goal.FromSnapshot(current.Goal);
                var request = new HumanInputRequest(HumanInputRequestId.New(), sourceId, null,
                    $"Landing {payload.FailedLandingCommit} was reverted by {payload.RevertCommit}. " +
                    $"Re-land through replacement goal {replacementId.Value} or abandon this goal?",
                    DateTimeOffset.UtcNow, HumanWaitKind.RecoveryChoice);
                transition = (goal.SetStatus(GoalStatus.WaitingForHuman), GoalStatusTransitionRecorder.RevertedLandingRefileAwaitLandingDecision);
                updated = new GoalStateSnapshot(goal.ToSnapshot(), [.. current.HumanInputRequests, request.ToSnapshot()]);
            }
            return Task.FromResult((transition.HasValue, (GoalStateSnapshot?)updated, (updated, transition)));
        }
    }

    private static string ReadGoalId(string summary)
    {
        const string prefix = "goal=";
        var token = summary.AsSpan().TrimStart();
        var separator = token.IndexOfAny(" ;\t\r\n");
        if (separator >= 0)
            token = token[..separator];
        if (token.Length <= prefix.Length || !token.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("REVERTED_LANDING_REFILE_GOAL_ID_MISSING");

        return token[prefix.Length..].ToString();
    }

    private Goal ResolveSource(AgentOrchestratorKernel kernel, string prefix)
    {
        var repository = File.Exists(workspace.SqliteStatePath)
            ? SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
            : null;
        var persisted = repository?.ListGoalIdStatusesAsync().GetAwaiter().GetResult() ?? [];
        var ids = kernel.Goals.Select(goal => goal.Id.Value).Concat(persisted.Select(goal => goal.Id))
            .Where(id => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (ids.Length == 0)
            throw new RejectedException(RejectionCode.SourceGoalMissing, $"prefix={prefix}");
        if (ids.Length > 1)
            throw new RejectedException(RejectionCode.SourceGoalAmbiguous, $"prefix={prefix}");

        var source = kernel.Goals.FirstOrDefault(goal => !goal.IsMetadataOnly &&
            string.Equals(goal.Id.Value, ids[0], StringComparison.OrdinalIgnoreCase));
        if (source is null && repository?.LoadGoalAsync(new GoalId(ids[0])).GetAwaiter().GetResult() is { } snapshot)
            source = Goal.FromSnapshot(snapshot);
        if (source is null)
            throw new RejectedException(RejectionCode.SourceGoalMissing, $"prefix={prefix}");
        return source;
    }

    private static RevertedLandingRefilePayload ReadPayload(OperatorIntentRecord intent)
    {
        RevertedLandingRefilePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<RevertedLandingRefilePayload>(intent.PayloadJson, OperatorIntentJson.Options);
        }
        catch (JsonException)
        {
            throw new RejectedException(RejectionCode.InvalidPayload, "reason=invalid-json");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.RevertedGoalPrefix) ||
            string.IsNullOrWhiteSpace(payload.FailedLandingCommit) || string.IsNullOrWhiteSpace(payload.RevertCommit) ||
            payload.ReusableCommits is null || payload.ReusableCommits.Any(commit => commit is null))
            throw new RejectedException(RejectionCode.InvalidPayload, "reason=missing-field");
        if (intent.IdempotencyKey != RevertedLandingRefileIntent.KeyFor(payload.FailedLandingCommit))
            throw new RejectedException(RejectionCode.InvalidPayload, "reason=unexpected-key");
        return payload;
    }
}
