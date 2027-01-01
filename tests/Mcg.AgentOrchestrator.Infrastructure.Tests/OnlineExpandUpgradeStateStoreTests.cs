using System.Diagnostics;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the connection observer filters by state path and writer flow. Source checks only read the worktree.
[LiveTreeStructural]
public sealed class OnlineExpandUpgradeStateStoreTests
{
    private const string History = "SELECT MAX(migration_number), COUNT(*) FROM schema_migrations";
    private const string MinimumReader = "SELECT value FROM meta WHERE key = 'min_compatible_reader_version'";
    private static readonly TimeSpan SignalDeadline = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData(17, true, "Breaking")]
    [InlineData(15, true, "Breaking")]
    [InlineData(18, false, "Breaking")]
    public void SetupPlan_ReportsOnlyDeclaredPendingExpandStepsAsExpand(int recorded, bool wal, string classification)
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var workspace = fixture.Workspace;
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(workspace.OrchestratorDirectory, "state.db"), Pooling = false
        }.ToString()))
        {
            connection.Open();
            Assert.Equal(wal ? "wal" : "delete", Scalar(connection,
                wal ? "PRAGMA journal_mode=WAL" : "PRAGMA journal_mode=DELETE"));
            Execute(connection, """
                CREATE TABLE schema_migrations (migration_number INTEGER PRIMARY KEY);
                WITH RECURSIVE numbers(number) AS (
                    VALUES (1) UNION ALL SELECT number + 1 FROM numbers WHERE number < $recorded
                )
                INSERT INTO schema_migrations SELECT number FROM numbers;
                """, recorded);
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.True(CliConductorCommand.Run(["conductor", "setup", "--plan"], workspace, output: output, error: error) == 0,
            error.ToString());
        var line = Assert.Single(output.ToString().Split(Environment.NewLine),
            line => line.StartsWith("state-schema-compatibility", StringComparison.Ordinal));
        Assert.Equal($"state-schema-compatibility={classification}", line);
    }

    [Fact]
    public void SetupPlan_CurrentStateUsesIncumbentSupervisorGrammar()
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var workspace = fixture.Workspace;
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.True(CliConductorCommand.Run(["conductor", "setup", "--plan"], workspace,
            lockProbe: new ConductorStartSupport.FixedProbe(null), output: output, error: error) == 0, error.ToString());

        var lines = output.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var stateLine = Assert.Single(lines, line => line.StartsWith("state-migrations: ", StringComparison.Ordinal));
        Assert.Contains("; action current (", stateLine, StringComparison.Ordinal);
        Assert.DoesNotContain(lines, line => line.StartsWith("state-schema-compatibility", StringComparison.Ordinal));
        foreach (var line in lines)
        {
            if (line.StartsWith("repository: ", StringComparison.Ordinal) ||
                line.StartsWith("Forward migration requires exclusive conductor ownership: ", StringComparison.Ordinal))
                continue;
            Assert.Matches(@"^[\w-]+: recorded (missing|[0-9]+); required [0-9]+; action (refuse-newer|migrate|current) \(.+\)$", line);
        }
    }

    [Fact]
    public void Runtime18_ProbeAndPlanAcceptExpand19WithoutWriting()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        using var anchor = fixture.Open(); // Keep the WAL available for byte comparison.
        Assert.Equal((18L, 18L), ReadHistory(anchor));
        var readerFloor = Scalar(anchor, MinimumReader);
        Assert.Equal("18", readerFloor);
        ApplyExpand19(fixture.DatabasePath);
        Assert.Equal((19L, 19L), ReadHistory(anchor));
        Assert.Equal(readerFloor, Scalar(anchor, MinimumReader));

        var before = ReadBytes(fixture.DatabasePath);
        var walBefore = ReadBytes(fixture.DatabasePath + "-wal");
        Assert.NotEmpty(walBefore);

        Assert.True(StateDbMigrations.IsUpToDate(fixture.DatabasePath, 18));
        var plan = StateDbMigrations.Plan(fixture.DatabasePath, 18);
        Assert.Equal("current", plan.Action);
        Assert.Equal(18, plan.RecordedVersion);
        Assert.Equal(18, plan.RequiredVersion);

        Assert.Equal(before, ReadBytes(fixture.DatabasePath));
        Assert.Equal(walBefore, ReadBytes(fixture.DatabasePath + "-wal"));
        Assert.Equal((19L, 19L), ReadHistory(anchor));
        Assert.Equal(readerFloor, Scalar(anchor, MinimumReader));
    }

    [Fact]
    public async Task ExpandApply_AndOverlappingWorkerBuildInvocationWriteBothCommit()
    {
        using var fixture = new WorkerBuildRequestFixture();
        var store = new Stopwatch();
        var expandApply = new Stopwatch();
        try
        {
            await VerifyOverlappingCommits(fixture, store, expandApply);
        }
        catch (Exception failure)
        {
            var message = $"{failure.Message}{Environment.NewLine}storeElapsedMs={DescribeElapsed(store)}, " +
                $"expandApplyElapsedMs={DescribeElapsed(expandApply)}";
            if (failure is SqliteException sqlite)
            {
                message += $", attempts={sqlite.Data["Mcg.AttemptCount"]}, retryElapsedMs={sqlite.Data["Mcg.ElapsedMilliseconds"]}";
            }
            throw new Xunit.Sdk.XunitException(message, failure);
        }
    }

    private static string DescribeElapsed(Stopwatch timer)
    {
        if (timer.IsRunning) return $"{timer.ElapsedMilliseconds} (running)";
        return timer.ElapsedTicks == 0 ? "0 (not started)" : $"{timer.ElapsedMilliseconds} (completed)";
    }

    private static WorkerBuildInvocation CreateOverlapInvocation(WorkerBuildRequestFixture fixture)
    {
        var reference = fixture.Reference;
        using var process = Process.GetCurrentProcess();
        var identity = WorkerBuildRequestChannel.ReadIdentity(process);
        var host = new WorkerBuildProcess(process.Id, identity.StartedAt, identity.ImagePath);
        var admission = Assert.IsType<TaskIntentAdmissionReference>(reference.Admission);
        return new WorkerBuildInvocation("expand-overlap", "request", reference.GoalId,
            reference.TaskId, reference.DispatchAt, reference.DispatchId, fixture.RepositoryRoot, "fixture-digest",
            "fixture-scope", [WorkerBuildRequestFixture.Project], "Debug", reference.DispatchAt.AddMinutes(5),
            host, host, admission.StorePath, admission.Version, 1, [new(WorkerBuildPhase.Requested, reference.DispatchAt)]);
    }

    private static async Task VerifyOverlappingCommits(
        WorkerBuildRequestFixture fixture, Stopwatch store, Stopwatch expandApply)
    {
        var reference = fixture.Reference;
        var invocation = CreateOverlapInvocation(fixture);
        var migrationLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFlow = new AsyncLocal<bool>();
        var writerConnections = 0;

        void ObserveWriterConnection(SqliteConnection connection, string path)
        {
            // Store loads the current task first and opens a second connection for the CAS write.
            if (!writerFlow.Value || path != fixture.StatePath || ++writerConnections != 2) return;
            try
            {
                var timeout = Assert.IsType<long>(Scalar(connection, "PRAGMA busy_timeout"));
                Assert.True(timeout > 0);
                var handle = connection.Handle!;
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_busy_timeout(handle, 0));
                try
                {
                    // Probe the lock without waiting, then give Store the full signal deadline.
                    var result = raw.sqlite3_exec(handle, "BEGIN IMMEDIATE");
                    if (result == raw.SQLITE_OK) raw.sqlite3_exec(handle, "ROLLBACK");
                    Assert.Equal(raw.SQLITE_BUSY, result);
                }
                finally
                {
                    Assert.Equal(raw.SQLITE_OK, raw.sqlite3_busy_timeout(handle, checked((int)SignalDeadline.TotalMilliseconds)));
                }
                writerContended.SetResult();
            }
            catch (Exception failure)
            {
                writerContended.TrySetException(failure);
            }
        }

        StateDbConnectionFactory.ConnectionOpenedForDiagnostics += ObserveWriterConnection;
        try
        {
            expandApply.Start();
            var migration = Task.Run(() =>
            {
                try
                {
                    ApplyExpand19(fixture.StatePath, connection =>
                    {
                        Assert.Equal(0, raw.sqlite3_get_autocommit(connection.Handle!));
                        migrationLocked.SetResult();
                        writerContended.Task.WaitAsync(SignalDeadline).GetAwaiter().GetResult();
                    });
                }
                finally
                {
                    expandApply.Stop();
                }
            });
            var writer = Task.Run(async () =>
            {
                await migrationLocked.Task.WaitAsync(SignalDeadline);
                writerFlow.Value = true;
                store.Start();
                try
                {
                    return fixture.Operations.Store(invocation, expectedVersion: null);
                }
                catch (Exception failure)
                {
                    writerContended.TrySetException(failure);
                    throw;
                }
                finally
                {
                    store.Stop();
                }
            });
            await Task.WhenAll(migration, writer);
            Assert.Equal(invocation.Id, (await writer).Id);
        }
        finally
        {
            StateDbConnectionFactory.ConnectionOpenedForDiagnostics -= ObserveWriterConnection;
        }

        using var read = StateDbConnectionFactory.Open(fixture.StatePath, StateDbConnectionProfile.MigrationProbeRead);
        Assert.Equal((19L, 19L), ReadHistory(read));
        Assert.Equal(1L, Scalar(read,
            "SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name='test_expand_18_goal_version'"));
        var reloaded = Assert.Single(fixture.Operations.Load(reference.GoalId)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.True(reloaded.SameOrigin(invocation));
        Assert.Equal(invocation.Version, reloaded.Version);
        Assert.Equal(WorkerBuildPhase.Requested, reloaded.Phase);
    }

    [Fact]
    public async Task ExpandApply_HeldLockWithoutWriterBusyWaitRejectsStoreWithBusy()
    {
        using var fixture = new WorkerBuildRequestFixture();
        var invocation = CreateOverlapInvocation(fixture);
        var migrationLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFlow = new AsyncLocal<bool>();
        var writerConnections = 0;
        var busyWaitResults = new List<int>();

        void DisableWriterBusyWait(SqliteConnection connection, string path)
        {
            // Skip the initial read and disable waiting on every CAS attempt, including retries.
            if (!writerFlow.Value || path != fixture.StatePath || ++writerConnections < 2) return;
            busyWaitResults.Add(raw.sqlite3_busy_timeout(connection.Handle!, 0));
            connection.DefaultTimeout = 1; // Bound the provider's own command retries per attempt.
        }

        StateDbConnectionFactory.ConnectionOpenedForDiagnostics += DisableWriterBusyWait;
        try
        {
            var migration = Task.Run(() => ApplyExpand19(fixture.StatePath, connection =>
            {
                Assert.Equal(0, raw.sqlite3_get_autocommit(connection.Handle!));
                migrationLocked.SetResult();
                writerFinished.Task.WaitAsync(SignalDeadline).GetAwaiter().GetResult();
            }));
            try
            {
                await migrationLocked.Task.WaitAsync(SignalDeadline);
                writerFlow.Value = true;
                var failure = Assert.Throws<SqliteException>(() => fixture.Operations.Store(invocation, expectedVersion: null));
                Assert.Equal(5, failure.SqliteErrorCode);
                Assert.NotEmpty(busyWaitResults);
                Assert.All(busyWaitResults, result => Assert.Equal(raw.SQLITE_OK, result));
            }
            finally
            {
                writerFlow.Value = false;
                writerFinished.TrySetResult();
                await migration;
            }
        }
        finally
        {
            StateDbConnectionFactory.ConnectionOpenedForDiagnostics -= DisableWriterBusyWait;
        }

        using var read = StateDbConnectionFactory.Open(fixture.StatePath, StateDbConnectionProfile.MigrationProbeRead);
        Assert.Equal((19L, 19L), ReadHistory(read));
    }

    private static void ApplyExpand19(string path, Action<SqliteConnection>? afterApply = null) =>
        StateDbMigrations.EnsureUpToDate(path, statementObserver: null, telemetryOptions: null,
            additionalSteps: [new(19, "test-expand-19", StateSchemaCompatibility.Expand, connection =>
            {
                Execute(connection, "CREATE INDEX test_expand_18_goal_version ON goals(version)");
                afterApply?.Invoke(connection);
            })]);

    private static (long Maximum, long Count) ReadHistory(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = History;
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static byte[] ReadBytes(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, string sql, int? recorded = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (recorded is { } version) command.Parameters.AddWithValue("$recorded", version);
        command.ExecuteNonQuery();
    }

    private const string App = "src/Mcg.AgentOrchestrator.App/";
    private const string Execution = "src/Mcg.AgentOrchestrator.Execution/";

    // This inventory checks the in-repo worker entry points and named implementation files.
    // Transitive callees outside the inventory and the out-of-repo wt tools are unchecked.
    private static readonly (string EntryPoint, string[] Files)[] WorkerEntryPoints =
    [
        ("dispatch-host (__dispatch-run), including the enrolled build-service factory in Program.cs",
            [Execution + "Processes/DispatchProcessHost.cs", Execution + "Processes/WorkerBuildRequestChannel.cs"]),
        ("worker-build-request",
            [App + "Cli/CliWorkerHelperCommands.cs", Execution + "Processes/WorkerBuildRequestClient.cs"]),
        ("submit-worker-result",
            [App + "Cli/CliWorkerHelperCommands.cs", Execution + "Workers/WorkerResultSubmission.cs"]),
        ("wt tools (out of repo, unchecked)", [])
    ];

    private static readonly Regex WriterSites = new(
        @"\b(?:SqliteOrchestratorStateRepository|SqliteConnection)\b|" +
        @"\b(?:StateDbConnectionProfile|SqliteOpenMode)\s*\.\s*ReadWrite(?:Create)?\b|" +
        @"\b(?:EnsureUpToDate|TransactGoalStateAsync|SaveAsync|ExecuteNonQuery(?:Async)?)\s*(?=\()|" +
        @"\.\s*(?:Observe|TryClaimAttempt|CompleteAttempt|TryMarkBlockerEmitted|TryMarkEscalationEmitted)\b" +
        @"\s*(?=\()|" +
        @"\.\s*Store\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex BuildInvocationOperationsReferences = new(
        @"\bWorkerBuildInvocationOperations\b", RegexOptions.CultureInvariant);

    private static readonly Regex TickReplayReferences = new(
        @"\b(?:ApplyWorkerBuildJournals|WorkerBuildInvocationJournalApplier)\b", RegexOptions.CultureInvariant);

    [Fact]
    public void WorkerEntryPoints_HaveNoStateWriters()
    {
        var root = WorkerBuildRequestFixture.FindRepository();
        string Read(string file) => File.ReadAllText(Path.Combine(root, file));

        var program = Read(App + "Program.cs");
        Assert.Equal("__dispatch-run", DispatchProcessHost.SubcommandName);
        AssertEntryPoint(program, "args[0] == DispatchProcessHost.SubcommandName",
            "return DispatchProcessHost.Run(args[1], reference => new WorkerBuildRequestHost(reference, " +
            "buildLedger: BuildReceiptLedger.Default), DispatchJobExecutionQos.Start, GitPathQuery.QueryCommonDirectory);");
        AssertEntryPoint(program, "args[0].Equals(\"worker-build-request\"",
            "return CliWorkerHelperCommands.RequestBuild(args, Environment.CurrentDirectory, Console.Out, Console.Error);");
        AssertEntryPoint(program, "args[0].Equals(\"submit-worker-result\"",
            "return CliWorkerHelperCommands.SubmitResult(args, Console.Out, Console.Error);");

        foreach (var (entryPoint, files) in WorkerEntryPoints)
        foreach (var file in files)
        {
            var hits = FindUnenrolledWriterSites(Read(file));
            Assert.True(hits.Length == 0, $"{entryPoint} in {file} introduces state writer sites: {string.Join(", ", hits)}");
        }

        var host = Read(App + "Orchestration/WorkerBuildRequestHost.cs");
        Assert.Empty(FindWriterSites(host));
        Assert.DoesNotMatch(TickReplayReferences, host);
        Assert.Contains("_operations = new(reference.StatePath, reference.ExecutionDirectory);", host, StringComparison.Ordinal);
        Assert.Empty(FindUnenrolledWriterSites(Read(App + "Orchestration/WorkerBuildInvocationJournal.cs")));

        var operations = Read(App + "Orchestration/WorkerBuildInvocationOperations.cs");
        Assert.Equal(new[]
        {
            "SqliteOrchestratorStateRepository",
            "TransactGoalStateAsync", "TransactGoalStateAsync"
        }, FindWriterSites(operations));
        Assert.Contains("SqliteOrchestratorStateRepository _repository = new(statePath);", operations, StringComparison.Ordinal);
        Assert.Contains("Store(WorkerBuildInvocation next, int? expectedVersion) => _repository .TransactGoalStateAsync(",
            NormalizeWhitespace(operations), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("new SqliteOrchestratorStateRepository(path)", "SqliteOrchestratorStateRepository")]
    [InlineData("Open(path, StateDbConnectionProfile . ReadWrite)", "StateDbConnectionProfile.ReadWrite")]
    [InlineData("repository.TransactGoalStateAsync(goalId, mutate)", "TransactGoalStateAsync")]
    [InlineData("_operations.Store(invocation, null)", ".Store")]
    [InlineData("new WorkerBuildInvocationOperations(statePath, executionDirectory).Store(invocation, null)",
        ".Store, WorkerBuildInvocationOperations")]
    [InlineData("WorkerBuildInvocationOperations operations = new(statePath, executionDirectory);",
        "WorkerBuildInvocationOperations")]
    [InlineData("var store = operations.Store;", ".Store")]
    [InlineData("remediation.Observe(stateKey, goalId, kind, evidence, remedy)", ".Observe")]
    [InlineData("remediation.TryClaimAttempt(key, attempt, owner)", ".TryClaimAttempt")]
    [InlineData("remediation.CompleteAttempt(key, owner, status, output)", ".CompleteAttempt")]
    [InlineData("remediation.TryMarkBlockerEmitted(key)", ".TryMarkBlockerEmitted")]
    [InlineData("remediation.TryMarkEscalationEmitted(key)", ".TryMarkEscalationEmitted")]
    [InlineData("operations.ApplyWorkerBuildJournals(goalId, taskId)", "ApplyWorkerBuildJournals")]
    public void WriterInventory_DetectsAnAddedWriteSite(string source, string expected)
    {
        Assert.Equal(expected, string.Join(", ", FindUnenrolledWriterSites(source)));
    }

    private static string[] FindUnenrolledWriterSites(string source) =>
        FindWriterSites(source).Concat(BuildInvocationOperationsReferences.Matches(source).Select(match => match.Value))
            .Concat(TickReplayReferences.Matches(source).Select(match => match.Value))
            .ToArray();

    private static string[] FindWriterSites(string source) =>
        WriterSites.Matches(source).Select(match => Regex.Replace(match.Value, @"\s+", ""))
            .Order(StringComparer.Ordinal).ToArray();

    private static void AssertEntryPoint(string source, string selector, string expectedBody)
    {
        var start = source.IndexOf(selector, StringComparison.Ordinal);
        var workspace = source.IndexOf("WorkspaceInvocationBinding.Parse", StringComparison.Ordinal);
        Assert.True(start >= 0 && workspace > start, $"{selector} must return before workspace binding.");
        var block = Regex.Match(source[start..workspace], @"(?ms)^\{\s*(?<body>.*?)^\}");
        Assert.True(block.Success, $"Could not locate the entry point body for {selector}.");
        Assert.Equal(expectedBody, NormalizeWhitespace(block.Groups["body"].Value));
    }

    private static string NormalizeWhitespace(string source) => Regex.Replace(source.Trim(), @"\s+", " ");
}
