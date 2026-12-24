using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;
using Scenario = ConductorDriverTestsPreTesterDeferredEvidenceExitNotes.Scenario;

public sealed class PreTesterRepeatedOverdueExitTests
{
    [Fact]
    [Trait("Category", "CrossTick")]
    public void TwoFinishedOverdueAttemptsAbandonEntryAndDispatchTesterWithoutThirdAttempt()
    {
        using var fixture = new BackgroundScenario();
        var launched = fixture.Start();
        fixture.SeedOverdueAttempts(launched, 2);
        fixture.PredictedSeconds = 200;

        var result = fixture.Advance();

        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal([AgentRole.Tester], fixture.Roles);
        Assert.Single(fixture.Launches);
        Assert.Single(fixture.LaunchRequests);
        Assert.Equal(2, fixture.AttemptFileCount);
        var entry = fixture.LatestEntry;
        Assert.NotNull(entry);
        Assert.Equal("abandoned", entry.Outcome);
        Assert.Equal(launched.FocusedEvidenceReceiptId, entry.ReceiptId);
        Assert.Equal("repeated-overdue", entry.AbandonmentReason);
        var note = Assert.Single(fixture.ExitNotes());
        Assert.Contains("exit=repeated-overdue", note, StringComparison.Ordinal);
        Assert.Contains("overdue_cancellations=2 threshold=2", note, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "CrossTick")]
    [InlineData(1, false, false)]
    [InlineData(2, true, false)]
    [InlineData(2, false, true)]
    public void OneMatchingOrTwoUnrelatedOverdueAttemptsPermitRelaunch(int count, bool otherReceipt, bool otherHead)
    {
        using var fixture = new BackgroundScenario();
        var launched = fixture.Start();
        fixture.SeedOverdueAttempts(launched, count, otherReceipt, otherHead);

        var result = fixture.Advance();

        Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Empty(fixture.Roles);
        Assert.Equal(2, fixture.Launches.Count);
        Assert.Equal(2, fixture.LaunchRequests.Count);
        Assert.Equal(fixture.LaunchRequests[0], fixture.LaunchRequests[1]);
        Assert.Equal(launched.FocusedEvidenceReceiptId, fixture.Launches[1].FocusedEvidenceReceiptId);
        Assert.Equal(launched.BranchHeadSha, fixture.Launches[1].BranchHeadSha);
        Assert.Equal("started", fixture.LatestEntry?.Outcome);
        Assert.Empty(fixture.ExitNotes());
    }

    [Fact]
    [Trait("Category", "CrossTick")]
    public void LiveThenCompletedAttemptKeepsItsOutcomeWhenPredictionRises()
    {
        using var fixture = new BackgroundScenario();
        var launched = fixture.Start();
        fixture.PredictedSeconds = 200;
        Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Advance().Outcome);
        Assert.Empty(fixture.Roles);
        Assert.Single(fixture.LaunchRequests);
        fixture.CompleteAttempt(launched);

