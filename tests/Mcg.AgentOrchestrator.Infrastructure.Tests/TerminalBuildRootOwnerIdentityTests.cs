using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test owns its storage and registry and only inspects its own process.
public sealed class TerminalBuildRootOwnerIdentityTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LastUsed = Now.AddDays(-10);
    private static readonly GoalId Goal = new("11111111000000000000000000000000");
    private readonly string _temp = Directory.CreateTempSubdirectory("terminal-owner-").FullName;
    private DotnetBuildStorageRoot Storage => new(Path.Combine(_temp, "isolated"));
    private string Db => Path.Combine(_temp, "state.db");

    [Fact]
    public void Lease_FreshlyCreated_RecordsCurrentProcessStartTime()
    {
        var environment = CreateLease();

        using var lease = JsonDocument.Parse(File.ReadAllText(environment.LeaseMetadataPath!));
        var startedAt = lease.RootElement.GetProperty("ownerProcessStartedAt").GetDateTimeOffset();
        Assert.Equal(Environment.ProcessId, lease.RootElement.GetProperty("ownerProcessId").GetInt32());
        Assert.Equal(CurrentProcessStart(), startedAt);
        Assert.Equal(TimeSpan.Zero, startedAt.Offset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lease_WithoutRecordedStartTime_StillParses(bool explicitNull)
    {
        var environment = CreateAgeEligibleRoot();
        SetLegacyLease(environment, explicitNull);

        var lease = SystemGoalBuildRootFileSystem.Instance.ReadLease(environment.RootPath);
        Assert.NotNull(lease);
        Assert.Equal(Environment.ProcessId, lease.ProcessId);
        Assert.Equal(LastUsed, lease.LastUsed);
        Assert.Null(lease.StartedAt);
    }

    [Fact]
    public void Sweep_MatchingStartTime_KeepsRoot()
    {
        var environment = CreateAgeEligibleRoot();
        var before = File.ReadAllText(environment.LeaseMetadataPath!);
        var result = Run(Retention());

        AssertKept(environment, result);
        Assert.Equal(before, File.ReadAllText(environment.LeaseMetadataPath!));
    }

    [Fact]
    public void Sweep_RunningPidWithDifferentStartTime_ReclaimsRoot()
    {
        var environment = CreateAgeEligibleRoot();
        var startedAt = CurrentProcessStart();
        EditLease(environment, lease => lease["ownerProcessStartedAt"] = startedAt.AddTicks(-1));
        var bytes = Directory.GetFiles(environment.RootPath, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
        Assert.True(bytes > 0);

        var result = Run(Retention());

        Assert.Equal(environment.RootPath, Assert.Single(result.ReclaimedRoots));
        Assert.Equal(bytes, result.BytesReclaimed);
        Assert.Equal(bytes, result.ReclaimedBytesByReason["age"]);
        Assert.Empty(result.Skipped);
        Assert.False(Directory.Exists(environment.RootPath));
    }

    [Fact]
    public void Sweep_LegacyLeaseWithRunningPid_KeepsRoot()
    {
        var environment = CreateAgeEligibleRoot();
        SetLegacyLease(environment, explicitNull: false);

        var result = Run(Retention((_, _) =>
            throw new InvalidOperationException("Unresolved ownership cannot be inspected.")));

        Assert.Empty(result.ReclaimedRoots);
        Assert.Equal(0, result.ReclaimedCount);
        Assert.Equal(0, result.BytesReclaimed);
        Assert.Empty(result.ReclaimedBytesByReason);
        Assert.Null(result.RetainedBytes.GoalRootBytes);
        Assert.Equal("build output", File.ReadAllText(Path.Combine(environment.RootPath, "payload")));
        Assert.False(Directory.Exists(Path.Combine(Storage.RootPath, "goal-root-reclaim")));
    }

    [Fact]
    public void Sweep_UnreadableProcessIdentity_KeepsRoot()
    {
        var environment = CreateAgeEligibleRoot();
        var startedAt = CurrentProcessStart();
        var observations = 0;
        var result = Run(Retention((pid, recordedStart) =>
        {
            Assert.Equal(startedAt, recordedStart);
            var inspection = TerminalBuildRootOwnerIdentity.Inspect(pid, recordedStart, (observedPid, readStartTime) =>
            {
                Assert.Equal(Environment.ProcessId, observedPid);
                Assert.True(readStartTime);
                observations++;
                return new(TerminalBuildRootOwnerIdentity.ProcessState.Running);
            });
            Assert.Equal(TerminalBuildRootOwnerLiveness.Unknown, inspection.Liveness);
            return inspection;
        }));

        Assert.Equal(1, observations);
        AssertKept(environment, result);
    }

    [Fact]
    public void Sweep_OwnerBecomesLiveBeforeRename_KeepsRoot()
    {
        var environment = CreateAgeEligibleRoot();
        var before = File.ReadAllText(environment.LeaseMetadataPath!);
        var startedAt = CurrentProcessStart();
        var inspections = 0;

        var result = Run(Retention((pid, recordedStart) =>
        {
            Assert.Equal(Environment.ProcessId, pid);
            Assert.Equal(startedAt, recordedStart);
            return ++inspections == 1
                ? new(TerminalBuildRootOwnerLiveness.Gone, "Owner gone during collection.")
                : new(TerminalBuildRootOwnerLiveness.Live, "Owner live at revalidation.");
        }));

        Assert.Equal(2, inspections);
        AssertKept(environment, result);
        Assert.Equal(before, File.ReadAllText(environment.LeaseMetadataPath!));
    }

    [Theory]
    [InlineData("lastUsedAt")]
    [InlineData("ownerProcessId")]
    [InlineData("ownerProcessStartedAt")]
    public void Sweep_LeaseChangesBeforeRename_KeepsRoot(string property)
    {
        var environment = CreateAgeEligibleRoot();
        var startedAt = CurrentProcessStart();
        var inspections = new List<(int Pid, DateTimeOffset? StartedAt)>();
        JsonNode replacement = property switch
        {
            "lastUsedAt" => JsonValue.Create(LastUsed.AddDays(1)),
            "ownerProcessId" => JsonValue.Create(int.MaxValue),
            "ownerProcessStartedAt" => JsonValue.Create(startedAt.AddTicks(-1)),
            _ => throw new ArgumentOutOfRangeException(nameof(property))
        };
        var result = Run(Retention((pid, recordedStart) =>
        {
            inspections.Add((pid, recordedStart));
            if (inspections.Count == 1)
                EditLease(environment, lease => lease[property] = replacement);
            return new(TerminalBuildRootOwnerLiveness.Gone, "Owner gone at both inspections.");
        }));

        AssertKept(environment, result);
        Assert.Equal(2, inspections.Count);
        Assert.Equal((Environment.ProcessId, (DateTimeOffset?)startedAt), inspections[0]);
        Assert.Equal(
            (property == "ownerProcessId" ? int.MaxValue : Environment.ProcessId,
                (DateTimeOffset?)(property == "ownerProcessStartedAt" ? startedAt.AddTicks(-1) : startedAt)),
            inspections[1]);
        var leaseAfter = JsonNode.Parse(File.ReadAllText(environment.LeaseMetadataPath!))!;
        Assert.True(JsonNode.DeepEquals(replacement, leaseAfter[property]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sweep_LeaseBecomesUnreadableBeforeRename_KeepsRoot(bool malformed)
    {
        var environment = CreateAgeEligibleRoot();
        var path = environment.LeaseMetadataPath!;
        var inspections = 0;
        var result = Run(Retention((_, _) =>
        {
            inspections++;
            if (malformed)
                File.WriteAllText(path, "{");
            else
                File.Delete(path);
            return new(TerminalBuildRootOwnerLiveness.Gone, "Owner gone during collection.");
        }));

        Assert.Equal(1, inspections);
        AssertKept(environment, result);
        Assert.Equal(malformed, File.Exists(path));
    }

    [Fact]
    public void Inspect_ReportsLivenessAndProcessEvidence()
    {
        const int pid = 42;
        var cases = new (TerminalBuildRootOwnerIdentity.ProcessObservation Observation,
            TerminalBuildRootOwnerLiveness Expected, string Detail)[]
        {
            (new(TerminalBuildRootOwnerIdentity.ProcessState.Running, Now), TerminalBuildRootOwnerLiveness.Live, "matches"),
            (new(TerminalBuildRootOwnerIdentity.ProcessState.Running, LastUsed), TerminalBuildRootOwnerLiveness.Mismatched,
                $"recorded={Now:O} observed={LastUsed:O}"),
            (new(TerminalBuildRootOwnerIdentity.ProcessState.Absent, Detail: "does not exist"),
                TerminalBuildRootOwnerLiveness.Gone, "does not exist"),
            (new(TerminalBuildRootOwnerIdentity.ProcessState.Exited, Detail: "has exited"),
                TerminalBuildRootOwnerLiveness.Gone, "has exited"),
            (new(TerminalBuildRootOwnerIdentity.ProcessState.Unverifiable, Detail: "denied"),
                TerminalBuildRootOwnerLiveness.Unknown, "denied")
        };
        foreach (var (observation, expected, detail) in cases)
        {
            var result = TerminalBuildRootOwnerIdentity.Inspect(pid, Now, (_, _) => observation);
            Assert.Equal(expected, result.Liveness);
            Assert.StartsWith($"owner pid={pid} ", result.Evidence);
            Assert.Contains(detail, result.Evidence);
        }
    }

    private DotnetBuildEnvironment CreateLease() => DotnetBuildEnvironmentManager.CreateAttempt(
        Goal, "owner-test", storageRoot: Storage, repositoryRoot: Path.Combine(_temp, "repo"));

    private DotnetBuildEnvironment CreateAgeEligibleRoot()
    {
        var environment = CreateLease();
        EditLease(environment, lease => lease["lastUsedAt"] = LastUsed);
        File.WriteAllText(Path.Combine(environment.RootPath, "payload"), "build output");
        return environment;
    }

    private static void SetLegacyLease(DotnetBuildEnvironment environment, bool explicitNull) =>
        EditLease(environment, lease =>
        {
            if (explicitNull)
                lease["ownerProcessStartedAt"] = null;
            else
                Assert.True(lease.Remove("ownerProcessStartedAt"));
        });

    private static void EditLease(DotnetBuildEnvironment environment, Action<JsonObject> edit)
    {
        var path = environment.LeaseMetadataPath!;
        var lease = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(lease);
        File.WriteAllText(path, lease.ToJsonString());
    }

    private TerminalBuildRootRetention Retention(Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspect = null)
    {
        StateDbMigrations.EnsureUpToDate(Db);
        return new(Storage, new OwnedRunRootRegistry(Db), inspect ?? TerminalBuildRootOwnerIdentity.Inspect, new FixedClock());
    }

    private TerminalBuildRootRetentionResult Run(TerminalBuildRootRetention retention)
    {
        var index = GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
        var rows = index.ReadAll(Storage);
        return retention.Run([new(Goal.Value, GoalStatus.Completed, LastUsed)],
            retentionDays: 1, maxReclaims: 1, maxBytes: null, index, rows,
            rows.Select(row => row.RootPath).ToHashSet(), SystemGoalBuildRootFileSystem.Instance);
    }

    private void AssertKept(DotnetBuildEnvironment environment, TerminalBuildRootRetentionResult result)
    {
        Assert.Equal(0, result.ReclaimedCount);
        Assert.Equal(0, result.BytesReclaimed);
        Assert.Empty(result.ReclaimedRoots);
        Assert.Empty(result.ReclaimedBytesByReason);
        var skip = Assert.Single(result.Skipped);
        Assert.Equal(TerminalBuildRootSkipReason.OwnerLive, skip.Key);
        Assert.Equal(1, skip.Value);
        Assert.Contains("reasons=owner-live:1", result.SummaryLine);
        Assert.True(result.RetainedBytes.LiveOwnerBytes > 0);
        Assert.Equal("build output", File.ReadAllText(Path.Combine(environment.RootPath, "payload")));
        Assert.False(Directory.Exists(Path.Combine(Storage.RootPath, "goal-root-reclaim")));
    }

    private static DateTimeOffset CurrentProcessStart()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);
}
