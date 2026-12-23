using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each sweep owns its fixture root, files and clock.
public sealed class StorageRetentionOtherBytesClassificationTests
{
    private const string CompletedId = RetentionReclaimFixture.CompletedId;
    private const string GateId = "11111111-gate-20260821120000000-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SecondGateId = "11111111-gate-20260821130000000-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string SummaryArtifact = "metadata-less-gate-attempt-summary-artifact";
    private const string UncoveredSibling = "metadata-less-gate-attempt-uncovered-sibling";
    private const string NoTrxGroup = "metadata-less-gate-attempt-no-trx";
    private const string WithinAgeLimit = "unfinished-goal-evidence-within-age-limit";
    private const string FailedTrx = """
        <TestRun><ResultSummary><Counters total="1" executed="1" passed="0" failed="1" /></ResultSummary>
        <Results><UnitTestResult testName="Example.Fails" outcome="Failed"><Output><ErrorInfo>
        <Message>Expected success</Message><StackTrace>at Example.Fails()</StackTrace>
        </ErrorInfo></Output></UnitTestResult></Results></TestRun>
        """;

    [Xunit.Fact]
    public void ActiveGoalWithinLimitNamesItsDirectoryBytes()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.ActiveId, GoalStatus.Active);
        var log = fixture.WriteFlatAttempt(goal.GoalId, "final", 1, days: 13);
        var directory = Path.GetDirectoryName(log)!;
        var bytes = Length(log) + Length(Path.Combine(directory, "final.attempt.json"));

        var result = fixture.Run(null, goal);

        var decision = DecisionFor(result, directory);
        Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        Assert.Equal(WithinAgeLimit, decision.Reason);
        Assert.Equal(bytes, result.RetainedBytesByReason[WithinAgeLimit]);
        Assert.Equal(bytes, result.RetainedBytesByReason.Values.Sum());
        Assert.False(result.RetainedBytesByReason.ContainsKey("other"));
    }

    [Xunit.Fact]
    public void KnownReasonsHaveNamedGroupsAndUnknownReasonsFallBack()
    {
        // Inventory from the attempt sweep, its policy and the file/record readers that supply reasons.
        (EvidenceRetentionAction Action, string[] Reasons)[] inventory =
        [
            (EvidenceRetentionAction.Preserved,
            [
                "within-retention-bounds", "byte-bound-unsatisfiable-fresh-evidence", "within-grace-period",
                "terminal-attempt-unit-retained", "final-attempt", "last-failing-attempt", "protected-attempt",
                "retained-test-artifact-owner-metadata", "retained-attempt-owner-metadata", "finished-attempt-keep-set",
                "non-terminal-evidence", "acceptance-holder-unsettled", "authoritative-ownership-index",
                WithinAgeLimit, "unfinished-goal-evidence-past-age-limit", "unfinished-goal-evidence-unreducible-past-age-limit",
                "unfinished-goal-attempt-unreconciled-past-age-limit", "unfinished-goal-evidence-not-summarized",
                "finished-attempt-evidence-summary-failed", "finished-attempt-summary-source-changed",
                "trx-is-unreadable-or-has-no-test-identities", SummaryArtifact, UncoveredSibling, NoTrxGroup,
                "live-progress-retains-directory", "live-progress-invocation-live",
                "live-progress-invocation-live; live-progress-held-by:fixture"
            ]),
            (EvidenceRetentionAction.RetainedUndecidable,
            [
                "artifact-owner-unresolved", "artifact-owner-ambiguous", "artifact-owner-changed-before-effect",
                "trx-attempt-ownership-unresolved", "trx-attempt-ownership-ambiguous",
                "goal-directory-has-no-unique-full-id-owner", "goal-attributed-artifact-retained",
                "artifact-owner-record-malformed", "artifact-owner-record-unsupported-format",
                "artifact-owner-record-identity-mismatch", "artifact-owner-record-conflicting",
                "goal-directory-has-no-attempt-metadata", "attempt-metadata-missing-authoritative-identity",
                "attempt-metadata-canonical-identity-mismatch", "attempt-metadata-unreadable:JsonException",
                "attempt-evidence-reparse-point", "goal-directory-sweep-failed", "live-progress-liveness-evidence-unavailable",
                "retention-facts-changed-before-effect", "candidate-changed-before-effect",
                "candidate-path-left-goal-directory", "retention-facts-changed-during-sweep",
                "post-effect-fact-refresh-failed:goal-directory-has-no-attempt-metadata"
            ]),
            (EvidenceRetentionAction.DeferredLocked,
            [
                "attempt-measure-failed", "attempt-delete-failed", "exclusive-delete-failed",
                "operator-attempt-enumeration-failed", "terminal-attempt-enumeration-failed",
                "terminal-attempt-measure-failed", "empty-attempt-directory-delete-failed",
                "live-progress-held-by:fixture", "live-progress-delete-failed",
                "metadata-less-gate-attempt-covered-sibling-delete-deferred"
            ]),
            (EvidenceRetentionAction.DeferredLive,
            [
                "attempt-is-unreconciled", "attempt-became-unreconciled-before-effect",
                "attempt-became-unreconciled-after-effect"
            ]),
            (EvidenceRetentionAction.DeferredLease, ["attempt-writer-lease-unavailable"]),
            (EvidenceRetentionAction.ReceiptWritten, ["trx-identities-preserved"])
        ];

        foreach (var (action, reasons) in inventory)
        {
            foreach (var reason in reasons)
            {
                var groups = GroupBytes(action, reason);
                Assert.False(groups.ContainsKey("other"), reason);
                Assert.Equal(1L, groups.Values.Sum());
            }

            var unknown = GroupBytes(action, "unrecognized-retention-reason");
            Assert.Equal(1L, unknown["other"]);
            Assert.Equal(1L, unknown.Values.Sum());
        }
    }

    [Xunit.Fact]
    public void SummarizedAttemptReclaimsCoveredSiblingAndNamesRemainingFiles()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = Path.Combine(fixture.AttemptRoot(), CompletedId);
        var trx = WriteTrx(directory, GateId);
        var covered = fixture.WriteAgedFile(Path.Combine(directory, GateId + ".out.log"), 30);
        var uncovered = fixture.WriteAgedFile(Path.Combine(directory, GateId + ".result.json"), 30);
        var trxBytes = Length(trx);
        var coveredBytes = Length(covered);

        var result = fixture.Run(null, AgedCompletedGoal(fixture));

        Assert.False(result.Failed);
        AssertReclaimed(result, covered, "metadata-less-gate-attempt-covered-sibling-reclaimed", coveredBytes);
        AssertReclaimed(result, trx, "trx-reduced-to-receipt", trxBytes);
        Assert.Equal(2, result.AcceptanceArtifactsDeleted);
        Assert.Equal(trxBytes + coveredBytes, result.Decisions.Sum(decision => decision.BytesReclaimed));
        Assert.NotNull(FinishedAttemptEvidenceSummary.ReadValidatedView(directory, GateId));
        var summary = SummaryPath(directory, GateId);
        using var json = JsonDocument.Parse(File.ReadAllText(summary));
        var coverage = json.RootElement.GetProperty("coveredFiles");
        Assert.Equal(coveredBytes, coverage.GetProperty(Path.GetFileName(covered)).GetInt64());
        Assert.False(coverage.TryGetProperty(Path.GetFileName(uncovered), out _));
        AssertRetained(result, summary, EvidenceRetentionAction.Preserved, SummaryArtifact, SummaryArtifact);
        AssertRetained(result, uncovered, EvidenceRetentionAction.Preserved, UncoveredSibling, UncoveredSibling);
        var receipt = trx + ".test-identities.json";
        AssertRetained(result, receipt, EvidenceRetentionAction.ReceiptWritten, "trx-identities-preserved",
            "referenced-artifact");
        Assert.Equal(Length(summary) + Length(uncovered) + Length(receipt), result.RetainedBytesByReason.Values.Sum());
    }

    [Xunit.Fact]
    public void NoTrxGroupHasItsOwnByteTotalBesideSummaryArtifact()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = Path.Combine(fixture.AttemptRoot(), CompletedId);
        WriteTrx(directory, GateId);
        var log = fixture.WriteAgedFile(Path.Combine(directory, SecondGateId + ".out.log"), 30);
        var output = fixture.WriteAgedFile(Path.Combine(directory, SecondGateId + ".result.json"), 30);

        var result = fixture.Run(null, AgedCompletedGoal(fixture));

        Assert.False(result.Failed);
        foreach (var path in new[] { log, output })
        {
            Assert.True(File.Exists(path));
            var decision = DecisionFor(result, path);
            Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
            Assert.Equal(NoTrxGroup, decision.Reason);
        }
        Assert.Equal(Length(log) + Length(output), result.RetainedBytesByReason[NoTrxGroup]);
        AssertRetained(result, SummaryPath(directory, GateId), EvidenceRetentionAction.Preserved,
            SummaryArtifact, SummaryArtifact);
        Assert.False(File.Exists(SummaryPath(directory, SecondGateId)));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact(Skip = "Requires Windows exclusive-file sharing semantics.", SkipUnless = nameof(IsWindows))]
    public void CoveredSiblingWithOpenReaderIsDeferredAndKeepsItsBytes()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = Path.Combine(fixture.AttemptRoot(), CompletedId);
        var trx = WriteTrx(directory, GateId);
        var log = fixture.WriteAgedFile(Path.Combine(directory, GateId + ".out.log"), 30);
        var trxBytes = Length(trx);
        using var reader = File.Open(log, FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = fixture.Run(null, AgedCompletedGoal(fixture));

        const string reason = "metadata-less-gate-attempt-covered-sibling-delete-deferred";
        AssertRetained(result, log, EvidenceRetentionAction.DeferredLocked, reason, reason);
        var decision = DecisionFor(result, log);
        Assert.Equal(reader.Length, decision.BytesAttempted);
        Assert.Equal(0L, decision.BytesReclaimed);
        Assert.Equal(nameof(IOException), decision.FailureExceptionType);
        Assert.Equal(trxBytes, result.Decisions.Sum(item => item.BytesReclaimed));
    }

    [Xunit.Fact]
    public void FailedGoalAtFifteenDaysIsCountedPastLimitAndReclaimsEvidence()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.FailedId, GoalStatus.Failed);
        var log = fixture.WriteFlatAttempt(goal.GoalId, "final", 1, days: 15, failed: true);
        var directory = Path.GetDirectoryName(log)!;
        var trx = WriteTrx(directory, "final");
        var logBytes = Length(log);
        var trxBytes = Length(trx);

        var result = fixture.Run(StorageRetentionReclaimOptions.Default, goal);

        Assert.False(result.Failed);
        Assert.Equal(1, result.UnfinishedGoalsPastAgeLimit);
        Assert.Equal(0, result.UnfinishedGoalsWithinAgeLimit);
        Assert.NotNull(FinishedAttemptEvidenceSummary.ReadValidatedView(directory, "final"));
        AssertReclaimed(result, log, "protected-attempt-verbose-past-terminal-window", logBytes);
        AssertReclaimed(result, trx, "trx-reduced-to-receipt", trxBytes);
    }

    [Xunit.Fact]
    public void FailedGoalAtThirteenDaysIsCountedWithinLimitAndKeepsEvidence()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(RetentionReclaimFixture.FailedId, GoalStatus.Failed);
        var log = fixture.WriteFlatAttempt(goal.GoalId, "final", 1, days: 13, failed: true);
        var directory = Path.GetDirectoryName(log)!;
        WriteTrx(directory, "final");
        var before = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);

        var result = fixture.Run(StorageRetentionReclaimOptions.Default, goal);

        Assert.False(result.Failed);
        Assert.Equal(0, result.UnfinishedGoalsPastAgeLimit);
        Assert.Equal(1, result.UnfinishedGoalsWithinAgeLimit);
        Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        Assert.False(File.Exists(SummaryPath(directory, "final")));
        Assert.DoesNotContain(result.Decisions, decision => decision.Action == EvidenceRetentionAction.Deleted);
        Assert.Empty(result.Escalations);
    }

    private static IReadOnlyDictionary<string, long> GroupBytes(EvidenceRetentionAction action, string reason) =>
        StorageRetentionMaintenance.SumRetainedAttemptBytes(
        [
            (new EvidenceRetentionDecision(EvidenceArtifactFamily.AcceptanceGateAttempts, action, "fixture", CompletedId,
                EvidenceOwnerResolution.UniqueTerminal, reason), 1L)
        ]);

    private static StorageRetentionGoal AgedCompletedGoal(RetentionReclaimFixture fixture) =>
        fixture.Goal(CompletedId, GoalStatus.Completed) with { TerminalAt = RetentionReclaimFixture.Now.AddDays(-30) };

    private static string WriteTrx(string directory, string attemptId)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, attemptId + ".main.trx");
        File.WriteAllText(path, FailedTrx);
        File.SetLastWriteTimeUtc(path, RetentionReclaimFixture.Now.AddDays(-1).UtcDateTime);
        return path;
    }

    private static string SummaryPath(string directory, string attemptId) =>
        Path.Combine(directory, attemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix);

    private static long Length(string path) => new FileInfo(path).Length;

    private static EvidenceRetentionDecision DecisionFor(StorageRetentionResult result, string path) =>
        Assert.Single(result.Decisions, decision => decision.Path == path);

    private static void AssertReclaimed(StorageRetentionResult result, string path, string reason, long bytes)
    {
        Assert.False(File.Exists(path));
        var decision = DecisionFor(result, path);
        Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(bytes, decision.BytesReclaimed);
    }

    private static void AssertRetained(StorageRetentionResult result, string path, EvidenceRetentionAction action,
        string reason, string group)
    {
        Assert.True(File.Exists(path));
        var decision = DecisionFor(result, path);
        Assert.Equal(action, decision.Action);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(Length(path), result.RetainedBytesByReason[group]);
    }
}
