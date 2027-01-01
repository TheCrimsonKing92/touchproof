using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns the grouped projection pipeline and reporting for the candidate set used by both planners.
internal static class GroupedAdmissionCandidateProjection
{
    internal static GateReadyCandidateProjectionResult Project(
        GateReadyCandidateProjectionResult projection, Goal goal,
        IReadOnlyList<HumanInputRequest> pending, string? executionDirectory) =>
        GroupedAdmissionOwnerApprovalHold.Apply(
            OperatorAnswerTranscriptionHold.Apply(GroupedAdmissionLandingHold.Apply(projection, pending, goal),
                pending, goal), goal, executionDirectory);

    internal static GateReadyCandidateProjectionResult Project(
        GateReadyCandidateProjectionResult projection, Goal goal, AgentOrchestratorKernel? kernel,
        string? executionDirectory, AdmissionFactsDriverState facts, Action<LandingApprovalObservation>? observeApproval)
    {
        var pending = kernel?.GetPendingHumanInput(goal.Id) ?? [];
        var landingProjection = GroupedAdmissionLandingHold.Apply(projection, pending, goal);
        var transcription = OperatorAnswerTranscriptionHold.Apply(landingProjection, kernel?.HumanInputRequests ?? [], goal);
        return facts.ApplyApproval(goal, transcription, executionDirectory, observeApproval);
    }

    internal static ConductorSpeculativeAcceptanceCandidate[] ProjectAll(
        IEnumerable<Goal> goals, ConductorDriver driver, ConductorAutonomyPolicy policy,
        AgentOrchestratorKernel kernel, int tick, Action<string> recordProgress, IEnumerable<Goal>? additionalFactsGoals = null,
        LandingApprovalHoldEvents? approvalEvents = null)
    {
        var observed = goals.ToArray();
        driver.BeginAdmissionFacts(observed.Concat(additionalFactsGoals ?? []).DistinctBy(goal => goal.Id), kernel);
        foreach (var line in driver.AdmissionFacts.Reader?.DrainReports() ?? []) recordProgress(line);
        var approvals = approvalEvents is null ? null : new List<LandingApprovalObservation>();
        Action<LandingApprovalObservation>? observeApproval = approvals is null ? null : approvals.Add;
        var candidates = ConductorTickStepLedger.ObserveProjections(observed).Select(goal => new ConductorSpeculativeAcceptanceCandidate(
            goal.Id, driver.ProjectGroupedAdmissionCandidate(goal, policy, kernel, observeApproval))).ToArray();
        GroupedAdmissionOwnerApprovalHold.ReportExclusions(candidates, tick, recordProgress);
        var facts = driver.AdmissionFacts;
        RecordTranscriptionReleases(observed, kernel, candidates,
            id => facts.Active ? facts.Reader?.Facts(id)?.Inputs.Branch : null);
        approvalEvents?.Observe(approvals!);
        return candidates;
    }

    private const string ReleasedToken = "EVIDENCE_TRANSCRIPTION_RELEASED";

    internal static void RecordTranscriptionReleases(IEnumerable<Goal> goals, AgentOrchestratorKernel kernel,
        IEnumerable<ConductorSpeculativeAcceptanceCandidate> candidates, Func<GoalId, string?>? admissionRevision = null)
    {
        var requests = kernel.HumanInputRequests.ToLookup(request => request.GoalId);
        var projections = candidates.ToDictionary(item => item.GoalId, item => item.ProjectionResult);
        foreach (var goal in goals)
        {
            var projection = projections[goal.Id];
            var revision = (projection as GateReadyCandidateProjectionResult.Ready)?.Projection.BranchRevision
                ?? admissionRevision?.Invoke(goal.Id);
            var heldId = projection is GateReadyCandidateProjectionResult.Excluded
                { Reason: GateReadyCandidateExclusionReason.EvidenceTranscriptionPending } excluded
                ? excluded.HoldRequestId : null;
            HashSet<string>? recordedRequests = null;
            foreach (var (request, reason) in OperatorAnswerTranscriptionHold.SelectReleased(
                requests[goal.Id], goal, revision, requireAdmissionRevision: true))
            {
                if (request.Id.Value == heldId)
                    continue;

                recordedRequests ??= RecordedReleaseRequests(goal);
                var requestKey = $"request={request.Id.Value}";
                if (recordedRequests.Contains(requestKey))
                    continue;

                kernel.RecordGoalPolicyDecision(goal.Id, $"{ReleasedToken} {requestKey} reason={reason}");
                recordedRequests.Add(requestKey);
            }
        }
    }

    private static HashSet<string> RecordedReleaseRequests(Goal goal)
    {
        var requests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in goal.Timeline)
        {
            if (entry.Kind == ProgressKind.GoalPolicyDecision &&
                entry.Message.Split(' ', 3) is [ReleasedToken, var requestKey, _])
                requests.Add(requestKey);
        }
        return requests;
    }
}
