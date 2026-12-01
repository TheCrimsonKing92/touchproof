using System.Diagnostics;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class StorageRetentionRetainedBytesByReasonTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact]
    public async Task UnreconciledDirectoryCountsReadableFilesWithoutFollowingReparsePoints()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.CompletedId, GoalStatus.Completed);
        var log = fixture.WriteFlatAttempt(goal.GoalId, "live", 1, 21);
        var directory = Path.GetDirectoryName(log)!;
        var metadata = Path.Combine(directory, "live.attempt.json");
        var json = JsonNode.Parse(File.ReadAllText(metadata))!.AsObject();
        Assert.True(json.Remove("reconciledAt"));
        File.WriteAllText(metadata, json.ToJsonString());
        var nestedLog = fixture.WriteAgedFile(Path.Combine(directory, "nested", "readable.log"), 21);
        var outside = Directory.CreateDirectory(Path.Combine(fixture.ExecutionDirectory, "outside")).FullName;
        var outsideLog = fixture.WriteAgedFile(Path.Combine(outside, "outside.log"), 21);
        var link = Path.Combine(directory, "linked");
        await CreateDirectoryLink(link, outside);
        try
        {
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            Assert.True(File.Exists(Path.Combine(link, Path.GetFileName(outsideLog))));

            var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

            Assert.Contains(result.Decisions, decision => decision.Path == directory &&
                decision.Action == EvidenceRetentionAction.DeferredLive &&
                decision.Reason == "attempt-is-unreconciled");
            Assert.Equal(Bytes(log, metadata, nestedLog), result.RetainedBytesByReason["sweep-incomplete"]);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData("operator", true)]
    [Xunit.InlineData("operator", false)]
    [Xunit.InlineData("unknown-goal", true)]
    [Xunit.InlineData("unknown-goal", false)]
    public async Task OwnerlessDecisionCountsReadableFilesBesideReparsePoint(string directoryName, bool reclaimEnabled)
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.ActiveId, GoalStatus.Active);
        var directory = Path.Combine(fixture.AttemptRoot(), directoryName);
        var entry = directoryName == "operator" ? Path.Combine(directory, "attempt") : directory;
        var log = fixture.WriteAgedFile(Path.Combine(entry, "readable.log"), 30);
        var outside = Path.Combine(fixture.ExecutionDirectory, "outside");
        var outsideLog = fixture.WriteAgedFile(Path.Combine(outside, "outside.log"), 30);
        var link = Path.Combine(entry, "linked");
        await CreateDirectoryLink(link, outside);
        try
        {
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            Assert.True(File.Exists(Path.Combine(link, Path.GetFileName(outsideLog))));
            var options = StorageRetentionReclaimOptions.Default with
            {
                OwnerlessAttemptMaxAge = reclaimEnabled ? TimeSpan.FromDays(14) : null
            };

            var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, options, goal);

            var (path, action, reason, group) = reclaimEnabled
                ? (entry, EvidenceRetentionAction.DeferredLocked, "attempt-measure-failed", "sweep-incomplete")
                : (directory, EvidenceRetentionAction.RetainedUndecidable,
                    "goal-directory-has-no-unique-full-id-owner", "owner-unresolved-or-ambiguous");
            Assert.Contains(result.Decisions, decision =>
                decision.Path == path && decision.Action == action && decision.Reason == reason);
            Assert.True(File.Exists(log));
            Assert.Equal(Bytes(log), result.RetainedBytesByReason[group]);
            Assert.Equal(Bytes(log), result.RetainedBytesByReason.Values.Sum());
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Xunit.Theory(Skip = "Requires Windows delete-sharing semantics.", SkipUnless = nameof(IsWindows))]
    [Xunit.InlineData("operator")]
    [Xunit.InlineData("unknown-goal")]
    public void ReportsOnlyRemainingBytesAfterPartialDirectoryDelete(string directoryName)
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.ActiveId, GoalStatus.Active);
        var directory = Path.Combine(fixture.AttemptRoot(), directoryName);
        var entry = directoryName == "operator" ? Path.Combine(directory, "attempt") : directory;
        var locked = fixture.WriteAgedFile(Path.Combine(entry, "locked.log"), 30);
        var unlocked = fixture.WriteAgedFile(Path.Combine(entry, "unlocked.log"), 30);
        var options = StorageRetentionReclaimOptions.Default with { OwnerlessAttemptMaxAge = TimeSpan.FromDays(14) };
        using var deleteBlocker = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, options, goal);

        Assert.Contains(result.Decisions, decision => decision.Path == entry &&
            decision.Action == EvidenceRetentionAction.DeferredLocked && decision.Reason == "attempt-delete-failed");
        Assert.False(File.Exists(unlocked));
        Assert.True(File.Exists(locked));
        Assert.Equal(Bytes(locked), result.RetainedBytesByReason["sweep-incomplete"]);
        Assert.Equal(Bytes(locked), result.RetainedBytesByReason.Values.Sum());
    }

    [Xunit.Fact]
    public void ReportsDecisionCoveredRetainedBytesOnceUnderTheirEffectiveReason()
    {
        using var fixture = new RetentionReclaimFixture();
        var now = RetentionReclaimFixture.Now;
        var protectedGoal = fixture.Goal(RetentionReclaimFixture.CompletedId, GoalStatus.Completed)
            with { TerminalAt = now.AddDays(-5) };
        var liveGoal = fixture.Goal(RetentionReclaimFixture.FailedId, GoalStatus.Completed)
            with { TerminalAt = now.AddDays(-20) };
        var log = fixture.WriteFlatAttempt(protectedGoal.GoalId, "final", 1, 2);
        var directory = Path.GetDirectoryName(log)!;
        var trx = fixture.WriteAgedFile(Path.Combine(directory, "final.main.trx"), 2);
        var metadata = Path.Combine(directory, "final.attempt.json");
        var unresolved = fixture.WriteAgedFile(Path.Combine(directory, "unresolved.trx"), 20);
        var young = fixture.WriteAgedFile(Path.Combine(directory, "unowned-fresh.bin"), 1);
        var deleted = fixture.WriteAgedFile(Path.Combine(directory, "unowned-old.bin"), 21);
        var liveLog = fixture.WriteFlatAttempt(liveGoal.GoalId, "live", 1, 21);
        var liveDirectory = Path.GetDirectoryName(liveLog)!;
        var liveMetadata = Path.Combine(liveDirectory, "live.attempt.json");
        var liveJson = JsonNode.Parse(File.ReadAllText(liveMetadata))!.AsObject();
        Assert.True(liveJson.Remove("reconciledAt"));
        File.WriteAllText(liveMetadata, liveJson.ToJsonString());

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, protectedGoal, liveGoal);

        Assert.False(File.Exists(deleted));
        Assert.Contains(result.Decisions, decision => decision.Path == deleted &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.BytesReclaimed > 0);
        Assert.Equal(2, result.Decisions.Count(decision => decision.Path == trx &&
            decision.Action == EvidenceRetentionAction.Preserved));
        Assert.Equal(5, result.RetainedBytesByReason.Count);
        Assert.Equal(Bytes(young), result.RetainedBytesByReason["count-bound"]);
        Assert.Equal(Bytes(log, trx, metadata), result.RetainedBytesByReason["protected-attempt"]);
        Assert.Equal(0L, result.RetainedBytesByReason["referenced-artifact"]);
        Assert.Equal(Bytes(unresolved), result.RetainedBytesByReason["owner-unresolved-or-ambiguous"]);
        Assert.Equal(Bytes(liveLog, liveMetadata), result.RetainedBytesByReason["sweep-incomplete"]);
        var retainedAttemptFiles = Directory.GetFiles(fixture.AttemptRoot(), "*", SearchOption.AllDirectories);
        Assert.Equal(Bytes(retainedAttemptFiles), result.RetainedBytesByReason.Values.Sum());
    }

    [Xunit.Fact]
    public void RetainedBytesStayAtTheSizeObservedWhenTheDirectoryWasDeferred()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.CompletedId, GoalStatus.Completed);
        var log = fixture.WriteFlatAttempt(goal.GoalId, "live", 1, 21);
        var directory = Path.GetDirectoryName(log)!;
        var metadata = Path.Combine(directory, "live.attempt.json");
        var json = JsonNode.Parse(File.ReadAllText(metadata))!.AsObject();
        Assert.True(json.Remove("reconciledAt"));
        File.WriteAllText(metadata, json.ToJsonString());
        var decisionBytes = Bytes(log, metadata);
        var lateFile = Path.Combine(directory, "late.out.log");

        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [goal], RetentionReclaimFixture.Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer,
            beforeGoalJournalArchiveForTests: () =>
            {
                File.AppendAllText(log, "late output");
                fixture.WriteAgedFile(lateFile, 1);
            });

        Assert.Contains(result.Decisions, decision =>
            decision.Path == directory && decision.Reason == "attempt-is-unreconciled");
        Assert.True(Bytes(log, metadata, lateFile) > decisionBytes);
        Assert.Equal(decisionBytes, result.RetainedBytesByReason["sweep-incomplete"]);
        Assert.Equal(decisionBytes, result.RetainedBytesByReason.Values.Sum());
    }

    [Xunit.Fact]
    public async Task WriterLeaseDeferralReportsNoObservedBytesForTheDirectory()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.CompletedId, GoalStatus.Completed);
        var log = fixture.WriteFlatAttempt(goal.GoalId, "final", 1, 21);
        var directory = Path.GetDirectoryName(log)!;
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using var writerLease = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(directory);
            acquired.SetResult(writerLease is not null);
            if (!release.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Attempt writer lease release signal was not observed.");
        });

        StorageRetentionResult result;
        try
        {
            Assert.True(await acquired.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);
        }
        finally
        {
            release.Set();
            await holder;
        }

        Assert.Contains(result.Decisions, decision => decision.Path == directory &&
            decision.Action == EvidenceRetentionAction.DeferredLease);
        Assert.True(Bytes(log) > 0);
        Assert.Equal(0L, result.RetainedBytesByReason.Values.Sum());
    }

    private static async Task CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = Path.GetDirectoryName(target)!,
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.Environment.Clear();
        startInfo.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
    }

    private static long Bytes(params string[] paths) => paths.Sum(path => new FileInfo(path).Length);
}
