using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloAttributedFailureRouteFixture;
using static SoloRepairWorkflowTests;

// Parallel-safe: Git, SQLite, artifact paths and the controlled verifier belong to this test.
public sealed class SoloRepairClassGroupingTests
{
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive with { MaxCriterionRetries = 0 };

    [Fact]
    public async Task SameClassSameAssertionSameMain_TwoRows_ShareOneGroupIntakeAndRepair()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (first, second) = await PrepareCandidates(fixture, workspace);
        var driver = Driver(fixture.Kernel, workspace, new ControlledVerifier(fixture.Root));
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);
        var existingGoals = fixture.Kernel.Goals.Select(goal => goal.Id).ToHashSet();

        var firstFinding = await HoldOnRow(fixture, driver, store, first, "(value: 1)");
        var firstGroup = Assert.IsType<SoloRepairGroup>(store.ReadGroup(firstFinding.GroupKey));
        var secondFinding = await HoldOnRow(fixture, driver, store, second, "(value: 2)");

        Assert.Equal(firstFinding.Main, secondFinding.Main);
        var signature = Assert.IsType<SoloRepairFailureSignature>(firstFinding.FailureSignature);
        Assert.Equal("Sample.Tests.SoloTests", signature.ClassName);
        Assert.Equal(new string('x', 2100), signature.Assertion);
        Assert.Equal(signature, secondFinding.FailureSignature);
        Assert.Equal(1, SoloRepairReplaySupport.Count(path, "solo_repair_group"));
        Assert.Equal(1, SoloRepairReplaySupport.Count(workspace.SqliteStatePath, "goal_intake_requests"));
        Assert.Null(store.ReadGroup(secondFinding.GroupKey));
        Assert.Equal(firstGroup.Key, ReadDependency(path, first));
        Assert.Equal(firstGroup.Key, ReadDependency(path, second));

        Assert.Equal(SoloRepairGroupState.Bound, firstGroup.State);
        Assert.Equal(LegacyPerTestKey(firstFinding), firstGroup.Key);
        var intake = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        var request = Assert.IsType<GoalIntakeRequestRecord>(intake.Get("solo-baseline-repair-" + firstGroup.Key));
        var repair = Assert.Single(fixture.Kernel.Goals, goal => !existingGoals.Contains(goal.Id));
        Assert.Equal(repair.Id.Value, firstGroup.RepairGoal);
        Assert.Equal(repair.Id.Value, request.GoalId);
    }

    [Fact]
    public void SiblingRule_DifferentAssertionClassOrMain_KeepsSeparateGroups()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var store = new SoloBaselineRepairStore(Path.Combine(fixture.Root, SoloBaselineRepairStore.FileName));
        var first = SignedFinding(SoloRepairReplaySupport.Finding(), First + "(value: 1)", " expected true (trx: first.trx) ");
        var match = SignedFinding(first, First + "(value: 2)", "expected true\r\nother stack trace");
        store.Retain(fixture.Goal.Id.Value, [first]);
        var group = store.ReserveGroup(first.GroupKey, "{}");

        Assert.Equal(group, Assert.Single(store.ReadTestGroups(match, out var matchingKeys)));
        Assert.Contains(group.Key, matchingKeys);

        var otherMain = new string('c', 40);
        SoloRepairFinding[] distinct =
        [
            SignedFinding(match, match.Identity, "expected false"),
            SignedFinding(match, "Sample.Tests.OtherTests.Fails(value: 2)", "expected true"),
            match with { Main = otherMain, Baseline = otherMain },
            match with { Project = "tests/Other.Tests/Other.Tests.csproj" }
        ];
        foreach (var finding in distinct)
        {
            Assert.NotEqual(first.Identity, finding.Identity);
            Assert.Empty(store.ReadTestGroups(finding, out var keys));
            Assert.DoesNotContain(group.Key, keys);
        }
    }

    [Fact]
    public void SignedSibling_FindsBoundLegacyGroup()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var store = new SoloBaselineRepairStore(Path.Combine(fixture.Root, SoloBaselineRepairStore.FileName));
        var first = SignedFinding(SoloRepairReplaySupport.Finding(), First + "(value: 1)", "expected true");
        var second = SignedFinding(first, First + "(value: 2)", "expected true");
        store.Retain(fixture.Goal.Id.Value, [first]);
        store.ReserveGroup(first.LegacyGroupKey, "{}");
        store.AcknowledgeRepair(first.LegacyGroupKey, "legacy-repair");
        Assert.Null(store.ReadGroup(first.GroupKey));

        var group = Assert.Single(store.ReadTestGroups(second, out var keys));
        Assert.Equal(first.LegacyGroupKey, group.Key);
        Assert.Equal("legacy-repair", group.RepairGoal);
        Assert.Equal(SoloRepairGroupState.Bound, group.State);
        Assert.Contains(group.Key, keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FocusedReattribution_UsesCurrentAssertionForFindingAndGroup(bool candidatePassed)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (goal, original, context) = await RecordUnmovedPairFailure(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);
        var stale = SignedFinding(original, original.Identity, "previous assertion");
        store.Retain(goal.Id.Value, [stale]);

        var sibling = SignedFinding(original, First + "(value: 2)", "exact first line") with
        {
            Inherited = true, Reason = null
        };
        store.Retain(fixture.Goal.Id.Value, [sibling]);
        store.ReserveGroup(sibling.GroupKey, "{}");
        store.AcknowledgeRepair(sibling.GroupKey, fixture.Goal.Id.Value);
        var verifier = new ControlledVerifier(fixture.Root)
        {
            Finding = original, AttributionCandidatePass = candidatePassed, AttributionBaselinePass = false
        };
        var coordinator = UnmovedPairCoordinator(fixture, workspace, verifier, context);

        AssertHold(Assert.IsType<ConductorAdvanceResult>(
            coordinator.TryAdvance(goal, goal.Id.Value[..8], Policy, pass: Guid.NewGuid())), SoloHoldReasons.RepairPending);

        Assert.Equal((original.Request!, original.Candidate), Assert.Single(verifier.FocusedRuns));
        var inherited = Assert.Single(store.ReadFindings(goal.Id.Value));
        Assert.True(inherited.Inherited, inherited.Reason);
        Assert.Equal(new SoloRepairFailureSignature("Sample.Tests.SoloTests", "exact first line"),
            inherited.FailureSignature);
        Assert.Equal(sibling.GroupKey, ReadDependency(path, goal));
        Assert.Null(store.ReadGroup(inherited.GroupKey));
    }

    [Fact]
    public async Task SharedGroup_OneLanding_ReleasesDependentsLinkedThroughEitherRow()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (first, second) = await PrepareCandidates(fixture, workspace);
        var verifier = new ControlledVerifier(fixture.Root);
        var driver = Driver(fixture.Kernel, workspace, verifier);
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);

        var firstFinding = await HoldOnRow(fixture, driver, store, first, "(value: 1)");
        var secondFinding = await HoldOnRow(fixture, driver, store, second, "(value: 2)");
        var groupKey = firstFinding.GroupKey;
        Assert.Equal(1, SoloRepairReplaySupport.Count(path, "solo_repair_group"));
        var group = Assert.IsType<SoloRepairGroup>(store.ReadGroup(groupKey));
        Assert.Equal(groupKey, ReadDependency(path, first));
        Assert.Equal(groupKey, ReadDependency(path, second));
        AssertHold(driver.AdvanceOnce(first, Policy), SoloHoldReasons.RepairPending);
        AssertHold(driver.AdvanceOnce(second, Policy), SoloHoldReasons.RepairPending);
        Assert.Empty(verifier.FocusedRuns);

        var repair = fixture.Kernel.GetGoal(new GoalId(Assert.IsType<string>(group.RepairGoal)));
        var main = LandRepair(fixture, workspace, repair);
        Assert.Equal(main, SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, repair.Id, main));
        foreach (var (goal, finding) in new[] { (first, firstFinding), (second, secondFinding) })
        {
            RunGit(Worktree(fixture, goal), "rebase", "main");
            verifier.Finding = finding;
            AssertFreshRepairGate(driver.AdvanceOnce(goal, Policy), goal, main);
            Assert.Equal("passed", store.ReadRepairValidation(finding, main)?.Outcome);
        }
        Assert.Equal(new[] { (firstFinding.Request!, main), (secondFinding.Request!, main) }, verifier.FocusedRuns);
        Assert.NotNull(store.ReadGroup(groupKey)?.ValidatedAt);
    }

    [Fact]
    public async Task SameGoal_BatchedSignedRows_KeepsOneLinkAndRegatesAfterLanding()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        fixture.Git("checkout", "main");
        var workspace = Workspace(fixture);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var goal = NewCandidate(fixture, fixture.Kernel);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        var driver = Driver(fixture.Kernel, workspace, new ControlledVerifier(fixture.Root));
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);

        await fixture.Produce(baselineFails: true, attemptId: goal.Id.Value, candidateWorktree: Worktree(fixture, goal),
            goal: goal, firstCase: "(value: 1)");
        AssertHold(Complete(driver, goal, fixture.Summary), SoloHoldReasons.RepairPending);
        var findings = store.ReadFindings(goal.Id.Value);
        Assert.Equal(new[] { First + "(value: 1)", Long }, findings.Select(finding => finding.Identity).Order());
        var signature = Assert.IsType<SoloRepairFailureSignature>(findings[0].FailureSignature);
        Assert.All(findings, finding =>
        {
            Assert.True(finding.Inherited, finding.Reason);
            Assert.Equal(findings[0].Main, finding.Main);
            Assert.Equal(signature, finding.FailureSignature);
        });

        var key = ReadDependency(path, goal);
        Assert.Equal(1, SoloRepairReplaySupport.Count(path, "solo_repair_group"));
        var group = Assert.IsType<SoloRepairGroup>(store.ReadGroup(key));
        Assert.Equal(SoloRepairGroupState.Bound, group.State);
        driver.BeginTick(fixture.Kernel, 2);
        AssertHold(driver.AdvanceOnce(goal, Policy), SoloHoldReasons.RepairPending);
        Assert.Equal(SoloRepairLinkState.Linked, store.ReadDependencies(goal.Id.Value)[key].State);

        var repair = fixture.Kernel.GetGoal(new GoalId(Assert.IsType<string>(group.RepairGoal)));
        var main = LandRepair(fixture, workspace, repair);
        Assert.Equal(main, fixture.Git("rev-parse", "main"));
        Assert.Equal(main, SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, repair.Id, main));
        RunGit(Worktree(fixture, goal), "rebase", "main");
        foreach (var finding in findings)
            RecordPassedValidation(store, finding, main);
        driver.BeginTick(fixture.Kernel, 3);
        AssertFreshRepairGate(driver.AdvanceOnce(goal, Policy), goal, main);
        Assert.NotNull(store.ReadDependencies(goal.Id.Value)[key].SatisfiedAt);
    }

    [Fact]
    public async Task SameBatch_UsesLaterRowsBoundRepairAndRegatesAfterLanding()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        fixture.Git("checkout", "main");
        var workspace = Workspace(fixture);
        var kernel = fixture.Kernel;
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var earlier = NewCandidate(fixture, kernel);
        await repository.SaveAsync(kernel);
        var verifier = new ControlledVerifier(fixture.Root);
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);
        var earlierFinding = await HoldOnRow(fixture, Driver(kernel, workspace, verifier), store, earlier, "(value: 1)");
        var group = Assert.IsType<SoloRepairGroup>(store.ReadGroup(earlierFinding.GroupKey));
        Assert.Equal(SoloRepairGroupState.Bound, group.State);
        var repair = kernel.GetGoal(new GoalId(Assert.IsType<string>(group.RepairGoal)));

        fixture.Git("commit", "--allow-empty", "-m", "Advance main before the batch");
        var goal = NewCandidate(fixture, kernel);
        var worktree = Worktree(fixture, goal);
        await fixture.Produce(baselineFails: true, attemptId: goal.Id.Value, candidateWorktree: worktree,
            goal: goal, firstCase: "(value: 1)");
        var failure = fixture.Summary;
        var receipt = Assert.IsType<SoloAcceptanceFailureReceipt>(failure.SoloFailureReceipt);
        kernel.RecordAcceptanceFailure(goal.Id, failure.FailedChecks!, failure.BranchHeadSha, failure.MainHeadSha,
            failure.CheckAttributions, failure.BaselineAttestation, failure.AttemptId, receipt);
        Assert.True(kernel.RouteRecordedAcceptanceFailure(goal.Id, "Fixture batched repair hold."));
        var context = new SoloAcceptanceConsumptionContext(receipt.CandidateSha, receipt.MainSha,
            RunGit(worktree, "rev-parse", "HEAD^{tree}"), receipt.BaselineSha);
        var findings = Assert.IsType<SoloRepairPartition>(
            SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, context, failure)).Findings;
        var unboundRow = Assert.Single(findings, finding => finding.Identity == Long);
        var boundRow = Assert.Single(findings, finding => finding.Identity == earlierFinding.Identity);
        Assert.True(unboundRow.Inherited, unboundRow.Reason);
        Assert.True(boundRow.Inherited, boundRow.Reason);
        Assert.Equal(Assert.IsType<SoloRepairFailureSignature>(unboundRow.FailureSignature), boundRow.FailureSignature);
        Assert.Equal(unboundRow.Main, boundRow.Main);
        Assert.NotEqual(earlierFinding.Main, boundRow.Main);
        Assert.Equal(group.Key, boundRow.GroupKey);
        Assert.Null(store.ReadGroup(unboundRow.GroupKey));
        Assert.Equal(1, SoloRepairReplaySupport.Count(path, "solo_repair_group"));

        store.Retain(goal.Id.Value, [unboundRow, boundRow]);
        Assert.Equal(group.Key, ReadDependency(path, goal));

        await repository.SaveAsync(kernel);
        var driver = Driver(kernel, workspace, verifier);
        AssertHold(driver.AdvanceOnce(goal, Policy), SoloHoldReasons.RepairPending);
        driver.BeginTick(kernel, 2);
        AssertHold(driver.AdvanceOnce(goal, Policy), SoloHoldReasons.RepairPending);
        Assert.Equal(SoloRepairLinkState.Linked, store.ReadDependencies(goal.Id.Value)[group.Key].State);
        Assert.Equal(group.Key, ReadDependency(path, goal));

        var main = LandRepair(fixture, workspace, repair);
        Assert.Equal(main, SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, repair.Id, main));
        RunGit(worktree, "rebase", "main");
        RecordPassedValidation(store, unboundRow, main);
        RecordPassedValidation(store, boundRow, main);
        driver.BeginTick(kernel, 3);
        AssertFreshRepairGate(driver.AdvanceOnce(goal, Policy), goal, main);
        Assert.NotNull(store.ReadDependencies(goal.Id.Value)[group.Key].SatisfiedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConflictingProof_WithdrawsSharedLinkOnlyAfterBothRowsAreDisputed(bool disputeFirst)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var path = Path.Combine(fixture.Root, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);
        var goal = fixture.Goal.Id.Value;
        var first = SignedFinding(SoloRepairReplaySupport.Finding(), First + "(value: 1)", "expected true");
        var second = SignedFinding(first, First + "(value: 2)", "expected true");
        store.Retain(goal, [first, second]);
        var disputed = disputeFirst ? first : second;

        store.Retain(goal, [disputed with { Inherited = false }]);

        Assert.True(store.HasConflictingProofs(goal, disputed));
        var remaining = Assert.Single(store.ReadFindings(goal), finding => finding.Inherited);
        Assert.Empty(store.ReadTestGroups(remaining, out _, out var reservationKey));
        Assert.Equal(first.GroupKey, reservationKey);
        Assert.Equal(first.GroupKey, ReadDependency(path, fixture.Goal));

        store.Retain(goal, [remaining with { Inherited = false }]);

        Assert.True(store.HasConflictingProofs(goal, remaining));
        Assert.Equal(SoloRepairLinkState.Withdrawn, store.ReadDependencies(goal)[first.GroupKey].State);
    }

    [Fact]
    public void NoSiblingOrNoSignature_KeepsPerTestGroupKey()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var store = new SoloBaselineRepairStore(Path.Combine(fixture.Root, SoloBaselineRepairStore.FileName));
        var first = SignedFinding(SoloRepairReplaySupport.Finding(), First + "(value: 1)", "expected true");
        Assert.Empty(store.ReadTestGroups(first, out _));
        Assert.Equal(LegacyPerTestKey(first), first.GroupKey);
        store.Retain(fixture.Goal.Id.Value, [first]);
        var group = store.ReserveGroup(first.GroupKey, "{}");

        var unsigned = SignedFinding(first, First + "(value: 2)", " \r\nignored second line");
        var signed = SignedFinding(unsigned, unsigned.Identity, "expected true");
        Assert.Null(unsigned.FailureSignature);
        Assert.Equal(LegacyPerTestKey(unsigned), unsigned.GroupKey);
        Assert.Equal(unsigned.GroupKey, signed.GroupKey);
        Assert.Equal(group, Assert.Single(store.ReadTestGroups(signed, out _)));
        Assert.Empty(store.ReadTestGroups(unsigned, out var unsignedKeys));
        Assert.DoesNotContain(group.Key, unsignedKeys);
    }

    private static async Task<(Goal First, Goal Second)> PrepareCandidates(
        SoloAttributedFailureRouteFixture fixture, OrchestratorWorkspace workspace)
    {
        fixture.Git("checkout", "main");
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var first = NewCandidate(fixture, fixture.Kernel);
        var second = NewCandidate(fixture, fixture.Kernel);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        return (first, second);
    }

    private static async Task<SoloRepairFinding> HoldOnRow(SoloAttributedFailureRouteFixture fixture,
        ConductorDriver driver, SoloBaselineRepairStore store, Goal goal, string testCase)
    {
        await fixture.Produce(baselineFails: true, attemptId: goal.Id.Value, candidateWorktree: Worktree(fixture, goal),
            goal: goal, singleRow: true, firstCase: testCase);
        AssertHold(Complete(driver, goal, fixture.Summary), SoloHoldReasons.RepairPending);
        var finding = Assert.Single(store.ReadFindings(goal.Id.Value));
        Assert.True(finding.Inherited, finding.Reason);
        Assert.Equal(First + testCase, finding.Identity);
        return finding;
    }

    private static SoloRepairFinding SignedFinding(SoloRepairFinding finding, string identity, string message) =>
        finding with { Identity = identity, FailureSignature = SoloRepairFailureSignature.From(identity, message) };

    private static string LegacyPerTestKey(SoloRepairFinding finding) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { finding.Project, finding.Identity }))).ToLowerInvariant();
}
