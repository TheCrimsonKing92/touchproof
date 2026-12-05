using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class UsageCoverageExceptionReportTests
{
    private static readonly DateTimeOffset DispatchTime = new(2026, 11, 14, 12, 0, 0, TimeSpan.FromHours(2));
    private const string TerminalUsage = """{"type":"turn.completed","usage":{"input_tokens":1234,"cached_input_tokens":567,"output_tokens":89}}""";

    [Fact]
    public async Task MatchedExceptionListsAttemptIdentityAndStreamFigures()
    {
        using var fixture = new Fixture();
        var attempt = new Attempt(DispatchTime);
        var known = new DispatchProviderUsage(
            ProviderUsageValue.Reported(0), ProviderUsageValue.Reported(0), ProviderUsageValue.Reported(0));
        await fixture.Repository.SaveGoalSnapshotsAsync([attempt.Snapshot(priorUsage: known)]);
        fixture.WriteLaunch(attempt with { At = DispatchTime.AddMinutes(-1) }, TerminalUsage, suffix: "prior");
        var stream = fixture.WriteLaunch(attempt, TerminalUsage + "\n" + """{"type":"turn.completed"}""",
            storedTime: DispatchTime.ToUniversalTime(), rawSidecar: true);

        using var json = fixture.RunJson();
        var row = Assert.Single(json.RootElement.GetProperty("matched").EnumerateArray());
        Assert.Equal(attempt.GoalId, row.GetProperty("goalId").GetString());
        Assert.Equal(attempt.TaskId, row.GetProperty("taskId").GetString());
        Assert.Equal(1, row.GetProperty("sequence").GetInt32());
        Assert.True(DispatchTime.EqualsExact(row.GetProperty("dispatchTime").GetDateTimeOffset()));
        Assert.Equal(stream, row.GetProperty("streamPath").GetString());
        Assert.Equal(1234L, row.GetProperty("inputTokens").GetInt64());
        Assert.Equal(567L, row.GetProperty("cachedInputTokens").GetInt64());
        Assert.Equal(89L, row.GetProperty("outputTokens").GetInt64());
        Assert.Empty(json.RootElement.GetProperty("unmatched").EnumerateArray());
    }

    [Fact]
    public async Task UnmatchedCasesCarryReasonsAndNoFigures()
    {
        using var fixture = new Fixture();
        var reasons = new[]
        {
            "task-mismatch", "attempt-time-mismatch", "multiple-streams", "multiple-terminal-usage",
            "malformed-usage", "missing-stream", "stdout-path-mismatch", "no-terminal-usage",
            "launch-parameters-unreadable", "no-launch-parameters"
        };
        var attempts = reasons.Select((_, i) => new Attempt(DispatchTime.AddMinutes(i))).ToArray();
        var missingLaunch = attempts[^1];
        var known = new DispatchProviderUsage(
            ProviderUsageValue.Reported(0), ProviderUsageValue.Reported(0), ProviderUsageValue.Reported(0));
        await fixture.Repository.SaveGoalSnapshotsAsync(attempts.Select((attempt, i) => reasons[i] switch
        {
            "task-mismatch" or "attempt-time-mismatch" or "launch-parameters-unreadable" =>
                attempt.Snapshot(launchStem: fixture.LaunchStem(attempt, "launch")),
            "no-launch-parameters" => attempt.Snapshot(priorUsage: known),
            _ => attempt.Snapshot()
        }).ToArray());
        fixture.WriteLaunch(attempts[0], TerminalUsage, storedTask: TaskId.New().Value);
        fixture.WriteLaunch(attempts[1], TerminalUsage, storedTime: attempts[1].At.AddTicks(1));
        fixture.WriteLaunch(attempts[2], TerminalUsage);
        fixture.WriteLaunch(attempts[2], TerminalUsage, suffix: "duplicate");
        fixture.WriteLaunch(attempts[3], TerminalUsage + "\n" + TerminalUsage);
        fixture.WriteLaunch(attempts[4], """{"type":"turn.completed","usage":{"input_tokens":1234,"output_tokens":"bad"}}""");
        fixture.WriteLaunch(attempts[5], null);
        fixture.WriteLaunch(attempts[6], TerminalUsage, storedStdout: Path.Combine(fixture.Workspace.LogDirectory, "other.out.log"));
        fixture.WriteLaunch(attempts[7], """{"type":"turn.completed"}""");
        File.WriteAllText(fixture.LaunchStem(attempts[8], "launch") + ".dispatch.json", "{");
        fixture.WriteLaunch(missingLaunch with { At = missingLaunch.At.AddMinutes(-1) }, TerminalUsage, suffix: "prior");

        using var json = fixture.RunJson();
        var report = json.RootElement;
        Assert.Empty(report.GetProperty("matched").EnumerateArray());
        Assert.Equal(0, report.GetProperty("summary").GetProperty("matchedCount").GetInt32());
        var rows = report.GetProperty("unmatched").EnumerateArray().ToArray();
        Assert.Equal(attempts.Length, rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(attempts[i].TaskId, rows[i].GetProperty("taskId").GetString());
            Assert.Equal(reasons[i], rows[i].GetProperty("reason").GetString());
            Assert.Equal(new[] { "goalId", "taskId", "sequence", "dispatchTime", "streamPath", "reason" },
                rows[i].EnumerateObject().Select(property => property.Name).ToArray());
        }
        Assert.Equal(1, rows[^1].GetProperty("sequence").GetInt32());
        Assert.Equal(JsonValueKind.Null, rows[^1].GetProperty("streamPath").ValueKind);

        var text = fixture.Run("context-usage", "--usage-exceptions");
        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(attempts.Length + 1, lines.Length);
        for (var i = 0; i < reasons.Length; i++)
        {
            var line = lines[i + 1];
            Assert.StartsWith("Unmatched: ", line);
            Assert.EndsWith("reason=" + reasons[i], line);
            Assert.DoesNotContain(" input=", line);
            Assert.DoesNotContain(" cached=", line);
            Assert.DoesNotContain(" output=", line);
        }
    }

    [Fact]
    public async Task ReportLeavesStateDatabaseStreamsAndRecordedCoverageUnchanged()
    {
        using var fixture = new Fixture();
        var attempt = new Attempt(DispatchTime);
        await fixture.Repository.SaveGoalSnapshotsAsync([attempt.Snapshot()]);
        fixture.WriteLaunch(attempt, TerminalUsage, rawSidecar: true);

        // Keep the fixture's WAL open so SQLite does not recreate sidecars between reads.
        using var connection = StateDbConnectionFactory.Open(fixture.Workspace.SqliteStatePath, StateDbConnectionProfile.ReadWrite);
        var recorded = fixture.Run("context-usage");
        Assert.Contains("Coverage: live=1 archived=0 unknown-usage=1 conflicting=0", recorded);
        var before = fixture.FileHashes();
        Assert.Contains(fixture.Workspace.SqliteStatePath, before.Select(file => file.Path));
        Assert.Equal(3, before.Count(file => Path.GetDirectoryName(file.Path) == fixture.Workspace.LogDirectory));

        Assert.Contains("matched=1", fixture.Run("context-usage", "--usage-exceptions"));
        using var json = fixture.RunJson();
        Assert.Single(json.RootElement.GetProperty("matched").EnumerateArray());

        Assert.Equal(before, fixture.FileHashes());
        Assert.Equal(recorded, fixture.Run("context-usage"));
    }

    [Fact]
    public async Task JsonUsesCamelCaseGroupsAndTextPrintsMatchedTotals()
    {
        using var fixture = new Fixture();
        var first = new Attempt(DispatchTime);
        var second = new Attempt(DispatchTime.AddMinutes(1));
        var unmatched = new Attempt(DispatchTime.AddMinutes(-1));
        await fixture.Repository.SaveGoalSnapshotsAsync([first.Snapshot(), second.Snapshot(), unmatched.Snapshot()]);
        Assert.Equal(3, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(DispatchTime.AddDays(1)));
        fixture.WriteLaunch(first, TerminalUsage);
        fixture.WriteLaunch(second, """{"type":"turn.completed","usage":{"input_tokens":19,"output_tokens":0}}""");

        using var json = fixture.RunJson();
        var report = json.RootElement;
        Assert.Equal(new[] { "matched", "unmatched", "summary" }, report.EnumerateObject().Select(property => property.Name));
        var rows = report.GetProperty("matched").EnumerateArray().ToArray();
        Assert.Equal(new[] { first.TaskId, second.TaskId }, rows.Select(row => row.GetProperty("taskId").GetString()));
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("cachedInputTokens").ValueKind);
        Assert.Equal(0L, rows[1].GetProperty("outputTokens").GetInt64());
        var miss = Assert.Single(report.GetProperty("unmatched").EnumerateArray());
        Assert.Equal(unmatched.TaskId, miss.GetProperty("taskId").GetString());
        Assert.Equal(JsonValueKind.Null, miss.GetProperty("streamPath").ValueKind);
        var summary = report.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("matchedCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("unmatchedCount").GetInt32());
        Assert.Equal(1253L, summary.GetProperty("matchedInputTotal").GetInt64());

        var lines = fixture.Run("context-usage", "--usage-exceptions")
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Equal("Usage coverage exceptions: matched=2 matched-input=1253 unmatched=1", lines[0]);
        Assert.StartsWith("Matched: ", lines[1]);
        Assert.StartsWith("Matched: ", lines[2]);
        Assert.StartsWith("Unmatched: ", lines[3]);

        using var filtered = fixture.RunJson("--since", first.At.ToString("O", CultureInfo.InvariantCulture),
            "--until", second.At.ToString("O", CultureInfo.InvariantCulture), "--role", "developer");
        Assert.Equal(first.TaskId, Assert.Single(filtered.RootElement.GetProperty("matched").EnumerateArray())
            .GetProperty("taskId").GetString());
        Assert.Empty(filtered.RootElement.GetProperty("unmatched").EnumerateArray());
        using var otherRole = fixture.RunJson("--role", "Tester");
        Assert.Empty(otherRole.RootElement.GetProperty("matched").EnumerateArray());
        Assert.Empty(otherRole.RootElement.GetProperty("unmatched").EnumerateArray());
        Assert.Equal(0, otherRole.RootElement.GetProperty("summary").GetProperty("matchedInputTotal").GetInt32());
    }

    private sealed record Attempt(DateTimeOffset At)
    {
        internal string GoalId { get; } = Core.GoalId.New().Value;
        internal string TaskId { get; } = Core.TaskId.New().Value;

        internal GoalSnapshot Snapshot(DispatchProviderUsage? priorUsage = null, string? launchStem = null)
        {
            var dispatch = new TaskDispatchSnapshot("fixture", "fixture", "fixture", At);
            TaskDispatchSnapshot[] history = priorUsage is null ? [dispatch] :
                [dispatch with { DispatchedAt = At.AddMinutes(-1), ProviderUsage = priorUsage }, dispatch];
            var process = launchStem is null ? null : new TaskProcessSnapshot(1, "fixture",
                Path.GetDirectoryName(launchStem)!, launchStem + ".out.log", launchStem + ".err.log",
                launchStem + ".exit.txt", At, At, 0);
            var task = new TaskSnapshot(TaskId, "Implementation", AgentRole.Developer,
                WorkTaskStatus.Completed, null, null, null, null, dispatch, process,
                DispatchHistory: history, WorkerBuildInvocations: []);
            return new(GoalId, "Usage coverage", GoalStatus.Completed, [task],
                [new ProgressEventSnapshot(GoalId, null, ProgressKind.GoalPolicyDecision, "Completed", At)]);
        }
    }

    // Parallel-safe: every fixture owns its state database and log directory.
    private sealed class Fixture : IDisposable
    {
        private readonly string _root = SharedTestSupport.CreateTempDirectory();

        internal Fixture()
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root, _root, null,
                new OrchestratorProjectRegistry(Path.Combine(_root, "registry"), _root));
            Directory.CreateDirectory(Workspace.LogDirectory);
            Repository = InfrastructureTestSupport.CreateMigratedStateRepository(Workspace.SqliteStatePath);
        }

        internal OrchestratorWorkspace Workspace { get; }
        internal SqliteOrchestratorStateRepository Repository { get; }

        internal string Run(params string[] args)
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var error = new StringWriter(CultureInfo.InvariantCulture);
            Assert.True(CliContextUsageCommand.Run(args, Workspace, output, error) == 0, error.ToString());
            Assert.Equal(string.Empty, error.ToString());
            return output.ToString();
        }

        internal JsonDocument RunJson(params string[] args) =>
            JsonDocument.Parse(Run(["context-usage", "--usage-exceptions", "--json", .. args]));

        internal string LaunchStem(Attempt attempt, string suffix) =>
            Path.Combine(Workspace.LogDirectory, $"{attempt.GoalId[..8]}-{attempt.TaskId[..8]}-{suffix}");

        internal string WriteLaunch(Attempt attempt, string? jsonl, string suffix = "launch",
            string? storedTask = null, DateTimeOffset? storedTime = null, string? storedStdout = null, bool rawSidecar = false)
        {
            var stem = LaunchStem(attempt, suffix);
            var stdout = stem + ".out.log";
            DispatchProcessHost.WriteParameters(stem + ".dispatch.json", new(
                "fixture", _root, storedStdout ?? stdout, stem + ".err.log", stem + ".exit.txt", null,
                DisableSharedCompilation: false, WorkerTaskId: storedTask ?? attempt.TaskId, DispatchAttemptAt: storedTime ?? attempt.At));
            var stream = rawSidecar ? stdout + ".jsonl" : stdout;
            if (rawSidecar)
                File.WriteAllText(stdout, "Normalized worker output");
            if (jsonl is not null)
                File.WriteAllText(stream, jsonl);
            return stream;
        }

        internal (string Path, string Hash)[] FileHashes() =>
            Directory.EnumerateFiles(Workspace.OrchestratorDirectory, Path.GetFileName(Workspace.SqliteStatePath) + "*")
                .Concat(Directory.EnumerateFiles(Workspace.LogDirectory))
                .Order(StringComparer.Ordinal)
                .Select(path =>
                {
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return (path, Convert.ToHexString(SHA256.HashData(source)));
                })
                .ToArray();

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
    }
}
