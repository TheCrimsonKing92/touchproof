using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class StorageRetentionMetadataLessGateAttemptTests
{
    private const string CompletedId = RetentionReclaimFixture.CompletedId;
    private const string ActiveId = RetentionReclaimFixture.ActiveId;
    private const string GateId = "11111111-gate-20260821120000000-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherGateId = "11111111-gate-20260821130000000-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string NoMetadata = "goal-directory-has-no-attempt-metadata";
    private const string SummaryFailed = "finished-attempt-evidence-summary-failed";

    [Xunit.Fact]
    public void Sweep_CompletedGoalPastWindow_GateTrxWithoutAttemptRecord_SummarizesThenReclaims()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture, CompletedId);
        var (plan, resultFile) = WriteSupportingFiles(directory, GateId);
        var first = WriteFile(directory, GateId + ".first.trx", TestRun("First"));
        var second = WriteFile(directory, GateId + ".second.trx", TestRun("Second"));
        var firstLength = Length(first);
        var secondLength = Length(second);
        Assert.Empty(Directory.GetFiles(directory, "*.attempt.json"));

        var result = fixture.Run(null, Completed(fixture));

        Assert.False(result.Failed);
        var summary = FinishedAttemptEvidenceSummary.ReadValidatedView(directory, GateId);
        Assert.NotNull(summary);
        Assert.Equal(2, summary.Trx.Count);
        AssertTrxReclaimed(result, summary.Trx[Path.GetFileName(first)], first, firstLength, "First");
        AssertTrxReclaimed(result, summary.Trx[Path.GetFileName(second)], second, secondLength, "Second");
        Assert.Equal(2, result.AcceptanceArtifactsDeleted);
        Assert.Equal(2, result.SuccessfulTrxReceiptsWritten);
        Assert.Equal(firstLength + secondLength, result.Decisions.Sum(decision => decision.BytesReclaimed));
        Assert.True(File.Exists(plan));
        Assert.True(File.Exists(resultFile));
        using var savedSummary = JsonDocument.Parse(File.ReadAllText(SummaryPath(directory, GateId)));
        var savedPlan = savedSummary.RootElement.GetProperty("lanePlan");
        Assert.Equal("present", savedPlan.GetProperty("state").GetString());
        Assert.Equal("fast", Assert.Single(savedPlan.GetProperty("scheduled").EnumerateArray()).GetString());
    }

    [Xunit.Fact]
    public void Sweep_UnreadableTrx_RetainsAttemptGroupWithSummaryFailureReason()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture, CompletedId);
        var (plan, resultFile) = WriteSupportingFiles(directory, GateId);
        var unreadable = WriteFile(directory, GateId + ".bad.trx", "<TestRun>");
        var sibling = WriteFile(directory, GateId + ".healthy.trx", TestRun("Sibling"));
        var independent = WriteFile(directory, OtherGateId + ".healthy.trx", TestRun("Independent"));

        var result = fixture.Run(null, Completed(fixture));

        AssertSummaryFailure(result, "XmlException", unreadable, sibling, plan, resultFile);
        Assert.False(File.Exists(SummaryPath(directory, GateId)));
        Assert.False(File.Exists(sibling + ".test-identities.json"));
        var summary = FinishedAttemptEvidenceSummary.ReadValidatedView(directory, OtherGateId);
        Assert.NotNull(summary);
        Assert.Contains(Path.GetFileName(independent), summary.Trx.Keys);
        Assert.Equal(EvidenceRetentionAction.Deleted, DecisionFor(result, independent).Action);
        Assert.False(File.Exists(independent));
        Assert.Equal(1, result.AcceptanceArtifactsDeleted);
    }

    [Xunit.Fact]
    public void Sweep_SummaryUnwritable_RetainsAttemptGroupWithSummaryFailureReason()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture, CompletedId);
        var (plan, resultFile) = WriteSupportingFiles(directory, GateId);
        var first = WriteFile(directory, GateId + ".first.trx", TestRun("First"));
        var second = WriteFile(directory, GateId + ".second.trx", TestRun("Second"));
        var blockedPath = Directory.CreateDirectory(SummaryPath(directory, GateId)).FullName;

        var result = fixture.Run(null, Completed(fixture));

        AssertSummaryFailure(result, null, first, second, plan, resultFile);
        Assert.True(Directory.Exists(blockedPath));
        Assert.False(File.Exists(blockedPath));
        Assert.False(File.Exists(first + ".test-identities.json"));
        Assert.False(File.Exists(second + ".test-identities.json"));
        Assert.Equal(0, result.AcceptanceArtifactsDeleted);
    }

    [Xunit.Fact]
    public void Sweep_NonTerminalGoalWithoutAttemptRecords_KeepsExistingDecision()
    {
        using var fixture = new RetentionReclaimFixture();
        var goal = fixture.Goal(ActiveId, GoalStatus.Active);
        var directory = GoalDirectory(fixture, ActiveId);
        var trx = WriteFile(directory, "22222222" + GateId[8..] + ".trx", TestRun("Active"));

        var result = fixture.Run(null, goal);

        AssertDirectoryRetained(result, directory, trx, EvidenceRetentionAction.Preserved,
            EvidenceOwnerResolution.NonTerminal, "unfinished-goal-evidence-unreducible-past-age-limit");

        var finished = goal with { Status = GoalStatus.Completed, TerminalAt = RetentionReclaimFixture.Now.AddDays(-30) };
        Assert.Equal(EvidenceRetentionAction.Deleted, DecisionFor(fixture.Run(null, finished), trx).Action);
    }

    [Xunit.Fact]
    public void Sweep_TerminalGoalInsideWindowWithoutAttemptRecords_KeepsExistingDecision()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture, CompletedId);
        var trx = WriteFile(directory, GateId + ".trx", TestRun("Recent"));

        var result = fixture.Run(null, Completed(fixture, days: 5));

        AssertDirectoryRetained(result, directory, trx, EvidenceRetentionAction.RetainedUndecidable,
            EvidenceOwnerResolution.UniqueTerminal, NoMetadata);

        Assert.Equal(EvidenceRetentionAction.Deleted, DecisionFor(fixture.Run(null, Completed(fixture)), trx).Action);
    }

    [Xunit.Fact]
    public void Sweep_GoalGatePrefixFromVerifier_DecidesEveryFileWithoutOwnerUnresolved()
    {
        using var fixture = new RetentionReclaimFixture();
        Directory.CreateDirectory(Path.Combine(fixture.ExecutionDirectory, ".git"));
        var prefix = GoalAcceptanceVerifier.ResolveOwnerResultsPrefix(fixture.ExecutionDirectory, new GoalId(CompletedId), "gate");
        var directory = GoalDirectory(fixture, CompletedId);
        Assert.Equal(directory, Path.GetDirectoryName(prefix));
        var trx = WriteFile(directory, Path.GetFileName(prefix) + ".fast.trx", TestRun("Verifier"));
        var resultFile = WriteFile(directory, Path.GetFileName(prefix) + ".result.json", "{}");
        var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories);
        Assert.Contains(Path.Combine(directory, ".owner-results-creator"), files);
        Assert.Contains(resultFile, files);

        var result = fixture.Run(null, Completed(fixture));

        Assert.All(files, path =>
        {
            var decision = DecisionFor(result, path);
            Assert.Equal(EvidenceOwnershipSource.InferredFromDirectory, decision.OwnershipSource);
            if (path == trx)
                Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
            else
                Assert.Equal(path == resultFile ? "metadata-less-gate-attempt-uncovered-sibling"
                    : "metadata-less-gate-attempt-no-trx", decision.Reason);
        });
        Assert.DoesNotContain(result.Decisions, decision => decision.Reason == "artifact-owner-unresolved");
    }

    [Xunit.Fact]
    public void Sweep_MetadataLessRetention_ReportsBytesUnderReasonKeysInResultAndReceipt()
    {
        const string nonTerminalKey = "non-terminal-goal-directory-has-no-attempt-metadata";
        using var fixture = new RetentionReclaimFixture();
        var active = fixture.Goal(ActiveId, GoalStatus.Active);
        var activeDirectory = GoalDirectory(fixture, ActiveId);
        var activeTrx = WriteFile(activeDirectory, "22222222" + GateId[8..] + ".trx", TestRun("Active"));
        var activeResult = WriteFile(activeDirectory, "result.json", "{\"status\":\"active\"}");
        var recentTrx = WriteFile(GoalDirectory(fixture, CompletedId), GateId + ".trx", TestRun("Recent"));
        var activeBytes = Length(activeTrx) + Length(activeResult);
        var recentBytes = Length(recentTrx);

        var result = fixture.Run(null, active, Completed(fixture, days: 5));

        Assert.Equal(recentBytes, result.RetainedBytesByReason[NoMetadata]);
        Assert.Equal(activeBytes, result.RetainedBytesByReason[nonTerminalKey]);
        Assert.Equal(activeBytes + recentBytes, result.RetainedBytesByReason.Values.Sum());
        Assert.Equal(0, result.RetainedBytesByReason["sweep-incomplete"]);
        Assert.False(result.RetainedBytesByReason.ContainsKey("other"));
        var receipt = RunEventMaintenanceCadence.FormatArtifactRetentionReceipt(result);
        var field = Assert.Single(receipt.Split(' '), token => token.StartsWith("retainedBytesByReason=", StringComparison.Ordinal));
        var entries = field["retainedBytesByReason=".Length..].Split(',');
        Assert.Contains($"{NoMetadata}:{recentBytes.ToString(CultureInfo.InvariantCulture)}", entries);
        Assert.Contains($"{nonTerminalKey}:{activeBytes.ToString(CultureInfo.InvariantCulture)}", entries);
    }

    [Xunit.Fact]
    public void Sweep_UnparsedTrxUsesDirectoryCoverage_OrdinalAndForeignGateStayRetained()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture, CompletedId);
        var unparsed = WriteFile(directory, Path.Combine("older-run", "tests.trx"), TestRun("Unparsed"));
        const string ordinal = "11111111-32-20260821120000000-cccccccccccccccccccccccccccccccc";
        var ordinalTrx = WriteFile(directory, Path.Combine(ordinal + ".receipts", "tests.trx"), TestRun("Ordinal"));
        var foreign = WriteFile(directory, "22222222" + GateId[8..] + ".trx", TestRun("Foreign"));
        var length = Length(unparsed);

        var result = fixture.Run(null, Completed(fixture));

        var summary = FinishedAttemptEvidenceSummary.ReadValidatedView(directory, CompletedId);
        Assert.NotNull(summary);
        AssertTrxReclaimed(result, summary.Trx["older-run/tests.trx"], unparsed, length, "Unparsed");
        Assert.All(new[] { ordinalTrx, foreign }, path =>
        {
            Assert.True(File.Exists(path));
            var decision = DecisionFor(result, path);
            Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, decision.Action);
            Assert.Equal(NoMetadata, decision.Reason);
        });
        Assert.Equal(Length(ordinalTrx) + Length(foreign), result.RetainedBytesByReason[NoMetadata]);
    }

    [Xunit.Fact]
    public void Sweep_ExistingSummaryAndReceiptAreRefreshedBeforeReclaim()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture, CompletedId);
        var original = WriteFile(directory, GateId + ".first.trx", TestRun("Before"));
        Assert.NotNull(FinishedAttemptEvidenceSummary.TryEnsure(directory, GateId, [original], out _));
        Assert.True(StorageRetentionMaintenance.TryWriteTrxReceipt(original, "prior", CompletedId, GateId,
            RetentionReclaimFixture.Now, out _));
        WriteFile(directory, Path.GetFileName(original), TestRun("After"));
        var added = WriteFile(directory, GateId + ".second.trx", TestRun("Added"));
        var originalLength = Length(original);
        var addedLength = Length(added);

        var result = fixture.Run(null, Completed(fixture));

        var summary = FinishedAttemptEvidenceSummary.ReadValidatedView(directory, GateId);
        Assert.NotNull(summary);
        Assert.Equal(2, summary.Trx.Count);
        AssertTrxReclaimed(result, summary.Trx[Path.GetFileName(original)], original, originalLength, "After");
        AssertTrxReclaimed(result, summary.Trx[Path.GetFileName(added)], added, addedLength, "Added");
        Assert.Equal(0, fixture.Run(null, Completed(fixture)).AcceptanceArtifactsDeleted);
    }

    private static StorageRetentionGoal Completed(RetentionReclaimFixture fixture, int days = 30) =>
        fixture.Goal(CompletedId, GoalStatus.Completed) with { TerminalAt = RetentionReclaimFixture.Now.AddDays(-days) };

    private static string GoalDirectory(RetentionReclaimFixture fixture, string goalId) =>
        Path.Combine(fixture.AttemptRoot(), goalId);

    private static string SummaryPath(string directory, string attemptId) =>
        Path.Combine(directory, attemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix);

    private static (string Plan, string Result) WriteSupportingFiles(string directory, string attemptId)
    {
        var lanePlan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attemptId, ["fast"], []);
        return (WriteFile(directory, attemptId + AcceptanceGateLanePlan.ArtifactSuffix, lanePlan.ToJson()),
            WriteFile(directory, attemptId + ".result.json", "{}"));
    }

    private static long Length(string path) => new FileInfo(path).Length;

    private static string WriteFile(string directory, string filename, string text)
    {
        var path = Path.Combine(directory, filename);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, RetentionReclaimFixture.Now.AddDays(-30).UtcDateTime);
        return path;
    }

    private static EvidenceRetentionDecision DecisionFor(StorageRetentionResult result, string path) =>
        Assert.Single(result.Decisions, decision => decision.Path == path);

    private static void AssertSummaryFailure(StorageRetentionResult result, string? exceptionType, params string[] paths)
    {
        Assert.All(paths, path =>
        {
            Assert.True(File.Exists(path), path);
            var decision = DecisionFor(result, path);
            Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
            Assert.Equal(SummaryFailed, decision.Reason);
            Assert.False(string.IsNullOrWhiteSpace(decision.FailureExceptionType));
            if (exceptionType is not null)
                Assert.Equal(exceptionType, decision.FailureExceptionType);
        });
        Assert.Equal(paths.Sum(Length), result.RetainedBytesByReason[SummaryFailed]);
    }

    private static void AssertDirectoryRetained(StorageRetentionResult result, string directory, string trx,
        EvidenceRetentionAction action, EvidenceOwnerResolution owner, string reason)
    {
        var decision = DecisionFor(result, directory);
        Assert.Equal(action, decision.Action);
        Assert.Equal(owner, decision.OwnerResolution);
        Assert.Equal(reason, decision.Reason);
        Assert.True(File.Exists(trx));
        Assert.Equal(trx, Assert.Single(Directory.GetFiles(directory, "*", SearchOption.AllDirectories)));
        Assert.DoesNotContain(result.Decisions, item => item.Path.StartsWith(directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertTrxReclaimed(StorageRetentionResult result, FinishedAttemptSummaryReader.TrxEntry entry,
        string path, long length, string classPrefix)
    {
        Assert.False(File.Exists(path));
        var decision = DecisionFor(result, path);
        Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
        Assert.Equal(EvidenceOwnershipSource.InferredFromDirectory, decision.OwnershipSource);
        Assert.Equal(length, decision.BytesReclaimed);
        Assert.Equal(new[] { "2", "2", "1", "1", "0" },
            new[] { "total", "executed", "passed", "failed", "timeout" }.Select(key => entry.Counters[key]));
        var failure = Assert.Single(entry.FailingTests);
        Assert.Equal(classPrefix + ".Failures.Fails", failure.Name);
        Assert.Equal("fixture failure", failure.FailureMessage);
        Assert.Equal($"at {classPrefix}.Failures.Fails()", failure.TopStackFrame);
        Assert.True(entry.DurationsComplete);
        Assert.Equal(2, entry.ExecutedSecondsByClass.Count);
        Assert.Equal(1.5, entry.ExecutedSecondsByClass[classPrefix + ".Failures"]);
        Assert.Equal(2.25, entry.ExecutedSecondsByClass[classPrefix + ".Passing"]);

        using var receipt = JsonDocument.Parse(File.ReadAllText(path + ".test-identities.json"));
        Assert.Equal(Path.GetFileName(path), receipt.RootElement.GetProperty("source").GetString());
        Assert.Equal(length, receipt.RootElement.GetProperty("trxBytes").GetInt64());
        Assert.Equal(new[] { classPrefix + ".Failures.Fails", classPrefix + ".Passing.Passes" },
            receipt.RootElement.GetProperty("testIdentities").EnumerateArray().Select(test => test.GetProperty("name").GetString()));
    }

    private static string TestRun(string classPrefix) => $$"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <TestDefinitions>
            <UnitTest id="failed"><TestMethod className="{{classPrefix}}.Failures" /></UnitTest>
            <UnitTest id="passed"><TestMethod className="{{classPrefix}}.Passing" /></UnitTest>
          </TestDefinitions>
          <Results>
            <UnitTestResult testId="failed" executionId="1" testName="{{classPrefix}}.Failures.Fails" outcome="Failed" duration="00:00:01.5000000">
              <Output><ErrorInfo><Message>fixture failure</Message><StackTrace>at {{classPrefix}}.Failures.Fails()</StackTrace></ErrorInfo></Output>
            </UnitTestResult>
            <UnitTestResult testId="passed" executionId="2" testName="{{classPrefix}}.Passing.Passes" outcome="Passed" duration="00:00:02.25" />
          </Results>
          <ResultSummary><Counters total="2" executed="2" passed="1" failed="1" timeout="0" /></ResultSummary>
        </TestRun>
        """;
}
