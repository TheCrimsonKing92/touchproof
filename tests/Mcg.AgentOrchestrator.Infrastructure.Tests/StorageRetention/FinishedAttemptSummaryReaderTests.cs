using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    [InlineData("NotExecuted", 0)]
    [InlineData("Passed", null)]
    public void GateStatsCountsUnavailableSummaryDurationsAsSkipped(string outcome, int? seconds)
    {
        using var fixture = new RetentionReclaimFixture();
        var attempt = WriteAttempt(fixture);
        WriteTrx(Path.Combine(attempt.GoalDirectory, attempt.TestResultPaths[0]), outcome, seconds);
        Reduce(attempt);
        RemoveTrx(attempt);

        var stats = Assert.Single(GateStatsReader.ReadGateAttempts(fixture.OrchestratorDirectory, null, DefaultLast, out var skipped));
        Assert.Equal(1, skipped);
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
        if (outcome == "Failed")
        {
            Assert.Equal(before.Failures.ToArray(), after.Failures.ToArray());
            Assert.Equal(before.FailingIdentities[(TestClass, Fast)].ToArray(), after.FailingIdentities[(TestClass, Fast)].ToArray());
            Assert.Empty(after.Warnings);
        }
        else
        {
            Assert.Empty(after.Failures);
            Assert.Empty(after.FailingIdentities);
            Assert.Equal($"Finished-attempt summary reports a fatal outcome without test identities: {failingTrx}",
                Assert.Single(after.Warnings));
        }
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

    private static void WriteTrx(string path, string outcome, int? seconds)
    {
        var executed = outcome == "NotExecuted" ? 0 : 1;
        var passed = outcome == "Passed" ? 1 : 0;
        var failed = outcome == "Failed" ? 1 : 0;
        var timeout = outcome == "Timeout" ? 1 : 0;
        var duration = seconds is { } value ? TimeSpan.FromSeconds(value).ToString("c", CultureInfo.InvariantCulture) : "";
        File.WriteAllText(path, $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="{TestClass}.Read(value.with.dot)" outcome="{outcome}" duration="{duration}" />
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
