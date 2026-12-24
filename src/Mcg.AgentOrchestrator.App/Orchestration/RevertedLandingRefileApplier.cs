using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class RevertedLandingRefileApplier(
    OrchestratorWorkspace workspace, GoalCreationOperatorIntentHandler goalCreation)
{
    private static readonly Regex OpeningBacklogReference = new(
        @"\A\s*\(?\s*backlog\s+([0-9a-f]{8,64})\s*\)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
            var agents = AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
            // A brief can start with CLI flag syntax. Pass it through the ordinary brief-file path.
            var briefPath = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("goal-creation"), $"{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(briefPath, objective);
                IReadOnlyList<string> arguments = ["goal", "--brief-file", briefPath, "--request-key", requestKey];
                var sourceBacklogItemId = source.SourceBacklogItemId;
                BacklogItem? backlogItem;
                if (!string.IsNullOrWhiteSpace(sourceBacklogItemId))
                {
                    arguments = [.. arguments, "--backlog-item", sourceBacklogItemId];
                    backlogItem = BacklogItemIdPrefixResolver.Resolve(workspace.BacklogStorePath, sourceBacklogItemId, explicitFlag: true);
                }
                else
                {
                    var briefBacklogPrefix = OpeningBacklogReference.Match(objective).Groups[1].Value;
                    backlogItem = BacklogItemIdPrefixResolver.Resolve(workspace.BacklogStorePath, briefBacklogPrefix, explicitFlag: false);
                }

                if (backlogItem is not null)
                {
                    var coverage = source.SourceBacklogCoverage ?? SourceBacklogCoverage.Full;
                    arguments = [.. arguments, "--backlog-coverage", coverage.ToString().ToLowerInvariant()];
                }

                var portfolio = File.Exists(workspace.PortfolioStorePath)
                    ? PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath)
                    : null;
                var backlogMembership = backlogItem is null
                    ? null
                    : portfolio?.GetBacklogMembershipAsync(backlogItem.Id).GetAwaiter().GetResult();
                if (backlogMembership is null)
                {
                    var sourceEpicId = portfolio?.GetGoalMembershipAsync(source.Id.Value).GetAwaiter().GetResult()?.EpicId;
                    if (sourceEpicId is null)
                        throw new RejectedException(RejectionCode.SourceGoalEpicMissing,
                            $"goal={source.Id.Value} backlogItem={backlogItem?.Id ?? "none"}");
                    arguments = [.. arguments, "--epic", sourceEpicId];
                }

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
