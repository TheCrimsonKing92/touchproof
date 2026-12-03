using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each dispatch case owns its in-memory kernel and clock.
public sealed class DeveloperPlannerAmendmentRejectionTests
{
    private const string Amendment = """
        PLANNER_BRIEF_AMENDMENT: {"criterion_index":1,"defect":"Conflicts with regression.","evidence":"Existing.cs:1","proposed_text":"Preserve behavior."}
        """;

    [Theory]
    [InlineData(AgentRole.Developer)]
    [InlineData(AgentRole.Tester)]
    [InlineData(AgentRole.Reviewer)]
    public void ParseRejectsAmendmentFromNonPlanner(AgentRole role)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Amendment, role);

        Assert.True(result.IsMalformed);
        Assert.Empty(result.Directives);
        Assert.Contains("PLANNER_BRIEF_AMENDMENT", result.Diagnostic);
        Assert.Contains(role.ToString(), result.Diagnostic);
    }

    [Theory]
    [InlineData(AgentRole.Planner)]
    [InlineData(null)]
    public void ParseAcceptsAmendmentFromPlannerOrUnspecifiedRole(AgentRole? role)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Amendment, role);

        Assert.False(result.IsMalformed, result.Diagnostic);
        Assert.Equal(HumanWaitKind.PlannerBriefAmendment, Assert.Single(result.Directives).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DispatchRejectsDeveloperAmendmentBeforeRegistration(bool preParse)
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("Preserve existing behavior.");
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        var task = goal.Tasks.First(item => item.RequiredRole == AgentRole.Developer);
        const string command = "codex exec prompt";
        const string directory = @"C:\repo";
        var output = $"""
            {Amendment}
            WORKER_RESULT:
            files: none
            commands: none
            tests: not-run
            commit: none
            blockers: exact-blocker - the criterion conflicts with existing behavior
            assigned_scope_complete: false
            criteria_self_check: []
            model_fit: OpenAI/gpt-6.2-sol - adequate - regression fixture - deterministic output
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        Assert.True(WorkerResultBlockers.HasCompleteWorkerResult(output));
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
            "codex-cli", command, directory, clock.UtcNow, WorkerProviderKind: ProviderKind.OpenAICodexCli));
        Assert.Equal(WorkTaskStatus.Running, task.Status);

        var verification = new TaskVerificationRecord(
            command, directory, 0, output, string.Empty, clock.UtcNow,
            WorkerResultPresent: true, HeartbeatStandardOutputBytes: output.Length,
            PlannerEvidenceBatch: preParse
                ? AgentOutputDirectives.ParseHumanInputRequest(output, task.RequiredRole)
                : null);
        var exception = Record.Exception(() => kernel.RecordDispatchExecutionResult(goal.Id, task.Id, verification));

        Assert.Null(exception);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        var reason = task.LastVerification!.OrchestratorFailureReason;
        Assert.Contains("PLANNER_BRIEF_AMENDMENT", reason);
        Assert.Contains("Developer", reason);
        Assert.DoesNotContain(kernel.HumanInputRequests, request => request.Kind == HumanWaitKind.PlannerBriefAmendment);
    }
}
