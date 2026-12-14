using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloAttributedFailureRouteFixture;

// Parallel-safe. Each repair owns its checkout, database, helper process, and verifier captures.
public sealed class SoloRepairZeroSelectionTests
{
    private const string Missing = "Sample.Tests.SoloTests.MissingTest";

    [Fact]
    public void RealInfrastructureSource_PinsMtpTestRunnerScriptTestsClassMethodSelection()
    {
        const string method = nameof(MtpTestRunnerScriptTests.MtpPartitionBuildFailureIsLoudAndNeverLaunchesStaleRunner);
        var result = SoloRepairSelectionProbe.Probe(InfrastructureTestSupport.FindRepositoryRoot(),
            AcceptancePolicyShardPlanner.InfrastructureTestsProject, $"MtpTestRunnerScriptTests.{method}", TimeSpan.FromMinutes(2));

        Assert.Equal(SoloRepairSelectionOutcome.Matched, result.Outcome);
        Assert.Equal(new[] { "--filter-class", "MtpTestRunnerScriptTests", "--filter-method", $"*.{method}" }, result.FilterArguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZeroSelection_WritesNamedUnresolvedReceiptWithoutLaunchingVerifier(bool batch)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        CommitRunnerModule(fixture);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var missing = Request(fixture, Missing);
        var matching = Request(fixture, First);
        var verifier = new FocusedVerifier(fixture.Root, [matching], passed: true);

        Run(workspace, store, verifier, batch, missing, matching);

        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadCheck(missing.Key));
        Assert.Equal("unresolved", receipt.Outcome);
        Assert.Equal(SoloRepairCheckReason.ZeroSelection, receipt.Reason);
        Assert.Contains(Project, receipt.Detail, StringComparison.Ordinal);
        Assert.Contains($"FullyQualifiedName~{Missing}", receipt.Detail, StringComparison.Ordinal);
        Assert.Equal("not-executed", receipt.Timing?.Candidate.Status);
        if (batch)
        {
            Assert.Equal(matching.Finding.Request, Assert.Single(verifier.Requests));
            Assert.Equal("passed", store.ReadVerifiedCheck(matching.Key, matching.ProofIdentity)?.Outcome);
        }
        else
        {
            Assert.Empty(verifier.Requests);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void MatchingSelection_LaunchesVerifierAndRecordsItsOutcome(bool batch, bool passed)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        CommitRunnerModule(fixture);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var selected = Request(fixture, First);
        var companion = Request(fixture, Long);
        var verifier = new FocusedVerifier(fixture.Root, [selected, companion], passed);

        Run(workspace, store, verifier, batch, selected, companion);

        Assert.Equal(batch ? $"{selected.Finding.Request}; {companion.Finding.Request}" : selected.Finding.Request,
            Assert.Single(verifier.Requests));
        foreach (var request in batch ? new[] { selected, companion } : [selected])
        {
            var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(request.Key, request.ProofIdentity));
            Assert.Equal(passed ? "passed" : "failed", receipt.Outcome);
            Assert.Null(receipt.Reason);
        }
    }

    [Fact]
    public void ZeroSelectionReason_RoundTripsAndStoreTreatsItAsUnresolved()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var store = OpenStore(SoloRepairWorkflowTests.Workspace(fixture));
        var candidate = fixture.Context.CandidateSha;
        var main = fixture.Context.MainSha;
        var finding = Request(fixture, Missing).Finding with { Candidate = main };

        foreach (SoloRepairCheckReason? reason in new SoloRepairCheckReason?[] { SoloRepairCheckReason.ZeroSelection, null })
        {
            var goal = reason?.ToString() ?? "legacy";
            var legacyRequest = SoloBaselineRepairStore.AttributionRequests(goal, finding, candidate, main)[^1];
            var (key, allowCandidatePass) = legacyRequest;
            var identity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidate, main, true, allowCandidatePass);
            var receipt = new SoloRepairCheckReceipt("unresolved", "No selected test executed.", []) { Reason = reason };
            var root = store.ResultDirectory(key);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "focused-result.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SoloRepairVerifierResult(identity, receipt, ProjectBound: true));
            File.WriteAllBytes(path, bytes);
            var digest = SoloBaselineRepairStore.Digest(bytes);
            receipt = receipt with { Proof = new(path, digest) };

