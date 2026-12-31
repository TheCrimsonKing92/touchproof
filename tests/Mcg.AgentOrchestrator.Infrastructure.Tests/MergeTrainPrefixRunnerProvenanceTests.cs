using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: partitions, build storage, leases and process receipts are fixture-owned.
public sealed class MergeTrainPrefixRunnerProvenanceTests : AcceptanceCohortWorkflowTests
{
    private const string Project = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string TestName = "Ns.ReproductionProbeTests.Passes";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveRunnerBuildsPinnedPrefixesAndRejectsForeignTrxAssembly(bool foreignAssembly)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            var projectDirectory = Path.Combine(repo, "tests", Project);
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllText(Path.Combine(projectDirectory, Project + ".csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(projectDirectory, "ReproductionProbeTests.cs"),
                "namespace Ns; public sealed class ReproductionProbeTests { [Xunit.Fact] public void Passes() { } }");
            Directory.CreateDirectory(Path.Combine(repo, "config"));
            File.WriteAllText(Path.Combine(repo, "config/acceptance-manifest.json"),
                AcceptanceManifestTestDefaults.WithEngine("""
                { "version": 1, "checks": [], "forbiddenChangedPathGlobs": [] }
                """));
            RunGit(repo, "add", "tests", "config");
            RunGit(repo, "commit", "-m", "Add reproduction probe");
            var main = RunGitOutput(repo, "rev-parse", "main").Trim();
            var members = Enumerable.Range(1, 3).Select(index =>
            {
                var path = $"member-{index}.txt";
                // Goal branches use the first eight characters, so vary that prefix.
                var goalValue = index.ToString("x8").PadRight(32, '0');
                var candidate = CreateCandidate(repo, goalValue, path, "member " + index);
                return TrainBind(candidate.GoalId, candidate.Revision, path, "resource-" + index);
            }).ToArray();
            var process = new RecordingProcess(foreignAssembly, Path.Combine(repo, "foreign-output"));
            // Keep the real focused verifier: it must propagate the live runner's binding
            // into BOTH the build command and the MTP assembly invocation.
            var verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifierTestOverrides
            {
                BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(repo, ".build-storage"))
            }, process.Run);
            var cleanup = CreateIsolatedCleanupContext(repo);
            var leases = new List<DotnetBuildEnvironmentLease>();
            var runner = MergeTrainPrefixRunner.Create(
                OrchestratorWorkspace.ForDirectory(repo), verifier, cleanup.Hooks, members[0].GoalId, (_, _) =>
                {
                    var root = Path.Combine(repo, ".reproduction-lease");
                    Directory.CreateDirectory(root);
                    var lockPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".lock");
                    // This probe holds a private lock and leaves the stable slot grid free.
                    var environment = new DotnetBuildEnvironment("probe", root, Path.Combine(root, "artifacts"),
                        lockPath, ["--artifacts-path", Path.Combine(root, "artifacts")], "probe", BuildPermitIndex: 0);
                    var lease = new DotnetBuildEnvironmentLease(environment,
                        new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
                    leases.Add(lease);
                    return lease;
                });

            var unselectable = runner([], main, ["data case(x: 1)"], CancellationToken.None);
            Assert.Equal("selection-unrepresentable", unselectable!.Unavailable!.Reason);
            Assert.Equal("data case(x: 1)", unselectable.Unavailable.Evidence["selections"]);
            Assert.Empty(process.Builds);
            Assert.Empty(leases);
            var roots = new List<string>();
            for (var count = 0; count < 3; count++)
            {
                var before = process.Builds.Count;
                var result = runner(members.Take(count).ToArray(), main, [TestName], CancellationToken.None);
                Assert.Equal(before + 1, process.Builds.Count);
                var build = process.Builds[^1];
                Assert.Equal(Enumerable.Range(1, count), process.ComposedMembers[^1]);
                if (foreignAssembly)
                {
                    Assert.NotNull(result);
                    Assert.Null(result.Execution);
                    Assert.Equal("invalid-provenance", result.Unavailable!.Reason);
                    Assert.Equal("assembly-outside-root", result.Unavailable.Evidence["invalidReason"]);
                    Assert.Contains(process.Assemblies[^1], result.Unavailable.Evidence["provenance"].Replace("\\\\", "\\"));
                    Assert.NotEmpty(result.TrxPaths);
                }
                else
                {
                    Assert.NotNull(result);
                    Assert.Null(result.Unavailable);
                    Assert.NotNull(result.Execution);
                    var evidence = Assert.IsType<MergeTrainReproductionProvenance>(result.Execution.Provenance);
                    Assert.Equal(main, evidence.MainRevision);
                    Assert.Equal(count == 0 ? main : members[count - 1].CandidateRevision, evidence.MemberRevision);
                    Assert.Equal(build.Tree, evidence.TreeRevision);
                    Assert.Equal(evidence.ExpectedTreeRevision, evidence.TreeRevision);
                    Assert.Equal(build.OutputRoot, evidence.PartitionBuildOutputRoot);
                    Assert.Equal(new[] { build.OutputRoot }, evidence.BuildOutputRoots);
                    Assert.Equal(new[] { build.AssemblyPath }, evidence.AssemblyPaths);
                    Assert.Equal(new[] { TestName }, result.Execution.ExecutedTests);
                    Assert.Empty(result.Execution.Failures);
                    Assert.All(result.TrxPaths, path => Assert.True(File.Exists(path), "Prefix TRX must survive build cleanup."));
                }
                Assert.False(Directory.Exists(build.OutputRoot));
                roots.Add(build.OutputRoot);
            }
            Assert.Equal(3, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(3, process.Assemblies.Count);
            Assert.Equal(3, leases.Count);
            Assert.All(leases, lease => Assert.False(lease.IsExecutionLockHeld));
        }
        finally { DeleteDirectory(repo); }
    }

    [Theory]
    [InlineData(true, "partition-tree-mismatch-before-run")]
    [InlineData(false, "partition-tree-changed-during-run")]
    public void TreeRefusalsCarryBothTrees(bool beforeRun, string reason)
    {
        var refusal = MergeTrainPrefixRunner.CheckTree("expected-tree", "observed-tree", beforeRun);
        Assert.NotNull(refusal);
        Assert.Equal(reason, refusal.Reason);
        Assert.Equal("expected-tree", refusal.Evidence["expectedTree"]);
        Assert.Equal("observed-tree", refusal.Evidence["observedTree"]);
        Assert.Null(MergeTrainPrefixRunner.CheckTree("expected-tree", "expected-tree", beforeRun));
    }

    [Theory]
    [InlineData("not-executed", "focused-run-not-executed", "interpretation", "SelectionRejected")]
    [InlineData("inconclusive", "focused-run-inconclusive", "outcomeReason", "CandidateInconclusive")]
    [InlineData("apparatus", "focused-run-apparatus-failure", "outcomeReason", "ApparatusFailure")]
    [InlineData("not-run", "focused-run-not-run-selections", "notRunSelections", "Ns.MissingSelection")]
    public void FocusedRunRefusalsCarryTheDiscriminatingEvidence(string mode, string reason, string key, string evidence)
    {
        var outcome = mode switch
        {
            "inconclusive" or "not-run" => FindingEvidenceOutcomeReason.CandidateInconclusive,
            "apparatus" => FindingEvidenceOutcomeReason.ApparatusFailure,
            _ => (FindingEvidenceOutcomeReason?)null
        };
        var result = new FocusedEvidenceRunResult("request", mode != "not-executed", false, "summary", [],
            OutcomeReason: outcome, Arms: mode == "not-run" ?
                [new(FindingEvidenceArm.Candidate, "candidate-sha", FindingEvidenceArmDisposition.Inconclusive,
                    true, false, "selection not executed", [],
                    NotRunSelections: [new(Project, "Ns.MissingSelection")])] : []);
        var interpreted = new ConductorCohortFocusedPassResult(
            mode == "not-run" ? ConductorCohortFocusedPassKind.Executed : ConductorCohortFocusedPassKind.SelectionRejected,
            [], [], 0, false, []);
        var refusal = MergeTrainPrefixRunner.CheckExecution(result, interpreted);
        Assert.NotNull(refusal);
        Assert.Equal(reason, refusal.Reason);
        Assert.Contains(evidence, refusal.Evidence[key]);
    }

    [Fact]
    public void UnreadableExecutionCarriesTheMissingTrxAndValidProvenance()
    {
        var member = MergeTrainPrefixBisectionTests.Members(1)[0];
        var main = MergeTrainMemberRecheckFixture.Main;
        var tree = MergeTrainMemberRecheckFixture.Tree;
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "missing.trx");
        var provenance = new MergeTrainReproductionProvenance(main, member.CandidateRevision, tree, tree,
            root, [root], [Path.Combine(root, "test.dll")]);
        var result = MergeTrainPrefixRunner.ReadExecution([path], "run-with-missing-trx", provenance, member, main);
        Assert.Null(result.Execution);
        Assert.Equal("unreadable-execution", result.Unavailable!.Reason);
        Assert.Equal(path, Assert.Single(result.TrxPaths));
        Assert.Equal(path, result.Unavailable.Evidence["trx"]);
        Assert.Contains(tree, result.Unavailable.Evidence["provenance"]);
    }

    [Fact]
    public void RefusalCarriesEachCheckOutputTailCutToItsLast4000Characters()
    {
        var suffix = new string('x', 3990) + "final line";
        var result = new FocusedEvidenceRunResult("request", true, false, "summary",
            [new AcceptanceCheckResult("focused", false, 1, "host failed <early>"),
             new AcceptanceCheckResult("long", false, 1, new string('a', 500) + suffix),
             new AcceptanceCheckResult("build", true, 0, null),
             new AcceptanceCheckResult("empty", false, 1, "")],
            OutcomeReason: FindingEvidenceOutcomeReason.CandidateInconclusive);
        var interpreted = new ConductorCohortFocusedPassResult(
            ConductorCohortFocusedPassKind.InfrastructureFailure, [], [], 0, false, []);

        var refusal = MergeTrainPrefixRunner.CheckExecution(result, interpreted);

        Assert.NotNull(refusal);
        using var tails = JsonDocument.Parse(refusal.Evidence["checkOutputTails"]);
        Assert.Collection(tails.RootElement.EnumerateArray(),
            check => AssertTail(check, "focused", "host failed <early>"),
            check => AssertTail(check, "long", suffix),
            check => AssertTail(check, "build", null),
            check => AssertTail(check, "empty", ""));

        static void AssertTail(JsonElement check, string name, string? expected)
        {
            Assert.Equal(name, check.GetProperty("name").GetString());
            Assert.Equal(expected, check.GetProperty("outputTail").GetString());
        }
    }

    [Fact]
    public void RefusedPrefixRunWritesRefusalManifestAndReturnsDurableTrxPaths()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var main = RunGitOutput(repo, "rev-parse", "main").Trim();
            var source = Path.Combine(repo, "reported.trx");
            var runner = MergeTrainPrefixRunner.Create(workspace, new RefusingVerifier(source),
                CreateIsolatedCleanupContext(repo).Hooks, GoalId.New(),
                (_, _) =>
                {
                    var root = Directory.CreateDirectory(Path.Combine(repo, ".reproduction-lease")).FullName;
                    var artifacts = Path.Combine(root, "artifacts");
                    var lockPath = Path.Combine(root, "build.lock");
                    var environment = new DotnetBuildEnvironment("probe", root, artifacts, lockPath,
                        ["--artifacts-path", artifacts], "probe", BuildPermitIndex: 0);
                    return new DotnetBuildEnvironmentLease(environment,
                        new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
                });

            var result = runner([], main, [TestName], CancellationToken.None);

            Assert.NotNull(result);
            Assert.Null(result.Execution);
            var root = Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts", result.RunId);
            var path = Path.Combine(root, "refusal.json");
            Assert.True(File.Exists(path), path);
            using var manifest = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("focused-run-apparatus-failure", result.Unavailable!.Reason);
            Assert.Equal(result.Unavailable.Reason, manifest.RootElement.GetProperty("reason").GetString());
            var evidence = manifest.RootElement.GetProperty("evidence");
            foreach (var pair in result.Unavailable.Evidence)
                Assert.Equal(pair.Value, evidence.GetProperty(pair.Key).GetString());
            using var tails = JsonDocument.Parse(evidence.GetProperty("checkOutputTails").GetString()!);
            Assert.Equal("host failed", tails.RootElement[0].GetProperty("outputTail").GetString());
            var copy = Assert.Single(result.TrxPaths);
            Assert.Equal(Path.Combine(root, "prefix-0-0.trx"), copy);
            Assert.Equal("reported result", File.ReadAllText(copy));
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public void RefusalManifestWriteFailureKeepsTheRefusalReason()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(directory.FullName, "acceptance-gate-attempts", "run");
            Directory.CreateDirectory(Path.Combine(root, "refusal.json"));
            var source = Path.Combine(directory.FullName, "source.trx");
            File.WriteAllText(source, "receipt");
            var missing = Path.Combine(directory.FullName, "missing.trx");
            var refusal = new MergeTrainAttributionTransitions.Unavailability("focused-run-inconclusive",
                new Dictionary<string, string> { ["summary"] = "inconclusive" });

            var result = MergeTrainPrefixRunner.RetainRefusal(directory.FullName, "run", 2, refusal, [source, missing]);

            Assert.Same(refusal, result.Unavailable);
            var copy = Path.Combine(root, "prefix-2-0.trx");
            Assert.Equal(new[] { copy, missing }, result.TrxPaths);
            Assert.Equal("receipt", File.ReadAllText(copy));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class RefusingVerifier(string source) : IGoalAcceptanceVerifier
    {
        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException();

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            File.WriteAllText(source, "reported result");
            return Task.FromResult(new FocusedEvidenceRunResult(request, true, false, "summary",
                [new AcceptanceCheckResult("focused", false, 1, "host failed", TestResultPaths: [source])],
                OutcomeReason: FindingEvidenceOutcomeReason.ApparatusFailure));
        }
    }

    private sealed class RecordingProcess(bool foreignAssembly, string foreignRoot)
    {
        internal List<(string OutputRoot, string Tree, string AssemblyPath)> Builds { get; } = [];
        internal List<string> Assemblies { get; } = [];
        internal List<int[]> ComposedMembers { get; } = [];

        internal Task<GoalAcceptanceVerifier.CommandResult> Run(string[] args, string workingDirectory,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (args.Length > 1 && args[0] == "dotnet" && args[1] == "build")
            {
                var root = Argument(args, "--artifacts-path");
                var environment = new DotnetBuildEnvironment("process-probe", root, root, "unused", [], "probe");
                var invocation = AcceptanceGateEngineSettings.Load(workingDirectory)
                    .ResolveMtpInvocation($"tests/{Project}/{Project}.csproj");
                foreach (var path in invocation.ResolveRequiredBuildArtifacts(environment))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "modeled build output");
                }
                ComposedMembers.Add(Enumerable.Range(1, 3).Where(index => File.Exists(Path.Combine(workingDirectory, $"member-{index}.txt"))).ToArray());
                Builds.Add((root, RunGitOutput(workingDirectory, "rev-parse", "HEAD^{tree}").Trim(),
                    invocation.ResolveManagedAssemblyPath(environment)));
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
            }
            Assert.True(args.Length > 1 && args[0] == "dotnet" && args[1].EndsWith(Project + ".dll", StringComparison.Ordinal),
                "Only the selected managed test assembly may execute: " + string.Join(" ", args));
            Assert.Equal("*" + TestName + "*", Argument(args, "--filter-method"));
            Assert.DoesNotContain("--filter-class", args);
            var build = Builds[^1];
            Assert.StartsWith(build.OutputRoot + Path.DirectorySeparatorChar, args[1], StringComparison.OrdinalIgnoreCase);
            Assert.Equal(build.AssemblyPath, args[1]);
            Assert.True(File.Exists(args[1]), "The modeled build must have produced the assembly before test execution.");
            var assembly = foreignAssembly ? Path.Combine(foreignRoot, Project + ".dll") : args[1];
            if (foreignAssembly)
            {
                Directory.CreateDirectory(foreignRoot);
                File.WriteAllText(assembly, "unrelated build output");
            }
            Assemblies.Add(assembly);
            var trx = Path.Combine(Argument(args, "--results-directory"), Argument(args, "--report-trx-filename"));
            Directory.CreateDirectory(Path.GetDirectoryName(trx)!);
            new XDocument(new XElement("TestRun",
                new XElement("TestDefinitions", new XElement("UnitTest", new XAttribute("id", "probe"),
                    new XAttribute("name", TestName), new XElement("TestMethod", new XAttribute("className", "Ns.ReproductionProbeTests"),
                        new XAttribute("name", "Passes"), new XAttribute("codeBase", new Uri(assembly).AbsoluteUri)))),
                new XElement("Results", new XElement("UnitTestResult", new XAttribute("testId", "probe"),
                    new XAttribute("testName", TestName), new XAttribute("outcome", "Passed"))),
                new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                    new XAttribute("total", 1), new XAttribute("executed", 1), new XAttribute("passed", 1),
                    new XAttribute("failed", 0), new XAttribute("notExecuted", 0))))).Save(trx);
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
        }

        private static string Argument(string[] args, string name)
        {
            var index = Array.IndexOf(args, name);
            Assert.True(index >= 0 && index + 1 < args.Length, "Missing command argument: " + name);
            return args[index + 1];
        }
    }
}
