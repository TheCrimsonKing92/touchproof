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
    public void MovedPairFocusedPassRetiresWithReceiptAndSkipsTheNextMainMove()
    {
        using var scenario = new Scenario();
        scenario.Scope = UntouchedScope;
        var finding = scenario.OlderFinding('1');
        var key = scenario.Store.ResolveAttributionRequest(scenario.Goal.Id.Value, finding, scenario.Candidate, scenario.Main).Key;
        scenario.Retain(finding);

        scenario.Advance();
        Assert.Equal(key, Assert.Single(scenario.Launches).Key);
        scenario.CompletePassingChecks();
        scenario.Advance();

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var retired = Assert.Single(reopened.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal(key, retired.SupersedingAttempt);
        Assert.Empty(reopened.ReadFindings(scenario.Goal.Id.Value));

        scenario.MoveMain();
        Assert.False(scenario.AdmissionDeclined());
        scenario.Advance();
        Assert.Equal(key, Assert.Single(scenario.Launches).Key);
        Assert.Equal(key, Assert.Single(reopened.ReadRetiredFindings(scenario.Goal.Id.Value)).SupersedingAttempt);
    }

    [Theory]
    [InlineData("recorded")]
    [InlineData("staged")]
    [InlineData("recovered")]
    public void UnmovedPairFocusedPassRetiresWhenScopeExcludesFinding(string delivery)
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        scenario.Scope = UntouchedScope;
        var finding = scenario.Finding(scenario.Candidate, "current");
        Assert.False(new SoloRepairFindingRecheckEligibility(scenario.Scope).IsAffected(finding));
        scenario.Retain(finding);
        scenario.Advance(pass: Guid.NewGuid());
        var request = Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks(delivery);

        var pass = Guid.NewGuid();
        scenario.ObserveDue(pass);
        var result = scenario.Advance(pass: pass);
        Assert.NotEqual(SoloHoldReasons.RepairEvidenceRequired, (result?.Outcome as ConductorAdvanceOutcome.Held)?.Decision?.DiscriminatingEvidence);

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        Assert.Equal("passed", reopened.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Outcome);
        var pair = new SoloRepairAttributionPair(scenario.Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
            scenario.Candidate, scenario.Main);
        Assert.NotEqual(SoloRepairAttributionState.AttributionEscalated, SoloBaselineRepairTransitions.ReadAttribution(reopened, pair).State);
        clock.Advance(TimeSpan.FromHours(2));
        scenario.ObserveDue(Guid.NewGuid());
        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, SoloBaselineRepairTransitions.ReadAttribution(reopened, pair).State);
        Assert.Empty(SoloBaselineRepairTransitions.OpenAttributions(reopened));
        Assert.False(scenario.AdmissionDeclined());
        scenario.Advance(pass: Guid.NewGuid());
        var (active, focusedRetired) = reopened.ReadRepairCandidates(scenario.Goal.Id.Value);
        Assert.Empty(active);
        var retirement = Assert.Single(focusedRetired);
        Assert.Equal(finding.Key, retirement.Finding.Key);
        Assert.Equal(request.Key, retirement.SupersedingAttempt);
        Assert.Single(scenario.Launches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnmovedPassWaitsForScopeBeforeDisposition(bool observeDue, bool affected)
    {
        using var scenario = new Scenario
        {
            Scope = SoloRepairRecheckScope.Unknown with { Reason = SoloRepairRecheckScopeReader.BaseDiffPendingReason }
        };
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain(finding);
        scenario.Advance(pass: Guid.NewGuid());
        var request = Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        var goal = scenario.Goal.Id.Value;
        var pair = finding.AutomaticAttributionPair(goal);
        var pass = Guid.NewGuid();
        if (observeDue) scenario.ObserveDue(pass);
        var pending = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: pass));
        Assert.Equal(SoloHoldReasons.RepairPending,
            Assert.IsType<ConductorAdvanceOutcome.Held>(pending.Outcome).Decision?.DiscriminatingEvidence);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting,
            SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair).State);
        Assert.Empty(scenario.Store.ReadRetiredFindings(goal));

        scenario.Scope = affected ? UntouchedScope with { ChangedPaths = [TestPath] } : UntouchedScope;
        pass = Guid.NewGuid();
        if (observeDue) scenario.ObserveDue(pass);
        var result = scenario.Advance(pass: pass);
        Assert.Single(scenario.Launches);
        var state = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair).State;
        if (affected)
        {
            Assert.Equal(SoloRepairAttributionState.AttributionEscalated, state);
            AssertHold(Assert.IsType<ConductorAdvanceResult>(result), SoloHoldReasons.RepairEvidenceRequired, "operator");
            Assert.Empty(scenario.Store.ReadRetiredFindings(goal));
            return;
        }

        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, state);
        Assert.Equal(request.Key, Assert.Single(scenario.Store.ReadRepairCandidates(goal).FocusedRetired).SupersedingAttempt);
    }

    [Fact]
    public void UnmovedPairInlinePassRetiresBeforeEscalation()
    {
        using var scenario = new Scenario(inlinePass: true) { Scope = UntouchedScope };
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain(finding);
        var goal = scenario.Goal.Id.Value;
        var key = scenario.Store.ResolveAttributionRequest(goal, finding, scenario.Candidate, scenario.Main).Key;

        var result = scenario.Advance(pass: Guid.NewGuid());
        Assert.NotEqual(SoloHoldReasons.RepairEvidenceRequired, (result?.Outcome as ConductorAdvanceOutcome.Held)?.Decision?.DiscriminatingEvidence);

        var (active, focusedRetired) = scenario.Store.ReadRepairCandidates(goal);
        Assert.Empty(active);
        var retirement = Assert.Single(focusedRetired);
        Assert.Equal(finding.Key, retirement.Finding.Key);
        Assert.Equal(key, retirement.SupersedingAttempt);
        Assert.Equal("passed", scenario.Store.ReadCheck(key)?.Outcome);
        Assert.NotEqual(SoloRepairAttributionState.AttributionEscalated,
            SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, finding.AutomaticAttributionPair(goal)).State);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("unknown")]
    [InlineData("drift")]
    [InlineData("conflict")]
    public void UnmovedPairPassRequiresEvidenceWhenRetirementIsUnsafe(string reason)
    {
        using var scenario = new Scenario();
        scenario.Scope = reason switch
        {
            "changed" => UntouchedScope with { ChangedPaths = [TestPath] },
            "unknown" => SoloRepairRecheckScope.Unknown,
            _ => UntouchedScope
        };
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain(finding);
        scenario.Advance(pass: Guid.NewGuid());
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        var goal = scenario.Goal.Id.Value;
        var reads = 0;
        var result = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(() =>
        {
            if (++reads == 2)
            {
                if (reason == "drift") return new(scenario.Main, scenario.Main);
                if (reason == "conflict")
                {
                    scenario.Store.Retain(goal, [finding with { Reason = null, Inherited = true }, finding with { Reason = null }]);
                    Assert.True(scenario.Store.HasConflictingProofs(goal, finding));
                }
            }
            return scenario.Pair;
        }, pass: Guid.NewGuid()));

        AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        Assert.Contains("FocusedPassedOnUnmovedPair", Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome).Reason);
        Assert.Equal(SoloRepairAttributionState.AttributionEscalated,
            SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, finding.AutomaticAttributionPair(goal)).State);
        Assert.Equal(finding.Key, Assert.Single(scenario.Store.ReadFindings(goal)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(goal));
    }

    [Fact]
    public void ScopeDiagnosticRecordsOneSnapshotPerPairAndAddsTheReasonToTheHold()
    {
        using var scenario = new Scenario();
        scenario.Scope = UntouchedScope;
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.Advance();
        scenario.CompletePassingChecks();
        scenario.Retain(scenario.Finding(scenario.Candidate, "waiting") with { Identity = "Sample.Tests.OtherTests.Fails" });

        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.Advance()!.Outcome);
        Assert.NotNull(hold.Decision);
        var scopeFact = Assert.Single(hold.Decision.Facts, fact => fact.Name == "recheckScope");
        Assert.Equal("resolved", scopeFact.Value);

        scenario.AdmissionDeclined();
        scenario.Advance();
        var first = Assert.Single(scenario.ReadScopeDiagnostics());
        Assert.Equal(scenario.Goal.Id.Value, first.GetProperty("goalId").GetString());
        Assert.Equal(scenario.Candidate, first.GetProperty("candidate").GetString());
        Assert.Equal(scenario.Main, first.GetProperty("mainRevision").GetString());
        Assert.Equal(scopeFact.Value, first.GetProperty("reason").GetString());
        Assert.Equal(1, first.GetProperty("changedPathCount").GetInt32());
        Assert.Equal(2, first.GetProperty("findingCount").GetInt32());
        Assert.Equal(1, first.GetProperty("affectedFindingCount").GetInt32());
        Assert.Equal(1, scenario.ScopeReads);

        scenario.MoveMain();
        scenario.AdmissionDeclined();
        scenario.AdmissionDeclined();
        Assert.Collection(scenario.ReadScopeDiagnostics(),
            entry => Assert.Equal(first.GetProperty("mainRevision").GetString(), entry.GetProperty("mainRevision").GetString()),
            entry =>
            {
                Assert.Equal(scenario.Main, entry.GetProperty("mainRevision").GetString());
                Assert.Equal(scenario.Candidate, entry.GetProperty("candidate").GetString());
            });
        Assert.Equal(2, scenario.ScopeReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FocusedPassRetiresOnlyWhenTheLiveScopeCanSuppress(bool knownScope)
    {
        using var scenario = new Scenario();
        scenario.ReadLiveScope(knownScope);
        Assert.Equal(knownScope ? "resolved" : "scope-unknown:invalid-revision", scenario.Scope.Reason);
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.Advance();
        var check = Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var (active, focusedRetired) = reopened.ReadRepairCandidates(scenario.Goal.Id.Value);
        if (knownScope)
        {
            Assert.Empty(active);
            var retirement = Assert.Single(focusedRetired);
            Assert.Equal(finding.Key, retirement.Finding.Key);
            Assert.Equal(check.Key, retirement.SupersedingAttempt);
        }
        else
        {
            Assert.Equal(finding.Key, Assert.Single(active).Key);
            Assert.Empty(focusedRetired);
        }
    }

    [Fact]
    public void TouchedTestStaysActiveAndRechecksAfterMainMoves()
    {
        using var scenario = new Scenario();
        scenario.Scope = UntouchedScope with { ChangedPaths = [TestPath] };
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain(finding);
        scenario.Advance();
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();

        Assert.Equal(finding.Key, Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));

        scenario.MoveMain();
        Assert.True(scenario.AdmissionDeclined());
        scenario.Advance();
        var check = Assert.Single(scenario.Launches.Skip(1));
        Assert.Equal(finding.Key, check.Finding.Key);
        Assert.Equal(scenario.Main, check.BaselineSha);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

    [Fact]
    public void MappedSourceChangeReactivatesFocusedRetirementBeforeAdmission()
    {
        using var scenario = new Scenario();
        scenario.Scope = UntouchedScope;
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.Advance();
        var originalCheck = Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Equal(originalCheck.Key, Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value)).SupersedingAttempt);

        scenario.MoveMain();
        scenario.Scope = UntouchedScope with { Selection = ReverseDependencyTestSelection.Resolved(["SoloTests"]) };
        Assert.True(scenario.AdmissionDeclined());
        scenario.Advance();

        Assert.Equal(finding.Key, Assert.Single(scenario.Launches.Skip(1)).Finding.Key);
        Assert.Equal(finding.Key, Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal("passed", scenario.Store.ReadVerifiedCheck(originalCheck.Key, originalCheck.ProofIdentity)?.Outcome);
    }

    [Fact]
    public void NewAttributedProofSupersedesFocusedRetirementForTheSameRow()
    {
        using var scenario = new Scenario();
        scenario.Scope = UntouchedScope;
        var inherited = scenario.OlderFinding('1');
        var introduced = inherited with { Identity = "Sample.Tests.SoloTests.Long", Attempt = "introduced" };
        scenario.Retain(inherited, introduced);
        scenario.Advance();
        Assert.Equal(2, scenario.Launches.Count);
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Equal(2, scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value).Count);

        var goalId = scenario.Goal.Id.Value;
        scenario.Store.Retain(goalId, [inherited with { Inherited = true, Reason = null }, introduced with { Reason = null }]);
        var linked = Assert.Single(scenario.Store.ReadFindings(goalId));
        Assert.True(linked.Inherited);
        Assert.Equal(inherited.Key, linked.Key);
        Assert.Equal(1, SoloRepairReplaySupport.Count(scenario.StorePath, "solo_repair_dependency"));
        Assert.Equal(introduced.Key, Assert.Single(scenario.Store.ReadFindings(goalId, introduced: true)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(goalId));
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

    [Fact]
    public void SameAttemptUnmovedPassesRetireTogetherInOnePass()
    {
        using var scenario = new Scenario { Scope = UntouchedScope };
        var siblings = scenario.StartAttempt();
        scenario.CompletePassingChecks();
        var pass = Guid.NewGuid();
        scenario.ObserveDue(pass);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        scenario.Advance(pass: pass);

        AssertAttemptRetired(scenario, siblings);
    }

    [Fact]
    public void PendingSiblingHoldsSameAttemptRetirementWithoutEscalation()
    {
        using var scenario = new Scenario { Scope = UntouchedScope };
        var siblings = scenario.StartAttempt();
        scenario.CompletePassingChecksExcept(siblings[2].Identity);
        var pass = Guid.NewGuid();
        scenario.ObserveDue(pass);
        var result = scenario.Advance(pass: pass);

        var goal = scenario.Goal.Id.Value;
        Assert.Empty(scenario.Store.ReadRetiredFindings(goal));
        Assert.Equal(3, scenario.Store.ReadFindings(goal).Count);
        Assert.NotEqual(SoloHoldReasons.RepairEvidenceRequired,
            (result?.Outcome as ConductorAdvanceOutcome.Held)?.Decision?.DiscriminatingEvidence);
        foreach (var sibling in siblings)
            Assert.Equal(SoloRepairAttributionState.AttributionWaiting,
                SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, sibling.AutomaticAttributionPair(goal)).State);

        scenario.CompletePassingChecks();
        scenario.Advance(pass: Guid.NewGuid());
        AssertAttemptRetired(scenario, siblings);
    }

    [Fact]
    public void AffectedSiblingEscalatesEverySameAttemptFinding()
    {
        using var scenario = new Scenario();
        scenario.ReadLiveScope(true);
        var siblings = scenario.StartAttempt("Sample.Tests.OtherTests.Fails");
        var eligibility = new SoloRepairFindingRecheckEligibility(scenario.Scope);
        Assert.Equal(siblings[2], Assert.Single(siblings.Where(eligibility.IsAffected)));
        scenario.CompletePassingChecks();
        var result = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid()));

        AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        var goal = scenario.Goal.Id.Value;
        Assert.Empty(scenario.Store.ReadRetiredFindings(goal));
        foreach (var sibling in siblings)
        {
            var pair = sibling.AutomaticAttributionPair(goal);
            Assert.Equal(SoloRepairAttributionState.AttributionEscalated,
                SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair).State);
            Assert.Contains($"[{pair.FindingKey}]", hold.Reason);
        }
    }

    private static void AssertAttemptRetired(Scenario scenario, SoloRepairFinding[] siblings)
    {
        var goal = scenario.Goal.Id.Value;
        var (active, retired) = scenario.Store.ReadRepairCandidates(goal);
        Assert.Empty(active);
        Assert.Equal(3, retired.Count);
        foreach (var sibling in siblings)
        {
            var request = Assert.Single(scenario.Launches, item => item.Finding.Identity == sibling.Identity);
            var retirement = Assert.Single(retired, item => item.Finding.Key == sibling.Key);
            Assert.Equal(request.Key, retirement.SupersedingAttempt);
            Assert.Equal(SoloRepairAttributionState.AttributionAccepted,
                SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, sibling.AutomaticAttributionPair(goal)).State);
        }
    }

    private const string TestPath = "tests/Sample.Tests/SoloTests.cs";
    private static SoloRepairRecheckScope UntouchedScope => new(true, ["src/Sample.cs"],
        ReverseDependencyTestSelection.Resolved([]), new Dictionary<string, IReadOnlyList<string>>
        {
            ["Sample.Tests.SoloTests"] = [TestPath]
        }) { Reason = "resolved" };

    internal sealed class Scenario : IDisposable
    {
        private static readonly JsonSerializerOptions JournalJson = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly OrchestratorWorkspace _workspace;
        private readonly string _journalPath;
        private readonly SoloBaselineRepairCoordinator _coordinator;
        private Func<GateReadyCandidateRevisionPair?>? _readPair;
        private int _journalSeconds;

        public Scenario(TimeProvider? clock = null, Action<string>? recordEscalation = null, bool inlinePass = false)
        {
            _workspace = Workspace(_fixture);
            Store = new SoloBaselineRepairStore(StorePath);
            _journalPath = GoalOperationJournal.PathFor(_workspace.ExecutionDirectory, Goal.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
            var attempts = new SoloRepairCheckAttemptCoordinator(_workspace,
                new DotnetBuildStorageRoot(Path.Combine(_workspace.OrchestratorDirectory, "build")), (path, _) =>
                {
                    var attempt = Assert.IsType<SoloRepairCheckAttempt>(JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllText(path)));
                    if (attempt.Batch is { } batch)
                        Launches.AddRange(batch.Members.Select(member => member.Request));
                    else
                        Launches.Add(attempt.Request);
                    return new SpawnProcessIdentity(1, DateTimeOffset.UnixEpoch, "test-child");
                }, _ => SpawnTrackedProcessStatus.LiveMatch);
            IGoalAcceptanceVerifier verifier = inlinePass
                ? new ControlledVerifier(_fixture.Root)
                {
                    Finding = Finding(Candidate, "current"), AttributionCandidatePass = true, AttributionBaselinePass = true
                }
                : _fixture.CreateVerifier(_fixture.Repo);
            _coordinator = new(_workspace, _fixture.Kernel, verifier,
                _ => _readPair is null ? Pair : _readPair(), _ => null, () => throw new InvalidOperationException("Unexpected routing."),
                _ => GoalLifecycleFacts.None, (_, _, _, key) =>
                {
                    recordEscalation?.Invoke(key);
                    return LandingEscalationWriteResult.CompletedWithoutExternalSinks;
                },
                (_, _) => inlinePass ? AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(_workspace.OrchestratorDirectory)
                    : throw new InvalidOperationException("Unexpected inline execution."), checkAttempts: inlinePass ? null : attempts,
                readRecheckScope: (_, _, _) =>
                {
                    ScopeReads++;
                    return Scope;
                }, clock: clock);
        }

        public Goal Goal => _fixture.Goal;
        public string Root => _fixture.Root;
        public string Candidate => _fixture.Context.CandidateSha;
        public string Main => _fixture.Context.MainSha;
        public GateReadyCandidateRevisionPair Pair => new(Candidate, Main);
        public string StorePath => Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        public SoloBaselineRepairStore Store { get; }
        public List<SoloRepairCheckRequest> Launches { get; } = [];
        public SoloRepairRecheckScope Scope { get; set; } = SoloRepairRecheckScope.Unknown;
        public int ScopeReads { get; private set; }

        public bool AdmissionDeclined() => _coordinator.TryDeclineAdmission(Goal, Candidate, Main, out _);

        public JsonElement[] ReadScopeDiagnostics() => ReadScopeLog()
            .Where(entry => !entry.TryGetProperty("record", out var record) || record.GetString() == "pair").ToArray();

        public IEnumerable<JsonElement> ReadScopeLog() => File.ReadLines(Path.Combine(_workspace.OrchestratorDirectory,
            SoloBaselineRepairCoordinator.RecheckScopeLogFileName)).Select(line => JsonSerializer.Deserialize<JsonElement>(line));

        public void ReadLiveScope(bool knownScope, Action<SoloAttributedFailureRouteFixture>? prepareMain = null,
            string? mappedPath = null)
        {
            var (_, main, checkout) = SoloRepairFindingRecheckEligibilityTests.CreateMappedWorktree(_fixture,
                "tests/Sample.Tests/OtherTests.cs", prepareMain);
            var candidate = SoloRepairFindingRecheckEligibilityTests.AddCandidateFile(_fixture, checkout, "notes.md", "Update documentation.");
            if (mappedPath is not null)
                candidate = SoloRepairFindingRecheckEligibilityTests.AddCandidateFile(_fixture, checkout, mappedPath, "{}");
            _fixture.Context = new(candidate, main, _fixture.Git("rev-parse", "HEAD^{tree}"), main);
            Scope = SoloRepairRecheckScopeReader.Read(_workspace, Goal, candidate, knownScope ? main : "invalid");
        }

        public void MoveMain()
        {
            _fixture.Git("checkout", "main");
            _fixture.Git("commit", "--allow-empty", "-m", "Advance main");
            var main = _fixture.Git("rev-parse", "HEAD");
            _fixture.Git("checkout", "candidate");
            _fixture.Git("rebase", "main");
            _fixture.Context = new(_fixture.Git("rev-parse", "HEAD"), main, _fixture.Git("rev-parse", "HEAD^{tree}"), main);
        }

        public void ObserveDue(Guid pass) => _coordinator.ObserveDue(pass);

        public SoloRepairFinding[] StartAttempt(string thirdIdentity = SoloAttributedFailureRouteFixture.Unknown)
        {
            var first = Finding(Candidate, "current");
            SoloRepairFinding Sibling(string identity) => first with
            {
                Identity = identity, Request = $"Sample.Tests FullyQualifiedName~{identity}"
            };
            SoloRepairFinding[] siblings = [first, Sibling(SoloAttributedFailureRouteFixture.Long), Sibling(thirdIdentity)];
            Retain(siblings);
            Advance(pass: Guid.NewGuid());
            Assert.Equal(3, Launches.Count);
            return siblings;
        }

        public void CompletePassingChecks(string delivery = "recorded") => CompletePassingChecksExcept(null, delivery);

        public void CompletePassingChecksExcept(string? except, string delivery = "recorded")
        {
            foreach (var request in Launches)
            {
                if (request.Finding.Identity == except || Store.ReadCheck(request.Key) is not null) continue;
                var root = Directory.CreateDirectory(Store.ResultDirectory(request.Key)).FullName;
                var trxPath = Path.Combine(root, "candidate.trx");
                SoloAttributedFailureRouteFixture.WriteTrx(trxPath, passed: true, request.Finding.Identity);
                var artifact = new SoloAcceptanceArtifact(trxPath, SoloBaselineRepairStore.Digest(File.ReadAllBytes(trxPath)));
                var receipt = new SoloRepairCheckReceipt("passed", "Focused candidate passed.", [artifact], [artifact])
                    { LaneEnvironmentVerified = true };
                var path = Path.Combine(root, "focused-result.json");
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new SoloRepairVerifierResult(request.ProofIdentity, receipt, ProjectBound: true));
                File.WriteAllBytes(path, bytes);
                Assert.True(Store.TryClaimCheck(request.Key));
                var proven = receipt with { Proof = new(path, SoloBaselineRepairStore.Digest(bytes)) };
                if (delivery == "recovered") continue;
                if (delivery == "staged")
                {
                    Assert.Equal(SoloRepairCheckState.ExecutionStaged, SoloBaselineRepairTransitions.Apply(Store,
                        new SoloRepairCheckEvent.Stage(request.Key, proven), TimeProvider.System).State);
                    continue;
                }
                Store.CompleteCheck(request.Key, proven);
            }
        }

        public SoloRepairFinding OlderFinding(char shaDigit) => Finding(new string(shaDigit, 40), $"original-{shaDigit}");

        public SoloRepairFinding Finding(string candidate, string attempt) => SoloRepairReplaySupport.Finding() with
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

        public ConductorAdvanceResult? Advance(Func<GateReadyCandidateRevisionPair?>? readPair = null, Guid? pass = null)
        {
            _readPair = readPair;
            // Simulated owners stay live throughout the scenario, including after a result is recorded.
            return _coordinator.TryAdvance(Goal, Goal.Id.Value[..8],
                ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = int.MaxValue }, pass: pass);
        }

        private void Append(GoalOperationJournalEntry entry) =>
            File.AppendAllText(_journalPath, JsonSerializer.Serialize(entry, JournalJson) + Environment.NewLine);

        private DateTimeOffset NextJournalTime() => DateTimeOffset.UnixEpoch.AddSeconds(_journalSeconds++);

        public void Dispose() => _fixture.Dispose();
    }
}
