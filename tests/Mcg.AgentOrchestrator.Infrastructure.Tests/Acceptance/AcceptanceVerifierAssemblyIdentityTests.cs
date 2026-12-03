using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests;

// Parallel-safe: each case owns its filesystem tree and uses no shared mutable process state.
public sealed class AcceptanceVerifierAssemblyIdentityTests : IDisposable
{
    private const string IdentityProperty = "verifierAssemblyIdentity";
    private static readonly JsonSerializerOptions MetadataJson = new(JsonSerializerDefaults.Web);
    private readonly string _root = Directory.CreateTempSubdirectory("verifier-identity-").FullName;

    [Fact]
    public void Attempt_hashes_loaded_assemblies_even_with_candidate_dlls_present()
    {
        var candidate = NewCandidate();
        var executionDirectory = Directory.CreateDirectory(Path.Combine(_root, "candidate")).FullName;
        var configDirectory = Directory.CreateDirectory(Path.Combine(executionDirectory, "config")).FullName;
        File.WriteAllText(Path.Combine(configDirectory, "acceptance-manifest.json"), """
            { "version": 1, "checks": [{ "name": "check", "type": "command", "command": "git", "arguments": ["diff", "--check"] }] }
            """);
        var app = typeof(ConductorParallelAcceptanceAttemptCoordinator).Assembly;
        var infrastructure = typeof(GoalAcceptanceVerifier).Assembly;
        var appDecoy = Path.Combine(executionDirectory, Path.GetFileName(app.Location));
        var infrastructureDecoy = Path.Combine(executionDirectory, Path.GetFileName(infrastructure.Location));
        File.WriteAllText(appDecoy, "candidate App decoy");
        File.WriteAllText(infrastructureDecoy, "candidate Infrastructure decoy");

        var secondHost = new AssemblyLoadContext("alternate-verifier-fixture", isCollectible: true);
        try
        {
            // These file-backed fixtures supply different loaded images through the same capture path.
            var otherApp = secondHost.LoadFromAssemblyPath(typeof(AgentOrchestratorKernel).Assembly.Location);
            var otherInfrastructure = secondHost.LoadFromAssemblyPath(typeof(AcceptanceVerifierAssemblyIdentityTests).Assembly.Location);
            var first = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(_root, "first-host"), TrunkBranchName.Default, executionDirectory);
            var second = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(_root, "second-host"), TrunkBranchName.Default, executionDirectory,
                verifierAssembliesForTests: (otherApp, otherInfrastructure));
            var firstAttempt = PersistAndRead(first, candidate);
            var secondAttempt = PersistAndRead(second, candidate);
            Assert.Equal((candidate.BranchHeadSha, candidate.MainHeadSha),
                (firstAttempt.BranchHeadSha, firstAttempt.MainHeadSha));
            Assert.Equal((firstAttempt.BranchHeadSha, firstAttempt.MainHeadSha),
                (secondAttempt.BranchHeadSha, secondAttempt.MainHeadSha));

