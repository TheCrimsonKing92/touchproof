using System.Text;
using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: all histories are local and all evaluation times are fixed.
public sealed class ProviderHoldRetainedCompactionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-17T11:07:00Z");
    private const string Budget = "API error (status 402 Payment Required): Grok Build usage balance exhausted; resets in 3h 20m";
    private const string Model = "You've hit your sonnet limit";
    private const string Auth = "ERROR: 401 invalid credentials";

    [Fact]
    public void ReadersPreserveRefusalsAndRecovery()
    {
        foreach (var goal in Fixtures())
        {
            var task = Assert.Single(goal.Tasks);
            var original = Assert.Single(task.VerificationHistory);
            var evidence = ProviderHoldEvidence.Read(original);
            var available = ProviderLimitSignals.HasAvailabilityEvidence(original);
            Assert.Equal(goal.Id.Value == "recovery", available);
            switch (goal.Id.Value)
            {
                case "budget":
                    Assert.Equal(new ProviderHoldEvidence(ProviderFailureKind.BudgetExhausted, Budget,
                        Start.AddMinutes(201)), evidence);
                    break;
                case "model":
                    Assert.Equal(ProviderFailureKind.BudgetExhausted, evidence.Kind);
                    Assert.Equal(Model, evidence.Line);
                    Assert.Equal("claude-sonnet-4-6", evidence.ScopedModel(Assert.Single(task.DispatchHistory)));
                    break;
                case "auth":
                    Assert.Equal(new ProviderHoldEvidence(ProviderFailureKind.AuthenticationRequired, Auth, null), evidence);
                    break;
                default:
                    Assert.True(original.Succeeded);
                    Assert.False(evidence.Confirmed);
                    break;
            }

            var copy = ProviderHoldRetainedCompaction.Compact(goal);
            Assert.NotSame(goal, copy);
            Assert.Same(copy, ProviderHoldRetainedCompaction.Compact(copy));
            foreach (var record in Records(copy))
            {
                Assert.Equal(evidence, ProviderHoldEvidence.Read(record));
                Assert.Equal(available, ProviderLimitSignals.HasAvailabilityEvidence(record));
                if (original.ExitCode == 0) Assert.Equal(0, Bytes(record));
            }
        }
    }

    [Fact]
    public void DroppingGuardEvidenceMustNotExposeAKindOnlyHold()
    {
        var task = new TaskSpec(new("guard-task"), "Guard", AgentRole.Tester);
        task.RecordVerification(new("fixture", @"C:\fixture", 1, new string('x', 256 * 1024),
            "Developer/Tester dispatch exited 0 but left the worktree dirty", Start,
            ProviderFailureKind: ProviderFailureKind.BudgetExhausted));
        var goal = new Goal(new("guard"), "Guard evidence", [task], Start);
        Assert.False(ProviderHoldEvidence.Read(Assert.Single(task.VerificationHistory)).Confirmed);
        Assert.Same(goal, ProviderHoldRetainedCompaction.Compact(goal));
    }

    [Fact]
    public void CommittedWorkerResultStillSuppressesBudgetHoldAfterReplace()
    {
        var goal = Observation("mixed", "xAI", "");
        var task = Assert.Single(goal.Tasks);
        task.RecordDispatch(new("fixture", "fixture", @"C:\fixture", Start.AddMinutes(2), ProviderName: "xAI"));
        task.RecordVerification(new("fixture", @"C:\fixture", 1, "", Budget, Start.AddMinutes(3),
            WorkerResultPresent: true, HasCommittedChanges: true,
            ProviderFailureKind: ProviderFailureKind.BudgetExhausted, DispatchStartedAt: Start.AddMinutes(2),
            EvidenceSource: VerificationEvidenceSource.Dispatch));
        Assert.False(ProviderHoldEvidence.Read(task.VerificationHistory[1]).Confirmed);

        var history = new ProviderHoldHistory();
        history.Replace([goal]);
        var retained = Assert.Single(history.Retained);
        var stored = Assert.Single(retained.Tasks);
        Assert.Equal(2, stored.VerificationHistory.Count);
        Assert.True(stored.VerificationHistory[1].HasCommittedChanges);
        Assert.False(ProviderHoldEvidence.Read(stored.VerificationHistory[1]).Confirmed);
        Assert.False(ProviderHoldEvidence.Read(stored.LastVerification!).Confirmed);
        Assert.Empty(ProviderHoldHistory.ExhaustedBindings(history.Scope([])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetainedTextFitsBudgetWithoutChangingCaller(bool replace)
    {
        var goals = Fixtures();
        var before = goals.SelectMany(Records).ToArray();
        Assert.All(before, row => Assert.True(Bytes(row) >= 256 * 1024));
        var history = new ProviderHoldHistory();
        if (replace) history.Replace(goals);
        else history.Retain(goals, []);

        Assert.Equal(before, goals.SelectMany(Records));
        if (replace) Assert.Equal(goals.Length, history.Retained.Count);
        Assert.Contains(history.Retained, goal => goal.Id.Value == "budget");
        foreach (var stored in history.Retained)
        {
            var source = Assert.Single(goals, goal => goal.Id == stored.Id);
            Assert.NotSame(source, stored);
            Assert.Equal(source.Status, stored.Status);
            Assert.Equal(source.Timeline, stored.Timeline);
            var task = Assert.Single(stored.Tasks);
            var original = Assert.Single(source.Tasks);
            Assert.Equal(original.Status, task.Status);
            Assert.Equal(original.DispatchHistory, task.DispatchHistory);
            Assert.Single(task.VerificationHistory);
            Assert.All(Records(stored), row => Assert.InRange(Bytes(row), 0, 1024));
        }
    }

    [Fact]
    public void RetentionMatchesUncompactedIdsAnswersAndSchedules()
    {
        var goals = Fixtures();
        var baseline = new ProviderHoldHistoryLegacyRetain();
        baseline.Retain(goals, []);
        var history = new ProviderHoldHistory();
        history.Retain(goals, []);
        Assert.True(baseline.Retained.Count < goals.Length);
        Assert.Equal(baseline.Retained.Select(g => g.Id), history.Retained.Select(g => g.Id));
        Compare(baseline.Retained, history.Scope([]));
        history.Replace(goals);
        Compare(goals, history.Scope([]));

        static void Compare(IReadOnlyCollection<Goal> originals, IReadOnlyCollection<Goal> retained)
        {
            var bindings = ProviderHoldHistory.ExhaustedBindings(originals);
            Assert.NotEmpty(bindings);
            Assert.Equal(bindings.OrderBy(b => b.Provider), ProviderHoldHistory.ExhaustedBindings(retained)
                .OrderBy(b => b.Provider));
            Assert.NotNull(ProviderHoldHistory.Answer(originals, "xAI", null));
            foreach (var binding in bindings)
            {
                Assert.Equal(ProviderHoldHistory.Answer(originals, binding.Provider, binding.Credential),
                    ProviderHoldHistory.Answer(retained, binding.Provider, binding.Credential));
                Assert.True(ProviderLimitSignals.TryGetExactHold(originals, binding, out var expected));
                Assert.True(ProviderLimitSignals.TryGetExactHold(retained, binding, out var actual));
                var now = Start.AddHours(4);
                Assert.Equal(ProviderBudgetHoldSchedules.Evaluate(originals, expected, now),
                    ProviderBudgetHoldSchedules.Evaluate(retained, actual, now));
            }
        }
    }

    [Fact]
    public void RetainPreservesScopeIdentityForInlineLegacyDiagnostics()
    {
        var task = new TaskSpec(new("inline-task"), "Inline receipt", AgentRole.Tester);
        task.RecordDispatch(new("fixture", "fixture", @"C:\fixture", Start, ProviderName: "xAI"));
        task.RecordVerification(new("fixture", @"C:\fixture", 1, "", "Provider budget exhausted.",
            Start.AddMinutes(1), ProviderFailureKind: ProviderFailureKind.BudgetExhausted, DispatchStartedAt: Start));
        var goal = new Goal(new("inline"), "Legacy receipt", [task]);
        var history = new ProviderHoldHistory();
        history.Retain(goal, []);
        Assert.Same(goal, Assert.Single(history.Scope([])));
    }

    private static IEnumerable<TaskVerificationRecord> Records(Goal goal) =>
        goal.Tasks.SelectMany(task => task.VerificationHistory.Append(task.LastVerification!));

    private static int Bytes(TaskVerificationRecord row) =>
        Encoding.UTF8.GetByteCount(row.StandardOutput) + Encoding.UTF8.GetByteCount(row.StandardError) +
        Encoding.UTF8.GetByteCount(row.FullStandardOutput ?? "") + Encoding.UTF8.GetByteCount(row.FullStandardError ?? "") +
        Encoding.UTF8.GetByteCount(row.AuthoritativeStandardOutput ?? "") +
        Encoding.UTF8.GetByteCount(row.AuthoritativeStandardError ?? "");

    private static Goal[] Fixtures() =>
    [
        Observation("budget", "xAI", Budget),
        Observation("model", "Anthropic", Model),
        Observation("auth", "OpenAI", Auth),
        Observation("recovery", "recovered", ""),
        Observation("success", "other", "")
    ];

    private static Goal Observation(string id, string provider, string line)
    {
        var noise = new string('x', 256 * 1024);
        var task = new TaskSpec(new($"{id}-task"), "Provider observation", AgentRole.Tester);
        task.RecordDispatch(new("fixture", "fixture", @"C:\fixture", Start, ProviderName: provider,
            ModelName: "claude-sonnet-4-6"));
        task.RecordVerification(new("fixture", @"C:\fixture", line.Length == 0 ? 0 : 1,
            id == "model" ? Model : noise, id == "model" ? "" : line, Start.AddMinutes(1),
            StandardErrorPath: $"{id}.err", DispatchStartedAt: Start,
            FullStandardOutput: id == "model" ? Model : noise,
            FullStandardError: id == "model" ? noise : line,
            CompletionVerdictVerifiedSuccess: id == "recovery",
            EvidenceSource: VerificationEvidenceSource.Dispatch, DispatchAttemptAt: Start));
        return new(new(id), "Provider evidence", [task], Start);
    }
}
