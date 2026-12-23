using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class WorkerSandboxTempRetentionTests
{
    private static DateTimeOffset Now => RetentionReclaimFixture.Now;

    [Fact]
    public void ReclaimsEachAgedTerminalStatusAndReportsBytes()
    {
        using var fixture = new RetentionReclaimFixture();
        StorageRetentionGoal[] goals =
        [
            fixture.Goal("11111111", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) },
            fixture.Goal("22222222", GoalStatus.Cancelled) with { TerminalAt = Now.AddDays(-4) },
            fixture.Goal("33333333", GoalStatus.Superseded) with { TerminalAt = Now.AddDays(-4) }
        ];
        var candidates = goals.Select((goal, index) =>
        {
            var temp = CreateTemp(fixture, goal);
            var bytes = 19 + index;
            WriteFile(temp, "nested/payload.bin", days: 0, bytes);
            return (Goal: goal, Temp: temp, Bytes: bytes);
        }).ToArray();

        var decisions = Sweep(fixture, goals);

        Assert.Equal(candidates.Length, decisions.Count);
        foreach (var (goal, temp, bytes) in candidates)
        {
            Assert.False(Directory.Exists(temp));
            var decision = Assert.Single(decisions, decision => decision.GoalId == goal.GoalId);
            AssertDecision(decision, temp, EvidenceRetentionAction.Deleted, "terminal-past-age", bytes, bytes);
        }
    }

    [Theory]
    [InlineData(48, "terminal-within-age")]
    [InlineData(72, "terminal-within-age")]
    [InlineData(null, "terminal-time-unrecorded")]
    public void PreservesTerminalTempUntilStrictlyPastAge(int? hours, string reason)
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", GoalStatus.Cancelled) with
        {
            TerminalAt = hours is int age ? Now.AddHours(-age).ToOffset(TimeSpan.FromHours(-5)) : null
        };
        var temp = CreateTemp(fixture, goal);
        var file = WriteFile(temp, "old.bin", days: 7, bytes: 11);

        var decision = Assert.Single(Sweep(fixture, goal));

        Assert.True(File.Exists(file));
        AssertDecision(decision, temp, EvidenceRetentionAction.Preserved, reason);
    }

    [Theory]
    [InlineData(GoalStatus.Active)]
    [InlineData(GoalStatus.Failed)]
    public void BoundsLiveTempByEntryAgeAndPreservesLockedFiles(GoalStatus status)
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", status);
        var temp = CreateTemp(fixture, goal);
        var stale = WriteFile(temp, "old.bin", days: 4, bytes: 11);
        var fresh = WriteFile(temp, "new.bin", days: 2, bytes: 12);
        var boundary = WriteFile(temp, "boundary.bin", days: 3, bytes: 13);
        var locked = WriteFile(temp, "locked.bin", days: 4, bytes: 14);
        var oldChild = WriteFile(temp, "mixed/old.bin", days: 4, bytes: 15);
        var newChild = WriteFile(temp, "mixed/new.bin", days: 0, bytes: 16);
        var emptyAfterSweep = WriteFile(temp, "stale-directory/old.bin", days: 4, bytes: 17);
        var mixed = Path.GetDirectoryName(oldChild)!;
        var staleDirectory = Path.GetDirectoryName(emptyAfterSweep)!;
        Directory.SetLastWriteTimeUtc(mixed, Now.AddDays(-4).UtcDateTime);
        Directory.SetLastWriteTimeUtc(staleDirectory, Now.AddDays(-4).UtcDateTime);
        using var stream = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var decisions = Sweep(fixture, goal).ToDictionary(decision => decision.Path);

        Assert.True(Directory.Exists(temp));
        Assert.False(decisions.ContainsKey(temp));
        Assert.Equal(9, decisions.Count);
        Assert.False(File.Exists(stale));
        Assert.False(File.Exists(oldChild));
        Assert.False(Directory.Exists(staleDirectory));
        AssertDecision(decisions[stale], stale, EvidenceRetentionAction.Deleted, "live-past-age", 11, 11);
        AssertDecision(decisions[oldChild], oldChild, EvidenceRetentionAction.Deleted, "live-past-age", 15, 15);
        AssertDecision(decisions[staleDirectory], staleDirectory, EvidenceRetentionAction.Deleted, "live-past-age");
        AssertDecision(decisions[mixed], mixed, EvidenceRetentionAction.Preserved, "live-directory-not-empty");
        foreach (var preserved in new[] { fresh, boundary, newChild })
        {
            Assert.True(File.Exists(preserved));
            AssertDecision(decisions[preserved], preserved, EvidenceRetentionAction.Preserved, "live-within-age");
        }
        Assert.True(File.Exists(locked));
        AssertDecision(decisions[locked], locked, EvidenceRetentionAction.DeferredLocked, "live-locked", 14);
    }

    [Fact]
    public void ReportsPartialTerminalReclaimWhileAFileIsLocked()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        var temp = CreateTemp(fixture, goal);
        var removable = WriteFile(temp, "removable.bin", days: 0, bytes: 11);
        var locked = WriteFile(temp, "blocked/locked.bin", days: 0, bytes: 17);
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var decision = Assert.Single(Sweep(fixture, goal));
            Assert.False(File.Exists(removable));
            Assert.True(File.Exists(locked));
            AssertDecision(decision, temp, EvidenceRetentionAction.DeferredLocked, "terminal-partial-locked", 28, 11);
        }

        var retry = Assert.Single(Sweep(fixture, goal));
        Assert.False(Directory.Exists(temp));
        AssertDecision(retry, temp, EvidenceRetentionAction.Deleted, "terminal-past-age", 17, 17);
    }

    [Fact]
    public void TerminalReclaimPreservesOtherWorktreeBytes()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        var worktree = CreateWorktree(fixture, goal);
        var temp = Directory.CreateDirectory(Path.Combine(worktree, ".mcg-sandbox", "temp")).FullName;
        var tracked = Path.Combine(worktree, "Tracked.cs");
        var uncommitted = Path.Combine(worktree, "Uncommitted.cs");
        var codexHome = Path.Combine(worktree, ".mcg-sandbox", "codex-home");
        Directory.CreateDirectory(codexHome);
        var toolState = Path.Combine(codexHome, "state.json");
        File.WriteAllText(tracked, "class Tracked {}\r\n");
        File.WriteAllText(uncommitted, "class Uncommitted {}\n");
        File.WriteAllText(toolState, "{}\r\n");
        WriteFile(temp, "payload.bin", days: 0, bytes: 19);
        var before = new[] { Path.Combine(worktree, ".git"), tracked, uncommitted, toolState }
            .ToDictionary(path => path, File.ReadAllBytes);

        var decision = Assert.Single(Sweep(fixture, goal));

        Assert.False(Directory.Exists(temp));
        AssertDecision(decision, temp, EvidenceRetentionAction.Deleted, "terminal-past-age", 19, 19);
        foreach (var (path, bytes) in before)
            Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void PreservesMissingAndAmbiguousWorktrees()
    {
        using var fixture = new RetentionReclaimFixture();
        var missing = fixture.Goal("11111111", GoalStatus.Cancelled) with { TerminalAt = Now.AddDays(-4) };
        var terminal = fixture.Goal("22222222aa", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        var live = fixture.Goal("22222222bb", GoalStatus.Active);
        var temp = CreateTemp(fixture, live);
        var file = WriteFile(temp, "new.bin", days: 0, bytes: 5);

        var decisions = Sweep(fixture, missing, terminal, live).ToDictionary(decision => decision.GoalId!);

        Assert.Equal(3, decisions.Count);
        AssertDecision(decisions[missing.GoalId], Path.Combine(WorktreePath(fixture, missing), ".mcg-sandbox", "temp"),
            EvidenceRetentionAction.Preserved, "worktree-missing");
        Assert.True(File.Exists(file));
        AssertDecision(decisions[terminal.GoalId], temp, EvidenceRetentionAction.Preserved, "ambiguous-prefix");
        AssertDecision(decisions[live.GoalId], temp, EvidenceRetentionAction.Preserved, "ambiguous-prefix");
    }

    [Theory]
    [InlineData("worktree", "worktree-reparse-point")]
    [InlineData("sandbox", "sandbox-reparse-point")]
    [InlineData("temp", "temp-reparse-point")]
    public async Task PreservesReparsePointsAtTempAndItsAncestors(string level, string reason)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows junctions.");
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        var worktree = WorktreePath(fixture, goal);
        var sandbox = Path.Combine(worktree, ".mcg-sandbox");
        var temp = Path.Combine(sandbox, "temp");
        var link = level switch
        {
            "worktree" => worktree,
            "sandbox" => Path.Combine(CreateWorktree(fixture, goal), ".mcg-sandbox"),
            _ => Path.Combine(CreateWorktree(fixture, goal), ".mcg-sandbox", "temp")
        };
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var outside = Directory.CreateTempSubdirectory();
        try
        {
            var outsideTemp = Path.Combine(outside.FullName, Path.GetRelativePath(link, temp));
            if (level == "worktree")
                File.WriteAllText(Path.Combine(outside.FullName, ".git"), "gitdir: fixture\n");
            var file = WriteFile(outsideTemp, "outside.bin", days: 7, bytes: 7);
            await StorageHealthMeasurementParityTests.CreateJunction(link, outside.FullName);

            var decision = Assert.Single(Sweep(fixture, goal));

            AssertDecision(decision, temp, EvidenceRetentionAction.Preserved, reason);
            Assert.True(Directory.Exists(link));
            Assert.Equal(new byte[7], File.ReadAllBytes(file));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RemovesJunctionInsideTerminalTempAndPreservesItsTarget()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows junctions.");
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", GoalStatus.Superseded) with { TerminalAt = Now.AddDays(-4) };
        var temp = CreateTemp(fixture, goal);
        var link = Path.Combine(temp, "junction");
        var outside = Directory.CreateTempSubdirectory();
        try
        {
            var file = WriteFile(outside.FullName, "outside.bin", days: 7, bytes: 31);
            await StorageHealthMeasurementParityTests.CreateJunction(link, outside.FullName);

            var decision = Assert.Single(Sweep(fixture, goal));

            Assert.False(Directory.Exists(link));
            Assert.False(Directory.Exists(temp));
            Assert.Equal(new byte[31], File.ReadAllBytes(file));
            AssertDecision(decision, temp, EvidenceRetentionAction.Deleted, "terminal-past-age");
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void FullRetentionSweepIncludesSandboxTempDecisions()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal("11111111", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        var temp = CreateTemp(fixture, goal);
        WriteFile(temp, "payload.bin", days: 0, bytes: 23);

        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [goal], Now, mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer,
            hostSharedCacheOwnership: new(false, null));

        Assert.DoesNotContain(result.Decisions, decision => decision.Action == EvidenceRetentionAction.Failed);
        Assert.False(Directory.Exists(temp));
        var decision = Assert.Single(result.Decisions, decision => decision.Family == EvidenceArtifactFamily.WorkerSandboxTemp);
        Assert.Equal(goal.GoalId, decision.GoalId);
        AssertDecision(decision, temp, EvidenceRetentionAction.Deleted, "terminal-past-age", 23, 23);
    }

    private static string WorktreePath(RetentionReclaimFixture fixture, StorageRetentionGoal goal) =>
        GoalWorktreeLayout.WorktreePath(fixture.ExecutionDirectory, new GoalId(goal.GoalId));

    private static string CreateWorktree(RetentionReclaimFixture fixture, StorageRetentionGoal goal)
    {
        var path = Directory.CreateDirectory(WorktreePath(fixture, goal)).FullName;
        File.WriteAllText(Path.Combine(path, ".git"), "gitdir: fixture\n");
        return path;
    }

    private static string CreateTemp(RetentionReclaimFixture fixture, StorageRetentionGoal goal) =>
        Directory.CreateDirectory(Path.Combine(CreateWorktree(fixture, goal), ".mcg-sandbox", "temp")).FullName;

    private static string WriteFile(string folder, string name, int days, int bytes)
    {
        var path = Path.GetFullPath(Path.Combine(folder, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-days).UtcDateTime);
        return path;
    }

    private static List<EvidenceRetentionDecision> Sweep(RetentionReclaimFixture fixture, params StorageRetentionGoal[] goals)
    {
        var decisions = new List<EvidenceRetentionDecision>();
        WorkerSandboxTempRetention.Sweep(fixture.ExecutionDirectory, goals, Now, decisions);
        return decisions;
    }

    private static void AssertDecision(EvidenceRetentionDecision decision, string path, EvidenceRetentionAction action,
        string reason, long attempted = 0, long reclaimed = 0)
    {
        Assert.Equal(EvidenceArtifactFamily.WorkerSandboxTemp, decision.Family);
        Assert.Equal(path, decision.Path);
        Assert.Equal(action, decision.Action);
        Assert.Equal("worker-sandbox-temp-" + reason, decision.Reason);
        Assert.Equal(attempted, decision.BytesAttempted);
        Assert.Equal(reclaimed, decision.BytesReclaimed);
    }
}
