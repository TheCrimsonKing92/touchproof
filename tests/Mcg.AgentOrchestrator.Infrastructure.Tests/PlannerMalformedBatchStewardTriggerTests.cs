using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class PlannerMalformedBatchStewardTriggerTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void Planner_question_and_evidence_wait_together_without_contract_rejection()
    {
        var root = CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var planner = new TaskSpec(TaskId.New(), "Plan the implementation.", AgentRole.Planner);
            var developer = new TaskSpec(TaskId.New(), "Implement the plan.", AgentRole.Developer);
            var goal = kernel.CreateGoal("Route a Planner question with evidence", [planner, developer]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            var now = DateTimeOffset.UtcNow;
            kernel.RecordTaskDispatch(goal.Id, planner.Id, new TaskDispatchRecord("planner-worker", "planner.exe", root, now));
            var candidate = new string('a', 40);
            kernel.RecordDispatchBaseCommit(goal.Id, planner.Id, candidate);
            var output = string.Join(Environment.NewLine,
                "HUMAN_INPUT: Should criterion 1 change?",
                """
                PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"receipt","availability":"retrievable","store":"goal-events","needed":"the historical receipt","reason":"worker cannot read the store"}
                """,
                WorkerResultBlock("none", "source inspection", "not-run - Planner role", commit: "none",
                    blockers: "exact-blocker - criterion ruling needed"));

            // Direct recording isolates the kernel from runner classification.
            kernel.RecordDispatchExecutionResult(goal.Id, planner.Id,
                new TaskVerificationRecord("planner.exe", root, 0, output, string.Empty, now, WorkerResultPresent: true));

            Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
            Assert.Null(planner.LastVerification!.OrchestratorFailureReason);
            Assert.NotEqual("planner-output-contract-rejected", planner.LastVerification.CompletionVerdictRule);
            Assert.False(planner.LastVerification.CompletionVerdictVerifiedSuccess);
            var pending = kernel.GetPendingHumanInput(goal.Id);
            Assert.Equal(2, pending.Count);
            Assert.Contains(pending, request => request.Kind == HumanWaitKind.SpecClarification &&
                request.Question.Contains("Should criterion 1 change?", StringComparison.Ordinal));
            Assert.Contains(pending, request => request.PlannerEvidence?.EvidenceKey == "receipt");
            Assert.False(goal.IsTerminal);
            Assert.DoesNotContain(new ConductorStewardTriggerDetector().Detect(goal),
                trigger => trigger.Kind == ConductorStewardTriggerKind.PlannerOutputContractRejected);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
