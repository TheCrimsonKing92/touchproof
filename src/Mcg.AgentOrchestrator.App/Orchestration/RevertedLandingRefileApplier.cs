using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class RevertedLandingRefileApplier(
    OrchestratorWorkspace workspace, GoalCreationOperatorIntentHandler goalCreation)
{
    internal bool Apply(AgentOrchestratorKernel kernel, OperatorIntentRecord intent, out string summary)
    {
        var payload = ReadPayload(intent);
        var requestKey = $"{OperatorIntentVerbs.RevertedLandingRefile}-{payload.FailedLandingCommit.Trim().ToLowerInvariant()}";
        var requests = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        try
        {
            if (requests.Get(requestKey) is { State: GoalIntakeRequestStates.Created or GoalIntakeRequestStates.Failed } receipt)
            {
                // The standard replay path also restores the working goal and retries pending effects.
                return goalCreation.Apply(kernel, new(requestKey, receipt.Fingerprint, "full", "", null,
                    ["goal", "--request-key", requestKey], null, [], true), out summary);
            }

            var source = ResolveSource(kernel, payload.RevertedGoalPrefix);
            var objective = source.Objective + "\n\n## Reusable commits" +
                string.Concat(payload.ReusableCommits.Select(commit => $"\n- {commit}"));
            var epic = new PortfolioStore(workspace.PortfolioStorePath)
                .GetGoalMembershipAsync(source.Id.Value).GetAwaiter().GetResult()?.EpicId;
            var agents = AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
            // A brief can start with CLI flag syntax. Pass it through the ordinary brief-file path.
            var briefPath = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("goal-creation"), $"{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(briefPath, objective);
                IReadOnlyList<string> arguments = epic is null
                    ? ["goal", "--brief-file", briefPath, "--request-key", requestKey]
                    : ["goal", "--brief-file", briefPath, "--request-key", requestKey, "--epic", epic];
                var request = GoalIntakeRequestMapper.Map(arguments, workspace, agents)!;
                request.Reserve(requests);
                return goalCreation.Apply(kernel, new(requestKey, request.Fingerprint, request.Mode, objective,
                    request.RequestedEpicId, arguments, null, agents, true), out summary);
            }
            finally
            {
                File.Delete(briefPath);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            throw new GoalCreationIntentDeferredException(ex);
        }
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
            throw Reject("goal-missing", $"prefix={prefix}");
        if (ids.Length > 1)
            throw Reject("goal-ambiguous", $"prefix={prefix}");

        var source = kernel.Goals.FirstOrDefault(goal => !goal.IsMetadataOnly &&
            string.Equals(goal.Id.Value, ids[0], StringComparison.OrdinalIgnoreCase));
        if (source is null && repository?.LoadGoalAsync(new GoalId(ids[0])).GetAwaiter().GetResult() is { } snapshot)
            source = Goal.FromSnapshot(snapshot);
        if (source is null)
            throw Reject("goal-missing", $"prefix={prefix}");
        if (source.Status != GoalStatus.Completed)
            throw Reject("goal-not-completed", $"prefix={prefix} status={source.Status}");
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
            throw Reject("payload-invalid", "reason=invalid-json");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.RevertedGoalPrefix) ||
            string.IsNullOrWhiteSpace(payload.FailedLandingCommit) || string.IsNullOrWhiteSpace(payload.RevertCommit) ||
            payload.ReusableCommits is null || payload.ReusableCommits.Any(commit => commit is null))
            throw Reject("payload-invalid", "reason=missing-field");
        if (intent.IdempotencyKey != RevertedLandingRefileIntent.KeyFor(payload.FailedLandingCommit))
            throw Reject("payload-invalid", "reason=unexpected-key");
        return payload;
    }

    private static InvalidOperationException Reject(string reason, string detail) =>
        new($"{OperatorIntentVerbs.RevertedLandingRefile}-{reason} {detail}");
}
