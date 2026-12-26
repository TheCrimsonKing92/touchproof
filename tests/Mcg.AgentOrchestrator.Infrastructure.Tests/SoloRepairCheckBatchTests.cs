using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;
using static SoloAttributedFailureRouteFixture;

// Each test owns its repository, attempt root, SQLite store, and fake processes.
public sealed class SoloRepairCheckBatchTests
{
    [Fact]
    public void TwentyFourFindingsLaunchOneAttemptPerGoalAndProjectWithinTheBound()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var policy = ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = 2 };
        var launches = new AttemptHarness(workspace);
        var projects = new[] { Project, CoreTestsProject, InfrastructureTestsProject };
        var selections = Enumerable.Range(0, 3).Select(goal => Enumerable.Range(0, 8)
            .Select(index => (Project: projects[(goal + index / 4) % projects.Length], Identity: $"Tests.Case{goal}.Test{index}"))
            .ToArray()).ToArray();
        CommitTestSources(fixture, selections.SelectMany(group => group));
        var goals = selections.Select((targets, goal) => new
        {
            Id = $"goal-{goal}",
            Requests = targets.Select((target, index) =>
            {
                var finding = Finding(fixture, target.Project, target.Identity);
                if (target.Project == CoreTestsProject && index % 2 == 0)
                    finding = finding with { Request = $"Core: FullyQualifiedName~{finding.Identity}" };
                return Check($"{goal}-{index}", finding);
            }).ToArray()
        }).ToArray();
        var batches = goals.SelectMany(goal => SoloRepairCheckBatch.Plan(goal.Id, goal.Requests,
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha))).ToArray();
        var expected = goals.SelectMany(goal => goal.Requests.Select(request => (goal.Id, request.Finding.Project)))
            .Distinct().Count();
        var checks = batches.SelectMany(batch => batch.Members).ToDictionary(member => member.Targets.Single(),
            member => member.Request.Finding, StringComparer.Ordinal);
        var verifier = new FocusedVerifier((request, sha, _, _) =>
        {
            var executed = request.Split(';', StringSplitOptions.TrimEntries).Select(target =>
                (Target: target, Check: WriteCheck(fixture.Root, checks[target], target, true))).ToArray();
            return BatchResult(request, sha, executed.Select(item => item.Check).ToArray(),
                executed.Select(item => new FocusedEvidenceTargetCoverage(item.Target, [item.Check.Name])).ToArray());
        });

        foreach (var batch in batches) launches.Coordinator.StartOrObserve(store, batch, policy.MaxConcurrentSoloRepairChecks);
        Assert.Equal(policy.MaxConcurrentSoloRepairChecks, launches.Coordinator.CountLiveAttempts());
        Assert.Equal(policy.MaxConcurrentSoloRepairChecks, launches.Launched.Count);
        foreach (var batch in batches.Skip(policy.MaxConcurrentSoloRepairChecks))
        {
            launches.CompleteNext(store, verifier);
            launches.Coordinator.StartOrObserve(store, batch, policy.MaxConcurrentSoloRepairChecks);
        }
        while (launches.Live > 0) launches.CompleteNext(store, verifier);

        Assert.Equal(24, goals.Sum(goal => goal.Requests.Length));
        Assert.Equal(expected, launches.Launched.Count);
        Assert.Equal(expected, launches.Launched.Select(item => item.Path).Distinct().Count());
        Assert.Equal(expected, verifier.Requests.Count);
        Assert.InRange(launches.Peak, 1, policy.MaxConcurrentSoloRepairChecks);
        Assert.Equal(0, launches.Coordinator.CountLiveAttempts());
        foreach (var request in goals.SelectMany(goal => goal.Requests)) AssertReceipt(store, request, "passed");
    }

    [Fact]
    public void OneBatchWritesPassedFailedAndUnresolvedReceiptsForItsOwnFindingKeys()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var keys = new[] { "passed", "failed", "uncovered", "dropped", "shared" };
        CommitTestSources(fixture, keys.Select(key => (Project, "Tests.Batch." + key)));
        var requests = keys.Select(key => Check(key, Finding(fixture, Project, "Tests.Batch." + key))).ToArray();
        var batch = Assert.Single(SoloRepairCheckBatch.Plan(fixture.Goal.Id.Value, requests,
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha)));
        string Target(string key) => Assert.Single(batch.Members.Single(member => member.Request.Key == key).Targets);
        var launches = new AttemptHarness(workspace);
        var verifier = new FocusedVerifier((request, sha, _, _) =>
        {
            var pass = WriteCheck(fixture.Root, requests[0].Finding, "packed-green", true);
            var fail = WriteCheck(fixture.Root, requests[1].Finding, "packed-red", false);
            return BatchResult(request, sha, [pass, fail],
                [new(Target("passed"), [pass.Name]), new(Target("failed"), [fail.Name]),
                 new(Target("uncovered"), ["not-executed"]), new(Target("dropped"), [pass.Name]), new(Target("shared"), [fail.Name])],
                [new(Target("dropped"), Project, requests[3].Finding.Identity, ["trait exclusion"])]);
        });

        launches.Coordinator.StartOrObserve(store, batch, 2);
        // A later single-finding observation must see the batch's ownership before the child starts.
        launches.Coordinator.StartOrObserve(store, requests[0], 2);
        Assert.Single(launches.Launched);
        launches.CompleteNext(store, verifier);

        Assert.Single(launches.Launched);
        Assert.Equal(batch.CombinedRequest, Assert.Single(verifier.Requests));
        var outcomes = new[] { "passed", "failed", "unresolved", "unresolved", "failed" };
        for (var i = 0; i < requests.Length; i++) AssertReceipt(store, requests[i], outcomes[i]);
        Assert.True(SoloRepairCheckRunner.IsMappedCheckFailure(store.ReadCheck(requests[^1].Key)!));
    }

    [Fact]
    public void BatchWithoutConclusiveMappedCheck_NamesEachSkippedCheckAndCondition()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        string[] identities = ["Tests.Batch.First", "Tests.Batch.Second"];
        CommitTestSources(fixture, identities.Select(identity => (Project, identity)));
        var requests = identities.Select(identity => Check(identity, Finding(fixture, Project, identity))).ToArray();
        var batch = Assert.Single(SoloRepairCheckBatch.Plan(fixture.Goal.Id.Value, requests,
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha)));
        var launches = new AttemptHarness(workspace);
        var verifier = new FocusedVerifier((request, sha, _, _) =>
        {
            var empty = WriteCheck(fixture.Root, requests[0].Finding, "empty", true) with { ExecutedTestCount = 0 };
            var sibling = WriteCheck(fixture.Root, Finding(fixture, Project, "Tests.Batch.Sibling"), "sibling", true);
            var coverage = batch.Members.Select(member =>
                new FocusedEvidenceTargetCoverage(Assert.Single(member.Targets), [empty.Name, sibling.Name])).ToArray();
            return BatchResult(request, sha, [empty, sibling], coverage);
        });

        launches.Coordinator.StartOrObserve(store, batch, 2);
        launches.CompleteNext(store, verifier);

        foreach (var request in requests)
        {
            var receipt = AssertReceipt(store, request, "unresolved");
            Assert.Contains($"empty: The verifier did not execute a conclusive selection on {request.CheckoutSha}: " +
                "the check recorded no executed tests", receipt.Detail, StringComparison.Ordinal);
            Assert.Contains("sibling: The verifier did not produce a unique executed row for the original identity.",
                receipt.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EligiblePairBatchesWhileProjectOutlierAndMissingRequestKeepLegacyBehavior()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var goal = fixture.Goal;
        var findings = new[]
        {
            Finding(fixture, Project, First), Finding(fixture, Project, Long),
            Finding(fixture, CoreTestsProject, "Tests.Outlier.Exact"),
            Finding(fixture, Project, Unknown) with { Request = null }
        };
        store.Retain(goal.Id.Value, findings);
        var attempts = new AttemptHarness(workspace);
        var pair = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, fixture.Context.MainSha);
        var verifier = new FocusedVerifier((request, sha, runBaseline, _) =>
        {
            Assert.True(runBaseline);
            var items = request.Split(';', StringSplitOptions.TrimEntries).Select(target =>
            {
                var finding = findings.Single(item => item.Request == target);
                return (Target: target, Check: WriteCheck(fixture.Root, finding, finding.BaselineCheck!, true));
            }).ToArray();
            var result = BatchResult(request, sha, items.Select(item => item.Check).ToArray(),
                items.Select(item => new FocusedEvidenceTargetCoverage(item.Target, [item.Check.Name])).ToArray());
            return result with { Arms = [result.Arms![0], result.Arms[0] with { Arm = FindingEvidenceArm.Baseline, Sha = pair.MainRevision! }] };
        });
        DotnetBuildEnvironmentLease Acquire(string key, CancellationToken token) => Lease(workspace);
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier, _ => pair, _ => null,
            () => throw new InvalidOperationException("Unexpected developer route."), _ => new(true, false, false, false, false, false),
            (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks, Acquire,
            checkAttempts: attempts.Coordinator);

        var advance = coordinator.TryAdvance(goal, goal.Id.Value[..8],
            ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = 2 });
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(advance?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, held.Decision?.DiscriminatingEvidence);
        Assert.Contains("needs exact verifier evidence", held.Reason, StringComparison.Ordinal);
        Assert.Equal(2, attempts.Launched.Count);
        var batch = Assert.IsType<SoloRepairCheckBatch>(attempts.CompleteNext(store, verifier).Batch);
        Assert.Equal(2, batch.Members.Count);
        var single = attempts.CompleteNext(store, verifier);
        Assert.Null(single.Batch);
        Assert.Equal(findings[2].Identity, single.Request.Finding.Identity);
        Assert.Equal(findings[2].Request, single.Request.Finding.Request);
        Assert.Equal(2, verifier.Requests.Count);

        var actual = AssertReceipt(store, single.Request, "passed");
        var inline = SoloRepairCheckRunner.Run(workspace,
            new SoloBaselineRepairStore(Path.Combine(fixture.Root, "inline-checks.db")), verifier, Acquire, single.Request);
        Assert.Equal(inline.Outcome, actual.Outcome);
        Assert.Equal(inline.Detail, actual.Detail);
        Assert.Equal(inline.LaneEnvironmentVerified, actual.LaneEnvironmentVerified);
        Assert.Equal(TrxContent(Assert.Single(inline.Artifacts)), TrxContent(Assert.Single(actual.Artifacts)));
        var (missingKey, _) = store.ResolveAttributionRequest(goal.Id.Value, findings[3], pair.BranchRevision!, pair.MainRevision!);
        Assert.Null(store.ReadCheck(missingKey));
    }

    [Fact]
    public void StaleSelectorRunsAloneWhileResolvableCompanionsShareAnAttempt()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        const string staleIdentity = "Sample.Tests.StaleTests.Removed";
        // The conductor's working tree can contain a declaration absent from the exact candidate.
        File.WriteAllText(Path.Combine(fixture.Repo, Path.GetDirectoryName(Project)!, "StaleTests.cs"),
            "namespace Sample.Tests; public class StaleTests { [Xunit.Fact] public void Removed() { } }");
        var first = Check("first", Finding(fixture, Project, First));
        var second = Check("second", Finding(fixture, Project, Long));
        var stale = Check("stale", Finding(fixture, Project, staleIdentity));
        var batch = Assert.Single(SoloRepairCheckBatch.Plan(fixture.Goal.Id.Value, [first, second, stale],
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha)));
        var rejections = new List<FocusedEvidenceRejection>();
        var verifier = new FocusedVerifier((request, sha, _, checkout) =>
        {
            Assert.Equal(fixture.Context.CandidateSha, sha);
            if (!FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(request,
                    AcceptanceGateEngineSettings.Load(checkout, workspace.ProjectHomeDirectoryOrNull),
                    checkout, out var checks, out var coverage, out var rejection))
            {
                rejections.Add(rejection);
                return new(request, false, false, rejection.Detail, [], Rejection: rejection);
            }

            var check = Assert.Single(checks);
            var trx = Path.Combine(fixture.Root, "packed-green.trx");
            WriteTrx(trx, true, First, Long);
            var executed = new AcceptanceCheckResult(check.Name, true, 0, null, TestResultPaths: [trx],
                ExecutedTestCount: 2, TestProjectPath: check.Project) { LaneToolResolution = new() };
            return BatchResult(request, sha, [executed], coverage.TargetToChecks);
        });

        var launches = new AttemptHarness(workspace);
        launches.Coordinator.StartOrObserve(store, batch, 2);
        launches.CompleteNext(store, verifier);

        Assert.Single(launches.Launched);
        Assert.Equal(new[] { $"{first.Finding.Request}; {second.Finding.Request}", stale.Finding.Request }, verifier.Requests);
        Assert.Equal(FocusedEvidenceRejectionCode.UnresolvableSelection, Assert.Single(rejections).Code);
        AssertReceipt(store, first, "passed");
        AssertReceipt(store, second, "passed");
        var legacy = AssertReceipt(store, stale, "unresolved");
        Assert.StartsWith("The verifier did not execute a conclusive selection on " + stale.CheckoutSha, legacy.Detail);
    }

    [Fact]
    public void CandidateOnlySelectorKeepsCompanionsAttributedInOneBaselineBatch()
    {
        using var fixture = new SoloAttributedFailureRouteFixture(vstest: true, firstTestAbsentAtBaseline: true);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = OpenStore(workspace);
        var requests = new[] { First, Long, Unknown }.Select(identity =>
            Check(identity, Finding(fixture, Project, identity), runBaseline: true)).ToArray();
        var batch = Assert.Single(SoloRepairCheckBatch.Plan(fixture.Goal.Id.Value, requests,
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha)));
        var selections = new List<string[]>();
        var storage = new DotnetBuildStorageRoot(Path.Combine(fixture.Root, "dotnet"));
        var verifier = VstestCompleteOutputFixture.Verifier(new GoalAcceptanceVerifierTestOverrides
        {
            BuildStorageRootForTests = storage,
            ShardPermitRootForTests = Path.Combine(fixture.Root, "permits"),
            PartitionVerdictWithinAttemptRerunEnabled = false,
            MainBaselineDiscoveryCacheEnabled = false
        }, (args, _, _) =>
        {
            var results = Array.IndexOf(args, "--results-directory");
            if (results < 0) return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));

            Assert.True(GoalAcceptanceVerifier.IsDotnetTestCommand(args));
            var filter = Array.IndexOf(args, "--filter");
            var logger = Array.IndexOf(args, "--logger");
            Assert.True(filter >= 0 && logger >= 0);
            const string selectorPrefix = "FullyQualifiedName~";
            const string loggerPrefix = "trx;LogFileName=";
            Assert.StartsWith(loggerPrefix, args[logger + 1]);
            var selected = args[filter + 1].Split('|').Select(token =>
            {
                Assert.StartsWith(selectorPrefix, token);
                return token[selectorPrefix.Length..];
            }).ToArray();
            selections.Add(selected);
            var directory = args[results + 1];
            Directory.CreateDirectory(directory);
            WriteTrx(Path.Combine(directory, args[logger + 1][loggerPrefix.Length..]), true, selected);
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0,
                $"Passed! - Failed: 0, Passed: {selected.Length}, Total: {selected.Length}.") { LaneToolResolution = new() });
        });

        var launches = new AttemptHarness(workspace);
        launches.Coordinator.StartOrObserve(store, batch, 2);
        launches.CompleteNext(store, verifier, (_, cancellationToken) =>
            DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
                DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0, storageRoot: storage),
                cancellationToken, timeout: TimeSpan.Zero));

        Assert.Single(launches.Launched);
        Assert.Collection(selections,
            candidate => Assert.Equal(new[] { First, Long, Unknown }, candidate),
            baseline => Assert.Equal(new[] { Long, Unknown }, baseline));
        var absent = AssertReceipt(store, requests[0], "passed");
        Assert.Contains("absent at baseline revision " + fixture.Context.MainSha, absent.Detail, StringComparison.Ordinal);
        foreach (var request in requests.Skip(1))
        {
            var receipt = AssertReceipt(store, request, "passed");
            var baselineTrx = TrxContent(Assert.Single(receipt.Artifacts));
            Assert.Contains(request.Finding.Identity, baselineTrx, StringComparison.Ordinal);
            Assert.DoesNotContain(First, baselineTrx, StringComparison.Ordinal);
            Assert.Contains(First, TrxContent(Assert.Single(receipt.CandidateArtifacts!)), StringComparison.Ordinal);
        }
    }

    private static void CommitTestSources(SoloAttributedFailureRouteFixture fixture,
        IEnumerable<(string Project, string Identity)> selections)
    {
        foreach (var project in selections.GroupBy(selection => selection.Project, StringComparer.Ordinal))
        {
            var projectFile = Path.Combine(fixture.Repo, project.Key);
            var directory = Path.GetDirectoryName(projectFile)!;
            Directory.CreateDirectory(directory);
            if (!File.Exists(projectFile)) File.WriteAllText(projectFile, "<Project />");
            foreach (var type in project.GroupBy(selection => selection.Identity[..selection.Identity.LastIndexOf('.')]))
            {
                var separator = type.Key.LastIndexOf('.');
                var className = type.Key[(separator + 1)..];
                var methods = type.Select(selection => "[Xunit.Fact] public void " +
                    selection.Identity[(type.Key.Length + 1)..] + "() { }");
                File.WriteAllText(Path.Combine(directory, className + ".cs"),
                    $"namespace {type.Key[..separator]}; public class {className} {{ {string.Join(" ", methods)} }}");
            }
        }

        fixture.Git("add", "tests");
        fixture.Git("commit", "-m", "Add focused selection declarations");
        fixture.Context = fixture.Context with { CandidateSha = fixture.Git("rev-parse", "HEAD") };
    }

    private static string TrxContent(SoloAcceptanceArtifact artifact)
    {
        var trx = XElement.Load(artifact.Path);
        trx.Attribute("id")?.Remove();
        return trx.ToString(SaveOptions.DisableFormatting);
    }

    private static SoloRepairFinding Finding(SoloAttributedFailureRouteFixture fixture, string project, string identity)
    {
        var sha = fixture.Context;
        var filter = $"FullyQualifiedName~{identity}";
        return new(sha.CandidateSha, sha.MainSha, sha.MainSha, "original check", identity, project, $"{project}: {filter}",
            FocusedEvidenceManifestChecks.FocusedTestCheckName(GoalAcceptanceVerifier.ProjectLabel(project), filter),
            false, "original-attempt", null, [], [], "needs attribution");
    }

    private static SoloRepairCheckRequest Check(string key, SoloRepairFinding finding, bool runBaseline = false) => new(key, finding,
        finding.Candidate, finding.Main, runBaseline, false,
        SoloBaselineRepairStore.FocusedProofIdentity(key, finding, finding.Candidate, finding.Main, runBaseline, false));

    private static FocusedEvidenceRunResult BatchResult(string request, string sha, IReadOnlyList<AcceptanceCheckResult> checks,
        IReadOnlyList<FocusedEvidenceTargetCoverage> coverage, IReadOnlyList<FocusedEvidenceDroppedSelection>? dropped = null)
    {
        var passed = checks.All(check => check.Passed);
        return new(request, true, passed, "focused batch", checks, new(coverage, DroppedSelections: dropped),
            [new(FindingEvidenceArm.Candidate, sha, passed ? FindingEvidenceArmDisposition.Green : FindingEvidenceArmDisposition.Red,
                true, passed, "focused arm", checks)]);
    }

    private static AcceptanceCheckResult WriteCheck(string root, SoloRepairFinding finding, string name, bool passed)
    {
        var trx = Path.Combine(root, Guid.NewGuid().ToString("N") + ".trx");
        WriteTrx(trx, passed, finding.Identity);
        return new(name, passed, passed ? 0 : 1, null, TestResultPaths: [trx], ExecutedTestCount: 1,
            FailingTestIdentities: passed ? [] : [finding.Identity], TestProjectPath: finding.Project) { LaneToolResolution = new() };
    }

    private static SoloRepairCheckReceipt AssertReceipt(SoloBaselineRepairStore store, SoloRepairCheckRequest request, string outcome)
    {
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(request.Key, request.ProofIdentity));
        Assert.Equal(outcome, receipt.Outcome);
        var path = Path.Combine(store.ResultDirectory(request.Key), "focused-result.json");
        Assert.Equal(path, receipt.Proof?.Path);
        var envelope = Assert.IsType<SoloRepairVerifierResult>(JsonSerializer.Deserialize<SoloRepairVerifierResult>(File.ReadAllBytes(path)));
        Assert.Equal(request.ProofIdentity, envelope.Identity);
        return receipt;
    }

    private static SoloBaselineRepairStore OpenStore(OrchestratorWorkspace workspace) =>
        new(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));

    private static DotnetBuildEnvironmentLease Lease(OrchestratorWorkspace workspace) =>
        AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);

    private sealed class AttemptHarness
    {
        private readonly OrchestratorWorkspace _workspace;
        private int _completed;
        internal SoloRepairCheckAttemptCoordinator Coordinator { get; }
        internal List<(string Path, Guid Id)> Launched { get; } = [];
        internal int Live => Launched.Count - _completed;
        internal int Peak { get; private set; }

        internal AttemptHarness(OrchestratorWorkspace workspace)
        {
            _workspace = workspace;
            Coordinator = new(workspace, new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build")),
                (path, id) =>
                {
                    Launched.Add((path, id));
                    Peak = Math.Max(Peak, Live);
                    return new SpawnProcessIdentity(Launched.Count, DateTimeOffset.UnixEpoch, "batch-child");
                }, _ => SpawnTrackedProcessStatus.LiveMatch);
        }

        internal SoloRepairCheckAttempt CompleteNext(SoloBaselineRepairStore store, IGoalAcceptanceVerifier verifier,
            Func<string, CancellationToken, DotnetBuildEnvironmentLease>? acquireSlot = null)
        {
            var (path, launch) = Launched[_completed];
            SoloRepairCheckAttempt? executed = null;
            var code = SoloRepairCheckAttemptCoordinator.RunAttempt(path, launch, attempt =>
            {
                executed = attempt;
                return SoloRepairCheckAttemptCoordinator.ExecuteAttempt(_workspace, store, verifier,
                    acquireSlot ?? ((_, _) => Lease(_workspace)), attempt);
            });
            Assert.True(code == 0, File.ReadAllText(path));
            _completed++;
            return Assert.IsType<SoloRepairCheckAttempt>(executed);
        }
    }

    private sealed class FocusedVerifier(Func<string, string, bool, string, FocusedEvidenceRunResult> respond) : IGoalAcceptanceVerifier
    {
        internal List<string> Requests { get; } = [];

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request, GoalWorktrees.ResolveRequiredRef(worktreePath, "HEAD"), runBaselineArm, worktreePath));
        }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Unexpected full acceptance run.");
    }
}
