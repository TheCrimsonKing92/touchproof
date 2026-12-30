using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FinishedAttemptEvidenceSummaryTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;
    private static readonly string FailureMessage = new string('x', 5000) + " end of failure";

    [Xunit.Fact]
    public void WriterRecordsFatalIdentitiesAndSkippedOnlyClasses()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        WriteAged(attempt.Trx, """
            <TestRun>
              <Results>
                <UnitTestResult testId="a" testName="Fails" outcome="Failed" />
                <UnitTestResult testName="Example.Fatal.Slow" outcome="Timeout" />
                <UnitTestResult testName="Example.Fatal.Throws" outcome="Error" />
                <UnitTestResult testName="Example.Fatal.Skip" outcome="Skipped" />
                <UnitTestResult testName="Example.Only.Skip" outcome="NotExecuted" />
                <UnitTestResult testName="Example.Mixed.Skip" outcome="Skipped" />
                <UnitTestResult testName="Example.Mixed.Pass" outcome="Passed" duration="00:00:00" />
              </Results>
              <TestDefinitions><UnitTest id="a"><TestMethod className="Example.Fatal" name="Fails" /></UnitTest></TestDefinitions>
              <ResultSummary><Counters total="7" executed="4" failed="1" timeout="1" error="1" /></ResultSummary>
            </TestRun>
            """, 5);

        using var summary = SeedSummary(attempt);
        Assert.Equal(1, summary.RootElement.GetProperty("schemaVersion").GetInt32());
        var entry = TrxEntry(summary.RootElement, attempt.Trx);
        Assert.Equal(new[] { "Example.Fatal.Fails", "Example.Fatal.Slow", "Example.Fatal.Throws" },
            entry.GetProperty("fatalTestIdentities").Deserialize<string[]>());
        Assert.Equal(new[] { "Example.Only" }, entry.GetProperty("skippedOnlyClasses").Deserialize<string[]>());
    }

    [Xunit.Fact]
    public void WriterPreservesFullFailureCountersDurationsAndLanePlan()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        var lanePlan = WriteLanePlan(attempt, "fast");

        using var summary = SeedSummary(attempt);
        var root = summary.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("final", root.GetProperty("attemptId").GetString());
        var trx = TrxEntry(root, attempt.Trx);
        var failure = Assert.Single(trx.GetProperty("failures").EnumerateArray());
        Assert.Equal("Example.Failures.Fails", failure.GetProperty("name").GetString());
        Assert.Equal(FailureMessage, failure.GetProperty("failureMessage").GetString());
        Assert.Equal("at Example.Failures.Fails()", failure.GetProperty("topStackFrame").GetString());
        var expectedCounters = new Dictionary<string, string>
        {
            ["total"] = "2", ["executed"] = "2", ["passed"] = "1", ["failed"] = "1", ["timeout"] = "0"
        };
        Assert.Equal(expectedCounters.OrderBy(item => item.Key),
            trx.GetProperty("counters").Deserialize<Dictionary<string, string>>()!.OrderBy(item => item.Key));
        var (durations, complete) = ImpactReplayTrxDurations.Read(attempt.Trx, []);
        Assert.True(complete);
        Assert.Equal(new (string? ClassName, double Seconds)[] { ("Example.Failures", 1.5), ("Example.Passing", 2.25) },
            durations.Select(result => (result.ClassName, result.Seconds!.Value)));
        Assert.Equal(durations.OrderBy(result => result.ClassName)
                .Select(result => new KeyValuePair<string, double>(result.ClassName!, result.Seconds!.Value)),
            trx.GetProperty("executedSecondsByClass").Deserialize<Dictionary<string, double>>()!.OrderBy(item => item.Key));

        using var serializedPlan = JsonDocument.Parse(lanePlan.ToJson());
        var savedPlan = root.GetProperty("lanePlan");
        Assert.Equal("present", savedPlan.GetProperty("state").GetString());
        foreach (var field in new[] { "scheduled", "skipped", "selectedExecution" })
            Assert.True(JsonElement.DeepEquals(serializedPlan.RootElement.GetProperty(field), savedPlan.GetProperty(field)), field);
    }

    [Xunit.Fact]
    public void FourDaySweepReducesProtectedAndNonProtectedAttempts()
    {
        using var fixture = new RetentionReclaimFixture();
        var previous = WriteAttempt(fixture, "previous", 1, 5);
        var final = WriteAttempt(fixture, "final", 2, 5);
        WriteLanePlan(previous, "fast");
        WriteLanePlan(final, "fast");
        var kept = ReadFiles(previous.Keep.Concat(final.Keep).Concat([previous.LanePlan, final.LanePlan]));
        var reclaimable = ReadFiles(previous.Payload.Concat(final.Payload));

        var result = Sweep(fixture, 4);

        AssertFilesUnchanged(kept);
        var referencedBytes = kept.Values.Sum(bytes => bytes.LongLength);
        foreach (var attempt in new[] { previous, final })
        {
            using var summary = ReadSummary(attempt);
            var coverage = summary.RootElement.GetProperty("coveredFiles");
            foreach (var path in attempt.Payload)
            {
                Assert.Equal(reclaimable[path].LongLength, coverage.GetProperty(Path.GetFileName(path)).GetInt64());
                Assert.False(File.Exists(path), path);
                Assert.Contains(result.Decisions, decision => decision.Path == path &&
                    decision.Action == EvidenceRetentionAction.Deleted && decision.AttemptId == attempt.Id);
            }
            var receipt = attempt.Trx + ".test-identities.json";
            Assert.True(File.Exists(receipt));
            referencedBytes += new FileInfo(attempt.Summary).Length + new FileInfo(receipt).Length;
        }
        Assert.Equal(referencedBytes, result.RetainedBytesByReason["referenced-artifact"]);
    }

    [Xunit.Fact]
    public void PreReviewFinishedAttemptIsReducedLikeAcceptanceGate()
    {
        using var fixture = new RetentionReclaimFixture();
        var previous = WriteAttempt(fixture, "previous", 1, 5);
        WriteAttempt(fixture, "final", 2, 5);
        WriteLanePlan(previous, "fast");
        var preReviewDirectory = Path.Combine(fixture.AttemptRoot("pre-review-evidence-attempts"), GoalId);
        Directory.CreateDirectory(preReviewDirectory);
        foreach (var source in Directory.EnumerateFiles(previous.Directory))
        {
            var copy = Path.Combine(preReviewDirectory, Path.GetFileName(source));
            File.Copy(source, copy);
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(source));
        }
        var preReview = previous.InDirectory(preReviewDirectory);
        var kept = ReadFiles(previous.Keep.Concat(preReview.Keep).Concat([previous.LanePlan, preReview.LanePlan]));
        var payload = ReadFiles(previous.Payload.Concat(preReview.Payload));

        var result = Sweep(fixture, 5);

        Assert.False(result.Failed);
        AssertFilesUnchanged(kept);
        using var gateSummary = ReadSummary(previous);
        using var preReviewSummary = ReadSummary(preReview);
        Assert.True(JsonElement.DeepEquals(gateSummary.RootElement, preReviewSummary.RootElement));
        foreach (var (attempt, family, summary) in new[]
        {
            (previous, EvidenceArtifactFamily.AcceptanceGateAttempts, gateSummary),
            (preReview, EvidenceArtifactFamily.PreReviewEvidenceAttempts, preReviewSummary)
        })
        {
            var coverage = summary.RootElement.GetProperty("coveredFiles");
            foreach (var path in attempt.Payload)
            {
                Assert.Equal(payload[path].LongLength, coverage.GetProperty(Path.GetFileName(path)).GetInt64());
                Assert.False(File.Exists(path), path);
                Assert.Contains(result.Decisions, decision => decision.Family == family && decision.Path == path &&
                    decision.Action == EvidenceRetentionAction.Deleted && decision.AttemptId == attempt.Id);
            }
        }
    }

    [Xunit.Fact]
    public void PreReviewProtectedAndReferencedAttemptsKeepEveryFileWithoutSummary()
    {
        using var fixture = new RetentionReclaimFixture();
        var failure = WriteAttempt(fixture, "failure", 1, 5, failed: true);
        var referenced = WriteAttempt(fixture, "referenced", 2, 5);
        var positive = WriteAttempt(fixture, "positive", 3, 5);
        var final = WriteAttempt(fixture, "final", 4, 5);
        var preReviewRoot = fixture.AttemptRoot("pre-review-evidence-attempts");
        Directory.CreateDirectory(preReviewRoot);
        var preReviewDirectory = Path.Combine(preReviewRoot, GoalId);
        Directory.Move(positive.Directory, preReviewDirectory);
        var protectedOrReferenced = new[] { failure, referenced, final }
            .Select(attempt => attempt.InDirectory(preReviewDirectory)).ToArray();
        var kept = ReadFiles(protectedOrReferenced.SelectMany(attempt =>
            Directory.EnumerateFiles(attempt.Directory, attempt.Id + ".*")));
        var reduced = positive.InDirectory(preReviewDirectory);
        var mtpRoot = Path.Combine(fixture.ExecutionDirectory, "mtp");
        var mtpRun = Path.Combine(mtpRoot, "retained-reference");
        Directory.CreateDirectory(mtpRun);
        File.WriteAllText(Path.Combine(mtpRun, ".mtp-run-ownership.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            attemptId = referenced.Id,
            machineName = Environment.MachineName,
            ownerProcessId = 0,
            createdAt = Now.AddDays(-1),
            runLabel = "retention-fixture"
        }));
        File.WriteAllText(Path.Combine(mtpRun, "failure.trx"), "retained test result");

        var goal = fixture.Goal(GoalId, GoalStatus.Completed) with { TerminalAt = Now.AddDays(-5) };
        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [goal], Now, mtpResultsRoot: mtpRoot,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);

        Assert.False(result.Failed);
        Assert.Contains(result.Decisions, decision => decision.Family == EvidenceArtifactFamily.MtpTestRuns &&
            decision.Action == EvidenceRetentionAction.Preserved && decision.Path == mtpRun &&
            decision.GoalId == GoalId && decision.AttemptId == referenced.Id);
        Assert.Contains(result.Decisions, decision => decision.Family == EvidenceArtifactFamily.PreReviewEvidenceAttempts &&
            decision.Path == Path.Combine(preReviewDirectory, referenced.Id + ".attempt.json") &&
            decision.Reason == "retained-test-artifact-owner-metadata");
        AssertFilesUnchanged(kept);
        foreach (var attempt in protectedOrReferenced)
            Assert.False(File.Exists(attempt.Summary), attempt.Summary);
        Assert.DoesNotContain(result.Decisions, decision => decision.Action == EvidenceRetentionAction.Deleted &&
            kept.ContainsKey(decision.Path));
        Assert.True(File.Exists(reduced.Summary), reduced.Summary);
        Assert.All(reduced.Payload, path => Assert.False(File.Exists(path), path));
    }

    [Xunit.Fact]
    public void MalformedTrxBlocksAllReclamationAndCountsRetainedBytesOnce()
    {
        using var fixture = new RetentionReclaimFixture();
        var rejected = WriteAttempt(fixture, "rejected", 1, 5);
        var healthy = WriteAttempt(fixture, "healthy", 2, 5);
        var malformed = rejected.Prefix + ".second.trx";
        WriteAged(malformed, "<broken", 5);
        var kept = ReadFiles(rejected.Keep.Concat(rejected.Payload).Append(malformed));

        var result = Sweep(fixture, 4);

        AssertFilesUnchanged(kept);
        Assert.False(File.Exists(rejected.Summary));
        Assert.False(File.Exists(healthy.Trx));
        Assert.True(File.Exists(healthy.Summary));
        foreach (var path in kept.Keys)
        {
            Assert.Single(result.Decisions, decision => decision.Path == path &&
                decision.Action == EvidenceRetentionAction.Preserved &&
                decision.Reason == "finished-attempt-evidence-summary-failed");
        }
        Assert.Equal(kept.Values.Sum(bytes => bytes.LongLength),
            result.RetainedBytesByReason["finished-attempt-evidence-summary-failed"]);
    }

    [Xunit.Theory]
    [Xunit.InlineData(GoalStatus.Completed, 2)]
    [Xunit.InlineData(GoalStatus.Completed, 3)]
    [Xunit.InlineData(GoalStatus.Active, 4)]
    public void IneligibleGoalKeepsItsFilesAndHasNoSummary(GoalStatus status, int days)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 4);
        const string eligibleGoalId = RetentionReclaimFixture.ActiveId;
        var eligible = WriteAttempt(fixture, "positive-control", 1, 5, eligibleGoalId);
        var before = ReadFiles(Directory.GetFiles(attempt.Directory));

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null,
            fixture.Goal(GoalId, status) with { TerminalAt = Now.AddDays(-days) },
            fixture.Goal(eligibleGoalId, GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) });

        AssertFilesUnchanged(before);
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(attempt.Directory).Order());
        Assert.False(File.Exists(attempt.Summary));
        Assert.DoesNotContain(result.Decisions.Where(decision => decision.GoalId == GoalId), decision =>
            decision.Action is EvidenceRetentionAction.Deleted or EvidenceRetentionAction.ReceiptWritten);
        Assert.True(File.Exists(eligible.Summary));
        Assert.False(File.Exists(eligible.Trx));
    }

    [Xunit.Fact]
    public void OldNonProtectedAttemptIsRemovedWholeAndReducedAttemptIsStable()
    {
        using var fixture = new RetentionReclaimFixture();
        var old = fixture.WriteAttempt(GoalId, "old", 1, 21);
        var oldDirectory = Path.GetDirectoryName(old)!;
        WriteAged(Path.Combine(oldDirectory, "run.trx"), TestRun(), 21);
        var final = WriteAttempt(fixture, "final", 2, 21);

        var first = Sweep(fixture, 20);

        Assert.False(Directory.Exists(oldDirectory));
        Assert.False(File.Exists(Path.Combine(final.Directory, "old.attempt.json")));
        Assert.Contains(first.Decisions, decision => decision.Path == oldDirectory &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "terminal-goal-attempt-past-age");
        Assert.All(final.Payload, path => Assert.False(File.Exists(path), path));
        var afterFirst = ReadFiles(Directory.GetFiles(final.Directory));
        var summaryBytes = afterFirst[final.Summary];
        var summaryWrite = File.GetLastWriteTimeUtc(final.Summary);

        var second = Sweep(fixture, 20);

        AssertFilesUnchanged(afterFirst);
        Assert.Equal(summaryBytes, File.ReadAllBytes(final.Summary));
        Assert.Equal(summaryWrite, File.GetLastWriteTimeUtc(final.Summary));
        Assert.DoesNotContain(second.Decisions, decision =>
            decision.Action is EvidenceRetentionAction.Deleted or EvidenceRetentionAction.ReceiptWritten);
    }

    [Xunit.Fact]
    public void FlatNonProtectedSummaryAgesOutWhileProtectedSummaryRemains()
    {
        using var fixture = new RetentionReclaimFixture();
        var previous = WriteAttempt(fixture, "previous", 1, 5);
        var final = WriteAttempt(fixture, "final", 2, 5);
        var goal = fixture.Goal(GoalId, GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        var summaries = ReadFiles([previous.Summary, final.Summary]);
        foreach (var path in summaries.Keys)
            File.SetLastWriteTimeUtc(path, Now.UtcDateTime);

        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [goal], Now.AddDays(15),
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);

        Assert.False(File.Exists(previous.Summary));
        Assert.Contains(result.Decisions, decision => decision.Path == previous.Summary &&
            decision.AttemptId == previous.Id && decision.Action == EvidenceRetentionAction.Deleted &&
            decision.Reason == "past-age-bound" && decision.BytesReclaimed == summaries[previous.Summary].LongLength);
        Assert.Equal(summaries[final.Summary], File.ReadAllBytes(final.Summary));
        Assert.Equal(Now.UtcDateTime, File.GetLastWriteTimeUtc(final.Summary));
    }

    [Xunit.Theory]
    [Xunit.InlineData("absent")]
    [Xunit.InlineData("malformed")]
    [Xunit.InlineData("present")]
    public void LanePlanStateIsExplicitAndOriginalPlanIsKept(string state)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        if (state == "malformed")
            WriteAged(attempt.LanePlan, "{ invalid json", 5);
        if (state == "present")
            WriteLanePlan(attempt, "fast", selected: false);
        var original = File.Exists(attempt.LanePlan) ? File.ReadAllBytes(attempt.LanePlan) : null;

        Sweep(fixture, 4);

        using var summary = ReadSummary(attempt);
        var lanePlan = summary.RootElement.GetProperty("lanePlan");
        Assert.Equal(state, lanePlan.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, lanePlan.GetProperty("selectedExecution").ValueKind);
        if (state == "malformed")
            Assert.False(string.IsNullOrWhiteSpace(lanePlan.GetProperty("error").GetString()));
        else
            Assert.Equal(JsonValueKind.Null, lanePlan.GetProperty("error").ValueKind);
        Assert.Equal(original is not null, File.Exists(attempt.LanePlan));
        if (original is not null)
            Assert.Equal(original, File.ReadAllBytes(attempt.LanePlan));
        Assert.All(attempt.Payload, path => Assert.False(File.Exists(path), path));
    }

    [Xunit.Fact]
    public void StaleSummaryRecordsAddedTrxAndLogBeforeReduction()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        using var original = SeedSummary(attempt);
        var extraTrx = attempt.Prefix + ".extra.trx";
        var extraLog = attempt.Prefix + ".extra.log";
        WriteAged(extraTrx, TestRun("Extra"), 5);
        WriteAged(extraLog, "extra verbose log", 5);
        var extraLogLength = new FileInfo(extraLog).Length;
        Assert.False(original.RootElement.GetProperty("trx").TryGetProperty(Path.GetFileName(extraTrx), out _));

        Sweep(fixture, 4);

        using var refreshed = ReadSummary(attempt);
        Assert.Equal(2, refreshed.RootElement.GetProperty("trx").EnumerateObject().Count());
        Assert.Equal(1.5, TrxEntry(refreshed.RootElement, extraTrx)
            .GetProperty("executedSecondsByClass").GetProperty("Extra.Failures").GetDouble());
        Assert.Equal(extraLogLength, refreshed.RootElement.GetProperty("coveredFiles")
            .GetProperty(Path.GetFileName(extraLog)).GetInt64());
        Assert.All(attempt.Payload.Concat([extraTrx, extraLog]), path => Assert.False(File.Exists(path), path));
    }

    [Xunit.Fact]
    public void LateLogIsReclaimedUsingArchivedTrxEvidence()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);

        Sweep(fixture, 4);

        Assert.Empty(Directory.EnumerateFiles(attempt.Directory, "*.trx", SearchOption.AllDirectories));
        using var original = ReadSummary(attempt);
        var archivedTrx = original.RootElement.GetProperty("trx");
        Assert.Single(archivedTrx.EnumerateObject());
        var lateLog = attempt.Prefix + ".late.log";
        var logName = Path.GetFileName(lateLog);
        Assert.False(original.RootElement.GetProperty("coveredFiles").TryGetProperty(logName, out _));
        WriteAged(lateLog, "late verbose log", 5);
        var logLength = new FileInfo(lateLog).Length;

        var result = Sweep(fixture, 4);

        using var refreshed = ReadSummary(attempt);
        Assert.True(JsonElement.DeepEquals(archivedTrx, refreshed.RootElement.GetProperty("trx")));
        Assert.Equal(logLength, refreshed.RootElement.GetProperty("coveredFiles").GetProperty(logName).GetInt64());
        Assert.False(File.Exists(lateLog));
        Assert.Contains(result.Decisions, decision => decision.Path == lateLog &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.AttemptId == attempt.Id);
    }

    [Xunit.Fact]
    public void StaleSummaryWithUnreadableAddedTrxRetainsEveryArtifact()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        using var original = SeedSummary(attempt);
        var extraTrx = attempt.Prefix + ".extra.trx";
        WriteAged(extraTrx, "<broken", 5);
        var before = ReadFiles(Directory.GetFiles(attempt.Directory));

        var result = Sweep(fixture, 4);

        AssertFilesUnchanged(before);
        Assert.Contains(result.Decisions, decision => decision.Path == extraTrx &&
            decision.Reason == "finished-attempt-evidence-summary-failed");
    }

    [Xunit.Fact]
    public void LanePlanMismatchRefreshesSummaryBeforeReclamation()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        WriteLanePlan(attempt, "first");
        using var original = SeedSummary(attempt);
        Assert.Equal("first", ScheduledLane(original));
        WriteLanePlan(attempt, "second");

        Sweep(fixture, 4);

        using var refreshed = ReadSummary(attempt);
        Assert.Equal("second", ScheduledLane(refreshed));
        Assert.All(attempt.Payload, path => Assert.False(File.Exists(path), path));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void ReceiptWithoutFullTrxCannotAuthorizeReclamation(bool invalidSummary)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        File.Delete(attempt.Trx);
        var receipt = attempt.Trx + ".test-identities.json";
        WriteAged(receipt, """{"testIdentities":[{"name":"Example.Passes","outcome":"Passed"}]}""", 5);
        if (invalidSummary)
            WriteAged(attempt.Summary, """{"schemaVersion":2,"attemptId":"final"}""", 5);
        var before = ReadFiles(Directory.GetFiles(attempt.Directory));

        var result = Sweep(fixture, 4);

        AssertFilesUnchanged(before);
        Assert.Equal(invalidSummary, File.Exists(attempt.Summary));
        Assert.Equal(before.Values.Sum(bytes => bytes.LongLength),
            result.RetainedBytesByReason["finished-attempt-evidence-summary-failed"]);
    }

    [Xunit.Fact]
    public void FailedPublicationRetainsAllSourcesAndCleansTemporaryFile()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        Directory.CreateDirectory(attempt.Summary);
        var before = ReadFiles(Directory.GetFiles(attempt.Directory));

        var result = Sweep(fixture, 4);

        AssertFilesUnchanged(before);
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(attempt.Directory).Order());
        Assert.Equal(before.Values.Sum(bytes => bytes.LongLength),
            result.RetainedBytesByReason["finished-attempt-evidence-summary-failed"]);
    }

    [Xunit.Fact]
    public void UnsupportedSummaryIsRebuiltForTrxWithNoExecutedTests()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture, "final", 1, 5);
        WriteAged(attempt.Summary, """{"schemaVersion":2,"attemptId":"final"}""", 5);
        WriteAged(attempt.Trx, """<TestRun><ResultSummary><Counters total="0" executed="0" /></ResultSummary></TestRun>""", 5);

        var result = Sweep(fixture, 4);

        using var rebuilt = ReadSummary(attempt);
        Assert.Equal(1, rebuilt.RootElement.GetProperty("schemaVersion").GetInt32());
        var trx = TrxEntry(rebuilt.RootElement, attempt.Trx);
        Assert.Equal("0", trx.GetProperty("counters").GetProperty("executed").GetString());
        Assert.Empty(trx.GetProperty("executedSecondsByClass").EnumerateObject());
        Assert.All(attempt.Payload, path => Assert.False(File.Exists(path), path));
        Assert.Contains(result.Decisions, decision => decision.Path == attempt.Trx &&
            decision.Reason == "trx-reduced-to-finished-attempt-summary");
    }

    private static string? ScheduledLane(JsonDocument summary) =>
        summary.RootElement.GetProperty("lanePlan").GetProperty("scheduled")[0].GetString();

    private static JsonElement TrxEntry(JsonElement summary, string path) =>
        summary.GetProperty("trx").GetProperty(Path.GetFileName(path));

    private static JsonDocument ReadSummary(Attempt attempt) =>
        JsonDocument.Parse(File.ReadAllBytes(attempt.Summary));

    private static JsonDocument SeedSummary(Attempt attempt)
    {
        var coverage = FinishedAttemptEvidenceSummary.TryEnsure(attempt.Directory, attempt.Id, attempt.Payload, out var error);
        Assert.Null(error);
        Assert.NotNull(coverage);
        return ReadSummary(attempt);
    }

    private static StorageRetentionResult Sweep(RetentionReclaimFixture fixture, int days,
        GoalStatus status = GoalStatus.Completed) =>
        FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null,
            fixture.Goal(GoalId, status) with { TerminalAt = Now.AddDays(-days) });

    private static Attempt WriteAttempt(RetentionReclaimFixture fixture, string id, int ordinal, int days,
        string goalId = GoalId, bool failed = false)
    {
        var log = fixture.WriteFlatAttempt(goalId, id, ordinal, days, failed);
        var directory = Path.GetDirectoryName(log)!;
        var prefix = Path.Combine(directory, id);
        var trx = prefix + ".main.trx";
        WriteAged(trx, TestRun(), days);
        var verbose = fixture.WriteAgedFile(prefix + ".worker.jsonl", days);
        var keep = new[] { ".result.json", ".exit.txt", ".main.gate-heartbeat.json", ".main.launch-lock-summary.txt" }
            .Select(suffix => fixture.WriteAgedFile(prefix + suffix, days)).Append(prefix + ".attempt.json").ToArray();
        return new Attempt(id, directory, prefix, trx, [trx, log, verbose], keep);
    }

    private static AcceptanceGateLanePlan WriteLanePlan(Attempt attempt, string lane, bool selected = true)
    {
        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attempt.Id, [lane],
            [new("slow", "no impacted tests")])
        {
            SelectedExecution = selected ? AcceptanceSelectedExecutionRecord.Disabled with { FloorLanes = [lane] } : null
        };
        WriteAged(attempt.LanePlan, plan.ToJson(), 5);
        return plan;
    }

    private static void WriteAged(string path, string text, int days)
    {
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-days).UtcDateTime);
    }

    private static Dictionary<string, byte[]> ReadFiles(IEnumerable<string> paths) =>
        paths.ToDictionary(path => path, File.ReadAllBytes);

    private static void AssertFilesUnchanged(Dictionary<string, byte[]> before)
    {
        foreach (var (path, bytes) in before)
            Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private static string TestRun(string classPrefix = "Example") => $$"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <TestDefinitions>
            <UnitTest id="failed"><TestMethod className="{{classPrefix}}.Failures" /></UnitTest>
            <UnitTest id="passed"><TestMethod className="{{classPrefix}}.Passing" /></UnitTest>
          </TestDefinitions>
          <Results>
            <UnitTestResult testId="failed" executionId="1" testName="{{classPrefix}}.Failures.Fails" outcome="Failed" duration="00:00:01.5000000">
              <Output><ErrorInfo><Message>{{FailureMessage}}</Message><StackTrace>
            at {{classPrefix}}.Failures.Fails()
            at Runner.Run()
              </StackTrace></ErrorInfo></Output>
            </UnitTestResult>
            <UnitTestResult testId="passed" executionId="2" testName="{{classPrefix}}.Passing.Passes" outcome="Passed" duration="00:00:02.25" />
          </Results>
          <ResultSummary><Counters total="2" executed="2" passed="1" failed="1" timeout="0" /></ResultSummary>
        </TestRun>
        """;

    private sealed record Attempt(string Id, string Directory, string Prefix, string Trx, string[] Payload, string[] Keep)
    {
        internal string Summary => Prefix + ".finished-attempt-evidence-summary.json";
        internal string LanePlan => Prefix + ".lane-plan.json";

        internal Attempt InDirectory(string directory)
        {
            string Rebase(string path) => Path.Combine(directory, Path.GetFileName(path));
            return new(Id, directory, Rebase(Prefix), Rebase(Trx),
                Payload.Select(Rebase).ToArray(), Keep.Select(Rebase).ToArray());
        }
    }
}
