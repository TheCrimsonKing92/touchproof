using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorDriver;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PostIntegrationFindingRerun
{
    private const string Source = "post-integration-finding-rerun";
    private const string GreenDecision = "candidate-rerun-green";

    internal static DispatchStartFacts ApplyIntegrationFacts(DispatchStartFacts facts, DeveloperDispatchIntegrationExecution execution) =>
        execution.RefusalKind switch
        {
            DeveloperDispatchIntegrationRefusalKind.OperationHeld => facts with { LeaseRecoveryStatus = execution.LeaseRecoveryStatus! },
            DeveloperDispatchIntegrationRefusalKind.LeaseRefused => facts with { ConcurrentLeaseRefusal = "refused" },
            DeveloperDispatchIntegrationRefusalKind.IntegrationRefused or DeveloperDispatchIntegrationRefusalKind.None =>
                WithIntegrationFacts(facts, execution.Integration!),
            _ => throw new InvalidOperationException("Unknown Developer integration refusal kind.")
        };

    private static DispatchStartFacts WithIntegrationFacts(DispatchStartFacts facts, DeveloperBranchIntegrationResult integration) => facts with
    {
        IntegrationCanDispatch = integration.CanDispatch ? "allowed" : "refused",
        IntegrationMessage = integration.Message
    };

    internal static ConductorAdvanceOutcome? Reconcile(
        ConductorDriver driver, AgentOrchestratorKernel kernel, Goal goal, DeveloperBranchIntegrationResult integration,
        ConductorAutonomyPolicy policy, GoalLifecycleState state,
        Func<FindingEvidenceRequest, IReadOnlyList<string>> requiredTestClasses,
        Func<FindingEvidenceVerifierIdentity> captureVerifierIdentity)
    {
        if (integration.Status is not (DeveloperBranchIntegrationStatus.Integrated or DeveloperBranchIntegrationStatus.Current))
            return null;

        var assigned = goal.Tasks.Where(task => task is
        {
            RequiredRole: AgentRole.Developer, Status: WorkTaskStatus.Assigned,
            PendingRetryCause: RetryCause.NewSourceFinding, LastDispatch: null
        }).ToArray();
        if (assigned is not [var developer] ||
            ReadRetry(goal, developer) is not { } retry || ReadRoute(retry.Message) is not { } route ||
            HumanInputAnswerRouting.HasOpenBlockingRequest(goal, developer, kernel.HumanInputRequests))
            return null;

        var retryIdentity = CreateFindingEvidenceBatchId(route.CandidateSha, developer.Id.Value, Source,
            $"{retry.OccurredAt.UtcTicks}:{retry.Message}");
        var requestMarker = $"{Source} request retry={retryIdentity}; merge_sha=";
        var integrated = integration.Status == DeveloperBranchIntegrationStatus.Integrated;
        // Current can resume a recorded merge, but cannot initiate a rerun on its own.
        var recordedMerge = goal.Timeline.LastOrDefault(entry => entry.TaskId == developer.Id &&
            entry.Kind == ProgressKind.FindingEvidenceRunRecorded && entry.Message.StartsWith(requestMarker, StringComparison.Ordinal))
            ?.Message[requestMarker.Length..];
        var mergeSha = recordedMerge;
        if (integrated)
        {
            if (!SameSha(recordedMerge ?? route.CandidateSha, integration.OriginalCandidateSha)) return null;
            mergeSha = integration.ResultingCandidateSha;
        }
        if (!ConductorGitRevisionReader.TryNormalize(mergeSha, out var candidateSha) || SameSha(route.CandidateSha, candidateSha))
            return null;

        var routed = FindOriginalEvidence(goal, developer, route).ToArray();
        if (routed.Length == 0 || driver.ExecutionDirectory is not { } directory ||
            GoalWorktrees.TryResolve(directory, goal.Id) is not { } worktree)
            return null;

        bool IsCurrent() => developer is { Status: WorkTaskStatus.Assigned, LastDispatch: null } &&
            ReadRetry(goal, developer) == retry &&
            GitRevisionReader.Shared.TryResolve(worktree, "HEAD", out var head) && SameSha(head, candidateSha);

        if (!IsCurrent()) return null;
        if (integrated)
            driver._checkpointFindingEvidenceRun(goal.Id, developer.Id, requestMarker + candidateSha);

        var resolved = new HashSet<string>(StringComparer.Ordinal);
        var receipts = new List<FindingEvidenceReceipt>();
        foreach (var group in routed.GroupBy(item => (item.Requester.Id, item.Original.ReceiptId)))
        {
            var source = group.First();
            var batchId = CreateFindingEvidenceBatchId(candidateSha, retryIdentity, Source, $"{group.Key.Id}:{group.Key.ReceiptId}");
            var guard = $"candidate_sha={candidateSha}; finding_round={retryIdentity}; request_identity={batchId}; original_candidate={route.CandidateSha}";
            var receiptId = CreateFindingEvidenceReceiptId(candidateSha, retryIdentity, batchId);
            var marker = $"{Source} unresolved batch={batchId};";
            var receipt = ReadGreenReceipt(goal, source.Requester, guard, candidateSha, retryIdentity, receiptId);
            if (receipt is null)
            {
                if (goal.Timeline.Any(entry => entry.TaskId == developer.Id && entry.Kind == ProgressKind.FindingEvidenceRunRecorded &&
                        entry.Message.StartsWith(marker, StringComparison.Ordinal))) continue;

                var settings = driver._getFindingEvidenceEngineSettings(goal);
                if (!FindingEvidenceRequestNormalization.TryNormalizeForGoal(source.Original.Request, goal, settings,
                        driver.ResolveKeyedEvidenceTarget, (_, _) => [], out var request, out var selection,
                        out var target, out _, out _) || target is not null && !SameSha(target.CandidateHead, candidateSha)) continue;

                var executionSettings = target?.EngineSettings ?? settings;
                var executionBasis = BuildFindingEvidenceExecutionBasisIdentity(executionSettings);
                var context = new ConductorFocusedEvidenceRequestContext(retryIdentity, batchId + "-candidate-rerun", [],
                    NegativeControl: request.NegativeControl, RevertPaths: request.RevertPaths, Mutation: request.Mutation,
                    ExecutionBasisIdentity: executionBasis, ReceiptId: receiptId, RepositoryTarget: target,
                    ProjectResolutionSettings: executionSettings);
                var completed = driver.TryReconcileFocusedEvidenceAttempt(goal, policy, selection, candidateSha, Source, context,
                    out var result, out var attempt, out var observation, out var kind);
                if (kind is ConductorParallelAcceptanceAttemptDecisionKind.Started or ConductorParallelAcceptanceAttemptDecisionKind.Running)
                    return new ConductorAdvanceOutcome.Held(state, observation.Evidence) { Owner = ConductorHoldOwner.BackgroundAttempt };
                if (attempt?.Outcome == ConductorParallelAcceptanceAttemptOutcome.Cancelled)
                    return FocusedEvidencePendingHeld(state, observation, kind);
                if (!IsCurrent()) return new ConductorAdvanceOutcome.Held(state, $"{Source} candidate or assignment changed.");

                var arms = completed ? (result.Arms ?? []).Select(CreateFindingEvidenceArmReceipt).ToArray() : [];
                if (completed && IsGreen(result, arms, candidateSha, requiredTestClasses(request)))
                {
                    receipt = new FindingEvidenceReceipt(receiptId, candidateSha, request, true, true, result.Summary, arms,
                        FindingRoundFingerprint: retryIdentity, ExecutionBasisIdentity: executionBasis,
                        NegativeControlOutcome: result.NegativeControlOutcome, VerifierIdentity: captureVerifierIdentity(),
                        CandidateIdentity: attempt?.CandidateIdentity);
                    RecordGreen(driver, kernel, goal, group, receipt, guard, retryIdentity);
                }
                else
                {
                    driver._checkpointFindingEvidenceRun(goal.Id, developer.Id,
                        $"{marker} candidate_sha={candidateSha}; reason={(completed ? result.Summary : observation.Evidence)}");
                }
                if (attempt is not null) driver.FocusedEvidenceAttemptCoordinator.MarkReconciled(attempt);
            }

            if (receipt is null) continue;
            receipts.Add(receipt);
            resolved.UnionWith(group.Select(item => item.Finding.StableId));
        }

        if (resolved.Count == 0) return null;
        if (!IsCurrent()) return new ConductorAdvanceOutcome.Held(state, $"{Source} candidate or assignment changed.");

        var feedback = developer.CriterionRetryFeedback
            .Concat(developer.AcceptedRetryFeedback is { } accepted ? [accepted.Message] : Array.Empty<string>())
            .Concat(goal.Timeline.Where(entry =>
                entry.TaskId == developer.Id && entry.Kind == ProgressKind.TaskRetryFeedbackUpdated && entry.OccurredAt >= retry.OccurredAt)
            .Select(entry => entry.Message)).Where(message => message != retry.Message).Distinct(StringComparer.Ordinal).ToArray();
        var unresolved = route.FindingIds.Where(id => !resolved.Contains(id)).ToArray();
        var obligation = developer.AcceptedRetryFeedback?.Obligation;
        if (unresolved.Length > 0 || feedback.Length > 0 || obligation is not null)
        {
            var remaining = unresolved.Select(id => routed.FirstOrDefault(item => item.Finding.StableId == id) is { } item
                ? $"- stable_id: {id}; {item.Finding.Location}; {item.Finding.Description}; receipt_id={item.Original.ReceiptId}"
                : route.DeliveryLines.GetValueOrDefault(id, $"- stable_id: {id}"));
            var details = $"{Source} remaining work at {candidateSha}. " +
                $"Original evidence candidate was {route.CandidateSha}.";
            var message = string.Join(Environment.NewLine, new[] { details }.Concat(remaining).Concat(feedback));
            kernel.RetryTaskAutomatically(goal.Id, developer.Id, message, RetryCause.NewSourceFinding,
                invalidateDownstream: false, retryRoundKind: developer.PendingRetryRoundKind,
                authoritativeRetryFeedback: true, obligation: obligation);
            return null;
        }

        var summary = $"{Source} resolved {string.Join(',', resolved.Order(StringComparer.Ordinal))} at {candidateSha}; " +
            $"receipts={string.Join(',', receipts.Select(receipt => receipt.ReceiptId))}";
        kernel.RecordTaskVerification(goal.Id, developer.Id, new TaskVerificationRecord(
            $"conductor {Source}", worktree, 0, summary, "", driver._utcNow(),
            ReviewedCommit: candidateSha, FindingEvidenceReceipts: receipts));
        if (developer.Status != WorkTaskStatus.Completed)
            throw new InvalidOperationException($"{summary}; Developer completion was refused.");
        return new ConductorAdvanceOutcome.Executed(state, summary);
    }

    private static ProgressEvent? ReadRetry(Goal goal, TaskSpec developer) =>
        developer.LatestRetryAt is not { } retryAt ? null : goal.Timeline.LastOrDefault(entry =>
            entry.TaskId == developer.Id && entry.Kind == ProgressKind.TaskRetried && entry.OccurredAt >= retryAt);

    private static Route? ReadRoute(string message)
    {
        var lines = message.ReplaceLineEndings("\n").Split('\n');
        var actionable = message.StartsWith("ACTIONABLE_CANDIDATE_RED ", StringComparison.Ordinal);
        var delivered = lines[0].StartsWith("auto-review-retry round ", StringComparison.Ordinal) &&
            lines[0].EndsWith(" delivered finding evidence; retry upstream Developer task.", StringComparison.Ordinal);
        if (!actionable && !delivered) return null;

        const string stableIdPrefix = "- stable_id: ";
        var fields = (actionable ? lines[0]["ACTIONABLE_CANDIDATE_RED ".Length..] : lines[^1]).Split(';');
        var candidate = ReadField(fields, "candidate_sha=");
        var receipts = SplitIds(ReadField(fields, actionable ? "receipt_id=" : "receipt_ids="));
        var deliveryLines = lines
            .Where(line => line.StartsWith(stableIdPrefix, StringComparison.Ordinal))
            .GroupBy(line => line[stableIdPrefix.Length..].Split(';', 2)[0].Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var ids = actionable ? SplitIds(ReadField(fields, "finding_ids=")) : deliveryLines.Keys.ToArray();
        return ConductorGitRevisionReader.TryNormalize(candidate, out var sha) && receipts.Length > 0 && ids.Length > 0
            ? new Route(sha, receipts, ids, actionable, deliveryLines) : null;
    }

    private static string? ReadField(string[] fields, string prefix) => fields.Select(field => field.Trim())
        .FirstOrDefault(field => field.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static string[] SplitIds(string? value) => value?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal).ToArray() ?? [];

    private static IEnumerable<RoutedFinding> FindOriginalEvidence(Goal goal, TaskSpec developer, Route route)
    {
        foreach (var id in route.FindingIds)
        {
            var matches = from requester in goal.Tasks
                          where FindUpstreamDeveloperTask(goal, requester)?.Id == developer.Id
                          from verification in requester.VerificationHistory.Reverse()
                          from finding in verification.MergedReviewFindings ?? []
                          where finding.StableId == id
                          from receipt in verification.FindingEvidenceReceipts ?? []
                          where route.ReceiptIds.Contains(receipt.ReceiptId, StringComparer.Ordinal) &&
                              SameSha(receipt.CandidateSha, route.CandidateSha) && receipt.Request?.Selections is { Count: > 0 } &&
                              (route.Actionable || BindsFinding(receipt, finding))
                          select new RoutedFinding(requester, verification, finding, receipt);
            var distinct = matches.DistinctBy(item => (item.Requester.Id, item.Original.ReceiptId)).Take(2).ToArray();
            if (distinct.Length == 1) yield return distinct[0];
        }
    }

    private static bool BindsFinding(FindingEvidenceReceipt receipt, ReviewFinding finding) =>
        finding.EvidenceOutcome?.ReceiptId == receipt.ReceiptId ||
        finding.EvidenceOutcome?.SourceReceiptIds?.Contains(receipt.ReceiptId, StringComparer.Ordinal) == true ||
        receipt.RequestDispositions?.Any(item => item.FindingStableId == finding.StableId &&
            item.Decision is FindingEvidenceRequestDecision.Executed or FindingEvidenceRequestDecision.CoveredByReceipt) == true;

    private static bool IsGreen(FocusedEvidenceRunResult run, IReadOnlyList<FindingEvidenceArmReceipt> arms, string sha,
        IReadOnlyList<string> classes) =>
        run is { Accepted: true, IsValidEvidence: true } &&
        (run.Arms ?? []).Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray() is
            [{ NotRunSelections: null or { Count: 0 } }] &&
        arms.First(arm => arm.Arm == FindingEvidenceArm.Candidate) is
            { Accepted: true, Passed: true, Disposition: FindingEvidenceArmDisposition.Green, ExecutedTestCount: > 0 } candidate &&
        SameSha(candidate.Sha, sha) && AcceptanceCohortGateEvidence.HasContentBoundGreenTrxEvidence(
            candidate.TestResultPaths, candidate.ReceiptArtifacts, candidate.ExecutedTestCount.Value, classes,
            allowShortNamePrefixCoverage: true);

    private static FindingEvidenceReceipt? ReadGreenReceipt(Goal goal, TaskSpec requester, string guard, string sha,
        string retryIdentity, string receiptId) => goal.Timeline.Any(entry => entry.TaskId == requester.Id &&
            entry.FindingEvidenceRequest is { Decision: FindingEvidenceRequestReceiptDecision.CandidateRerunGreen } terminal &&
            terminal.ReceiptId == receiptId && terminal.Matches(requester.Id, sha, retryIdentity, guard))
        ? requester.VerificationHistory.SelectMany(record => record.FindingEvidenceReceipts ?? [])
            .LastOrDefault(receipt => receipt.ReceiptId == receiptId && SameSha(receipt.CandidateSha, sha)) : null;

    private static void RecordGreen(ConductorDriver driver, AgentOrchestratorKernel kernel, Goal goal, IEnumerable<RoutedFinding> group,
        FindingEvidenceReceipt receipt, string guard, string retryIdentity)
    {
        var source = group.First();
        var task = source.Requester;
        lock (goal)
        {
            var outcome = new FindingEvidenceOutcome(true, receipt.ReceiptId, ResultReason: FindingEvidenceOutcomeReason.ValidEvidence,
                RequestedSelectionIdentity: BuildFindingEvidenceIdentity(receipt.Request), DecisionReason: GreenDecision,
                SourceReceiptIds: [source.Original.ReceiptId, receipt.ReceiptId]);
            var latest = task.LastVerification;
            var timelineCount = goal.Timeline.Count;
            var rounds = group.GroupBy(item => item.Verification).Select(round => (
                Verification: task.VerificationHistory.Last(record => record.HasSameRoundIdentity(round.Key)),
                Ids: round.Select(item => item.Finding.StableId).ToHashSet(StringComparer.Ordinal))).ToArray();
            try
            {
                foreach (var (verification, ids) in rounds)
                {
                    ReplaceFindingRound(task, verification with
                    {
                        MergedReviewFindings = verification.MergedReviewFindings!.Select(finding => ids.Contains(finding.StableId)
                            ? finding with { State = ReviewFindingState.Resolved, EvidenceOutcome = outcome } : finding).ToArray(),
                        FindingEvidenceReceipts = (verification.FindingEvidenceReceipts ?? []).Append(receipt)
                            .DistinctBy(evidence => evidence.ReceiptId, StringComparer.Ordinal).ToArray()
                    });
                }

                kernel.RecordFindingEvidenceRequest(goal.Id, task.Id,
                    new FindingEvidenceRequestReceipt(guard, FindingEvidenceRequestReceipt.BuildRerunGuard(guard), task.Id.Value, receipt.CandidateSha,
                        retryIdentity, FindingEvidenceRequestReceiptDecision.CandidateRerunGreen, receipt.ReceiptId, source.Original.ReceiptId, null),
                    $"finding-evidence disposition={GreenDecision}; {guard}; receipt_id={receipt.ReceiptId}; original_receipt_id={source.Original.ReceiptId}");
                driver.CheckpointFindingEvidenceCompletion?.Invoke(goal.Id);
            }
            catch
            {
                foreach (var (verification, _) in rounds) ReplaceFindingRound(task, verification);
                if (latest is not null) task.RestoreFindingEvidenceVerification(latest);
                foreach (var entry in goal.Timeline.Skip(timelineCount).Where(entry => entry.TaskId == task.Id &&
                             entry.FindingEvidenceRequest?.ReceiptId == receipt.ReceiptId).ToArray())
                    goal.RemoveStagedProgress(entry);
                throw;
            }
        }
    }

    // Enrich the retained round without reinstating an invalidated downstream verification.
    private static void ReplaceFindingRound(TaskSpec task, TaskVerificationRecord verification)
    {
        var latest = task.LastVerification;
        task.RestoreFindingEvidenceVerification(verification);
        if (latest is null)
            task.ClearLatestVerification();
        else if (!latest.HasSameRoundIdentity(verification))
            task.RestoreFindingEvidenceVerification(latest);
    }

    private static bool SameSha(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private sealed record Route(string CandidateSha, string[] ReceiptIds, string[] FindingIds, bool Actionable,
        IReadOnlyDictionary<string, string> DeliveryLines);
    private sealed record RoutedFinding(TaskSpec Requester, TaskVerificationRecord Verification, ReviewFinding Finding, FindingEvidenceReceipt Original);
}
