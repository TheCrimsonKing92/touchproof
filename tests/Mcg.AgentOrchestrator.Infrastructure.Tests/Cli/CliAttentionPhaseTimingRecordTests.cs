using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: private workspace and invocation scope, with AsyncLocal console capture.
public sealed class CliAttentionPhaseTimingRecordTests : CliTaskQueryTestSupport
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AttentionWritesItsLoadPhasesWithExistingTimingFields(bool show)
    {
        var root = CreateTempDirectory();
        try
        {
            var cancellation = TestContext.Current.CancellationToken;
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal(new GoalId("ab123456aaaaaaaaaaaaaaaaaaaaaaaa"), "Timed goal");
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel, cancellation);
            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            await store.RaiseAsync(CollaborationItemType.Decision, goal.Id.Value, "Timed decision", "Decision body",
                cancellationToken: cancellation);

            var repository = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath);
            string[] args = show ? ["attention", "show", "ab123456"] : ["attention", "list"];
            ulong counter = 0;
            using var invocation = CliInvocationPhases.Begin(() => counter += 13);
            var output = CliAttentionShowTextGoalScopedReadTests.ReadAttention(args, repository, workspace);
            Assert.Contains("Timed decision", output);
            Assert.DoesNotContain("bytes_read", output);

            var completed = DateTimeOffset.UnixEpoch.AddMinutes(1);
            var started = completed.AddMilliseconds(-250).ToString("O", CultureInfo.InvariantCulture);
            var logs = workspace.LogDirectory;
            CliTimingRecorder.Write(logs, args[0], "fresh", started, completed, 100, 0,
                phases: invocation.Snapshot());

            using var log = JsonDocument.Parse(Assert.Single(File.ReadAllLines(Path.Combine(logs, "cli-timing.jsonl"))));
            var record = log.RootElement;
            Assert.Equal(new[] { "timestamp", "verb", "launcher_path", "launcher_elapsed_ms", "app_elapsed_ms",
                "exit_code", "phases" }, record.EnumerateObject().Select(property => property.Name));
            Assert.Equal(completed, record.GetProperty("timestamp").GetDateTimeOffset());
            Assert.Equal("attention", record.GetProperty("verb").GetString());
            Assert.Equal("fresh", record.GetProperty("launcher_path").GetString());
            Assert.Equal(250d, record.GetProperty("launcher_elapsed_ms").GetDouble());
            Assert.Equal(100d, record.GetProperty("app_elapsed_ms").GetDouble());
            Assert.Equal(0, record.GetProperty("exit_code").GetInt32());
            var phases = record.GetProperty("phases").EnumerateArray().ToArray();
            string[] expected = show
                ? ["goal-prefix-resolution", "gate-obligation-goal-ids", "goal-load", "collaboration-goal-items"]
                : ["goal-metadata", "open-human-waits", "collaboration-items", "attention-queue", "attention-projection",
                    "post-landing-duty-goal-ids", "goal-load", "render", "cost-goal-outcomes"];
            Assert.Equal(expected, phases.Select(phase => phase.GetProperty("name").GetString()));
            Assert.All(phases, phase =>
            {
                Assert.Equal(new[] { "name", "wall_elapsed_ms", "bytes_read" },
                    phase.EnumerateObject().Select(property => property.Name));
                Assert.InRange(phase.GetProperty("wall_elapsed_ms").GetDouble(), 0, double.MaxValue);
                Assert.Equal(13UL, phase.GetProperty("bytes_read").GetUInt64());
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(20, null)]
    [InlineData(20, 10)]
    public void MissingOrDecreasingReadCounterRecordsZero(int? start, int? end)
    {
        var counters = new Queue<ulong?>([(ulong?)start, (ulong?)end]);
        using var invocation = CliInvocationPhases.Begin(counters.Dequeue);
        Assert.Equal(42, CliInvocationPhases.Measure("load", () => 42));

        var phase = Assert.Single(invocation.Snapshot());
        Assert.Equal("load", phase.Name);
        Assert.InRange(phase.WallElapsedMs, 0, double.MaxValue);
        Assert.Equal(0UL, phase.BytesRead);
    }

    [Fact]
    public void FailedLoadRetainsPhaseWhenCounterAlsoFails()
    {
        using var invocation = CliInvocationPhases.Begin(() => throw new InvalidOperationException("Counter failed"));
        var loadFailure = new IOException("Load failed");

        var actual = Assert.Throws<IOException>(() => CliInvocationPhases.Measure<int>("failed-load", () => throw loadFailure));

        Assert.Same(loadFailure, actual);
        var phase = Assert.Single(invocation.Snapshot());
        Assert.Equal("failed-load", phase.Name);
        Assert.InRange(phase.WallElapsedMs, 0, double.MaxValue);
        Assert.Equal(0UL, phase.BytesRead);
    }

    [Fact]
    public async Task OverlappingInvocationsKeepTheirOwnPhases()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var outer = CliInvocationPhases.Begin(() => null);

        var first = CollectAsync("first");
        var second = CollectAsync("second");
        release.SetResult();
        var results = await Task.WhenAll(first, second);
        CliInvocationPhases.Measure("outer", () => 0);

        Assert.Equal("first", Assert.Single(results[0]).Name);
        Assert.Equal("second", Assert.Single(results[1]).Name);
        Assert.Equal("outer", Assert.Single(outer.Snapshot()).Name);

        async Task<IReadOnlyList<CliInvocationPhases.Phase>> CollectAsync(string name)
        {
            using var invocation = CliInvocationPhases.Begin(() => null);
            using (CliInvocationPhases.Start(name))
                await release.Task;
            return invocation.Snapshot();
        }
    }
}
