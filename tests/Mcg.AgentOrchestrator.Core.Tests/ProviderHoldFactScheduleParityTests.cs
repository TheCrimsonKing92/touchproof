using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each case owns its kernel, clock and receipts.
public sealed class ProviderHoldFactScheduleParityTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);
    private sealed class Clock : IClock { public DateTimeOffset UtcNow { get; set; } = Start; }
    private readonly Clock _clock = new();
    private readonly AgentOrchestratorKernel _kernel;

    public ProviderHoldFactScheduleParityTests() => _kernel = new(_clock);

    [Fact]
    public void Evaluate_ClearedOutput_PreservesExtractedSchedule()
    {
        var goal = Refuse(0);
        var expected = Expected();
        var facts = ProviderHoldFactExtractor.Extract(goal);
        var snapshot = goal.ToSnapshot();
        var task = Assert.Single(snapshot.Tasks);
        var verification = Assert.Single(task.VerificationHistory!);
        Assert.NotEmpty(verification.StandardError);
        var cleared = verification with
        {
            StandardError = "", StandardOutput = "", AuthoritativeStandardError = null, AuthoritativeStandardOutput = null
        };
        var clone = snapshot with { Tasks = [task with { LastVerification = cleared, VerificationHistory = [cleared] }] };
        var stripped = Assert.Single(AgentOrchestratorKernel.FromSnapshot(new([clone], [])).Goals);
        Assert.Empty(Assert.Single(Assert.Single(stripped.Tasks).VerificationHistory).StandardError);
        Assert.Equal(ProviderFailureKind.BudgetExhausted, Assert.Single(facts.Schedule.Observations).Kind);
        Assert.Equal(expected, ProviderHoldFactScheduleEvaluator.Evaluate([facts], expected.Hold));
    }

    [Fact]
    public void Evaluate_PlainExhaustion_MatchesBackoff()
    {
        Refuse(0);
        var schedule = Compare();
        Assert.Equal(1, schedule.Attempt);
        Assert.Equal(Start.AddMinutes(31), schedule.NextProbeAt);
    }

    [Fact]
    public void Evaluate_ReservedThenDispatchedProbe_MatchesBothPhases()
    {
        Refuse(0);
        var due = Expected().NextProbeAt;
        _clock.UtcNow = due;
        var probe = NewGoal();
        Note(probe, ProviderBudgetHoldSchedules.FormatProbe(new(Expected().Hold.BindingKey, due, 1, "backoff")));
        Assert.Equal(probe.Id, Compare().AdmittedGoalId);
        Dispatch(probe, due);
        var running = Compare();
        Assert.True(running.ProbeInFlight);
        Assert.Equal("running", running.LastProbeOutcome);
    }

    [Fact]
    public void Evaluate_OperatorReset_MatchesGeneration()
    {
        var goal = Refuse(0);
        var hold = Expected().Hold;
        _clock.UtcNow = Start.AddMinutes(2);
        Note(goal, ProviderBudgetHoldSchedules.FormatReset(new(hold.BindingKey, Start.AddHours(2), "refill")
            { BindingIdentity = hold.BindingIdentity }));
        var schedule = Compare();
        Assert.Equal("operator", schedule.ResetSource);
        Assert.Equal("refill", schedule.ResetIntentId);
    }

    [Fact]
    public void Evaluate_StandaloneAvailability_MatchesOutcome()
    {
        var goal = Refuse(0);
        var schedule = Expected();
        _clock.UtcNow = schedule.NextProbeAt.AddMinutes(1);
        Note(goal, ProviderBudgetHoldSchedules.FormatStandaloneResult(new(schedule.Hold.BindingKey,
            schedule.Hold.PlacedAt, schedule.NextProbeAt, 1, schedule.NextProbeAt, "available", "verified")));
        // Availability releases the live hold. Evaluate the original placement explicitly.
        var expected = ProviderBudgetHoldSchedules.Evaluate(_kernel.Goals, schedule.Hold, _clock.UtcNow);
        var result = ProviderHoldFactScheduleEvaluator.Evaluate(Persisted(), schedule.Hold);
        Assert.Equal(expected, result);
        Assert.Equal("available", result.LastProbeOutcome);
        Assert.Equal(2, result.Attempt);
    }

    [Fact]
    public void Evaluate_ExplicitRecovery_DropsEarlierRefusal()
    {
        var goal = Refuse(0);
        var id = goal.Tasks.Single().Id;
        _kernel.ReportTaskProgress(goal.Id, id, WorkTaskStatus.Failed, "Exhausted.");
        _clock.UtcNow = Start.AddMinutes(2);
        _kernel.RetryTask(goal.Id, id, "Replenished.", RetryCause.ProviderBudgetRecovery);
        Refuse(3);
        Assert.Equal(1, Compare().Attempt);
    }

    [Fact]
    public void Evaluate_RemoveOneSupersession_ChangesAttemptAndDueTime()
    {
        Refuse(0);
        var success = NewGoal();
        var at = Start.AddMinutes(2);
        Dispatch(success, at);
        _clock.UtcNow = at.AddMinutes(1);
        success.Tasks.Single().RecordVerification(new("fixture", ".", 0, "", "", _clock.UtcNow,
            DispatchStartedAt: at, EvidenceSource: VerificationEvidenceSource.Dispatch, CompletionVerdictVerifiedSuccess: true));
        Refuse(4);
        var expected = Expected();
        var facts = Persisted();
        Assert.Equal(1, expected.Attempt);
        Assert.Equal(expected, ProviderHoldFactScheduleEvaluator.Evaluate(facts, expected.Hold));

        var row = Assert.Single(facts, item => item.GoalId == success.Id.Value);
        Assert.Single(row.Schedule.Supersessions);
        var missing = row with { Schedule = row.Schedule with { Supersessions = [] } };
        var actual = ProviderHoldFactScheduleEvaluator.Evaluate(facts.Select(item => item == row ? missing : item), expected.Hold);
        Assert.NotEqual(expected, actual);
        Assert.Equal(2, actual.Attempt);
        Assert.NotEqual(expected.NextProbeAt, actual.NextProbeAt);
    }

    [Fact]
    public void Evaluate_ModelRefusal_MatchesScopedBinding()
    {
        Refuse(0, "claude-sonnet-4-6");
        Assert.Equal("claude-sonnet-4-6", Compare().Hold.ModelName);
    }

    private ProviderBudgetHoldSchedule Compare()
    {
        var expected = Expected();
        var actual = ProviderHoldFactScheduleEvaluator.Evaluate(Persisted(), expected.Hold);
        // Synthesized record equality also includes the internal quota confirmation flag.
        Assert.Equal(expected, actual);
        Assert.Equal(expected.QuotaConfirmedByProbe, actual.QuotaConfirmedByProbe);
        return actual;
    }

    private ProviderHoldFacts[] Persisted() => JsonSerializer.Deserialize<ProviderHoldFacts[]>(
        JsonSerializer.Serialize(_kernel.Goals.Select(ProviderHoldFactExtractor.Extract).ToArray()))!;

    private ProviderBudgetHoldSchedule Expected()
    {
        var binding = Assert.Single(ProviderHoldHistory.ExhaustedBindings(_kernel.Goals.ToArray()));
        Assert.True(ProviderLimitSignals.TryGetExactHold(_kernel.Goals, binding, out var hold));
        return ProviderBudgetHoldSchedules.Evaluate(_kernel.Goals, hold, _clock.UtcNow);
    }

    private Goal NewGoal()
    {
        var goal = _kernel.CreateGoal("Provider schedule", [new TaskSpec(TaskId.New(), "Verify", AgentRole.Tester)]);
        _kernel.ActivateGoal(goal.Id, [new AgentDefinition(new("tester"), "tester", AgentRole.Tester,
            new("xAI", "fixture", ModelCapability.Text | ModelCapability.Code | ModelCapability.ToolUse, SubscriptionMode.ApiKey))]);
        return goal;
    }

    private void Note(Goal goal, string text) => _kernel.RecordTaskNote(goal.Id, goal.Tasks.Single().Id, text);

    private void Dispatch(Goal goal, DateTimeOffset at, string? model = null) =>
        _kernel.RecordTaskDispatch(goal.Id, goal.Tasks.Single().Id, new("fixture", "fixture", ".", at,
            ProviderName: model is null ? "xAI" : "Anthropic", ModelName: model));

    private Goal Refuse(int minute, string? model = null)
    {
        var at = Start.AddMinutes(minute);
        _clock.UtcNow = at;
        var goal = NewGoal();
        Dispatch(goal, at, model);
        _clock.UtcNow = at.AddMinutes(1);
        // Manual verification suppresses unclassified diagnostics. Exercise dispatch text extraction.
        goal.Tasks.Single().RecordVerification(new("fixture", ".", 1,
            model is null ? "" : "You've hit your sonnet limit",
            model is null ? "ERROR: weekly usage limit reached" : "", _clock.UtcNow,
            DispatchStartedAt: at, EvidenceSource: VerificationEvidenceSource.Dispatch));
        return goal;
    }
}
