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
            var replayed = intake.Apply(kernel, requestKey, () =>
            {
                var source = ResolveSource(kernel, payload.RevertedGoalPrefix);
                var objective = source.Objective + "\n\n## Reusable commits" +
                    string.Concat(payload.ReusableCommits.Select(commit => $"\n- {commit}"));
                return new(source.Id.Value, objective, source.SourceBacklogItemId, source.SourceBacklogCoverage);
            }, out summary);
            goalId = ReadGoalId(summary);
            refiledEvent = $"ACTIVATION_MAIN_REVERT_REFILED failedCommit={payload.FailedLandingCommit} revertedGoal={payload.RevertedGoalPrefix} newGoal={goalId}";
            return replayed;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            throw new GoalCreationIntentDeferredException(ex);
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
        if (source.Status != GoalStatus.Completed)
            throw new RejectedException(RejectionCode.SourceGoalNotCompleted, $"prefix={prefix} status={source.Status}");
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
