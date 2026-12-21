using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class HumanWaitsTextView
{
    internal static int Print(
        IReadOnlyList<HumanInputRequest> requests,
        DateTimeOffset now,
        bool includeHistory = false, IReadOnlyCollection<Goal>? goals = null, bool compact = false)
    {
        if (compact)
        {
            var compaction = GlobalAttentionWaitCompaction.Compute(requests, goals ?? []);
            if (compaction.HasOmissions)
                Console.WriteLine($"Omitted: {compaction.OmittedGateEvidenceLines} Gate evidence lines; {compaction.OmittedFollowUpWaits} follow-up waits on completed goals. See attention show <goal>.");
            requests = compaction.Retained;
            if (requests.Count == 0)
                return 0;
        }
        else
        {
            foreach (var goal in goals ?? [])
                foreach (var item in GlobalAttentionWaitCompaction.CurrentGateEvidence(goal))
                    Console.WriteLine($"  Gate evidence: identity={System.Text.Json.JsonSerializer.Serialize(item.PlannerIdentity)} goal={goal.Id} owner=acceptance-gate availability=post-implementation next=Acceptance executes [{string.Join(", ", item.Selectors)}]" +
                        (GateTestObligationWaivers.DescribeWaiver(goal, item) is { } waiver ? " " + waiver : ""));
        }
        Console.WriteLine();
        Console.WriteLine(includeHistory
            ? $"Human waits: {requests.Count} wait(s)"
            : $"Human waits: {requests.Count} active wait(s)");

        if (requests.Count == 0)
        {
            Console.WriteLine("  none");
            Console.WriteLine();
            return 0;
        }

        foreach (var request in requests)
        {
            var ageSeconds = Math.Max(0, (long)(now - request.CreatedAt).TotalSeconds);
            Console.WriteLine($"  [{request.Kind}] {request.Id.Value[..8]} goal={request.GoalId.Value[..8]} task={request.TaskId?.Value[..8] ?? "goal"} age={ageSeconds}s");
            if (request.IsCompleted)
            {
                var status = request.WasDismissed ? "dismissed" :
                    request.AuthoritativeAnswer is { IsAutoDefaulted: true } ? "auto-defaulted" : "answered";
                Console.WriteLine($"    status: {status} at {request.AnsweredAt:u}");
                if (!string.IsNullOrWhiteSpace(request.Answer))
                    Console.WriteLine($"    resolution: {request.Answer}");
            }
            Console.WriteLine($"    flags: auto-defaultable={request.IsAutoDefaultable}; dismissible={request.IsDismissible}; answer-required={request.IsAnswerRequired}; externally-blocked={request.IsExternallyBlocked}");
            Console.WriteLine($"    question: {request.Question}");
            if (request.PlannerEvidence is { } payload)
                Console.WriteLine($"    evidence: identity={System.Text.Json.JsonSerializer.Serialize(request.PlannerIdentity)} owner={request.EvidenceOwner ?? "operator"} availability={payload.Availability} next={request.ResumeCommand}");
            if (!compact && (goals ?? []).Any(goal => PostLandingFollowUpAttention.IsFollowUp(goal, request)))
                Console.WriteLine($"    follow-up: {PostLandingFollowUpAttention.Label}");
            var resumeCommand = PlannerBriefAmendmentWaitSpec.DisplayResumeCommand(request);
            if (!PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request) && string.Equals(
                request.ResumeCommand,
                HumanInputRequest.BuildDefaultResumeCommand(request.Id),
                StringComparison.Ordinal))
                resumeCommand = $"attention answer {request.GoalId.Value[..8]} {request.Id.Value[..8]} <answer>";
            Console.WriteLine($"    resume: {resumeCommand}");
        }

        Console.WriteLine();
        return requests.Count;
    }

}
