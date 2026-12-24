global using static ConductorDriverFixture;

using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Xml.Linq;

public class ConductorDriverFixture : ConductorDriverSharedHelpers
{
    // ── Helpers ──────────────────────────────────────────────────────────────
    internal static IReadOnlyList<AgentDefinition> DefaultAgents() => AgentCatalog.Default().Agents;

    internal static ConductorParallelAcceptanceAttemptCoordinator SeedLiveAcceptanceAttempt(
        string root,
        Goal goal) =>
        ConductorDriverTestHelpers.SeedLiveAcceptanceAttempt(root, goal);

    internal static (AgentOrchestratorKernel Kernel, Goal Goal) SimpleGoal(string objective = "Test goal")
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), objective);
        return (kernel, goal);
    }
    internal static (AgentOrchestratorKernel Kernel, Goal Goal) SoftwareGoal(string objective = "Review retry goal")
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(kernel, DefaultAgents(), objective);
        return (kernel, goal);
    }

    internal static (AgentOrchestratorKernel Kernel, Goal Goal) ReviewGoalWithoutTester()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(
            "Pre-review evidence goal",
            [
                new TaskSpec(TaskId.New(), "Implement the change", AgentRole.Developer),
                new TaskSpec(TaskId.New(), "Review the change", AgentRole.Reviewer)
            ]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        return (kernel, goal);
    }

    internal static void DispatchTask(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        string command = "test.exe",
        string? reviewFindingTouchProofDiagnostic = null,
        IReadOnlyList<ReviewFindingLocation>? reviewFindingTouchedAnchors = null,
        string workingDirectory = "C:\\tmp",
        string? baseCommit = null)
    {
        var dispatch = new TaskDispatchRecord(
            "test-worker",
            command,
            workingDirectory,
            DateTimeOffset.UtcNow,
            BaseCommit: baseCommit,
            ReviewFindingTouchedAnchors: reviewFindingTouchedAnchors,
            ReviewFindingTouchProofDiagnostic: reviewFindingTouchProofDiagnostic);
        kernel.RecordTaskDispatch(goal.Id, task.Id, dispatch);
    }

    internal static void PassVerification(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        bool hasCommittedChanges = false)
    {
        DispatchTask(kernel, goal, task);
        var verification = new TaskVerificationRecord(
            "test.exe",
            "C:\\tmp",
            0,
            "ok",
            "",
            DateTimeOffset.UtcNow,
            HasCommittedChanges: hasCommittedChanges);
        kernel.RecordTaskVerification(goal.Id, task.Id, verification);
    }

    internal static void FailVerification(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task)
    {
        DispatchTask(kernel, goal, task);
        // RecordDispatchExecutionResult sets WorkTaskStatus.Failed; RecordTaskVerification does not
        var verification = new TaskVerificationRecord("test.exe", "C:\\tmp", 1, "fail", "error", DateTimeOffset.UtcNow);
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id, verification);
    }

    internal static void FailReviewerNeedsWork(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec reviewer,
        string blocker,
        string? evidenceRequest = null,
        string? stdoutPath = "C:\\tmp\\reviewer.out.log",
        IReadOnlyList<ReviewFinding>? findings = null,
        string? reviewedCommit = null, FindingCategory implicitFindingCategory = FindingCategory.Unspecified, IReadOnlyList<ReviewFindingLocation>? touchedAnchors = null)
    {
        DispatchTask(kernel, goal, reviewer, "review", baseCommit: reviewedCommit, reviewFindingTouchedAnchors: touchedAnchors);
        var effectiveFindings = (findings ?? blocker
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select((finding, index) => new ReviewFinding(
                    $"finding-{index + 1}",
                    ReviewFindingState.Open,
                    new ReviewFindingLocation("src/Test.cs", $"Test.Run{index + 1}"),
                    finding, Category: implicitFindingCategory))
                .ToArray())
            .ToArray();
        if (!string.IsNullOrWhiteSpace(evidenceRequest))
        {
            var parts = evidenceRequest.Split(':', 2, StringSplitOptions.TrimEntries);
            var selections = parts[1]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(testClass => new FindingEvidenceSelection(
                    parts[0],
                    testClass))
                .ToArray();
            effectiveFindings[0] = effectiveFindings[0] with
            {
                EvidenceRequest = new FindingEvidenceRequest(selections)
            };
        }
        var lines = new List<string>
        {
            "Findings first.",
            "WORKER_RESULT:",
            "files: none",
            "commands: review",
            "tests: pass - inspected evidence",
            $"blockers: {blocker}",
            $"findings: {JsonSerializer.Serialize(effectiveFindings)}",
            "touched_anchors: []"
        };
        lines.Add("verdict: needs-work");
        lines.Add("END_WORKER_RESULT");
        var stdout = string.Join(Environment.NewLine, lines);
        var verification = new TaskVerificationRecord(
            "review",
            "C:\\tmp",
            1,
            stdout,
            "",
            DateTimeOffset.UtcNow,
            StandardOutputPath: stdoutPath,
            WorkerResultPresent: true,
            ReviewedCommit: reviewedCommit);
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, verification);
    }

    internal static void FailStructuredReviewerRound(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec reviewer,
        string command,
        IReadOnlyList<ReviewFinding> findings)
    {
        var stdout = string.Join(
            Environment.NewLine,
            "WORKER_RESULT:",
            "files: none",
            "commands: review",
            "tests: pass - inspected evidence",
            $"blockers: {string.Join("; ", findings.Select(finding => finding.Description))}",
            $"findings: {JsonSerializer.Serialize(findings)}",
            "touched_anchors: []",
            "verdict: needs-work",
            "END_WORKER_RESULT");
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, new TaskVerificationRecord(
            command,
            "C:\\tmp",
            1,
            stdout,
            string.Empty,
            DateTimeOffset.UtcNow,
            StandardOutputPath: "C:\\tmp\\reviewer.out.log",
            WorkerResultPresent: true));
    }

    internal static void SeedReviewerIdentityViolation(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec reviewer,
        string? touchProofDiagnostic = null)
    {
        DispatchTask(kernel, goal, reviewer, "review-seed");
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, new TaskVerificationRecord(
            "review-seed", "C:\\tmp", 1,
            BlockingIdentityRepairOutput("A-1", "src/A.cs", "A.Run"),
            "", DateTimeOffset.UtcNow, WorkerResultPresent: true));
        kernel.RetryTask(goal.Id, reviewer.Id, "fresh review");
        RecordMovedReviewerIdentityViolation(
            kernel,
            goal,
            reviewer,
            touchProofDiagnostic);
    }

    internal static void RecordMovedReviewerIdentityViolation(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec reviewer,
        string? touchProofDiagnostic = null)
    {
        DispatchTask(kernel, goal, reviewer, "review-moved", touchProofDiagnostic);
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, new TaskVerificationRecord(
            "review-moved",
            "C:\\tmp",
            1,
            BlockingIdentityRepairOutput("A-1", "src/B.cs", "B.Run"),
            "",
            DateTimeOffset.UtcNow,
            StandardOutputPath: "C:\\tmp\\reviewer.out.log",
            WorkerResultPresent: true));
        Assert.Equal(ReviewFindingConvergence.IdentityMovedViolationCode, reviewer.LastVerification!.ReviewFindingContractViolation?.Code);
        Assert.Null(reviewer.LastVerification.MergedReviewFindings);
    }

    internal static string BlockingIdentityRepairOutput(string stableId, string file, string region) =>
        string.Join(Environment.NewLine, "WORKER_RESULT:", "files: none", "commands: review",
            "tests: pass - inspected evidence", "blockers: none",
            $$"""findings: [{"stable_id":"{{stableId}}","state":"open","severity":"blocking","category":"correctness","location":{"file":"{{file}}","region":"{{region}}","hunk":"guard"},"description":"Blocking identity repair control."}]""",
            "touched_anchors: []", "verdict: needs-work", "END_WORKER_RESULT");

    internal static string ReviewerPassWithAdvisory(string stableId, ReviewFindingLocation location) =>
        ReviewerPassWithFinding(new ReviewFinding(
            stableId,
            ReviewFindingState.Open,
            location,
            "Readability suggestion.",
            FindingSeverity.Advisory));

    internal static string ReviewerPassWithFinding(ReviewFinding finding) =>
        string.Join(
            Environment.NewLine,
            "WORKER_RESULT:",
            "files: none",
            "commands: review",
            "tests: pass - inspected evidence",
            "blockers: none",
            $"findings: {JsonSerializer.Serialize(new[] { finding })}",
            "touched_anchors: []",
            "verdict: pass",
            "END_WORKER_RESULT");

    internal static void FailTesterBlocker(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec tester,
        string blocker,
        string? stdoutPath = "C:\\tmp\\tester.out.log")
    {
        DispatchTask(kernel, goal, tester, "test");
        var stdout = string.Join(
            Environment.NewLine,
            "Tests found a correctness issue.",
            "WORKER_RESULT:",
            "files: none",
            "commands: test",
            "tests: fail - focused behavior check failed",
            $"blockers: {blocker}",
            "commit: none",
            "model_fit: test",
            "skills: none",
            "confidence: high",
            "END_WORKER_RESULT");
        var verification = new TaskVerificationRecord(
            "test",
            "C:\\tmp",
            1,
            stdout,
            "",
            DateTimeOffset.UtcNow,
            StandardOutputPath: stdoutPath,
            WorkerResultPresent: true);
        kernel.RecordDispatchExecutionResult(goal.Id, tester.Id, verification);
    }

    internal static void RecordInconclusiveTester(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec tester,
        string receipt)
    {
        DispatchTask(kernel, goal, tester, "test-inconclusive");
        var stdout = string.Join(
            Environment.NewLine,
            "WORKER_RESULT:",
            "files: none",
            "commands: dotnet test --no-build --filter Focused",
            $"tests: inconclusive - {receipt}",
            "commit: none",
            "blockers: none",
            "model_fit: fixture/model - adequate - tester retry",
            "skills: dotnet-windows-build-hygiene",
            "confidence: medium",
            "END_WORKER_RESULT");
        kernel.RecordDispatchExecutionResult(
            goal.Id,
            tester.Id,
            new TaskVerificationRecord(
                "test-inconclusive",
                "C:\\tmp",
                0,
                stdout,
                "",
                DateTimeOffset.UtcNow,
                WorkerResultPresent: true));
    }

    protected static WorkerSandboxPrepRecoverableAction NewSandboxRecoveryAction() =>
        new(
            Worktree: @"C:\repo\.orchestrator-worktrees\abc12345",
            SandboxRoot: @"C:\repo\.orchestrator-worktrees\abc12345\.mcg-sandbox",
            FailedRoot: @"C:\repo\.orchestrator-worktrees\abc12345",
            Reason: "Failed to apply inheritable Low integrity label.",
            RequiresRecursiveRemediation: true);

    private static GoalWorktreeRebaseResult DefaultRebaseSuccess() =>
        new(GoalWorktreeRebaseStatus.AlreadyFastForwardable, "goal/test", "Already fast-forwardable", [], null);

    private static string ReadGit(string workingDirectory, params string[] args)
    {
        var result = InfrastructureTestSupport.RunGitProbe(workingDirectory, args);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {result.StandardError}");
        }

        return result.StandardOutput.Trim();
    }

    internal sealed record SeededGitRepository(string WorkingDirectory, string Head) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(WorkingDirectory, recursive: true); } catch { }
        }
    }

    private static readonly Lazy<string> TemplateHead = new(
        () => ReadGit(SeededGitRepositoryTemplate.TemplatePath, "rev-parse", "HEAD"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static SeededGitRepository CreateSeededGitRepository()
    {
        var workingDirectory = SeededGitRepositoryTemplate.CreateCopy();
        return new SeededGitRepository(workingDirectory, TemplateHead.Value);
    }

    internal static GoalLifecycleFacts ReadFactsPerGoal(OrchestratorWorkspace workspace, Goal goal)
    {
        var dir = workspace.ExecutionDirectory;
        var workspaceExists = GoalWorktrees.TryResolve(dir, goal.Id) is not null;
        var journal = GoalOperationJournal.Read(dir, goal.Id);
        var isMerged = GoalOperationJournal.HasCompletedLandingEvidence(journal);
        var isRecorded = GoalOperationJournal.HasCompletedRecordEvidence(journal);
        var isCleanedUp = GoalOperationJournal.HasCompletedCleanupEvidence(journal);
        var hasOpenClarification = GoalRefinementGate.HasOpenClarification(workspace, goal);
        return new GoalLifecycleFacts(workspaceExists, IsBlocked: false, isMerged, isRecorded, isCleanedUp, hasOpenClarification);
    }

    internal static ConductorDriver MakeDriver(
        Func<Goal, GoalLifecycleFacts>? getFacts = null,
        Func<int>? getRunningCount = null,
        Func<Goal, string>? createWorkspace = null,
        Func<Goal, DispatchStartOutcome>? dispatchAndStart = null,
        Func<Goal, DispatchStartOutcome>? startRecordedDispatches = null,
        Action? buildServerShutdown = null,
        Func<Goal, bool>? runAcceptance = null,
        Func<Goal, AcceptanceVerificationSummary>? runAcceptanceSummary = null, Func<Goal, int?, DotnetBuildEnvironmentLease?, CancellationToken, AcceptanceVerificationSummary>? runAcceptanceVerificationWithLease = null,
        Action<Goal, AcceptanceVerificationSummary>? runAdvisorySemanticAcceptance = null,
        Func<Goal, string, FocusedEvidenceRunResult>? runFocusedEvidence = null,
        Func<GoalId, TaskId, string, TaskSpec>? retryTask = null,
        Func<GoalId, TaskId, string, RetryRoundKind?, TaskSpec>? retryTaskWithRoundKind = null,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec>? retryTaskWithCause = null,
        Action<GoalId, TaskId, string>? recordTaskNote = null,
        Action<GoalId, TaskId, string>? recordReviewerEvidenceRequestReceived = null,
        Action<GoalId, TaskId, string>? recordReviewerEvidenceRunRecorded = null,
        Func<GoalId, TaskId, IReadOnlyList<string>, int>? recordCriterionRetryFeedback = null,
        Action<GoalId, TaskId>? clearCriterionRetryFeedback = null,
        Func<Goal, GoalWorktreeRebaseResult>? rebaseOntoMain = null,
        Func<Goal, LandingResult>? land = null,
        Action<Goal, LandingResult>? afterSuccessfulLanding = null,
        Action<Goal>? record = null,
        Func<Goal, GoalWorktreeRemoveResult>? cleanup = null,
        Action<Goal, GoalLifecycleState, string>? writeEscalation = null,
        Func<Goal, ChangeRiskTier?>? classifyRisk = null,
        Action<TimeSpan>? emptyOutputBackoffDelay = null,
        Func<Goal, DispatchReadinessVerdict>? evaluateReadiness = null,
        Action<Goal>? completeGoal = null,
        Func<Goal, string, bool>? normalizeLifecycleState = null,
        Func<WorkerSandboxPrepRecoverableAction, bool>? recoverSandboxPrep = null,
        Func<bool>? hasGateReadyGoal = null,
        Func<Goal, int>? getAcceptanceSlotCount = null,
        Func<int>? getWorkerAdmissionCapacity = null,
        TimeSpan? buildServerShutdownTimeout = null,
        Func<Goal, GoalLifecycleState, string, LandingEscalationWriteResult>? writeEscalationWithResult = null,
        Func<Goal, PreReviewEvidenceContext>? getPreReviewEvidenceContext = null,
        Action<GoalId, TaskId, PreReviewEvidenceReceipt>? recordPreReviewEvidence = null,
        Action<GoalId, TaskId, string, int>? recordPreReviewMappingEscalationSuppressed = null,
        ConductorParallelAcceptanceAttemptCoordinator? focusedEvidenceAttemptCoordinator = null,
        Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?>? recordFindingEvidenceOutcome = null,
        Action<GoalId, TaskId, IReadOnlyList<FindingEvidenceRequestDisposition>>? recordFindingEvidenceRequestDispositions = null,
        Action<GoalId, TaskId, string>? recordFindingEvidenceRequest = null,
        Action<GoalId, TaskId, string>? recordFindingEvidenceRun = null,
        Action<GoalId, TaskId, string, IReadOnlyList<string>, string, AgentRole, string, string>? recordFindingEvidenceSuppressed = null,
        Func<Goal, AcceptanceGateEngineSettings>? getFindingEvidenceEngineSettings = null,
        Func<Goal, string, string, IReadOnlyList<string>>? resolveFindingEvidenceSiblingClasses = null,
        Func<Goal, bool>? isVerificationGateSatisfied = null,
        GateReadyCandidateProjector? gateReadyCandidateProjector = null,
        Func<Goal, string, IDisposable?>? tryAcquireEvidenceMutationLease = null,
        Action<Goal, IReadOnlyList<string>, string?, string?, IReadOnlyList<AcceptanceCheckAttribution>?, string?>? recordAcceptanceFailure = null,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)>? resolveAcceptanceHeads = null,
        Func<Goal, IReadOnlyList<string>>? getLandingFileScopes = null,
        string? executionDirectory = null,
        Func<Goal, TaskId, bool>? reconcileExitedDispatch = null,
        ApparatusRedGate? apparatusRedGate = null, Action<Goal, FailedGoalRecoveryDecision>? beforeFailedGoalRecoveryEffect = null,
        Func<GoalId, TaskId, string, TaskSpec>? workerBuildRecoveryRetry = null, Func<GoalId, string>? workerBuildArtifactsPath = null,
        Func<Goal, PlannerBriefAmendmentRevisionPendingHold?>? getAmendmentRevisionPending = null)
    {
        return new ConductorDriver(
            getFacts ?? (_ => GoalLifecycleFacts.None),
            getRunningCount ?? (() => 0),
            createWorkspace ?? (_ => "/tmp/workspace"),
            dispatchAndStart ?? (_ => DispatchStartOutcome.Started()),
            startRecordedDispatches,
            buildServerShutdown,
            runAcceptanceSummary ?? (goal => (runAcceptance ?? (_ => true))(goal)
                ? AcceptanceVerificationSummary.PassedWithNoUnmetCriteria
                : AcceptanceVerificationSummary.Failed),
            runAdvisorySemanticAcceptance,
            retryTask,
            recordTaskNote,
            recordCriterionRetryFeedback,
            clearCriterionRetryFeedback,
            rebaseOntoMain ?? (_ => DefaultRebaseSuccess()),
            land is null
                ? ((g, _) => new LandingResult(g.Id.Value, g.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "Landed"))
                : ((g, _) => land(g)),
            afterSuccessfulLanding,
            record ?? (_ => { }),
            cleanup ?? (_ => new GoalWorktreeRemoveResult("Workspace cleaned up.", null, [], null)),
            writeEscalation ?? ((_, _, _) => { }),
            classifyRisk ?? (_ => null),
            emptyOutputBackoffDelay,
            evaluateReadiness,
            completeGoal: completeGoal,
            normalizeLifecycleState: normalizeLifecycleState,
            getAmendmentRevisionPending: getAmendmentRevisionPending,
            recoverSandboxPrep: recoverSandboxPrep,
            hasGateReadyGoal: hasGateReadyGoal,
            getAcceptanceSlotCount: getAcceptanceSlotCount,
            getWorkerAdmissionCapacity: getWorkerAdmissionCapacity,
            runFocusedEvidence: runFocusedEvidence,
            recordReviewerEvidenceRequestReceived: recordReviewerEvidenceRequestReceived,
            recordReviewerEvidenceRunRecorded: recordReviewerEvidenceRunRecorded,
            retryTaskWithRoundKind: retryTaskWithRoundKind,
            retryTaskWithCause: retryTaskWithCause,
            buildServerShutdownTimeout: buildServerShutdownTimeout,
            writeEscalationWithResult: writeEscalationWithResult,
            getPreReviewEvidenceContext: getPreReviewEvidenceContext,
            recordPreReviewEvidence: recordPreReviewEvidence,
            recordPreReviewMappingEscalationSuppressed: recordPreReviewMappingEscalationSuppressed,
            focusedEvidenceAttemptCoordinator: focusedEvidenceAttemptCoordinator,
            recordFindingEvidenceOutcome: recordFindingEvidenceOutcome,
            recordFindingEvidenceRequestDispositions: recordFindingEvidenceRequestDispositions,
            recordFindingEvidenceRequest: recordFindingEvidenceRequest,
            recordFindingEvidenceRun: recordFindingEvidenceRun,
            recordFindingEvidenceSuppressed: recordFindingEvidenceSuppressed,
            getFindingEvidenceEngineSettings: getFindingEvidenceEngineSettings,
            resolveFindingEvidenceSiblingClasses: resolveFindingEvidenceSiblingClasses,
            isVerificationGateSatisfied: isVerificationGateSatisfied,
            gateReadyCandidateProjector: gateReadyCandidateProjector,
            runAcceptanceVerificationWithLease: runAcceptanceVerificationWithLease,
            tryAcquireEvidenceMutationLease: tryAcquireEvidenceMutationLease,
            recordAcceptanceFailureWithAttribution: recordAcceptanceFailure,
            resolveAcceptanceHeads: resolveAcceptanceHeads,
            getLandingFileScopes: getLandingFileScopes,
            executionDirectory: executionDirectory,
            reconcileExitedDispatch: reconcileExitedDispatch,
            apparatusRedGate: apparatusRedGate, beforeFailedGoalRecoveryEffect: beforeFailedGoalRecoveryEffect,
            workerBuildRecoveryRetry: workerBuildRecoveryRetry, workerBuildArtifactsPath: workerBuildArtifactsPath);
    }

    internal static PreReviewEvidenceContext FocusedPreReviewContext(string sha) =>
        new(
            sha,
            [
                "dotnet test --project tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj --verbosity minimal --filter FullyQualifiedName~ConductorDriverTests"
            ],
            "Infrastructure.Tests: FullyQualifiedName~ConductorDriverTests",
            "Orchestration change mapped to ConductorDriverTests.",
            NoApplicableTests: false,
            MappingNeedsInput: false);

    internal static PreReviewEvidenceContext NoPreReviewContext(string sha) =>
        new(
            sha,
            [],
            null,
            "No mapped pre-review tests in this routing fixture.",
            NoApplicableTests: true,
            MappingNeedsInput: false);

    internal static ReviewFinding EvidenceFinding(string description, string id = "missing-receipts") =>
        new(
            id,
            ReviewFindingState.Open,
            new ReviewFindingLocation("tests/receipts", id),
            description,
            FindingSeverity.Blocking,
            FindingCategory.Unspecified);

    internal static ReviewFinding EvidenceFindingWithRequest(
        string description,
        string id = "missing-receipts",
        FindingCategory category = FindingCategory.TestEvidence,
        string project = "Infrastructure.Tests",
        params string[] classes) =>
        EvidenceFinding(description, id) with
        {
            Category = category,
            EvidenceRequest = new FindingEvidenceRequest(
                (classes.Length == 0 ? ["ConductorDriverTests"] : classes)
                    .Select(testClass => new FindingEvidenceSelection(project, testClass))
                    .ToArray())
        };

    internal static FocusedEvidenceRunResult PassingPreReviewEvidence(string request) =>
        new(
            request,
            Accepted: true,
            Passed: true,
            Summary: "focused evidence passed: 1 check",
            Checks:
            [
                new AcceptanceCheckResult(
                    $"pre-review focused evidence: {request}",
                    true,
                    0,
                    "Passed: 7",
                    ArtifactsPath: "C:\\receipts\\green",
                    TestResultPaths: ["C:\\receipts\\green\\result.trx"])
            ]);

    internal static FocusedEvidenceRunResult DualArmFindingEvidence(
        string request, FindingEvidenceArmDisposition baselineDisposition,
        string candidateSha = "candidate-sha")
    {
        var candidateCheck = new AcceptanceCheckResult(
            $"candidate focused evidence: {request}",
            true,
            0,
            null,
            ArtifactsPath: "C:\\receipts\\candidate",
            TestResultPaths: ["C:\\receipts\\candidate\\result.trx"],
            ExecutedTestCount: 1);
        var baselineCheck = baselineDisposition switch
        {
            FindingEvidenceArmDisposition.Green => new AcceptanceCheckResult(
                "baseline focused evidence", true, 0, null,
                ArtifactsPath: "C:\\receipts\\baseline",
                TestResultPaths: ["C:\\receipts\\baseline\\result.trx"]),
            FindingEvidenceArmDisposition.Red => new AcceptanceCheckResult(
                "baseline focused evidence", false, 1, "expected assertion failure",
                ArtifactsPath: "C:\\receipts\\baseline",
                TestResultPaths: ["C:\\receipts\\baseline\\result.trx"],
                FailingTestIdentities: ["EvidenceTests.RejectsBaseline"]),
            _ => new AcceptanceCheckResult(
                "baseline focused evidence", false, 1, "Build FAILED: error CS1002",
                ArtifactsPath: "C:\\receipts\\baseline")
        };
        var outcomeReason = baselineDisposition switch
        {
            FindingEvidenceArmDisposition.Green => FindingEvidenceOutcomeReason.VacuousEvidence,
            FindingEvidenceArmDisposition.Red => FindingEvidenceOutcomeReason.ValidEvidence,
            _ => FindingEvidenceOutcomeReason.BaselineInconclusive
        };
        return new FocusedEvidenceRunResult(
            request,
            Accepted: true,
            Passed: true,
            Summary: $"dual-arm evidence: {FindingEvidenceOutcomeReasonJsonConverter.ToWireValue(outcomeReason)}",
            Checks: [candidateCheck],
            Arms:
            [
                new FocusedEvidenceArmRunResult(
                    FindingEvidenceArm.Candidate,
                    candidateSha,
                    FindingEvidenceArmDisposition.Green,
                    Accepted: true,
                    Passed: true,
                    "candidate passed",
                    [candidateCheck]),
                new FocusedEvidenceArmRunResult(
                    FindingEvidenceArm.Baseline,
                    "baseline-sha",
                    baselineDisposition,
                    Accepted: true,
                    Passed: baselineDisposition == FindingEvidenceArmDisposition.Green,
                    baselineDisposition == FindingEvidenceArmDisposition.Inconclusive
                        ? "baseline did not compile"
                        : "baseline executed",
                    [baselineCheck])
            ],
            OutcomeReason: outcomeReason);
    }

    internal static FocusedEvidenceRunResult CandidateRedFindingEvidence(
        string request,
        string candidateSha,
        string failingTestIdentity = "GateReadyCandidateProjectorTests.DefaultHarnessProducesSerializedResourceKey")
    {
        var candidateCheck = new AcceptanceCheckResult(
            "candidate focused evidence",
            false,
            1,
            "GateReadyCandidateProjectorTests.Harness returned ResourcesEmpty",
            ArtifactsPath: "C:\\receipts\\candidate",
            TestResultPaths: ["C:\\receipts\\candidate\\result.trx"],
            FailingTestIdentities: [failingTestIdentity],
            ExecutedTestCount: 1);
        var baselineCheck = new AcceptanceCheckResult(
            "baseline focused evidence",
            true,
            0,
            "Passed: 28",
            ArtifactsPath: "C:\\receipts\\baseline",
            TestResultPaths: ["C:\\receipts\\baseline\\result.trx"]);
        return new FocusedEvidenceRunResult(
            request,
            Accepted: true,
            Passed: false,
            Summary: "dual-arm evidence: candidate-red",
            Checks: [candidateCheck],
            Arms:
            [
                new FocusedEvidenceArmRunResult(
                    FindingEvidenceArm.Candidate,
                    candidateSha,
                    FindingEvidenceArmDisposition.Red,
                    Accepted: true,
                    Passed: false,
                    "candidate executed with an actionable test RED",
                    [candidateCheck]),
                new FocusedEvidenceArmRunResult(
                    FindingEvidenceArm.Baseline,
                    "baseline-sha",
                    FindingEvidenceArmDisposition.Green,
                    Accepted: true,
                    Passed: true,
                    "baseline passed",
                    [baselineCheck])
            ],
            OutcomeReason: FindingEvidenceOutcomeReason.CandidateRed);
    }

    internal static PreReviewEvidenceReceipt GreenPreReviewReceipt(Goal goal, string sha) =>
        new(
            goal.Id.Value,
            1,
            sha,
            FocusedPreReviewContext(sha).SelectedFocusedTests,
            PreReviewEvidenceDisposition.Green,
            PassedCheckCount: 1,
            FailedCheckCount: 0,
            Checks: [],
            FailingTestIdentities: [],
            MappingReason: "seed",
            EvidencePointer: "C:\\receipts\\seed",
            RecordedAt: DateTimeOffset.UtcNow);

    internal sealed class FakeAcceptanceVerifier : IGoalAcceptanceVerifier
    {
        public Task<AcceptanceVerificationResult> RunOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            IReadOnlyList<string>? changedFiles,
            int? stableSlotIndex,
            DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) =>
            Task.FromResult(new AcceptanceVerificationResult(true, false, 0, "ok"));

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            string request,
            IAcceptanceFocusedVerificationOwner executionOwner,
            int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null,
            bool runBaselineArm = false) =>
            Task.FromResult(new FocusedEvidenceRunResult(
                request,
                Accepted: true,
                Passed: true,
                Summary: "focused evidence passed",
                Checks: [
                    new AcceptanceCheckResult(
                        "reviewer focused evidence",
                        true,
                        0,
                        null,
                        ArtifactsPath: "C:\\tmp\\focused-evidence.trx")
                ]));
    }

    internal sealed class ThrowingAcceptanceVerifier(Exception exception) : IGoalAcceptanceVerifier
    {
        public Task<AcceptanceVerificationResult> RunOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            IReadOnlyList<string>? changedFiles,
            int? stableSlotIndex,
            DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) =>
            Task.FromException<AcceptanceVerificationResult>(exception);

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            string request,
            IAcceptanceFocusedVerificationOwner executionOwner,
            int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null,
            bool runBaselineArm = false) =>
            Task.FromException<FocusedEvidenceRunResult>(exception);
    }

    internal sealed class CountingModelProvider(string providerName, string text) : IModelProvider
    {
        public string ProviderName { get; } = providerName;
        public int Calls { get; private set; }

        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ModelResponse(text, null, "stop"));
        }
    }
}
