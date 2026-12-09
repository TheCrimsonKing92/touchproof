using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class DriverUsageCommandTests
{
    [Fact]
    public async Task RegisterAndCollect_WriteThroughWorkspaceIntentsAndReportAllocatedUsage()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var readOnly = SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath);
        var coordinator = new OperatorIntentCoordinator(store)
        {
            DriverUsage = new(new(workspace.DriverUsageStorePath), _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        };
        var kernel = new AgentOrchestratorKernel();
        var source = Path.Combine(workspace.RootDirectory, "source.jsonl");
        File.WriteAllText(source, """{"type":"assistant","sessionId":"source","isSidechain":false,"timestamp":"2026-11-26T12:00:00.000Z","message":{"model":"alias","id":"m1","usage":{"input_tokens":10,"cache_read_input_tokens":2,"cache_creation_input_tokens":3,"output_tokens":4}}}""");
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] register = ["driver-usage", "register", "--context", "ctx", "--driver-session", "driver", "--surface", "claude-code",
            "--source-session", "source", "--source-file", source, "--from", "2026-11-26T12:00:00Z", "--to", "2026-11-26T12:00:00.001Z"];
        Assert.Equal(0, CliDriverUsageCommand.Run(register, workspace, output, error));
        Assert.Empty(readOnly.ListAssociations());
        var pending = Assert.Single(await store.ListForGoalAsync(OperatorIntentScopes.Workspace));
        Assert.Equal(OperatorIntentVerbs.DriverSessionRegister, pending.Verb);
        Assert.Equal("driver", pending.DriverSessionId);
        coordinator.ExecuteWorkspacePending(kernel);
        Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(pending.Id))?.Status);
        Assert.Equal("source", readOnly.ListAssociations()[pending.Id].SourceSessionId);

        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "collect", "--association", pending.Id], workspace, output, error));
        Assert.Null(readOnly.ReadCollection(pending.Id));
        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "collect", "--association", pending.Id, "--apply"], workspace, output, error));
        Assert.Null(readOnly.ReadCollection(pending.Id));
        coordinator.ExecuteWorkspacePending(kernel);
        Assert.Single(Assert.IsType<DriverUsageCollection>(readOnly.ReadCollection(pending.Id)).Observations);

        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        const string goal = "accepted";
        var eventFile = Path.Combine(workspace.GoalLifecycleEventsDirectory, goal + ".jsonl");
        File.WriteAllLines(eventFile,
        [
            """{"eventType":"AcceptanceResult","goalId":"accepted","timestamp":"2026-11-26T12:00:00Z"}""",
            """{"eventType":"GoalLanded","goalId":"accepted","timestamp":"2026-11-26T12:00:00Z","admissionCandidateSha":"abc123"}""",
            """{"eventType":"GoalLanded","goalId":"accepted","timestamp":"2026-11-26T12:00:00Z","admissionCandidateSha":"abc123"}"""
        ]);
        var submitted = new DateTimeOffset(2026, 11, 26, 11, 59, 59, TimeSpan.Zero);
        await store.EnqueueAsync(new("link", "link", OperatorIntentVerbs.GoalNote, goal, null, "{}", [], "operator", "cli",
            "local-process", submitted, DriverSessionId: "driver"));
        Assert.Equal("link", (await store.ClaimNextAsync(goal, "test-owner"))?.Id);
        await store.CompleteAsync("link", "test-owner", OperatorIntentStatus.Applied, "applied", submitted);
        var report = new[] { "driver-usage", "report", "--context", "ctx", "--from", "2026-11-26T12:00:00Z", "--to", "2026-11-26T12:00:00.001Z" };
        Assert.Equal(0, CliDriverUsageCommand.Run(report, workspace, output, error));
        Assert.Equal("", error.ToString());
        Assert.Contains("Direct coverage Complete", output.ToString());
        Assert.Contains("combined=19", output.ToString());
        Assert.Contains("Delegated coverage: not included", output.ToString());
        Assert.Contains("Workspace events in interval: 1 observed", output.ToString());
        Assert.Contains("commit=abc123 linked driver", output.ToString());
        Assert.Contains("Accepted landings linked to the report's sessions: 1", output.ToString());

        var conflictingRegistration = readOnly.ListAssociations()[pending.Id] with { Context = "other-context" };
        var usageStore = new SqliteDriverUsageStore(workspace.DriverUsageStorePath);
        Assert.True(usageStore.Register("overlap", conflictingRegistration));
        output.GetStringBuilder().Clear();
        Assert.Equal(0, CliDriverUsageCommand.Run(report, workspace, output, error));
        Assert.Contains("source session has overlapping registrations", output.ToString());
        Assert.DoesNotContain("combined=19", output.ToString());
        Assert.Contains("Accepted landings linked to the report's sessions: 1", output.ToString());

        Assert.True(usageStore.Register("label-collision", conflictingRegistration with { Context = "different-source-context",
            SourceSessionId = "different-source", SourcePath = Path.Combine(workspace.RootDirectory, "different-source.jsonl") }));
        report[3] = "different-source-context";
        output.GetStringBuilder().Clear();
        Assert.Equal(0, CliDriverUsageCommand.Run(report, workspace, output, error));
        Assert.Contains("driver / ClaudeCode / different-source (label-collision)", output.ToString());
        Assert.Contains("commit=abc123 unlinked (attribution uncertain) ambiguous labels (multiple source sessions): driver", output.ToString());
        Assert.Contains("Accepted landings linked to the report's sessions: 0. Workspace events in interval: 1 observed.", output.ToString());
    }

    [Fact]
    public void Report_PreservesTokensAcrossRegisteredSourceSessionSwitch()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var store = new SqliteDriverUsageStore(workspace.DriverUsageStorePath);
        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var first = new DriverSessionAssociation("ctx", "driver-one", DriverSurface.ClaudeCode, "source-one",
            Path.Combine(workspace.RootDirectory, "first.jsonl"), null, new(start, start.AddSeconds(1)), null);
        var second = first with { DriverSessionId = "driver-two", SourceSessionId = "source-two",
            SourcePath = Path.Combine(workspace.RootDirectory, "second.jsonl"), Interval = new(start.AddSeconds(1), start.AddSeconds(2)) };
        RegisterCollectedSession("first", first, "alias-one", 10);
        RegisterCollectedSession("second", second, "alias-two", 20);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "report", "--context", "ctx", "--from", "2026-11-26T12:00:00Z",
            "--to", "2026-11-26T12:00:02Z"], workspace, output, error));
        Assert.Empty(error.ToString());
        Assert.Contains("Direct coverage Complete", output.ToString());
        var sessionLines = output.ToString().Split(Environment.NewLine).Where(line =>
            line.StartsWith("driver-", StringComparison.Ordinal) || line.Contains("source-precision=", StringComparison.Ordinal));
        Assert.Collection(sessionLines,
            line => Assert.Equal("driver-one / ClaudeCode / source-one (first)", line),
            line => Assert.Contains("model=alias-one source-precision=00:00:01 input=10 ", line),
            line => Assert.Equal("driver-two / ClaudeCode / source-two (second)", line),
            line => Assert.Contains("model=alias-two source-precision=00:00:01 input=20 ", line));

        void RegisterCollectedSession(string id, DriverSessionAssociation association, string model, long input)
        {
            Assert.True(store.Register(id, association));
            Assert.True(store.RecordCollection(id, "collect-" + id,
                new([new(id, 1, association.Interval.From, TimeSpan.FromSeconds(1), model, new(input, 0, 0, 1, null))], [])));
        }
    }

    [Theory]
    [InlineData(null, "target=400000 above-target=1")]
    [InlineData("500001", "target=500001 above-target=0")]
    public void Report_SummarizesAllocatedClaudeCallsAgainstTheTarget(string? target, string expectedTargetAndCount)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var store = new SqliteDriverUsageStore(workspace.DriverUsageStorePath);
        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var precision = TimeSpan.FromSeconds(1);
        var association = new DriverSessionAssociation("ctx", "driver", DriverSurface.ClaudeCode, "source",
            Path.Combine(workspace.RootDirectory, "source.jsonl"), null, new(start, start.AddSeconds(4)), null);
        Assert.True(store.Register("claude", association));
        Assert.True(store.RecordCollection("claude", "collect-claude", new(
        [
            new("first", 1, start, precision, "alias", new(10000, 350000, 40000, 1000000, null)),
            new("second", 2, start.AddSeconds(1), precision, "alias", new(10000, 450001, 40000, null, null)),
            new("partial", 3, start.AddSeconds(2), precision, "alias", new(10000, null, 40000, 1, null)),
            new("outside", 4, start.AddSeconds(3), precision, "alias", new(900000, 0, 0, 1, null))
        ], [])));

        string[] args = ["driver-usage", "report", "--context", "ctx", "--from", start.ToString("O"),
            "--to", start.AddSeconds(3).ToString("O")];
        if (target is not null)
            args = [.. args, "--context-target", target];

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(args, workspace, output, error));
        Assert.Empty(error.ToString());
        var summary = Assert.Single(output.ToString().Split(Environment.NewLine),
            line => line.StartsWith("  Context per call", StringComparison.Ordinal));
        Assert.Equal("  Context per call (fresh input + cache reads + cache writes, allocated segments only): " +
            $"calls=2 median=450000.5 max=500001 {expectedTargetAndCount} unknown-segments=1", summary);
    }

    [Fact]
    public void Report_StatesContextPerCallIsNotReportedForCodex()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var store = new SqliteDriverUsageStore(workspace.DriverUsageStorePath);
        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var association = new DriverSessionAssociation("ctx", "driver", DriverSurface.CodexCli, "source",
            Path.Combine(workspace.RootDirectory, "source.jsonl"), null, new(start, start.AddSeconds(1)), null);
        Assert.True(store.Register("codex", association));

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "report", "--context", "ctx", "--from", start.ToString("O"),
            "--to", association.Interval.To.ToString("O")], workspace, output, error));
        Assert.Empty(error.ToString());
        Assert.Contains("  Context per call: not reported for CodexCli.", output.ToString().Split(Environment.NewLine));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("+5")]
    [InlineData("9223372036854775808")]
    public void Report_RejectsInvalidContextTarget(string target)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, CliDriverUsageCommand.Run(["driver-usage", "report", "--context-target", target], fixture.Workspace, output, error));
        Assert.Equal("Error: --context-target requires a positive integer.", error.ToString().TrimEnd());
    }

    [Fact]
    public void Report_RejectsRepeatedContextTarget()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, CliDriverUsageCommand.Run(["driver-usage", "report", "--context-target", "1", "--CONTEXT-TARGET", "2"],
            fixture.Workspace, output, error));
        Assert.Equal("Error: Unexpected or repeated option '--CONTEXT-TARGET'.", error.ToString().TrimEnd());
    }

    [Theory]
    [InlineData("live-last-dispatch")]
    [InlineData("live-inline-history")]
    [InlineData("live-table-history")]
    [InlineData("archive-only")]
    public async Task RegisterAndReport_ExcludeWorkerSessionFromPersistedDispatch(string location)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        const string sourceSession = "worker-session";
        var dispatch = new TaskDispatchSnapshot("developer", "claude -p", workspace.RootDirectory, start,
            WorkerProviderKind: ProviderKind.AnthropicClaudeCli, ProviderSessionId: sourceSession.ToUpperInvariant());
        var laterDispatch = dispatch with { DispatchedAt = start.AddSeconds(1), ProviderSessionId = "another-worker" };
        var archive = location == "archive-only";
        var task = new TaskSnapshot(TaskId.New().Value, "Fixture task", AgentRole.Developer,
            archive ? WorkTaskStatus.Completed : WorkTaskStatus.Assigned, null, null, null, null,
            location is "live-inline-history" or "live-table-history" ? laterDispatch : dispatch, null,
            DispatchHistory: location == "live-table-history" ? [dispatch, laterDispatch] : null,
            WorkerBuildInvocations: []);
        TaskSnapshot[] tasks = archive
            ? [task, task with { Id = TaskId.New().Value, LastDispatch = laterDispatch }]
            : [task];
        var goalId = GoalId.New().Value;
        await repository.SaveGoalSnapshotsAsync([new(goalId, "Fixture goal", archive ? GoalStatus.Completed : GoalStatus.Active,
            tasks, [new(goalId, null, ProgressKind.GoalCreated, "Created", start)])]);
        if (archive)
        {
            Assert.Equal(1, await repository.ArchiveTerminalGoalSnapshotsAsync(start.AddDays(1), compressSnapshots: true));
            Assert.True(Assert.Single((await repository.LoadAsync()).Goals).IsMetadataOnly);
        }
        if (location == "live-inline-history")
        {
            // Current writes externalize dispatch history. Seed the older inline shape explicitly.
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = workspace.SqliteStatePath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE goals SET snapshot_json = json_set(snapshot_json, '$.Tasks[0].DispatchHistory',
                    json_array(json_set(json_extract(snapshot_json, '$.Tasks[0].LastDispatch'), '$.ProviderSessionId', $session)))
                WHERE id = $goal
                """;
            command.Parameters.AddWithValue("$session", dispatch.ProviderSessionId!);
            command.Parameters.AddWithValue("$goal", goalId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.True(File.Exists(workspace.SqliteStatePath));
        var workers = await repository.FindWorkerProviderSessionsAsync([sourceSession, "unrelated-driver"]);
        Assert.Equal(dispatch.ProviderSessionId, Assert.Single(workers));
        var association = new DriverSessionAssociation("ctx", "driver", DriverSurface.ClaudeCode, sourceSession,
            Path.Combine(workspace.RootDirectory, "worker.jsonl"), null, new(start, start.AddSeconds(1)), null);
        await AssertRegistrationRejected(workspace, new AgentOrchestratorKernel(), association);

        // Seed a previously collected association to exercise the independent report-time check.
        var store = new SqliteDriverUsageStore(workspace.DriverUsageStorePath);
        Assert.True(store.Register("existing", association));
        Assert.True(store.RecordCollection("existing", "collect-existing", new(
            [new("worker-message", 1, start, TimeSpan.FromSeconds(1), "alias", new(10, 2, 3, 4, null))], [])));
        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "report", "--context", association.Context,
            "--from", start.ToString("O"), "--to", association.Interval.To.ToString("O")], workspace, output, error));
        Assert.Empty(error.ToString());
        var report = output.ToString();
        Assert.Contains("driver / ClaudeCode / worker-session (existing)", report);
        Assert.Contains("Direct coverage Unavailable", report);
        Assert.Contains("Limitation: source session belongs to a recorded worker dispatch", report);
        Assert.Contains("Token usage unknown.", report);
        Assert.DoesNotContain("source-precision=", report);
    }

    [Fact]
    public async Task Register_RejectsEarlierWorkerDispatchFromKernelBeforePersistence()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var (kernel, goal) = ConductorDriverTests.SimpleGoal("Driver registration worker history");
        var task = goal.Tasks.First();
        var dispatch = new TaskDispatchRecord("developer", "claude -p", workspace.RootDirectory, start,
            WorkerProviderKind: ProviderKind.AnthropicClaudeCli, ProviderSessionId: "worker-session");
        kernel.RecordTaskDispatch(goal.Id, task.Id, dispatch);
        kernel.RecordTaskDispatch(goal.Id, task.Id, dispatch with
            { DispatchedAt = start.AddSeconds(1), ProviderSessionId = "another-worker" }, allowPendingRecordedDispatchRefresh: true);
        Assert.Equal("another-worker", task.LastDispatch!.ProviderSessionId);
        Assert.Equal("worker-session", task.DispatchHistory[0].ProviderSessionId);
        Assert.False(File.Exists(workspace.SqliteStatePath));

        await AssertRegistrationRejected(workspace, kernel, new("ctx", "driver", DriverSurface.ClaudeCode, "worker-session",
            Path.Combine(workspace.RootDirectory, "worker.jsonl"), null, new(start, start.AddSeconds(1)), null));
    }

    private static async Task AssertRegistrationRejected(
        OrchestratorWorkspace workspace, AgentOrchestratorKernel kernel, DriverSessionAssociation association)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "register", "--context", association.Context,
            "--driver-session", association.DriverSessionId, "--surface", "claude-code", "--source-session", association.SourceSessionId,
            "--source-file", association.SourcePath, "--from", association.Interval.From.ToString("O"),
            "--to", association.Interval.To.ToString("O")], workspace, output, error));
        Assert.Empty(error.ToString());
        var intents = SqliteOperatorIntentStore.OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var request = Assert.Single(await intents.ListForGoalAsync(OperatorIntentScopes.Workspace));
        Assert.Equal(OperatorIntentStatus.Pending, request.Status);
        Assert.Single(OperatorIntentCoordinator.CreateDefault(workspace).ExecuteWorkspacePending(kernel));
        var completed = Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(request.Id));
        Assert.Equal(OperatorIntentStatus.Rejected, completed.Status);
        Assert.Contains("Source session belongs to a recorded worker dispatch.", completed.Outcome);
        Assert.Empty(SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath).ListAssociations());
    }
}
