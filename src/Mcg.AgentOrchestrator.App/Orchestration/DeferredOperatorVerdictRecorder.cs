using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class DeferredOperatorVerdictRecorder
{
    private const string HumanInputTarget = " verb=answer target=HumanInput:";
    private static readonly JsonSerializerOptions AttemptJson = new(JsonSerializerDefaults.Web);

    internal static void Record(
        Goal goal, AgentOrchestratorKernel kernel, string? candidateSha, string? passedAttemptId,
        string? orchestratorDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidateSha) || string.IsNullOrWhiteSpace(passedAttemptId) ||
            string.IsNullOrWhiteSpace(orchestratorDirectory))
            return;

        var pending = AcceptanceCriterionEvidence.OperatorPreLandingBlockers(goal, candidateSha)
            .Where(item => item.State == CriterionEvidenceState.Pending &&
                string.Equals(item.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (pending.Count == 0)
            return;

        var requests = kernel.HumanInputRequests
            .Where(request => request.GoalId == goal.Id && request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence)
            .ToDictionary(request => request.Id.Value, StringComparer.Ordinal);
        if (requests.Count == 0)
            return;

        GateReceipt[]? attempts = null;
        var timeline = goal.Timeline;
        for (var index = timeline.Count - 1; index >= 0 && pending.Count > 0; index--)
        {
            var entry = timeline[index];
            if (entry.OperatorIntentApplied is not { Verb: OperatorIntentVerbs.Answer, DecisionId: not null } applied)
                continue;
            var targetStart = entry.Message.LastIndexOf(HumanInputTarget, StringComparison.Ordinal);
            if (targetStart < 0 ||
                !requests.TryGetValue(entry.Message[(targetStart + HumanInputTarget.Length)..], out var request) ||
                request is not { IsCompleted: true, SupersededByRequestId: null } ||
                OperatorEvidenceWaitAnswerOutcome.ResolveOperatorObligation(goal, request) is not { } obligation ||
                !pending.Remove(obligation.Id))
                continue;

            // The latest applied answer controls even when it carries no eligible verdict.
            if (request.AuthoritativeAnswer is not { Origin: HumanInputAnswerOrigin.Operator } answer ||
                OperatorEvidenceWaitAnswerOutcome.ReadDeferredVerdict(applied.Outcome, obligation, answer) is not { } verdict)
                continue;

            if (attempts is null)
            {
                attempts = ReadPassedAttempts(orchestratorDirectory, goal.Id, candidateSha);
                if (!attempts.Any(item => item.AttemptId == passedAttemptId))
                    return;
            }

            var receipt = attempts.FirstOrDefault(item => item.CompletedAt > answer.AnsweredAt);
            if (receipt is null || obligation.FindReceipt(receipt.AttemptId) is not null)
                continue;

            kernel.RecordCriterionEvidence(goal.Id, obligation.Id, CriterionEvidenceOwner.Operator,
                candidateSha, receipt.AttemptId, obligation.RequiredScope, verdict == OperatorEvidenceVerdict.Passed, answer.Text);
        }
    }

    private static GateReceipt[] ReadPassedAttempts(string orchestratorDirectory, GoalId goalId, string candidateSha)
    {
        var directory = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts", goalId.Value);
        if (!Directory.Exists(directory))
            return [];

        var attempts = new List<GateReceipt>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.attempt.json"))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // The verdict uses gate metadata. Test-result rows are irrelevant to an operator's observation.
                if (JsonSerializer.Deserialize<GateReceipt>(stream, AttemptJson) is
                        { Outcome: ConductorParallelAcceptanceAttemptOutcome.Passed, CompletedAt: not null } attempt &&
                    attempt.Kind == ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind &&
                    !string.IsNullOrWhiteSpace(attempt.AttemptId) &&
                    string.Equals(Path.GetFileName(path), $"{attempt.AttemptId}.attempt.json", StringComparison.Ordinal) &&
                    string.Equals(attempt.GoalId, goalId.Value, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(attempt.BranchHeadSha, candidateSha, StringComparison.OrdinalIgnoreCase))
                    attempts.Add(attempt);
            }
            catch (JsonException)
            {
                // Malformed metadata is not evidence of a passed attempt.
            }
        }

        return attempts.OrderBy(item => item.CompletedAt).ThenBy(item => item.AttemptId, StringComparer.Ordinal).ToArray();
    }

    private sealed record GateReceipt(
        string AttemptId, string GoalId, string Kind, string? BranchHeadSha,
        ConductorParallelAcceptanceAttemptOutcome Outcome, DateTimeOffset? CompletedAt);
}
