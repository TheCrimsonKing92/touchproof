using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each instance owns its roots and registry and only inspects its own process.
public sealed class GoalBuildRootReclaimerOwnerIdentityTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("orphan-owner-").FullName;
    private DotnetBuildStorageRoot Storage => new(Path.Combine(_temp, "isolated"));
    private string Repository => Path.Combine(_temp, "repo");

    [Fact]
    public void Reclaim_RunningPidWithDifferentStartTime_ReclaimsRoot()
    {
        var environment = CreateRoot();
        EditLease(environment, lease =>
            lease["ownerProcessStartedAt"] = TerminalBuildRootOwnerIdentity.CurrentProcessStartedAt.AddTicks(-1));

        var result = Reclaim();

        AssertReclaimed(environment, result);
        Assert.Contains("start-time mismatch", Assert.Single(result.Targets).OwnershipObservation);
    }

    [Fact]
    public void Reclaim_OwnerGone_ReclaimsRoot()
    {
        var environment = CreateRoot();
        EditLease(environment, lease => lease["ownerProcessId"] = int.MaxValue);

        var result = Reclaim((pid, startedAt) => TerminalBuildRootOwnerIdentity.Inspect(pid, startedAt, (observedPid, _) =>
        {
            Assert.Equal(int.MaxValue, observedPid);
            return new(TerminalBuildRootOwnerIdentity.ProcessState.Absent, Detail: "does not exist");
        }));

        AssertReclaimed(environment, result);
        Assert.Contains("does not exist", Assert.Single(result.Targets).OwnershipObservation);
    }

    [Theory]
    [InlineData("live", "start time matches")]
    [InlineData("unknown", "could not be verified")]
    public void Reclaim_LiveOrUnknownOwner_KeepsRoot(string owner, string evidence)
    {
        var environment = CreateRoot();
        var leaseBefore = File.ReadAllText(environment.LeaseMetadataPath!);

        var result = Reclaim((pid, startedAt) => owner == "unknown"
            ? TerminalBuildRootOwnerIdentity.Inspect(pid, startedAt, (_, _) =>
                new(TerminalBuildRootOwnerIdentity.ProcessState.Unverifiable, Detail: "denied"))
            : TerminalBuildRootOwnerIdentity.Inspect(pid, startedAt));

        AssertKept(environment, leaseBefore, result);
        Assert.Contains(evidence, Assert.Single(result.Targets).OwnershipObservation);
    }

    [Fact]
    public void Reclaim_UnresolvedLegacyOwner_KeepsRoot()
    {
        var environment = CreateRoot();
        EditLease(environment, lease => Assert.True(lease.Remove("ownerProcessStartedAt")));
        var leaseBefore = File.ReadAllText(environment.LeaseMetadataPath!);

        var result = Reclaim((_, _) => throw new InvalidOperationException("Unresolved ownership cannot be inspected."));

        AssertKept(environment, leaseBefore, result);
        Assert.Equal("lease-unreadable", Assert.Single(result.Targets).Reason);
    }

    [Theory]
    [InlineData("ownerProcessId")]
    [InlineData("ownerProcessStartedAt")]
    [InlineData("lastUsedAt")]
    [InlineData("machineName")]
    public void Reclaim_LeaseChangesBetweenReads_KeepsRoot(string property)
    {
        var environment = CreateRoot();
        var startedAt = TerminalBuildRootOwnerIdentity.CurrentProcessStartedAt;
        var inspections = new List<(int Pid, DateTimeOffset? StartedAt)>();
        var expectedLease = File.ReadAllText(environment.LeaseMetadataPath!);
        JsonNode replacement = property switch
        {
            "ownerProcessId" => JsonValue.Create(int.MaxValue),
            "ownerProcessStartedAt" => JsonValue.Create(startedAt.AddTicks(-1)),
            "lastUsedAt" => JsonValue.Create(startedAt.AddDays(-1)),
            "machineName" => JsonValue.Create("changed machine"),
            _ => throw new ArgumentOutOfRangeException(nameof(property))
        };

        var result = Reclaim((pid, recorded) =>
        {
            inspections.Add((pid, recorded));
            if (inspections.Count == 1)
            {
                EditLease(environment, lease => lease[property] = replacement);
                expectedLease = File.ReadAllText(environment.LeaseMetadataPath!);
            }
            return new(TerminalBuildRootOwnerLiveness.Gone, "owner gone at both reads");
        });

        AssertKept(environment, expectedLease, result);
        Assert.Equal(2, inspections.Count);
        Assert.Equal((Environment.ProcessId, (DateTimeOffset?)startedAt), inspections[0]);
        Assert.Equal((property == "ownerProcessId" ? int.MaxValue : Environment.ProcessId,
            (DateTimeOffset?)(property == "ownerProcessStartedAt" ? startedAt.AddTicks(-1) : startedAt)), inspections[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reclaim_InspectionChangesBetweenReads_KeepsRoot(bool livenessChanges)
    {
        var environment = CreateRoot();
        var leaseBefore = File.ReadAllText(environment.LeaseMetadataPath!);
        var inspections = 0;

        var result = Reclaim((_, _) =>
        {
            if (++inspections == 1)
                return new(TerminalBuildRootOwnerLiveness.Gone, "first observation");
            return livenessChanges
                ? new(TerminalBuildRootOwnerLiveness.Mismatched, "first observation")
                : new(TerminalBuildRootOwnerLiveness.Gone, "second observation");
        });

        Assert.Equal(2, inspections);
        AssertKept(environment, leaseBefore, result);
    }

    [Fact]
    public void Reclaim_LeaseUnreadableAtRevalidation_KeepsRoot()
    {
        var environment = CreateRoot();
        var inspections = 0;

        var result = Reclaim((_, _) =>
        {
            inspections++;
            File.WriteAllText(environment.LeaseMetadataPath!, "{");
            return new(TerminalBuildRootOwnerLiveness.Gone, "first observation");
        });

        Assert.Equal(1, inspections);
        AssertKept(environment, "{", result);
    }

    private DotnetBuildEnvironment CreateRoot()
    {
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(
            new GoalId("aaaa0001000000000000000000000000"), "acceptance", storageRoot: Storage, repositoryRoot: Repository);
        File.WriteAllText(Path.Combine(environment.RootPath, "payload"), "build output");
        return environment;
    }

    private GoalBuildRootReclaimResult Reclaim(Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspect = null)
    {
        var db = Path.Combine(_temp, "state.db");
        var index = GoalBuildRootFixture.IndexExistingRoots(db, Storage);
        return new GoalBuildRootReclaimer(Storage, new OwnedRunRootRegistry(db), Repository, inspect)
            .Reclaim(new HashSet<string>(), 25, index, index.ReadAll(Storage),
                SystemGoalBuildRootFileSystem.Instance);
    }

    private static void AssertKept(DotnetBuildEnvironment environment, string lease, GoalBuildRootReclaimResult result)
    {
        Assert.Empty(result.ReclaimedRoots);
        Assert.Empty(result.Failures);
        Assert.Equal(BuildRootReclaimOutcome.Kept, Assert.Single(result.Targets).Outcome);
        Assert.Equal(lease, File.ReadAllText(environment.LeaseMetadataPath!));
        Assert.Equal("build output", File.ReadAllText(Path.Combine(environment.RootPath, "payload")));
    }

    private static void AssertReclaimed(DotnetBuildEnvironment environment, GoalBuildRootReclaimResult result)
    {
        Assert.Equal(environment.RootPath, Assert.Single(result.ReclaimedRoots));
        Assert.Empty(result.Failures);
        Assert.False(Directory.Exists(environment.RootPath));
    }

    private static void EditLease(DotnetBuildEnvironment environment, Action<JsonObject> edit)
    {
        var path = environment.LeaseMetadataPath!;
        var lease = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(lease);
        File.WriteAllText(path, lease.ToJsonString());
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);
}
