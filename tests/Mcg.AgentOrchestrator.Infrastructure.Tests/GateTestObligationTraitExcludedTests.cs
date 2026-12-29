using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private repositories and receipts; console capture is AsyncLocal.
// These tests never replace the global landing git runner or change process environment.
public sealed class GateTestObligationTraitExcludedTests
{
    private const string Reason = "excluded-by-trait:Category=HostIntegration";
    private const string HostSource = """
        public sealed class HostTests
        {
            [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")]
            public void First() { }
            [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")]
            public void Second() { }
        }
        """;
    private const string OptInReason = "excluded-by-trait:Category=AcceptanceOptIn";
    private const string OptInSource = """
        [Xunit.Trait("Category", "AcceptanceOptIn")]
        public sealed class OptInTests
        {
            [Xunit.Fact]
            public void Check() { }
        }
        """;

    [Fact]
    public void HostOnlySelector_RecordsExclusionAndReleasesLandingHold()
    {
        using var fixture = new Fixture(["HostTests"]);
        fixture.WriteAttempt();
        fixture.AssertBaselineHold();

        fixture.BindExecution();
        var result = fixture.Evaluate();

        Assert.Equal(GateTestObligationEvaluator.Outcome.TraitExcluded, result.Outcome);
        AssertExclusion(fixture, result);
        fixture.AssertLanding(result, []);
    }

    [Fact]
    public void HostAndPassedSelectors_ReleaseLandingHold()
    {
        using var fixture = new Fixture(["HostTests", "OrdinaryTests"]);
        fixture.WriteAttempt([("OrdinaryTests.Check", "Passed")]);
        fixture.AssertBaselineHold();

        fixture.BindExecution();
        var result = fixture.Evaluate();

        Assert.Equal(GateTestObligationEvaluator.Outcome.TraitExcluded, result.Outcome);
        AssertExclusion(fixture, result);
        fixture.AssertLanding(result, []);
    }

    [Fact]
    public void HostAndMisspelledSelectors_KeepOnlyMisspelledLandingHold()
    {
        using var fixture = new Fixture(["HostTests", "MisspeltTests"]);
        fixture.WriteAttempt();
        fixture.AssertBaselineHold("HostTests", "MisspeltTests");

        fixture.BindExecution();
        var result = fixture.Evaluate();

        Assert.Equal(GateTestObligationEvaluator.Outcome.SelectorNotFound, result.Outcome);
        Assert.Equal(new[] { "MisspeltTests" }, result.Selectors);
        AssertExclusion(fixture, result);
        fixture.AssertLanding(result, ["MisspeltTests"]);
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("inherited")]
    [InlineData("syntax-error")]
    [InlineData("no-tests")]
    public void UnprovenSource_PreservesSelectorAndLandingHold(string scenario)
    {
        var hostSource = HostSource.Replace("\r\n", "\n", StringComparison.Ordinal);
        var source = scenario switch
        {
            "mixed" => hostSource.Replace(
                "[Xunit.Fact, Xunit.Trait(\"Category\", \"HostIntegration\")]\n    public void Second()",
                "[Xunit.Fact]\n    public void Second()", StringComparison.Ordinal),
            "inherited" => hostSource.Replace("class HostTests", "class HostTests : BaseTests",
                StringComparison.Ordinal) + "\npublic class BaseTests { }",
            "syntax-error" => hostSource + "\npublic class Broken {",
            _ => "[Xunit.Trait(\"Category\", \"HostIntegration\")] public class HostTests { }"
        };
        // Pin the mixed fixture's ordinary test so an ineffective replacement cannot green it.
        if (scenario == "mixed") Assert.Contains("[Xunit.Fact]\n    public void Second()", source);
        using var fixture = new Fixture(["HostTests"], source);
        fixture.WriteAttempt();
        fixture.AssertBaselineHold();

        fixture.BindExecution();
        var result = fixture.Evaluate();

        AssertUnexcludedHold(result, "HostTests");
        fixture.AssertLanding(result, ["HostTests"]);
    }

