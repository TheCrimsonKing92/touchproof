using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class ProviderHoldIndexPassTests
{
    private static readonly DateTimeOffset Now = ProviderHoldSeedFixture.At.AddDays(2);
    private static readonly JsonSerializerOptions Options = SqliteOrchestratorStateRepository.HistorySerializerOptions;

    [ModuleInitializer]
    internal static void IsolateDefaultCache() => ProviderHoldIndexPass.DisableDefaultForTests();

    [Fact]
    public async Task Run_UnstampedReadOnlySnapshot_IndexesEveryArchivedGoalWithoutWritingSource()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 2, token);
        var ids = ArchiveIds(2);
        var sourceHash = SHA256.HashData(File.ReadAllBytes(path));
        var pass = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "index"));

        var original = File.GetAttributes(path);
        File.SetAttributes(path, original | FileAttributes.ReadOnly);
        try
        {
            await pass.RunAsync(path, token);
            Assert.Equal(ids.Select(id => id.Value), ReadRows(pass).Select(row => row.Id));
            Assert.Equal(sourceHash, SHA256.HashData(File.ReadAllBytes(path)));
        }
        finally
        {
            File.SetAttributes(path, original);
        }
    }

    [Fact]
    public async Task Run_StoppedAfterFirstBatch_ResumesAfterCommittedCursor()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 2, token);
        var ids = ArchiveIds(2);
        var directory = Path.Combine(fixture.Scratch, "index");
        var first = new ProviderHoldIndexPass(directory, batchBudget: 1);
        await first.RunAsync(path, token, stopAfterBatches: 1);
        Assert.Equal(ids[0].Value, Assert.Single(ReadRows(first)).Id);

        var visited = new List<GoalId>();
        var resumed = new ProviderHoldIndexPass(directory, batchBudget: 1)
        {
            BeforeBatch = batch =>
            {
                visited.AddRange(batch);
                return Task.CompletedTask;
            }
        };
        await resumed.RunAsync(path, token);
        Assert.Equal(ids[1..], visited.ToArray());

        var uninterrupted = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "uninterrupted"));
        await uninterrupted.RunAsync(path, token);
        Assert.Equal(ReadRows(uninterrupted), ReadRows(resumed));
    }

    [Fact]
    public async Task Run_BatchFailsAfterFirstCommit_KeepsCursorAndResumesRemainingGoals()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 2, token);
        var ids = ArchiveIds(2);
        var directory = Path.Combine(fixture.Scratch, "index");
        var failure = new InvalidOperationException("Injected second-batch failure.");
        var batches = 0;
        var interrupted = new ProviderHoldIndexPass(directory, batchBudget: 1)
        {
            BeforeBatch = batch =>
            {
                Assert.Equal(ids[batches], Assert.Single(batch));
                batches++;
                if (batches == 2)
                    throw failure;
                return Task.CompletedTask;
            }
        };

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => interrupted.RunAsync(path, token)));
        Assert.Equal(2, batches);
        Assert.Equal((ids.Length, 1, ids[0].Value), ReadEntryState(interrupted));
        var committed = Assert.Single(ReadRows(interrupted));
        Assert.Equal(ids[0].Value, committed.Id);

        var visited = new List<GoalId>();
        var resumed = new ProviderHoldIndexPass(directory, batchBudget: 1)
        {
            BeforeBatch = batch =>
            {
                visited.AddRange(batch);
                return Task.CompletedTask;
            }
        };
        await resumed.RunAsync(path, token);
        Assert.Equal(ids[1..], visited.ToArray());
        Assert.Equal(1, resumed.RunCount);
        Assert.Equal((ids.Length, ids.Length, ids[^1].Value), ReadEntryState(resumed));

        var uninterrupted = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "uninterrupted"));
        await uninterrupted.RunAsync(path, token);
        var expected = ReadRows(uninterrupted);
        Assert.Equal(expected[0], committed);
        Assert.Equal(expected, ReadRows(resumed));
    }

    [Fact]
    public async Task Run_SnapshotChangedDuringBatch_FailsWithoutCommittingBatchAndRekeysIdentity()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 2, token);
        var ids = ArchiveIds(2);
        var appended = FreshArchivedGoal();
        var directory = Path.Combine(fixture.Scratch, "index");
        var oldLength = new FileInfo(path).Length;
        var oldIdentity = SnapshotHash(path);
        var walPath = path + "-wal";
        Assert.Equal(0L, WalLength(walPath));

        SqliteConnection? writer = null;
        var batches = 0;
        var interrupted = new ProviderHoldIndexPass(directory, batchBudget: 1)
        {
            BeforeBatch = batch =>
            {
                Assert.Equal(ids[batches], Assert.Single(batch));
                batches++;
                if (batches == 2)
                {
                    // Keep committed changes in the WAL until the in-flight reader has closed.
                    writer = StateDbConnectionFactory.Open(path, StateDbConnectionProfile.ReadWrite);
                    using var checkpoint = writer.CreateCommand();
                    checkpoint.CommandText = "PRAGMA wal_autocheckpoint=0";
                    checkpoint.ExecuteNonQuery();
                    AppendArchivedGoal(writer, appended);
                    Assert.True(WalLength(walPath) > 0);
                    Assert.Equal(oldIdentity, SnapshotHash(path));
                }
                return Task.CompletedTask;
            }
        };

        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => interrupted.RunAsync(path, token));
            Assert.Contains("changed during indexing", error.Message);
            Assert.Equal(2, batches);
            Assert.Equal((ids.Length, 1, ids[0].Value), ReadEntryState(interrupted));
            Assert.Equal(ids[0].Value, Assert.Single(ReadRows(interrupted)).Id);
            Assert.Equal((oldIdentity, ProviderHoldIndexPass.IndexVersion), Assert.Single(ReadEntries(interrupted)));
        }
        finally
        {
            writer?.Dispose();
        }

        Assert.Equal(0L, WalLength(walPath));
        Assert.True(new FileInfo(path).Length > oldLength);
        var newIdentity = SnapshotHash(path);
        Assert.NotEqual(oldIdentity, newIdentity);
        GoalId[] changedIds = [.. ids, new(appended.Id)];
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(path);
        var canonical = Assert.IsAssignableFrom<IReadOnlyList<ProviderUsageGoalEvidence>>(
            await repository.ReadProviderHoldSeedEvidenceAsync(changedIds, token));
        Assert.Equal(changedIds.Select(id => id.Value), canonical.Select(row => row.GoalId));
        var first = canonical[0];
        var stale = first with { Timeline = [Assert.Single(first.Timeline) with { Message = "Stale cached evidence" }] };
        ReplaceCachedEvidence(interrupted, oldIdentity, stale);
        var oldRows = ReadRows(interrupted, oldIdentity);

        var resumed = new ProviderHoldIndexPass(directory);
        using var scope = ProviderHoldIndexPass.Use(resumed);
        var current = await repository.ReadProviderHoldSeedEvidenceAsync(changedIds, waitForIndex: true, token);
        Assert.Null(current.Pending);
        Assert.Equal(Serialize(canonical), Serialize(current.Evidence));
        Assert.Equal([(oldIdentity, ProviderHoldIndexPass.IndexVersion), (newIdentity, ProviderHoldIndexPass.IndexVersion)],
            ReadEntries(resumed));
        Assert.Equal(oldRows, ReadRows(resumed, oldIdentity));
        Assert.Equal(changedIds.Select(id => id.Value), ReadRows(resumed, newIdentity).Select(row => row.Id));

        static long WalLength(string walPath) => File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
    }

    [Fact]
    public async Task StatusAndFleet_ConcurrentReads_ShareOneRunAndEqualResult()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 1, token);
        var copy = Path.Combine(fixture.Scratch, "same-snapshot.db");
        File.Copy(path, copy);
        var statusWorkspace = OrchestratorWorkspace.ForDirectory(fixture.Source) with { SqliteStatePath = path };
        var fleetWorkspace = statusWorkspace with { SqliteStatePath = copy };
        var batchEntered = NewGate();
        var releaseBatch = NewGate();
        var pass = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "index"))
        {
            BeforeBatch = _ =>
            {
                batchEntered.TrySetResult();
                return releaseBatch.Task;
            }
        };
        using var scope = ProviderHoldIndexPass.Use(pass);

        try
        {
            var statusRead = Task.Run(() => ConductorStatusSnapshotReader.Read(statusWorkspace, owner: null,
                bootTime: Now, now: Now, fleetSummaryExpected: false), token);
            var fleetRead = Task.Run(() => ProviderUsageHoldReader.ReadWorkspace(fleetWorkspace, Now), token);
            await AwaitEventAsync(batchEntered.Task, "Shared index batch entered", token);

            await AwaitEventAsync(Task.WhenAll(statusRead, fleetRead), "Status and Fleet reads completed", token);
            Assert.Equal(1, pass.RunCount);
            Assert.Equal(1, pass.SharedRunJoinCount);
            var status = await statusRead;
            var fleet = await fleetRead;
            var statusRows = Assert.IsAssignableFrom<IReadOnlyList<ProviderUsageHoldRow>>(status.ProviderHolds);
            Assert.Equal("fixture-reset", Assert.Single(statusRows).Schedule?.ResetIntentId);
            Assert.Equal(statusRows.ToArray(), fleet.ToArray());
        }
        finally
        {
            releaseBatch.SetResult();
            await pass.RunAsync(path, token);
        }
        Assert.Equal(1, pass.RunCount);
        Assert.Single(ReadEntries(pass));
    }

    [Fact]
    public async Task Read_PartlyIndexed_ReturnsCanonicalWithPendingThenWaitReadsCacheOnly()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 2, token);
        var ids = ArchiveIds(2);
        var directory = Path.Combine(fixture.Scratch, "index");
        await new ProviderHoldIndexPass(directory, batchBudget: 1).RunAsync(path, token, stopAfterBatches: 1);
        var observations = new List<GoalSnapshotReadObservation>();
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(path, observations.Add);
        var canonical = await repository.ReadProviderHoldSeedEvidenceAsync(ids, token);
        observations.Clear();

        var resumeEntered = NewGate();
        var releaseResume = NewGate();
        var pass = new ProviderHoldIndexPass(directory, batchBudget: 1)
        {
            BeforeBatch = _ =>
            {
                resumeEntered.TrySetResult();
                return releaseResume.Task;
            }
        };
        using var scope = ProviderHoldIndexPass.Use(pass);

        Task<ProviderHoldIndexRead>? waiting = null;
        try
        {
            var pending = await repository.ReadProviderHoldSeedEvidenceAsync(ids, waitForIndex: false, token);
            Assert.Equal(new ProviderHoldIndexPending(1, ids.Length), pending.Pending);
            Assert.Equal(Serialize(canonical!), Serialize(pending.Evidence));
            Assert.Contains(observations, row => row.Operation == "provider-seed-snapshot-decode" && row.GoalId == ids[1].Value);
            observations.Clear();

            await AwaitEventAsync(resumeEntered.Task, "Resumed index batch entered", token);
            waiting = repository.ReadProviderHoldSeedEvidenceAsync(ids, waitForIndex: true, token);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(1, pass.SharedRunJoinCount);
        }
        finally
        {
            releaseResume.SetResult();
            if (waiting is null)
                await pass.RunAsync(path, token);
        }

        await AwaitEventAsync(waiting, "Waiting read completed", token);
        var indexed = await waiting;
        Assert.Null(indexed.Pending);
        Assert.Equal(Serialize(canonical!), Serialize(indexed.Evidence));
        Assert.Empty(observations);
    }

    [Fact]
    public async Task StatusAndFleet_FreshArchiveWriteAfterCompletedIndex_ReadNewIdentityAndKeepOlderEntry()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 1, token);
        var copy = Path.Combine(fixture.Scratch, "fresh-archive.db");
        var originalWorkspace = OrchestratorWorkspace.ForDirectory(fixture.Source) with { SqliteStatePath = path };
        var changedWorkspace = originalWorkspace with { SqliteStatePath = copy };
        var directory = Path.Combine(fixture.Scratch, "index");
        var oldIdentity = SnapshotHash(path);
        var original = ReadStatusRows(originalWorkspace);
        Assert.Equal("fixture-reset", Assert.Single(original).Schedule?.ResetIntentId);

        var changedBatchEntered = NewGate();
        var releaseBatch = NewGate();
        var pass = new ProviderHoldIndexPass(directory)
        {
            BeforeBatch = _ =>
            {
                changedBatchEntered.TrySetResult();
                return releaseBatch.Task;
            }
        };
        // Complete and identify the original contents through the copy's path before writing to it.
        await new ProviderHoldIndexPass(directory).RunAsync(path, token);
        File.Copy(path, copy);
        await pass.RunAsync(copy, token);
        Assert.Equal(0, pass.RunCount);
        Assert.Equal((oldIdentity, ProviderHoldIndexPass.IndexVersion), Assert.Single(ReadEntries(pass)));
        var oldRows = ReadRows(pass, oldIdentity);
        Assert.Equal(ArchiveIds(1).Select(id => id.Value), oldRows.Select(row => row.Id));

        var appended = FreshArchivedGoal();
        using (var writer = StateDbConnectionFactory.Open(copy, StateDbConnectionProfile.ReadWrite))
            AppendArchivedGoal(writer, appended);
        var newIdentity = SnapshotHash(copy);
        Assert.NotEqual(oldIdentity, newIdentity);
        using (var source = StateDbConnectionFactory.Open(copy, StateDbConnectionProfile.OfflineCopyRead))
            Assert.Null(ProviderHoldIndexStamp.TryRead(source, token));
        var canonical = ReadStatusRows(changedWorkspace);
        var schedule = Assert.Single(canonical).Schedule;
        Assert.Equal("fresh-archive-reset", schedule?.ResetIntentId);
        Assert.Equal(Now.AddDays(1), schedule?.NextProbeAt);
        Assert.Equal(canonical, ProviderUsageHoldReader.ReadWorkspace(changedWorkspace, Now).ToArray());

        using var scope = ProviderHoldIndexPass.Use(pass);
        try
        {
            Assert.Equal(canonical, ReadStatusRows(changedWorkspace));
            Assert.Equal(canonical, ProviderUsageHoldReader.ReadWorkspace(changedWorkspace, Now).ToArray());
            await AwaitEventAsync(changedBatchEntered.Task, "Status or Fleet started indexing the changed snapshot", token);
        }
        finally
        {
            releaseBatch.TrySetResult();
            await pass.RunAsync(copy, token);
        }

        Assert.Equal(1, pass.RunCount);
        Assert.Equal(canonical, ReadStatusRows(changedWorkspace));
        Assert.Equal(canonical, ProviderUsageHoldReader.ReadWorkspace(changedWorkspace, Now).ToArray());
        Assert.Equal([(oldIdentity, ProviderHoldIndexPass.IndexVersion), (newIdentity, ProviderHoldIndexPass.IndexVersion)],
            ReadEntries(pass));
        Assert.Equal(oldRows, ReadRows(pass, oldIdentity));
        Assert.Equal(oldRows.Select(row => row.Id).Append(appended.Id), ReadRows(pass, newIdentity).Select(row => row.Id));

        static ProviderUsageHoldRow[] ReadStatusRows(OrchestratorWorkspace workspace) =>
            Assert.IsAssignableFrom<IReadOnlyList<ProviderUsageHoldRow>>(
                ConductorStatusSnapshotReader.Read(workspace, owner: null, bootTime: Now, now: Now,
                    fleetSummaryExpected: false).ProviderHolds).ToArray();
    }

    [Fact]
    public async Task Run_OverlappingDirectCallsAndWaitingRead_ShareOneCompletedRun()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 2, token);
        var ids = ArchiveIds(2);
        var observations = new List<GoalSnapshotReadObservation>();
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(path, observations.Add);
        var canonical = Assert.IsAssignableFrom<IReadOnlyList<ProviderUsageGoalEvidence>>(
            await repository.ReadProviderHoldSeedEvidenceAsync(ids, token));
        observations.Clear();
        var uninterrupted = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "uninterrupted"));
        await uninterrupted.RunAsync(path, token);
        var expected = ReadRows(uninterrupted);

        var batchEntered = NewGate();
        var releaseBatch = NewGate();
        var pass = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "index"), batchBudget: 1)
        {
            BeforeBatch = _ =>
            {
                batchEntered.TrySetResult();
                return releaseBatch.Task;
            }
        };
        using var scope = ProviderHoldIndexPass.Use(pass);
        var runsBefore = pass.RunCount;
        var joinsBefore = pass.SharedRunJoinCount;
        var first = RunAndReadRowsAsync();
        Task<(string Id, string Evidence)[]>? second = null;
        Task<ProviderHoldIndexRead>? waiting = null;
        try
        {
            await AwaitEventAsync(batchEntered.Task, "First direct run entered its batch", token);
            Assert.Equal(1, pass.RunCount - runsBefore);
            Assert.Equal(joinsBefore, pass.SharedRunJoinCount);
            second = RunAndReadRowsAsync();
            Assert.Equal(1, pass.SharedRunJoinCount - joinsBefore);
            waiting = repository.ReadProviderHoldSeedEvidenceAsync(ids, waitForIndex: true, token);
            Assert.Equal(2, pass.SharedRunJoinCount - joinsBefore);
        }
        finally
        {
            releaseBatch.TrySetResult();
            await AwaitEventAsync(Task.WhenAll(first, (Task?)second ?? Task.CompletedTask,
                (Task?)waiting ?? Task.CompletedTask), "Direct runs and waiting read completed", token);
        }

        Assert.Equal(1, pass.RunCount - runsBefore);
        Assert.Equal(2, pass.SharedRunJoinCount - joinsBefore);
        Assert.Equal(expected, await first);
        Assert.Equal(expected, await second);
        var indexed = await waiting;
        Assert.Null(indexed.Pending);
        Assert.Equal(Serialize(canonical), Serialize(indexed.Evidence));
        Assert.Empty(DecodeIds(observations));

        async Task<(string Id, string Evidence)[]> RunAndReadRowsAsync()
        {
            await pass.RunAsync(path, token);
            return ReadRows(pass);
        }
    }

    [Fact]
    public async Task Read_MatchedWorkload_IndexedDecodesNoPayloadsUnindexedDecodesEachArchive()
    {
        using var fixture = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var path = await SnapshotAsync(fixture, 3, token);
        var indexedPath = Path.Combine(fixture.Scratch, "indexed.db");
        var unindexedPath = Path.Combine(fixture.Scratch, "unindexed.db");
        File.Copy(path, indexedPath);
        File.Copy(path, unindexedPath);
        Assert.Equal(SnapshotHash(indexedPath), SnapshotHash(unindexedPath));
        var ids = ArchiveIds(3);
        var pass = new ProviderHoldIndexPass(Path.Combine(fixture.Scratch, "index"));
        await pass.RunAsync(indexedPath, token);
        Assert.Equal(ids.Select(id => id.Value), ReadRows(pass).Select(row => row.Id));

        var unindexedObservations = new List<GoalSnapshotReadObservation>();
        var unindexed = await SqliteOrchestratorStateRepository.OpenReadOnly(unindexedPath, unindexedObservations.Add)
            .ReadProviderHoldSeedEvidenceAsync(ids, waitForIndex: true, token);
        var indexedObservations = new List<GoalSnapshotReadObservation>();
        using var scope = ProviderHoldIndexPass.Use(pass);
        var indexed = await SqliteOrchestratorStateRepository.OpenReadOnly(indexedPath, indexedObservations.Add)
            .ReadProviderHoldSeedEvidenceAsync(ids, waitForIndex: true, token);

        Assert.Null(unindexed.Pending);
        Assert.Null(indexed.Pending);
        Assert.Equal(ids.Select(id => id.Value), DecodeIds(unindexedObservations));
        Assert.Empty(DecodeIds(indexedObservations));
        Assert.Equal(1, pass.RunCount);
        Assert.Equal(Serialize(unindexed.Evidence), Serialize(indexed.Evidence));
    }

    [Fact]
    public async Task Cache_PastLimit_EvictsOldestAndIsolatesIdentityAndVersion()
    {
        using var fixture0 = new ProviderHoldSeedFixture();
        using var fixture1 = new ProviderHoldSeedFixture();
        using var fixture2 = new ProviderHoldSeedFixture();
        using var fixture3 = new ProviderHoldSeedFixture();
        var token = TestContext.Current.CancellationToken;
        var paths = new[]
        {
            await SnapshotAsync(fixture0, 0, token), await SnapshotAsync(fixture1, 1, token),
            await SnapshotAsync(fixture2, 2, token), await SnapshotAsync(fixture3, 3, token)
        };
        var hashes = paths.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        var directory = Path.Combine(fixture0.Scratch, "index");
        const int limit = 2;
        var pass = new ProviderHoldIndexPass(directory, entryLimit: limit);
        for (var i = 0; i < paths.Length; i++)
        {
            if (i == 2)
                await pass.RunAsync(paths[0], token); // Resuming a completed entry leaves its creation age alone.
            await pass.RunAsync(paths[i], token);
            Assert.Equal(hashes.Take(i + 1).TakeLast(limit), ReadEntries(pass).Select(entry => entry.Identity));
            Assert.Equal(i + 1, pass.RunCount);
        }

        var ids = ArchiveIds(0);
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(paths[^1]);
        var canonical = Assert.Single((await repository.ReadProviderHoldSeedEvidenceAsync(ids, token))!);
        var reset = Assert.Single(canonical.Timeline);
        var olderReset = ProviderBudgetHoldSchedules.FormatReset(new("anthropic::c:/profiles/held", Now, "older-index-reset"));
        // Give the existing entry a distinguishable projection for the same archived goal.
        ReplaceCachedEvidence(pass, hashes[^1], canonical with { Timeline = [reset with { Message = olderReset }] });

        Assert.Equal(reset.Message, await ReadResetAsync(pass, paths[^2]));
        Assert.Equal(olderReset, await ReadResetAsync(pass, paths[^1]));
        Assert.Equal(paths.Length, pass.RunCount);

        var otherVersion = ProviderHoldIndexPass.IndexVersion + 1;
        var different = new ProviderHoldIndexPass(directory, entryLimit: limit, version: otherVersion);
        Assert.Equal(reset.Message, await ReadResetAsync(different, paths[^1]));
        Assert.Equal(olderReset, await ReadResetAsync(pass, paths[^1]));
        Assert.Equal(1, different.RunCount);
        Assert.Equal([(hashes[^1], ProviderHoldIndexPass.IndexVersion), (hashes[^1], otherVersion)], ReadEntries(pass));

        async Task<string> ReadResetAsync(ProviderHoldIndexPass index, string path)
        {
            var observations = new List<GoalSnapshotReadObservation>();
            var snapshot = SqliteOrchestratorStateRepository.OpenReadOnly(path, observations.Add);
            using var scope = ProviderHoldIndexPass.Use(index);
            var result = await snapshot.ReadProviderHoldSeedEvidenceAsync(ids, waitForIndex: true, token);
            Assert.Null(result.Pending);
            Assert.Empty(observations);
            var evidence = Assert.Single(result.Evidence);
            Assert.Equal(ids[0].Value, evidence.GoalId);
            return Assert.Single(evidence.Timeline).Message;
        }
    }

    private static async Task<string> SnapshotAsync(ProviderHoldSeedFixture fixture, int unrelatedArchives,
        CancellationToken token)
    {
        await fixture.PopulateResetCaseAsync(legacyArchive: true, unrelatedArchives: unrelatedArchives);
        using (var source = StateDbConnectionFactory.Open(fixture.Database, StateDbConnectionProfile.ReadWrite))
        using (var command = source.CreateCommand())
        {
            command.CommandText = "DROP TABLE IF EXISTS provider_hold_index_stamp";
            await command.ExecuteNonQueryAsync(token);
        }

        Directory.CreateDirectory(fixture.Scratch);
        var path = Path.Combine(fixture.Scratch, "snapshot.db");
        CliShadowStartCommand.CopyStateDatabases(new(ShadowScratchRetention.Retain,
            [new(fixture.Database, path, fixture.Database)], []), new(),
            createOwnedStore: null, prepareStagedDatabase: null, token);
        using var copy = StateDbConnectionFactory.Open(path, StateDbConnectionProfile.OfflineCopyRead);
        Assert.Null(ProviderHoldIndexStamp.TryRead(copy, token));
        return path;
    }

    private static GoalId[] ArchiveIds(int unrelated) =>
        new[] { 805 }.Concat(Enumerable.Range(1000, unrelated)).Select(i => new GoalId(ProviderHoldSeedFixture.Id(i))).ToArray();

    private static string SnapshotHash(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static GoalSnapshot FreshArchivedGoal()
    {
        var goal = ProviderHoldSeedFixture.MakeUnrelated(2000);
        var reset = ProviderBudgetHoldSchedules.FormatReset(new(
            "anthropic::c:/profiles/held", Now.AddDays(1), "fresh-archive-reset"));
        return goal with
        {
            // Force the checkpoint to grow the snapshot, independent of timestamp granularity.
            Objective = new string('x', 128 * 1024),
            Timeline = [new(goal.Id, goal.Tasks[0].Id, ProgressKind.TaskNote, reset, Now.AddHours(-1))]
        };
    }

    private static void AppendArchivedGoal(SqliteConnection writer, GoalSnapshot goal)
    {
        var stub = goal with { Tasks = [], Timeline = [], IsMetadataOnly = true };
        using var transaction = writer.BeginTransaction();
        using var command = writer.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO goals (id, status, objective, updated_at, snapshot_json) VALUES ($id, $status, $objective, $at, $stub);
            INSERT INTO goal_snapshot_archive (goal_id, snapshot_json, archived_at) VALUES ($id, $archive, $at);
            """;
        command.Parameters.AddWithValue("$id", goal.Id);
        command.Parameters.AddWithValue("$status", goal.Status.ToString());
        command.Parameters.AddWithValue("$objective", goal.Objective);
        command.Parameters.AddWithValue("$at", Now.ToString("O"));
        command.Parameters.AddWithValue("$stub", JsonSerializer.Serialize(stub, Options));
        command.Parameters.AddWithValue("$archive", JsonSerializer.Serialize(goal, Options));
        Assert.Equal(2, command.ExecuteNonQuery());
        transaction.Commit();
    }

    private static IEnumerable<string?> DecodeIds(IEnumerable<GoalSnapshotReadObservation> observations) =>
        observations.Where(row => row.Operation == "provider-seed-snapshot-decode").Select(row => row.GoalId);

    private static string[] Serialize(IReadOnlyList<ProviderUsageGoalEvidence> rows) =>
        rows.Select(row => JsonSerializer.Serialize(row, Options)).ToArray();

    private static (int Total, int Indexed, string Cursor) ReadEntryState(ProviderHoldIndexPass pass)
    {
        using var cache = OpenCacheForAssertions(pass);
        using var command = cache.CreateCommand();
        command.CommandText = "SELECT goals_total, goals_indexed, last_goal_id FROM entries";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        var entry = (reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2));
        Assert.False(reader.Read());
        return entry;
    }

    private static (string Id, string Evidence)[] ReadRows(ProviderHoldIndexPass pass, string? identity = null)
    {
        using var cache = OpenCacheForAssertions(pass);
        using var command = cache.CreateCommand();
        command.CommandText = """
            SELECT goal_id, hex(evidence) FROM rows JOIN entries ON entries.created_seq = rows.entry_seq
            WHERE $identity IS NULL OR (snapshot_identity = $identity AND index_version = $version)
            ORDER BY goal_id
            """;
        command.Parameters.AddWithValue("$identity", (object?)identity ?? DBNull.Value);
        command.Parameters.AddWithValue("$version", ProviderHoldIndexPass.IndexVersion);
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows.ToArray();
    }

    private static (string Identity, int Version)[] ReadEntries(ProviderHoldIndexPass pass)
    {
        using var cache = OpenCacheForAssertions(pass);
        using var command = cache.CreateCommand();
        command.CommandText = "SELECT snapshot_identity, index_version FROM entries ORDER BY created_seq";
        using var reader = command.ExecuteReader();
        var entries = new List<(string, int)>();
        while (reader.Read())
            entries.Add((reader.GetString(0), reader.GetInt32(1)));
        return entries.ToArray();
    }

    private static void ReplaceCachedEvidence(ProviderHoldIndexPass pass, string identity, ProviderUsageGoalEvidence evidence)
    {
        using var cache = OpenCacheForAssertions(pass, SqliteOpenMode.ReadWrite);
        using var command = cache.CreateCommand();
        command.CommandText = """
            UPDATE rows SET evidence = $evidence WHERE goal_id = $goal AND entry_seq = (
                SELECT created_seq FROM entries WHERE snapshot_identity = $identity AND index_version = $version
            )
            """;
        command.Parameters.AddWithValue("$evidence", GoalSnapshotArchiveCodec.Encode(JsonSerializer.Serialize(evidence, Options)));
        command.Parameters.AddWithValue("$goal", evidence.GoalId);
        command.Parameters.AddWithValue("$identity", identity);
        command.Parameters.AddWithValue("$version", ProviderHoldIndexPass.IndexVersion);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static SqliteConnection OpenCacheForAssertions(ProviderHoldIndexPass pass, SqliteOpenMode mode = SqliteOpenMode.ReadOnly)
    {
        var cache = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = pass.CachePath, Mode = mode, Pooling = false
        }.ConnectionString);
        cache.Open();
        return cache;
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task AwaitEventAsync(Task task, string eventName, CancellationToken token)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(30), token); }
        catch (TimeoutException ex) { throw new TimeoutException($"Timed out waiting for {eventName}.", ex); }
    }
}
