using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Records only the obligations owned by a successful full gate; other evidence still blocks landing.
internal static partial class AcceptanceCriterionEvidence
{
    internal static CriterionEvidenceObligation[] OperatorPreLandingBlockers(Goal goal, string? candidateSha) =>
        goal.GetLandingPrerequisiteObligations(candidateSha)
            .Where(item => item.Owner == CriterionEvidenceOwner.Operator && item.Phase == CriterionEvidencePhase.PreLanding)
            .OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();

    internal static ConductorAdvanceOutcome.Held CreateRepeatGateHold(
        Goal goal, string candidateSha, ConductorParallelAcceptanceAttempt attempt,
        IReadOnlyList<CriterionEvidenceObligation> blockers)
    {
        var detail = string.Join(", ", blockers.Select(item =>
            $"{item.DisplayLabel}:{item.Owner}:{item.State}:next={item.RequiredScope}"));
        var reason = $"Repeat full acceptance deferred pending Operator PreLanding evidence: {detail}. " +
            "Next actor=Operator; action=criterion-evidence-record. Historical pass does not attest current main.";
        var staleCandidates = new List<string>();
        foreach (var blocker in blockers)
        {
            var boundCandidate = string.IsNullOrWhiteSpace(blocker.ExpectedCandidateSha)
                ? blocker.CandidateSha : blocker.ExpectedCandidateSha;
            if (!string.IsNullOrWhiteSpace(boundCandidate) &&
                !string.Equals(boundCandidate, candidateSha, StringComparison.OrdinalIgnoreCase))
            {
                staleCandidates.Add($"{blocker.Id}={boundCandidate}");
                reason += $" Obligation '{blocker.Id}' is bound to stale candidate {boundCandidate}; gated candidate={candidateSha}. " +
                    $"Operator rebind: `criterion-evidence-map --goal {goal.Id.Value} --criterion {blocker.CriterionNumber} " +
                    $"--version {blocker.CriterionVersion} operator {QuoteArgument(blocker.RequiredScope)} " +
                    $"{QuoteArgument(blocker.FindingStableId ?? blocker.Id)} {candidateSha}`. " +
                    "The rebind resets the obligation to Pending, so a new record command is also required: " +
                    $"`criterion-evidence-record --goal {goal.Id.Value} {blocker.Id} operator " +
                    $"{candidateSha} <receipt-id> {QuoteArgument(blocker.RequiredScope)} <passed|failed> <detail>`.";
            }
            else
            {
                reason += $" Operator record: `criterion-evidence-record --goal {goal.Id.Value} {blocker.Id} operator " +
                    $"{candidateSha} <receipt-id> {QuoteArgument(blocker.RequiredScope)} <passed|failed> <detail>`.";
            }
        }
        return new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, reason,
            StableIdentity: HoldIdentity(goal, candidateSha))
        {
            Decision = new PolicyDecisionRecord("criterion-evidence-admission", "Hold", 1,
                "operator-prelanding-repeat-gate", reason, Array.AsReadOnly<PolicyDecisionFact>(
                [new PolicyDecisionFact("goalId", goal.Id.Value), new PolicyDecisionFact("candidateSha", candidateSha),
                    new PolicyDecisionFact("briefVersion", goal.AuthoritativeRefinedSpecVersion!.BriefVersion.ToString()),
                    new PolicyDecisionFact("attemptId", attempt.AttemptId), new PolicyDecisionFact("historicalMainSha", attempt.MainHeadSha!),
                    new PolicyDecisionFact("obligationIds", string.Join(",", blockers.Select(item => item.Id))),
                    new PolicyDecisionFact("nextActor", "Operator"), new PolicyDecisionFact("nextAction", "criterion-evidence-record"),
                    new PolicyDecisionFact("staleCandidateShas", string.Join(",", staleCandidates))]))
        };

