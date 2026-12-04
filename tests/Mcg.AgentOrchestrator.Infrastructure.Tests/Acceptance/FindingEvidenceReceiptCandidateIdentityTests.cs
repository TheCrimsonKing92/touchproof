using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorDriver;
using CandidateRepository = Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.AcceptanceAttemptCandidateIdentityTests.CandidateRepository;

namespace Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests;

// Each case owns its repositories, attempt files and Git configuration.
public sealed class FindingEvidenceReceiptCandidateIdentityTests : IDisposable
{
    private const string TestClass = "ConductorDriverTests";
    private const string Request = "Infrastructure.Tests:" + TestClass;
    private const string Round = "candidate-identity-round";
    private const string Basis = "candidate-identity-basis";
    private readonly CandidateRepository _repository = new();
    private readonly ReviewFinding _finding = new("candidate-identity-finding", ReviewFindingState.Open,
        new("tests/receipts", TestClass), "Run focused evidence", Category: FindingCategory.TestEvidence,
        EvidenceRequest: new([new("Infrastructure.Tests", TestClass)]));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Request_completion_copies_launch_capture_or_leaves_it_null(bool hadLaunchCapture)
    {
        var task = NewRequestingTask();
        var goal = new AgentOrchestratorKernel().CreateGoal("Publish candidate identities", [task]);
        var candidate = _repository.CreateCandidate(goal);
        var sha = candidate.BranchHeadSha!;
        var tree = _repository.Git(_repository.Worktree(goal), "rev-parse", $"{sha}^{{tree}}");
        var evidence = new FocusedEvidenceRunResult(Request, true, true, "focused evidence passed", []);
        FindingEvidenceCandidateIdentity? identity = null;
        if (hadLaunchCapture)
        {
            var attempt = AcceptanceAttemptCandidateIdentityTests.PersistAndRead(
                _repository.Coordinator("attempts"), candidate, Request);
            identity = Assert.IsType<FindingEvidenceCandidateIdentity>(attempt.CandidateIdentity);
            Assert.Equal(tree, identity.SourceTreeId);
        }

        var receipt = FindingEvidenceRequestCompletion.PrepareReceipt(goal, task, NewBatch(), evidence,
            "completed-receipt", sha, Round, Basis, [], [], true, null, candidateIdentity: identity).Receipt;

        if (hadLaunchCapture)
            Assert.Same(identity, receipt.CandidateIdentity);
        else
            Assert.Null(receipt.CandidateIdentity);
    }

