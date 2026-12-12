using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class AcceptanceEvidenceByteBudgetTests
{
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;
    private const string Gate = "acceptance-gate-attempts";
    private const string PreReview = "pre-review-evidence-attempts";
    private const string First = RetentionReclaimFixture.CompletedId;
    private const string Second = RetentionReclaimFixture.ActiveId;
    private const string Third = RetentionReclaimFixture.FailedId;

    [Fact]
    public void Measure_ThreeGoalsPerRoot_ReportsHandComputedAllocatedCategoryTotals()
    {
        using var fixture = new RetentionReclaimFixture();
        foreach (var family in new[] { Gate, PreReview })
        {
            var first = GoalDirectory(fixture, family, First);
            WriteAttempt(first, "old", 1);
            WriteFile(first, "old.out.log", 4097);
            WriteFile(first, "old.fresh.log", 7, days: 0);
            WriteAttempt(first, "final", 2);
            WriteFile(first, "final.out.log", 1);

            var second = GoalDirectory(fixture, family, Second);
            WriteAttempt(second, "live", 1, reconciled: false);
            WriteFile(second, "live.out.log", 4097);

            var third = GoalDirectory(fixture, family, Third);
            WriteAttempt(third, "final", 1);
            WriteFile(third, "unowned.log", 5003);
            WriteFile(fixture.AttemptRoot(family), "outside-any-goal.log", 9000);
        }

        var result = Sweep(fixture, 100_000, [First, Second, Third]);

        // Each root contributes 8 KiB reclaimable, 32 KiB protected and 8 KiB unresolved.
        Assert.Equal((16_384L, 65_536L, 16_384L), AllocatedTotals(result));
        Assert.True(result.AcceptanceEvidenceMeasurementComplete);
        foreach (var family in new[] { Gate, PreReview })
        {
            var first = GoalDirectory(fixture, family, First);
            Assert.Contains(result.Decisions, decision => decision.Path == Path.Combine(first, "old.out.log") &&
                decision.Reason == "within-retention-bounds");
            Assert.Contains(result.Decisions, decision => decision.Path == Path.Combine(first, "final.out.log") &&
                decision.Reason == "final-attempt");
            Assert.Contains(result.Decisions, decision => decision.Path == GoalDirectory(fixture, family, Second) &&
                decision.Action == EvidenceRetentionAction.DeferredLive);
        }
        AssertNoReclamation(result);
    }

    [Fact]
    public void ProjectBudget_GoalsUnderPerGoalLimit_ReclaimsUntilAtOrUnderBudgetThenStops()
    {
        using var fixture = new RetentionReclaimFixture();
        var first = GoalDirectory(fixture, Gate, First);
        WriteAttempt(first, "old", 1);
        WriteAttempt(first, "final", 2);
        var oldest = WriteFile(first, "old.first.log", 1, days: 4);
        var sameGoal = WriteFile(first, "old.second.log", 2, days: 3);

        var second = GoalDirectory(fixture, PreReview, Second);
        WriteAttempt(second, "old", 1);
        WriteAttempt(second, "final", 2);
        var otherGoal = WriteFile(second, "old.out.log", 3);

        // Seven small files allocate 28 KiB. Reclaiming a one-byte file drops the total to 24 KiB.
        var result = Sweep(fixture, 24_576, [First, Second], perGoalLimit: 16_384);

        var removed = Assert.Single(result.Decisions, decision => decision.Action == EvidenceRetentionAction.Deleted);
        Assert.Equal(oldest, removed.Path);
        Assert.Equal("past-byte-bound", removed.Reason);
        Assert.Equal(1L, removed.BytesReclaimed);
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(sameGoal));
        Assert.True(File.Exists(otherGoal));
        Assert.Equal(24_576L, TotalAllocated(result));
        Assert.DoesNotContain(result.Decisions, IsUnreachable);
    }

    [Fact]
    public void ProjectBudget_OverBudget_PreservesUnreconciledFinalFailingReferencedAndFreshEvidence()
    {
        using var fixture = new RetentionReclaimFixture();
        var first = GoalDirectory(fixture, Gate, First);
        var reference = WriteAttempt(first, "old", 1);
        WriteFile(first, "old.result.trx", 3);
        var reclaimable = WriteFile(first, "old.out.log", 2);
        var fresh = WriteFile(first, "old.fresh.log", 3, days: 0);
        WriteAttempt(first, "failed", 2, failed: true);
        var failing = WriteFile(first, "failed.out.log", 4);
        WriteAttempt(first, "final", 3);
        var final = WriteFile(first, "final.out.log", 5);

        var second = GoalDirectory(fixture, PreReview, Second);
        WriteAttempt(second, "live", 1, reconciled: false);
        var unreconciled = WriteFile(second, "live.out.log", 6);

        var result = Sweep(fixture, 0, [First, Second]);

        Assert.False(File.Exists(reclaimable));
        Assert.Contains(result.Decisions, decision => decision.Path == reclaimable && decision.Reason == "past-byte-bound");
        foreach (var path in new[] { unreconciled, final, failing, reference, fresh })
            Assert.True(File.Exists(path), path);
        Assert.Contains(result.Decisions, decision => decision.Path == reference &&
            decision.Reason == "retained-test-artifact-owner-metadata");
        Assert.Single(result.Decisions, IsUnreachable);
    }

    [Fact]
    public void ProjectBudget_CandidateBecomesProtectedBeforeRemoval_IsKept()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = GoalDirectory(fixture, Gate, First);
        WriteAttempt(goal, "old", 1);
        var final = WriteAttempt(goal, "final", 2);
        var candidate = WriteFile(goal, "old.out.log", 4097);
        var hookCalls = 0;

        var result = Sweep(fixture, 0, [First], beforeCandidate: path =>
        {
            if (path != candidate) return;
            hookCalls++;
            File.Delete(final); // The candidate's owner is now the final attempt.
        });

        Assert.Equal(1, hookCalls);
        Assert.True(File.Exists(candidate));
        AssertRevalidationKept(result, candidate);
    }

    [Fact]
    public void ProjectBudget_CandidateBecomesUnownedBeforeRemoval_IsKept()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = GoalDirectory(fixture, PreReview, First);
        var owner = WriteAttempt(goal, "old", 1);
        WriteAttempt(goal, "final", 2);
        var candidate = WriteFile(goal, "old.out.log", 4097);
        var hookCalls = 0;

        var result = Sweep(fixture, 0, [First], beforeCandidate: path =>
        {
            if (path != candidate) return;
            hookCalls++;
            File.Delete(owner);
        });

        Assert.Equal(1, hookCalls);
        Assert.True(File.Exists(candidate));
        AssertRevalidationKept(result, candidate);
        Assert.Equal(8192L, result.AcceptanceEvidenceUnresolvedAllocatedBytes);
    }

    [Fact]
    public void ProjectBudget_OwnerSidecarConflictsBeforeRemoval_KeepsArtifact()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = GoalDirectory(fixture, Gate, First);
        var oldAttempt = WriteAttempt(goal, "old", 1);
        WriteAttempt(goal, "final", 2);
        var candidate = WriteFile(goal, "adapter.out.log", 4097);
        var owner = new AcceptanceArtifactOwnerRecord.Owner(First, "old", goal);
        AcceptanceArtifactOwnerRecord.Publish(owner, candidate);
        var hookCalls = 0;

        var result = Sweep(fixture, 0, [First], beforeCandidate: path =>
        {
            if (path != candidate) return;
            hookCalls++;
            AcceptanceArtifactOwnerRecord.Publish(owner with { AttemptId = "final" }, candidate);
        });

        Assert.Equal(1, hookCalls);
        Assert.True(File.Exists(candidate));
        Assert.True(File.Exists(oldAttempt));
        Assert.Contains(result.Decisions, decision => decision.Path == candidate &&
            decision.Action == EvidenceRetentionAction.RetainedUndecidable &&
            decision.Reason == "artifact-owner-record-conflicting");
        Assert.Equal(8192L, result.AcceptanceEvidenceUnresolvedAllocatedBytes);
    }

    [Fact]
    public void ProjectBudget_Unreachable_RepeatSweepsReclaimNothingAndReportSameFigures()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = GoalDirectory(fixture, Gate, First);
        var retainedOwner = WriteAttempt(goal, "old", 1);
        var removed = WriteFile(goal, "old.out.log", 3);
        var fresh = WriteFile(goal, "old.fresh.log", 2, days: 0);
        WriteAttempt(goal, "final", 2);
        WriteFile(goal, "final.fresh.log", 7, days: 0);
        WriteFile(goal, "unowned.log", 4097);

        var first = Sweep(fixture, 0, [First]);
        Assert.False(File.Exists(removed));
        Assert.True(File.Exists(retainedOwner));
        Assert.True(File.Exists(fresh));
        Assert.Contains(first.Decisions, decision => decision.Path == removed && decision.BytesReclaimed == 3);
        var unreachable = Assert.Single(first.Decisions, IsUnreachable);
        Assert.Contains("protected-allocated-bytes=16384;unresolved-allocated-bytes=8192", unreachable.Reason);
        Assert.Equal(24_576L, unreachable.TotalBytesAfter);
        Assert.Equal((0L, 16_384L, 8192L), AllocatedTotals(first));

        for (var pass = 0; pass < 2; pass++)
        {
            var later = Sweep(fixture, 0, [First]);
            AssertNoReclamation(later);
            Assert.Equal(AllocatedTotals(first), AllocatedTotals(later));
            var repeated = Assert.Single(later.Decisions, IsUnreachable);
            Assert.Equal(unreachable.Reason, repeated.Reason);
            Assert.Equal(unreachable.TotalBytesAfter, repeated.TotalBytesAfter);
        }
    }

    [Fact]
    public void ProjectBudget_Reachable_RepeatSweepsConvergeAtOrUnderBudget()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = GoalDirectory(fixture, PreReview, First);
        WriteAttempt(goal, "old", 1);
        var candidate = WriteFile(goal, "old.out.log", 4097);
        WriteAttempt(goal, "final", 2);
        const long budget = 8192;

        var first = Sweep(fixture, budget, [First]);
        Assert.False(File.Exists(candidate));
        Assert.Equal(1, first.AcceptanceArtifactsDeleted);
        Assert.Equal(budget, TotalAllocated(first));
        Assert.DoesNotContain(first.Decisions, IsUnreachable);

        for (var pass = 0; pass < 2; pass++)
        {
            var later = Sweep(fixture, budget, [First]);
            AssertNoReclamation(later);
            Assert.Equal(AllocatedTotals(first), AllocatedTotals(later));
            Assert.DoesNotContain(later.Decisions, IsUnreachable);
        }
    }

    [Fact]
    public async Task Measure_ReportsJunctionWithoutAccountingOrReclaimingItsTarget()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows junctions.");
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = new RetentionReclaimFixture();
        var goal = GoalDirectory(fixture, Gate, First);
        WriteAttempt(goal, "old", 1);
        WriteAttempt(goal, "final", 2);
        var target = Path.Combine(fixture.ExecutionDirectory, "outside-attempt-roots");
        var outside = WriteFile(target, "old.out.log", 9001);
        var link = Path.Combine(goal, "linked-evidence");
        await StorageHealthMeasurementParityTests.CreateJunction(link, target);

        try
        {
            var result = Sweep(fixture, 0, [First]);

            Assert.True(File.Exists(outside));
            Assert.True(result.AcceptanceEvidenceMeasurementComplete);
            Assert.Equal(1L, result.AcceptanceEvidenceReparsePoints);
            Assert.Equal(8192L, TotalAllocated(result));
            Assert.Contains("reparse-points=1", Assert.Single(result.Decisions, IsUnreachable).Reason);
            AssertNoReclamation(result);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static string GoalDirectory(RetentionReclaimFixture fixture, string family, string goalId) =>
        Path.Combine(fixture.AttemptRoot(family), goalId);

    private static string WriteAttempt(string directory, string attemptId, int ordinal, bool failed = false, bool reconciled = true)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, attemptId + ".attempt.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            attemptId,
            goalId = Path.GetFileName(directory),
            ordinal,
            startedAt = Now.AddDays(-2),
            outcome = failed ? 2 : 1,
            reconciledAt = reconciled ? Now.AddDays(-2) : (DateTimeOffset?)null
        }));
        File.SetLastWriteTimeUtc(path, Now.AddDays(-2).UtcDateTime);
        return path;
    }

    private static string WriteFile(string directory, string name, int length, int days = 2)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, new byte[length]);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-days).UtcDateTime);
        return path;
    }

    private static StorageRetentionResult Sweep(RetentionReclaimFixture fixture, long budget, string[] goalIds,
        Action<string>? beforeCandidate = null, long? perGoalLimit = null)
    {
        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, goalIds.Select(id => fixture.Goal(id, GoalStatus.Completed)).ToArray(), Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            acceptanceArtifactMaxBytesForTests: perGoalLimit,
            acceptanceEvidenceProjectMaxAllocatedBytesForTests: budget,
            reclaimOptions: StorageRetentionReclaimOptions.Default with { TerminalGoalAttemptMaxAge = null },
            beforeEachAttemptCandidateDeletionForTests: beforeCandidate,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);
        Assert.False(result.Failed);
        return result;
    }

    private static bool IsUnreachable(EvidenceRetentionDecision decision) =>
        decision.Reason.StartsWith("project-byte-budget-unreachable:", StringComparison.Ordinal);

    private static (long Reclaimable, long Protected, long Unresolved) AllocatedTotals(StorageRetentionResult result) =>
        (result.AcceptanceEvidenceReclaimableAllocatedBytes, result.AcceptanceEvidenceProtectedAllocatedBytes,
            result.AcceptanceEvidenceUnresolvedAllocatedBytes);

    private static long TotalAllocated(StorageRetentionResult result)
    {
        var (reclaimable, protectedBytes, unresolved) = AllocatedTotals(result);
        return reclaimable + protectedBytes + unresolved;
    }

    private static void AssertNoReclamation(StorageRetentionResult result)
    {
        Assert.Equal(0, result.AcceptanceArtifactsDeleted);
        Assert.All(result.Decisions, decision => Assert.Equal(0L, decision.BytesReclaimed));
    }

    private static void AssertRevalidationKept(StorageRetentionResult result, string candidate)
    {
        Assert.Contains(result.Decisions, decision => decision.Path == candidate &&
            decision.Action == EvidenceRetentionAction.RetainedUndecidable &&
            decision.Reason == "retention-facts-changed-before-effect");
        Assert.DoesNotContain(result.Decisions, decision => decision.Path == candidate &&
            decision.Action == EvidenceRetentionAction.Deleted);
    }
}