        static string QuoteArgument(string value) => value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;
    }

    // Called only with a coordinator-validated exact-pair full pass, while both
    // receipt writer and goal mutation custody are held. This phase never rebinds.
    internal static bool RecordExactReplayEvidence(
        Goal goal, ConductorParallelAcceptanceAttempt attempt,
        (string? BranchHeadSha, string? MainHeadSha) currentHeads, AgentOrchestratorKernel? kernel)
    {
        if (kernel is null ||
            !string.Equals(currentHeads.BranchHeadSha, attempt.BranchHeadSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentHeads.MainHeadSha, attempt.MainHeadSha, StringComparison.OrdinalIgnoreCase) ||
            ConductorParallelAcceptanceAttemptCoordinator.BuildReplayContextFingerprint(goal) != attempt.ReplayContextFingerprint)
            return false;
        var candidateSha = attempt.BranchHeadSha!;
        var matching = goal.GetLandingPrerequisiteObligations(candidateSha)
            .Where(item => item.Owner is not (CriterionEvidenceOwner.Operator or CriterionEvidenceOwner.Worker) ||
                item.RequiredScope == CriterionEvidenceScopes.FullAcceptanceGate)
            .ToArray();
        // Validate the entire set before recording any evidence.
        if ((matching.Length == 0 && AcceptanceOwnedFindingCarry.GetOpenCarried(goal, candidateSha).Count == 0) || matching.Any(item =>
                item.Owner != CriterionEvidenceOwner.Acceptance || item.State != CriterionEvidenceState.Pending ||
                item.RequiredScope != CriterionEvidenceScopes.FullAcceptanceGate ||
                !string.Equals(item.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase)))
            return false;
        foreach (var obligation in matching)
            kernel.RecordCriterionEvidence(goal.Id, obligation.Id, CriterionEvidenceOwner.Acceptance,
                candidateSha, $"full-acceptance:{candidateSha}", CriterionEvidenceScopes.FullAcceptanceGate,
                passed: true, detail: $"Deterministic full acceptance passed for the mapped candidate; source=attempt:{attempt.AttemptId}.");
        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, candidateSha, passed: true, source: $"attempt:{attempt.AttemptId}");
        return true;
    }

    internal static ConductorAdvanceOutcome.Held? RecordAndCreateHold(
        Goal goal, AcceptanceVerificationSummary acceptance, AgentOrchestratorKernel? kernel, string integrationBranch,
        string? executionDirectory, Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> resolveHeads,
        string? orchestratorDirectory)
    {
        var currentHead = resolveHeads(goal).BranchHeadSha;
        var testedCandidate = acceptance.BranchHeadSha;
        return RecordAndCreateHold(goal, testedCandidate ?? currentHead, kernel, integrationBranch, executionDirectory,
            testedCandidate is null ? null : currentHead, acceptance.MainHeadSha, acceptance.AttemptId,
            passedAttemptId: acceptance.Passed && testedCandidate is not null ? acceptance.AttemptId : null,
            orchestratorDirectory);
    }

    public static ConductorAdvanceOutcome.Held? RecordAndCreateHold(
        Goal goal, string? candidateSha, AgentOrchestratorKernel? kernel, string integrationBranch,
        string? executionDirectory = null, string? currentHeadSha = null,
        string? passedMainSha = null, string? attemptId = null) =>
        RecordAndCreateHold(goal, candidateSha, kernel, integrationBranch, executionDirectory, currentHeadSha,
            passedMainSha, attemptId, passedAttemptId: null, orchestratorDirectory: null);

    private static ConductorAdvanceOutcome.Held? RecordAndCreateHold(
        Goal goal, string? candidateSha, AgentOrchestratorKernel? kernel, string integrationBranch,
        string? executionDirectory, string? currentHeadSha, string? passedMainSha, string? attemptId,
        string? passedAttemptId, string? orchestratorDirectory)
    {
        if (kernel is not null)
            DeferredOperatorVerdictRecorder.Record(goal, kernel, candidateSha, passedAttemptId, orchestratorDirectory);

        var diagnostic = RecordAndDescribeOutstanding(goal, candidateSha, kernel, integrationBranch, executionDirectory,
            currentHeadSha, passedAttemptId);
        if (kernel is not null && diagnostic is not null && candidateSha is not null &&
            StaleFullGateBindings(goal, candidateSha) is { Length: > 0 } stale)
        {
            GoalOperationJournal.RecordRefusedCarryHold(executionDirectory, goal, candidateSha, passedMainSha, stale,
                FormatOperatorRebind(goal, candidateSha, stale, diagnostic), attemptId);
        }
        return diagnostic is null ? null : new ConductorAdvanceOutcome.Held(
            GoalLifecycleState.Verified, diagnostic, StableIdentity: HoldIdentity(goal, candidateSha));
    }

    public static string HoldIdentity(Goal goal, string? candidateSha)
    {
        var obligations = goal.GetLandingPrerequisiteObligations(candidateSha)
            .OrderBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => $"{item.Id}:{item.FindingStableId}:{item.Owner}:{item.State}:{item.RequiredScope}");
        var payload = $"{candidateSha}:{goal.AuthoritativeRefinedSpecVersion?.Version}:{string.Join("|", obligations)}";
        return "criterion-evidence:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(payload)));
    }

    // Only operator-owned criteria require train admission evidence. Ordinary solo and
    // cohort evidence checks continue to use their existing obligation set.
    internal static string? DescribeTrainOperatorEvidenceGap(Goal goal)
    {
        var version = goal.AuthoritativeRefinedSpecVersion;
        if (version is null)
            return "Train admission requires an authoritative refined spec to establish operator-owned criteria.";
        if (version.Spec.OperatorOwnedAcceptanceCriteria.Count == 0)
            return null;

        var obligations = goal.CriterionEvidenceObligations
            .Where(item => item.CriterionVersion == version.Version && item.State != CriterionEvidenceState.Repaired)
            .ToArray();
        var missing = new List<string>();
        foreach (var criterion in version.Spec.OperatorOwnedAcceptanceCriteria)
        {
            var index = version.Spec.AcceptanceCriteria.ToList().FindIndex(item =>
                string.Equals(item.Trim(), criterion.Trim(), StringComparison.Ordinal));
            if (index < 0)
            {
                missing.Add("operator-owned criterion has no acceptance index");
                continue;
            }
            if (!obligations.Any(item => item.CriterionIndex == index &&
                    item.Owner == CriterionEvidenceOwner.Operator))
            {
                missing.Add($"{CriterionEvidenceObligation.DescribeCriterion(version.Version, index)}:Operator:NotCreated:next=operator observation");
            }
        }
        return missing.Count == 0 ? null :
            $"Acceptance completed but required criterion evidence remains outstanding: {string.Join(", ", missing)}.";
    }

    public static string? RecordAndDescribeOutstanding(
        Goal goal, string? candidateSha, AgentOrchestratorKernel? kernel, string integrationBranch,
        string? executionDirectory = null, string? currentHeadSha = null) =>
        RecordAndDescribeOutstanding(goal, candidateSha, kernel, integrationBranch, executionDirectory, currentHeadSha,
            passedAttemptId: null);

    private static string? RecordAndDescribeOutstanding(
        Goal goal, string? candidateSha, AgentOrchestratorKernel? kernel, string integrationBranch,
        string? executionDirectory, string? currentHeadSha, string? passedAttemptId)
    {
        var diagnostic = RecordFullAcceptanceEvidence(goal, candidateSha, kernel, evidenceSource: null,
            integrationBranch, executionDirectory, currentHeadSha, passedAttemptId: passedAttemptId);
        if (diagnostic is not null) return diagnostic;
        var outstanding = goal.GetLandingPrerequisiteObligations(candidateSha)
            .Where(IsBoundOrNonAcceptanceObligation)
            .ToArray();
        if (outstanding.Length == 0) return null;
        var detail = string.Join(", ", outstanding.Select(item =>
            $"{item.DisplayLabel}:{item.Owner}:{item.State}:next={item.RequiredScope}"));
        return $"Acceptance completed but required criterion evidence remains outstanding: {detail}.";
    }

    public static string? RebindRecordAndDescribeOutstanding(
        IReadOnlyList<Goal> goals,
        Func<GoalId, string?> resolveCandidateSha,
        AgentOrchestratorKernel? kernel,
        string evidenceSource,
        string integrationBranch, string? executionDirectory, Action<GoalId>? onOutstanding = null)
    {
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(resolveCandidateSha);
        var diagnostics = new List<string>();
        foreach (var goal in goals)
        {
            var diagnostic = RebindRecordAndDescribeOutstanding(
                goal,
                resolveCandidateSha(goal.Id),
                kernel,
                evidenceSource,
                integrationBranch, executionDirectory);
            if (diagnostic is not null)
            {
                onOutstanding?.Invoke(goal.Id);
                diagnostics.Add($"goal {goal.Id.Value[..Math.Min(8, goal.Id.Value.Length)]}: {diagnostic}");
            }
        }

        return diagnostics.Count == 0 ? null : string.Join(" ", diagnostics);
    }

    public static string? RebindRecordAndDescribeOutstanding(
        Goal goal,
        string? candidateSha,
        AgentOrchestratorKernel? kernel,
        string evidenceSource,
        string integrationBranch, string? executionDirectory)
    {
        if (kernel is null || string.IsNullOrWhiteSpace(candidateSha))
        {
            return "Acceptance passed but criterion evidence could not be recorded: the authoritative kernel or candidate SHA is unavailable. No obligation was resolved.";
        }

        var normalizedCandidate = candidateSha.Trim();
        var rebindDiagnostic = TryRebindPendingAcceptanceObligations(
            goal, normalizedCandidate, kernel, integrationBranch, executionDirectory);
        if (rebindDiagnostic is not null) return rebindDiagnostic;

        var diagnostic = RecordFullAcceptanceEvidence(goal, normalizedCandidate, kernel, evidenceSource,
            integrationBranch, executionDirectory, recordLandingRefusal: true);
        if (diagnostic is not null) return diagnostic;
        var outstanding = goal.GetLandingPrerequisiteObligations(normalizedCandidate)
            .Where(IsBoundOrNonAcceptanceObligation)
            .ToArray();
        if (outstanding.Length == 0) return null;
        var detail = string.Join(", ", outstanding.Select(item =>
            $"{item.DisplayLabel}:{item.Owner}:{item.State}:next={item.RequiredScope}"));
        return $"Acceptance completed but required criterion evidence remains outstanding: {detail}.";
    }

    public static string? RebindRecordFromPassedCandidateAndDescribeOutstanding(
        Goal goal,
        string candidateSha,
        string mainSha,
        AgentOrchestratorKernel kernel,
        string integrationBranch, string executionDirectory)
    {
        var hasPendingAcceptanceObligation = goal.OutstandingCriterionEvidenceObligations.Any(item =>
            item.Owner == CriterionEvidenceOwner.Acceptance &&
            item.State == CriterionEvidenceState.Pending &&
            string.Equals(item.RequiredScope, CriterionEvidenceScopes.FullAcceptanceGate, StringComparison.Ordinal));
        var passedOutcome = hasPendingAcceptanceObligation
            ? GoalOperationJournal.NewestAcceptanceOutcomeForCandidate(
                GoalOperationJournal.Read(executionDirectory, goal.Id),
                candidateSha,
                mainSha)
            : null;
        if (hasPendingAcceptanceObligation &&
            passedOutcome?.AcceptanceOutcome is not ("passed" or "gate-passed"))
        {
            return $"Acceptance-owned criterion evidence remains outstanding, but no deterministic passed acceptance outcome matches candidate {candidateSha} on main {mainSha}. No obligation was resolved.";
        }

        var evidenceSource = passedOutcome is null
            ? "landing-executor current deterministic acceptance outcome"
            : $"goal-operation:{passedOutcome.Operation}";
        if (passedOutcome is not null && !string.IsNullOrWhiteSpace(candidateSha))
        {
            var normalizedCandidate = candidateSha.Trim();
            BindPassedFullGateObligations(goal.Id, normalizedCandidate, kernel,
                $"acceptance:full-gate:{evidenceSource}",
                goal.GetLandingPrerequisiteObligations(normalizedCandidate));
        }

        return RebindRecordAndDescribeOutstanding(
            goal,
            candidateSha,
            kernel,
            evidenceSource,
            integrationBranch, executionDirectory);
    }

    private static string? RecordFullAcceptanceEvidence(
        Goal goal,
        string? candidateSha,
        AgentOrchestratorKernel? kernel,
        string? evidenceSource,
        string integrationBranch, string? executionDirectory, string? currentHeadSha = null,
        bool recordLandingRefusal = false, string? passedAttemptId = null)
    {
        kernel?.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, candidateSha, passed: true,
            source: evidenceSource ?? "normal deterministic full acceptance");
        var outstanding = goal.GetLandingPrerequisiteObligations(candidateSha);
        if (outstanding.Count == 0) return null;
        if (kernel is null || string.IsNullOrWhiteSpace(candidateSha))
        {
            return "Acceptance passed but criterion evidence could not be recorded: the authoritative kernel or candidate SHA is unavailable. No obligation was resolved.";
        }

        if (!string.IsNullOrWhiteSpace(passedAttemptId))
            BindPassedFullGateObligations(goal.Id, candidateSha, kernel,
                $"acceptance:full-gate:attempt:{passedAttemptId}", outstanding);

        TryCarryPatchEquivalentBindings(goal, candidateSha, kernel, integrationBranch, executionDirectory, out var carryRefusal, currentHeadSha);
        outstanding = goal.GetLandingPrerequisiteObligations(candidateSha);
        var matching = outstanding
            .Where(item =>
                item.Owner == CriterionEvidenceOwner.Acceptance &&
                !string.IsNullOrWhiteSpace(item.ExpectedCandidateSha) &&
                string.Equals(item.RequiredScope, CriterionEvidenceScopes.FullAcceptanceGate, StringComparison.Ordinal))
            .ToArray();
        foreach (var obligation in matching)
        {
            if (!string.Equals(obligation.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase))
            {
                var stale = matching.Where(item =>
                    !string.Equals(item.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase)).ToArray();
                var diagnostic = FormatStaleBindingsDiagnostic(candidateSha, obligation, stale, carryRefusal);
                if (recordLandingRefusal)
                    RecordLandingCarryRefusal(executionDirectory, goal, candidateSha, stale, diagnostic);
                return diagnostic;
            }
            // This receipt is generated by the conductor only after the normal
            // deterministic acceptance verifier returned success. External
            // operator intents cannot submit Acceptance-owned receipts.
            kernel.RecordCriterionEvidence(
                goal.Id,
                obligation.Id,
                CriterionEvidenceOwner.Acceptance,
                candidateSha,
                $"full-acceptance:{candidateSha}",
                CriterionEvidenceScopes.FullAcceptanceGate,
                passed: true,
                detail: string.IsNullOrWhiteSpace(evidenceSource)
                    ? "Normal deterministic full acceptance passed for the mapped candidate."
                    : $"Deterministic full acceptance passed for the mapped candidate; source={evidenceSource}.");
        }

        if (carryRefusal is not null)
        {
            var operatorObligations = goal.GetLandingPrerequisiteObligations(candidateSha)
                .Where(item => item.Owner == CriterionEvidenceOwner.Operator &&
                    item.State == CriterionEvidenceState.Satisfied &&
                    !string.Equals(item.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (operatorObligations.Length > 0)
            {
                var detail = string.Join(", ", operatorObligations.Select(item =>
                    $"{item.DisplayLabel}:{item.Owner}:{item.State}:next={item.RequiredScope}"));
                return $"Acceptance completed but required criterion evidence remains outstanding: {detail}. Carry-forward refused: {carryRefusal}.";
            }
        }

        return null;
    }

    internal static void BindPassedMergeTrainFullGateObligations(
        Goal goal, MergeTrainReceipt receipt, AgentOrchestratorKernel kernel)
    {
        if (!receipt.HasAuthoritativeLandingEvidence) return;

        var member = receipt.Identity.Members.SingleOrDefault(member => member.GoalId == goal.Id);
        if (member is null) return;

        var candidateSha = member.CandidateRevision.Trim();
        BindPassedFullGateObligations(goal.Id, candidateSha, kernel,
            $"acceptance:full-gate:merge-train-receipt:{receipt.ReceiptId}",
            goal.GetLandingPrerequisiteObligations(candidateSha));
    }

    internal static void BindPassedTerminalRecoveryFullGateObligations(
        Goal goal, string candidateSha, AgentOrchestratorKernel kernel, string actor)
    {
        if (string.IsNullOrWhiteSpace(candidateSha)) return;

        var normalizedCandidate = candidateSha.Trim();
        BindPassedFullGateObligations(goal.Id, normalizedCandidate, kernel, actor,
            goal.GetLandingPrerequisiteObligations(normalizedCandidate));
    }

    private static void BindPassedFullGateObligations(
        GoalId goalId, string candidateSha, AgentOrchestratorKernel kernel, string actor,
        IReadOnlyList<CriterionEvidenceObligation> outstandingLandingObligations)
    {
        foreach (var obligation in outstandingLandingObligations.Where(item =>
            item.Owner == CriterionEvidenceOwner.Acceptance &&
            string.Equals(item.RequiredScope, CriterionEvidenceScopes.FullAcceptanceGate, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(item.ExpectedCandidateSha) &&
            !string.Equals(item.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase)))
        {
            kernel.MapCriterionEvidenceOwner(goalId, obligation.CriterionIndex, obligation.CriterionVersion,
                obligation.Owner, actor, obligation.RequiredScope, obligation.FindingStableId, candidateSha);
        }
    }

    private static bool TryCarryPatchEquivalentBindings(
        Goal goal,
        string candidateSha,
        AgentOrchestratorKernel kernel,
        string integrationBranch, string? executionDirectory,
        out string? refusal, string? currentHeadSha = null)
    {
        if (!TryPlanPatchEquivalentBindings(goal, candidateSha, integrationBranch, executionDirectory,
                out var eligible, out var oldHeads, out var evidenceByHead, out refusal, currentHeadSha))
            return false;

        foreach (var obligation in eligible)
        {
            var oldReceiptId = obligation.ReceiptId;
            kernel.MapCriterionEvidenceOwner(
                goal.Id,
                obligation.CriterionIndex,
                obligation.CriterionVersion,
                obligation.Owner,
                IsIntegrationOnly(evidenceByHead[obligation.ExpectedCandidateSha!])
                    ? IntegrationOnlyRebindActor : IsPassedAtHead(evidenceByHead[obligation.ExpectedCandidateSha!])
                        ? PassedAtHeadRebindActor : "conductor patch-equivalent rebase carry",
                obligation.RequiredScope,
                obligation.FindingStableId,
                candidateSha);
            if (obligation.Owner == CriterionEvidenceOwner.Operator)
            {
                kernel.RecordCriterionEvidence(
                    goal.Id,
                    obligation.Id,
                    CriterionEvidenceOwner.Operator,
                    candidateSha,
                    $"{oldReceiptId}:carried:{candidateSha}",
                    obligation.RequiredScope,
                    passed: true,
                    detail: $"Carried operator evidence from {obligation.ExpectedCandidateSha} to patch-equivalent candidate {candidateSha}; {evidenceByHead[obligation.ExpectedCandidateSha!]}.");
            }
            else if (obligation.State == CriterionEvidenceState.Satisfied)
            {
                GoalOperationJournal.Completed(
                    executionDirectory,
                    goal,
                    "conductor:criterion-evidence-satisfied-acceptance-carry",
                    $"obligation={obligation.Id}; oldHead={obligation.ExpectedCandidateSha}; newHead={candidateSha}; reason=patch-equivalent carry of satisfied acceptance obligation");
            }
        }

        RecordIntegrationOnlyRebinds(executionDirectory, goal, candidateSha, evidenceByHead);
        RecordPassedAtHeadRebinds(executionDirectory, goal, candidateSha, evidenceByHead);
        GoalOperationJournal.Completed(
            executionDirectory,
            goal,
            "conductor:criterion-evidence-patch-carry",
            $"oldHeads={string.Join(',', oldHeads)}; newHead={candidateSha}; equivalence={string.Join(" | ", evidenceByHead.Values)}");
        return true;
    }

    private const string IntegrationOnlyRebindActor = "conductor integration-only auto rebind";
    private const string PassedAtHeadRebindActor = "conductor passed-at-head auto rebind";

    private static bool IsPassedAtHead(string evidence) =>
        evidence.StartsWith("passed-at-head:", StringComparison.Ordinal);

    private static bool IsIntegrationOnly(string evidence) =>
        evidence.StartsWith("integration-only:", StringComparison.Ordinal);

    private static void RecordIntegrationOnlyRebinds(
        string? executionDirectory, Goal goal, string candidateSha, Dictionary<string, string> evidenceByHead)
    {
        foreach (var (head, evidence) in evidenceByHead)
            if (IsIntegrationOnly(evidence))
                GoalOperationJournal.Completed(executionDirectory, goal, "conductor:obligation-auto-rebind",
                    $"OBLIGATION_AUTO_REBIND goal={goal.Id.Value} from={head} to={candidateSha} reason=integration-only");
    }

    private static void RecordPassedAtHeadRebinds(
        string? executionDirectory, Goal goal, string candidateSha, Dictionary<string, string> evidenceByHead)
    {
        foreach (var (head, evidence) in evidenceByHead)
            if (IsPassedAtHead(evidence))
                GoalOperationJournal.Completed(executionDirectory, goal, "conductor:obligation-auto-rebind",
                    $"OBLIGATION_AUTO_REBIND goal={goal.Id.Value} from={head} to={candidateSha} reason=passed-at-head");
    }

    private static bool IsBoundOrNonAcceptanceObligation(CriterionEvidenceObligation obligation) =>
        obligation.Owner != CriterionEvidenceOwner.Acceptance ||
        !string.IsNullOrWhiteSpace(obligation.ExpectedCandidateSha);

}
