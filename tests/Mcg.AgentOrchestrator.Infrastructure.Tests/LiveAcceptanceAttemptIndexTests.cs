using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test uses a private root and inline attempts.
public sealed class LiveAcceptanceAttemptIndexTests
{
    [Fact]
    public void InitializedIndex_2000SettledFoldersAndOneLive_CensusEnumeratesNoSettledFolder()
    {
        using var fixture = new Fixture();
        var coordinator = fixture.CreateCoordinator();
        for (var i = 0; i < 2_000; i++)
            fixture.WriteSettledAttempt($"settled-goal-{i}");

        Assert.Empty(coordinator.GetAllCapacityReservingAttempts());
        Assert.Equal(Directory.GetDirectories(fixture.Root).Append(fixture.Root).Order(), fixture.Enumerations.Order());
        Assert.Empty(fixture.ReadIndex().Entries);
        var live = coordinator.CreateAttemptForTests(NewCandidate());

        fixture.Enumerations.Clear();
        Assert.Equal(live.AttemptId, Assert.Single(coordinator.GetAllCapacityReservingAttempts()).AttemptId);
        Assert.Empty(fixture.Enumerations);
    }

    [Fact]
    public void TwoCoordinatorsOneRoot_CreatedAttemptAppearsInOther_SettledLeavesBoth()
    {
        using var fixture = new Fixture();
        var writer = fixture.CreateCoordinator();
        var reader = fixture.CreateCoordinator();
        Assert.Empty(reader.GetAllCapacityReservingAttempts());
        Assert.True(fixture.ReadIndex().Initialized);
        fixture.Enumerations.Clear();

        var live = writer.CreateAttemptForTests(NewCandidate());
        var entry = new LiveAcceptanceAttemptIndex.Entry(live.GoalId, live.AttemptId);
        Assert.Equal(entry, Assert.Single(fixture.ReadIndex().Entries));
        Assert.Equal(live.AttemptId, Assert.Single(reader.GetAllCapacityReservingAttempts()).AttemptId);

        var terminal = live with { Outcome = ConductorParallelAcceptanceAttemptOutcome.Passed, CompletedAt = live.StartedAt };
        File.WriteAllText(live.MetadataPath, JsonSerializer.Serialize(terminal, Fixture.Json));
        Assert.Empty(writer.GetAllCapacityReservingAttempts());
        Assert.Equal(entry, Assert.Single(fixture.ReadIndex().Entries));
        writer.MarkReconciled(terminal);
        Assert.Empty(reader.GetAllCapacityReservingAttempts());
        Assert.Empty(writer.GetAllCapacityReservingAttempts());
        Assert.Empty(fixture.ReadIndex().Entries);
        Assert.Empty(fixture.Enumerations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleIndexEntry_SettledOrMissingMetadata_IsDropped(bool missing)
    {
        using var fixture = new Fixture();
        var coordinator = fixture.CreateCoordinator();
        Assert.Empty(coordinator.GetAllCapacityReservingAttempts());
        var entry = missing
            ? new LiveAcceptanceAttemptIndex.Entry("old-goal", "old-attempt")
            : fixture.WriteSettledAttempt("old-goal");
        fixture.WriteIndex(fixture.ReadIndex() with { Entries = [entry] });
        var live = coordinator.CreateAttemptForTests(NewCandidate());

        fixture.Enumerations.Clear();
        Assert.Equal(live.AttemptId, Assert.Single(coordinator.GetAllCapacityReservingAttempts()).AttemptId);
        Assert.Equal(live.AttemptId, Assert.Single(fixture.ReadIndex().Entries).AttemptId);
        Assert.Empty(fixture.Enumerations);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("invalid-json")]
    [InlineData("unsupported-version")]
    [InlineData("traversal-entry")]
    public void UnreadableIndex_FallsBackToFullEnumeration_SameResult_ThenRebuilds(string damage)
    {
        using var fixture = new Fixture();
        var coordinator = fixture.CreateCoordinator();
        fixture.WriteSettledAttempt("old-goal");
        Assert.Empty(coordinator.GetAllCapacityReservingAttempts());
        var live = coordinator.CreateAttemptForTests(NewCandidate());
        var goalDirectories = Directory.GetDirectories(fixture.Root);
        var expected = coordinator.GetCapacityReservingAttempts(goalDirectories.Select(Path.GetFileName).OfType<string>());
        Assert.Equal(live.AttemptId, Assert.Single(expected).AttemptId);

        var snapshot = fixture.ReadIndex();
        var damagedIndex = damage switch
        {
            "truncated" => "{\"version\":1,\"entries\":[",
            "invalid-json" => "this is not JSON",
            "unsupported-version" => JsonSerializer.Serialize(snapshot with { Version = -1 }, Fixture.Json),
            "traversal-entry" => JsonSerializer.Serialize(snapshot with
            {
                Entries = [new("../outside", "attempt"), .. snapshot.Entries]
            }, Fixture.Json),
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        File.WriteAllText(fixture.IndexPath, damagedIndex);
        fixture.Enumerations.Clear();

        Assert.Equal(expected.Select(attempt => attempt.AttemptId),
            coordinator.GetAllCapacityReservingAttempts().Select(attempt => attempt.AttemptId));
        Assert.Equal(goalDirectories.Append(fixture.Root).Order(), fixture.Enumerations.Order());
        Assert.Equal(live.AttemptId, Assert.Single(fixture.ReadIndex().Entries).AttemptId);

        fixture.Enumerations.Clear();
        Assert.Equal(live.AttemptId, Assert.Single(coordinator.GetAllCapacityReservingAttempts()).AttemptId);
        Assert.Empty(fixture.Enumerations);
    }

    [Fact]
    public void CreationDuringInitialScan_IsIncludedInThePublishedIndex()
    {
        using var fixture = new Fixture();
        var candidate = NewCandidate();
        fixture.WriteSettledAttempt(candidate.Goal.Id.Value);
        var writer = fixture.CreateCoordinator();
        ConductorParallelAcceptanceAttempt? created = null;
        // The reader materializes the directory listing before observing its first metadata read.
        var reader = fixture.CreateCoordinator(_ => created ??= writer.CreateAttemptForTests(candidate));

        Assert.Empty(reader.GetAllCapacityReservingAttempts());
        Assert.NotNull(created);
        fixture.Enumerations.Clear();
        Assert.Equal(created.AttemptId, Assert.Single(reader.GetAllCapacityReservingAttempts()).AttemptId);
        Assert.Empty(fixture.Enumerations);
    }

    [Fact]
    public void FailedIndexPublication_PersistsMetadataAndAllowsRebuild()
    {
        using var fixture = new Fixture();
        var coordinator = fixture.CreateCoordinator();
        var live = coordinator.CreateAttemptForTests(NewCandidate());
        File.Delete(fixture.IndexPath);
        Directory.CreateDirectory(fixture.IndexPath);
        var published = coordinator.CreateAttemptForTests(NewCandidate());
        var expected = new[] { live.AttemptId, published.AttemptId }.Order();

        Assert.True(File.Exists(published.MetadataPath));
        Assert.Equal(expected, coordinator.GetAllCapacityReservingAttempts().Select(attempt => attempt.AttemptId).Order());
        Directory.Delete(fixture.IndexPath);
        Assert.Equal(expected, coordinator.GetAllCapacityReservingAttempts().Select(attempt => attempt.AttemptId).Order());
        Assert.True(fixture.ReadIndex().Initialized);
        Assert.Equal(expected, fixture.ReadIndex().Entries.Select(entry => entry.AttemptId).Order());
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(true, true, true, false, false, false)]
    [InlineData(true, true, true, true, false, false)]
    [InlineData(true, true, true, true, true, false)]
    [InlineData(true, true, true, true, true, true)]
    public void UnwritableIndex_PersistsMetadataAndForcesFreshCensus(
        bool blockInvalidation, bool blockRecoveryDirectory, bool blockFallbackRecoveryDirectory,
        bool blockRootRecoveryDirectory, bool blockParentDirectoryCreation, bool blockAttemptRootDirectoryCreation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows directory ACLs.");
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = new Fixture();
        var writer = fixture.CreateCoordinator();
        Assert.Empty(writer.GetAllCapacityReservingAttempts());
        var existing = writer.CreateAttemptForTests(NewCandidate());
        var snapshot = fixture.ReadIndex();
        Assert.True(snapshot.Initialized);
        Assert.Equal(existing.AttemptId, Assert.Single(snapshot.Entries).AttemptId);
        var candidate = NewCandidate();
        if (blockAttemptRootDirectoryCreation)
            Directory.CreateDirectory(Path.Combine(fixture.Root, candidate.Goal.Id.Value));

        var root = new DirectoryInfo(fixture.Root);
        using var identity = WindowsIdentity.GetCurrent();
        var access = root.GetAccessControl(AccessControlSections.Access);
        var originalAccess = access.GetSecurityDescriptorBinaryForm();
        var parent = root.Parent!;
        var parentAccess = parent.GetAccessControl(AccessControlSections.Access);
        var originalParentAccess = parentAccess.GetSecurityDescriptorBinaryForm();
        var originalAttributes = File.GetAttributes(fixture.IndexPath);
        var recoveryDirectory = fixture.Root + ".live-index-recovery";
        var fallbackRecoveryDirectory = fixture.Root + ".live-index-recovery-fallback";
        var rootRecoveryDirectory = fixture.IndexPath + ".recovery";
        if (blockRecoveryDirectory)
            File.WriteAllText(recoveryDirectory, "Occupied recovery path");
        if (blockFallbackRecoveryDirectory)
            File.WriteAllText(fallbackRecoveryDirectory, "Occupied recovery path");
        if (blockRootRecoveryDirectory)
            File.WriteAllText(rootRecoveryDirectory, "Occupied recovery path");
        string[] expected;
        try
        {
            if (blockParentDirectoryCreation)
            {
                parentAccess.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateDirectories,
                    AccessControlType.Deny));
                parent.SetAccessControl(parentAccess);
                Assert.Throws<UnauthorizedAccessException>(() =>
                    Directory.CreateDirectory(Path.Combine(parent.FullName, "denied-probe")));
            }

            var deniedRights = FileSystemRights.CreateFiles;
            if (blockAttemptRootDirectoryCreation) deniedRights |= FileSystemRights.CreateDirectories;
            access.AddAccessRule(new FileSystemAccessRule(identity.User!, deniedRights, AccessControlType.Deny));
            root.SetAccessControl(access);
            Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(fixture.Root, "denied-probe"), ""));
            if (blockAttemptRootDirectoryCreation)
                Assert.Throws<UnauthorizedAccessException>(() =>
                    Directory.CreateDirectory(Path.Combine(fixture.Root, "denied-directory-probe")));

            if (blockInvalidation)
            {
                File.SetAttributes(fixture.IndexPath, originalAttributes | FileAttributes.ReadOnly);
                Assert.Throws<UnauthorizedAccessException>(() => File.Delete(fixture.IndexPath));
                Assert.Throws<UnauthorizedAccessException>(() => File.OpenWrite(fixture.IndexPath).Dispose());
            }

            var published = writer.CreateAttemptForTests(candidate);
            Assert.True(File.Exists(published.MetadataPath));
            expected = new[] { existing.AttemptId, published.AttemptId }.Order().ToArray();

            fixture.Enumerations.Clear();
            var reader = fixture.CreateCoordinator();
            Assert.Equal(expected, reader.GetAllCapacityReservingAttempts().Select(attempt => attempt.AttemptId).Order());
            Assert.Contains(fixture.Root, fixture.Enumerations);
            if (blockParentDirectoryCreation)
            {
                var goalDirectories = new[]
                {
                    Path.GetDirectoryName(existing.MetadataPath)!, Path.GetDirectoryName(published.MetadataPath)!
                };
                Assert.Equal(goalDirectories.Append(fixture.Root).Order(), fixture.Enumerations.Order());
            }

            if (blockRootRecoveryDirectory)
            {
                var staleSnapshot = fixture.ReadIndex();
                Assert.Equal(snapshot.Revision, staleSnapshot.Revision);
                Assert.Equal(existing.AttemptId, Assert.Single(staleSnapshot.Entries).AttemptId);
                Assert.Equal("Occupied recovery path", File.ReadAllText(rootRecoveryDirectory));
                File.Delete(rootRecoveryDirectory);
            }
            if (blockRecoveryDirectory)
            {
                Assert.Equal("Occupied recovery path", File.ReadAllText(recoveryDirectory));
                // The recovery revision must still force enumeration after the obstruction is gone.
                File.Delete(recoveryDirectory);
            }
            if (blockFallbackRecoveryDirectory)
            {
                Assert.Equal("Occupied recovery path", File.ReadAllText(fallbackRecoveryDirectory));
                File.Delete(fallbackRecoveryDirectory);
            }
        }
        finally
        {
            if (blockParentDirectoryCreation)
            {
                parentAccess.SetSecurityDescriptorBinaryForm(originalParentAccess, AccessControlSections.Access);
                parent.SetAccessControl(parentAccess);
            }
            access.SetSecurityDescriptorBinaryForm(originalAccess, AccessControlSections.Access);
            root.SetAccessControl(access);
            if (blockInvalidation && File.Exists(fixture.IndexPath))
                File.SetAttributes(fixture.IndexPath, originalAttributes);
        }

