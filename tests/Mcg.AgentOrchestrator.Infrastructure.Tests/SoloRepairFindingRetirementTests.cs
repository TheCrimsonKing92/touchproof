using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static SoloRepairWorkflowTests;

public sealed class SoloRepairFindingRetirementTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterGateRetiresOlderFindingWithoutStartingACheck(bool compressOriginalAttempt)
    {
        using var scenario = new Scenario();
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        if (compressOriginalAttempt) scenario.CompressJournal();
        scenario.RecordGate("first-passing");
        scenario.RecordGate("latest-passing");
        scenario.RecordGate("later-unrelated", testName: "Fails(value: 2)");

        Assert.Null(scenario.Advance());

        Assert.Empty(scenario.Launches);
        Assert.Empty(scenario.Store.ReadFindings(scenario.Goal.Id.Value));
        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var retired = Assert.Single(reopened.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal("latest-passing", retired.SupersedingAttempt);
    }

    [Fact]
    public void ChecksOnlyCurrentFindingAmongThreeSupersededCandidates()
    {
        using var scenario = new Scenario();
        var older = new[] { scenario.OlderFinding('1'), scenario.OlderFinding('2'), scenario.OlderFinding('3') };
        var current = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain([.. older, current]);
        scenario.RecordGate("later-gate");

        scenario.Advance();

        Assert.Equal(current.Key, Assert.Single(scenario.Launches).Finding.Key);
        Assert.Equal(current.Key, Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value)).Key);
        var retired = scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value);
        Assert.Equal(older.Select(finding => finding.Key).Order(), retired.Select(item => item.Finding.Key).Order());
        Assert.All(retired, item => Assert.Equal("later-gate", item.SupersedingAttempt));
    }

    [Theory]
    [InlineData("different identity")]
    [InlineData("failed result")]
    [InlineData("failed gate")]
    [InlineData("missing file")]
    [InlineData("earlier gate")]
    [InlineData("unlinked outcome")]
    [InlineData("different gate commit")]
    [InlineData("missing gate commit")]
    public void ChecksOlderFindingWithoutSupersedingEvidence(string missingEvidence)
    {
        using var scenario = new Scenario();
        if (missingEvidence == "earlier gate") scenario.RecordGate("earlier");
        var older = scenario.OlderFinding('1');
        scenario.Retain(older);
        if (missingEvidence != "earlier gate")
            scenario.RecordGate("later", testName: missingEvidence == "different identity" ? "Fails(value: 2)" : "Fails(value: 1)",
                testOutcome: missingEvidence == "failed result" ? "Failed" : "Passed", writeTrx: missingEvidence != "missing file",
                gatePassed: missingEvidence != "failed gate", unrelatedOutcome: missingEvidence == "unlinked outcome",
                verifyingCommit: missingEvidence == "different gate commit" ? scenario.Main : null,
                recordVerifyingCommit: missingEvidence != "missing gate commit");

        scenario.Advance();

        Assert.Equal(older.Key, Assert.Single(scenario.Launches).Finding.Key);
        Assert.Equal(older.Key, Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepsExactReplacementForActiveCheckOnlyFinding(bool addedAfterDecision)
    {
        using var scenario = new Scenario();
        var witness = scenario.OlderFinding('1');
        var placeholder = witness with { Identity = "", Request = null };
        scenario.Retain(witness);
        if (!addedAfterDecision) scenario.Retain(placeholder);
        scenario.RecordGate("later");
        var reads = 0;

        scenario.Advance(() =>
        {
            if (++reads == 2 && addedAfterDecision) scenario.Retain(placeholder);
            return scenario.Pair;
        });

        Assert.Equal(witness.Key, Assert.Single(scenario.Launches).Finding.Key);
        Assert.Equal(2, scenario.Store.ReadFindings(scenario.Goal.Id.Value).Count);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepsFindingWhenCandidateIsUnavailableOrMovesBeforeWrite(bool moves)
    {
        using var scenario = new Scenario();
        var older = scenario.Finding(scenario.Main, "older");
        scenario.Retain(older);
        scenario.RecordGate("later");
        var reads = 0;

        scenario.Advance(() => moves ? (++reads == 1 ? scenario.Pair : new(scenario.Main, scenario.Main)) : null);

        Assert.Equal(older.Key, Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

    [Fact]
    public void LegacyStoreKeepsFirstWitnessAcrossReopenAndRetain()
    {
        using var scenario = new Scenario();
        var legacy = Path.Combine(scenario.Root, "legacy.db");
        var finding = scenario.Finding(scenario.Main, "original");
        var goal = scenario.Goal.Id.Value;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacy, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE solo_repair_finding (goal TEXT NOT NULL, identity_key TEXT NOT NULL, rank INTEGER NOT NULL,
                    finding TEXT NOT NULL, PRIMARY KEY (goal, identity_key));
                INSERT INTO solo_repair_finding VALUES ($goal, $key, 1, $finding);
                """;
            command.Parameters.AddWithValue("$goal", goal);
            command.Parameters.AddWithValue("$key", finding.Key);
            command.Parameters.AddWithValue("$finding", JsonSerializer.Serialize(finding));
            command.ExecuteNonQuery();
        }

        var store = new SoloBaselineRepairStore(legacy);
        Assert.Equal(finding.Key, Assert.Single(store.ReadFindings(goal)).Key);
        Assert.False(store.Retire("unknown-goal", finding, "unrelated"));
        Assert.True(store.Retire(goal, finding, "first"));
        var reopened = new SoloBaselineRepairStore(legacy);
        reopened.Retain(goal, [finding with { Reason = null }]);
        Assert.False(reopened.Retire(goal, finding, "later"));
        Assert.Empty(reopened.ReadFindings(goal));
        Assert.Empty(reopened.ReadFindings(goal, introduced: true));
        Assert.Empty(reopened.ReadRetiredFindings("unknown-goal"));
        Assert.Equal("first", Assert.Single(reopened.ReadRetiredFindings(goal)).SupersedingAttempt);
    }

    private sealed class Scenario : IDisposable
    {
        private static readonly JsonSerializerOptions JournalJson = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly OrchestratorWorkspace _workspace;
        private readonly string _journalPath;
        private int _journalSeconds;

        public Scenario()
        {
            _workspace = Workspace(_fixture);
            Store = new SoloBaselineRepairStore(StorePath);
            _journalPath = GoalOperationJournal.PathFor(_workspace.ExecutionDirectory, Goal.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        }

        public Goal Goal => _fixture.Goal;
        public string Root => _fixture.Root;
        public string Candidate => _fixture.Context.CandidateSha;
        public string Main => _fixture.Context.MainSha;
        public GateReadyCandidateRevisionPair Pair => new(Candidate, Main);
        public string StorePath => Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        public SoloBaselineRepairStore Store { get; }
        public List<SoloRepairCheckRequest> Launches { get; } = [];

        public SoloRepairFinding OlderFinding(char shaDigit) => Finding(new string(shaDigit, 40), $"original-{shaDigit}");

        public SoloRepairFinding Finding(string candidate, string attempt) => SoloRepairReplayTests.Finding() with
        {
            Candidate = candidate, Main = Main, Baseline = Main, Attempt = attempt,
            Inherited = false, Reason = "capture unavailable", BaselineCheck = attempt
        };

        public void Retain(params SoloRepairFinding[] findings)
        {
            Store.Retain(Goal.Id.Value, findings);
            foreach (var finding in findings)
                Append(new($"failure-{finding.Attempt}", Goal.Id, "acceptance:partition-verdict",
                    GoalOperationStatus.Failed, NextJournalTime(), null, finding.Candidate, Main,
                    PartitionVerdict: "RED", PartitionAttemptId: finding.Attempt));
        }

        public void CompressJournal()
        {
            using (var input = File.OpenRead(_journalPath))
            using (var output = File.Create(_journalPath + ".gz"))
            using (var gzip = new GZipStream(output, CompressionMode.Compress))
                input.CopyTo(gzip);
            File.Delete(_journalPath);
        }

        public void RecordGate(string attempt, string testName = "Fails(value: 1)", string testOutcome = "Passed",
            bool writeTrx = true, bool gatePassed = true, bool unrelatedOutcome = false, string? verifyingCommit = null,
            bool recordVerifyingCommit = true)
        {
            var trx = Path.Combine(Root, $"{attempt}.trx");
            if (writeTrx)
                File.WriteAllText(trx, $$"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                      <TestDefinitions><UnitTest id="first"><TestMethod className="Sample.Tests.SoloTests" name="Fails" /></UnitTest></TestDefinitions>
                      <Results><UnitTestResult testId="first" testName="{{testName}}" outcome="{{testOutcome}}" /></Results>
                    </TestRun>
                    """);

            var tree = _fixture.Context.CandidateTreeSha;
            var pairKey = $"{Goal.Id.Value}:acceptance:{tree}:{Main}";
            const string operation = "conductor:acceptance";
            var startedAt = NextJournalTime();
            Append(new(GoalOperationJournal.Key(Goal.Id, operation), Goal.Id, operation, GoalOperationStatus.Begin,
                NextJournalTime(), "Starting acceptance."));
            Append(new(attempt + "-partition", Goal.Id, "acceptance:partition-verdict",
                GoalOperationStatus.Completed, NextJournalTime(), null, tree, Main,
                PartitionPairKey: pairKey, PartitionId: "sample", PartitionVerdict: "GREEN", PartitionAttemptId: attempt,
                PartitionTestResultPaths: [trx]));
            var detail = "partition-verdict-cache aggregate_verdict=GREEN";
            if (recordVerifyingCommit) detail += $" verifying_commit_sha={verifyingCommit ?? Candidate}";
            Append(new(attempt + "-aggregate", Goal.Id, "acceptance:partition-verdict-cache",
                GoalOperationStatus.Completed, NextJournalTime(), detail, tree, Main,
                PartitionPairKey: pairKey, PartitionVerdict: "GREEN", PartitionAttemptId: attempt));
            if (unrelatedOutcome)
            {
                startedAt = NextJournalTime();
                Append(new(GoalOperationJournal.Key(Goal.Id, operation), Goal.Id, operation, GoalOperationStatus.Begin,
                    NextJournalTime(), "Starting a different attempt."));
            }
            if (gatePassed)
                GoalOperationJournal.AcceptancePassed(_workspace.ExecutionDirectory, Goal, operation,
                    Candidate, Main, attemptStartedAt: startedAt);
            else
                GoalOperationJournal.AcceptanceFailed(_workspace.ExecutionDirectory, Goal, operation,
                    Candidate, Main, "Gate failed on another check.", attemptStartedAt: startedAt);
        }

        public ConductorAdvanceResult? Advance(Func<GateReadyCandidateRevisionPair?>? readPair = null)
        {
            var attempts = new SoloRepairCheckAttemptCoordinator(_workspace,
                new DotnetBuildStorageRoot(Path.Combine(_workspace.OrchestratorDirectory, "build")), (path, _) =>
                {
                    var attempt = Assert.IsType<SoloRepairCheckAttempt>(JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllText(path)));
                    Launches.Add(attempt.Request);
                    return new SpawnProcessIdentity(1, DateTimeOffset.UnixEpoch, "test-child");
                }, _ => SpawnTrackedProcessStatus.LiveMatch);
            var coordinator = new SoloBaselineRepairCoordinator(_workspace, _fixture.Kernel, _fixture.CreateVerifier(_fixture.Repo),
                _ => readPair is null ? Pair : readPair(), _ => null, () => throw new InvalidOperationException("Unexpected routing."),
                _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Unexpected inline execution."), checkAttempts: attempts);
            return coordinator.TryAdvance(Goal, Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
        }

        private void Append(GoalOperationJournalEntry entry) =>
            File.AppendAllText(_journalPath, JsonSerializer.Serialize(entry, JournalJson) + Environment.NewLine);

        private DateTimeOffset NextJournalTime() => DateTimeOffset.UnixEpoch.AddSeconds(_journalSeconds++);

        public void Dispose() => _fixture.Dispose();
    }
}
