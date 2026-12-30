using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

public sealed class SoloRepairFindingRecheckReplayTests
{
    private const string Candidate = "candidate-1";
    private const string Main = "main-1";

    [Theory]
    [InlineData("candidate-2", Main)]
    [InlineData(Candidate, "main-2")]
    public void AlternatingGoalsReuseScopeUntilTheirRevisionPairChanges(string nextCandidate, string nextMain)
    {
        var memo = new SoloRepairRecheckScopeMemo();
        var first = GoalId.New();
        var second = GoalId.New();
        var reads = new Dictionary<GoalId, int>();
        SoloRepairRecheckScope Read(GoalId goal, string candidate, string main) => memo.Read(goal, candidate, main, () =>
        {
            reads[goal] = reads.GetValueOrDefault(goal) + 1;
            return SoloRepairRecheckScope.Unknown with { DiffKnown = true };
        });

        var firstScope = Read(first, Candidate, Main);
        var secondScope = Read(second, Candidate, Main);
        Assert.Same(firstScope, Read(first, Candidate, Main));
        Assert.Same(secondScope, Read(second, Candidate, Main));
        Assert.Equal(1, reads[first]);
        Assert.Equal(1, reads[second]);

        var replacement = Read(first, nextCandidate, nextMain);
        Assert.NotSame(firstScope, replacement);
        Assert.Same(secondScope, Read(second, Candidate, Main));
        Assert.Same(replacement, Read(first, nextCandidate, nextMain));
        Assert.Equal(2, reads[first]);
        Assert.Equal(1, reads[second]);

        Assert.NotSame(firstScope, Read(first, Candidate, Main));
        Assert.Equal(3, reads[first]);
    }