        var recovered = fixture.CreateCoordinator();
        Assert.Equal(expected, recovered.GetAllCapacityReservingAttempts().Select(attempt => attempt.AttemptId).Order());
        Assert.True(fixture.ReadIndex().Initialized);
        Assert.Equal(expected, fixture.ReadIndex().Entries.Select(entry => entry.AttemptId).Order());
        fixture.Enumerations.Clear();
        Assert.Equal(expected, recovered.GetAllCapacityReservingAttempts().Select(attempt => attempt.AttemptId).Order());
        Assert.Empty(fixture.Enumerations);
    }

    [Fact]
    public void FailedPublicationDuringInitialScan_ForcesAnotherScan()
    {
        using var fixture = new Fixture();
        fixture.WriteSettledAttempt("settled-goal");
        Directory.CreateDirectory(fixture.IndexPath);
        var writer = fixture.CreateCoordinator();
        ConductorParallelAcceptanceAttempt? published = null;
        var reader = fixture.CreateCoordinator(_ =>
        {
            if (published is not null) return;
            published = writer.CreateAttemptForTests(NewCandidate());
            Directory.Delete(fixture.IndexPath);
        });

        Assert.Empty(reader.GetAllCapacityReservingAttempts());
        Assert.NotNull(published);
        fixture.Enumerations.Clear();
        Assert.Equal(published.AttemptId, Assert.Single(reader.GetAllCapacityReservingAttempts()).AttemptId);
        Assert.Contains(fixture.Root, fixture.Enumerations);
        Assert.Equal(published.AttemptId, Assert.Single(fixture.ReadIndex().Entries).AttemptId);
    }

    private static ConductorParallelAcceptanceCandidate NewCandidate() =>
        ConductorParallelAcceptanceCandidate.Create(new AgentOrchestratorKernel().CreateGoal("Index fixture"), 0, []);

    private sealed class Fixture : IDisposable
    {
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        private readonly string _directory = Directory.CreateTempSubdirectory("mcg-live-census-").FullName;
        internal string Root => Path.Combine(_directory, "attempts");
        internal string IndexPath => Path.Combine(Root, LiveAcceptanceAttemptIndex.FileName);
        internal List<string> Enumerations { get; } = [];

        internal Fixture() => Directory.CreateDirectory(Root);

        internal ConductorParallelAcceptanceAttemptCoordinator CreateCoordinator(Action<string>? observeMetadata = null) =>
            new(Root, TrunkBranchName.Default, utcNow: () => Now, runInline: true,
                attemptMetadataReadObserver: observeMetadata, attemptEnumerationObserver: Enumerations.Add);

        internal LiveAcceptanceAttemptIndex.Entry WriteSettledAttempt(string goalId)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Root, goalId)).FullName;
            const string attemptId = "settled";
            var path = Path.Combine(directory, attemptId + ".attempt.json");
            var attempt = new ConductorParallelAcceptanceAttempt(attemptId, goalId, goalId, 0,
                "branch-sha", "main-sha", Now, Now, 0, ConductorParallelAcceptanceAttemptOutcome.Passed,
                Path.Combine(directory, "stdout"), Path.Combine(directory, "stderr"), Path.Combine(directory, "exit"),
                Path.Combine(directory, "heartbeat"), Path.Combine(directory, "result"), path,
                CompletedAt: Now, ReconciledAt: Now, ExecutionProtocol: "in-process");
            File.WriteAllText(path, JsonSerializer.Serialize(attempt, Json));
            return new(goalId, attemptId);
        }

        internal LiveAcceptanceAttemptIndex.Snapshot ReadIndex() =>
            JsonSerializer.Deserialize<LiveAcceptanceAttemptIndex.Snapshot>(File.ReadAllText(IndexPath), Json)!;

        internal void WriteIndex(LiveAcceptanceAttemptIndex.Snapshot snapshot) =>
            File.WriteAllText(IndexPath, JsonSerializer.Serialize(snapshot, Json));

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
