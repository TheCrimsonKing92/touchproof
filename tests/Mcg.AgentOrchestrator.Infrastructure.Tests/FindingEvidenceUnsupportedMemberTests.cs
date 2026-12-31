using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Text.Json;

using static ConductorDriverSharedHelpers;

// Parallel-safe: each test uses local kernel state and stubbed evidence execution.
public sealed class FindingEvidenceUnsupportedMemberTests
{
    private static readonly FindingEvidenceSelection Supported = new("Infrastructure.Tests", "ConductorDriverTests");
    private static readonly FindingEvidenceSelection Unsupported = new("Unsupported.Tests", "UnknownTests");

    [Fact]
    public void MixedRequestKeepsOnlySupportedSelection()
    {
        var accepted = FindingEvidenceRequestNormalization.TryNormalize(
            new FindingEvidenceRequest([Supported, Unsupported]), new AcceptanceGateEngineSettings(), (_, _) => [],
            out var normalized, out var executor, out var reason, out var detail);

        Assert.True(accepted, detail);
        Assert.Equal(Supported, Assert.Single(normalized.Selections));
        Assert.Equal("Infrastructure.Tests:ConductorDriverTests", executor);
        Assert.Equal(FindingEvidenceNotHonouredReason.UnsupportedProject, reason);
        Assert.Contains("Unsupported.Tests", detail, StringComparison.Ordinal);
        Assert.Contains("Accepted forms: Core, Core.Tests", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void OmittedProjectsAreDistinctAndInFirstSeenOrder()
    {
        var request = new FindingEvidenceRequest([Unsupported, Supported, new("Another.Tests", "OtherTests"), Unsupported]);
        Assert.True(FindingEvidenceRequestNormalization.TryNormalize(request, new AcceptanceGateEngineSettings(),
            (_, _) => [], out var normalized, out _, out _, out var detail));
        Assert.Contains("'Unsupported.Tests', 'Another.Tests'. Accepted forms:", detail, StringComparison.Ordinal);
        Assert.True(FindingEvidenceRequestNormalization.TryNormalize(normalized, new AcceptanceGateEngineSettings(),
            (_, _) => [], out _, out _, out _, out var ordinaryDetail));
        Assert.Empty(ordinaryDetail);
    }

    [Fact]
    public void AllUnsupportedProjectsStillRefuse()
    {
        var accepted = FindingEvidenceRequestNormalization.TryNormalize(
            new FindingEvidenceRequest([Unsupported, new("Another.Tests", "OtherTests")]),
            new AcceptanceGateEngineSettings(), (_, _) => [], out _, out _, out var reason, out var detail);

        Assert.False(accepted);
        Assert.Equal(FindingEvidenceNotHonouredReason.UnsupportedProject, reason);
        Assert.Contains("Accepted forms: Core, Core.Tests", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Infrastructure.Tests")]
    [InlineData("Unsupported.Tests")]
    public void InvalidFilterStillRefuses(string firstProject)
    {
        var request = new FindingEvidenceRequest([new(firstProject, "ValidTests"), new("Infrastructure.Tests", "bad filter!")]);
        var accepted = FindingEvidenceRequestNormalization.TryNormalize(request, new AcceptanceGateEngineSettings(),
            (_, _) => [], out _, out _, out var reason, out _);

        Assert.False(accepted);
        Assert.Equal(FindingEvidenceNotHonouredReason.UnparseableSelection, reason);
    }

    [Fact]
    public void MixedTesterRequestRunsSupportedEvidence()
    {
        var (kernel, goal) = SoftwareGoal();
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        PassVerification(kernel, goal, developer);
        DispatchTask(kernel, goal, tester, "test");
        var finding = EvidenceFindingWithRequest("Verify the candidate.", id: "mixed-evidence") with
        {
            EvidenceRequest = new FindingEvidenceRequest([Supported, Unsupported])
        };
        var output = string.Join(
            Environment.NewLine,
            "WORKER_RESULT:",
            "files: none",
            "commands: test",
            "tests: fail - receipt missing",
            "blockers: exact-blocker - receipt missing",
            $"findings: {JsonSerializer.Serialize(new[] { finding })}",
            "touched_anchors: []",
            "model_fit: test/test - adequate - fixture - fixture",
            "skills: none",
            "confidence: high",
            "END_WORKER_RESULT");
        kernel.RecordDispatchExecutionResult(
            goal.Id,
            tester.Id,
            new TaskVerificationRecord(
                "test", "C:\\tmp", 1, output, "", DateTimeOffset.UtcNow, WorkerResultPresent: true));

        var requests = new List<string>();
        var driver = MakeDriver(
            getPreReviewEvidenceContext: _ => NoPreReviewContext("abc1234"),
            runFocusedEvidence: (_, request) =>
            {
                requests.Add(request);
                // A positive receipt must contain measured candidate execution, not only a green verdict.
                AcceptanceCheckResult[] checks =
                [new("tester requested evidence", true, 0, null, ExecutedTestCount: 1)];
                return new FocusedEvidenceRunResult(request, true, true, "tester requested evidence passed", checks,
                    Arms: [new(FindingEvidenceArm.Candidate, "abc1234", FindingEvidenceArmDisposition.Green,
                        true, true, "tester requested evidence passed", checks)]);
            },
            retryTaskWithCause: (goalId, taskId, message, roundKind, cause) =>
                kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind, retryCause: cause),
            recordFindingEvidenceRequest: (goalId, taskId, message) =>
                kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
            recordFindingEvidenceRun: (goalId, taskId, message) =>
                kernel.RecordFindingEvidenceRun(goalId, taskId, message),
            recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt));

        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal("Infrastructure.Tests:ConductorDriverTests", Assert.Single(requests));
        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal(WorkTaskStatus.Assigned, tester.Status);
        var verification = tester.VerificationHistory.Last();
        var recorded = Assert.Single(verification.MergedReviewFindings!, item => item.StableId == finding.StableId);
        Assert.True(recorded.EvidenceOutcome?.Honoured);
        var receipt = Assert.Single(verification.FindingEvidenceReceipts!);
        Assert.True(receipt.Accepted && receipt.Passed);
        Assert.DoesNotContain(goal.Timeline, evt =>
            evt.Message.Contains("No worker was dispatched", StringComparison.Ordinal) ||
            evt.Message.Contains("unavailable required evidence", StringComparison.Ordinal));
        Assert.Contains(goal.Timeline, evt =>
            evt.Kind == ProgressKind.FindingEvidenceRequestRecorded &&
            evt.Message.Contains("finding_id=mixed-evidence", StringComparison.Ordinal) &&
            evt.Message.Contains("Unsupported.Tests", StringComparison.Ordinal) &&
            evt.Message.Contains("Accepted forms:", StringComparison.Ordinal));
    }
}
