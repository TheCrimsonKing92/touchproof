using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

public sealed class CliOperatorReadVerbsRegistrationTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string _root = CreateTempDirectory();

    [Theory]
    [InlineData("brief-export", "Usage: brief-export <goal-prefix> --file <path>")]
    [InlineData("planner-evidence", "Usage: planner-evidence <goal-prefix>")]
    public void VerbsAreCataloguedAsQueriesAndListedInHelp(string verb, string usage)
    {
        Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify([verb]));
        Assert.Contains(verb, CliCommandCapabilities.QueryOnlyVerbs);
        Assert.Contains(verb, CliArgumentParser.RecognizedCommands);
        Assert.Contains(verb, CaptureConsole(() => Assert.True(CliCommandHelp.TryPrintStartupHelp(["--help"]))));
        Assert.Contains(usage, CaptureConsole(() => Assert.True(CliCommandHelp.TryPrintStartupHelp(["help", verb]))));
        Assert.Contains(usage, CaptureConsole(() => Assert.True(CliCommandHelp.TryPrintStartupHelp([verb, "--help"]))));
        Assert.Throws<ArgumentException>(() => CliCommandHelp.ThrowIfInvalidFlags([verb, "--bogus"]));
    }

    [Theory]
    [InlineData("brief-export")]
    [InlineData("planner-evidence")]
    public async Task QueryLeavesAllStateAndIntentRowsUnchanged(string verb)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        var writer = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("SQLite-backed goal");
        await writer.SaveAsync(kernel);
        var intentStore = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        await intentStore.EnqueueAsync(new OperatorIntentRecord("intent-one", "key", "retry", goal.Id.Value,
            null, "{}", [], "operator", "cli", "local-process", DateTimeOffset.UnixEpoch));
        var intentPath = Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName);
        var stateBefore = SnapshotRows(workspace.SqliteStatePath);
        var intentsBefore = SnapshotRows(intentPath);

        var reader = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath);
        var destination = Path.Combine(_root, "export.md");
        string[] args = verb == "brief-export"
            ? [verb, goal.Id.Value[..8], "--file", destination]
            : [verb, goal.Id.Value[..8]];
        var output = ExecuteReadOnly(reader, workspace, args);
        if (verb == "brief-export")
            Assert.Equal(goal.AuthoritativeBrief.Text, File.ReadAllText(destination));
        else
            Assert.Equal($"Planner evidence: none.{Environment.NewLine}", output);
        Assert.Equal(stateBefore, SnapshotRows(workspace.SqliteStatePath));
        Assert.Equal(intentsBefore, SnapshotRows(intentPath));
    }

    private static string[] SnapshotRows(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name";
        var tables = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        var snapshot = new List<string>();
        foreach (var table in tables)
        {
            snapshot.Add(table);
            command.CommandText = $"""SELECT * FROM "{table.Replace("\"", "\"\"", StringComparison.Ordinal)}" """;
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(JsonSerializer.Serialize(values.Select(value => value is DBNull ? null : value).ToArray()));
            }
            snapshot.AddRange(rows.Order(StringComparer.Ordinal));
        }

        return snapshot.ToArray();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
