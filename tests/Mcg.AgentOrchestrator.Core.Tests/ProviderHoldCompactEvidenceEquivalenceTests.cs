using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: fixed timestamps and private in-memory histories.
public sealed class ProviderHoldCompactEvidenceEquivalenceTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Start = new(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);
    private static readonly ProviderHoldBinding[] Bindings =
    [
        new("Anthropic", @"C:\fixture\acct-a", null),
        new("OpenAI", @"C:\fixture\acct-b", null)
    ];
    private static readonly string WorkerOutput = string.Concat(Enumerable.Repeat("Ordinary worker output.\n", 100));

    [Fact]
    public void FinishedHistoryMatchesWholeGoalHoldsSchedulesAndDiagnoses()
    {
        var goals = Enumerable.Range(0, 202).Select(CreateGoal).ToArray();
        Assert.All(goals, goal => Assert.True(goal.IsTerminal));
        var oracle = new List<DecisionSnapshot>();
        foreach (var count in new[] { 2, 4, 6, 8, 10, goals.Length })
        {
            var whole = goals[..count];
            var history = new ProviderHoldHistory();
            history.Replace(whole);
            var retained = history.Scope([]);
            Assert.Equal(whole.Select(goal => goal.Id), retained.Select(goal => goal.Id));

            var placed = whole[^1].Tasks.Single().LastVerification!.CompletedAt;
            foreach (var now in new[] { placed, placed.AddHours(1), placed.AddHours(6), placed.AddDays(2) })
            {
                var expected = ReadDecisions(whole, now);
                var actual = ReadDecisions(retained, now);
                Assert.Equal(expected.ExhaustedBindings, actual.ExhaustedBindings);
                Assert.Equal(expected.Bindings, actual.Bindings);
                Assert.Equal(expected.Rows, actual.Rows);
                oracle.Add(expected);
            }
        }

        Assert.Equal(ProviderFailureKind.BudgetExhausted, oracle[0].Bindings[0].Hold?.Reason);
        Assert.Equal(ProviderFailureKind.AuthenticationRequired, oracle[0].Bindings[1].Hold?.Reason);
        Assert.All(oracle[12].Bindings, decision => Assert.NotNull(decision.Schedule)); // Exit zero alone.
        Assert.All(oracle[16].Bindings, decision => Assert.Null(decision.Hold)); // Verified recovery.
        Assert.All(oracle[^1].Bindings, decision => Assert.NotNull(decision.Schedule));

        var pruned = new ProviderHoldHistory();
        pruned.Retain(goals, []);
        foreach (var binding in Bindings)
            Assert.Equal(ProviderHoldHistory.Answer(goals, binding.Provider, binding.Credential),
                ProviderHoldHistory.Answer(pruned.Scope([]), binding.Provider, binding.Credential));

        // Run this file at base 75b4814ea and at the candidate. The whole-goal digest
        // also detects shared reader changes that could make both sides agree in this run.
        var retainedIds = pruned.Retained.Select(goal => goal.Id.Value).ToArray();
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { oracle, retainedIds }));
        output.WriteLine($"Whole-goal oracle SHA-256 {Convert.ToHexString(digest)}");
    }

    private static DecisionSnapshot ReadDecisions(IReadOnlyCollection<Goal> scope, DateTimeOffset now) => new(
        ProviderHoldHistory.ExhaustedBindings(scope).Select(binding => binding.Key).Order(StringComparer.Ordinal).ToArray(),
        Bindings.Select(binding =>
        {
            var answer = ProviderHoldHistory.Answer(scope, binding.Provider, binding.Credential);
            return ProviderLimitSignals.TryGetHoldForIdentity(scope, binding.ScopedKey, out var hold)
                ? new BindingDecision(answer, hold, ProviderBudgetHoldSchedules.Evaluate(scope, hold, now))
                : new BindingDecision(answer, null, null);
        }).ToArray(),
        ProviderUsageHoldView.Read(scope, now).ToArray());

    private static Goal CreateGoal(int index)
    {
        var providerIndex = index % Bindings.Length;
        var binding = Bindings[providerIndex];
        var id = new GoalId($"hold-equivalence-{index:D3}");
        var task = new TaskSpec(new TaskId(id.Value), "Verify fixture", AgentRole.Tester);
        var goal = new Goal(id, "Finished provider observation", [task]);
        var at = Start.AddMinutes(index * 3);
        var completed = at.AddMinutes(1);
        var outcome = index / Bindings.Length % 5;
        var diagnostic = (outcome, providerIndex) switch
        {
            (0, 0) or (2, 1) => "API error (status 402 Payment Required): usage balance exhausted; resets in 5 minutes",
            (0, 1) or (2, 0) => "ERROR: 401 invalid credentials",
            (1, _) => "ERROR: 429 Too Many Requests",
            _ => ""
        };

        if (index == 2)
        {
            var probe = new ProviderBudgetHoldSchedules.ProbeMarker(binding.Key, at, 1, "parsed")
            {
                BindingIdentity = binding.ScopedKey,
                HoldPlacedAt = Start.AddMinutes(1)
            };
            goal.Append(new(id, task.Id, ProgressKind.TaskNote, ProviderBudgetHoldSchedules.FormatProbe(probe), at.AddSeconds(-1)));
        }

        task.RecordDispatch(new(providerIndex == 0 ? "claude-cli" : "codex-cli", "fixture", @"C:\fixture", at,
            ProviderName: binding.Provider, ModelName: providerIndex == 0 ? "claude-sonnet" : "gpt-codex",
            ClaudeCredentialSourceDirectory: binding.Credential));
        goal.Append(new(id, task.Id, ProgressKind.TaskDispatchRecorded, "Fixture dispatch", at));
        var succeeded = outcome is 3 or 4;
        task.RecordVerification(new("fixture", @"C:\fixture", succeeded ? 0 : 1, WorkerOutput,
            diagnostic, completed, ProviderFailureKind: outcome == 1 ? ProviderFailureKind.RateLimit : ProviderFailureKind.Unknown,
            DispatchStartedAt: at, CompletionVerdictVerifiedSuccess: outcome == 4));
        task.SetStatus(succeeded ? WorkTaskStatus.Completed : WorkTaskStatus.Failed);
        if (index == 200)
        {
            var reset = new ProviderBudgetHoldSchedules.ResetMarker(binding.Key, completed.AddHours(3), "fixture-reset")
            {
                BindingIdentity = binding.ScopedKey
            };
            goal.Append(new(id, task.Id, ProgressKind.TaskNote, ProviderBudgetHoldSchedules.FormatReset(reset), completed));
        }
        goal.SetStatus(succeeded ? GoalStatus.Completed : GoalStatus.Failed);
        return goal;
    }

    private sealed record BindingDecision(ProviderBudgetHoldSchedule? Answer, ProviderBudgetExhaustionHold? Hold,
        ProviderBudgetHoldSchedule? Schedule);

    private sealed record DecisionSnapshot(string[] ExhaustedBindings, BindingDecision[] Bindings, ProviderUsageHoldRow[] Rows);
}