            var firstIdentity = Assert.IsType<AcceptanceVerifierAssemblyIdentity>(firstAttempt.VerifierAssemblyIdentity);
            var secondIdentity = Assert.IsType<AcceptanceVerifierAssemblyIdentity>(secondAttempt.VerifierAssemblyIdentity);
            AssertEntry(firstIdentity.App, app);
            AssertEntry(firstIdentity.Infrastructure, infrastructure);
            AssertEntry(secondIdentity.App, otherApp);
            AssertEntry(secondIdentity.Infrastructure, otherInfrastructure);
            Assert.NotEqual(firstIdentity.App.Sha256, secondIdentity.App.Sha256);
            Assert.NotEqual(firstIdentity.Infrastructure.Sha256, secondIdentity.Infrastructure.Sha256);
            Assert.DoesNotContain(HashFile(appDecoy), new[] { firstIdentity.App.Sha256, secondIdentity.App.Sha256 });
            Assert.DoesNotContain(HashFile(infrastructureDecoy),
                new[] { firstIdentity.Infrastructure.Sha256, secondIdentity.Infrastructure.Sha256 });
        }
        finally
        {
            secondHost.Unload();
        }
    }

    [Fact]
    public void Attempt_with_pathless_assembly_persists_unknown_hash_and_readable_version()
    {
        var app = typeof(ConductorParallelAcceptanceAttemptCoordinator).Assembly;
        var infrastructure = typeof(GoalAcceptanceVerifier).Assembly;
        var loadContext = new AssemblyLoadContext("pathless-verifier-fixture", isCollectible: true);
        try
        {
            using var stream = File.OpenRead(app.Location);
            var pathless = loadContext.LoadFromStream(stream);
            Assert.Equal(string.Empty, pathless.Location);
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                _root, TrunkBranchName.Default, verifierAssembliesForTests: (pathless, infrastructure));

            var attempt = PersistAndRead(coordinator, NewCandidate());
            var identity = Assert.IsType<AcceptanceVerifierAssemblyIdentity>(attempt.VerifierAssemblyIdentity);
            Assert.Equal("unknown", identity.App.Sha256);
            Assert.Contains("location", identity.App.Sha256Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(InformationalVersion(app), identity.App.InformationalVersion);
            Assert.Null(identity.App.InformationalVersionReason);
            AssertEntry(identity.Infrastructure, infrastructure);
        }
        finally
        {
            loadContext.Unload();
        }
    }

    [Fact]
    public void Capture_without_informational_version_records_a_reason()
    {
        var app = AssemblyBuilder.DefineDynamicAssembly(new("VersionlessVerifier"), AssemblyBuilderAccess.RunAndCollect);
        var infrastructure = typeof(GoalAcceptanceVerifier).Assembly;

        var identity = AcceptanceVerifierAssemblyIdentity.Capture(app, infrastructure);

        Assert.Equal("unknown", identity.App.InformationalVersion);
        Assert.Contains("attribute", identity.App.InformationalVersionReason, StringComparison.OrdinalIgnoreCase);
        AssertEntry(identity.Infrastructure, infrastructure);
    }

    [Theory]
    [InlineData(false, nameof(FileNotFoundException))]
    [InlineData(true, nameof(IOException))]
    public void Hash_of_unreadable_assembly_file_is_unknown_with_reason(bool locked, string expectedReason)
    {
        var path = Path.Combine(_root, "unavailable.dll");
        using (var fileLock = locked ? new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) : null)
        {
            var (hash, reason) = AcceptanceVerifierAssemblyIdentity.ReadSha256(() => path);

            Assert.Equal("unknown", hash);
            Assert.Contains(expectedReason, reason, StringComparison.Ordinal);
        }
        if (locked)
        {
            var (hash, reason) = AcceptanceVerifierAssemblyIdentity.ReadSha256(() => path);
            Assert.Equal(HashFile(path), hash);
            Assert.Null(reason);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_attempt_loads_with_unrecorded_identity(bool explicitNull)
    {
        var candidate = NewCandidate();
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(_root, TrunkBranchName.Default);
        var current = PersistAndRead(coordinator, candidate);
        Assert.NotNull(current.VerifierAssemblyIdentity);

        var json = ReadMetadata(current);
        Assert.True(json.Remove(IdentityProperty));
        if (explicitNull)
            json[IdentityProperty] = null;
        File.WriteAllText(current.MetadataPath, json.ToJsonString());

        var legacy = ReadLatest(coordinator, candidate);
        Assert.Equal(current.AttemptId, legacy.AttemptId);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, legacy.Outcome);
        Assert.Null(legacy.VerifierAssemblyIdentity);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("populated")]
    [InlineData("unknown")]
    public void Claim_and_adoption_preserve_identity_without_using_it(string identityState)
    {
        const int firstGeneration = int.MaxValue;
        const int successorGeneration = firstGeneration - 1;
        var now = new DateTimeOffset(2026, 9, 5, 4, 5, 0, TimeSpan.Zero);
        var holder = Assert.IsType<SpawnProcessIdentity>(AcceptanceHolderIdentity.Capture(Environment.ProcessId));
        var candidate = NewCandidate();
        AcceptanceVerifierAssemblyIdentity? expectedIdentity = null;
        var launcher = new ConductorParallelAcceptanceAttemptCoordinator(
            _root, TrunkBranchName.Default, utcNow: () => now, conductorGenerationId: firstGeneration,
            launchOwnedProcess: launch =>
            {
                var json = ReadMetadata(launch.Attempt);
                var populated = Assert.IsType<AcceptanceVerifierAssemblyIdentity>(launch.Attempt.VerifierAssemblyIdentity);
                Assert.NotNull(json[IdentityProperty]);
                var unknown = new AcceptanceVerifierAssemblyEntry("unknown", "unknown", "version unavailable", "file unavailable");
                expectedIdentity = identityState switch
                {
                    "absent" => null,
                    "populated" => populated,
                    "unknown" => new(unknown, unknown),
                    _ => throw new ArgumentOutOfRangeException(nameof(identityState))
                };
                if (expectedIdentity is null)
                    Assert.True(json.Remove(IdentityProperty));
                else
                    json[IdentityProperty] = JsonSerializer.SerializeToNode(expectedIdentity, MetadataJson);
                File.WriteAllText(launch.Attempt.MetadataPath, json.ToJsonString());
                return new(holder.ProcessId, holder.StartedAt, holder.ImagePath);
            });

        var started = launcher.Evaluate(candidate, ConductorAutonomyPolicy.Permissive, UnexpectedRun);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, started.Kind);
        var claimed = ReadLatest(launcher, candidate);
        Assert.Equal(started.Attempt.AttemptId, claimed.AttemptId);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, claimed.Outcome);
        Assert.Equal(holder.ProcessId, claimed.OwnerProcessId);
        Assert.Equal(holder.StartedAt, claimed.OwnerProcessStartedAt);
        Assert.Equal(holder.ImagePath, claimed.OwnerExecutablePath);
        Assert.Equal(expectedIdentity, claimed.VerifierAssemblyIdentity);

        var baselineBinding = AcceptanceHolderBinding.For(claimed with { VerifierAssemblyIdentity = null });
        var binding = AcceptanceHolderBinding.For(claimed);
        Assert.Equal(baselineBinding.JobName, binding.JobName);
        Assert.Equal(baselineBinding.LeasePath, binding.LeasePath);
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, AcceptanceHolderIdentity.Classify(
            claimed.OwnerProcessId, claimed.OwnerProcessStartedAt, claimed.OwnerExecutablePath));

        bool IsAlive(int pid) => pid == holder.ProcessId;
        Assert.True(ConductorOrphanGateAttemptAdoption.ShouldAdopt(claimed, successorGeneration, IsAlive, _ => false));
        Assert.False(ConductorOrphanGateAttemptAdoption.ShouldAdopt(claimed, firstGeneration, IsAlive, _ => false));
        Assert.False(ConductorOrphanGateAttemptAdoption.ShouldAdopt(claimed, successorGeneration, IsAlive, _ => false,
            _ => SpawnTrackedProcessStatus.DeadOrRecycled));
        Assert.True(ConductorOrphanGateAttemptAdoption.NeedsAdoptionRecord(claimed, successorGeneration));

        var successor = new ConductorParallelAcceptanceAttemptCoordinator(
            _root, TrunkBranchName.Default, utcNow: () => now.AddMinutes(30), isProcessAlive: IsAlive,
            conductorGenerationId: successorGeneration,
            launchOwnedProcess: _ => throw new InvalidOperationException("The successor must adopt the existing attempt."));
        var adopted = successor.Evaluate(candidate, ConductorAutonomyPolicy.Permissive, UnexpectedRun);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running, adopted.Kind);
        var persisted = ReadLatest(successor, candidate);
        Assert.Equal(claimed.AttemptId, persisted.AttemptId);
        Assert.Equal(successorGeneration, persisted.AdoptedByGenerationId);
        Assert.Equal(expectedIdentity, persisted.VerifierAssemblyIdentity);
        Assert.False(ConductorOrphanGateAttemptAdoption.NeedsAdoptionRecord(persisted, successorGeneration));
    }

    public void Dispose() => BoundedDirectoryRemoval.Remove(_root, []);

    private static ConductorParallelAcceptanceCandidate NewCandidate() =>
        ConductorParallelAcceptanceCandidate.Create(new AgentOrchestratorKernel().CreateGoal("Record verifier provenance"),
            0, ["src/Widget.cs"], "candidate-branch", "candidate-main");

    private static ConductorParallelAcceptanceAttempt PersistAndRead(
        ConductorParallelAcceptanceAttemptCoordinator coordinator, ConductorParallelAcceptanceCandidate candidate)
    {
        var created = coordinator.CreateAttemptForTests(candidate);
        var persisted = ReadLatest(coordinator, candidate);
        Assert.Equal(created.AttemptId, persisted.AttemptId);
        return persisted;
    }

    private static ConductorParallelAcceptanceAttempt ReadLatest(
        ConductorParallelAcceptanceAttemptCoordinator coordinator, ConductorParallelAcceptanceCandidate candidate) =>
        Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(candidate.Goal.Id.Value));

    private static JsonObject ReadMetadata(ConductorParallelAcceptanceAttempt attempt) =>
        Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(attempt.MetadataPath)));

    private static void AssertEntry(AcceptanceVerifierAssemblyEntry entry, Assembly assembly)
    {
        Assert.Equal(HashFile(assembly.Location), entry.Sha256);
        Assert.Equal(InformationalVersion(assembly), entry.InformationalVersion);
        Assert.Null(entry.Sha256Reason);
        Assert.Null(entry.InformationalVersionReason);
    }

    private static string InformationalVersion(Assembly assembly) =>
        Assert.IsType<AssemblyInformationalVersionAttribute>(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()).InformationalVersion;

    private static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static ConductorParallelAcceptanceRunResult UnexpectedRun(
        ConductorParallelAcceptanceCandidate candidate, ConductorAutonomyPolicy policy,
        DotnetBuildEnvironmentLease? lease, CancellationToken cancellationToken, AcceptanceRunExecutionOptions options) =>
        throw new InvalidOperationException("A simulated holder must not execute acceptance.");
}
