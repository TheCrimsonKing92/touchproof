using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Collection("IsolatedProcessSpawning")]
public sealed class SoloRepairRemoteFirstCheckTests : RemoteFirstFocusedEvidenceFixture, IDisposable
{
    private const string Identity = "AlphaTests.Executes";
    private const string Companion = "AlphaTests.Second";
    private const string ProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private readonly string _projectDataRoot = SharedTestSupport.CreateTempDirectory();

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_projectDataRoot);

    [Fact]
    public void BothRemoteArmsReproduceTheExactFailureAndRetainTheirOwnReceipts()
    {
        using var scenario = CreateScenario();
        var candidate = CommitCandidate(scenario);
        var (workspace, store) = OpenWorkspace(scenario);
        var request = MakeRequest(scenario, candidate, runBaseline: true, observedRemotely: true);
        var remote = InstallRemote(scenario);
        var local = new LocalRunner();
        var verifier = new GoalAcceptanceVerifier(scenario.Overrides, local.Run);

        var receipt = SoloRepairCheckRunner.Run(workspace, store, verifier, (_, token) => Lease(scenario, token), request);

        Assert.Equal("inherited", receipt.Outcome);
        Assert.True(receipt.LaneEnvironmentVerified);
        Assert.Empty(local.Executions);
        var candidateOffer = AssertOffer(remote, candidate, scenario.Goal);
        var baselineOffer = AssertOffer(remote, scenario.Head, scenario.Goal);
        Assert.Equal(2, remote.Requests.Count);
        Assert.Equal(candidateOffer.Lane, baselineOffer.Lane);
        Assert.NotEqual(candidateOffer.AttemptId, baselineOffer.AttemptId);
        var persisted = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(request.Key, request.ProofIdentity));
        Assert.Equal(receipt.Outcome, persisted.Outcome);
        var candidateTrx = Assert.Single(persisted.CandidateArtifacts!);
        var baselineTrx = Assert.Single(persisted.Artifacts);
        Assert.NotEqual(candidateTrx.Path, baselineTrx.Path);
        Assert.Equal(candidate, TrxRevision(candidateTrx));
        Assert.Equal(scenario.Head, TrxRevision(baselineTrx));
        using var evidence = ReadResult(persisted);
        Assert.Equal("remote-executor=fixture-executor", evidence.RootElement.GetProperty("ReceiptSource").GetString());
        Assert.Equal("remote-executor=fixture-executor", evidence.RootElement.GetProperty("CandidateReceiptSource").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExactRemoteFailureStaysUnresolvedWhenEitherArmDoesNotAttestTools(bool unattestedCandidate)
    {
        using var scenario = CreateScenario();
        var candidate = CommitCandidate(scenario);
        var (workspace, store) = OpenWorkspace(scenario);
        var request = MakeRequest(scenario, candidate, runBaseline: true, observedRemotely: true);
        var remote = InstallRemote(scenario, unattestedRevision: unattestedCandidate ? candidate : scenario.Head);
        var local = new LocalRunner();
        var verifier = new GoalAcceptanceVerifier(scenario.Overrides, local.Run);

        var receipt = SoloRepairCheckRunner.Run(workspace, store, verifier, (_, token) => Lease(scenario, token), request);

        AssertUnresolved(store, request, receipt);
        Assert.Empty(local.Executions);
        AssertOffer(remote, candidate, scenario.Goal);
        AssertOffer(remote, scenario.Head, scenario.Goal);
        var unattestedArtifacts = unattestedCandidate ? receipt.CandidateArtifacts! : receipt.Artifacts;
        var attestedArtifacts = unattestedCandidate ? receipt.Artifacts : receipt.CandidateArtifacts!;
        Assert.Empty(unattestedArtifacts);
        Assert.Equal(unattestedCandidate ? scenario.Head : candidate, TrxRevision(Assert.Single(attestedArtifacts)));
    }

    [Fact]
    public void ZeroExecutedRemoteReceiptsFallBackToSeparateLocalBuildsAndStayUnresolved()
    {
        using var scenario = CreateScenario();
        var candidate = CommitCandidate(scenario);
        var (workspace, store) = OpenWorkspace(scenario);
        var request = MakeRequest(scenario, candidate, runBaseline: true, observedRemotely: true);
        var remote = InstallRemote(scenario, executed: 0);
        var local = new LocalRunner();
        var verifier = new GoalAcceptanceVerifier(scenario.Overrides, local.Run);
        string? slotArtifacts = null;

        var receipt = SoloRepairCheckRunner.Run(workspace, store, verifier, (_, token) =>
        {
            var lease = Lease(scenario, token);
            slotArtifacts = lease.Environment.ArtifactsPath;
            return lease;
        }, request);

        AssertOffer(remote, candidate, scenario.Goal);
        AssertOffer(remote, scenario.Head, scenario.Goal);
        Assert.Equal(2, remote.Requests.Count);
        Assert.Equal(2, local.Executions.Count);
        Assert.Equal(slotArtifacts, Assert.Single(local.Builds, build => build.Revision == candidate).Artifacts);
        var baselineBuild = Assert.Single(local.Builds, build => build.Revision == scenario.Head);
        Assert.NotEqual(slotArtifacts, baselineBuild.Artifacts);
        AssertUnresolved(store, request, receipt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkippedLocalCaseStaysUnresolved(bool remoteFirstWithoutExecutor)
    {
        using var scenario = CreateScenario();
        if (remoteFirstWithoutExecutor)
            File.WriteAllText(scenario.ConfigurationPath,
                """{"executors":[],"lanes":[],"focusedEvidence":{"mode":"remote-first"}}""");
        else
            scenario.Configure("off");
        var remote = InstallRemote(scenario);
        var (workspace, store) = OpenWorkspace(scenario);
        var request = MakeRequest(scenario, scenario.Head, observedRemotely: true);
        var local = new LocalRunner();

        var receipt = SoloRepairCheckRunner.Run(workspace, store, new GoalAcceptanceVerifier(scenario.Overrides, local.Run),
            (_, token) => Lease(scenario, token), request);

        Assert.Empty(remote.Requests);
        Assert.Equal(scenario.Head, Assert.Single(local.Executions));
        if (remoteFirstWithoutExecutor)
            Assert.Contains(scenario.Health(), row => row.Outcome == RemoteLaneOutcomeCode.ShadowSkippedNoExecutor);
        AssertUnresolved(store, request, receipt);
    }

    [Fact]
    public void LocalExactFailureRecordsLocalHostAsItsReceiptSource()
    {
        using var scenario = CreateScenario();
        scenario.Configure("off");
        var (workspace, store) = OpenWorkspace(scenario);
        var request = MakeRequest(scenario, scenario.Head);
        var local = new LocalRunner(fails: true);

        var receipt = SoloRepairCheckRunner.Run(workspace, store, new GoalAcceptanceVerifier(scenario.Overrides, local.Run),
            (_, token) => Lease(scenario, token), request);

        Assert.Equal(scenario.Head, Assert.Single(local.Executions));
        Assert.Equal("failed", receipt.Outcome);
        Assert.True(receipt.LaneEnvironmentVerified);
        var persisted = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(request.Key, request.ProofIdentity));
        using var evidence = ReadResult(persisted);
        Assert.Equal("local-host", evidence.RootElement.GetProperty("ReceiptSource").GetString());
    }

    [Fact]
    public void CombinedRepairCheckForwardsTheBatchGoalId()
    {
        using var scenario = CreateScenario();
        scenario.Configure("off");
        var candidate = CommitCandidate(scenario);
        var (workspace, store) = OpenWorkspace(scenario);
        var first = MakeRequest(scenario, candidate) with { GoalId = null };
        var second = MakeRequest(scenario, candidate, identity: Companion) with { GoalId = null };
        var batch = Assert.Single(SoloRepairCheckBatch.Plan(scenario.Goal.Value, [first, second],
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha)));
        var local = new LocalRunner(fails: true);
        var verifier = new RecordingVerifier(new GoalAcceptanceVerifier(scenario.Overrides, local.Run));

        var receipt = SoloRepairCheckRunner.RunBatch(workspace, store, verifier, (_, token) => Lease(scenario, token), batch);

        Assert.Equal("completed", receipt.Outcome);
        Assert.Equal((scenario.Goal, batch.CombinedRequest), Assert.Single(verifier.Runs));
        Assert.All(batch.Members, member =>
        {
            Assert.Equal(scenario.Goal.Value, member.Request.GoalId);
            Assert.Equal("failed", store.ReadVerifiedCheck(member.Request.Key, member.Request.ProofIdentity)?.Outcome);
        });
    }

    private static string CommitCandidate(Scenario scenario)
    {
        AssertGit(scenario.Root, "checkout", "-b", "candidate");
        File.WriteAllText(Path.Combine(scenario.Root, Path.GetDirectoryName(Project)!, "AlphaTests.cs"),
            """
            public class AlphaTests
            {
                [Xunit.Fact] public void Executes() { }
                [Xunit.Fact] public void Second() { }
            }
            """);
        AssertGit(scenario.Root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
            "-c", "commit.gpgsign=false", "commit", "-am", "candidate");
        return GoalWorktrees.ResolveRequiredRef(scenario.Root, "HEAD");
    }

    private static void AssertGit(string root, params string[] args)
    {
        var result = GitCli.Run(root, args);
        Assert.True(result.Succeeded, result.Error);
    }

    private (OrchestratorWorkspace Workspace, SoloBaselineRepairStore Store) OpenWorkspace(Scenario scenario)
    {
        File.Move(scenario.ConfigurationPath, RemoteLaneExecutorConfiguration.ResolveStorePath(scenario.Root));
        scenario.Overrides.RemoteLaneExecutorConfigurationPathForTests = null;
        scenario.Overrides.BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(scenario.Root, ".orchestrator", "build"));
        var workspace = OrchestratorWorkspace.ForProject("solo-repair-test", scenario.Root, integrationBranch: "main",
            dataRootDirectory: _projectDataRoot);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        _ = StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        AgentCatalogStore.Save(workspace.AgentCatalogPath, AgentCatalog.Default());
        return (workspace, new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName)));
    }

    private static SoloRepairCheckRequest MakeRequest(Scenario scenario, string candidate, bool runBaseline = false,
        bool observedRemotely = false, string identity = Identity)
    {
        var filter = $"FullyQualifiedName~{identity}";
        var path = Path.Combine(scenario.Root, ".orchestrator", "remote-lanes", "original.trx");
        List<SoloAcceptanceArtifact> originalArtifacts = [];
        if (observedRemotely)
        {
            WriteTrx(path, candidate, "Failed", [identity], executed: 1);
            originalArtifacts.Add(new(path, SoloBaselineRepairStore.Digest(File.ReadAllBytes(path))));
        }
        var finding = new SoloRepairFinding(candidate, scenario.Head, scenario.Head, "original check", identity, Project,
            $"{Project}: {filter}", FocusedEvidenceManifestChecks.FocusedTestCheckName(GoalAcceptanceVerifier.ProjectLabel(Project), filter),
            false, "original-attempt", null, originalArtifacts, [], "needs attribution");
        return new(identity, finding, candidate, scenario.Head, runBaseline, false,
            SoloBaselineRepairStore.FocusedProofIdentity(identity, finding, candidate, scenario.Head, runBaseline, false),
            scenario.Goal.Value);
    }

    private static FakeRemoteLaneExecutor InstallRemote(Scenario scenario, int executed = 1, string? unattestedRevision = null)
    {
        var executor = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) =>
            {
                var path = Path.Combine(scenario.Root, ".orchestrator", "fixture-remote", request.VerifyingCommitSha, "same-name.trx");
                WriteTrx(path, request.VerifyingCommitSha, "Failed", [Identity], executed);
                var handle = new FakeRemoteLaneExecutor.Handle(scenario.Clock.GetUtcNow());
                handle.Publish(new(request.ExecutorId, request.Lane, request.FilterHash, request.VerifyingCommitSha,
                    request.CandidateTreeSha, request.MainSha, request.ManifestIdentity, 1, [path])
                {
                    LaneToolResolution = request.VerifyingCommitSha == unattestedRevision ? null : new()
                    {
                        DotnetPath = @"C:\executor\tools\dotnet.exe",
                        GitPath = @"C:\executor\tools\git.exe",
                        PwshPath = @"C:\executor\tools\pwsh.exe"
                    }
                });
                return Task.FromResult(new RemoteLaneSubmission(handle));
            }
        };
        scenario.Overrides.RemoteLaneExecutorForTests = executor;
        return executor;
    }

    private static RemoteLaneRequest AssertOffer(FakeRemoteLaneExecutor executor, string revision, GoalId goal)
    {
        var offer = Assert.Single(executor.Requests, request => request.VerifyingCommitSha == revision);
        Assert.Equal(goal.Value, offer.GoalId);
        Assert.Equal($"FullyQualifiedName~{Identity}", offer.Filter);
        return offer;
    }

    private static DotnetBuildEnvironmentLease Lease(Scenario scenario, CancellationToken cancellationToken)
    {
        var storage = Assert.IsType<DotnetBuildStorageRoot>(scenario.Overrides.BuildStorageRootForTests);
        var environment = DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0, storageRoot: storage);
        return DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(environment, cancellationToken, timeout: TimeSpan.Zero);
    }

    private static void AssertUnresolved(SoloBaselineRepairStore store, SoloRepairCheckRequest request, SoloRepairCheckReceipt receipt)
    {
        Assert.Equal("unresolved", receipt.Outcome);
        Assert.False(receipt.LaneEnvironmentVerified);
        var persisted = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(request.Key, request.ProofIdentity));
        Assert.Equal("unresolved", persisted.Outcome);
        Assert.False(persisted.LaneEnvironmentVerified);
    }

    private static JsonDocument ReadResult(SoloRepairCheckReceipt receipt) =>
        JsonDocument.Parse(File.ReadAllBytes(Assert.IsType<SoloAcceptanceArtifact>(receipt.Proof).Path));

    private static string? TrxRevision(SoloAcceptanceArtifact artifact) =>
        (string?)XDocument.Load(artifact.Path).Root?.Attribute("revision");

    private static void WriteTrx(string path, string revision, string outcome, string[] identities, int executed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SoloAttributedFailureRouteFixture.WriteTrx(path, passed: false, identities);
        var trx = XDocument.Load(path);
        trx.Root!.SetAttributeValue("revision", revision);
        var counters = trx.Descendants("Counters").Single();
        counters.SetAttributeValue("executed", executed);
        if (outcome == "NotExecuted")
        {
            foreach (var row in trx.Descendants("UnitTestResult"))
            {
                row.SetAttributeValue("outcome", outcome);
                row.Element("Output")?.Remove();
            }
            trx.Descendants("ResultSummary").Single().SetAttributeValue("outcome", "Completed");
            counters.SetAttributeValue("failed", 0);
            counters.SetAttributeValue("notExecuted", identities.Length);
        }
        trx.Save(path);
    }

    private sealed class LocalRunner(bool fails = false)
    {
        internal ConcurrentQueue<(string Revision, string Artifacts)> Builds { get; } = new();
        internal ConcurrentQueue<string> Executions { get; } = new();

        internal Task<GoalAcceptanceVerifier.CommandResult> Run(string[] args, string directory, CancellationToken _)
        {
            if (args is [var host, var assembly, ..] &&
                host.Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(assembly).Equals(ProjectName + ".dll", StringComparison.OrdinalIgnoreCase))
            {
                var revision = GoalWorktrees.ResolveRequiredRef(directory, "HEAD");
                Executions.Enqueue(revision);
                var identities = args.Select((argument, index) => (argument, index))
                    .Where(pair => pair.argument == "--filter-method")
                    .Select(pair => args[pair.index + 1].Trim('*'))
                    .ToArray();
                Assert.NotEmpty(identities);
                var path = Path.Combine(ArgumentValue(args, "--results-directory"), ArgumentValue(args, "--report-trx-filename"));
                WriteTrx(path, revision, fails ? "Failed" : "NotExecuted", identities, fails ? identities.Length : 0);
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(fails ? 1 : 0, fails ? "Failed" : "Skipped"));
            }

            if (args is ["dotnet", "build", ..])
            {
                var artifacts = ArgumentValue(args, "--artifacts-path");
                Builds.Enqueue((GoalWorktrees.ResolveRequiredRef(directory, "HEAD"), artifacts));
                var output = Path.Combine(artifacts, "bin", ProjectName, "debug");
                Directory.CreateDirectory(output);
                File.WriteAllText(Path.Combine(output, ProjectName + ".dll"), "fixture");
                File.WriteAllText(Path.Combine(output, ProjectName + ".exe"), "fixture");
            }

            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
        }

        private static string ArgumentValue(string[] args, string flag)
        {
            var index = Array.IndexOf(args, flag);
            Assert.True(index >= 0 && index + 1 < args.Length,
                $"Expected a value for '{flag}' in command arguments: {JsonSerializer.Serialize(args)}");
            return args[index + 1];
        }
    }

    private sealed class RecordingVerifier(IGoalAcceptanceVerifier verifier) : IGoalAcceptanceVerifier
    {
        internal List<(GoalId? GoalId, string Request)> Runs { get; } = [];

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            Runs.Add((goalId, request));
            return verifier.RunFocusedEvidenceOwnedAsync(worktreePath, goalId, request, executionOwner,
                stableSlotIndex, stableSlotLease, runBaselineArm);
        }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Unexpected full acceptance run.");
    }
}
