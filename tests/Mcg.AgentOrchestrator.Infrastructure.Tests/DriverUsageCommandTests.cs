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
        Assert.True(new SqliteDriverUsageStore(workspace.DriverUsageStorePath).Register("overlap", conflictingRegistration));
        output.GetStringBuilder().Clear();
        Assert.Equal(0, CliDriverUsageCommand.Run(report, workspace, output, error));
        Assert.Contains("source session has overlapping registrations", output.ToString());
        Assert.DoesNotContain("combined=19", output.ToString());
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
