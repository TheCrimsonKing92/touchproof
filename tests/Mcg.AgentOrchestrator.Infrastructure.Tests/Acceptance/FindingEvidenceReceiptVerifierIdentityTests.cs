using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorDriver;

namespace Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests;

public sealed class FindingEvidenceReceiptVerifierIdentityTests : IDisposable
{
    private const string CandidateSha = "abc1234";
    private const string TestClass = "ConductorDriverTests";
    private const string RequestText = "Infrastructure.Tests:" + TestClass;
    private const string Round = "verifier-identity-round";
    private const string Basis = "verifier-identity-basis";
    private static readonly Assembly App = typeof(ConductorParallelAcceptanceAttemptCoordinator).Assembly;
    private static readonly Assembly Infrastructure = typeof(GoalAcceptanceVerifier).Assembly;
    private static readonly IReadOnlyList<AgentDefinition> Agents = AgentCatalog.Default().Agents;

    private readonly string _root = Directory.CreateTempSubdirectory("receipt-verifier-").FullName;
    private readonly TaskId _requestingTaskId = TaskId.New();
    private readonly ReviewFinding _finding = new("verifier-identity-finding", ReviewFindingState.Open,
        new("tests/receipts", TestClass), "Run focused evidence", Category: FindingCategory.TestEvidence,
        EvidenceRequest: new([new("Infrastructure.Tests", TestClass)]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Receipt_json_round_trips_identity_omits_null_and_reads_legacy_as_null(bool web)
    {
        var options = new JsonSerializerOptions(web ? JsonSerializerDefaults.Web : JsonSerializerDefaults.General);
        var legacy = web ? """
            { "receiptId": "receipt", "candidateSha": "abc1234", "request": { "selections": [] },
              "accepted": true, "passed": true, "summary": "evidence" }
            """ : """
            { "ReceiptId": "receipt", "CandidateSha": "abc1234", "Request": { "selections": [] },
              "Accepted": true, "Passed": true, "Summary": "evidence" }
            """;
        var receipt = Assert.IsType<FindingEvidenceReceipt>(JsonSerializer.Deserialize<FindingEvidenceReceipt>(legacy, options));
        Assert.Equal("receipt", receipt.ReceiptId);
        Assert.Null(receipt.VerifierIdentity);

        var property = web ? "verifierIdentity" : "VerifierIdentity";
        using var legacyRoundTrip = JsonDocument.Parse(JsonSerializer.Serialize(receipt, options));
        Assert.False(legacyRoundTrip.RootElement.TryGetProperty(property, out _));

        var identity = new FindingEvidenceVerifierIdentity(
            new("app-version", "unknown", null, "Assembly location is empty."),
            new("unknown", new string('a', 64), "Informational version attribute is missing.", null));
        var current = JsonSerializer.Serialize(receipt with { VerifierIdentity = identity }, options);
        using var currentDocument = JsonDocument.Parse(current);
        Assert.Equal(JsonValueKind.Object, currentDocument.RootElement.GetProperty(property).ValueKind);
        Assert.Equal(identity, JsonSerializer.Deserialize<FindingEvidenceReceipt>(current, options)!.VerifierIdentity);
    }

    [Theory]
    [InlineData("request-completion")]
    [InlineData("missing-baseline")]
    [InlineData("candidate-rerun-green")]
    [InlineData("reused-red-baseline")]
    [InlineData("timed-out-rerun")]
    public void Receipt_writers_record_distinct_identity_per_loaded_host(string writer)
    {
        var green = GreenEvidence();
        var first = WriteReceipt(writer, green, null, "first");
        var otherHost = new AssemblyLoadContext("alternate-receipt-verifier", isCollectible: true);
        try
        {
            // File-backed fixtures supply distinct loaded images without invoking verifier code from them.
            var otherApp = otherHost.LoadFromAssemblyPath(typeof(AgentOrchestratorKernel).Assembly.Location);
            var otherInfrastructure = otherHost.LoadFromAssemblyPath(typeof(FindingEvidenceReceiptVerifierIdentityTests).Assembly.Location);
            var second = WriteReceipt(writer, green, (otherApp, otherInfrastructure), "second");

            Assert.Equal(CandidateSha, first.CandidateSha);
            Assert.Equal(CandidateSha, second.CandidateSha);
            var firstIdentity = Assert.IsType<FindingEvidenceVerifierIdentity>(first.VerifierIdentity);
            var secondIdentity = Assert.IsType<FindingEvidenceVerifierIdentity>(second.VerifierIdentity);
            AssertEntry(firstIdentity.App, App);
            AssertEntry(firstIdentity.Infrastructure, Infrastructure);
            AssertEntry(secondIdentity.App, otherApp);
            AssertEntry(secondIdentity.Infrastructure, otherInfrastructure);
            Assert.NotEqual(firstIdentity.App.Sha256, secondIdentity.App.Sha256);
            Assert.NotEqual(firstIdentity.Infrastructure.Sha256, secondIdentity.Infrastructure.Sha256);
            Assert.Equal(JsonSerializer.Serialize(first with { VerifierIdentity = null }),
                JsonSerializer.Serialize(second with { VerifierIdentity = null }));
        }
        finally
        {
            otherHost.Unload();
        }
    }

    [Theory]
    [InlineData("request-completion", true)]
    [InlineData("timed-out-rerun", false)]
    public void Receipt_writer_records_unknown_with_reason_for_unreadable_assembly(string writer, bool pathless)
    {
        var loadContext = new AssemblyLoadContext("pathless-receipt-verifier", isCollectible: true);
        try
        {
            using var stream = File.OpenRead(App.Location);
            var app = pathless ? loadContext.LoadFromStream(stream) :
                AssemblyBuilder.DefineDynamicAssembly(new("VersionlessReceiptVerifier"), AssemblyBuilderAccess.RunAndCollect);
            var receipt = writer == "request-completion"
                ? CompleteRequest((app, Infrastructure))
                : RerunTimedOutSelection((app, Infrastructure));
            var identity = Assert.IsType<FindingEvidenceVerifierIdentity>(receipt.VerifierIdentity);
            Assert.Equal("unknown", identity.App.Sha256);
            Assert.False(string.IsNullOrWhiteSpace(identity.App.Sha256Reason));
            if (pathless)
            {
                Assert.Contains("location", identity.App.Sha256Reason, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(InformationalVersion(App), identity.App.InformationalVersion);
                Assert.Null(identity.App.InformationalVersionReason);
            }
            else
            {
                Assert.Equal("unknown", identity.App.InformationalVersion);
                Assert.Contains("attribute", identity.App.InformationalVersionReason, StringComparison.OrdinalIgnoreCase);
            }
            AssertEntry(identity.Infrastructure, Infrastructure);
        }
        finally
        {
            loadContext.Unload();
        }
    }

    [Theory]
    [InlineData(Basis, true)]
    [InlineData("different-basis", false)]
    public void Reuse_check_ignores_verifier_identity(string requestedBasis, bool expectedReusable)
    {
        var green = GreenEvidence();
        var receipt = new FindingEvidenceReceipt("green-receipt", CandidateSha, _finding.EvidenceRequest!, true, true, green.Summary,
            [CreateFindingEvidenceArmReceipt(green.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate))],
            [new(_finding.StableId, RequestText, "executed-focused-evidence")], ExecutionBasisIdentity: Basis);
        var firstIdentity = AcceptanceVerifierAssemblyIdentity.CaptureExecuting().ToReceiptIdentity();
        var secondIdentity = firstIdentity with { App = firstIdentity.App with { Sha256 = new string('b', 64) } };
        var first = receipt with { VerifierIdentity = firstIdentity };
        var second = receipt with { VerifierIdentity = secondIdentity };

        Assert.NotEqual(first.VerifierIdentity, second.VerifierIdentity);
        Assert.Equal(expectedReusable, IsReusableGreenFindingEvidenceReceipt(receipt, CandidateSha, requestedBasis));
        Assert.Equal(expectedReusable, IsReusableGreenFindingEvidenceReceipt(first, CandidateSha, requestedBasis));
        Assert.Equal(expectedReusable, IsReusableGreenFindingEvidenceReceipt(second, CandidateSha, requestedBasis));
        Assert.Equal(receipt, first);
        Assert.Equal(first, second);
        Assert.Equal(receipt.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(receipt, second with { ExecutionBasisIdentity = "different-basis" });
    }

    public void Dispose() => BoundedDirectoryRemoval.Remove(_root, []);

    private FindingEvidenceReceipt WriteReceipt(string writer, FocusedEvidenceRunResult green,
        (Assembly App, Assembly Infrastructure)? host, string runDirectory) => writer switch
    {
        "request-completion" => CompleteRequest(host),
        "missing-baseline" or "candidate-rerun-green" => ResolveMissingBaseline(writer, host, green, runDirectory),
        "reused-red-baseline" => ResolveReusedRed(host, runDirectory),
        "timed-out-rerun" => RerunTimedOutSelection(host, runDirectory),
        _ => throw new ArgumentOutOfRangeException(nameof(writer), writer, null)
    };

    private FindingEvidenceReceipt CompleteRequest((Assembly App, Assembly Infrastructure)? host)
    {
        var (goal, task) = CreateRequestingTask();
        var evidence = new FocusedEvidenceRunResult(RequestText, true, true, "focused evidence passed", []);
        return FindingEvidenceRequestCompletion.PrepareReceipt(goal, task, NewBatch(), evidence,
            "completed-receipt", CandidateSha, Round, Basis, [], [], true, null, host).Receipt;
    }

    private FindingEvidenceReceipt ResolveMissingBaseline(string writer, (Assembly App, Assembly Infrastructure)? host,
        FocusedEvidenceRunResult green, string runDirectory)
    {
        var clock = new FixtureClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var task = NewRequestingTask();
        var goal = kernel.CreateGoal("Verify focused evidence", [task]);
        kernel.ActivateGoal(goal.Id, Agents);
        kernel.RecordTaskDispatch(goal.Id, task.Id, new("fixture", "evidence", _root, clock.Next()));
        kernel.RecordTaskVerification(goal.Id, task.Id,
            new("evidence", _root, 1, "focused evidence requested", "", clock.Next()));
        Assert.NotNull(task.LastVerification);

        var candidateOnly = RedEvidence();
        var recorded = new List<(FindingEvidenceOutcome Outcome, FindingEvidenceReceipt Receipt)>();
        var runs = 0;
        var driver = MakeDriver(InlineCoordinator(runDirectory),
            runFocusedEvidence: (_, _) => ++runs == 1 ? candidateOnly : green,
            recordFindingEvidenceOutcome: (_, _, _, outcome, receipt) => recorded.Add((outcome, Assert.IsType<FindingEvidenceReceipt>(receipt))));
        driver.ReceiptVerifierHostForTests = host;

        Assert.False(driver.TryResolveMissingBaseline(goal, task, ConductorAutonomyPolicy.Permissive, NewBatch(),
            CandidateSha, Round, new(Round, "missing-baseline-batch", [], ExecutionBasisIdentity: Basis),
            candidateOnly, [CreateFindingEvidenceArmReceipt(candidateOnly.Arms![0])],
            out _, out _, out _, out _));

        Assert.Equal(2, runs);
        Assert.Equal(new[] { "baseline-arm-absent", "candidate-rerun-green" }, recorded.Select(item => item.Outcome.DecisionReason));
        return Assert.Single(recorded.Where(item => item.Outcome.DecisionReason ==
            (writer == "missing-baseline" ? "baseline-arm-absent" : "candidate-rerun-green"))).Receipt;
    }

    private FindingEvidenceReceipt ResolveReusedRed((Assembly App, Assembly Infrastructure)? host, string runDirectory)
    {
        var settings = new AcceptanceGateEngineSettings();
        var task = NewRequestingTask();
        var developer = new TaskSpec(TaskId.New(), "Supply the candidate", AgentRole.Developer);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Route reused red evidence", [developer, task]);
        kernel.ActivateGoal(goal.Id, Agents);
        var startedAt = new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        CompleteOwner(kernel, goal, developer, _finding, startedAt, startedAt.AddMinutes(1));

        var source = RedEvidence(WriteTrx(passed: false));
        var candidate = Assert.Single(source.Arms!);
        var baseline = new FocusedEvidenceArmRunResult(FindingEvidenceArm.Baseline, "def5678",
            FindingEvidenceArmDisposition.Green, true, true, "baseline passed", [new("baseline", true, 0, "passed")]);
        var combined = source with { Arms = [candidate, baseline] };
        var retained = new FindingEvidenceReceipt("retained-red", CandidateSha, _finding.EvidenceRequest!, true, false, source.Summary,
            [CreateFindingEvidenceArmReceipt(candidate)], FindingRoundFingerprint: "older-round",
            ExecutionBasisIdentity: BuildFindingEvidenceExecutionBasisIdentity(settings));
        Assert.True(FindingEvidenceTrxCoverage.HasContentBoundRedTrxCoverage(retained.Arms![0], [TestClass]));

        var dispatchedAt = startedAt.AddMinutes(2);
        kernel.RecordTaskDispatch(goal.Id, task.Id, new("test-worker", "test", _root, dispatchedAt));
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
            new("test", _root, 1, output, "", dispatchedAt.AddMinutes(1), WorkerResultPresent: true));
        kernel.RecordFindingEvidenceOutcome(goal.Id, task.Id, _finding.StableId,
            new(true, retained.ReceiptId, ResultReason: FindingEvidenceOutcomeReason.CandidateRed), retained);

        var recorded = new List<(FindingEvidenceOutcome Outcome, FindingEvidenceReceipt Receipt)>();
        var driver = MakeDriver(InlineCoordinator(runDirectory), runFocusedEvidence: (_, _) => combined,
            settings: settings, kernel: kernel,
            recordFindingEvidenceOutcome: (_, _, _, outcome, receipt) => recorded.Add((outcome, Assert.IsType<FindingEvidenceReceipt>(receipt))));
        driver.ReceiptVerifierHostForTests = host;

        driver.TryBuildFindingEvidenceRequest(goal, task, ConductorAutonomyPolicy.Permissive, out _);
        var reused = Assert.Single(recorded.Where(item => item.Outcome.DecisionReason == "reused-red"));
        Assert.Same(retained, reused.Receipt);
        var resolved = Assert.Single(recorded.Where(item => item.Outcome.DecisionReason == "reused-red-baseline-attribution"));
        Assert.Contains(resolved.Receipt.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
        return resolved.Receipt;
    }

    private FindingEvidenceReceipt RerunTimedOutSelection((Assembly App, Assembly Infrastructure)? host, string runDirectory = "unknown")
    {
        var clock = new FixtureClock();
        var kernel = new AgentOrchestratorKernel(clock);
        kernel.ConfigureCandidateIdentityResolver(_ => new("patch", "base", "manifest"));
        var developer = new TaskSpec(TaskId.New(), "Supply focused evidence", AgentRole.Developer);
        var tester = NewRequestingTask();
        var goal = kernel.CreateGoal("Retry the timed-out selection", [developer, tester]);
        kernel.ActivateGoal(goal.Id, Agents);
        var finding = _finding with { Severity = FindingSeverity.Advisory };
        CompleteOwner(kernel, goal, developer, finding, clock.Next(), clock.Next());

        const string priorReceiptId = "timeout-source";
        var coordinator = InlineCoordinator(runDirectory);
        var dispositions = new[] { new FindingEvidenceRequestDisposition(finding.StableId, RequestText, "executed") };
        var source = coordinator.EvaluateFocusedEvidence(
            ConductorParallelAcceptanceCandidate.Create(goal, 0, [], CandidateSha, null), ConductorAutonomyPolicy.Permissive,
            RequestText, (_, request, _, _) => TimeoutEvidence(request, timedOut: true), new(Round, "timeout-source-batch", dispositions));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, source.Kind);
        Assert.True(coordinator.RecordFocusedEvidenceRequestDispositions(source.Attempt, Round, priorReceiptId, dispositions));
        coordinator.MarkReconciled(source.Attempt);
        kernel.RecordFindingEvidenceOutcome(goal.Id, developer.Id, finding.StableId, new(false, priorReceiptId),
            new(priorReceiptId, CandidateSha, finding.EvidenceRequest!, true, false, "original timeout", RequestDispositions: dispositions));

        void DispatchTester() => kernel.RecordTaskDispatch(goal.Id, tester.Id, new("fixture", "verify", _root, clock.Next()));
        void CompleteTester()
        {
            DispatchTester();
            const string output = "WORKER_RESULT:\nfiles: none\ntests: inconclusive - inspected focused receipts\nblockers: none\nEND_WORKER_RESULT";
            kernel.RecordDispatchExecutionResult(goal.Id, tester.Id, new("verify", _root, 0, output, "", clock.Next(),
                WorkerResultPresent: true, DispatchStartedAt: tester.LastDispatch!.DispatchedAt));
            Assert.Equal(WorkTaskStatus.Failed, tester.Status);
        }

        CompleteTester();
        clock.Next();
        kernel.RetryTask(goal.Id, tester.Id, "fixture round", RetryCause.EnvironmentApparatusFailure);
        CompleteTester();
        Assert.True(TesterInconclusiveRoundInputsReader.Read(goal, tester)!.InputsUnchanged);
        var requests = new List<string>();
        var driver = MakeDriver(coordinator, (_, request) =>
            {
                requests.Add(request);
                return TimeoutEvidence(request, timedOut: false);
            }, (_, _, id, outcome, receipt) => kernel.RecordFindingEvidenceOutcome(goal.Id, developer.Id, id, outcome, receipt),
            kernel: kernel, dispatch: _ =>
            {
                DispatchTester();
                return DispatchStartOutcome.Started();
            });
        driver.ReceiptVerifierHostForTests = host;
        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal(RequestText, Assert.Single(requests));
        return Assert.Single(developer.LastVerification!.FindingEvidenceReceipts!.Where(item => item.ReceiptId != priorReceiptId));
    }

    private (Goal Goal, TaskSpec Task) CreateRequestingTask()
    {
        var task = NewRequestingTask();
        var kernel = new AgentOrchestratorKernel();
        return (kernel.CreateGoal("Verify focused evidence", [task]), task);
    }

    private TaskSpec NewRequestingTask() => new(_requestingTaskId, "Verify focused evidence", AgentRole.Tester);

    private FindingEvidenceBatch NewBatch() => new(RequestText, RequestText, _finding.EvidenceRequest!, [_finding], []);

    private void CompleteOwner(AgentOrchestratorKernel kernel, Goal goal, TaskSpec owner, ReviewFinding finding,
        DateTimeOffset start, DateTimeOffset complete)
    {
        kernel.RecordTaskDispatch(goal.Id, owner.Id, new("fixture", "evidence", _root, start));
        kernel.RecordTaskVerification(goal.Id, owner.Id, new("evidence", _root, 0, "ok", "", complete,
            MergedReviewFindings: [finding]));
        Assert.Equal(WorkTaskStatus.Completed, owner.Status);
    }

    private ConductorDriver MakeDriver(ConductorParallelAcceptanceAttemptCoordinator focusedEvidenceAttemptCoordinator,
        Func<Goal, string, FocusedEvidenceRunResult> runFocusedEvidence,
        Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?> recordFindingEvidenceOutcome,
        AcceptanceGateEngineSettings? settings = null, AgentOrchestratorKernel? kernel = null,
        Func<Goal, DispatchStartOutcome>? dispatch = null) => new(
        getFacts: _ => GoalLifecycleFacts.None, getRunningPaidWorkerCount: () => 0, createWorkspace: _ => _root,
        dispatchAndStart: dispatch ?? (_ => throw new InvalidOperationException("Unexpected dispatch.")),
        startRecordedDispatches: null, buildServerShutdown: null,
        runAcceptanceVerification: _ => throw new InvalidOperationException("Unexpected acceptance run."),
        runAdvisorySemanticAcceptance: null, retryTask: null,
        recordTaskNote: (goal, task, note) => kernel?.RecordTaskNote(goal, task, note),
        recordCriterionRetryFeedback: null, clearCriterionRetryFeedback: null,
        rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected rebase."),
        land: (_, _) => throw new InvalidOperationException("Unexpected landing."), afterSuccessfulLanding: null,
        record: _ => { }, cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
        writeEscalation: (_, _, _) => { }, classifyChangeRisk: _ => null,
        getLandingFileScopes: _ => [], executionDirectory: _root,
        getPreReviewEvidenceContext: _ => new(CandidateSha, [], null, "No mapped pre-review tests.",
            NoApplicableTests: true, MappingNeedsInput: false),
        getFindingEvidenceEngineSettings: _ => settings ?? new(),
        recordFindingEvidenceRequest: (goal, task, message) => kernel?.RecordFindingEvidenceRequest(goal, task, message),
        recordFindingEvidenceRun: (goal, task, message) => kernel?.RecordFindingEvidenceRun(goal, task, message),
        retryTaskWithCause: kernel is null ? null : (goal, task, reason, round, cause) =>
            kernel.RetryTask(goal, task, reason, cause, retryRoundKind: round),
        focusedEvidenceAttemptCoordinator: focusedEvidenceAttemptCoordinator, runFocusedEvidence: runFocusedEvidence,
        recordFindingEvidenceOutcome: recordFindingEvidenceOutcome);

    private static FocusedEvidenceRunResult TimeoutEvidence(string request, bool timedOut)
    {
        const string checkName = "reviewer focused evidence: Infrastructure.Tests FullyQualifiedName~" + TestClass;
        const string selection = "reviewer-focused-evidence-infrastructure-tests-fullyqualifiedname-conductordrivertests";
        var check = timedOut
            ? new AcceptanceCheckResult($"acceptance-check-timeout: {selection} elapsed=40m budget=40m", false, -1,
                "no TRX", FailureClassification: "timed-out")
            : new AcceptanceCheckResult(checkName, true, 0, "passed");
        return new(request, true, !timedOut, "focused selection", [check], Coverage: new([new(RequestText, [checkName])]));
    }

    private FocusedEvidenceRunResult GreenEvidence()
    {
        var trx = WriteTrx(passed: true);
        var check = new AcceptanceCheckResult("candidate focused evidence", true, 0, "passed", TestResultPaths: [trx], ExecutedTestCount: 1);
        return new(RequestText, true, true, "focused evidence passed", [check], Arms:
            [new(FindingEvidenceArm.Candidate, CandidateSha, FindingEvidenceArmDisposition.Green, true, true, "candidate passed", [check])]);
    }

    private static FocusedEvidenceRunResult RedEvidence(string? trx = null)
    {
        var check = new AcceptanceCheckResult("candidate focused evidence", false, 1, "assertion failed",
            TestResultPaths: trx is null ? [] : [trx], FailingTestIdentities: [$"{TestClass}.Runs"], ExecutedTestCount: 1);
        return new(RequestText, true, false, "focused evidence failed", [check], Arms:
            [new(FindingEvidenceArm.Candidate, CandidateSha, FindingEvidenceArmDisposition.Red, true, false, "candidate failed", [check])],
            OutcomeReason: FindingEvidenceOutcomeReason.CandidateRed);
    }

    private string WriteTrx(bool passed)
    {
        var path = Path.Combine(_root, passed ? "passed.trx" : "failed.trx");
        File.WriteAllText(path, $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <TestDefinitions><UnitTest id="selection"><TestMethod className="Fixtures.{TestClass}" name="Runs" /></UnitTest></TestDefinitions>
              <Results><UnitTestResult testId="selection" outcome="{(passed ? "Passed" : "Failed")}" /></Results>
              <ResultSummary><Counters total="1" executed="1" passed="{(passed ? 1 : 0)}" failed="{(passed ? 0 : 1)}" /></ResultSummary>
            </TestRun>
            """);
        return path;
    }

    private sealed class FixtureClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        internal DateTimeOffset Next() => UtcNow = UtcNow.AddMinutes(1);
    }

    private ConductorParallelAcceptanceAttemptCoordinator InlineCoordinator(string directory) =>
        new(Path.Combine(_root, directory), TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null);

    private static string? InformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    private static void AssertEntry(FindingEvidenceVerifierAssembly entry, Assembly assembly)
    {
        var version = InformationalVersion(assembly);
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Equal(version, entry.InformationalVersion);
        using var stream = File.OpenRead(assembly.Location);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(stream)), entry.Sha256);
        Assert.Null(entry.InformationalVersionReason);
        Assert.Null(entry.Sha256Reason);
    }
}