    [Fact]
    public void UnchangedPairReusesNonSuppressingScopeAcrossAdvances()
    {
        using var scenario = new Scenario();
        var finding = scenario.OlderFinding('1');
        scenario.Scope = SoloRepairRecheckScope.Unknown with { DiffKnown = true };
        scenario.Retain(finding);
        scenario.Advance();
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));

        scenario.MoveMain();
        scenario.Scope = scenario.Scope with { ChangedPaths = ["src/Changed.cs"] };
        Assert.False(scenario.Scope.CanSuppress);
        var readsBefore = scenario.ScopeReads;
        scenario.Advance();
        Assert.Equal(readsBefore + 1, scenario.ScopeReads);
        Assert.Equal(finding.Key, Assert.Single(scenario.Launches.Skip(1)).Finding.Key);

        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Equal(readsBefore + 1, scenario.ScopeReads);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

    [Fact]
    public void MainMoveStartsOnlyThreeAffectedRechecksOfTwentyRetainedFindings()
    {
        using var scenario = new Scenario();
        int[] findingsPerCandidate = [1, 1, 1, 5, 2, 1, 1, 1, 6, 1];
        var findings = findingsPerCandidate.SelectMany((count, candidate) => Enumerable.Range(0, count)
            .Select(index => scenario.Finding((candidate + 1).ToString("x").PadLeft(40, '0'), $"gate-{candidate}") with
            {
                Identity = $"Sample.Tests.Group{candidate}Test{index}.Fails"
            })).ToArray();
        var sources = findings.ToDictionary(finding => ClassOf(finding.Identity),
            finding => (IReadOnlyList<string>)[$"tests/Sample.Tests/{ClassOf(finding.Identity)}.cs"], StringComparer.Ordinal);
        string[] touched = ["Sample.Tests.Group3Test1", "Sample.Tests.Group8Test4", "Sample.Tests.Group9Test0"];
        scenario.Scope = new(true, ["src/Changed.cs"], ReverseDependencyTestSelection.Resolved(touched.Take(2)), sources);
        scenario.Retain(findings);

        scenario.Advance();
        Assert.Equal(20, scenario.Launches.Count);
        Assert.Equal(findings.Select(finding => finding.Key).Order(), scenario.Launches.Select(check => check.Finding.Key).Order());
        var receipts = scenario.Launches.ToDictionary(check => check.Finding.Key, check => check.Key);
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Equal(18, scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value).Count);
        Assert.Equal(1, scenario.ScopeReads);

        scenario.MoveMain();
        scenario.Scope = scenario.Scope with { Selection = ReverseDependencyTestSelection.Resolved(touched) };
        Assert.True(scenario.AdmissionDeclined());
        scenario.Advance();

        var rechecks = scenario.Launches.Skip(20).ToArray();
        Assert.Equal(3, rechecks.Length);
        Assert.Equal(touched, rechecks.Select(check => ClassOf(check.Finding.Identity)).Order(StringComparer.Ordinal));
        Assert.All(rechecks, check => Assert.Equal(scenario.Main, check.BaselineSha));
        var retired = scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value);
        Assert.Equal(17, retired.Count);
        Assert.All(retired, row => Assert.Equal(receipts[row.Finding.Key], row.SupersedingAttempt));
        Assert.Equal(2, scenario.ScopeReads);
    }

    [Fact]
    public void HoldIfUnprepared_AffectedFocusedRetirement_ReadsRevisionsOnce()
    {
        using var scenario = new Scenario();
        var finding = RetireFocusedFinding(scenario);
        scenario.MoveMain();
        SelectFinding(scenario, finding);
        var reads = 0;
        var coordinator = CreateHoldCoordinator(scenario, _ =>
        {
            reads++;
            return scenario.Pair;
        });

        var result = Assert.IsType<ConductorAdvanceResult>(coordinator.HoldIfUnprepared(
            scenario.Goal, scenario.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive));

        Assert.Equal(1, reads);
        SoloRepairWorkflowTests.AssertHold(result, SoloHoldReasons.RepairPending);
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal($"{SoloHoldReasons.RepairPending}. Revalidating the prepared candidate's baseline. " +
            "The background attempt must complete the repair or revision-bound check by the recorded deadline.", hold.Reason);
    }

    [Fact]
    public void HoldIfUnprepared_EscalatedAttribution_PreservesOperatorHold()
    {
        using var scenario = new Scenario { Scope = FindingScope(["SoloTests"]) };
        scenario.Retain(scenario.Finding(scenario.Candidate, "current"));
        scenario.Advance(pass: Guid.NewGuid());
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance(pass: Guid.NewGuid());
        var detail = SoloBaselineRepairTransitions.ReadEscalatedAttribution(
            scenario.Store, scenario.Goal.Id.Value, scenario.Candidate, scenario.Main);
        Assert.NotNull(detail);
        Assert.Contains("FocusedPassedOnUnmovedPair", detail);
        var reads = 0;
        var coordinator = CreateHoldCoordinator(scenario, _ =>
        {
            reads++;
            return scenario.Pair;
        });

        var result = Assert.IsType<ConductorAdvanceResult>(coordinator.HoldIfUnprepared(
            scenario.Goal, scenario.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive));

        Assert.Equal(1, reads);
        SoloRepairWorkflowTests.AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(ConductorHoldOwner.Operator, hold.Owner);
        var findingKey = SoloBaselineRepairStore.AttributionFindingKey(scenario.Finding(scenario.Candidate, "current"));
        Assert.Contains($"[{findingKey}] {detail}", hold.Reason);
        Assert.Contains("Run resolve-attribution <goal-prefix> <inherited|introduced|retired> --text-file <path> --evidence <reference>.",
            hold.Reason);
        Assert.Contains("Each listed finding needs its own resolution.", hold.Reason);
    }

    [Fact]
    public void HoldIfUnprepared_CurrentEvidence_PreservesNoHold()
    {
        using var scenario = new Scenario();
        var finding = RetireFocusedFinding(scenario);
        SelectFinding(scenario, finding);
        Assert.True(scenario.Store.IsEvidenceCurrent(
            scenario.Goal.Id.Value, [finding], scenario.Candidate, scenario.Main));
        var reads = 0;
        var coordinator = CreateHoldCoordinator(scenario, _ =>
        {
            reads++;
            return scenario.Pair;
        });

        var result = coordinator.HoldIfUnprepared(
            scenario.Goal, scenario.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);

        Assert.Equal(1, reads);
        Assert.Null(result);
    }

    [Fact]
    public void HoldAndObligationChecks_NoFindings_ReadRevisionsOncePerCall()
    {
        using var scenario = new Scenario();
        var reads = 0;
        var coordinator = CreateHoldCoordinator(scenario, _ =>
        {
            reads++;
            return scenario.Pair;
        });

        Assert.False(coordinator.HasObligations(scenario.Goal));
        Assert.Equal(1, reads);
        Assert.Null(coordinator.HoldIfUnprepared(
            scenario.Goal, scenario.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive));
        Assert.Equal(2, reads);
    }

    private static SoloRepairFinding RetireFocusedFinding(Scenario scenario)
    {
        scenario.Scope = FindingScope([]);
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.Advance();
        var check = Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();
        var (active, focusedRetired) = scenario.Store.ReadRepairCandidates(scenario.Goal.Id.Value);
        Assert.Empty(active);
        var retired = Assert.Single(focusedRetired);
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal(check.Key, retired.SupersedingAttempt);
        return retired.Finding;
    }

    private static void SelectFinding(Scenario scenario, SoloRepairFinding finding)
    {
        scenario.Scope = FindingScope(["SoloTests"]);
        Assert.True(new SoloRepairFindingRecheckEligibility(scenario.Scope).IsAffected(finding));
    }

    private static SoloRepairRecheckScope FindingScope(string[] selectedClasses) =>
        new(true, ["src/Changed.cs"], ReverseDependencyTestSelection.Resolved(selectedClasses),
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"]
            }) { Reason = "resolved" };

    private static SoloBaselineRepairCoordinator CreateHoldCoordinator(
        Scenario scenario, Func<Goal, GateReadyCandidateRevisionPair?> readRevisions)
    {
        var workspace = OrchestratorWorkspace.ForProject("solo-repair-test", Path.Combine(scenario.Root, "repo"),
            integrationBranch: "main", dataRootDirectory: Path.Combine(scenario.Root, "data"));
        Assert.Equal(scenario.StorePath, Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        return new(workspace, new AgentOrchestratorKernel(), new SoloRepairWorkflowTests.ControlledVerifier(scenario.Root),
            readRevisions, _ => null, () => throw new InvalidOperationException("Unexpected routing."),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Unexpected inline execution."),
            readRecheckScope: (_, _, _) => scenario.Scope);
    }

    private static string ClassOf(string identity) => identity[..identity.LastIndexOf('.')];
}
