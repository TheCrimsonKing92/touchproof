using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its repository, state and ledgers. Clocks and build callbacks are injected.
public sealed class CompletionBuildDeadlineSizingTests
{
    private static readonly TimeSpan MeasuredProjectMean = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RemoteBudget = TimeSpan.FromMinutes(5);

    [Fact]
    public void RelaunchRecovery_SizedLedger_DeadlineIncludesSizedBudgetAndRemoteAllowance()
    {
        var fixture = RelaunchBuildRecoveryWorkflowTests.FailedFixture();
        var original = fixture.Task.CompletionBuildEvidence!;
        var sized = SeedLedger(fixture, original);
        var now = fixture.Clock.UtcNow;

        var recovery = Coordinator(fixture).RequestRelaunchRecovery(fixture.Kernel, fixture.GoalId,
            fixture.TaskId, CompletionBuildEvidenceTarget.From(original));

        Assert.Equal(TimeSpan.FromMinutes(15), sized.Budget);
        Assert.True(sized.Budget > OrchestratorBuildEvidenceCheck.DefaultTimeout);
        Assert.Equal(sized.Budget + RemoteBudget, recovery.Deadline - now);
        Assert.True(recovery.Deadline - now > MeasuredProjectMean);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RelaunchRecovery_NoUsableHistory_DeadlineIncludesFloorAndRemoteAllowance(bool cachedRow)
    {
        var fixture = RelaunchBuildRecoveryWorkflowTests.FailedFixture();
        var original = fixture.Task.CompletionBuildEvidence!;
        var ledgerPath = BuildReceiptLedger.ResolveStorePath(original.WorktreeRoot);
        Assert.False(File.Exists(ledgerPath));
        if (cachedRow)
            SeedLedger(fixture, original, cache: "hit");
        var now = fixture.Clock.UtcNow;

        var recovery = Coordinator(fixture).RequestRelaunchRecovery(fixture.Kernel, fixture.GoalId,
            fixture.TaskId, CompletionBuildEvidenceTarget.From(original));

        Assert.Equal(OrchestratorBuildEvidenceCheck.DefaultTimeout + RemoteBudget, recovery.Deadline - now);
        Assert.Contains("branch=floor (no usable history)", recovery.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void RelaunchRecovery_SizedLedger_DiagnosticRecordsBudgetThroughTimeout()
    {
        var fixture = RelaunchBuildRecoveryWorkflowTests.FailedFixture();
        var original = fixture.Task.CompletionBuildEvidence!;
        var sized = SeedLedger(fixture, original);
        var coordinator = Coordinator(fixture);

        var recovery = coordinator.RequestRelaunchRecovery(fixture.Kernel, fixture.GoalId,
            fixture.TaskId, CompletionBuildEvidenceTarget.From(original));

        Assert.Contains("completion_build_budget=00:15:00", recovery.Diagnostic, StringComparison.Ordinal);
        Assert.Contains($"budget_derivation={sized.Derivation}", recovery.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("branch=sized", recovery.Diagnostic, StringComparison.Ordinal);

        fixture.Clock.Advance(recovery.Deadline - fixture.Clock.UtcNow);
        var timedOut = coordinator.ReconcileAttached(fixture.Kernel, fixture.GoalId,
            fixture.TaskId, CompletionBuildEvidenceTarget.From(recovery));

        Assert.Equal(CompletionBuildEvidencePhase.TimedOut, timedOut.Phase);
        Assert.Contains("Completion build evidence exceeded its deadline.", timedOut.Diagnostic, StringComparison.Ordinal);
        Assert.Contains(recovery.Diagnostic, timedOut.Diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5, 15)]
    [InlineData(2, 18)]
    public void Placement_RemoteFirst_ReservesSizedLocalBudgetAndPassesRemainingTime(
        int remoteElapsedMinutes, int expectedLocalMinutes)
    {
        var fixture = RelaunchBuildRecoveryWorkflowTests.FailedFixture();
        var original = fixture.Task.CompletionBuildEvidence!;
        var sized = SeedLedger(fixture, original);
        Assert.True(sized.Budget > OrchestratorBuildEvidenceCheck.DefaultTimeout);
        var clock = new RemoteWorkerBuildCheckScenarioTests.Clock(fixture.Clock.UtcNow);
        var operation = original with { Deadline = clock.GetUtcNow() + sized.Budget + RemoteBudget };
        DateTimeOffset? remoteDeadline = null;
        TimeSpan? fallbackBudget = null;

        CompletionBuildPlacement.Run(operation, fixture.ReceiptPath,
            Path.Combine(fixture.Root, "remote-build-check.jsonl"),
            new("remote-first", (int)RemoteBudget.TotalSeconds),
            request =>
            {
                remoteDeadline = request.RemoteDeadline;
                clock.Advance(TimeSpan.FromMinutes(remoteElapsedMinutes));
                return Task.FromResult(new RemoteWorkerBuildCheckOutcome(null, "deadline", null, null, null));
            },
            budget =>
            {
                fallbackBudget = budget;
                return new(CompletionBuildEvidencePhase.Success, 0, "", "", "");
            },
            sized.Budget, clock);

        Assert.Equal(operation.Deadline - sized.Budget, remoteDeadline);
        Assert.Equal(operation.Deadline - clock.GetUtcNow(), fallbackBudget);
        Assert.Equal(TimeSpan.FromMinutes(expectedLocalMinutes), fallbackBudget);
    }

    private static CompletionBuildEvidenceCoordinator Coordinator(CompletionBuildEvidenceFixture fixture) =>
        new(fixture.StatePath, fixture.Root, utcNow: () => fixture.Clock.UtcNow,
            remoteBuildBudget: _ => RemoteBudget, storageRoot: fixture.Storage);

    private static WorkerBuildBudgetSizing.Result SeedLedger(
        CompletionBuildEvidenceFixture fixture, CompletionBuildEvidenceOperation original, string cache = "none")
    {
        var project = Assert.Single(original.Projects);
        var row = new BuildReceipt(DateTimeOffset.UnixEpoch, original.GoalId, "worker-check", original.TreeDigest,
            [project], MeasuredProjectMean.TotalMilliseconds, 0, null, cache).ToJson();
        var ledgerPath = BuildReceiptLedger.ResolveStorePath(original.WorktreeRoot);
        Assert.StartsWith(Path.GetFullPath(fixture.Root) + Path.DirectorySeparatorChar, ledgerPath,
            StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath)!);
        File.WriteAllLines(ledgerPath, [row]);
        return CompletionBuildEvidenceCoordinator.SizeFromLedger(original.WorktreeRoot, original.Projects, _ => [row]);
    }
}
