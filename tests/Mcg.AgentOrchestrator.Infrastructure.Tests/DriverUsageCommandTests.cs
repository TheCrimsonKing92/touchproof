using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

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

    [Fact]
    public void Register_RejectsRecordedWorkerSession()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var store = new SqliteDriverUsageStore(workspace.DriverUsageStorePath);
        var handler = new DriverUsageIntentHandler(store, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "worker" });
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(["driver-usage", "register", "--context", "ctx", "--driver-session", "driver",
            "--surface", "claude-code", "--source-session", "worker", "--source-file", Path.Combine(workspace.RootDirectory, "worker.jsonl"),
            "--from", "2026-11-26T12:00:00Z", "--to", "2026-11-26T13:00:00Z"], workspace, output, error));
        var intents = SqliteOperatorIntentStore.OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var request = Assert.Single(intents.ListForGoalAsync(OperatorIntentScopes.Workspace).GetAwaiter().GetResult());
        Assert.Contains("recorded worker dispatch", Assert.Throws<InvalidOperationException>(() =>
            handler.Apply(new AgentOrchestratorKernel(), request, out _)).Message);
        Assert.Empty(store.ListAssociations());
    }
}