    [Theory]
    [InlineData("missing-execution")]
    [InlineData("missing-manifest")]
    [InlineData("unreadable-candidate")]
    [InlineData("vstest-filter")]
    public void UnknownAppliedExclusion_PreservesHold(string scenario)
    {
        using var fixture = new Fixture(["HostTests"]);
        fixture.WriteAttempt();
        fixture.AssertBaselineHold();
        if (scenario != "missing-execution") fixture.BindExecution();
        if (scenario == "missing-manifest") File.Delete(fixture.ManifestPath);
        if (scenario == "vstest-filter") fixture.WriteManifest("vstest", ["--filter", "FullyQualifiedName~OtherTests"]);
        if (scenario == "unreadable-candidate")
        {
            Directory.Move(Path.Combine(fixture.WorktreeRoot, ".git"), Path.Combine(fixture.WorktreeRoot, ".git-unreachable"));
            TestClassRenameEvidenceTests.Git(fixture.WorktreeRoot, "init", "-b", "main");
            Assert.False(InfrastructureTestSupport.RunGitProbe(fixture.WorktreeRoot,
                ["cat-file", "-e", $"{fixture.Candidate}^{{commit}}"]).Succeeded);
        }

        AssertUnexcludedHold(fixture.Evaluate(), "HostTests");
    }

