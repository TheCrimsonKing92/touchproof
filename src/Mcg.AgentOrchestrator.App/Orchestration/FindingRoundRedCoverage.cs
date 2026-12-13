using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Proof of per-test red coverage, scoped to an uninterrupted candidate in one finding round.
// Rebuilt from durable receipts/events so a conductor restart does not change the decision.
internal static class FindingRoundRedCoverage
{
    internal const string Reason = "redundant-candidate-red";

    internal sealed record Delivery(string CompletedReceiptId, IReadOnlyList<ReviewFinding> Findings, IReadOnlyList<string> ReceiptIds)
    {
        internal FailedGoalFindingObservation? ReviewerRoute { get; init; }
    }

    // A completed request belongs to the round scheduler. Cross-round receipt reuse would
    // otherwise escalate its non-actionable red again before the next batch can run.
    internal static bool HasCompletedRedRequest(
        TaskSpec task, ReviewFinding finding, FindingEvidenceRequest request, string identity,
        string candidateSha, string fingerprint, string basis, IReadOnlyList<ProgressEvent> timeline)
    {
        var member = new FindingEvidenceRequestGroup(identity, string.Empty, request, [finding]);
        var batch = new FindingEvidenceBatch(identity, string.Empty, request, [finding], [member]);
        return FindingRoundBatchSchedule.Plan([batch], task.Id,
            task.VerificationHistory.SelectMany(record => record.FindingEvidenceReceipts ?? []).ToArray(),
            candidateSha, fingerprint, basis, timeline).RedCovered.Count > 0;
    }

    internal static (Func<FailedGoalFindingObservation> Route, Delivery? Deliverable) StageCompletion(
        ConductorDriver driver, Goal goal, TaskSpec task, IReadOnlyList<FindingEvidenceBatch> pending,
        FindingEvidenceBatch runnable, FindingRoundBatchPlan plan, FindingEvidenceReceipt receipt,
        string candidateSha, string fingerprint, string basis,
        Action<GoalId, TaskId, IReadOnlyList<FindingEvidenceRequestDisposition>> recordDispositions,
        Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?> recordOutcome,
        Action<GoalId, TaskId, string> recordRequest, string batchCandidateSha, string batchBasis,
        ConductorAutonomyPolicy? policy, FailedGoalFindingObservation? reusedRedDecision,
        FindingEvidenceOutcomeReason? outcomeReason, bool unverifiedReviewerResult)
    {
        var vacuous = outcomeReason == FindingEvidenceOutcomeReason.VacuousEvidence;
        var completedVacuous = vacuous && runnable.Members.All(member => member.Findings.All(finding =>
            FindingEvidenceRequestCompletion.FindSettledMember(receipt, member.Identity, finding.StableId) is not null));
        // An executed vacuous control can be delivered for interpretation but supplies no passing coverage.
        var remaining = plan.Unavailable.Select(item => item.Batch).Concat(pending);
        if (unverifiedReviewerResult)
            FindingRoundBatchCoordinator.RecordOutcome(driver, goal, task, batchCandidateSha, fingerprint, batchBasis,
                runnable, "unavailable", receipt.ReceiptId, FindingRoundBatchCoordinator.UnverifiedReviewerResult);
        var settled = FindingRoundBatchSchedule.Plan(
            (completedVacuous || unverifiedReviewerResult ? remaining : remaining.Prepend(runnable)).ToArray(), task.Id,
            task.VerificationHistory.SelectMany(item => item.FindingEvidenceReceipts ?? []).Append(receipt).ToArray(),
            candidateSha, fingerprint, basis, FindingRoundBatchSchedule.ReadRunTimeline(goal));
        foreach (var (batch, passingReceipt) in settled.Passed)
            FindingRoundBatchCoordinator.RecordExecutedOutcomes(driver, goal, task, batchCandidateSha, fingerprint, batchBasis, batch, passingReceipt);
        var completedGreen = settled.Passed.Any(item => item.Receipt.ReceiptId == receipt.ReceiptId);
        if ((receipt is { Accepted: true, Passed: true } && !completedGreen) || vacuous)
        {
            // A group can complete individual requests while its remainder stays runnable.
            FindingRoundBatchCoordinator.RecordExecutedOutcomes(driver, goal, task, batchCandidateSha, fingerprint, batchBasis,
                runnable, receipt, partial: true);
        }
        foreach (var item in settled.RedCovered)
            FindingRoundBatchCoordinator.RecordOutcome(driver, goal, task, batchCandidateSha, fingerprint, batchBasis, item.Batch, "executed", item.Receipt.ReceiptId);
        foreach (var item in settled.Unavailable)
            FindingRoundBatchCoordinator.RecordOutcome(driver, goal, task, batchCandidateSha, fingerprint, batchBasis, item.Batch, "unavailable", item.ReceiptId,
                $"Request {item.Batch.Identity} completed {item.Count} runs; last_receipt_id={item.ReceiptId}.");
        var coverage = Evaluate(settled.Executable, task, goal.Timeline, candidateSha, fingerprint, basis, receipt);
        coverage.RecordSkips(goal, task, candidateSha, fingerprint, basis, recordDispositions, recordOutcome, recordRequest);
        foreach (var item in coverage.Skipped)
            FindingRoundBatchCoordinator.RecordOutcome(driver, goal, task, batchCandidateSha, fingerprint, batchBasis, item.Batch, "covered", item.Receipts[0].ReceiptId);
        var partialSources = FindingRoundBatchSchedule.PartialGreenReceiptIds(runnable,
            runnable.Members.SelectMany(member => member.ReusedSourceReceipts ?? []), candidateSha, fingerprint, basis);
        var delivery = new Delivery(receipt.ReceiptId,
            runnable.Findings.Concat(plan.CoveredFindings).Concat(coverage.Findings).DistinctBy(finding => finding.StableId).ToArray(),
            plan.CoveredReceiptIds.Concat(coverage.ReceiptIds).Concat(partialSources).Append(receipt.ReceiptId)
                .Distinct(StringComparer.Ordinal).ToArray());
        // Route after publication. Deterministic closure can mutate the task lifecycle.
        FailedGoalFindingObservation Route()
        {
            if (coverage.Remaining.Count > 0)
                return AnotherRequestPending(coverage.Remaining[0].Identity, receipt.ReceiptId);
            if (settled.RequiredCap(goal, task) is { } unavailable)
                return FindingRoundBatchSchedule.BuildRunCapDecision(goal, task, unavailable.Batch, unavailable.Count,
                    unavailable.ReceiptId, candidateSha, fingerprint, recordRequest);
            return reusedRedDecision ?? driver.BuildReceiptClosureOrDeliveryRetry(goal, task, batchCandidateSha,
                    delivery.Findings, delivery.ReceiptIds,
                    "Focused evidence completed and its receipt was attached to the requesting finding." +
                    (plan.RedCovered.Count == 0 ? "" : " " + plan.CoveredEvidence) + "; " + coverage.Evidence, policy);
        }

        return (Route, reusedRedDecision is null && (!receipt.Passed || completedGreen) ? delivery : null);
    }

