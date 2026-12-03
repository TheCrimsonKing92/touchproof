using System.Text;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class StorageRetentionAttemptOwnershipParityTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact(Skip = "Requires Windows directory file IDs.", SkipUnless = nameof(IsWindows))]
    public void Run_UnchangedAttemptRecords_ParsesEachRecordOncePerGoalPass()
    {
        using var fixture = new RetentionReclaimFixture();
        var secondGoal = RetentionReclaimFixture.ActiveId;
        var goals = new[] { GoalId, secondGoal };
        var candidates = goals.SelectMany(id => CreateCandidates(fixture, id, 5)).ToArray();
        foreach (var id in goals) fixture.WriteAttempt(id, "recent-directory", 2, 1);

        var bomRecord = Path.Combine(GoalDirectory(fixture), "old.attempt.json");
        File.WriteAllText(bomRecord, File.ReadAllText(bomRecord), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.True(File.ReadAllBytes(bomRecord).AsSpan().StartsWith(Encoding.UTF8.Preamble));

        var expectedRecords = goals.SelectMany(id =>
            Directory.EnumerateFiles(GoalDirectory(fixture, id), "*.attempt.json")).ToArray();
        var parses = new List<string>();
        var enumerations = new List<string>();
        var prepared = new List<string>();
        var result = Run(fixture, goals, parses.Add, enumerations.Add, prepared.Add);

        Assert.False(result.Failed);
        Assert.Equal(candidates.Length, result.AcceptanceArtifactsDeleted);
        Assert.All(candidates, path => Assert.False(File.Exists(path)));
        Assert.Equal(candidates.Order(StringComparer.Ordinal), prepared.Order(StringComparer.Ordinal));
        Assert.Equal(goals.Select(id => GoalDirectory(fixture, id)).Order(StringComparer.Ordinal),
            enumerations.Order(StringComparer.Ordinal));
        Assert.Equal(6, expectedRecords.Length);
        Assert.Equal(expectedRecords.Order(StringComparer.Ordinal), parses.Order(StringComparer.Ordinal));
    }

    [Xunit.Theory(Skip = "Requires Windows directory file IDs.", SkipUnless = nameof(IsWindows))]
    [Xunit.InlineData("rewrite")]
    [Xunit.InlineData("add")]
    [Xunit.InlineData("remove")]
    [Xunit.InlineData("replace-with-same-length-and-write-time")]
    public void Run_AttemptRecordChangedBeforeDeletion_BlocksDeletionExactlyAsBefore(string change)
    {
        using var fixture = new RetentionReclaimFixture();
        var candidates = CreateCandidates(fixture, GoalId, 5);
        var directory = GoalDirectory(fixture);
        var oldRecord = Path.Combine(directory, "old.attempt.json");
        var parses = new List<string>();
        var calls = 0;

        var result = Run(fixture, [GoalId], parses.Add, beforeDeletion: _ =>
        {
            if (++calls != 3) return;
            switch (change)
            {
                case "add":
                    File.Delete(fixture.WriteFlatAttempt(GoalId, "added", 4, 1));
                    break;
                case "remove":
                    File.Delete(oldRecord);
                    break;
                case "rewrite":
                    UpdateRecord(oldRecord, node => node["ordinal"] = 0);
                    File.SetLastWriteTimeUtc(oldRecord, Now.UtcDateTime);
                    break;
                default:
                    var original = new FileInfo(oldRecord);
                    var replacement = oldRecord + ".replacement";
                    var text = File.ReadAllText(oldRecord);
                    var changed = text.Replace("\"ordinal\":1", "\"ordinal\":0", StringComparison.Ordinal);
                    Assert.NotEqual(text, changed);
                    File.WriteAllText(replacement, changed);
                    File.SetLastWriteTimeUtc(replacement, original.LastWriteTimeUtc);
                    Assert.Equal(original.Length, new FileInfo(replacement).Length);
                    File.Move(replacement, oldRecord, overwrite: true);
                    Assert.Equal(original.LastWriteTimeUtc, File.GetLastWriteTimeUtc(oldRecord));
                    break;
            }
        });

        Assert.False(result.Failed);
        Assert.Equal(3, calls);
        Assert.Equal(2, result.AcceptanceArtifactsDeleted);
        Assert.All(candidates.Take(2), path => Assert.False(File.Exists(path)));
        Assert.All(candidates.Skip(2), path =>
        {
            Assert.True(File.Exists(path));
            Assert.Contains(result.Decisions, decision => decision.Path == path &&
                decision.Action == EvidenceRetentionAction.RetainedUndecidable &&
                decision.Reason == "retention-facts-changed-before-effect");
        });
        Assert.Single(parses, path => path == Path.Combine(directory, "final.attempt.json"));
        Assert.Equal(change is "rewrite" or "replace-with-same-length-and-write-time" ? 2 : 1,
            parses.Count(path => path == oldRecord));
        if (change == "add") Assert.Single(parses, path => path == Path.Combine(directory, "added.attempt.json"));
    }

    [Xunit.Fact(Skip = "Requires Windows file sharing semantics.", SkipUnless = nameof(IsWindows))]
    public void Run_CachedRecordBecomesUnreadable_UsesExistingRefusal()
    {
        using var fixture = new RetentionReclaimFixture();
        var candidates = CreateCandidates(fixture, GoalId, 5);
        var record = Path.Combine(GoalDirectory(fixture), "old.attempt.json");
        var parses = new List<string>();
        FileStream? locked = null;
        var calls = 0;
        StorageRetentionResult result;
        try
        {
            result = Run(fixture, [GoalId], parses.Add, beforeDeletion: _ =>
            {
                if (++calls == 3)
                    locked = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None);
            });
        }
        finally
        {
            locked?.Dispose();
        }

        Assert.False(result.Failed);
        Assert.Equal(3, calls);
        Assert.Equal(2, result.AcceptanceArtifactsDeleted);
        Assert.All(candidates.Skip(2), path =>
        {
            Assert.True(File.Exists(path));
            Assert.Contains(result.Decisions, decision => decision.Path == path &&
                decision.Action == EvidenceRetentionAction.RetainedUndecidable &&
                decision.Reason == "attempt-metadata-unreadable:IOException");
        });
        Assert.Single(parses, path => path == record);
    }

    [Xunit.Fact]
    public void RefreshAfterReclaim_RemovedAttempts_MatchesFreshRead()
    {
        using var fixture = new RetentionReclaimFixture();
        fixture.WriteAttempt(GoalId, "kept-failure", 1, 2, failed: true);
        var removed = fixture.WriteAttempt(GoalId, "removed", 2, 30);
        fixture.WriteFlatAttempt(GoalId, "kept-final", 3, 1);
        var directory = GoalDirectory(fixture);
        UpdateRecord(Path.Combine(directory, "kept-final.attempt.json"), node => node["stdoutPath"] = "kept-final.out.log");
        var cache = new StorageRetentionMaintenance.AttemptRecordPassCache(directory, GoalId);
        Assert.True(cache.TryRead(out var before, out var reason), reason);
        Assert.Equal(3, before.Count);

        Directory.Delete(Path.GetDirectoryName(removed)!, recursive: true);
        File.Delete(Path.Combine(directory, "removed.attempt.json"));

        Assert.True(cache.TryRead(out var after, out reason), reason);
        Assert.True(StorageRetentionMaintenance.TryReadAttemptIdentities(directory, GoalId, out var fresh, out var freshReason),
            freshReason);
        Assert.Empty(reason);
        Assert.Equal(freshReason, reason);
        Assert.Equal(2, after.Count);
        Assert.Equal(after.Count, fresh.Count);
        Assert.DoesNotContain(after, attempt => attempt.AttemptId == "removed");
        Assert.Collection(after.Zip(fresh),
            pair => AssertIdentity(pair.First, pair.Second),
            pair => AssertIdentity(pair.First, pair.Second));
    }

    [Xunit.Fact]
    public void RefreshAfterReclaim_AllAttemptsRemoved_ReportsNoAttemptMetadata()
    {
        using var fixture = new RetentionReclaimFixture();
        var payload = fixture.WriteAttempt(GoalId, "removed", 1, 30);
        var directory = GoalDirectory(fixture);
        var cache = new StorageRetentionMaintenance.AttemptRecordPassCache(directory, GoalId);
        Assert.True(cache.TryRead(out var before, out var reason), reason);
        Assert.Single(before);

        Directory.Delete(Path.GetDirectoryName(payload)!, recursive: true);
        File.Delete(Path.Combine(directory, "removed.attempt.json"));

        Assert.False(cache.TryRead(out var after, out reason));
        Assert.False(StorageRetentionMaintenance.TryReadAttemptIdentities(directory, GoalId, out var fresh, out var freshReason));
        Assert.Empty(after);
        Assert.Empty(fresh);
        Assert.Equal("goal-directory-has-no-attempt-metadata", reason);
        Assert.Equal(freshReason, reason);
    }

    [Xunit.Theory]
    [Xunit.InlineData(1)]
    [Xunit.InlineData(4)]
    [Xunit.InlineData(12)]
    public void Run_TerminalGoalReclaim_EnumeratesGoalDirectoryOnceRegardlessOfAttemptCount(int count)
    {
        using var fixture = new RetentionReclaimFixture();
        var ids = Enumerable.Range(1, count).Select(index => $"attempt-{index:D2}").ToArray();
        for (var index = 0; index < ids.Length; index++) fixture.WriteAttempt(GoalId, ids[index], index + 1, 30);
        var directory = GoalDirectory(fixture);
        var enumerations = new List<string>();

        var result = Run(fixture, [GoalId], enumeration: enumerations.Add);

        Assert.False(result.Failed);
        Assert.Equal(directory, Assert.Single(enumerations));
        Assert.Equal(count * 2, result.AcceptanceArtifactsDeleted);
        Assert.False(Directory.Exists(directory));
        Assert.Equal(ids, result.Decisions
            .Where(decision => decision.Action == EvidenceRetentionAction.Deleted &&
                decision.Reason == "terminal-goal-attempt-past-age" &&
                !decision.Path.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase))
            .Select(decision => decision.AttemptId).Order(StringComparer.Ordinal));
    }

    [Xunit.Fact]
    public void Ownership_FixtureGoalDirectories_MatchesLegacyPerAttemptRule()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = CreateOwnershipFixture(fixture);
        var attempts = ReadFresh(directory);
        var entries = new DirectoryInfo(directory).GetFileSystemInfos();
        var ownership = StorageRetentionAttemptEntryOwnership.Build(directory, entries, attempts);
        var actual = attempts.SelectMany(attempt => ownership.EntriesFor(attempt)
            .Select(entry => (entry.Name, attempt.AttemptId))).ToDictionary(item => item.Name, item => item.AttemptId);

        foreach (var entry in entries)
        {
            var expected = attempts.SingleOrDefault(attempt => IsAttemptUnitEntry(directory, entry, attempt, attempts));
            Assert.Equal(expected?.AttemptId, actual.GetValueOrDefault(entry.Name));
        }
        Assert.Equal("a-1", actual["a-10-override.log"]);
        Assert.Equal("a-1", actual["declared-run"]);
        Assert.Equal("a-10", actual["A-10.extra.log"]);
        Assert.Equal("a.b", actual["a.b-more.log"]);
        Assert.Equal("final", actual["nonstandard.stdout"]);
        Assert.False(actual.ContainsKey("a-1.shared.log"));
        Assert.False(actual.ContainsKey("ab-unowned.log"));
    }

    [Xunit.Fact(Skip = "Requires Windows delete-sharing semantics.", SkipUnless = nameof(IsWindows))]
    public void Reclaim_FixtureGoalDirectories_MatchesLegacyDecisions()
    {
        using var legacy = new RetentionReclaimFixture();
        using var indexed = new RetentionReclaimFixture();
        var expected = Reclaim(legacy, BuildLegacyOwnership);
        var actual = Reclaim(indexed, StorageRetentionAttemptEntryOwnership.Build);

        Assert.Equal(expected.Deleted, actual.Deleted);
        Assert.Equal(expected.Retained, actual.Retained);
        Assert.Equal(expected.Decisions, actual.Decisions);
        Assert.Contains(actual.Decisions, item => item is (EvidenceRetentionAction.DeferredLocked, "attempt-delete-failed", "a", 1, "a"));
        Assert.Contains(actual.Decisions, item => item is (EvidenceRetentionAction.Deleted, "terminal-goal-attempt-past-age",
            "final", 5, "nonstandard.stdout"));
        Assert.Contains("a", actual.Retained);
        Assert.True(File.Exists(Path.Combine(GoalDirectory(indexed), "a.attempt.json")));
        Assert.True(File.Exists(Path.Combine(GoalDirectory(indexed), "a-1.shared.log")));
    }

    private static string GoalDirectory(RetentionReclaimFixture fixture, string goalId = GoalId) =>
        Path.Combine(fixture.AttemptRoot(), goalId);

    private static StorageRetentionResult Run(RetentionReclaimFixture fixture, string[] goals, Action<string>? parse = null,
        Action<string>? enumeration = null, Action<string>? beforeDeletion = null) =>
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory,
            goals.Select(id => fixture.Goal(id, GoalStatus.Completed)).ToArray(), Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            beforeEachAttemptCandidateDeletionForTests: beforeDeletion,
            attemptRecordParseObserverForTests: parse, terminalAttemptEnumerationObserverForTests: enumeration,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);

    private static string[] CreateCandidates(RetentionReclaimFixture fixture, string goalId, int count)
    {
        File.Delete(fixture.WriteFlatAttempt(goalId, "final", 3, 0));
        File.Delete(fixture.WriteFlatAttempt(goalId, "old", 1, 1));
        return Enumerable.Range(0, count).Select(index =>
        {
            var path = fixture.WriteAgedFile(Path.Combine(GoalDirectory(fixture, goalId), $"old.{index:D3}.out.log"), 30);
            File.SetLastWriteTimeUtc(path, Now.AddDays(-30).AddMinutes(index).UtcDateTime);
            return path;
        }).ToArray();
    }

    private static string CreateOwnershipFixture(RetentionReclaimFixture fixture)
    {
        var directory = GoalDirectory(fixture);
        fixture.WriteAttempt(GoalId, "a", 1, 30);
        fixture.WriteAttempt(GoalId, "a-1", 2, 30);
        fixture.WriteAttempt(GoalId, "a-10", 3, 30);
        fixture.WriteAttempt(GoalId, "a.b", 4, 30);
        fixture.WriteFlatAttempt(GoalId, "final", 5, 30);
        foreach (var name in new[] { "a-10-override.log", "A-10.extra.log", "a.b-more.log", "a-1.shared.log",
            "ab-unowned.log", "nonstandard.stdout", Path.Combine("declared-run", "inside.log") })
        {
            fixture.WriteAgedFile(Path.Combine(directory, name), 30);
        }
        UpdateRecord(Path.Combine(directory, "a-1.attempt.json"), node =>
        {
            node["stdoutPath"] = "a-10-override.log";
            node["stderrPath"] = Path.Combine("declared-run", "inside.log");
            node["executionDirectory"] = "declared-run";
        });
        UpdateRecord(Path.Combine(directory, "a.attempt.json"), node => node["stdoutPath"] = "a-1.shared.log");
        UpdateRecord(Path.Combine(directory, "a-10.attempt.json"), node => node["stdoutPath"] = "a-1.shared.log");
        UpdateRecord(Path.Combine(directory, "final.attempt.json"), node => node["stdoutPath"] = "nonstandard.stdout");
        foreach (var record in Directory.EnumerateFiles(directory, "*.attempt.json"))
            File.SetLastWriteTimeUtc(record, Now.AddDays(-30).UtcDateTime);
        return directory;
    }

    private static void UpdateRecord(string path, Action<JsonNode> update)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        update(node);
        File.WriteAllText(path, node.ToJsonString());
    }

    private static IReadOnlyCollection<RetentionAttemptIdentity> ReadFresh(string directory)
    {
        Assert.True(StorageRetentionMaintenance.TryReadAttemptIdentities(directory, GoalId, out var attempts, out var reason), reason);
        return attempts;
    }

    private static void AssertIdentity(RetentionAttemptIdentity actual, RetentionAttemptIdentity expected)
    {
        Assert.Equal(expected with { DeclaredPaths = null }, actual with { DeclaredPaths = null });
        Assert.Equal(expected.DeclaredPaths is null, actual.DeclaredPaths is null);
        Assert.Equal((expected.DeclaredPaths ?? []).ToArray(), (actual.DeclaredPaths ?? []).ToArray());
    }

    private static (int Deleted, string[] Retained,
        (EvidenceRetentionAction Action, string Reason, string? AttemptId, int? Ordinal, string Path)[] Decisions)
        Reclaim(RetentionReclaimFixture fixture, Func<string, IEnumerable<FileSystemInfo>,
            IReadOnlyCollection<RetentionAttemptIdentity>, StorageRetentionAttemptEntryOwnership> buildOwnership)
    {
        var directory = CreateOwnershipFixture(fixture);
        var attempts = ReadFresh(directory);
        using var locked = new FileStream(Path.Combine(directory, "a", "payload.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        var decisions = new List<EvidenceRetentionDecision>();
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = StorageRetentionMaintenance.ReclaimTerminalGoalAttempts(directory,
            EvidenceArtifactFamily.AcceptanceGateAttempts, fixture.Goal(GoalId, GoalStatus.Completed), attempts, Now,
            StorageRetentionReclaimOptions.Default, decisions, retained, new HashSet<string>(StringComparer.Ordinal),
            buildOwnership: buildOwnership);
        return (count, retained.Order(StringComparer.Ordinal).ToArray(),
            decisions.Select(decision => (decision.Action, decision.Reason, decision.AttemptId, decision.AttemptOrdinal,
                Path.GetRelativePath(directory, decision.Path))).ToArray());
    }

    private static StorageRetentionAttemptEntryOwnership BuildLegacyOwnership(string directory,
        IEnumerable<FileSystemInfo> entries, IReadOnlyCollection<RetentionAttemptIdentity> attempts)
    {
        var listing = entries.ToArray();
        return new StorageRetentionAttemptEntryOwnership(attempts.SelectMany(attempt => listing
            .Where(entry => IsAttemptUnitEntry(directory, entry, attempt, attempts)).Select(entry => (attempt, entry))));
    }

    private static bool IsAttemptUnitEntry(string goalDirectory, FileSystemInfo entry, RetentionAttemptIdentity attempt,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts)
    {
        var declaredOwners = attempts.Where(candidate => candidate.DeclaredPaths?.Any(path =>
            IsPathContainedBy(goalDirectory, path) && IsPathContainedBy(entry.FullName, path)) == true).ToArray();
        if (declaredOwners.Length > 0)
            return declaredOwners.Length == 1 &&
                declaredOwners[0].AttemptId.Equals(attempt.AttemptId, StringComparison.OrdinalIgnoreCase);
        var namedOwner = attempts.Where(candidate =>
                entry.Name.Equals(candidate.AttemptId, StringComparison.OrdinalIgnoreCase) ||
                entry.Name.StartsWith(candidate.AttemptId + ".", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.StartsWith(candidate.AttemptId + "-", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(candidate => candidate.AttemptId.Length)
            .FirstOrDefault();
        return namedOwner?.AttemptId.Equals(attempt.AttemptId, StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsPathContainedBy(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(directory), Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) &&
            !relative.Equals("..", StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}
