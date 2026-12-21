using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverTests;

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
            return (Assert.IsType<RemoteFirstFocusedEvidence.ArmReceipt>(outcome?.Receipt), Assert.Single(results));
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