    [Fact]
    public void MethodSelector_NullClassProofPreservesHold()
    {
        using var fixture = new Fixture(["HostTests.First"]);
        fixture.WriteAttempt();
        fixture.AssertBaselineHold("HostTests.First");
        fixture.BindExecution();

        AssertUnexcludedHold(fixture.Evaluate(), "HostTests.First");
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("NotExecuted")]
    public void UnsuccessfulOtherSelector_NeverReleasesLandingHold(string outcome)
    {
        using var fixture = new Fixture(["HostTests", "OrdinaryTests"]);
        fixture.WriteAttempt([("OrdinaryTests.Check", outcome)]);
        var baseline = fixture.Evaluate();
        Assert.Equal(GateTestObligationEvaluator.Outcome.Failed, baseline.Outcome);
        fixture.BindExecution();

        var result = fixture.Evaluate();

        Assert.Equal(baseline.Outcome, result.Outcome);
        Assert.Equal(new[] { "OrdinaryTests" }, result.Selectors);
        Assert.Empty(result.TraitExclusions ?? []);
        fixture.AssertLanding(result, ["OrdinaryTests"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PassedCheckAlongsideHostSelector_RegradesRemainingSelectors(bool misspelled)
    {
        using var fixture = new Fixture(misspelled
            ? ["HostTests", "policy check", "MisspeltTests"] : ["HostTests", "policy check"]);
        fixture.WriteAttempt();
        fixture.BindExecution();
        fixture.WriteManifest(includePendingCheck: true);
        fixture.WriteCheckOutcome(true);

        var result = fixture.Evaluate();

        Assert.Equal(misspelled ? GateTestObligationEvaluator.Outcome.SelectorNotFound
            : GateTestObligationEvaluator.Outcome.TraitExcluded, result.Outcome);
        if (misspelled) Assert.Equal(new[] { "MisspeltTests" }, result.Selectors);
        AssertExclusion(fixture, result);
        fixture.AssertLanding(result, misspelled ? ["MisspeltTests"] : []);
    }

    [Theory]
    [InlineData("absent", true)]
    [InlineData("excluded", true)]
    [InlineData("ordinary", false)]
    [InlineData("unproven", false)]
    [InlineData("unfiltered", false)]
    public void MultipleProjects_RequireProofOnlyFromEveryMatchingProject(string scenario, bool excluded)
    {
        var otherSource = scenario switch
        {
            "absent" => "public class OtherTests { [Xunit.Fact] public void Check() { } }",
            "ordinary" => "namespace Other; public class HostTests { [Xunit.Fact] public void Check() { } }",
            "unproven" => "namespace Other; " + HostSource.Replace("class HostTests",
                "class HostTests : BaseTests", StringComparison.Ordinal) + " public class BaseTests { }",
            _ => "namespace Other; " + HostSource
        };
        using var fixture = new Fixture(["HostTests"], additionalProjects:
        [
            ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Other/Mcg.AgentOrchestrator.Infrastructure.Other.Tests.csproj",
                scenario == "unfiltered" ? "public class OtherTests { }" : otherSource),
            (scenario == "unfiltered"
                ? "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj"
                : "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Empty/Mcg.AgentOrchestrator.Infrastructure.Empty.Tests.csproj",
                scenario == "unfiltered" ? otherSource : "public class UnrelatedTests { }")
        ]);
        fixture.WriteAttempt();
        fixture.AssertBaselineHold();
        fixture.BindExecution();

        var result = fixture.Evaluate();

        if (excluded)
        {
            Assert.Equal(GateTestObligationEvaluator.Outcome.TraitExcluded, result.Outcome);
            AssertExclusion(fixture, result);
        }
        else AssertUnexcludedHold(result, "HostTests");
        fixture.AssertLanding(result, excluded ? [] : ["HostTests"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingCheckAlongsideHostSelector_PreservesLandingHold(bool misspelled)
    {
        using var fixture = new Fixture(misspelled
            ? ["HostTests", "policy check", "MisspeltTests"] : ["HostTests", "policy check"]);
        fixture.WriteAttempt();
        fixture.BindExecution();
        fixture.WriteManifest(includePendingCheck: true);

        var result = fixture.Evaluate();

        Assert.Equal(misspelled ? GateTestObligationEvaluator.Outcome.SelectorNotFound
            : GateTestObligationEvaluator.Outcome.Pending, result.Outcome);
        var unresolved = misspelled ? new[] { "MisspeltTests" } : new[] { "policy check" };
        Assert.Equal(unresolved, result.Selectors);
        AssertExclusion(fixture, result);
        fixture.AssertLanding(result, unresolved);
    }

    [Fact]
    public void UnfilteredVstest_OptInClassPreservesSelectorNotFound()
    {
        using var fixture = new Fixture(["OptInTests"], OptInSource);
        fixture.WriteAttempt();
        fixture.WriteManifest("vstest");
        fixture.BindExecution();

        var result = fixture.Evaluate();
        AssertUnexcludedHold(result, "OptInTests");
        fixture.AssertLanding(result, ["OptInTests"]);
    }

    [Fact]
    public void TrainReceipt_AcceptanceOptInClass_GradesTraitExcluded()
    {
        using var fixture = new Fixture(["OptInTests"], OptInSource);
        var candidate = fixture.CommitProductionManifest();
        var settings = AcceptanceGateEngineSettings.Load(fixture.WorktreeRoot);
        Assert.True(settings.EnforceStructuralCoverage);
        Assert.False(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(
            settings.ResolveMtpInvocation(AcceptancePolicyShardPlanner.InfrastructureTestsProject).Arguments,
            "Category=AcceptanceOptIn"));
        var receipt = fixture.WriteTrainReceipt(candidate);

        AssertRevisionExclusion(fixture, candidate, receipt, "OptInTests", OptInReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveAttempt_UsesAcceptanceOptInExclusionFromExecutionManifest(bool excluded)
    {
        using var fixture = new Fixture(["OptInTests"], OptInSource);
        var candidate = fixture.CommitProductionManifest();
        if (excluded)
            File.Copy(Path.Combine(fixture.WorktreeRoot, "config", "acceptance-manifest.json"), fixture.ManifestPath, overwrite: true);
        var attempt = fixture.WriteBoundAttempt(candidate);

        if (excluded)
        {
            AssertRevisionExclusion(fixture, candidate, attempt, "OptInTests", OptInReason);
        }
        else
        {
            var result = fixture.EvaluateRevision(candidate);
            AssertUnexcludedHold(result, "OptInTests");
            Assert.Equal(attempt, result.SourceId);
            fixture.AssertRevisionLanding(candidate, attempt, "OptInTests");
        }
    }

    [Fact]
    public void MtpExactMethodQuery_KeepsAcceptanceOptInTestsSelectable()
    {
        const string method = "Demo.CheckTests.Check";
        const string filter = "FullyQualifiedName~" + method;
        var settings = AcceptanceGateEngineSettings.Load(VerifiedRepositoryRoot.Find());
        var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Type = "dotnet-test",
            Runner = "mtp",
            Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject,
            Arguments = ["--filter", filter],
            FocusedEvidenceTokens = [new(filter, filter, GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Method,
                method, "Demo.CheckTests", ResolvedMethodOwner: "Demo.CheckTests")]
        };
        var root = Path.GetTempPath();
        var environment = new DotnetBuildEnvironment("", root, root, "", [], "");
        var telemetry = new GoalAcceptanceVerifier.DotnetTestTelemetry([Path.Combine(root, "probe.trx")], []);

        var arguments = AcceptanceCheckCommandBuilder.BuildMtpTestArguments(check, settings, environment,
            telemetry, excludeHostIntegration: true, (_, expression) => AcceptanceCheckCommandBuilder.TranslateMtpFilter(expression));

        Assert.DoesNotContain("--filter-not-trait", arguments);
        Assert.Contains("--filter-query", arguments);
        Assert.Equal("/*/Demo/CheckTests/*Check*/[(Category!=HostIntegration)&(Category!=FullVerificationOnly)]",
            arguments[Array.IndexOf(arguments, "--filter-query") + 1]);
    }

    [Fact]
    public void TrainReceipt_HostIntegrationClass_GradesTraitExcluded()
    {
        using var fixture = new Fixture(["HostTests"]);
        var candidate = fixture.CommitCandidateManifest();
        var receipt = fixture.WriteTrainReceipt(candidate);

        AssertRevisionExclusion(fixture, candidate, receipt, "HostTests", Reason);
    }

    [Fact]
    public void TrainReceipt_AbsentClass_PreservesSelectorNotFound()
    {
        using var fixture = new Fixture(["OptInTests"], OptInSource);
        var excludedCandidate = fixture.CommitCandidateManifest();
        AssertRevisionExclusion(fixture, excludedCandidate, fixture.WriteTrainReceipt(excludedCandidate), "OptInTests", OptInReason);

        var absentCandidate = fixture.CommitSource(HostSource);
        var receipt = fixture.WriteTrainReceipt(absentCandidate);
        var result = fixture.EvaluateRevision(absentCandidate);

        AssertUnexcludedHold(result, "OptInTests");
        Assert.Equal(receipt, result.SourceId);
        fixture.AssertRevisionLanding(absentCandidate, receipt, "OptInTests");
    }

    [Theory]
    [InlineData("train-receipt")]
    [InlineData("live-attempt")]
    public void ComposedTreeHeadDiffersFromCandidate_GradesTraitExcluded(string source)
    {
        using var fixture = new Fixture(["HostTests"]);
        var candidate = fixture.CommitCandidateManifest();
        var composedHead = fixture.CommitSource("public class HostTests { [Xunit.Fact] public void Check() { } }");
        Assert.NotEqual(candidate, composedHead);
        Assert.Equal(composedHead, TestClassRenameEvidenceTests.Git(fixture.WorktreeRoot, "rev-parse", "HEAD"));

        var sourceId = source == "train-receipt"
            ? fixture.WriteTrainReceipt(candidate) : fixture.WriteBoundAttempt(candidate);

        AssertRevisionExclusion(fixture, candidate, sourceId, "HostTests", Reason);
    }

    [Fact]
    public void TrainReceipt_ClassWithUntraitedTest_PreservesSelectorNotFound()
    {
        using var fixture = new Fixture(["OptInTests"], OptInSource);
        var excludedCandidate = fixture.CommitCandidateManifest();
        AssertRevisionExclusion(fixture, excludedCandidate, fixture.WriteTrainReceipt(excludedCandidate), "OptInTests", OptInReason);

        var mixedCandidate = fixture.CommitSource("""
            public sealed class OptInTests
            {
                [Xunit.Fact, Xunit.Trait("Category", "AcceptanceOptIn")]
                public void OptedIn() { }
                [Xunit.Fact]
                public void Ordinary() { }
            }
            """);
        var receipt = fixture.WriteTrainReceipt(mixedCandidate);
        var result = fixture.EvaluateRevision(mixedCandidate);

        AssertUnexcludedHold(result, "OptInTests");
        Assert.Equal(receipt, result.SourceId);
        fixture.AssertRevisionLanding(mixedCandidate, receipt, "OptInTests");
    }

    private static void AssertRevisionExclusion(Fixture fixture, string candidate, string sourceId, string selector, string reason)
    {
        var result = fixture.EvaluateRevision(candidate);
        Assert.Equal(GateTestObligationEvaluator.Outcome.TraitExcluded, result.Outcome);
        Assert.Equal(sourceId, result.SourceId);
        var exclusion = Assert.Single(result.TraitExclusions!);
        Assert.Equal(selector, exclusion.Selector);
        Assert.Equal(new[] { reason }, exclusion.Reasons);
        fixture.AssertRevisionLanding(candidate, sourceId);
    }

    private static void AssertExclusion(Fixture fixture, GateTestObligationEvaluator.Result result)
    {
        var exclusion = Assert.Single(result.TraitExclusions!);
        Assert.Equal("HostTests", exclusion.Selector);
        Assert.Equal(new[] { Reason }, exclusion.Reasons);
        Assert.Equal(fixture.AttemptId, result.SourceId);
        Assert.Equal($"GATE_TEST_OBLIGATION_TRAIT_EXCLUDED id={Assert.Single(fixture.Goal.GateTestObligations).Id[..8]} " +
            $"selector=HostTests reason={Reason} source={fixture.AttemptId}", result.TraitExclusionProvenance);
    }

    private static void AssertUnexcludedHold(GateTestObligationEvaluator.Result result, string selector)
    {
        Assert.Equal(GateTestObligationEvaluator.Outcome.SelectorNotFound, result.Outcome);
        Assert.Equal(new[] { selector }, result.Selectors);
        Assert.Empty(result.TraitExclusions ?? []);
        Assert.Equal("", result.TraitExclusionProvenance);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        private readonly ProspectiveEvidenceGateFixture _evidence = new();
        private readonly List<string> _projects = [Project];
        private string _metadataPath = "";
        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal string WorktreeRoot { get; }
        internal string Candidate { get; }
        internal string AttemptId { get; private set; } = "";
        internal string ManifestPath => Path.Combine(_evidence.Root, "config", "acceptance-manifest.json");

        internal Fixture(string[] selectors, string? source = null,
            (string Project, string Source)[]? additionalProjects = null)
        {
            Kernel = GateTestObligationIntakeTests.Seed(_evidence.Kernel, _evidence.Goal, selectors);
            Goal = Kernel.GetGoal(_evidence.Goal.Id);
            WorktreeRoot = GoalWorktreeLayout.WorktreePath(_evidence.Root, Goal.Id);
            Directory.CreateDirectory(Path.Combine(WorktreeRoot, Path.GetDirectoryName(Project)!));
            File.WriteAllText(Path.Combine(WorktreeRoot, Project), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(WorktreeRoot, Path.GetDirectoryName(Project)!, "HostTests.cs"),
                (source ?? HostSource).Replace("\r\n", "\n", StringComparison.Ordinal));
            foreach (var (project, projectSource) in additionalProjects ?? [])
            {
                var directory = Path.Combine(WorktreeRoot, Path.GetDirectoryName(project)!);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(WorktreeRoot, project), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
                File.WriteAllText(Path.Combine(directory, "OtherSource.cs"), projectSource);
                _projects.Add(project);
            }
            TestClassRenameEvidenceTests.Git(WorktreeRoot, "init", "-b", "main");
            TestClassRenameEvidenceTests.Git(WorktreeRoot, "config", "user.name", "Trait Exclusion Test");
            TestClassRenameEvidenceTests.Git(WorktreeRoot, "config", "user.email", "trait@example.invalid");
            TestClassRenameEvidenceTests.Commit(WorktreeRoot, "Candidate source", "tests");
            Candidate = TestClassRenameEvidenceTests.Git(WorktreeRoot, "rev-parse", "HEAD");
            WriteManifest();
        }

        internal void WriteManifest(string runner = "mtp", string[]? arguments = null, bool includePendingCheck = false,
            string? path = null)
        {
            path ??= ManifestPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var checks = _projects.Select(project => (object)new { name = project, type = "dotnet-test",
                project, runner, arguments = arguments ?? Array.Empty<string>() }).ToList();
            if (includePendingCheck) checks.Add(new { name = "policy check", type = "command",
                command = "check-policy", arguments = Array.Empty<string>() });
            File.WriteAllText(path, JsonSerializer.Serialize(new { checks }));
        }

        internal void WriteAttempt((string Name, string Outcome)[]? rows = null)
        {
            var attempt = _evidence.WriteAttempt(rows ?? [("UnrelatedTests.Check", "Passed")], candidateSha: Candidate);
            AttemptId = attempt.Id;
            _metadataPath = attempt.MetadataPath;
            var receipt = Assert.Single(ProspectiveEvidenceGateResolver.ReadAttempts(
                _evidence.OrchestratorDirectory, Goal.Id, Candidate));
            Assert.Equal(AttemptId, receipt.Id);
            Assert.NotEmpty(receipt.Results);
        }

        internal void BindExecution()
        {
            var metadata = JsonNode.Parse(File.ReadAllText(_metadataPath))!.AsObject();
            metadata["executionDirectory"] = _evidence.Root;
            File.WriteAllText(_metadataPath, metadata.ToJsonString());
            var receipt = Assert.Single(ProspectiveEvidenceGateResolver.ReadAttempts(
                _evidence.OrchestratorDirectory, Goal.Id, Candidate));
            Assert.Equal(WorktreeRoot, receipt.WorktreeRoot);
            Assert.Equal(_projects.Count, receipt.Checks!.Declared.Count);
        }

        internal void WriteCheckOutcome(bool passed)
        {
            GateTestObligationCheckOutcomeTests.WriteResult(_evidence, AttemptId, criteria:
                [new { name = "policy check", passed }]);
            var receipt = Assert.Single(ProspectiveEvidenceGateResolver.ReadAttempts(
                _evidence.OrchestratorDirectory, Goal.Id, Candidate));
            Assert.Equal(passed ? GateCheckSelectorMatcher.Outcome.Satisfied : GateCheckSelectorMatcher.Outcome.Failed,
                GateCheckSelectorMatcher.Grade("policy check", receipt.Checks));
        }

        internal GateTestObligationEvaluator.Result Evaluate() => Assert.Single(
            GateTestObligationEvaluator.Evaluate(Goal, _evidence.OrchestratorDirectory, Candidate));

        internal string CommitCandidateManifest()
        {
            WriteManifest(arguments: ["--filter", "Category!=AcceptanceOptIn"],
                path: Path.Combine(WorktreeRoot, "config", "acceptance-manifest.json"));
            TestClassRenameEvidenceTests.Commit(WorktreeRoot, "Candidate acceptance manifest", "config");
            return TestClassRenameEvidenceTests.Git(WorktreeRoot, "rev-parse", "HEAD");
        }

        internal string CommitProductionManifest()
        {
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(),
                "config", "acceptance-manifest.json")))!.AsObject();
            // The fixture contains only this project. Preserve its production check and invocation.
            var check = Assert.Single(manifest["checks"]!.AsArray(), item =>
                item?["project"]?.GetValue<string>() == Project);
            manifest["checks"] = new JsonArray(check!.DeepClone());
            var path = Path.Combine(WorktreeRoot, "config", "acceptance-manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, manifest.ToJsonString());
            TestClassRenameEvidenceTests.Commit(WorktreeRoot, "Production acceptance manifest", "config");
            return TestClassRenameEvidenceTests.Git(WorktreeRoot, "rev-parse", "HEAD");
        }

        internal string CommitSource(string source)
        {
            var path = Path.Combine(Path.GetDirectoryName(Project)!, "HostTests.cs");
            File.WriteAllText(Path.Combine(WorktreeRoot, path), source);
            TestClassRenameEvidenceTests.Commit(WorktreeRoot, "Change test source", path);
            return TestClassRenameEvidenceTests.Git(WorktreeRoot, "rev-parse", "HEAD");
        }

        internal string WriteTrainReceipt(string candidate)
        {
            var trxPath = Path.Combine(_evidence.Root, $"train-{Guid.NewGuid():N}.trx");
            File.WriteAllText(trxPath, """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results><UnitTestResult testName="UnrelatedTests.Check" outcome="Passed" /></Results>
                  <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
                </TestRun>
                """);
            Assert.Empty(ProspectiveEvidenceGateResolver.ReadAttempts(_evidence.OrchestratorDirectory, Goal.Id, candidate));
            var head = TestClassRenameEvidenceTests.Git(WorktreeRoot, "rev-parse", "HEAD");
            var tree = TestClassRenameEvidenceTests.Git(WorktreeRoot, "rev-parse", $"{head}^{{tree}}");
            var member = new MergeTrainMemberBinding(Goal.Id, candidate, candidate, ["tests"], [], ChangeRiskTier.Behavior,
                ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected", candidate, Goal.AuthoritativeBrief.Version);
            var peer = member with { GoalId = GoalId.New(), BranchRevision = head, CandidateRevision = head,
                RebasedTrainHeadRevision = head };
            var identity = MergeTrainIdentity.Create([member, peer], Candidate, tree, "fixture-manifest");
            var store = new MergeTrainAcceptanceStore(Path.Combine(_evidence.OrchestratorDirectory, "merge-train-acceptance.db"));
            var receipt = store.SaveGateReceipt(new MergeTrainReceipt(Guid.NewGuid().ToString("N"), identity,
                MergeTrainGateOutcome.Passed, DateTimeOffset.UnixEpoch, 1, [], 0, [trxPath], ValidForLanding: true));
            Assert.True(receipt.HasAuthoritativeLandingEvidence);
            Assert.Equal(receipt.ReceiptId, Assert.Single(GroupedGateReceiptTrxEvidence.ReadPassedReceipts(
                _evidence.OrchestratorDirectory, Goal.Id, candidate)).ReceiptId);
            return receipt.ReceiptId;
        }

        internal string WriteBoundAttempt(string candidate)
        {
            var attempt = _evidence.WriteAttempt([("UnrelatedTests.Check", "Passed")], candidateSha: candidate);
            var metadata = JsonNode.Parse(File.ReadAllText(attempt.MetadataPath))!.AsObject();
            metadata["executionDirectory"] = _evidence.Root;
            File.WriteAllText(attempt.MetadataPath, metadata.ToJsonString());
            var source = Assert.Single(ProspectiveEvidenceGateResolver.ReadAttempts(_evidence.OrchestratorDirectory, Goal.Id, candidate));
            Assert.Equal(WorktreeRoot, source.WorktreeRoot);
            Assert.NotEmpty(source.Checks!.Declared);
            return attempt.Id;
        }

        internal GateTestObligationEvaluator.Result EvaluateRevision(string candidate) => Assert.Single(
            GateTestObligationEvaluator.Evaluate(Goal, _evidence.OrchestratorDirectory, candidate));

        internal void AssertRevisionLanding(string candidate, string sourceId, string? unresolved = null)
        {
            var workspace = OrchestratorWorkspace.ForDirectory(_evidence.Root, _evidence.Root) with
            { OrchestratorDirectory = _evidence.OrchestratorDirectory, IntegrationBranch = "main" };
            AsyncLocalConsoleRouter.Capture(() =>
            {
                var landing = LandingExecutor.EvaluatePendingHumanInput(Kernel, Goal, workspace, candidate);
                if (unresolved is null)
                {
                    Assert.Empty(landing.ObligationLines);
                    Assert.Null(landing.HoldDescription);
                    return;
                }

                var line = Assert.Single(landing.ObligationLines);
                Assert.Equal($"gate test obligation {Assert.Single(Goal.GateTestObligations).Id[..8]} " +
                    $"(brief v{Goal.AuthoritativeBrief.Version}) selector-not-found: {unresolved}; source {sourceId}", line);
                Assert.Equal(line, landing.HoldDescription);
            });
        }

        internal void AssertBaselineHold(params string[] selectors)
        {
            var result = Evaluate();
            Assert.Equal(GateTestObligationEvaluator.Outcome.SelectorNotFound, result.Outcome);
            Assert.Equal(selectors.Length == 0 ? new[] { "HostTests" } : selectors, result.Selectors);
            Assert.Empty(result.TraitExclusions ?? []);
        }

        internal void AssertLanding(GateTestObligationEvaluator.Result result, string[] unresolved)
        {
            var workspace = OrchestratorWorkspace.ForDirectory(_evidence.Root, _evidence.Root) with
            { OrchestratorDirectory = _evidence.OrchestratorDirectory, IntegrationBranch = "main" };
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                var landing = LandingExecutor.EvaluatePendingHumanInput(Kernel, Goal, workspace, Candidate);
                if (unresolved.Length == 0)
                {
                    Assert.Empty(landing.ObligationLines);
                    Assert.Null(landing.HoldDescription);
                }
                else
                {
                    var line = Assert.Single(landing.ObligationLines);
                    Assert.Equal($"gate test obligation {Assert.Single(Goal.GateTestObligations).Id[..8]} " +
                        $"(brief v{Goal.AuthoritativeBrief.Version}) " +
                        $"{(result.Outcome == GateTestObligationEvaluator.Outcome.Failed ? "failed" :
                            result.Outcome == GateTestObligationEvaluator.Outcome.Pending ? "pending" : "selector-not-found")}: " +
                        $"{string.Join(", ", unresolved)}; source {AttemptId}", line);
                    Assert.Equal(line, landing.HoldDescription);
                }
            });
            if (result.TraitExclusionProvenance.Length > 0)
                Assert.Contains(result.TraitExclusionProvenance + Environment.NewLine, output, StringComparison.Ordinal);
            else Assert.DoesNotContain("GATE_TEST_OBLIGATION_TRAIT_EXCLUDED", output, StringComparison.Ordinal);
        }

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(_evidence.Root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            _evidence.Dispose();
            Assert.False(Directory.Exists(_evidence.Root), "The fixture's private repository was not removed.");
        }
    }
}
