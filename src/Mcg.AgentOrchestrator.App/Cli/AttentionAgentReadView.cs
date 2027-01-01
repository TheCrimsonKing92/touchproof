using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class AttentionAgentReadView
{
    internal static string Render(IReadOnlyList<HumanInputRequest> waits,
        IReadOnlyList<CollaborationItem> items, TimeProvider? time = null,
        IReadOnlyList<ProviderUsageHoldRow>? providerHolds = null, IReadOnlyCollection<Goal>? goals = null,
        IReadOnlyList<AttentionGateEvidence>? gateEvidence = null,
        IReadOnlyList<OwnerQuestionHoldBlocker>? ownerQuestions = null,
        IReadOnlyList<AttentionPostLandingDuty>? postLandingDuties = null,
        IReadOnlyList<PlannerBriefAmendmentHoldAttentionView.Wait>? amendmentHolds = null,
        object[]? unlinkedGoals = null,
        IReadOnlyList<CostGoalOutcomeAttentionView.Row>? costGoalOutcomes = null,
        GlobalAttentionJsonCompaction? compaction = null,
        IReadOnlyList<AttentionEvidenceTranscriptionHoldView.Row>? evidenceTranscriptionHolds = null,
        IReadOnlyList<AttentionEvidenceTranscriptionHoldView.ReleaseRow>? evidenceTranscriptionReleases = null)
    {
        var renderTime = PostLandingFollowUpAttention.CaptureRenderTime(time);
        var payload = UnlinkedGoalAttentionView.WithRows(PostLandingFollowUpAttention.WithRows(WithPostLandingDuties(PlannerBriefAmendmentHoldAttentionView.WithRows(new Dictionary<string, object?>
            {
                ["waits"] = WaitRows(waits, amendmentHolds),
                ["gateEvidence"] = (gateEvidence ?? (goals ?? []).SelectMany(goal => goal.GateTestObligations
                    .Where(item => item.BriefVersion == goal.AuthoritativeBrief.Version)
                    .Select(item => new AttentionGateEvidence(goal.Id.Value, item))).ToArray())
                    .Select(row => new { goalId = row.GoalId, identity = row.Obligation.PlannerIdentity,
                        owner = "acceptance-gate", availability = "post-implementation", Selectors = row.Obligation.Selectors,
                        payload = row.Obligation.PlannerEvidence, nextAction = "Acceptance executes exact-candidate selectors" }).ToArray(),
                ["items"] = ItemRows(items),
                ["providerHolds"] = (providerHolds ?? []).Select(ProviderUsageHoldJson.Row).ToArray(),
                ["ownerQuestionHolds"] = OwnerQuestionRows(ownerQuestions, goals)
            }, amendmentHolds?.Select(wait => wait.Hold).ToArray()), DutyRows(postLandingDuties, goals)), waits, goals, renderTime.GetUtcNow()), unlinkedGoals);
        payload = CostGoalOutcomeAttentionView.WithRows(
            AttentionOperatorPreLandingEvidenceView.WithRows(payload, goals), costGoalOutcomes, includeCounts: false);
        if (evidenceTranscriptionHolds is { Count: > 0 })
            payload["evidenceTranscriptionHolds"] = evidenceTranscriptionHolds;
        if (evidenceTranscriptionReleases is { Count: > 0 })
            payload["evidenceTranscriptionReleases"] = evidenceTranscriptionReleases;
        compaction?.AddOmissions(payload);
        return AgentReadEnvelope.Serialize(AgentReadEnvelope.AttentionSchema, AgentReadEnvelope.AttentionSchemaVersion, payload,
            new JsonSerializerOptions(JsonSerializerDefaults.Web), renderTime);
    }

    internal static string RenderSummary(IReadOnlyList<HumanInputRequest> waits,
        IReadOnlyList<CollaborationItem> items, TimeProvider? time = null,
        IReadOnlyList<ProviderUsageHoldRow>? providerHolds = null,
        IReadOnlyList<OwnerQuestionHoldBlocker>? ownerQuestions = null,
        IReadOnlyList<AttentionPostLandingDuty>? postLandingDuties = null,
        IReadOnlyCollection<Goal>? goals = null,
        IReadOnlyList<PlannerBriefAmendmentHoldAttentionView.Wait>? amendmentHolds = null,
        object[]? unlinkedGoals = null,
        IReadOnlyList<CostGoalOutcomeAttentionView.Row>? costGoalOutcomes = null)
    {
        var renderedAt = (time ?? TimeProvider.System).GetUtcNow();
        return JsonSerializer.Serialize(new
        {
            schema = "mcg.attention-summary",
            schemaVersion = 1,
            generatedAt = renderedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            omittedSections = new[] { "gateEvidence" },
            payload = CostGoalOutcomeAttentionView.WithRows(UnlinkedGoalAttentionView.WithRows(PostLandingFollowUpAttention.WithRows(WithPostLandingDuties(PlannerBriefAmendmentHoldAttentionView.WithRows(new Dictionary<string, object?>
            {
                ["waits"] = WaitRows(waits, amendmentHolds),
                ["items"] = ItemRows(items),
                ["providerHolds"] = (providerHolds ?? []).Select(ProviderUsageHoldJson.Row).ToArray(),
                ["ownerQuestionHolds"] = OwnerQuestionRows(ownerQuestions, null)
            }, amendmentHolds?.Select(wait => wait.Hold).ToArray()), DutyRows(postLandingDuties, null)), waits, goals, renderedAt), unlinkedGoals),
                costGoalOutcomes, includeCounts: true)
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    internal static Dictionary<string, object?> WithPostLandingDuties(
        Dictionary<string, object?> payload, object[] duties)
    {
        // Schema 1's existing bytes and property order remain unchanged when no duty is pending.
        if (duties.Length > 0)
            payload.Add("postLandingDuties", duties);
        return payload;
    }

    internal static object[] DutyRows(IReadOnlyList<AttentionPostLandingDuty>? duties,
        IReadOnlyCollection<Goal>? goals) =>
        (duties ?? (goals ?? []).SelectMany(goal => goal.OutstandingPostLandingDuties
            .Select(item => new AttentionPostLandingDuty(goal.Id.Value, item))).ToArray())
        .Select(row => new
        {
            goalId = row.GoalId, obligationId = row.Obligation.Id,
            criterion = row.Obligation.Criterion, criterionVersion = row.Obligation.CriterionVersion,
            criterionNumber = row.Obligation.CriterionNumber, phase = row.Obligation.Phase.ToString(),
            state = row.Obligation.State.ToString(), owner = row.Obligation.Owner.ToString(),
            originalArtifact = row.Obligation.Publication?.CandidateRevision ?? row.Obligation.ExpectedCandidateSha,
            publication = row.Obligation.Publication, observationScope = row.Obligation.ObservationScope,
            nextAction = $"criterion-evidence-record --goal {row.GoalId} {row.Obligation.Id} operator <original-candidate> <receipt-id> \"{row.Obligation.RequiredScope}\" passed <detail> --observation-json <attributed-activation-and-observation>"
        }).ToArray();

    private static object[] WaitRows(IReadOnlyList<HumanInputRequest> waits,
        IReadOnlyList<PlannerBriefAmendmentHoldAttentionView.Wait>? amendmentHolds)
    {
        object[] rows = waits.Select(wait => new
        {
            id = wait.Id.Value,
            goalId = wait.GoalId.Value,
            taskId = wait.TaskId?.Value,
            kind = wait.Kind.ToString(),
            question = wait.Question,
            plannerIdentity = wait.PlannerIdentity,
            plannerEvidence = wait.PlannerEvidence,
            owner = wait.EvidenceOwner ?? "operator",
            availability = wait.PlannerEvidence?.Availability,
            nextAction = wait.ResumeCommand,
            requestedAt = wait.RequestedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            isAutoDefaultable = wait.IsAutoDefaultable,
            isDismissible = wait.IsDismissible,
            isAnswerRequired = GateOwnedWaitLabel.IsAnswerRequired(wait),
            isGateOwned = GateOwnedWaitLabel.IsGateOwned(wait),
            isExternallyBlocked = wait.IsExternallyBlocked,
            resumeCommand = wait.ResumeCommand
        }).ToArray();

        if (amendmentHolds is not { Count: > 0 }) return rows;

        var openIds = waits.Select(wait => wait.Id).ToHashSet();
        return rows.Concat(amendmentHolds
            .Where(wait => !openIds.Contains(wait.Hold.RequestId))
            .Select(wait =>
            {
                var hold = wait.Hold;
                var request = wait.Request;
                var commands = hold.NextCommands();
                return new
                {
                    id = hold.RequestId.Value,
                    goalId = hold.GoalId.Value,
                    taskId = hold.TaskId.Value,
                    kind = request.Kind.ToString(),
                    state = PlannerBriefAmendmentRevisionPendingHold.State,
                    criterionIndex = hold.CriterionIndex,
                    requestedBriefVersion = hold.RequestedBriefVersion,
                    currentBriefVersion = hold.CurrentBriefVersion,
                    question = request.Question,
                    plannerIdentity = request.PlannerIdentity,
                    plannerEvidence = request.PlannerEvidence,
                    owner = "operator",
                    availability = request.PlannerEvidence?.Availability,
                    nextAction = commands,
                    requestedAt = wait.RequestedAt,
                    isAutoDefaultable = request.IsAutoDefaultable,
                    isDismissible = request.IsDismissible,
                    isAnswerRequired = request.IsAnswerRequired,
                    isExternallyBlocked = request.IsExternallyBlocked,
                    resumeCommand = commands
                };
            })).ToArray();
    }

    private static object[] ItemRows(IReadOnlyList<CollaborationItem> items) =>
        items.Select(item => new
        {
            id = item.Id,
            type = item.Type.ToString(),
            goalId = item.GoalId,
            status = item.Status.ToString(),
            subject = item.Subject,
            body = item.Body,
            correlationKey = item.CorrelationKey,
            raisedAt = item.RaisedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
        }).ToArray();

    private static object[] OwnerQuestionRows(IReadOnlyList<OwnerQuestionHoldBlocker>? ownerQuestions,
        IReadOnlyCollection<Goal>? goals) =>
        (ownerQuestions ?? (goals ?? [])
            .Where(goal => goal.Status is not (GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded))
            .Select(OwnerQuestionHoldBlocker.TryRead).OfType<OwnerQuestionHoldBlocker>().ToArray())
            .Select(hold => new
            {
                goalId = hold.GoalId.Value,
                state = hold.State,
                identity = hold.Identity,
                question = hold.Question,
                taskId = hold.TaskId,
                taskNumber = hold.TaskNumber,
                startedAt = hold.StartedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                resolvingVerb = hold.ResolvingVerb,
                nextAction = hold.NextAction,
                itemId = hold.ItemId,
                recommendation = hold.Recommendation
            }).ToArray();
}