            Assert.True(store.TryClaimCheck(key));
            store.RecordCheckExecution(key, receipt);
            store.CompleteCheck(key, receipt);

            using var envelope = JsonDocument.Parse(bytes);
            var envelopeReceipt = envelope.RootElement.GetProperty("Receipt");
            if (reason.HasValue)
                Assert.Equal("zero-selection", envelopeReceipt.GetProperty("Reason").GetString());
            else
                Assert.False(envelopeReceipt.TryGetProperty("Reason", out _));

            AssertUnresolved(store.ReadCheck(key), reason);
            AssertUnresolved(SoloBaselineRepairStore.ReadVerifierResult(path, root, identity, digest), reason);
            AssertUnresolved(store.ReadVerifiedCheck(key, identity), reason);
            Assert.Equal(legacyRequest, store.ResolveAttributionRequest(goal, finding, candidate, main));
            Assert.False(store.IsEvidenceCurrent(goal, [finding], candidate, main));
        }

        static void AssertUnresolved(SoloRepairCheckReceipt? value, SoloRepairCheckReason? reason)
        {
            var receipt = Assert.IsType<SoloRepairCheckReceipt>(value);
            Assert.Equal("unresolved", receipt.Outcome);
            Assert.Equal(reason, receipt.Reason);
        }
    }

    [Fact]
    public void FallbackClassFilter_WithPossibleNamespaceMatch_StaysIndeterminate()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        CommitRunnerModule(fixture);
        File.WriteAllText(Path.Combine(fixture.Repo, Path.GetDirectoryName(Project)!, "Other.cs"), """
            namespace Other.SoloTests.NamespaceMatch;
            public class Tests { [Xunit.Fact] public void Exists() { } }
            """);
        var result = SoloRepairSelectionProbe.Probe(fixture.Repo, Project, "SoloTests.NamespaceMatch", TimeSpan.FromMinutes(2));

        Assert.Equal(new[] { "--filter-class", "*SoloTests.NamespaceMatch*" }, result.FilterArguments);
        Assert.Equal(SoloRepairSelectionOutcome.Indeterminate, result.Outcome);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FallbackClassFilter_WithLinkedNamespaceMatch_LaunchesVerifier(bool batch, bool inherited)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        const string identity = "Sample.Tests.SoloTests.NamespaceMatch";
        const string linkedSource = "tests/Shared/LinkedNamespaceMatch.cs";
        var sourcePath = Path.Combine(fixture.Repo, linkedSource);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, """
            namespace Other.Sample.Tests.SoloTests;
            public class NamespaceMatchCases { [Xunit.Fact] public void Runs() { } }
            """);

        var include = inherited ? "$(MSBuildThisFileDirectory)" + linkedSource : "../Shared/LinkedNamespaceMatch.cs";
        var compile = $"""
            <ItemGroup>
              <Compile Include="{include}" Link="LinkedNamespaceMatch.cs" />
            </ItemGroup>
            """;
        File.WriteAllText(Path.Combine(fixture.Repo, Project), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              {(inherited ? "" : compile)}
            </Project>
            """);
        fixture.Git("add", Project, linkedSource);
        if (inherited)
        {
            File.WriteAllText(Path.Combine(fixture.Repo, "Directory.Build.props"), $"<Project>{compile}</Project>");
            fixture.Git("add", "Directory.Build.props");
        }
        fixture.Git("commit", "-m", "Link a test source outside the project directory");
        CommitRunnerModule(fixture);

        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var selected = Request(fixture, identity);
        var companion = Request(fixture, First);
        var verifier = new FocusedVerifier(fixture.Root, [selected, companion], passed: true);

        Run(workspace, store, verifier, batch, selected, companion);

        // Batch validation searches the project directory, so the linked source requires an individual request.
        var expectedRequests = batch ? new[] { selected.Finding.Request, companion.Finding.Request } : [selected.Finding.Request];
        Assert.Equal(expectedRequests.Order(StringComparer.Ordinal), verifier.Requests.Order(StringComparer.Ordinal));
        Assert.Null(Assert.IsType<SoloRepairCheckReceipt>(store.ReadCheck(selected.Key)).Reason);
    }

    private static void CommitRunnerModule(SoloAttributedFailureRouteFixture fixture)
    {
        var source = Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "scripts");
        var scripts = Directory.CreateDirectory(Path.Combine(fixture.Repo, "scripts")).FullName;
        foreach (var module in new[] { "MtpTestRunner.psm1", "WorkerBuildReceipt.psm1" })
            File.Copy(Path.Combine(source, module), Path.Combine(scripts, module));
        fixture.Git("add", "scripts");
        fixture.Git("commit", "-m", "Add the managed runner's source resolver");
        fixture.Context = fixture.Context with { CandidateSha = fixture.Git("rev-parse", "HEAD") };
    }

    private static SoloRepairCheckRequest Request(SoloAttributedFailureRouteFixture fixture, string identity)
    {
        var (candidate, main) = (fixture.Context.CandidateSha, fixture.Context.MainSha);
        var selector = $"FullyQualifiedName~{identity}";
        var finding = new SoloRepairFinding(candidate, main, main, "original check", identity, Project,
            $"{Project}: {selector}", FocusedEvidenceManifestChecks.FocusedTestCheckName(GoalAcceptanceVerifier.ProjectLabel(Project), selector),
            false, "original-attempt", null, [], [], "needs attribution");
        return new(identity, finding, candidate, main, false, false,
            SoloBaselineRepairStore.FocusedProofIdentity(identity, finding, candidate, main, false, false), fixture.Goal.Id.Value);
    }

    private static SoloBaselineRepairStore OpenStore(OrchestratorWorkspace workspace) =>
        new(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));

    private static void Run(OrchestratorWorkspace workspace, SoloBaselineRepairStore store, FocusedVerifier verifier,
        bool batch, SoloRepairCheckRequest selected, SoloRepairCheckRequest companion)
    {
        if (batch)
        {
            var selection = new SoloRepairCheckBatch(selected.GoalId!,
                [new(selected, Project, [selected.Finding.Request!]), new(companion, Project, [companion.Finding.Request!])]);
            Assert.Equal("completed", SoloRepairCheckRunner.RunBatch(workspace, store, verifier, Acquire, selection).Outcome);
        }
        else
        {
            SoloRepairCheckRunner.Run(workspace, store, verifier, Acquire, selected);
        }

        DotnetBuildEnvironmentLease Acquire(string key, CancellationToken token) =>
            AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);
    }

    private sealed class FocusedVerifier(string root, IReadOnlyList<SoloRepairCheckRequest> selections, bool passed) : IGoalAcceptanceVerifier
    {
        internal List<string> Requests { get; } = [];

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            Requests.Add(request);
            var checks = new List<AcceptanceCheckResult>();
            var coverage = new List<FocusedEvidenceTargetCoverage>();
            foreach (var target in request.Split("; ", StringSplitOptions.None))
            {
                var found = Assert.Single(selections, selection => selection.Finding.Request == target).Finding;
                var trx = Path.Combine(root, Guid.NewGuid().ToString("N") + ".trx");
                WriteTrx(trx, passed, found.Identity);
                var name = found.BaselineCheck!;
                checks.Add(new(name, passed, passed ? 0 : 1, null, TestResultPaths: [trx], ExecutedTestCount: 1,
                    FailingTestIdentities: passed ? [] : [found.Identity], TestProjectPath: found.Project) { LaneToolResolution = new() });
                coverage.Add(new(target, [name]));
            }

            var sha = GoalWorktrees.ResolveRequiredRef(worktreePath, "HEAD");
            var disposition = passed ? FindingEvidenceArmDisposition.Green : FindingEvidenceArmDisposition.Red;
            return Task.FromResult(new FocusedEvidenceRunResult(request, true, passed, "focused", checks, new(coverage),
                [new(FindingEvidenceArm.Candidate, sha, disposition, true, passed, "focused arm", checks)]));
        }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Unexpected full acceptance run.");
    }
}
