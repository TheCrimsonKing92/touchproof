using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
[Trait("Isolation", "ProcessSpawning")]
public sealed class FinishedAttemptSummaryReaderTests
{
    private const string AttemptId = "fixture-0-20261203121110123-00000000000000000000000000000001";
    private const string Check = "tests";
    private const string Fast = "fast";
    private const string Slow = "slow";
    private const string TestClass = "Example.ReaderTests";
    private const int DefaultLast = 10;
    private const ulong MaxTemporaryBytes = 50_000_000;
    private const string BudgetReceiptVariable = "FINISHED_ATTEMPT_SUMMARY_BUDGET_RECEIPT";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void CommittedLiveStoreFixtureCensusReachesADecisionForEveryPremiseCase()
    {
        using var fixture = new RetentionReclaimFixture();
        var census = CopyLiveFixture(fixture);
        var directory = Path.Combine(fixture.AttemptRoot(), census.GoalId);
        var baseAttempts = GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, census.DefaultLast, out _);
        Assert.Equal(DefaultLast, census.DefaultLast);
        Assert.Equal(census.Attempts.Select(attempt => attempt.Id), baseAttempts.Select(attempt => Path.GetFileName(attempt.Id)));

        var window = baseAttempts.Select(attempt => Path.GetFileName(attempt.Id)).ToArray();
        var inventory = Directory.GetFiles(directory).Select(path => Path.GetFileName(path)).ToArray();
        var expectedKinds = census.Files.Values.ToDictionary(record => record.Name, record => record.Kind);
        Assert.Equal(expectedKinds.Keys.Order(StringComparer.Ordinal), inventory.Order(StringComparer.Ordinal));
        Assert.All(inventory, name => Assert.Contains(window, id => name.StartsWith(id + ".", StringComparison.Ordinal)));
        Assert.Equal(census.RecordKinds, inventory.Select(RecordKind).Distinct().Order(StringComparer.Ordinal));
        Assert.All(inventory, name => Assert.Equal(expectedKinds[name], RecordKind(name)));

