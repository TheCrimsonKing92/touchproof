using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: fixture-owned repositories, canonical stores, build storage and contained compiler children.
public sealed class WorkerBuildChannelQosOptOutTests
{
    [Fact]
    public async Task Execute_Enabled_OptsOutRegisteredChildAndLogsOnce()
    {
        using var fixture = new WorkerBuildRequestFixture();
        Assert.NotNull(fixture.LaunchOverride);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.StatePath)!, "conductor-policy.json"),
            (ConductorAutonomyPolicy.Conservative with { AcceptanceChildrenOptOutExecutionThrottling = true }).ToJson());
        var calls = new ConcurrentQueue<(int Pid, uint Control, uint State)>();
        var host = new WorkerBuildRequestHost(fixture.Reference, storageRoot: fixture.Storage, launchOverride: fixture.LaunchOverride,
            executionQosSetter: (pid, control, state) => { calls.Enqueue((pid, control, state)); return true; },
            executionQosInterval: TimeSpan.FromMilliseconds(50));
        using var current = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, "qos", [WorkerBuildRequestFixture.Project], "Debug"),
            WorkerBuildRequestChannel.ReadIdentity(current), CancellationToken.None);

        Assert.Equal(WorkerBuildOutcome.Success, response.Outcome);
        fixture.ApplyJournals();
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.Equal(WorkerBuildOutcome.Success, invocation.Outcome);
        var child = Assert.Single(invocation.Children!);
        fixture.AssertCompilerImages(invocation);
        var recorded = calls.ToArray();
        Assert.Equal(child.Pid, recorded.First().Pid);
        Assert.Single(recorded.Where(call => call.Pid == child.Pid));
        Assert.All(recorded, call => Assert.Equal((1u, 0u), (call.Control, call.State)));
        Assert.Equal(recorded.Length, recorded.Select(call => call.Pid).Distinct().Count());
        var line = Assert.Single(BuildQosLines(LogPath(fixture)));
        Assert.Equal("build-qos", line.GetProperty("eventKind").GetString());
        Assert.Equal(fixture.GoalId.Value, line.GetProperty("goalId").GetString());
        Assert.Equal($"BUILD_QOS kind=worker-build opted_out={recorded.Length} tried={recorded.Length}",
            line.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Execute_AbsentPolicy_PreservesSuccessWithoutOptOut()
    {
        using var fixture = new WorkerBuildRequestFixture();
        Assert.NotNull(fixture.LaunchOverride);
        var setters = 0;
        var host = new WorkerBuildRequestHost(fixture.Reference, storageRoot: fixture.Storage, launchOverride: fixture.LaunchOverride,
            executionQosSetter: (_, _, _) => { Interlocked.Increment(ref setters); return true; },
            executionQosInterval: TimeSpan.FromMilliseconds(50));
        using var current = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, "qos", [WorkerBuildRequestFixture.Project], "Debug"),
            WorkerBuildRequestChannel.ReadIdentity(current), CancellationToken.None);

        Assert.Equal(WorkerBuildOutcome.Success, response.Outcome);
        Assert.Equal(0, setters);
        Assert.Empty(BuildQosLines(LogPath(fixture)));
        fixture.ApplyJournals();
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.Single(invocation.Children!);
        fixture.AssertCompilerImages(invocation);
    }

    [Fact]
    public void BuildQosLines_ExcludesBuildSlotWaitLine()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, ConductEventLogWriter.CurrentFileName);
            File.WriteAllLines(path,
            [
                """{"eventKind":"build-slot-wait","detail":"kind=worker-build waitMs=5"}""",
                """{"eventKind":"build-qos","detail":"BUILD_QOS kind=worker-build opted_out=1 tried=1"}"""
            ]);

            var line = Assert.Single(BuildQosLines(path));
            Assert.Equal("BUILD_QOS kind=worker-build opted_out=1 tried=1", line.GetProperty("detail").GetString());
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    [Fact]
    public void BuildQosLines_KeepsDuplicateBuildQosLines()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, ConductEventLogWriter.CurrentFileName);
            const string line = """{"eventKind":"build-qos","detail":"BUILD_QOS kind=worker-build opted_out=1 tried=1"}""";
            File.WriteAllLines(path, [line, line]);

            Assert.Equal(2, BuildQosLines(path).Length);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    private static JsonElement[] BuildQosLines(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        var entries = new List<JsonElement>();
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var entry = document.RootElement;
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("eventKind", out var kind)
                && kind.ValueKind == JsonValueKind.String
                && string.Equals(kind.GetString(), "build-qos", StringComparison.Ordinal))
            {
                entries.Add(entry.Clone());
            }
        }

        return entries.ToArray();
    }

    private static string LogPath(WorkerBuildRequestFixture fixture) =>
        Path.Combine(Path.GetDirectoryName(fixture.StatePath)!, "logs", ConductEventLogWriter.CurrentFileName);
}