    internal static FailedGoalFindingObservation AnotherRequestPending(string nextIdentity, string receiptId) =>
        FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingEvidencePending,
            "Focused evidence completed; another distinct request from the same finding round remains pending: " +
            $"next_request={nextIdentity}; completed_receipt_id={receiptId}.")
            with { HoldOwner = ConductorHoldOwner.BackgroundAttempt };

    internal static Coverage Evaluate(
        IReadOnlyList<FindingEvidenceBatch> batches, TaskSpec task, IReadOnlyList<ProgressEvent> timeline,
        string candidateSha, string fingerprint, string basis, FindingEvidenceReceipt? completed = null)
    {
        var boundary = -1;
        for (var index = 0; index < timeline.Count; index++)
        {
            var match = Regex.Match(timeline[index].Message, @"\bcandidate_sha=([^;\s]+)");
            if (match.Success && !string.Equals(match.Groups[1].Value, candidateSha, StringComparison.OrdinalIgnoreCase))
                boundary = index;
        }
        var runIds = timeline.Skip(boundary + 1)
            .Where(item => item.TaskId == task.Id && item.Kind == ProgressKind.FindingEvidenceRunRecorded)
            .Select(item => Regex.Match(item.Message, @"\breceipt_id=([^;\s]+)"))
            .Where(match => match.Success).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var receipts = task.VerificationHistory.SelectMany(record => record.FindingEvidenceReceipts ?? [])
            .Concat(completed is null ? [] : new[] { completed }).GroupBy(receipt => receipt.ReceiptId)
            .Select(group => group.Last()).Where(receipt =>
                (runIds.Contains(receipt.ReceiptId) || ReferenceEquals(receipt, completed)) &&
                receipt is { Accepted: true, Passed: false } && Plain(receipt.Request) &&
                receipt.NegativeControlOutcome is null && receipt.RevertPathsRejection is null &&
                string.Equals(receipt.CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
                receipt.FindingRoundFingerprint == fingerprint && receipt.ExecutionBasisIdentity == basis &&
                (receipt.Arms ?? []).Count(arm => arm.Arm == FindingEvidenceArm.Candidate) == 1 &&
                !(receipt.Arms ?? []).Any(arm => arm.Disposition is FindingEvidenceArmDisposition.ApparatusFailure
                    or FindingEvidenceArmDisposition.Inconclusive))
            .Where(receipt => receipt.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate) is
                { Accepted: true, Passed: false, Disposition: FindingEvidenceArmDisposition.Red,
                    ExecutedTestCount: > 0, FailingTestIdentities.Count: > 0 } arm &&
                string.Equals(arm.Sha, candidateSha, StringComparison.OrdinalIgnoreCase)).ToArray();
        var evidence = receipts.Select(ReadExecution).Where(item => item is not null).Cast<Execution>().ToArray();
        var skipped = new List<(FindingEvidenceBatch Batch, FindingEvidenceReceipt[] Receipts)>();
        var remaining = new List<FindingEvidenceBatch>();
        foreach (var batch in batches)
        {
            var sources = new List<FindingEvidenceReceipt>();
            var selections = FindingEvidenceRoundPlanner.ExpandSelections(batch.TypedRequest.Selections);
            var covered = Plain(batch.TypedRequest) && selections.Count > 0;
            foreach (var selection in selections)
            {
                if (!FindingEvidenceFilterSyntax.TryGetExpandableClass(selection.TestClass, out var token, out _))
                {
                    covered = false;
                    break;
                }
                // A broader executed selector proves completeness; a partial list of method results cannot
                // prove the inventory of an unexecuted class. Use the executor's FQN contains semantics.
                var matching = evidence.Where(item => item.Selections.Any(executed =>
                    executed.TestProject == selection.TestProject &&
                    FindingEvidenceFilterSyntax.TryGetExpandableClass(executed.TestClass, out var prior, out _) &&
                    token.Contains(prior, StringComparison.Ordinal))).ToArray();
                var rows = matching.SelectMany(item => item.Outcomes.Where(pair =>
                    MatchesToken(pair.Key, token))).GroupBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                // Each concrete case needs an earlier failure. Passing observations contribute no
                // coverage, but do not erase a failure from another eligible execution in this round.
                if (rows.Length == 0 || rows.Any(group => !group.Any(pair => pair.Value)))
                {
                    covered = false;
                    break;
                }
                sources.AddRange(matching.Where(item => item.Outcomes.Any(pair =>
                    pair.Value && MatchesToken(pair.Key, token))).Select(item => item.Receipt));
            }
            if (covered) skipped.Add((batch, sources.DistinctBy(receipt => receipt.ReceiptId).ToArray()));
            else remaining.Add(batch);
        }
        return new(remaining, skipped, receipts, boundary + 1);
    }

    private static bool Plain(FindingEvidenceRequest request) => request.NegativeControl is null &&
        request.RevertPaths is not { Count: > 0 } && request.Mutation is null;

    private static bool MatchesToken(string identity, string token) =>
        AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity).Contains(token, StringComparison.Ordinal);

    private static Execution? ReadExecution(FindingEvidenceReceipt receipt)
    {
        var arm = receipt.Arms!.Single(item => item.Arm == FindingEvidenceArm.Candidate);
        var selections = FindingEvidenceExecutedCoverage.ExecutedSelections(receipt,
            selection => selection.TestProject + ":" + selection.TestClass);
        // TRX has no project identity. Ambiguous multi-project executions cannot prove per-project coverage.
        if (selections.Select(selection => selection.TestProject).Distinct().Count() != 1 ||
            arm.TestResultPaths is not { Count: > 0 } paths || arm.ReceiptArtifacts is not { Count: > 0 } artifacts ||
            !AcceptanceCohortGateEvidence.HasCoherentTrxEvidence(paths)) return null;
        try
        {
            var trx = artifacts.Where(artifact => artifact.Kind == "trx").ToArray();
            if (trx.Length != paths.Count || !trx.Select(artifact => artifact.Path).Order(StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(paths.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
                return null;
            var outcomes = new Dictionary<string, bool>(StringComparer.Ordinal);
            var executed = 0;
            foreach (var artifact in trx)
            {
                using var stream = File.Open(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (artifact.Length <= 0 || stream.Length != artifact.Length ||
                    !Convert.ToHexStringLower(SHA256.HashData(stream)).Equals(artifact.Sha256, StringComparison.Ordinal))
                    return null;
                stream.Position = 0;
                var document = XDocument.Load(stream);
                var definitions = document.Descendants().Where(item => item.Name.LocalName == "UnitTest")
                    .ToDictionary(item => (string?)item.Attribute("id") ?? "", StringComparer.Ordinal);
                foreach (var result in document.Descendants().Where(item => item.Name.LocalName == "UnitTestResult"))
                {
                    definitions.TryGetValue((string?)result.Attribute("testId") ?? "", out var definition);
                    var identity = AcceptanceTrxTestIdentityResolver.Resolve(result, definition);
                    if (identity is null) return null;
                    var outcome = (string?)result.Attribute("outcome");
                    if (outcome is "Passed" or "Failed") executed++;
                    outcomes[identity] = outcome == "Failed" && (!outcomes.TryGetValue(identity, out var red) || red);
                }
            }
            // Require agreement between the arm's failures and the content-bound execution identities.
            if (executed != arm.ExecutedTestCount || outcomes.Count == 0 ||
                outcomes.Any(pair => pair.Value && !arm.FailingTestIdentities!.Contains(pair.Key, StringComparer.Ordinal)))
                return null;
            return new(receipt, selections, outcomes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or
                                   ArgumentException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    internal sealed record Coverage(
        IReadOnlyList<FindingEvidenceBatch> Remaining,
        IReadOnlyList<(FindingEvidenceBatch Batch, FindingEvidenceReceipt[] Receipts)> Skipped,
        IReadOnlyList<FindingEvidenceReceipt> RedReceipts, int WindowStart)
    {
        internal ReviewFinding[] Findings => Skipped.SelectMany(item => item.Batch.Findings)
            .DistinctBy(finding => finding.StableId).ToArray();
        internal string[] ReceiptIds => RedReceipts.Select(receipt => receipt.ReceiptId).ToArray();
        internal string Evidence => "failing_tests=" + string.Join(',', RedReceipts.SelectMany(receipt =>
            receipt.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate).FailingTestIdentities!)
            .Distinct(StringComparer.Ordinal));

        internal void RecordSkips(Goal goal, TaskSpec task, string candidateSha, string fingerprint, string basis,
            Action<GoalId, TaskId, IReadOnlyList<FindingEvidenceRequestDisposition>> recordDispositions,
            Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?> recordOutcome,
            Action<GoalId, TaskId, string> recordRequest)
        {
            foreach (var (batch, receipts) in Skipped)
            foreach (var member in batch.Members)
            foreach (var finding in member.Findings)
            {
                var ids = receipts.Select(receipt => receipt.ReceiptId).ToArray();
                var marker = $"finding-evidence disposition=covered-by-receipt; reason={Reason}; " +
                    $"finding_id={finding.StableId}; candidate_sha={candidateSha}; " +
                    $"finding_round={fingerprint}; candidate_epoch={WindowStart}; request_identity={member.Identity}; source_receipt_ids={string.Join(',', ids)};";
                if (goal.Timeline.Any(item => item.TaskId == task.Id &&
                    item.Kind == ProgressKind.FindingEvidenceRequestRecorded && item.Message == marker)) continue;
                var outcome = new FindingEvidenceOutcome(true, ids[0], Detail: Evidence,
                    ResultReason: FindingEvidenceOutcomeReason.CandidateRed, RequestedSelectionIdentity: member.Identity,
                    DecisionReason: Reason, SourceReceiptIds: ids);
                // Covering receipts are already attached to this round. Re-attaching one would
                // merge its original queued dispositions over skips recorded for earlier findings.
                recordOutcome(goal.Id, task.Id, finding.StableId, outcome, null);
                recordDispositions(goal.Id, task.Id, [new(finding.StableId, member.Identity, "covered-by-receipt", Reason,
                    FindingEvidenceRequestDecision.CoveredByReceipt, candidateSha, fingerprint,
                    SourceReceiptIds: ids, ExecutionBasisIdentity: basis)]);
                recordRequest(goal.Id, task.Id, marker);
            }
        }
    }

    private sealed record Execution(FindingEvidenceReceipt Receipt,
        IReadOnlyList<FindingEvidenceSelection> Selections, IReadOnlyDictionary<string, bool> Outcomes);
}
