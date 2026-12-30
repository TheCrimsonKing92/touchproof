using Mcg.AgentOrchestrator.App.Orchestration;
using static IncompleteScopeRetryRecovery;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

public sealed class ConductorDriverTestsIncompleteScopeRetryContext
{

    [Fact]
    public void IncompleteScopeRetryCarriesPreviousAccountIntoRecordedFeedbackAndNextBrief()
    {
        var result = RunRecovery(ClosingAccount + "\n" + ResultBlock);

        Assert.Equal("Failed command: test.exe", result.Feedback[0]);
        Assert.Equal("Failure evidence: Developer declared the assigned implementation scope incomplete.", result.Feedback[1]);
        Assert.StartsWith("Previous round's account:", result.Feedback[2], StringComparison.Ordinal);
        foreach (var line in new[] { "files: src/Feature.cs", "tests: deferred - FeatureTests",
            "blockers: exact-blocker - failing candidate fixture", "assigned_scope_complete: false", ClosingAccount })
        {
            Assert.Contains(line, result.Feedback[2], StringComparison.Ordinal);
            Assert.Contains(line, result.BriefSection, StringComparison.Ordinal);
        }
        Assert.Equal(3, result.Feedback.Count);
        Assert.Equal(1, result.Starts);
    }

    [Fact]
    public void NewestRedReceiptOnCurrentCandidateAddsFailureDetail()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var trxPath = Path.Combine(root, "candidate.trx");
            ActionableRedFailureTrx.WriteFailureTrx(trxPath, IncompleteScopeRetryRecovery.TestIdentity);
            var result = RunRecovery(ClosingAccount + "\n" + ResultBlock,
                receipts: [
                    (Receipt("newest", CandidateSha, trxPath), new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero)),
                    (Receipt("earlier", CandidateSha, trxPath), new DateTimeOffset(2026, 9, 27, 11, 0, 0, TimeSpan.Zero)),
                    (Receipt("other-sha", "old-sha", trxPath), new DateTimeOffset(2026, 9, 27, 13, 0, 0, TimeSpan.Zero))
                ]);

            Assert.Equal(4, result.Feedback.Count);
            Assert.StartsWith("Candidate failure detail:", result.Feedback[3], StringComparison.Ordinal);
            Assert.Contains("Candidate failure detail (receipt newest):", result.Feedback[3], StringComparison.Ordinal);
            Assert.Contains("[FAIL] " + IncompleteScopeRetryRecovery.TestIdentity + " (Failed)", result.Feedback[3], StringComparison.Ordinal);
            Assert.Contains("fatal: synthetic too big", result.Feedback[3], StringComparison.Ordinal);
            Assert.Contains("fatal: synthetic too big", result.BriefSection, StringComparison.Ordinal);
            Assert.DoesNotContain("receipt earlier", result.Feedback[3], StringComparison.Ordinal);
            Assert.DoesNotContain("receipt other-sha", result.Feedback[3], StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void UnreadableCandidateTrxOmitsDetailEntry()
    {
        var result = RunRecovery(ClosingAccount + "\n" + ResultBlock,
            receipts: [(Receipt("missing", CandidateSha, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".trx")),
                new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero))]);

        Assert.Equal(3, result.Feedback.Count);
    }

    [Fact]
    public void EqualTimestampReceiptsUseOrdinalIdAndIgnoreBaselineRed()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var trxPath = Path.Combine(root, "candidate.trx");
            ActionableRedFailureTrx.WriteFailureTrx(trxPath, IncompleteScopeRetryRecovery.TestIdentity);
            var sameTime = new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);
            var result = RunRecovery(ClosingAccount + "\n" + ResultBlock,
                receipts: [
                    (Receipt("beta", CandidateSha, trxPath), sameTime),
                    (Receipt("alpha", CandidateSha, trxPath), sameTime),
                    (Receipt("baseline-only", CandidateSha, trxPath, FindingEvidenceArm.Baseline),
                        sameTime.AddMinutes(1))
                ]);

            Assert.Equal(4, result.Feedback.Count);
            Assert.Contains("Candidate failure detail (receipt alpha):", result.Feedback[3], StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
