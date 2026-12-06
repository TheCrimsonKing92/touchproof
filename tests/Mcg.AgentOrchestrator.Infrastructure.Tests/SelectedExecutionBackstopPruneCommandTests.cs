using System.Diagnostics;
using System.Text;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class SelectedExecutionBackstopPruneCommandTests : IDisposable
{
    private const string Command = "selected-execution-backstop-prune";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mcg-backstop-prune-" + Guid.NewGuid().ToString("N"));

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task PreviewReportsEligibleRowsAndOnlyConfirmationDeletesThem()
    {
        var context = CreateContext();
        var workspace = context.Workspace;
        var events = new SqliteRunEventStore(workspace.RunEventStorePath);
        var store = new SelectedExecutionBackstopStore(events);
        await store.WriteAsync("range-start", new("first"), DateTimeOffset.UnixEpoch);
        await store.WriteAsync("compacted", new("second"), DateTimeOffset.UnixEpoch);
        await events.AppendAsync(new("other", null, null, null, null, "\"other payload\""));
        await store.WriteAsync("range-reset", new("retained"), DateTimeOffset.UnixEpoch);
        var original = (await events.ReadSinceAsync()).ToArray();
        var prunableBytes = original.Take(2).Sum(PayloadBytes);
        var totalBytes = prunableBytes + PayloadBytes(original[^1]);

        Assert.False(File.Exists(workspace.SqliteStatePath));
        var preview = await RunCliAsync(workspace, Command);

        Assert.True(preview.ExitCode == 0, preview.StandardError);
        Assert.Contains("status=preview", preview.StandardOutput, StringComparison.Ordinal);
        Assert.Contains($"snapshotRows=3 snapshotPayloadBytes={totalBytes} retainedSequence={original[^1].Sequence}", preview.StandardOutput, StringComparison.Ordinal);
        Assert.Contains($"prunableSnapshotRows=2 prunablePayloadBytes={prunableBytes}", preview.StandardOutput, StringComparison.Ordinal);
        Assert.False(File.Exists(workspace.SqliteStatePath));
        Assert.Equal(original, await events.ReadSinceAsync());

        Assert.Throws<ArgumentException>(() => CliCommandHandlers.Execute([Command, "--confirm-prune=false"], context));
        Assert.Throws<ArgumentException>(() => CliCommandHandlers.Execute([Command, "--batch-size", "2"], context));
        Assert.Equal(original, await events.ReadSinceAsync());

        var applied = await RunCliAsync(workspace, Command, "--confirm-prune");

        Assert.True(applied.ExitCode == 0, applied.StandardError);
        Assert.Contains($"status=applied prunedRows=2 prunedPayloadBytes={prunableBytes} batches=1", applied.StandardOutput, StringComparison.Ordinal);
        Assert.False(File.Exists(workspace.SqliteStatePath));
        Assert.Equal(original.Skip(2), await events.ReadSinceAsync());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void EmptyWorkspaceReportsNothingToPruneWithoutCreatingDatabase()
    {
        var context = CreateContext();
        var preview = Execute(context, Command);
        Assert.Contains("snapshotRows=0 snapshotPayloadBytes=0 retainedSequence=none", preview, StringComparison.Ordinal);
        Assert.Contains("nothing-to-prune", preview, StringComparison.Ordinal);
        Assert.False(File.Exists(context.Workspace.RunEventStorePath));

        var applied = Execute(context, Command, "--confirm-prune");
        Assert.Contains("status=applied prunedRows=0 prunedPayloadBytes=0 batches=0", applied, StringComparison.Ordinal);
        Assert.Contains("nothing-to-prune", applied, StringComparison.Ordinal);
        Assert.False(File.Exists(context.Workspace.RunEventStorePath));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task FailedBatchReportsEarlierCommitsAndLeavesFailedBatchForRetry()
    {
        var context = CreateContext();
        var path = context.Workspace.RunEventStorePath;
        var events = new SqliteRunEventStore(path);
        var store = new SelectedExecutionBackstopStore(events);
        for (var index = 0; index < 101; index++)
            await store.WriteAsync("checkpoint", new($"main-{index}"), DateTimeOffset.UnixEpoch);
        await store.WriteAsync("fail-delete", new("older"), DateTimeOffset.UnixEpoch);
        await store.WriteAsync("range-reset", new("retained"), DateTimeOffset.UnixEpoch);
        var original = (await events.ReadSinceAsync()).ToArray();
        await using var conn = new SqliteConnection($"Data Source={path};Mode=ReadWrite;Pooling=False;");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER fail_batch BEFORE DELETE ON run_events
            WHEN OLD.operation = 'fail-delete'
            BEGIN
                SELECT RAISE(ABORT, 'injected batch failure');
            END
            """;
        await cmd.ExecuteNonQueryAsync();

        using var stdout = new StringWriter();
        var stderr = AsyncLocalConsoleRouter.CaptureError(() => AsyncLocalConsoleRouter.CaptureTo(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute([Command, "--confirm-prune"], context));
            Assert.Contains("injected batch failure", error.Message, StringComparison.Ordinal);
        }, stdout));

        Assert.Contains($"status=failed prunedRows=100 prunedPayloadBytes={original.Take(100).Sum(PayloadBytes)}", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("status=applied", stdout.ToString(), StringComparison.Ordinal);
        Assert.Equal(original.Skip(100), await events.ReadSinceAsync());

        cmd.CommandText = "DROP TRIGGER fail_batch";
        await cmd.ExecuteNonQueryAsync();
        var retry = Execute(context, Command, "--confirm-prune");
        Assert.Contains($"status=applied prunedRows=2 prunedPayloadBytes={original.Skip(100).Take(2).Sum(PayloadBytes)}", retry, StringComparison.Ordinal);
        Assert.Equal(original[^1], Assert.Single(await events.ReadSinceAsync()));
    }

    private CliExecutionContext CreateContext()
    {
        var registry = new OrchestratorProjectRegistry(Path.Combine(_root, "registry"), Path.Combine(_root, "data"));
        var workspace = OrchestratorWorkspace.ForDirectory(_root, null, null, registry);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        return new(new AgentOrchestratorKernel(), workspace, new InMemoryModelProviderRegistry([]),
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), currentGoal: null);
    }

    private static string Execute(CliExecutionContext context, params string[] args) =>
        AsyncLocalConsoleRouter.Capture(() => Assert.False(CliCommandHandlers.Execute(args, context)));

    private Task<CliChildProcessResult> RunCliAsync(OrchestratorWorkspace workspace, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(CliArgumentParser).Assembly.Location);
        string[] boundArgs = ["--repository-root", _root, "--expected-state-directory",
            workspace.OrchestratorDirectory, "--disposable-fixture", .. args];
        foreach (var arg in boundArgs)
            start.ArgumentList.Add(arg);

        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA",
            "APPDATA", "ProgramFiles", "ProgramFiles(x86)", "DOTNET_ROOT", "DOTNET_ROOT(x86)" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        }
        DotnetChildProfileEnvironment.Apply(start.Environment);
        start.Environment[OrchestratorProjectRegistry.RegistryHomeEnvironmentVariable] = Path.Combine(_root, "registry");
        start.Environment[OrchestratorDataRoot.EnvironmentVariable] = Path.Combine(_root, "data");
        start.Environment["OLLAMA_BASE_URL"] = "http://127.0.0.1:1";
        return CliChildProcessRunner.RunAsync(start);
    }

    private static int PayloadBytes(RunEventRecord row) => Encoding.UTF8.GetByteCount(Assert.IsType<string>(row.PayloadJson));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
