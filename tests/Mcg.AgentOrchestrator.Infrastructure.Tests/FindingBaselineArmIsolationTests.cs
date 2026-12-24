using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static ConductorDriverSharedHelpers;

// Git worktrees, results, and conductor state are private to each test.
public sealed class FindingBaselineArmIsolationTests : RemoteFirstFocusedEvidenceFixture
{
    private const string CandidateSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string BaselineSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task RemoteFirstArms_WriteSeparateReceiptsBoundToTheirOwnCommits()
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        var requestedBaseline = scenario.Head;
        File.WriteAllText(Path.Combine(scenario.Root, "candidate.txt"), "candidate");
        Git("add", "candidate.txt");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "-c", "commit.gpgsign=false",
            "commit", "-m", "candidate");
        var candidateSha = Git("rev-parse", "HEAD").Trim();
        var baselinePath = scenario.Root + "-baseline";
        Git("worktree", "add", "--detach", baselinePath, requestedBaseline);
        try
        {
            const string runId = "finding-arm-isolation";
            await using var owner = AcceptanceExecutionOwners.CreateFocusedVerification(scenario.Root, scenario.Goal, null,
                options: new(RunId: runId, ResultsPrefix: scenario.Prefix));
            var context = (IAcceptanceRunExecutionContext)owner;
            var (candidate, candidateResult) = await RunArmAsync(scenario.Root, "candidate", scenario.Goal, null, context);
            var (baseline, baselineResult) = await RunArmAsync(baselinePath, "baseline", null, scenario.Goal, context);

            Assert.Equal(candidateSha, candidate.CommitSha);
            Assert.Equal(requestedBaseline, baseline.CommitSha);
            Assert.NotEqual(candidate.CommitSha, baseline.CommitSha);
            Assert.NotEqual(candidate.ReceiptId, baseline.ReceiptId);
            Assert.NotEqual(candidate.ResultFolder, baseline.ResultFolder);
            Assert.Equal(runId, candidate.RunId);
            Assert.Equal(runId + "-baseline", baseline.RunId);
            Assert.Collection(fake.Requests,
                request => Assert.Equal(candidateSha, request.VerifyingCommitSha),
                request => Assert.Equal(requestedBaseline, request.VerifyingCommitSha));
            AssertArmReceipt(candidate, candidateResult, "candidate");
            AssertArmReceipt(baseline, baselineResult, "baseline");
        }
        finally
        {
            Git("worktree", "remove", "--force", baselinePath);
        }

        string Git(params string[] arguments)
        {
            var result = InfrastructureTestSupport.RunGitProbe(scenario.Root, arguments);
            Assert.True(result.Succeeded, result.StandardError);
            return result.StandardOutput;
        }

        async Task<(RemoteFirstFocusedEvidence.ArmReceipt, AcceptanceCheckResult)> RunArmAsync(
            string path, string arm, GoalId? localGoal, GoalId? remoteGoal, IAcceptanceRunExecutionContext context)
        {
            var armView = new AcceptanceRunExecutionContextView(context, scenario.Prefix + "-" + arm, evidenceKind: arm);
            var checks = new[] { FocusedCheck() };
            RemoteFirstFocusedEvidence.Outcome? outcome = null;
            var results = await FocusedEvidenceExecution.RunRoutedChecksAsync(null, checks, localGoal, remoteGoal, armView,
                _ => throw new InvalidOperationException($"Expected {arm} evidence to run remotely."),
                (goal, owner) => RemoteFocusedEvidenceShadow.Start(scenario.Overrides, scenario.Clock, path, checks, goal, owner, default),
                async (goal, owner, runLocal) => outcome = await RemoteFirstFocusedEvidence.RunAsync(
                    scenario.Overrides, scenario.Clock, path, checks, goal, owner, false, runLocal, default));
            return (Assert.IsType<RemoteFirstFocusedEvidence.ArmReceipt>(outcome?.Receipt), Assert.Single(results.Results));
        }

        void AssertArmReceipt(RemoteFirstFocusedEvidence.ArmReceipt receipt, AcceptanceCheckResult result, string arm)
        {
            Assert.True(result.Passed, result.ResultSummary ?? result.OutputTail);
            Assert.Equal(arm, receipt.Arm);
            var armKey = GoalAcceptanceVerifier.ShortHash($"{receipt.RunId}\n{receipt.CommitSha}\n{arm}");
            Assert.Equal("remote-first-" + armKey, receipt.ReceiptId);
            Assert.Equal(Path.Combine(Path.GetDirectoryName(scenario.Prefix)!, "remote-first",
                $"{arm}-{armKey}"),
                receipt.ResultFolder);
            var json = File.ReadAllText(Path.Combine(receipt.ResultFolder, RemoteFirstFocusedEvidence.ArmReceiptFileName));
            Assert.Equal(receipt, JsonSerializer.Deserialize<RemoteFirstFocusedEvidence.ArmReceipt>(json));
            var path = Assert.Single(result.TestResultPaths!);
            Assert.True(File.Exists(path));
            Assert.StartsWith(receipt.ResultFolder + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RemoteFirstBaselineEntryPoint_SubmitsBaselineCommitUnderItsOwnReceipt()
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        var baselineSha = scenario.Head;
        File.WriteAllText(Path.Combine(scenario.Root, "candidate.txt"), "candidate");
        RunGit(scenario, "add", "candidate.txt");
        RunGit(scenario, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "-c", "commit.gpgsign=false",
            "commit", "-m", "candidate");
        var candidateSha = RunGit(scenario, "rev-parse", "HEAD").Trim();

        const string runId = "finding-baseline-entry-point";
        await using var owner = AcceptanceExecutionOwners.CreateFocusedVerification(scenario.Root, scenario.Goal, null,
            options: new(RunId: runId, ResultsPrefix: scenario.Prefix));
        var context = (IAcceptanceRunExecutionContext)owner;
        Check[] checks = [FocusedCheck()];
        var coverage = new FocusedEvidenceCoverage([]);
        var arms = new Dictionary<FindingEvidenceArm, (string WorktreePath, RemoteFirstFocusedEvidence.ArmReceipt Receipt)>();
        FocusedEvidenceExecution.RoutedFocusedEvidenceArmRunner routeArm =
            (arm, sha, path, goal, armChecks, _, _, _, _, token, keepGoing, executionOwner, _, remoteGoal) =>
                RunArmAsync(arm, sha, path, goal, armChecks, token, keepGoing, executionOwner, remoteGoal);
        var baselineRoot = scenario.Root + "-baselines";
        try
        {
            var runCandidate = FocusedEvidenceExecution.BindFocusedArmRouting(routeArm, null);
            var candidate = await runCandidate(FindingEvidenceArm.Candidate, candidateSha, scenario.Root, scenario.Goal,
                checks, coverage, null, null, null, default, executionOwner: context);
            var baseline = await RunBaselineEntryPointAsync(scenario, baselineSha, checks, coverage, () => baselineRoot,
                FocusedEvidenceExecution.BindFocusedArmRouting(routeArm, scenario.Goal), context);

            Assert.Collection(fake.Requests,
                request => Assert.Equal(candidateSha, request.VerifyingCommitSha),
                request => Assert.Equal(baselineSha, request.VerifyingCommitSha));
            var candidateReceipt = ReadArmReceipt(arms[FindingEvidenceArm.Candidate].Receipt);
            var baselineReceipt = ReadArmReceipt(arms[FindingEvidenceArm.Baseline].Receipt);
            Assert.Equal(candidateSha, candidateReceipt.CommitSha);
            Assert.Equal(baselineSha, baselineReceipt.CommitSha);
            Assert.NotEqual(candidateReceipt.CommitSha, baselineReceipt.CommitSha);
            Assert.NotEqual(candidateReceipt.ReceiptId, baselineReceipt.ReceiptId);
            Assert.NotEqual(candidateReceipt.ResultFolder, baselineReceipt.ResultFolder);
            Assert.Equal(runId, candidateReceipt.RunId);
            Assert.Equal(runId + "-baseline", baselineReceipt.RunId);
            Assert.Equal("candidate", candidateReceipt.Arm);
            Assert.Equal("baseline", baselineReceipt.Arm);
            Assert.Equal(baselineRoot, Path.GetDirectoryName(arms[FindingEvidenceArm.Baseline].WorktreePath));
            Assert.Equal(FindingEvidenceArm.Baseline, baseline.Arm);
            Assert.Equal(baselineSha, baseline.Sha);
            var candidateExecution = Assert.IsType<FindingEvidenceExecutionReceipt>(candidate.ExecutionReceipt);
            var baselineExecution = Assert.IsType<FindingEvidenceExecutionReceipt>(baseline.ExecutionReceipt);
            Assert.NotEqual(candidateExecution.ReceiptId, baselineExecution.ReceiptId);
            Assert.NotEqual(candidateExecution.CommitSha, baselineExecution.CommitSha);
            Assert.Equal(candidate.Sha, candidateExecution.CommitSha);
            Assert.Equal(baseline.Sha, baselineExecution.CommitSha);
            Assert.Equal(new FindingEvidenceExecutionReceipt(candidateReceipt.ReceiptId, candidateReceipt.CommitSha,
                candidateReceipt.TreeSha), candidateExecution);
            Assert.Equal(new FindingEvidenceExecutionReceipt(baselineReceipt.ReceiptId, baselineReceipt.CommitSha,
                baselineReceipt.TreeSha), baselineExecution);
        }
        finally
        {
            DeleteDirectoryWithRetry(baselineRoot);
        }

        async Task<FocusedEvidenceArmRunResult> RunArmAsync(
            FindingEvidenceArm arm, string sha, string path, GoalId? goal, IReadOnlyList<Check> armChecks,
            CancellationToken token, bool keepGoing, IAcceptanceRunExecutionContext? executionOwner, GoalId? remoteGoal)
        {
            var label = arm == FindingEvidenceArm.Baseline ? "baseline" : "candidate";
            var armView = new AcceptanceRunExecutionContextView(Assert.IsAssignableFrom<IAcceptanceRunExecutionContext>(executionOwner),
                scenario.Prefix + "-" + label, evidenceKind: label);
            var result = await FocusedEvidenceExecution.RunFocusedEvidenceArmWithReceiptAsync(
                _ => UnexpectedBaselineExecution, (_, _, _, _, _, _, _, _, _) => RunChecksAsync(),
                _ => string.Empty, arm, sha, path, goal, armChecks, coverage, null, null, null, token,
                keepGoing, armView, armContextApplied: true);
            var checkResult = Assert.Single(result.Checks);
            Assert.True(checkResult.Passed, checkResult.ResultSummary ?? checkResult.OutputTail);
            return result;

            Task<RemoteFirstFocusedEvidence.Outcome> RunChecksAsync()
            {
                return FocusedEvidenceExecution.RunRoutedChecksAsync(null, armChecks, goal, remoteGoal, armView,
                    _ => throw new InvalidOperationException($"Expected {label} evidence to run remotely."),
                    (routedGoal, routedOwner) => RemoteFocusedEvidenceShadow.Start(
                        scenario.Overrides, scenario.Clock, path, armChecks, routedGoal, routedOwner, token),
                    async (routedGoal, routedOwner, runLocal) =>
                    {
                        var batch = await RemoteFirstFocusedEvidence.RunAsync(scenario.Overrides, scenario.Clock, path,
                            armChecks, routedGoal, routedOwner, keepGoing, runLocal, token);
                        arms.Add(arm, (path, Assert.IsType<RemoteFirstFocusedEvidence.ArmReceipt>(batch.Receipt)));
                        return batch;
                    });
            }
        }

        static RemoteFirstFocusedEvidence.ArmReceipt ReadArmReceipt(RemoteFirstFocusedEvidence.ArmReceipt receipt)
        {
            var json = File.ReadAllText(Path.Combine(receipt.ResultFolder, RemoteFirstFocusedEvidence.ArmReceiptFileName));
            var persisted = Assert.IsType<RemoteFirstFocusedEvidence.ArmReceipt>(
                JsonSerializer.Deserialize<RemoteFirstFocusedEvidence.ArmReceipt>(json));
            Assert.Equal(receipt, persisted);
            return persisted;
        }
    }

    [Theory]
    [InlineData("full-sha")]
    [InlineData("abbreviated-sha")]
    [InlineData("merge-base")]
    public async Task BaselineEntryPoint_RefusesCandidateCommitBaseline(string baselineSource)
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        var candidateSha = scenario.Head;
        var requestedBaseline = baselineSource switch
        {
            "full-sha" => candidateSha,
            "abbreviated-sha" => candidateSha[..12],
            "merge-base" => RunGit(scenario, "merge-base", "HEAD", "main").Trim(),
            _ => throw new ArgumentOutOfRangeException(nameof(baselineSource))
        };
        Assert.StartsWith(requestedBaseline, candidateSha, StringComparison.Ordinal);
        var baselineRoot = Path.Combine(scenario.Root, ".orchestrator", "baselines");

        var baseline = await RunBaselineEntryPointAsync(scenario, requestedBaseline, [FocusedCheck()], new([]),
            () => baselineRoot, UnexpectedBaselineExecution);

        Assert.Equal(FindingEvidenceArmDisposition.Inconclusive, baseline.Disposition);
        Assert.False(baseline.Accepted);
        Assert.Equal(candidateSha, baseline.Sha);
        Assert.Contains(candidateSha, baseline.Summary);
        Assert.Contains("candidate commit", baseline.Summary);
        Assert.Empty(fake.Requests);
        Assert.False(Directory.Exists(baselineRoot));
    }

    [Fact]
    public async Task BaselineEntryPoint_RefusesBaselineWhenCandidateHeadCannotBeResolved()
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        RunGit(scenario, "switch", "--orphan", "unborn");
        var baselineRoot = Path.Combine(scenario.Root, ".orchestrator", "baselines");

        var baseline = await RunBaselineEntryPointAsync(scenario, scenario.Head, [FocusedCheck()], new([]),
            () => baselineRoot, UnexpectedBaselineExecution);

        Assert.Equal(FindingEvidenceArmDisposition.Inconclusive, baseline.Disposition);
        Assert.False(baseline.Accepted);
        Assert.Contains("candidate worktree HEAD could not be resolved", baseline.Summary);
        Assert.Empty(fake.Requests);
        Assert.False(Directory.Exists(baselineRoot));
    }

    private static Task<FocusedEvidenceArmRunResult> RunBaselineEntryPointAsync(
        Scenario scenario, string baselineSha, IReadOnlyList<Check> checks, FocusedEvidenceCoverage coverage,
        Func<string> getBaselineRoot, FocusedEvidenceExecution.FocusedEvidenceArmRunner runner,
        IAcceptanceRunExecutionContext? owner = null) =>
        FocusedEvidenceExecution.RunBaselineFocusedEvidenceArmAsync(
            runner, getBaselineRoot, _ => null, (selected, _, _, _, _) => new(selected, []), (arm, _) => arm,
            DotnetBuildStorageLayout.CaptureStorageRoot(), scenario.Root, baselineSha, scenario.Goal,
            checks, coverage, null, null, default, executionOwner: owner);

    private static readonly FocusedEvidenceExecution.FocusedEvidenceArmRunner UnexpectedBaselineExecution =
        (_, _, _, _, _, _, _, _, _, _, _, _, _) =>
            throw new InvalidOperationException("The refused baseline invoked the focused evidence runner.");

    private static string RunGit(Scenario scenario, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(scenario.Root, arguments);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput;
    }

    [Theory]
    [InlineData(CandidateSha, "baseline arm commit matches candidate commit")]
    [InlineData("  AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA  ", "baseline arm commit matches candidate commit")]
    [InlineData("", "baseline arm commit is empty")]
    [InlineData("  ", "baseline arm commit is empty")]
    public void CandidateCommitBaselineArm_IsRejectedAndRoutedAsMissingBaseline(string baselineSha, string reason)
    {
        var (accepted, arms, requests, absenceDetail) = ResolveBaseline(baselineSha);

        Assert.False(accepted);
        Assert.Equal(FindingEvidenceArm.Candidate, Assert.Single(arms).Arm);
        var absent = Assert.Single(requests, receipt => receipt.Decision == FindingEvidenceRequestReceiptDecision.BaselineArmAbsent);
        var rerun = Assert.Single(requests, receipt => receipt.Decision == FindingEvidenceRequestReceiptDecision.CandidateRerunRequested);
        Assert.Equal(absent.ReceiptId, rerun.OriginalReceiptId);
        Assert.Equal(absent.RequestGuard, rerun.RequestGuard);
        Assert.Contains(reason, absenceDetail);
    }

    [Fact]
    public void DistinctCommitBaselineArm_IsAcceptedAsBaselineEvidence()
    {
        var (accepted, arms, requests, _) = ResolveBaseline(BaselineSha);

        Assert.True(accepted);
        var baseline = Assert.Single(arms, arm => arm.Arm == FindingEvidenceArm.Baseline);
        Assert.Equal(BaselineSha, baseline.Sha);
        Assert.Equal(FindingEvidenceArmDisposition.Green, baseline.Disposition);
        Assert.Empty(requests);
    }

    [Fact]
    public void StoredArm_PreservesExecutionReceipt()
    {
        var arm = CandidateRedFindingEvidence("request", CandidateSha).Arms!.Single(a => a.Arm == FindingEvidenceArm.Baseline);
        var execution = new FindingEvidenceExecutionReceipt("run-id", CandidateSha, "executed-tree");
        var stored = ConductorDriver.CreateFindingEvidenceArmReceipt(arm with { Sha = BaselineSha, ExecutionReceipt = execution });
        Assert.Equal(BaselineSha, stored.Sha);
        Assert.Equal(execution, stored.ExecutionReceipt);
        Assert.Equal(execution, JsonSerializer.Deserialize<FindingEvidenceArmReceipt>(JsonSerializer.Serialize(stored))!.ExecutionReceipt);
        var legacy = JsonSerializer.Serialize(ConductorDriver.CreateFindingEvidenceArmReceipt(arm));
        Assert.DoesNotContain("ExecutionReceipt", legacy);
        Assert.Null(JsonSerializer.Deserialize<FindingEvidenceArmReceipt>(legacy)!.ExecutionReceipt);
    }

    [Theory]
    [InlineData(CandidateSha, "matches candidate commit")]
    [InlineData("  AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA  ", "matches candidate commit")]
    [InlineData("third", "differs from baseline arm commit")]
    [InlineData(" ", "commit is empty")]
    [InlineData(null, "commit is empty")]
    [InlineData(BaselineSha, null)]
    [InlineData(" BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB ", null)]
    public void BaselineBinding_ChecksExecutionCommit(string? commit, string? expected)
    {
        var arm = CandidateRedFindingEvidence("request", CandidateSha).Arms!.Single(a => a.Arm == FindingEvidenceArm.Baseline);
        var stored = ConductorDriver.CreateFindingEvidenceArmReceipt(arm with
        {
            Sha = BaselineSha,
            ExecutionReceipt = new("run-id", commit!, "tree")
        });
        var reason = FindingBaselineArmBinding.GetMissingReason(CandidateSha, stored);
        if (expected is null)
            Assert.Null(reason);
        else
            Assert.Contains(expected, reason);
    }

    [Theory]
    [InlineData(FindingEvidenceArmDisposition.Green)]
    [InlineData(FindingEvidenceArmDisposition.Red)]
    public void CandidateBoundReceipt_RoutesConfirmedRedToDeveloper(FindingEvidenceArmDisposition baselineDisposition)
    {
        const string testClass = "OutsideTests";
        const string failingTest = testClass + ".FailingMethod";
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            foreach (var task in goal.Tasks.Where(task => task.Id != reviewer.Id))
                PassVerification(kernel, goal, task, hasCommittedChanges: task.Id == developer.Id);
            var finding = EvidenceFindingWithRequest("Check the failure", "needs-baseline", classes: [testClass]);
            FailReviewerNeedsWork(kernel, goal, reviewer, "The candidate failure needs a baseline", findings: [finding]);
            var runs = 0;
            var retries = new List<(TaskId TaskId, string Message)>();
            string? escalation = null;
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(CandidateSha),
                focusedEvidenceAttemptCoordinator: new(Path.Combine(root, "attempts"), TrunkBranchName.Default,
                    runInline: true, acquireStableSlotLease: (_, _) => null),
                executionDirectory: root,
                getLandingFileScopes: _ => [],
                runFocusedEvidence: (_, request) =>
                {
                    var red = CandidateRedFindingEvidence(request, CandidateSha, failingTest);
                    var candidate = red.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate);
                    var baseline = red.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Baseline);
                    if (baselineDisposition == FindingEvidenceArmDisposition.Red)
                    {
                        baseline = baseline with
                        {
                            Disposition = baselineDisposition,
                            Passed = false,
                            Summary = "baseline reproduced the candidate failure",
                            Checks = [Assert.Single(candidate.Checks) with
                            {
                                Name = "baseline focused evidence",
                                ArtifactsPath = @"C:\receipts\baseline",
                                TestResultPaths = [@"C:\receipts\baseline\result.trx"]
                            }]
                        };
                    }
                    baseline = baseline with
                    {
                        Sha = BaselineSha,
                        ExecutionReceipt = new("wrong-arm", CandidateSha, "tree")
                    };
                    return ++runs == 2 ? red with { Arms = [candidate, baseline] } : red with { Arms = [candidate] };
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                {
                    retries.Add((taskId, message));
                    return kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
                },
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceRequestDispositions: (goalId, taskId, dispositions) =>
                    kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions),
                writeEscalation: (_, _, message) => escalation = message);
            driver.FindingEvidenceRequestReceiptRecorder = (goalId, taskId, receipt, message) =>
                kernel.RecordFindingEvidenceRequest(goalId, taskId, receipt, message);

            driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.Equal(3, runs);
            var absence = Assert.Single(goal.Timeline, evt =>
                evt.FindingEvidenceRequest?.Decision == FindingEvidenceRequestReceiptDecision.BaselineArmAbsent);
            Assert.Contains("execution receipt wrong-arm commit matches candidate commit", absence.Message);
            Assert.Contains(goal.Timeline, evt =>
                evt.FindingEvidenceRequest?.Decision == FindingEvidenceRequestReceiptDecision.CandidateRerunRed);
            var retry = Assert.Single(retries);
            Assert.Equal(developer.Id, retry.TaskId);
            Assert.StartsWith("ACTIONABLE_CANDIDATE_RED ", retry.Message, StringComparison.Ordinal);
            Assert.Contains("Baseline unavailable;", retry.Message);
            Assert.Null(escalation);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static (bool Accepted, IReadOnlyList<FindingEvidenceArmReceipt> Arms,
        FindingEvidenceRequestReceipt[] Requests, string? AbsenceDetail) ResolveBaseline(string baselineSha)
    {
        const string round = "baseline-arm-isolation";
        const string request = "Infrastructure.Tests:ConductorDriverTests";
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Review focused evidence", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Check baseline commit binding", [task]);
        var finding = EvidenceFindingWithRequest("Run focused evidence", round);
        var batch = new FindingEvidenceBatch(round, request, finding.EvidenceRequest!, [finding], []);
        var result = CandidateRedFindingEvidence(request, CandidateSha, "OutsideTests.FailingMethod");
        var candidate = result.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var baseline = result.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Baseline) with { Sha = baselineSha };
        var initial = result with { Arms = [candidate] };
        var baselineResult = result with { Arms = [candidate, baseline] };
        var root = ConductorDriverTests.CreateTempDirectory();
        var executions = 0;
        string? absenceDetail = null;
        try
        {
            var driver = MakeDriver(getLandingFileScopes: _ => [],
                focusedEvidenceAttemptCoordinator: new(Path.Combine(root, "attempts"), TrunkBranchName.Default,
                    runInline: true, acquireStableSlotLease: (_, _) => null),
                executionDirectory: root,
                recordFindingEvidenceOutcome: (_, _, _, outcome, _) => absenceDetail = outcome.Detail,
                // The initial candidate result is supplied below. The first execution is the baseline attempt.
                runFocusedEvidence: (_, _) => ++executions == 1 ? baselineResult : initial);
            driver.FindingEvidenceRequestReceiptRecorder = (_, _, receipt, message) =>
                kernel.RecordFindingEvidenceRequest(goal.Id, task.Id, receipt, message);

            var accepted = driver.TryResolveMissingBaseline(goal, task, ConductorAutonomyPolicy.Permissive, batch,
                CandidateSha, round, new(round, batch.Identity, []), initial,
                [ConductorDriver.CreateFindingEvidenceArmReceipt(candidate)], out _, out var arms, out _, out _);
            Assert.True(executions > 0, "The baseline attempt must execute before its binding can be checked.");
            var requests = goal.Timeline.Select(evt => evt.FindingEvidenceRequest)
                .OfType<FindingEvidenceRequestReceipt>().ToArray();
            return (accepted, arms, requests, absenceDetail);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
