using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class StorageRetentionAgedTerminalGoalReductionTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private const string GateStore = "acceptance-gate-attempts";
    private const string ReviewStore = "pre-review-evidence-attempts";
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;
    private const string PassedTrx = """
        <TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
        <Results><UnitTestResult testName="Example.Passes" outcome="Passed" /></Results></TestRun>
        """;
    private const string FailedTrx = """
        <TestRun><ResultSummary><Counters total="1" executed="1" passed="0" failed="1" /></ResultSummary>
        <Results><UnitTestResult testName="Example.Fails" outcome="Failed"><Output><ErrorInfo>
        <Message>Expected success</Message><StackTrace>at Example.Fails()</StackTrace>
        </ErrorInfo></Output></UnitTestResult></Results></TestRun>
        """;

    [Xunit.Theory]
    [Xunit.InlineData(GateStore, GoalStatus.Completed)]
    [Xunit.InlineData(ReviewStore, GoalStatus.Completed)]
    [Xunit.InlineData(GateStore, GoalStatus.Cancelled)]
    [Xunit.InlineData(ReviewStore, GoalStatus.Cancelled)]
    [Xunit.InlineData(GateStore, GoalStatus.Superseded)]
    [Xunit.InlineData(ReviewStore, GoalStatus.Superseded)]
    public void FinalAndLastFailingTrxReducedForGoalTerminal20Days(string store, GoalStatus status)
    {
        using var fixture = new RetentionReclaimFixture();
        var failure = WriteAttempt(fixture, store, "failure", 1, failed: true);
        var final = WriteAttempt(fixture, store, "final", 2);
        var before = ReadTree(Path.Combine(fixture.AttemptRoot(store), GoalId));

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, 20, status));

        foreach (var attempt in new[] { failure, final })
        {
            Assert.False(File.Exists(attempt.Trx));
            using var receipt = JsonDocument.Parse(File.ReadAllText(attempt.Trx + ".test-identities.json"));
            Assert.Equal(GoalId, receipt.RootElement.GetProperty("goalId").GetString());
            Assert.Equal(attempt.Id, receipt.RootElement.GetProperty("attemptId").GetString());
            var identity = Assert.Single(receipt.RootElement.GetProperty("testIdentities").EnumerateArray());
            Assert.Equal(attempt == failure ? "Example.Fails" : "Example.Passes", identity.GetProperty("name").GetString());
            if (attempt == failure)
            {
                Assert.Equal("Expected success", identity.GetProperty("failureMessage").GetString());
                Assert.Equal("at Example.Fails()", identity.GetProperty("topStackFrame").GetString());
            }
            Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx + ".test-identities.json" &&
                decision.Action == EvidenceRetentionAction.ReceiptWritten);
            Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
                decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "trx-reduced-to-receipt" &&
                decision.OwnershipSource == EvidenceOwnershipSource.Declared);
        }
        // Every original artifact other than the two TRX must survive byte-for-byte, including results and verdicts.
        foreach (var (path, content) in before.Where(file => file.Key != failure.Trx && file.Key != final.Trx))
            Assert.Equal(content, File.ReadAllBytes(path));
        Assert.Equal(2, result.SuccessfulTrxReceiptsWritten);
        Assert.All(result.Decisions.Where(decision => decision.Action == EvidenceRetentionAction.Deleted),
            decision => Assert.Contains(decision.Path, new[] { failure.Trx, final.Trx }));
    }

    [Xunit.Theory]
    [Xunit.InlineData(GateStore, 2)]
    [Xunit.InlineData(ReviewStore, 10)]
    [Xunit.InlineData(GateStore, 3)]
    [Xunit.InlineData(ReviewStore, 14)]
    public void GoalWithinFamilyWindowKeepsFinalAttemptTrx(string store, int terminalDays)
    {
        using var fixture = new RetentionReclaimFixture();
        var failure = WriteAttempt(fixture, store, "failure", 1, failed: true);
        var final = WriteAttempt(fixture, store, "final", 2);
        var directory = Path.Combine(fixture.AttemptRoot(store), GoalId);
        var before = ReadTree(directory);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, terminalDays));

        AssertTreePreserved(before, directory,
            (failure.Result, failure.Id), (failure.Trx, failure.Id),
            (final.Result, final.Id), (final.Trx, final.Id));
        Assert.DoesNotContain(result.Decisions, decision => decision.Reason == "trx-reduced-to-receipt");
    }

    [Xunit.Theory]
    [Xunit.InlineData(GateStore)]
    [Xunit.InlineData(ReviewStore)]
    public void NonTerminalGoalPastUnfinishedLimitReducesTrxToSummary(string store)
    {
        using var fixture = new RetentionReclaimFixture();
        var final = WriteAttempt(fixture, store, "final", 1, useAttemptIdDirectory: true);
        var directory = Path.Combine(fixture.AttemptRoot(store), GoalId);
        var attemptDirectory = Path.GetDirectoryName(final.Result)!;
        var verboseLog = Path.Combine(attemptDirectory, "payload.txt");
        var before = ReadTree(directory);

        var result = fixture.Run(null, fixture.Goal(GoalId, GoalStatus.Active));

        var trx = AssertReduced(result, directory, final, "Example.Passes");
        Assert.Equal("1", trx.Counters["passed"]);
        Assert.False(File.Exists(verboseLog));
        foreach (var (path, content) in before.Where(file => file.Key != final.Trx && file.Key != verboseLog))
            Assert.Equal(content, File.ReadAllBytes(path));
        Assert.Empty(result.Escalations);
    }

    [Xunit.Theory]
    [Xunit.InlineData(GateStore)]
    [Xunit.InlineData(ReviewStore)]
    public void FailedGoalPastUnfinishedLimitReducesTrxAndKeepsFailingIdentities(string store)
    {
        using var fixture = new RetentionReclaimFixture();
        var lastFailure = WriteAttempt(fixture, store, "failure", 1, failed: true);
        var final = WriteAttempt(fixture, store, "final", 2);
        WriteFresh(final.Trx, FailedTrx.Replace("Example.Fails", "Example.FinalFailure", StringComparison.Ordinal));
        var directory = Path.Combine(fixture.AttemptRoot(store), GoalId);

        var result = fixture.Run(null, fixture.Goal(GoalId, GoalStatus.Failed));

        foreach (var (attempt, name) in new[] { (lastFailure, "Example.Fails"), (final, "Example.FinalFailure") })
        {
            var trx = AssertReduced(result, directory, attempt, name);
            Assert.Equal(new FinishedAttemptSummaryReader.FailingTest(name, "Expected success", $"at {name}()"),
                Assert.Single(trx.FailingTests));
        }
        Assert.Equal(2, result.SuccessfulTrxReceiptsWritten);
    }

    [Xunit.Theory]
    [Xunit.InlineData(GateStore, true, false)]
    [Xunit.InlineData(ReviewStore, true, false)]
    [Xunit.InlineData(GateStore, false, false)]
    [Xunit.InlineData(ReviewStore, false, false)]
    [Xunit.InlineData(GateStore, true, true)]
    [Xunit.InlineData(ReviewStore, true, true)]
    public void FailedGoalPastUnfinishedLimitStillReclaimsOlderUnprotectedAttempt(
        string store, bool finalHasTrx, bool useAttemptIdDirectory)
    {
        using var fixture = new RetentionReclaimFixture();
        var older = WriteAttempt(fixture, store, "older", 1, startedDays: 30, useAttemptIdDirectory: useAttemptIdDirectory);
        var final = WriteAttempt(fixture, store, "final", 2, declareTrx: finalHasTrx);
        if (!finalHasTrx)
            File.Delete(final.Trx);
        File.SetLastWriteTimeUtc(older.Result, Now.AddDays(-30).UtcDateTime);
        var olderPayload = Path.Combine(Path.GetDirectoryName(older.Result)!, "payload.txt");
        File.SetLastWriteTimeUtc(olderPayload, Now.AddDays(-30).UtcDateTime);
        var directory = Path.Combine(fixture.AttemptRoot(store), GoalId);
        var unattributed = fixture.WriteAgedFile(Path.Combine(directory, "unattributed.log"), 30);

        var result = fixture.Run(null, fixture.Goal(GoalId, GoalStatus.Failed));

        Assert.False(File.Exists(older.Trx));
        Assert.True(File.Exists(older.Trx + ".test-identities.json"));
        Assert.Null(FinishedAttemptSummaryReader.TryRead(directory, older.Id));
        Assert.False(File.Exists(older.Result));
        Assert.Contains(result.Decisions, decision => decision.Path == older.Result &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "past-age-bound" &&
            decision.AttemptId == older.Id);
        Assert.False(File.Exists(olderPayload));
        Assert.Contains(result.Decisions, decision => decision.Path == olderPayload &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "past-age-bound" &&
            decision.AttemptId is null);
        Assert.False(File.Exists(unattributed));
        Assert.Contains(result.Decisions, decision => decision.Path == unattributed &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "past-age-bound");
        if (finalHasTrx)
            AssertReduced(result, directory, final, "Example.Passes");
    }

    [Xunit.Theory]
    [Xunit.InlineData(GoalStatus.Active)]
    [Xunit.InlineData(GoalStatus.Failed)]
    public void UnfinishedGoalInsideLimitKeepsEveryFile(GoalStatus status)
    {
        using var fixture = new RetentionReclaimFixture();
        var failure = WriteAttempt(fixture, GateStore, "failure", 1, failed: true);
        var final = WriteAttempt(fixture, GateStore, "final", 2, startedDays: 10);
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        File.SetLastWriteTimeUtc(failure.Trx, Now.AddDays(-30).UtcDateTime);
        var before = ReadTree(directory);

        var result = fixture.Run(null, fixture.Goal(GoalId, status));

        AssertTreePreserved(before, directory, status == GoalStatus.Failed
            ? [(failure.Result, failure.Id), (failure.Trx, failure.Id), (final.Result, final.Id), (final.Trx, final.Id)]
            : []);
        Assert.Empty(result.Escalations);
        if (status == GoalStatus.Active)
            Assert.Contains(result.Decisions, decision => decision.Path == directory &&
                decision.Action == EvidenceRetentionAction.Preserved &&
                decision.Reason == "unfinished-goal-evidence-within-age-limit");
    }

    [Xunit.Theory]
    [Xunit.InlineData(GoalStatus.Active, 10)]
    [Xunit.InlineData(GoalStatus.Active, 30)]
    [Xunit.InlineData(GoalStatus.Failed, 10)]
    [Xunit.InlineData(GoalStatus.Failed, 30)]
    public void UnfinishedGoalWithUnreconciledAttemptKeepsEvidence(GoalStatus status, int startedDays)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, GateStore, "final", 1, startedDays: startedDays);
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var record = Path.Combine(directory, attempt.Id + ".attempt.json");
        var metadata = JsonNode.Parse(File.ReadAllText(record))!.AsObject();
        Assert.True(metadata.Remove("reconciledAt"));
        WriteFresh(record, metadata.ToJsonString());
        var before = ReadTree(directory);

        var result = fixture.Run(null, fixture.Goal(GoalId, status));

        AssertTreePreserved(before, directory);
        const string reason = "unfinished-goal-attempt-unreconciled-past-age-limit";
        if (startedDays == 30)
        {
            Assert.Contains(result.Decisions, decision => decision.Path == directory &&
                decision.Action == EvidenceRetentionAction.Preserved && decision.Reason == reason);
            Assert.Equal(before.Keys.Order(), result.Escalations.Select(item => item.Path).Order());
            Assert.All(result.Escalations, item => Assert.Equal(new EvidenceRetentionEscalation(
                EvidenceArtifactFamily.AcceptanceGateAttempts, reason, item.Path, before[item.Path].LongLength, GoalId), item));
        }
        else
        {
            Assert.Empty(result.Escalations);
        }
    }

    [Xunit.Fact]
    public void RetainedUndecidableFileEscalatesOnlyPastUnfinishedLimit()
    {
        using var fixture = new RetentionReclaimFixture();
        WriteAttempt(fixture, GateStore, "final", 1);
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var oldTrx = Path.Combine(directory, "old-unowned.trx");
        var youngTrx = Path.Combine(directory, "young-unowned.trx");
        WriteFresh(oldTrx, PassedTrx);
        WriteFresh(youngTrx, PassedTrx);
        File.SetLastWriteTimeUtc(oldTrx, Now.AddDays(-6).UtcDateTime);
        var options = StorageRetentionReclaimOptions.Default with { UnfinishedGoalAttemptMaxAge = TimeSpan.FromDays(5) };

        var result = fixture.Run(options, TerminalGoal(fixture, 20));

        const string reason = "trx-attempt-ownership-unresolved";
        foreach (var path in new[] { oldTrx, youngTrx })
        {
            Assert.Equal(PassedTrx, File.ReadAllText(path));
            Assert.Contains(result.Decisions, decision => decision.Path == path &&
                decision.Action == EvidenceRetentionAction.RetainedUndecidable && decision.Reason == reason);
        }
        var bytes = new FileInfo(oldTrx).Length;
        Assert.Equal(new EvidenceRetentionEscalation(EvidenceArtifactFamily.AcceptanceGateAttempts,
            reason, oldTrx, bytes, GoalId), Assert.Single(result.Escalations));
        Assert.Contains($" escalated=1 escalatedBytes={bytes} ", RunEventMaintenanceCadence.FormatArtifactRetentionReceipt(result));
    }

    [Xunit.Fact]
    public void UnfinishedGoalWithSummaryWriteFailureRetainsAndEscalatesSource()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, GateStore, "final", 1);
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        Directory.CreateDirectory(Path.Combine(directory, attempt.Id + FinishedAttemptEvidenceSummary.ArtifactSuffix));
        var before = ReadTree(directory);

        var result = fixture.Run(null, fixture.Goal(GoalId, GoalStatus.Active));

        AssertTreePreserved(before, directory, (attempt.Result, attempt.Id), (attempt.Trx, attempt.Id));
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Action == EvidenceRetentionAction.Preserved && decision.Reason == FinishedAttemptEvidenceSummary.FailureReason);
        Assert.Contains(new EvidenceRetentionEscalation(EvidenceArtifactFamily.AcceptanceGateAttempts,
            FinishedAttemptEvidenceSummary.FailureReason, attempt.Trx, before[attempt.Trx].LongLength, GoalId), result.Escalations);
    }

    [Xunit.Theory]
    [Xunit.InlineData(GateStore)]
    [Xunit.InlineData(ReviewStore)]
    public void FileUnderUnknownGoalDirectoryIsRetained(string store)
    {
        using var fixture = new RetentionReclaimFixture();
        WriteAttempt(fixture, store, "final", 1);
        var directory = Path.Combine(fixture.AttemptRoot(store), GoalId);
        var before = ReadTree(directory);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, fixture.Goal(RetentionReclaimFixture.ActiveId, GoalStatus.Active));

        AssertTreePreserved(before, directory);
        Assert.DoesNotContain(result.Decisions, decision => decision.Reason == "trx-reduced-to-receipt");
    }

    [Xunit.Theory]
    [Xunit.InlineData(GateStore)]
    [Xunit.InlineData(ReviewStore)]
    public void UnresolvedOwnerUnderGoalAttemptDirectoryIsAttributedToGoal(string store)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, store, "final", 1, declareTrx: false);
        var shadowLog = Path.Combine(Path.GetDirectoryName(attempt.Trx)!, "final-console.log");
        WriteFresh(shadowLog, "undeclared log");
        var directTrx = Path.Combine(fixture.AttemptRoot(store), GoalId, "unresolved.trx");
        WriteFresh(directTrx, PassedTrx);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, 20));

        Assert.False(File.Exists(attempt.Trx));
        using var receipt = JsonDocument.Parse(File.ReadAllText(attempt.Trx + ".test-identities.json"));
        var folder = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(attempt.Trx)));
        Assert.Equal(folder, receipt.RootElement.GetProperty("attemptId").GetString());
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Reason == "trx-reduced-to-receipt" &&
            decision.OwnershipSource == EvidenceOwnershipSource.InferredFromDirectory);
        Assert.Contains(result.Decisions, decision => decision.Path == shadowLog &&
            decision.Action == EvidenceRetentionAction.Preserved && decision.Reason == "goal-attributed-artifact-retained" &&
            decision.GoalId == GoalId && decision.OwnershipSource == EvidenceOwnershipSource.InferredFromDirectory);
        Assert.Equal("undeclared log", File.ReadAllText(shadowLog));
        Assert.Equal("result", File.ReadAllText(attempt.Result));
        Assert.Equal(PassedTrx, File.ReadAllText(directTrx));
        Assert.Contains(result.Decisions, decision => decision.Path == directTrx &&
            decision.Reason == "trx-attempt-ownership-unresolved");
    }

    [Xunit.Theory]
    [Xunit.InlineData(10)]
    [Xunit.InlineData(14)]
    public void RecentTerminalGoalKeepsUnresolvedOwnership(int terminalDays)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, GateStore, "final", 1, declareTrx: false);
        var shadowLog = Path.Combine(Path.GetDirectoryName(attempt.Trx)!, "final-console.log");
        WriteFresh(shadowLog, "undeclared log");

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, terminalDays));

        Assert.Equal(PassedTrx, File.ReadAllText(attempt.Trx));
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Reason == "trx-attempt-ownership-unresolved");
        Assert.Contains(result.Decisions, decision => decision.Path == shadowLog &&
            decision.Action == EvidenceRetentionAction.RetainedUndecidable && decision.Reason == "artifact-owner-unresolved");
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void UnreadableTrxKeepsSourceAndAttemptRecords(bool declared)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, GateStore, "final", 1, declareTrx: declared);
        WriteFresh(attempt.Trx, "<broken");
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var before = ReadTree(directory);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, 20));

        (string ArtifactPath, string AttemptId)[] expectedOwnerRecords = declared
            ? [(attempt.Result, attempt.Id), (attempt.Trx, attempt.Id)]
            : [(attempt.Result, attempt.Id)];
        AssertTreePreserved(before, directory, expectedOwnerRecords);
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Action == EvidenceRetentionAction.Preserved && decision.Reason == (declared
                ? "finished-attempt-evidence-summary-failed" : "trx-is-unreadable-or-has-no-test-identities"));
    }

    [Xunit.Fact]
    public void ReceiptPersistenceFailureKeepsSource()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, GateStore, "final", 1);
        Directory.CreateDirectory(attempt.Trx + ".test-identities.json");

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, 20));

        Assert.Equal(PassedTrx, File.ReadAllText(attempt.Trx));
        Assert.Equal("result", File.ReadAllText(attempt.Result));
        Assert.Equal(0, result.SuccessfulTrxReceiptsWritten);
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Reason == "trx-is-unreadable-or-has-no-test-identities");
    }

    [Xunit.Fact]
    public void AmbiguousDeclaredOwnerKeepsTrx()
    {
        using var fixture = new RetentionReclaimFixture();
        var first = WriteAttempt(fixture, GateStore, "first", 1);
        WriteAttempt(fixture, GateStore, "second", 2, sharedTrx: first.Trx);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, TerminalGoal(fixture, 20));

        Assert.Equal(PassedTrx, File.ReadAllText(first.Trx));
        Assert.False(File.Exists(first.Trx + ".test-identities.json"));
        Assert.Contains(result.Decisions, decision => decision.Path == first.Trx &&
            decision.Reason == "trx-attempt-ownership-ambiguous");
    }

    [Xunit.Theory]
    [Xunit.InlineData("unknown/attempt/run.trx", false)]
    [Xunit.InlineData(GoalId + "/run.trx", false)]
    [Xunit.InlineData("../" + GoalId + "/attempt/run.trx", false)]
    [Xunit.InlineData("unknown/" + GoalId + "/attempt/run.trx", false)]
    [Xunit.InlineData(GoalId + "/attempt/nested/run.trx", true)]
    public void DirectoryFallbackRequiresDirectKnownGoal(string relativePath, bool expected)
    {
        using var fixture = new RetentionReclaimFixture();
        Assert.Equal(expected, AttemptDirectoryGoalOwner.TryResolve(fixture.AttemptRoot(),
            Path.Combine(fixture.AttemptRoot(), relativePath), GoalId, out var segment));
        if (expected) Assert.Equal("attempt", segment);
    }

    [Xunit.Theory]
    [Xunit.InlineData(GoalStatus.Completed, null, 21)]
    [Xunit.InlineData(GoalStatus.Completed, 20, 2)]
    public void MissingOrContradictoryAgeKeepsProtectedTrx(GoalStatus status, int? terminalDays, int startedDays)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, GateStore, "final", 1, startedDays: startedDays);
        var goal = fixture.Goal(GoalId, status) with { TerminalAt = terminalDays is { } days ? Now.AddDays(-days) : null };

        FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        Assert.Equal(PassedTrx, File.ReadAllText(attempt.Trx));
        Assert.False(File.Exists(attempt.Trx + ".test-identities.json"));
    }

    [Xunit.Fact]
    public void SnapshotTerminalTimeUsesMetadataOrLatestTimeline()
    {
        var snapshot = new GoalSnapshot(GoalId, "goal", GoalStatus.Completed, [],
            [new(GoalId, null, ProgressKind.GoalCreated, "latest", Now.AddDays(-20)),
             new(GoalId, null, ProgressKind.GoalCreated, "earlier", Now.AddDays(-30))]);
        Assert.Equal(Now.AddDays(-20), StorageRetentionGoal.FromSnapshot(snapshot).TerminalAt);
        Assert.Equal(Now.AddDays(-25), StorageRetentionGoal.FromSnapshot(snapshot with
        {
            Timeline = [], IsMetadataOnly = true, TerminatedAt = Now.AddDays(-25)
        }).TerminalAt);
        Assert.Null(StorageRetentionGoal.FromSnapshot(snapshot with { Timeline = [] }).TerminalAt);
        Assert.Null(StorageRetentionGoal.FromSnapshot(snapshot with { Status = GoalStatus.Active }).TerminalAt);
    }

    private static StorageRetentionGoal TerminalGoal(RetentionReclaimFixture fixture, int days,
        GoalStatus status = GoalStatus.Completed) => fixture.Goal(GoalId, status) with { TerminalAt = Now.AddDays(-days) };

    private static FinishedAttemptSummaryReader.TrxEntry AssertReduced(
        StorageRetentionResult result, string directory, AttemptFiles attempt, string testName)
    {
        Assert.False(File.Exists(attempt.Trx));
        var summary = FinishedAttemptSummaryReader.TryRead(directory, attempt.Id);
        Assert.NotNull(summary);
        var relativeTrx = Path.GetRelativePath(directory, attempt.Trx).Replace('\\', '/');
        var receiptPath = attempt.Trx + ".test-identities.json";
        using var receipt = JsonDocument.Parse(File.ReadAllText(receiptPath));
        Assert.Equal(attempt.Id, receipt.RootElement.GetProperty("attemptId").GetString());
        var identity = Assert.Single(receipt.RootElement.GetProperty("testIdentities").EnumerateArray());
        Assert.Equal(testName, identity.GetProperty("name").GetString());
        Assert.Contains(result.Decisions, decision => decision.Path == receiptPath &&
            decision.Action == EvidenceRetentionAction.ReceiptWritten);
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "trx-reduced-to-receipt");
        return summary.Trx[relativeTrx];
    }

    private static AttemptFiles WriteAttempt(RetentionReclaimFixture fixture, string store, string id, int ordinal,
        bool failed = false, bool declareTrx = true, int startedDays = 21, string? sharedTrx = null,
        bool useAttemptIdDirectory = false)
    {
        var goalDirectory = Path.Combine(fixture.AttemptRoot(store), GoalId);
        var directory = Path.Combine(goalDirectory, useAttemptIdDirectory ? id : GoalId[..8] + "-acceptance-" + id);
        var trx = sharedTrx ?? Path.Combine(directory, "nested", "run.trx");
        var result = Path.Combine(directory, id + ".result.json");
        WriteFresh(trx, failed ? FailedTrx : PassedTrx);
        WriteFresh(result, "result");
        WriteFresh(Path.Combine(directory, "receipt.json"), "existing receipt");
        WriteFresh(Path.Combine(directory, "gate-verdict.json"), "verdict");
        WriteFresh(Path.Combine(directory, "payload.txt"), "other content");
        WriteFresh(Path.Combine(goalDirectory, id + ".attempt.json"), JsonSerializer.Serialize(new
        {
            attemptId = id, goalId = GoalId, ordinal, startedAt = Now.AddDays(-startedDays),
            outcome = failed ? 2 : 1, reconciledAt = Now.AddDays(-startedDays), resultPath = result,
            testResultPaths = declareTrx ? new[] { trx } : Array.Empty<string>()
        }));
        return new(id, trx, result);
    }

    private static void WriteFresh(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-1).UtcDateTime);
    }

    private static Dictionary<string, byte[]> ReadTree(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

    private static void AssertTreePreserved(Dictionary<string, byte[]> before, string directory,
        params (string ArtifactPath, string AttemptId)[] expectedOwnerRecords)
    {
        var after = ReadTree(directory);
        foreach (var (path, content) in before) Assert.Equal(content, after[path]);

        var addedPaths = after.Keys.Except(before.Keys).ToArray();
        Assert.Equal(expectedOwnerRecords.Length, addedPaths.Length);
        Assert.All(addedPaths, path => Assert.True(AcceptanceArtifactOwnerRecord.IsCommittedPath(path), path));
        var records = new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId);
        foreach (var (artifactPath, attemptId) in expectedOwnerRecords)
            Assert.Equal(new AcceptanceArtifactOwnerRecord.ReadResult(attemptId, null), records.Read(artifactPath));
    }

    private sealed record AttemptFiles(string Id, string Trx, string Result);
}