    [Fact]
    public void Missing_baseline_and_green_rerun_receipts_copy_their_respective_launch_captures()
    {
        var kernel = new AgentOrchestratorKernel();
        var task = NewRequestingTask();
        var goal = kernel.CreateGoal("Verify missing baseline", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var candidate = _repository.CreateCandidate(goal);
        var sha = candidate.BranchHeadSha!;
        var now = new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        kernel.RecordTaskDispatch(goal.Id, task.Id, new("fixture", "evidence", _repository.Root, now));
        kernel.RecordTaskVerification(goal.Id, task.Id,
            new("evidence", _repository.Root, 1, "focused evidence requested", "", now.AddMinutes(1)));
        Assert.NotNull(task.LastVerification);

        var red = Evidence(sha, passed: false);
        var green = Evidence(sha, passed: true);
        var recorded = new List<(FindingEvidenceOutcome Outcome, FindingEvidenceReceipt Receipt)>();
        var captures = new List<FindingEvidenceCandidateIdentity>();
        var sourceQueries = 0;
        var coordinator = _repository.Coordinator("attempts", (worktree, args) =>
        {
            // Give only the baseline launch an unavailable source ID to distinguish the two captures.
            if (args[^1].EndsWith("^{tree}", StringComparison.Ordinal) && ++sourceQueries == 1)
                return new(1, "", "fixture Git read failure");
            return new(0, _repository.Git(worktree, args), "");
        });
        var driver = MakeDriver(sha, coordinator, (_, _) =>
        {
            var launch = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(goal.Id.Value));
            captures.Add(Assert.IsType<FindingEvidenceCandidateIdentity>(launch.CandidateIdentity));
            return captures.Count == 1 ? red : green;
        }, recorded);

        Assert.False(driver.TryResolveMissingBaseline(goal, task, ConductorAutonomyPolicy.Permissive, NewBatch(),
            sha, Round, new(Round, "missing-baseline-batch", [], ExecutionBasisIdentity: Basis),
            red, [CreateFindingEvidenceArmReceipt(Assert.Single(red.Arms!))],
            out _, out _, out _, out _));

        Assert.Equal(2, captures.Count);
        Assert.Null(captures[0].SourceTreeId);
        Assert.Equal(_repository.Git(_repository.Worktree(goal), "rev-parse", $"{sha}^{{tree}}"), captures[1].SourceTreeId);
        Assert.Collection(recorded,
            entry =>
            {
                Assert.Equal("baseline-arm-absent", entry.Outcome.DecisionReason);
                Assert.Equal(captures[0], entry.Receipt.CandidateIdentity);
            },
            entry =>
            {
                Assert.Equal("candidate-rerun-green", entry.Outcome.DecisionReason);
                Assert.Equal(captures[1], entry.Receipt.CandidateIdentity);
            });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reused_red_keeps_the_retained_receipt_capture_including_null(bool hadLaunchCapture)
    {
        var settings = new AcceptanceGateEngineSettings();
        var task = NewRequestingTask();
        var developer = new TaskSpec(TaskId.New(), "Supply the candidate", AgentRole.Developer);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Route reused red evidence", [developer, task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var candidate = _repository.CreateCandidate(goal, includeCoreProject: true);
        var sha = candidate.BranchHeadSha!;
        var startedAt = new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        kernel.RecordTaskDispatch(goal.Id, developer.Id, new("fixture", "evidence", _repository.Root, startedAt));
        kernel.RecordTaskVerification(goal.Id, developer.Id,
            new("evidence", _repository.Root, 0, "ok", "", startedAt.AddMinutes(1), MergedReviewFindings: [_finding]));
        Assert.Equal(WorkTaskStatus.Completed, developer.Status);

        var red = Evidence(sha, passed: false);
        var candidateArm = Assert.Single(red.Arms!);
        var baseline = new FocusedEvidenceArmRunResult(FindingEvidenceArm.Baseline, "def5678",
            FindingEvidenceArmDisposition.Green, true, true, "baseline passed", [new("baseline", true, 0, "passed")]);
        var combined = red with { Arms = [candidateArm, baseline] };
        // A retained capture may describe a larger focused request than the subsequent baseline arm.
        var priorAttempt = AcceptanceAttemptCandidateIdentityTests.PersistAndRead(
            _repository.Coordinator("prior"), candidate, Request + ";Core.Tests:OtherSelection");
        var prior = Assert.IsType<FindingEvidenceCandidateIdentity>(priorAttempt.CandidateIdentity);
        Assert.Equal(2, prior.TestProjects.Count);
        var retained = new FindingEvidenceReceipt("retained-red", sha, _finding.EvidenceRequest!, true, false, red.Summary,
            [CreateFindingEvidenceArmReceipt(candidateArm)], FindingRoundFingerprint: "older-round",
            ExecutionBasisIdentity: BuildFindingEvidenceExecutionBasisIdentity(settings),
            CandidateIdentity: hadLaunchCapture ? prior : null);
        Assert.True(FindingEvidenceTrxCoverage.HasContentBoundRedTrxCoverage(retained.Arms![0], [TestClass]));

        var dispatchedAt = startedAt.AddMinutes(2);
        kernel.RecordTaskDispatch(goal.Id, task.Id, new("fixture", "evidence", _repository.Root, dispatchedAt));
        var output = $"""
            WORKER_RESULT:
            files: none
            commands: test
            tests: deferred - focused evidence requested
            blockers: exact-blocker - focused evidence requested
            findings: {JsonSerializer.Serialize(new[] { _finding })}
            touched_anchors: []
            END_WORKER_RESULT
            """;
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id,
            new("evidence", _repository.Root, 1, output, "", dispatchedAt.AddMinutes(1), WorkerResultPresent: true));
        kernel.RecordFindingEvidenceOutcome(goal.Id, task.Id, _finding.StableId,
            new(true, retained.ReceiptId, ResultReason: FindingEvidenceOutcomeReason.CandidateRed), retained);

        var recorded = new List<(FindingEvidenceOutcome Outcome, FindingEvidenceReceipt Receipt)>();
        var coordinator = _repository.Coordinator("attempts");
        var driver = MakeDriver(sha, coordinator, (_, _) => combined, recorded, kernel, settings);

        driver.TryBuildFindingEvidenceRequest(goal, task, ConductorAutonomyPolicy.Permissive, out _);

        Assert.Same(retained, Assert.Single(recorded.Where(entry => entry.Outcome.DecisionReason == "reused-red")).Receipt);
        var resolved = Assert.Single(recorded.Where(entry => entry.Outcome.DecisionReason == "reused-red-baseline-attribution")).Receipt;
        Assert.Contains(resolved.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
        var baselineAttempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(goal.Id.Value));
        var baselineCapture = Assert.IsType<FindingEvidenceCandidateIdentity>(baselineAttempt.CandidateIdentity);
        Assert.Equal(prior.SourceTreeId, baselineCapture.SourceTreeId);
        Assert.Single(baselineCapture.TestProjects);
        if (hadLaunchCapture)
            Assert.Equal(prior, resolved.CandidateIdentity);
        else
            Assert.Null(resolved.CandidateIdentity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Provenance_round_trips_outside_receipt_equality_and_null_is_omitted(bool web)
    {
        var options = new JsonSerializerOptions(web ? JsonSerializerDefaults.Web : JsonSerializerDefaults.General);
        var legacy = web ? """
            { "receiptId": "legacy", "candidateSha": "abc1234", "request": { "selections": [] },
              "accepted": true, "passed": true, "summary": "evidence" }
            """ : """
            { "ReceiptId": "legacy", "CandidateSha": "abc1234", "Request": { "selections": [] },
              "Accepted": true, "Passed": true, "Summary": "evidence" }
            """;
        var receipt = Assert.IsType<FindingEvidenceReceipt>(JsonSerializer.Deserialize<FindingEvidenceReceipt>(legacy, options));
        Assert.Equal("legacy", receipt.ReceiptId);
        Assert.Null(receipt.CandidateIdentity);
        var property = web ? "candidateIdentity" : "CandidateIdentity";
        using var legacyRoundTrip = JsonDocument.Parse(JsonSerializer.Serialize(receipt, options));
        Assert.False(legacyRoundTrip.RootElement.TryGetProperty(property, out _));

        var identity = new FindingEvidenceCandidateIdentity(new string('1', 40), null,
            [new("Infrastructure.Tests", CandidateRepository.InfrastructureDirectory, new string('2', 40), null)]);
        var green = Evidence(receipt.CandidateSha, passed: true);
        var first = receipt with
        {
            CandidateIdentity = identity,
            ExecutionBasisIdentity = Basis,
            Request = _finding.EvidenceRequest!,
            Arms = [CreateFindingEvidenceArmReceipt(Assert.Single(green.Arms!))],
            RequestDispositions = [new(_finding.StableId, Request, "executed-focused-evidence")]
        };
        var second = first with { CandidateIdentity = identity with { SourceTreeId = null, SourceTreeIdReason = "Git read failed" } };
        Assert.NotEqual(first.CandidateIdentity, second.CandidateIdentity);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, second with { ExecutionBasisIdentity = "different-basis" });
        Assert.True(IsReusableGreenFindingEvidenceReceipt(first, first.CandidateSha, Basis));
        Assert.True(IsReusableGreenFindingEvidenceReceipt(second, second.CandidateSha, Basis));
        Assert.False(IsReusableGreenFindingEvidenceReceipt(first, first.CandidateSha, "different-basis"));

        var current = JsonSerializer.Serialize(first, options);
        using var currentDocument = JsonDocument.Parse(current);
        Assert.Equal(JsonValueKind.Object, currentDocument.RootElement.GetProperty(property).ValueKind);
        Assert.Equal(identity, JsonSerializer.Deserialize<FindingEvidenceReceipt>(current, options)!.CandidateIdentity);
    }

    public void Dispose() => _repository.Dispose();

    private static TaskSpec NewRequestingTask() => new(TaskId.New(), "Verify focused evidence", AgentRole.Tester);

    private FindingEvidenceBatch NewBatch() => new(Request, Request, _finding.EvidenceRequest!, [_finding], []);

    private ConductorDriver MakeDriver(string sha, ConductorParallelAcceptanceAttemptCoordinator coordinator,
        Func<Goal, string, FocusedEvidenceRunResult> runFocusedEvidence,
        List<(FindingEvidenceOutcome Outcome, FindingEvidenceReceipt Receipt)> recorded,
        AgentOrchestratorKernel? kernel = null, AcceptanceGateEngineSettings? settings = null) => new(
        getFacts: _ => GoalLifecycleFacts.None, getRunningPaidWorkerCount: () => 0, createWorkspace: _ => _repository.Root,
        dispatchAndStart: _ => throw new InvalidOperationException("Unexpected dispatch."),
        startRecordedDispatches: null, buildServerShutdown: null,
        runAcceptanceVerification: _ => throw new InvalidOperationException("Unexpected acceptance run."),
        runAdvisorySemanticAcceptance: null, retryTask: null,
        recordTaskNote: (goal, task, note) => kernel?.RecordTaskNote(goal, task, note),
        recordCriterionRetryFeedback: null, clearCriterionRetryFeedback: null,
        rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected rebase."),
        land: (_, _) => throw new InvalidOperationException("Unexpected landing."), afterSuccessfulLanding: null,
        record: _ => { }, cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
        writeEscalation: (_, _, _) => { }, classifyChangeRisk: _ => null,
        getLandingFileScopes: _ => [], executionDirectory: _repository.ExecutionDirectory,
        getPreReviewEvidenceContext: _ => new(sha, [], null, "No mapped pre-review tests.",
            NoApplicableTests: true, MappingNeedsInput: false),
        getFindingEvidenceEngineSettings: _ => settings ?? new(),
        recordFindingEvidenceRequest: (goal, task, message) => kernel?.RecordFindingEvidenceRequest(goal, task, message),
        recordFindingEvidenceRun: (goal, task, message) => kernel?.RecordFindingEvidenceRun(goal, task, message),
        retryTaskWithCause: kernel is null ? null : (goal, task, reason, round, cause) =>
            kernel.RetryTask(goal, task, reason, cause, retryRoundKind: round),
        focusedEvidenceAttemptCoordinator: coordinator, runFocusedEvidence: runFocusedEvidence,
        recordFindingEvidenceOutcome: (_, _, _, outcome, receipt) =>
            recorded.Add((outcome, Assert.IsType<FindingEvidenceReceipt>(receipt))));

    private FocusedEvidenceRunResult Evidence(string sha, bool passed)
    {
        var path = Path.Combine(_repository.Root, passed ? "passed.trx" : "failed.trx");
        File.WriteAllText(path, $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <TestDefinitions><UnitTest id="selection"><TestMethod className="Fixtures.{TestClass}" name="Runs" /></UnitTest></TestDefinitions>
              <Results><UnitTestResult testId="selection" outcome="{(passed ? "Passed" : "Failed")}" /></Results>
              <ResultSummary><Counters total="1" executed="1" passed="{(passed ? 1 : 0)}" failed="{(passed ? 0 : 1)}" /></ResultSummary>
            </TestRun>
            """);
        var summary = passed ? "focused evidence passed" : "assertion failed";
        var check = new AcceptanceCheckResult("candidate focused evidence", passed, passed ? 0 : 1, summary,
            TestResultPaths: [path], FailingTestIdentities: passed ? [] : [$"{TestClass}.Runs"], ExecutedTestCount: 1);
        return new(Request, true, passed, summary, [check], Arms:
            [new(FindingEvidenceArm.Candidate, sha, passed ? FindingEvidenceArmDisposition.Green : FindingEvidenceArmDisposition.Red,
                true, passed, summary, [check])],
            OutcomeReason: passed ? null : FindingEvidenceOutcomeReason.CandidateRed);
    }
}
