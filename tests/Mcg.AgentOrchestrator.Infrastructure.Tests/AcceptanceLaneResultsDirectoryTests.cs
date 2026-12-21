using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: each test owns a unique temp directory.
public sealed class AcceptanceLaneResultsDirectoryTests
{
    [Theory]
    [InlineData("--results-directory")]
    [InlineData("--RESULTS-DIRECTORY")]
    public void Flag_returns_the_following_directory_unchanged(string flag)
    {
        InTempDirectory(_ =>
        {
            Assert.Equal(@"C:\r", AcceptanceLaneResultsDirectory.FromArguments(
                ["dotnet", "test", flag, @"C:\r", "--logger", "x"]));
            Assert.Equal(" directory ", AcceptanceLaneResultsDirectory.FromArguments([flag, " directory "]));
        });
    }

    [Fact]
    public void Missing_flag_or_value_returns_null()
    {
        InTempDirectory(_ =>
        {
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["dotnet", "test"]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["dotnet", "test", "--results-directory"]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["--results-directory", ""]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["--results-directory", " \t "]));
        });
    }

    [Fact]
    public void Only_the_first_flag_is_used_even_when_its_value_is_blank()
    {
        InTempDirectory(directory =>
        {
            Assert.Equal(directory, AcceptanceLaneResultsDirectory.FromArguments(
                ["--results-directory", directory, "--results-directory", "other"]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(
                ["--results-directory", " ", "--results-directory", directory]));
        });
    }

    [Fact]
    public void Probe_creation_requires_a_results_directory()
    {
        InTempDirectory(directory =>
        {
            Assert.Null(AcceptanceLaneResultsDirectory.ProbeFor(["dotnet", "test"]));
            Assert.Null(AcceptanceLaneResultsDirectory.ProbeFor(["--results-directory"]));
            Assert.Null(AcceptanceLaneResultsDirectory.ProbeFor(["--results-directory", " "]));
            var probe = Assert.IsType<TrxStreamProgressProbe>(AcceptanceLaneResultsDirectory.ProbeFor(
                ["dotnet", "test", "--results-directory", directory]));
            Assert.Null(probe.Sample());
            var path = Path.Combine(directory, "trx-stream-1.bin");
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc));
            Assert.NotNull(probe.Sample());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Foreign_holder_is_recorded_and_sweep_deletes_or_escalates(bool releaseBeforeSweep)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        await InTempDirectoryAsync(async directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var heldPath = Path.Combine(Path.GetDirectoryName(invocationTrx)!, "trx-stream-held.bin");
            File.WriteAllBytes(heldPath, [1]);
            var unheldPath = Path.Combine(Path.GetDirectoryName(invocationTrx)!, "trx-stream-unheld.bin");
            File.WriteAllBytes(unheldPath, [2]);
            var databasePath = Path.Combine(directory, "cleanup.db");
            var ledger = new AcceptanceStreamCleanupLedger(databasePath);
            var token = Guid.NewGuid().ToString("N");
            var readyName = $"Local\\stream-ready-{token}";
            var releaseName = $"Local\\stream-release-{token}";
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
            using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
            using var holder = StartStreamHolder(heldPath, readyName, releaseName);
            await WaitForStreamHolderAsync(holder, ready, "foreign holder");
            using var holderProcess = Process.GetProcessById(holder.Id);
            var holderIdentity = $"{holder.Id}:{holderProcess.ProcessName}";
            var now = new FixedTimeProvider();

            AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx, ledger, now, _ => true);

            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            Assert.True(File.Exists(heldPath));
            Assert.False(File.Exists(unheldPath));
            var pending = ReadLedgerRow(databasePath);
            Assert.Equal(heldPath, pending.Path);
            Assert.Equal("Pending", pending.State);
            Assert.Contains(holderIdentity, pending.Holders.Split(','));
            Assert.False(string.IsNullOrWhiteSpace(pending.Reason));

            // Reopen from disk as the conductor does, then exercise both sides of the deadline.
            var sweep = new AcceptanceStreamCleanupLedger(databasePath);
            var deadline = now.GetUtcNow() + AcceptanceStreamCleanupLedger.RetryWindow;
            sweep.Sweep(deadline.AddTicks(-1));
            Assert.Equal("Pending", ReadLedgerRow(databasePath).State);
            if (releaseBeforeSweep)
            {
                release.Set();
                await TestHangGuard.WaitAsync(holder.WaitForExitAsync(CancellationToken.None), "foreign holder exit");
                sweep.Sweep(deadline.AddTicks(-1));
                Assert.False(File.Exists(heldPath));
                Assert.Equal("Deleted", ReadLedgerRow(databasePath).State);
            }
            else
            {
                sweep.Sweep(deadline);
                Assert.True(File.Exists(heldPath));
                var escalated = ReadLedgerRow(databasePath);
                Assert.Equal("Escalated", escalated.State);
                Assert.Contains(holderIdentity, escalated.Holders.Split(','));

                release.Set();
                await TestHangGuard.WaitAsync(holder.WaitForExitAsync(CancellationToken.None), "escalated holder exit");
                sweep.Sweep(deadline.AddDays(1));
                Assert.Equal("Escalated", ReadLedgerRow(databasePath).State);
            }
        });
    }

    [Fact]
    public void CompleteInvocation_returns_the_held_stream_and_publishes_the_trx()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var heldPath = Path.Combine(Path.GetDirectoryName(invocationTrx)!, "trx-stream-held.bin");
            File.WriteAllBytes(heldPath, [1]);
            using var heldStream = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var ledger = new AcceptanceStreamCleanupLedger(Path.Combine(directory, "cleanup.db"));

            var retained = Assert.Single(AcceptanceLaneResultsDirectory.CompleteInvocation(
                invocationTrx, canonicalTrx, ledger, TimeProvider.System, _ => true));

            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            Assert.True(File.Exists(heldPath));
            Assert.Equal(heldPath, retained.Path);
            Assert.False(string.IsNullOrWhiteSpace(retained.Reason));
        });
    }

    [Fact]
    public void CompleteInvocation_removes_all_unheld_streams_and_publishes_the_trx()
    {
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var invocationDirectory = Path.GetDirectoryName(invocationTrx)!;
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-1.bin"), [1]);
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-2.bin"), [2]);
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-3.bin"), [3]);

            var databasePath = Path.Combine(directory, "cleanup.db");
            var retained = AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx,
                new AcceptanceStreamCleanupLedger(databasePath), TimeProvider.System, _ => true);

            Assert.Empty(retained);
            Assert.False(File.Exists(databasePath));
            Assert.Empty(Directory.EnumerateFiles(invocationDirectory, "trx-stream-*.bin"));
            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
        });
    }

    [Fact]
    public void CompleteInvocation_deletes_a_stream_released_during_retry()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var invocationDirectory = Path.GetDirectoryName(invocationTrx)!;
            var releasedPath = Path.Combine(invocationDirectory, "trx-stream-released.bin");
            var heldPath = Path.Combine(invocationDirectory, "trx-stream-held.bin");
            File.WriteAllBytes(releasedPath, [1]);
            File.WriteAllBytes(heldPath, [2]);
            using var releasedStream = File.Open(releasedPath, FileMode.Open, FileAccess.Read, FileShare.None);
            using var heldStream = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var ledger = new AcceptanceStreamCleanupLedger(Path.Combine(directory, "cleanup.db"));
            var heldRetries = new List<int>();
            var releasedRetries = new List<int>();

            var retained = AcceptanceLaneResultsDirectory.CompleteInvocation(
                invocationTrx, canonicalTrx, ledger, TimeProvider.System, _ => true, (path, attempt) =>
                {
                    if (path == releasedPath)
                    {
                        releasedRetries.Add(attempt);
                        releasedStream.Dispose();
                    }
                    else
                    {
                        Assert.Equal(heldPath, path);
                        heldRetries.Add(attempt);
                    }
                });

            Assert.Equal(new[] { 1 }, releasedRetries);
            Assert.Equal(new[] { 1, 2, 3 }, heldRetries);
            Assert.False(File.Exists(releasedPath));
            Assert.True(File.Exists(heldPath));
            var retainedFile = Assert.Single(retained);
            Assert.Equal(heldPath, retainedFile.Path);
            Assert.False(string.IsNullOrWhiteSpace(retainedFile.Reason));
            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
        });
    }

    [Fact]
    public void CompleteInvocation_retains_a_read_only_stream_without_retrying()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows read-only file deletion rules.");
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var invocationDirectory = Path.GetDirectoryName(invocationTrx)!;
            var readOnlyPath = Path.Combine(invocationDirectory, "trx-stream-read-only.bin");
            var unheldPath = Path.Combine(invocationDirectory, "trx-stream-unheld.bin");
            File.WriteAllBytes(readOnlyPath, [1]);
            File.WriteAllBytes(unheldPath, [2]);
            var attributes = File.GetAttributes(readOnlyPath);
            File.SetAttributes(readOnlyPath, attributes | FileAttributes.ReadOnly);
            try
            {
                var ledger = new AcceptanceStreamCleanupLedger(Path.Combine(directory, "cleanup.db"));
                var failure = Assert.Throws<UnauthorizedAccessException>(() => File.Delete(readOnlyPath));
                var retained = Assert.Single(AcceptanceLaneResultsDirectory.CompleteInvocation(
                    invocationTrx, canonicalTrx, ledger, TimeProvider.System, _ => true,
                    (_, _) => Assert.Fail("Read-only deletion must not retry as a sharing violation.")));

                Assert.Equal(readOnlyPath, retained.Path);
                Assert.Equal(failure.Message, retained.Reason);
                Assert.True(File.Exists(readOnlyPath));
                Assert.False(File.Exists(unheldPath));
                Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            }
            finally
            {
                if (File.Exists(readOnlyPath))
                    File.SetAttributes(readOnlyPath, attributes);
            }
        });
    }

    [Fact]
    public async Task CompleteInvocation_waits_for_the_owned_descendant_after_the_lane_root_exits()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        await InTempDirectoryAsync(async directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var heldPath = Path.Combine(Path.GetDirectoryName(invocationTrx)!, "trx-stream-owned.bin");
            File.WriteAllBytes(heldPath, [1]);
            var databasePath = Path.Combine(directory, "cleanup.db");
            var token = Guid.NewGuid().ToString("N");
            var readyName = $"Local\\stream-ready-{token}";
            var releaseName = $"Local\\stream-release-{token}";
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
            using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
            using var lane = StartStreamHolder(heldPath, readyName, releaseName, asDescendant: true);
            await WaitForStreamHolderAsync(lane, ready, "owned descendant");
            await TestHangGuard.WaitAsync(lane.WaitForExitAsync(CancellationToken.None), "lane root exit");
            Assert.Equal(0, lane.ExitCode);
            Assert.False(lane.WaitForOwnedTreeExit(TimeSpan.Zero));

            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var complete = Task.Run(() => AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx,
                new AcceptanceStreamCleanupLedger(databasePath), TimeProvider.System, timeout =>
                {
                    Assert.Equal(TimeSpan.FromSeconds(5), timeout);
                    waiting.SetResult();
                    return lane.WaitForOwnedTreeExit(TimeSpan.FromMinutes(2));
                }));
            try
            {
                await TestHangGuard.WaitAsync(waiting.Task, "invocation entering the owned-tree exit wait");
                Assert.Equal("invocation TRX", File.ReadAllText(invocationTrx));
                Assert.True(File.Exists(heldPath));
            }
            finally
            {
                release.Set();
                await TestHangGuard.WaitAsync(complete, "invocation completion after descendant exit");
            }

            Assert.False(File.Exists(heldPath));
            Assert.False(File.Exists(databasePath));
            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
        });
    }

    [Fact]
    public void Unconfirmed_owned_exit_preserves_the_stream_through_escalation()
    {
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var path = Path.Combine(Path.GetDirectoryName(invocationTrx)!, "trx-stream-unconfirmed.bin");
            File.WriteAllBytes(path, [1]);
            var databasePath = Path.Combine(directory, "cleanup.db");
            var cleanup = new AcceptanceStreamCleanupLedger(databasePath);
            var now = new FixedTimeProvider();

            AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx, cleanup, now, _ => false);

            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            Assert.True(File.Exists(path));
            Assert.Equal("Pending", ReadLedgerRow(databasePath).State);
            var sweep = new AcceptanceStreamCleanupLedger(databasePath);
            var deadline = now.GetUtcNow() + AcceptanceStreamCleanupLedger.RetryWindow;
            sweep.Sweep(deadline.AddTicks(-1));
            Assert.True(File.Exists(path));
            Assert.Equal("Pending", ReadLedgerRow(databasePath).State);

            sweep.Sweep(deadline);
            Assert.True(File.Exists(path));
            var escalated = ReadLedgerRow(databasePath);
            Assert.Equal("Escalated", escalated.State);
            Assert.Equal(AcceptanceStreamCleanupLedger.UnconfirmedExitReason, escalated.Reason);
        });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CompleteInvocation_survives_failure_to_publish_a_held_stream(
        bool failCreatingDirectory, bool releaseBeforeDeadline)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var invocationDirectory = Path.GetDirectoryName(invocationTrx)!;
            var heldPath = Path.Combine(invocationDirectory, "trx-stream-held.bin");
            var unheldPath = Path.Combine(invocationDirectory, "trx-stream-unheld.bin");
            File.WriteAllBytes(heldPath, [1]);
            File.WriteAllBytes(unheldPath, [2]);
            using var heldStream = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);
            const string databaseName = "acceptance-stream-cleanup.db";
            var invalidStore = Path.Combine(directory, failCreatingDirectory ? "invalid-store" : databaseName);
            File.WriteAllText(invalidStore, new string('x', 1024));
            var fallbackPath = Path.Combine(directory, "acceptance-stream-cleanup-fallback", databaseName);
            var storage = new DotnetBuildStorageRoot(directory);
            AcceptanceStreamCleanupLedger OpenLedger() => failCreatingDirectory
                ? new(Path.Combine(invalidStore, databaseName), fallbackPath)
                : AcceptanceStreamCleanupLedger.ForStorage(storage);
            var now = new FixedTimeProvider();

            AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx, OpenLedger(), now, _ => true);

            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            Assert.True(File.Exists(heldPath));
            Assert.False(File.Exists(unheldPath));
            var pending = ReadLedgerRow(fallbackPath);
            Assert.Equal(heldPath, pending.Path);
            Assert.Equal("Pending", pending.State);
            Assert.False(string.IsNullOrWhiteSpace(pending.Reason));
            Assert.Contains($"{Environment.ProcessId}:", pending.Holders);

            // Only the fallback is usable. Reopen the ledger as the conductor does.
            var sweep = OpenLedger();
            var deadline = now.GetUtcNow() + AcceptanceStreamCleanupLedger.RetryWindow;
            sweep.Sweep(deadline.AddTicks(-1));
            Assert.Equal("Pending", ReadLedgerRow(fallbackPath).State);
            if (releaseBeforeDeadline)
            {
                heldStream.Dispose();
                sweep.Sweep(deadline.AddTicks(-1));
                Assert.False(File.Exists(heldPath));
                Assert.Equal("Deleted", ReadLedgerRow(fallbackPath).State);
            }
            else
            {
                sweep.Sweep(deadline);
                Assert.True(File.Exists(heldPath));
                var escalated = ReadLedgerRow(fallbackPath);
                Assert.Equal("Escalated", escalated.State);
                Assert.Contains($"{Environment.ProcessId}:", escalated.Holders);
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sweep_resolves_a_stream_after_both_build_root_writes_fail(bool releaseBeforeDeadline)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        InTempDirectory(directory =>
        {
            var (invocationTrx, canonicalTrx) = PrepareInvocation(directory);
            var heldPath = Path.Combine(Path.GetDirectoryName(invocationTrx)!, "trx-stream-held.bin");
            File.WriteAllBytes(heldPath, [1]);
            using var heldStream = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var buildRoot = Path.Combine(directory, "build");
            File.WriteAllText(buildRoot, "blocks creation of both build-root stores");
            var recoveryPath = Path.Combine(directory, "recovery", "acceptance-stream-cleanup.db");
            AcceptanceStreamCleanupLedger OpenLedger() =>
                new(Path.Combine(buildRoot, "acceptance-stream-cleanup.db"), recoveryDatabasePath: recoveryPath);
            var now = new FixedTimeProvider();

            AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx, OpenLedger(), now, _ => true);

            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            Assert.True(File.Exists(heldPath));
            var pending = ReadLedgerRow(recoveryPath);
            Assert.Equal(heldPath, pending.Path);
            Assert.Equal("Pending", pending.State);
            Assert.False(string.IsNullOrWhiteSpace(pending.Reason));
            Assert.Contains($"{Environment.ProcessId}:", pending.Holders);

            File.Delete(buildRoot);
            Directory.CreateDirectory(buildRoot);
            var sweep = OpenLedger();
            var deadline = now.GetUtcNow() + AcceptanceStreamCleanupLedger.RetryWindow;
            sweep.Sweep(deadline.AddTicks(-1));
            Assert.Equal("Pending", ReadLedgerRow(recoveryPath).State);

            if (releaseBeforeDeadline)
            {
                heldStream.Dispose();
                sweep.Sweep(deadline.AddTicks(-1));
                Assert.False(File.Exists(heldPath));
                Assert.Equal("Deleted", ReadLedgerRow(recoveryPath).State);
            }
            else
            {
                sweep.Sweep(deadline);
                Assert.True(File.Exists(heldPath));
                var escalated = ReadLedgerRow(recoveryPath);
                Assert.Equal("Escalated", escalated.State);
                Assert.Contains($"{Environment.ProcessId}:", escalated.Holders);
            }
        });
    }

    [Fact]
    public void Sweep_preserves_a_legacy_pending_stream_without_exit_evidence()
    {
        InTempDirectory(directory =>
        {
            var path = Path.Combine(directory, "trx-stream-legacy.bin");
            File.WriteAllBytes(path, [1]);
            var databasePath = Path.Combine(directory, "cleanup.db");
            var now = new FixedTimeProvider().GetUtcNow();
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Pooling = false
            }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE stream_cleanup (
                        path TEXT PRIMARY KEY NOT NULL,
                        state TEXT NOT NULL,
                        deadline_utc_ticks INTEGER NOT NULL,
                        reason TEXT NOT NULL,
                        holders TEXT NOT NULL
                    );
                    INSERT INTO stream_cleanup VALUES ($path, 'Pending', $deadline, 'Sharing violation', 'none');
                    """;
                command.Parameters.AddWithValue("$path", path);
                command.Parameters.AddWithValue("$deadline", now.UtcTicks);
                command.ExecuteNonQuery();
            }

            new AcceptanceStreamCleanupLedger(databasePath).Sweep(now);

            Assert.True(File.Exists(path));
            Assert.Equal("Escalated", ReadLedgerRow(databasePath).State);
        });
    }

    private static RegisteredOwnedProcess StartStreamHolder(
        string streamPath, string readyName, string releaseName, bool asDescendant = false)
    {
        var probeAssembly = typeof(HandleListProbe).Assembly.Location;
        var startInfo = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[]
        {
            probeAssembly, "--handle-list-probe",
            asDescendant ? "spawn-stream-holder" : "hold-stream", streamPath, readyName, releaseName
        })
            startInfo.ArgumentList.Add(argument);
        return WorkerProcessJobs.StartRegisteredOwnedOrThrow(startInfo, "acceptance-stream-cleanup-test",
            containDescendants: true);
    }

    private static async Task WaitForStreamHolderAsync(RegisteredOwnedProcess process, EventWaitHandle ready, string role)
    {
        using var cancellation = new CancellationTokenSource();
        try
        {
            var readyTask = AssemblyTempRedirectTests.WaitForSignalAsync(ready, cancellation.Token);
            var exitTask = process.WaitForExitAsync(cancellation.Token);
            var first = await TestHangGuard.WaitAsync(Task.WhenAny(readyTask, exitTask), $"{role} readiness or root exit");
            if (first == exitTask)
            {
                await exitTask;
                Assert.Equal(0, process.ExitCode);
            }
            await TestHangGuard.WaitAsync(readyTask, $"{role} stream readiness");
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    private static (string Path, string State, string Reason, string Holders) ReadLedgerRow(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, state, reason, holders FROM stream_cleanup";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        var row = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
        Assert.False(reader.Read());
        return row;
    }

    private static (string InvocationTrx, string CanonicalTrx) PrepareInvocation(string directory)
    {
        var canonical = Path.Combine(directory, "lane.trx");
        var invocation = AcceptanceLaneResultsDirectory.InvocationTrxPath(canonical);
        Directory.CreateDirectory(Path.GetDirectoryName(invocation)!);
        File.WriteAllText(invocation, "invocation TRX");
        return (invocation, canonical);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
    }

    private static async Task InTempDirectoryAsync(Func<string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lane-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try { await test(directory); }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void InTempDirectory(Action<string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lane-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try { test(directory); }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