        var result = fixture.Advance();

        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal([AgentRole.Tester], fixture.Roles);
        Assert.Single(fixture.Launches);
        Assert.Equal("green", fixture.LatestEntry?.Outcome);
        Assert.Empty(fixture.ExitNotes());
    }

    private sealed class BackgroundScenario : IDisposable
    {
        private const int HolderPid = 7103;
        private readonly Scenario _scenario = new("deferred naming DeferredAlphaTests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests", "DeferredAlphaTests");
        private readonly ConductorParallelAcceptanceAttemptCoordinator _coordinator;
        private readonly ConductorDriver _driver;

        internal double PredictedSeconds { get; set; } = 1;
        internal List<AgentRole> Roles { get; } = [];
        internal List<ConductorParallelAcceptanceAttempt> Launches { get; } = [];
        internal List<string> LaunchRequests { get; } = [];
        internal int AttemptFileCount => Directory.GetFiles(AttemptDirectory, "*.attempt.json").Length;
        internal PreTesterEvidenceEntry? LatestEntry =>
            PreTesterEvidenceIndexLines.Latest(_scenario.Goal, _scenario.Tester.Id, _scenario.Candidate);
        private string AttemptDirectory => Path.Combine(_scenario.Root, "attempts", _scenario.Goal.Id.Value);

        internal BackgroundScenario()
        {
            _coordinator = new(Path.Combine(_scenario.Root, "attempts"), TrunkBranchName.Default,
                isProcessAlive: processId => processId == HolderPid,
                launchOwnedProcess: launch =>
                {
                    Launches.Add(launch.Attempt);
                    return new(HolderPid);
                },
                acquireStableSlotLease: (_, _) => null);
            _driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => NoPreReviewContext(_scenario.Candidate),
                focusedEvidenceAttemptCoordinator: _coordinator,
                runFocusedEvidence: (_, _) => throw new Xunit.Sdk.XunitException("The fake holder owns execution."),
                dispatchAndStart: goal =>
                {
                    Roles.Add(goal.Tasks.First(task => task.Status == WorkTaskStatus.Assigned).RequiredRole);
                    return DispatchStartOutcome.Started();
                },
                recordTaskNote: (goal, task, note) => _scenario.Kernel.RecordTaskNote(goal, task, note),
                executionDirectory: _scenario.Root);
            _driver.PreTesterRecorder = new(
                (goal, task, entry, note) => _scenario.Kernel.RecordFindingEvidenceRequest(goal, task, entry, note),
                (goal, task, entry, note) => _scenario.Kernel.RecordFindingEvidenceRun(goal, task, entry, note));
            _driver.OverrideDeveloperCompletionStructuralPreflightForTests(
                _ => new DeveloperCompletionStructuralFindings(false, "clean"), TimeSpan.FromSeconds(5));
            _driver.PreTesterLaunchRequestProbe = (_, receiptId) => LaunchRequests.Add(receiptId);
            _driver.PreTesterSerialCostInputs = (_, _) => new(
                new Dictionary<string, double> { ["DeferredAlphaTests"] = PredictedSeconds },
                1, new(40, 15, 5));
        }

        internal ConductorAdvanceResult Advance() => _driver.AdvanceOnce(_scenario.Goal, ConductorAutonomyPolicy.Conservative);

        internal IReadOnlyList<string> ExitNotes() => _scenario.ExitNotes();

        internal ConductorParallelAcceptanceAttempt Start()
        {
            Assert.IsType<ConductorAdvanceOutcome.Held>(Advance().Outcome);
            Assert.Empty(Roles);
            Assert.Single(Launches);
            var attempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(_coordinator.TryReadLatest(_scenario.Goal.Id.Value));
            Assert.Equal(attempt.FocusedEvidenceReceiptId, Assert.Single(LaunchRequests));
            Assert.Equal("started", LatestEntry?.Outcome);
            return attempt;
        }

        internal void SeedOverdueAttempts(ConductorParallelAcceptanceAttempt attempt, int count,
            bool otherReceipt = false, bool otherHead = false)
        {
            for (var index = 0; index < count; index++)
            {
                var id = index == 0 ? attempt.AttemptId : $"older-overdue-{index}";
                var at = attempt.StartedAt.AddMinutes(-index);
                var seeded = attempt with
                {
                    AttemptId = id,
                    StartedAt = at,
                    CompletedAt = at,
                    ReconciledAt = at,
                    Outcome = ConductorParallelAcceptanceAttemptOutcome.Cancelled,
                    Detail = "focused-evidence-overdue elapsed=101s bound=100s",
                    FocusedEvidenceReceiptId = otherReceipt ? "different-receipt" : attempt.FocusedEvidenceReceiptId,
                    BranchHeadSha = otherHead ? "ccc3333" : attempt.BranchHeadSha,
                    MetadataPath = Path.Combine(AttemptDirectory, $"{id}.attempt.json")
                };
                File.WriteAllText(seeded.MetadataPath, JsonSerializer.Serialize(seeded, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
        }

        internal void CompleteAttempt(ConductorParallelAcceptanceAttempt attempt)
        {
            var candidate = ConductorParallelAcceptanceCandidate.Create(_scenario.Goal, 0, [], branchHeadSha: _scenario.Candidate);
            _coordinator.RunAttemptForTests(attempt, candidate, ConductorAutonomyPolicy.Conservative,
                (current, _, _, _, _) => ConductorParallelAcceptanceRunResult.Focused(current,
                    ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                        _scenario.Root, attempt.FocusedEvidenceRequest!, _scenario.Candidate)));
            Assert.True(File.Exists(attempt.ResultPath));
        }

        public void Dispose() => _scenario.Dispose();
    }
}
