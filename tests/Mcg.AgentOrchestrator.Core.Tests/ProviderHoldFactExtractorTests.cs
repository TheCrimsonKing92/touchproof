using Mcg.AgentOrchestrator.Core;

public sealed class ProviderHoldFactExtractorTests
{
    [Fact]
    public void Extract_MixedReceipts_PreservesHistoryOrderAndBothDispatchMatchers()
    {
        var at = DateTimeOffset.UnixEpoch;
        var dispatch = new TaskDispatchSnapshot("worker", "run", ".", at, ProviderName: "xAI",
            ClaudeCredentialSourceDirectory: "credential");
        var refusal = new TaskVerificationSnapshot("run", ".", 1, "", "ERROR: weekly usage limit reached",
            at.AddMinutes(1), DispatchAttemptAt: at);
        var success = refusal with { ExitCode = 0, StandardError = "", CompletionVerdictVerifiedSuccess = true };
        var rows = new[]
        {
            Row(1, refusal with { ProviderFailureKind = ProviderFailureKind.BudgetExhausted }),
            Row(2, success),
            Row(3, refusal, success with { CompletedAt = at.AddMinutes(2) }),
            Row(4, refusal with { DispatchAttemptAt = at.AddHours(-1) }),
            Row(5, refusal with { OrchestratorFailureReason = "dispatch failed" }),
            Row(6, refusal, refusal with { CompletedAt = at.AddMinutes(3) }),
            Row(7, refusal with { DispatchStartedAt = at, DispatchAttemptAt = at.AddSeconds(1) }),
            Row(8, refusal with { DispatchStartedAt = at, DispatchAttemptAt = null })
        };
        var goals = AgentOrchestratorKernel.FromSnapshot(new(rows.Select(row =>
        {
            var task = row.Tasks.Single();
            return new GoalSnapshot(row.GoalId, "History", row.Status,
                [new(task.TaskId, "Receipt", AgentRole.Tester, WorkTaskStatus.Completed, "tester",
                    null, task.LastVerification, task.VerificationHistory, task.LastDispatch, null,
                    DispatchHistory: task.DispatchHistory)], []);
        }).ToArray(), [])).Goals.ToDictionary(goal => goal.Id.Value);

        var facts = rows.Select(ProviderHoldFactExtractor.Extract).ToArray();
        foreach (var row in facts)
        {
            var goal = goals[row.GoalId];
            var full = ProviderHoldFactExtractor.Extract(goal);
            Assert.Equal(full.Exhaustions.ToArray(), row.Exhaustions.ToArray());
            Assert.Equal(ProviderHoldHistory.ExhaustedBindings([goal]), ProviderHoldFactExtractor.MergeBindings([row]));
            Assert.Equal(ProviderHoldHistory.SeedAttempts(goal), row.SeedAttempts);
            Assert.Equal(ProviderHoldHistory.SeedRecoveryAttempts(goal), row.RecoveryAttempts);
            Assert.Equal(full.SeedAttempts.ToArray(), row.SeedAttempts.ToArray());
            Assert.Equal(full.RecoveryAttempts.ToArray(), row.RecoveryAttempts.ToArray());
        }
        Assert.Equal(ProviderHoldHistory.ExhaustedBindings(rows.Select(row => goals[row.GoalId]).ToArray()),
            ProviderHoldFactExtractor.MergeBindings(facts));
        var matched = Assert.Single(facts[0].Exhaustions);
        Assert.Equal("credential", matched.Credential);
        Assert.Equal(at, matched.DispatchedAt);
        Assert.Equal("provider-budget-exhausted", matched.OutcomeRule);
        Assert.Single(facts[1].RecoveryAttempts);
        Assert.Single(facts[2].SeedAttempts);
        Assert.Single(facts[2].RecoveryAttempts);
        Assert.Empty(facts[3].SeedAttempts);
        Assert.Empty(facts[3].Exhaustions);
        Assert.Empty(facts[4].SeedAttempts);
        Assert.Empty(facts[4].Exhaustions);
        Assert.Equal(2, facts[5].Exhaustions.Length);
        Assert.Equal(2, facts[5].SeedAttempts.Length);
        Assert.Empty(facts[6].SeedAttempts);
        Assert.Empty(facts[6].Exhaustions);
        Assert.Single(facts[7].SeedAttempts);
        Assert.Equal(at, Assert.Single(facts[7].Exhaustions).DispatchedAt);

        ProviderUsageGoalEvidence Row(int number, params TaskVerificationSnapshot[] receipts)
        {
            var id = number.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);
            return new(id, GoalStatus.Completed, [new(id, AgentRole.Tester, WorkTaskStatus.Completed, "tester",
                dispatch, [dispatch], receipts[^1], receipts, null)], []);
        }
    }
}