        MaterializeVariants(fixture, census);
        var stats = GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, census.DefaultLast, out var skipped);
        Assert.Equal(baseAttempts.Select(attempt => attempt.Id), stats.Select(attempt => attempt.Id));
        Assert.Equal(2, skipped); // The missing variant has neither a TRX nor a summary to discover.
        var receipts = ImpactReplayAttemptSource.Read(fixture.OrchestratorDirectory, since: null, skipped: []);
        Assert.Equal(5, receipts.Count);
        Assert.Equal(new[] { "malformed", "mismatched", "missing", "summary", "trx" },
            census.Attempts.Select(attempt => attempt.Decision).Concat(census.Variants.Select(variant => variant.Decision))
                .Order(StringComparer.Ordinal));

        foreach (var expected in census.Attempts)
        {
            var stored = Assert.Single(receipts, attempt => attempt.GoalDirectory == directory && attempt.AttemptId == expected.Id);
            var path = expected.Id + "." + expected.Lane + ".trx";
            var isTrx = expected.Decision == "trx";
            Assert.Equal(isTrx, File.Exists(Path.Combine(directory, path)));
            if (!isTrx)
                Assert.Contains(path, Assert.IsType<FinishedAttemptSummaryReader.AttemptView>(
                    FinishedAttemptSummaryReader.TryRead(directory, expected.Id)).Trx.Keys);

            var laneStats = GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, expected.Lane, census.DefaultLast, out _);
            var lane = Assert.Single(laneStats);
            Assert.Equal(expected.Id, Path.GetFileName(lane.Id));
            Assert.Equal(expected.Seconds, lane.Classes.Values.Sum(), precision: 6);
            var replay = ImpactReplayTrxEvidence.Read(stored, [new(expected.Lane, "")], [""], []);
            Assert.Equal("Passed", Assert.Single(replay.LaneOutcomes).Outcome);
            Assert.Empty(replay.Warnings);
        }

        var summary = Assert.Single(census.Attempts, attempt => attempt.Decision == "summary");
        foreach (var variant in census.Variants)
        {
            var variantDirectory = Path.Combine(fixture.AttemptRoot(), variant.Decision);
            var stored = Assert.Single(receipts, attempt => attempt.GoalDirectory == variantDirectory);
            Assert.Null(FinishedAttemptSummaryReader.TryRead(variantDirectory, stored.AttemptId));
            var replay = ImpactReplayTrxEvidence.Read(stored, [new(summary.Lane, "")], [""], []);
            Assert.Equal("Incomplete", Assert.Single(replay.LaneOutcomes).Outcome);
            Assert.Contains($"TRX Missing: {Path.Combine(variantDirectory, summary.Id + "." + summary.Lane + ".trx")}", replay.Warnings);
        }
    }

    [Fact]
    public async Task BothReadersOverCommittedFixtureStayWithinTimeAndTempBudgets()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows process write accounting.");
        if (Environment.GetEnvironmentVariable(BudgetReceiptVariable) is { } receipt)
        {
            WriteReaderBudgetReceipt(receipt);
            return;
        }

        using var fixture = new RetentionReclaimFixture();
        var receiptPath = Path.Combine(fixture.ExecutionDirectory, "reader-write-bytes.txt");
        var request = new WorkerProcessDirectRunRequest(
            InfrastructureTestSupport.ResolveDotnetHostPath(),
            [typeof(FinishedAttemptSummaryReaderTests).Assembly.Location, "--filter-method",
                $"*{nameof(FinishedAttemptSummaryReaderTests)}.{nameof(BothReadersOverCommittedFixtureStayWithinTimeAndTempBudgets)}*"],
            fixture.ExecutionDirectory, Timeout: TimeSpan.FromMinutes(2));
        var repository = VerifiedRepositoryRoot.Find();
        var child = await WorkerProcessRunner.RunBoundedDirectAsync(request, maximumCaptureBytes: 1_000_000,
            TestContext.Current.CancellationToken, TimeProvider.System, onLaunched: null, cleanedUp: null,
            configureStart: start =>
            {
                start.Environment.Clear();
                foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "SYSTEMROOT", "WINDIR" })
                {
                    if (Environment.GetEnvironmentVariable(name) is { } value)
                        start.Environment[name] = value;
                }
                start.Environment["TEMP"] = fixture.ExecutionDirectory;
                start.Environment["TMP"] = fixture.ExecutionDirectory;
                start.Environment[VerifiedRepositoryRoot.VariableName] = repository;
                start.Environment[BudgetReceiptVariable] = receiptPath;
            });
        Assert.True(child.ExitCode == 0 && File.Exists(receiptPath),
            child.StandardOutput + Environment.NewLine + child.StandardError);
        var writtenBytes = ulong.Parse(File.ReadAllText(receiptPath), CultureInfo.InvariantCulture);
        Assert.InRange(writtenBytes, 0UL, MaxTemporaryBytes);
    }

    private static void WriteReaderBudgetReceipt(string receiptPath)
    {
        using var fixture = new RetentionReclaimFixture();
        var census = CopyLiveFixture(fixture);
        MaterializeVariants(fixture, census);
        var lanes = census.Attempts.Select(attempt => new AcceptanceTestLane(attempt.Lane, "")).ToArray();
        var diagnostics = new List<ImpactReplayDiagnostic>();
        var sampler = new OwnerConsoleProcessIoSampler();
        ulong WriteBytes() => sampler.Sample()?.Write
            ?? throw new InvalidOperationException("Could not read Windows process write counters.");

        // Prove that the counter includes a write even when the file is gone by the second read.
        var probe = Path.Combine(fixture.ExecutionDirectory, "write-probe");
        var beforeProbe = WriteBytes();
        File.WriteAllBytes(probe, new byte[4096]);
        File.Delete(probe);
        var beforeReaders = WriteBytes();
        Assert.True(beforeReaders >= beforeProbe + 4096);

        // All bytes written by the isolated process bound its temporary writes, including deleted files.
        var stats = GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, census.DefaultLast, out _);
        var attempts = ImpactReplayAttemptSource.Read(fixture.OrchestratorDirectory, since: null, diagnostics);
        var replayLanes = attempts.Sum(attempt => ImpactReplayTrxEvidence.Read(attempt, lanes, [""], []).LaneOutcomes.Count);
        var writtenBytes = checked(WriteBytes() - beforeReaders);

        Assert.Empty(diagnostics);
        Assert.Equal(census.Attempts.Length, stats.Count);
        Assert.Equal(census.Attempts.Length + census.Variants.Length, attempts.Count);
        Assert.Equal(attempts.Count, replayLanes);
        File.WriteAllText(receiptPath, writtenBytes.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void GateStatsReadsSummaryOnlyAttemptLikeItsTrx()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        var before = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out _));
        Assert.Equal(AttemptId, Path.GetFileName(before.Id));
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 12, 11, 10, 123, TimeSpan.Zero), before.RecordedAt);
        Assert.Equal(5, Assert.Single(before.Classes).Value);

        Reduce(attempt);
        RemoveTrx(attempt);

        var after = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var skipped));
        Assert.Equal(0, skipped);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.RecordedAt, after.RecordedAt);
        Assert.Equal(before.Classes.ToArray(), after.Classes.ToArray());
        var filtered = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, "TESTS-FAST", 1, out _));
        Assert.Equal(2, filtered.Classes[TestClass]);
    }

    [Theory]
    [InlineData("NotExecuted", 0, 0)]
    [InlineData("Passed", null, 1)]
    public void GateStatsCountsUnavailableSummaryDurationsAsSkipped(string outcome, int? seconds, int expectedSkipped)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        WriteTrx(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]), outcome, seconds);
        Reduce(attempt);
        RemoveTrx(attempt);

        var stats = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var skipped));
        Assert.Equal(expectedSkipped, skipped);
        Assert.Equal(3, stats.Classes[TestClass]);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Timeout")]
    public void ImpactReplayReadsRemovedFailingTrxFromSummary(string outcome)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        var failingTrx = Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]);
        WriteTrx(failingTrx, outcome, 2);
        var lanes = new AcceptanceTestLane[] { new(Fast, ""), new(Slow, "") };
        var classes = new AcceptanceTestClassDescriptor[] { new(TestClass, null) };
        var before = ImpactReplayTrxEvidence.Read(attempt, lanes, [Check], classes);
        Assert.Equal((Fast, "Failed"), (before.LaneOutcomes[0].Lane, before.LaneOutcomes[0].Outcome));
        Assert.Equal(TestClass, Assert.Single(before.Failures).ClassName);
        Assert.Empty(before.Warnings);

        Reduce(attempt);
        // Keep the other lane's TRX to exercise fallback per stored path.
        File.Delete(failingTrx);
        var after = ImpactReplayTrxEvidence.Read(attempt, lanes, [Check], classes);

        Assert.Equal(before.LaneOutcomes.Select(lane => (lane.Lane, lane.Outcome)),
            after.LaneOutcomes.Select(lane => (lane.Lane, lane.Outcome)));
        Assert.Empty(after.UnresolvedFailures);
        Assert.Equal(before.Failures.ToArray(), after.Failures.ToArray());
        Assert.Equal(before.FailingIdentities[(TestClass, Fast)].ToArray(), after.FailingIdentities[(TestClass, Fast)].ToArray());
        Assert.Empty(after.Warnings);
    }

    [Fact]
    public void LegacySummariesKeepCounterWarningsAndTotals()
    {
        using var fixture = new RetentionReclaimFixture();
        var census = CopyLiveFixture(fixture);
        var saved = Assert.Single(census.Attempts, item => item.Decision == "summary");
        AssertLegacy(Path.Combine(fixture.AttemptRoot(), census.GoalId), saved.Id);
        var lane = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, saved.Lane, DefaultLast, out _));
        Assert.Equal(saved.Seconds, lane.Classes.Values.Sum(), precision: 6);

        using var synthetic = new RetentionReclaimFixture();
        var attempt = WriteAttempt(synthetic);
        var failingTrx = Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]);
        WriteTrx(failingTrx, "Timeout", 2);
        WriteTrx(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[1]), "NotExecuted", 0);
        Reduce(attempt);
        RemoveTrx(attempt);
        var path = SummaryPath(attempt.GoalDirectory, AttemptId);
        var summary = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var pair in summary["trx"]!.AsObject())
        {
            var entry = pair.Value!.AsObject();
            entry.Remove("fatalTestIdentities");
            entry.Remove("skippedOnlyClasses");
            entry["failures"] = new JsonArray();
        }
        File.WriteAllText(path, summary.ToJsonString());
        AssertLegacy(attempt.GoalDirectory, AttemptId);
        var replay = ImpactReplayTrxEvidence.Read(attempt, [new(Fast, "")], [Check], []);
        Assert.Equal("Failed", Assert.Single(replay.LaneOutcomes).Outcome);
        Assert.Empty(replay.Failures);
        Assert.Empty(replay.FailingIdentities);
        Assert.Equal($"Finished-attempt summary reports a fatal outcome without test identities: {failingTrx}",
            Assert.Single(replay.Warnings));
        var stats = Assert.Single(GateStatsReader.ReadGateAttempts(synthetic.OrchestratorDirectory, null, DefaultLast, out var skipped));
        Assert.Equal(1, skipped);
        Assert.Equal(2, Assert.Single(stats.Classes).Value);

        static void AssertLegacy(string directory, string id)
        {
            var view = Assert.IsType<FinishedAttemptSummaryReader.AttemptView>(FinishedAttemptSummaryReader.TryRead(directory, id));
            Assert.All(view.Trx.Values, entry =>
            {
                Assert.Null(entry.FatalTestIdentities);
                Assert.Null(entry.SkippedOnlyClasses);
            });
        }
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Error")]
    [InlineData("Timeout")]
    [InlineData("Aborted")]
    [InlineData("NotRunnable")]
    public void FatalReplaySurvivesReclamation(string outcome)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        WriteTrx(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]), outcome, 2);
        AcceptanceTestLane[] lanes = [new(Fast, ""), new(Slow, "")];
        AcceptanceTestClassDescriptor[] classes = [new(TestClass, null)];
        var before = ImpactReplayTrxEvidence.Read(attempt, lanes, [Check], classes);
        Assert.Equal("Failed", before.LaneOutcomes[0].Outcome);
        Assert.Equal(TestClass, Assert.Single(before.Failures).ClassName);
        Assert.Single(before.FailingIdentities[(TestClass, Fast)]);

        Reduce(attempt);
        RemoveTrx(attempt);
        var after = ImpactReplayTrxEvidence.Read(attempt, lanes, [Check], classes);
        Assert.Equal(before.LaneOutcomes.Select(l => (l.Lane, l.Outcome)), after.LaneOutcomes.Select(l => (l.Lane, l.Outcome)));
        Assert.Equal(before.Failures.ToArray(), after.Failures.ToArray());
        Assert.Equal(before.FailingIdentities.Keys.ToArray(), after.FailingIdentities.Keys.ToArray());
        Assert.Equal(before.FailingIdentities[(TestClass, Fast)].ToArray(), after.FailingIdentities[(TestClass, Fast)].ToArray());
        Assert.Equal(before.UnresolvedFailures.ToArray(), after.UnresolvedFailures.ToArray());
        Assert.Equal(before.Warnings.ToArray(), after.Warnings.ToArray());
    }

    [Fact]
    public void SkippedOnlyClassDoesNotHideMissingExecutedDuration()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        File.WriteAllText(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]), """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="Example.Executed.Pass" outcome="Passed" />
                <UnitTestResult testName="Example.Other.Skip" outcome="NotExecuted" duration="00:00:00" />
              </Results>
              <ResultSummary><Counters total="2" executed="1" passed="1" notExecuted="1" /></ResultSummary>
            </TestRun>
            """);
        GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var before);
        Assert.Equal(1, before);

        Reduce(attempt);
        RemoveTrx(attempt);
        var attemptStats = Assert.Single(GateStatsReader.ReadGateAttempts(
            fixture.OrchestratorDirectory, null, DefaultLast, out var after));
        Assert.Equal(1, after);
        Assert.Equal(0, attemptStats.Classes["Example.Other"]);
    }

    [Theory]
    [InlineData("Skipped")]
    [InlineData("NotExecuted")]
    public void SkippedOnlyClassSurvivesReclamation(string outcome)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        const string skippedClass = "Example.SkippedTests";
        WriteTrx(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]), outcome, 0, skippedClass);
        var before = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var priorSkipped));
        Assert.Equal(0, priorSkipped);
        Assert.Equal(0, before.Classes[skippedClass]);
        Assert.Equal(3, before.Classes[TestClass]);

        Reduce(attempt);
        RemoveTrx(attempt);
        var view = Assert.IsType<FinishedAttemptSummaryReader.AttemptView>(
            FinishedAttemptSummaryReader.TryRead(attempt.GoalDirectory, AttemptId));
        Assert.All(view.Trx.Values, entry =>
        {
            Assert.NotNull(entry.FatalTestIdentities);
            Assert.Empty(entry.FatalTestIdentities);
        });
        var slow = view.Trx[attempt.TestResultPaths[1]];
        Assert.NotNull(slow.SkippedOnlyClasses);
        Assert.Empty(slow.SkippedOnlyClasses);
        var after = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var skipped));
        Assert.Equal(priorSkipped, skipped);
        Assert.Equal(before.Classes.OrderBy(pair => pair.Key), after.Classes.OrderBy(pair => pair.Key));
    }

    [Theory]
    [InlineData("missing", 0)]
    [InlineData("malformed", 1)]
    [InlineData("mismatched", 1)]
    public void MissingMalformedOrMismatchedSummaryYieldsNoView(string decision, int expectedSkipped)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        Reduce(attempt);
        RemoveTrx(attempt);
        Assert.NotNull(FinishedAttemptSummaryReader.TryRead(attempt.GoalDirectory, AttemptId));

        EditSummary(SummaryPath(attempt.GoalDirectory, AttemptId), decision, "other-attempt");

        Assert.Null(FinishedAttemptSummaryReader.TryRead(attempt.GoalDirectory, AttemptId));
        Assert.Empty(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var skipped));
        Assert.Equal(expectedSkipped, skipped);
        var replay = ImpactReplayTrxEvidence.Read(attempt, [new(Fast, "")], [Check], []);
        Assert.Equal("Incomplete", Assert.Single(replay.LaneOutcomes).Outcome);
        Assert.Contains($"TRX Missing: {Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0])}", replay.Warnings);
    }

    [Fact]
    public void PresentTrxWinsOverDisagreeingSummary()
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        Reduce(attempt);
        var path = Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]);
        var view = Assert.IsType<FinishedAttemptSummaryReader.AttemptView>(
            FinishedAttemptSummaryReader.TryRead(attempt.GoalDirectory, AttemptId));
        Assert.Equal(2, view.Trx[attempt.TestResultPaths[0]].ExecutedSecondsByClass[TestClass]);
        Assert.Single(view.Trx[attempt.TestResultPaths[0]].FailingTests);
        WriteTrx(path, "Passed", 9);

        var stats = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, "tests-fast", 1, out _));
        Assert.Equal(9, stats.Classes[TestClass]);
        var replay = ImpactReplayTrxEvidence.Read(attempt, [new(Fast, "")], [Check], []);
        Assert.Equal("Passed", Assert.Single(replay.LaneOutcomes).Outcome);
        Assert.Empty(replay.Failures);
        Assert.Empty(replay.Warnings);

        File.WriteAllText(path, "<TestRun>");
        replay = ImpactReplayTrxEvidence.Read(attempt, [new(Fast, "")], [Check], []);
        Assert.Equal("Incomplete", Assert.Single(replay.LaneOutcomes).Outcome);
        Assert.Contains($"TRX Unparseable: {path}", replay.Warnings);

        File.Delete(path);
        Assert.Empty(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, "tests-fast", 1, out _));
    }

    [Theory]
    [InlineData("complete", 5d, true)]
    [InlineData("incomplete", 5d, false)]
    [InlineData("unattributed", 9d, true)]
    public void DurationReaderRecoversRemovedTrxFromSummary(string scenario, double expectedSeconds, bool complete)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        var paths = attempt.TestResultPaths.Select(path => Path.Combine(attempt.GoalDirectory, path)).ToArray();
        if (scenario != "complete")
        {
            var document = XDocument.Load(paths[1]);
            var root = document.Root!;
            var ns = root.Name.Namespace;
            var unattributed = scenario == "unattributed";
            root.Element(ns + "Results")!.Add(new XElement(ns + "UnitTestResult",
                new XAttribute("testName", unattributed ? "Unknown" : TestClass + ".AnotherTest"),
                new XAttribute("outcome", "Passed"), new XAttribute("duration", unattributed ? "00:00:04" : "")));
            var counters = root.Element(ns + "ResultSummary")!.Element(ns + "Counters")!;
            counters.SetAttributeValue("total", 2);
            counters.SetAttributeValue("executed", 2);
            counters.SetAttributeValue("passed", 2);
            document.Save(paths[1]);
        }

        var before = paths.Select(path => ImpactReplayTrxDurations.Read(path, [])).ToArray();
        Assert.Equal(expectedSeconds, before.Sum(read => read.Results.Sum(row => row.Seconds ?? 0)));
        Assert.Equal(complete, before.All(read => read.Complete));
        Reduce(attempt);
        RemoveTrx(attempt);

        var summary = new ImpactReplaySummaryDurations(attempt.GoalDirectory, attempt.AttemptId);
        var evidence = ImpactReplayTrxEvidence.Read(attempt, [new(Fast, ""), new(Slow, "")], [Check], [], summary: summary);
        Assert.Contains(evidence.LaneOutcomes, lane => lane.Lane == Fast && lane.Outcome == "Failed");
        // Duration recovery must use the view already loaded by the outcome reader.
        File.Delete(SummaryPath(attempt.GoalDirectory, attempt.AttemptId));
        for (var i = 0; i < paths.Length; i++)
        {
            Assert.False(File.Exists(paths[i]));
            var after = ImpactReplayTrxDurations.Read(paths[i], [], summary);
            Assert.Equal(before[i].Complete, after.Complete);
            Assert.Equal(before[i].Results.Sum(row => row.Seconds ?? 0), after.Results.Sum(row => row.Seconds ?? 0));
            var expectedByClass = before[i].Results.Where(row => row.Seconds.HasValue).GroupBy(row => row.ClassName)
                .Select(group => (ClassName: group.Key, Seconds: group.Sum(row => row.Seconds)))
                .OrderBy(row => row.ClassName, StringComparer.Ordinal).ToArray();
            Assert.Equal(expectedByClass, after.Results.OrderBy(row => row.ClassName, StringComparer.Ordinal).ToArray());
        }
    }

    [Fact]
    public void ImpactReplayRecordFromSummaryMatchesFullTrxRecord()
    {
        using var fixture = new RetentionReclaimFixture();
        try
        {
            var stored = WriteReplayAttempt(fixture);
            var before = Replay();
            Assert.True(before.DurationCoverageComplete);
            Assert.True(before.ObservedInfrastructureSeconds > 0);
            Assert.True(before.NamedLaneObservedSecondsSaved > 0);
            Assert.True(before.PoolSecondsSaved > 0);
            Assert.NotEmpty(before.BalancedClasses!);
            Assert.NotNull(before.ClassLevelSecondsSaved);

            Reduce(stored);
            RemoveTrx(stored);
            Assert.All(stored.TestResultPaths, path => Assert.False(File.Exists(Path.Combine(stored.GoalDirectory, path))));
            var after = Replay();

            Assert.Equal(before.ObservedInfrastructureSeconds, after.ObservedInfrastructureSeconds);
            Assert.Equal(before.NamedLaneObservedSecondsSaved, after.NamedLaneObservedSecondsSaved);
            Assert.Equal(before.PoolSecondsSaved, after.PoolSecondsSaved);
            Assert.Equal(before.BalancedClasses!.ToArray(), after.BalancedClasses!.ToArray());
            Assert.Equal(before.DurationCoverageComplete, after.DurationCoverageComplete);
            Assert.Equal(before.ClassLevelSecondsSaved, after.ClassLevelSecondsSaved);
            Assert.Equal(before.ClassLevelNonFloorTestSeconds, after.ClassLevelNonFloorTestSeconds);
            Assert.Equal(before.ClassLevelUnavailableReason, after.ClassLevelUnavailableReason);
            Assert.DoesNotContain(after.EvidenceWarnings, warning => warning.StartsWith("TRX Missing:", StringComparison.Ordinal));
        }
        finally
        {
            // FixtureRepositoryWriter marks loose Git objects read-only.
            SharedTestSupport.RemoveTempDirectory(Path.Combine(fixture.ExecutionDirectory, ".git"));
        }

        ImpactReplayAttemptRecord Replay()
        {
            var report = ImpactReplay.Read(fixture.ExecutionDirectory, fixture.OrchestratorDirectory,
                floor: [], tempCheckoutParent: Path.Combine(fixture.ExecutionDirectory, "checkouts"));
            Assert.Empty(report.SkippedInputs);
            Assert.Empty(report.UnreplayableAttempts);
            Assert.Empty(report.CleanupErrors);
            return Assert.Single(report.Attempts);
        }
    }

    [Theory]
    [InlineData("no-summary")]
    [InlineData("path-not-in-summary")]
    [InlineData("outside-goal")]
    public void DurationReaderLeavesUnrecoverableMissingTrxEmptyAndIncomplete(string scenario)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        var covered = attempt with { TestResultPaths = [attempt.TestResultPaths[1]] };
        if (scenario == "path-not-in-summary") Reduce(covered);

        File.Delete(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]));
        var relativePath = scenario == "outside-goal"
            ? Path.Combine("..", "elsewhere", attempt.TestResultPaths[0]) : attempt.TestResultPaths[0];
        var path = Path.GetFullPath(relativePath, attempt.GoalDirectory);
        var summary = new ImpactReplaySummaryDurations(attempt.GoalDirectory, attempt.AttemptId);

        var missing = ImpactReplayTrxDurations.Read(path, [], summary);
        Assert.Empty(missing.Results);
        Assert.False(missing.Complete);
        var replay = ImpactReplayTrxEvidence.Read(attempt with { TestResultPaths = [relativePath] }, [new(Fast, "")], [Check], []);
        Assert.Equal("Incomplete", Assert.Single(replay.LaneOutcomes).Outcome);
        Assert.Contains($"TRX Missing: {path}", replay.Warnings);

        if (scenario != "path-not-in-summary") Reduce(covered);
        RemoveTrx(covered);
        var coveredPath = Path.Combine(covered.GoalDirectory, covered.TestResultPaths[0]);
        if (scenario == "no-summary")
        {
            var cachedMiss = ImpactReplayTrxDurations.Read(coveredPath, [], summary);
            Assert.Empty(cachedMiss.Results);
            Assert.False(cachedMiss.Complete);
            summary = new(attempt.GoalDirectory, attempt.AttemptId);
        }

        // The outside path must leave the lazy lookup untouched for this eligible path.
        var recovered = ImpactReplayTrxDurations.Read(coveredPath, [], summary);
        Assert.Equal((TestClass, 3d), Assert.Single(recovered.Results));
        Assert.True(recovered.Complete);
    }

    private static ImpactReplayStoredAttempt WriteAttempt(RetentionReclaimFixture fixture)
    {
        var directory = Path.Combine(fixture.AttemptRoot(), RetentionReclaimFixture.CompletedId);
        Directory.CreateDirectory(directory);
        string[] paths = [$"{AttemptId}.{Check}-{Fast}.trx", $"{AttemptId}.{Check}-{Slow}.trx"];
        WriteTrx(Path.Combine(directory, paths[0]), "Failed", 2);
        WriteTrx(Path.Combine(directory, paths[1]), "Passed", 3);
        return new(AttemptId, RetentionReclaimFixture.CompletedId, RetentionReclaimFixture.Now,
            new string('a', 40), new string('b', 40), directory, paths, []);
    }

    private static ImpactReplayStoredAttempt WriteReplayAttempt(RetentionReclaimFixture fixture)
    {
        const string testProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
        var files = new Dictionary<string, string>
        {
            ["src/Sample/Sample.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />",
            ["src/Sample/Alpha.cs"] = "namespace Sample; public class Alpha { public int Value => 1; }",
            ["src/Sample/Beta.cs"] = "namespace Sample; public class Beta { }",
            [testProject + "/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><ProjectReference Include="../../src/Sample/Sample.csproj" /></ItemGroup>
                </Project>
                """,
            ["config/acceptance-manifest.json"] = """
                {
                  "version": 1,
                  "engine": {
                    "laneTestSourceRoots": ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests"],
                    "infrastructureTestLanes": [
                      { "name": "Alpha lane", "filter": "FullyQualifiedName~SampleTests.AlphaTests", "estimatedSerialSeconds": 1 },
                      { "name": "Beta lane", "filter": "FullyQualifiedName~SampleTests.BetaTests", "estimatedSerialSeconds": 2 },
                      { "name": "Pool remainder", "filter": "FullyQualifiedName~Pool", "estimatedSerialSeconds": 1 }
                    ],
                    "balancedLanePool": { "laneCount": 2, "poolEligibleLaneNames": ["Pool remainder"] }
                  },
                  "checks": [{ "name": "Infrastructure tests", "type": "dotnet-test",
                    "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" }]
                }
                """
        };
        var executions = new[]
        {
            (LaneSlug: "alpha-lane", ClassName: "AlphaTests", Subject: "Alpha", Seconds: 1),
            (LaneSlug: "beta-lane", ClassName: "BetaTests", Subject: "Beta", Seconds: 2),
            (LaneSlug: "balanced-1", ClassName: "PoolAlphaTests", Subject: "Alpha", Seconds: 4),
            (LaneSlug: "balanced-2", ClassName: "PoolBetaTests", Subject: "Beta", Seconds: 8)
        };
        foreach (var execution in executions)
        {
            files[$"{testProject}/{execution.ClassName}.cs"] = $$"""
                namespace SampleTests;
                public class {{execution.ClassName}} { [Xunit.Fact] public void Works() { var subject = new Sample.{{execution.Subject}}(); } }
                """;
        }

        var repository = new FixtureRepositoryWriter(fixture.ExecutionDirectory);
        repository.Initialize();
        var identity = new FixtureRepositoryWriter.Identity("Replay fixture", "replay@example.invalid", RetentionReclaimFixture.Now);
        var snapshot = files.ToDictionary(file => file.Key, file => Encoding.UTF8.GetBytes(file.Value));
        var mainHeadSha = repository.WriteSnapshot(snapshot, [], "Initial sources", identity);
        snapshot["src/Sample/Alpha.cs"] = Encoding.UTF8.GetBytes("namespace Sample; public class Alpha { public int Value => 2; }");
        var branchHeadSha = repository.WriteSnapshot(snapshot, [mainHeadSha], "Change Alpha", identity);
        repository.SelectTip("main", branchHeadSha);

        const string goalId = RetentionReclaimFixture.CompletedId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        Directory.CreateDirectory(directory);
        var paths = new List<string>();
        foreach (var execution in executions)
        {
            var path = $"{AttemptId}.infrastructure-tests-{execution.LaneSlug}.trx";
            paths.Add(path);
            WriteTrx(Path.Combine(directory, path), "Passed", execution.Seconds, "SampleTests." + execution.ClassName);
        }
        var startedAt = RetentionReclaimFixture.Now;
        File.WriteAllText(Path.Combine(directory, AttemptId + ".attempt.json"), JsonSerializer.Serialize(new
        {
            attemptId = AttemptId, goalId, kind = "gate", startedAt, branchHeadSha, mainHeadSha, testResultPaths = paths
        }));
        File.WriteAllText(Path.Combine(directory, AttemptId + ".result.json"), JsonSerializer.Serialize(new
        {
            kind = "completed", branchHeadSha, mainHeadSha
        }));
        return new(AttemptId, goalId, startedAt, mainHeadSha, branchHeadSha, directory, paths, []);
    }

    private static void WriteTrx(string path, string outcome, int? seconds, string className = TestClass)
    {
        var executed = outcome is "NotExecuted" or "Skipped" ? 0 : 1;
        var passed = outcome == "Passed" ? 1 : 0;
        var failed = outcome == "Failed" ? 1 : 0;
        var timeout = outcome == "Timeout" ? 1 : 0;
        var duration = seconds is { } value ? TimeSpan.FromSeconds(value).ToString("c", CultureInfo.InvariantCulture) : "";
        File.WriteAllText(path, $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="{className}.Read(value.with.dot)" outcome="{outcome}" duration="{duration}" />
              </Results>
              <ResultSummary><Counters total="1" executed="{executed}" passed="{passed}" failed="{failed}" timeout="{timeout}" /></ResultSummary>
            </TestRun>
            """);
    }

    private static void Reduce(ImpactReplayStoredAttempt attempt)
    {
        var paths = attempt.TestResultPaths.Select(path => Path.Combine(attempt.GoalDirectory, path));
        Assert.NotNull(FinishedAttemptEvidenceSummary.TryEnsure(attempt.GoalDirectory, attempt.AttemptId, paths, out var error));
        Assert.Null(error);
    }

    private static void RemoveTrx(ImpactReplayStoredAttempt attempt)
    {
        foreach (var path in attempt.TestResultPaths)
            File.Delete(Path.Combine(attempt.GoalDirectory, path));
    }

    private static FixtureCensus CopyLiveFixture(RetentionReclaimFixture fixture)
    {
        var source = Path.Combine(VerifiedRepositoryRoot.Find(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "StorageRetention", "Fixtures", "finished-attempt-live-store");
        var census = JsonSerializer.Deserialize<FixtureCensus>(File.ReadAllText(Path.Combine(source, "census.json")), Json)!;
        var goal = Path.Combine(fixture.AttemptRoot(), census.GoalId);
        Directory.CreateDirectory(goal);
        var storedNames = Directory.EnumerateFiles(source).Select(Path.GetFileName)
            .Where(name => name is not (".gitattributes" or ".gitignore" or "census.json"));
        Assert.Equal(census.Files.Keys.Order(StringComparer.Ordinal), storedNames.Order(StringComparer.Ordinal));
        foreach (var (storedName, record) in census.Files)
            File.Copy(Path.Combine(source, storedName), Path.Combine(goal, record.Name));
        return census;
    }

    private static void MaterializeVariants(RetentionReclaimFixture fixture, FixtureCensus census)
    {
        var summary = census.Attempts.Single(attempt => attempt.Decision == "summary");
        var trx = census.Attempts.Single(attempt => attempt.Decision == "trx");
        var original = Path.Combine(fixture.AttemptRoot(), census.GoalId);
        foreach (var variant in census.Variants)
        {
            var directory = Path.Combine(fixture.AttemptRoot(), variant.Decision);
            Directory.CreateDirectory(directory);
            foreach (var path in Directory.EnumerateFiles(original, summary.Id + ".*"))
                File.Copy(path, Path.Combine(directory, Path.GetFileName(path)));
            EditSummary(SummaryPath(directory, summary.Id), variant.Decision, trx.Id);
        }
    }

    private static string SummaryPath(string goal, string id) =>
        Path.Combine(goal, id + FinishedAttemptEvidenceSummary.ArtifactSuffix);

    private static void EditSummary(string path, string decision, string otherId)
    {
        switch (decision)
        {
            case "missing":
                File.Delete(path);
                break;
            case "malformed":
                File.WriteAllText(path, "{");
                break;
            case "mismatched":
                var summary = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                summary["attemptId"] = otherId;
                File.WriteAllText(path, summary.ToJsonString());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(decision), decision, "Unknown fixture decision.");
        }
    }

    private static string RecordKind(string name)
    {
        var suffix = name[(name.IndexOf('.') + 1)..];
        foreach (var kind in new[] { "trx.test-identities.json", "gate-heartbeat.json", "launch-lock-summary.txt", "slot-timing.jsonl", "trx" })
            if (suffix.EndsWith("." + kind, StringComparison.Ordinal)) return kind;
        return suffix;
    }

    private sealed record FixtureCensus(string GoalId, int DefaultLast, string[] RecordKinds,
        Dictionary<string, FixtureRecord> Files, FixtureAttempt[] Attempts, FixtureVariant[] Variants);
    private sealed record FixtureRecord(string Name, string Kind);
    private sealed record FixtureAttempt(string Id, string Decision, string Lane, double Seconds);
    private sealed record FixtureVariant(string Decision);
}
