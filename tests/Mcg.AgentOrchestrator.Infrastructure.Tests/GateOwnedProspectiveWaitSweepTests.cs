using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GateOwnedProspectiveWaitSweepTests : CliCommandTestBase
{
    private string? _root;
    private GoalId? _goalId;

    [Xunit.Fact]
    public void GateOwnedWaitsOnlyYieldAcceptanceRemedyWithoutGateArtifact()
    {
        var replay = CreateReplay();

        var blocker = GetUnmergedBlocker(RunSweep(replay));

        Assert.Equal(TerminalGoalRemedyVerb.Acceptance, blocker.Remedy.Verb);
        Assert.Null(blocker.Remedy.GateArtifact);
        Assert.Equal($"acceptance {replay.GoalPrefix}", blocker.Command);
        Assert.True(ReconcileSweepRemediationCoordinator.IsAwaitingConductorAcceptanceGate(blocker));
    }

    [Xunit.Fact]
    public async Task GateOwnedWaitsOnlyEmitAcceptanceQueueBlockerAndNoDecision()
    {
        var replay = CreateReplay();
        var sweep = RunSweep(replay);

        var outcome = CreateCoordinator(replay).Process(sweep);
        var attentionStore = CollaborationItemStore.ForDirectory(replay.Workspace.OrchestratorDirectory);
        var surfaced = await TerminalGoalSweepAttention.SurfaceAsync(replay.Kernel, sweep, attentionStore);

        var line = Assert.Single(outcome.Events, line => line.StartsWith("SWEEP_BLOCKER ", StringComparison.Ordinal));
        Assert.StartsWith($"SWEEP_BLOCKER goal={replay.GoalPrefix} kind=completed-branch-unmerged ", line);
        Assert.EndsWith(" owner=acceptance-queue", line);
        Assert.DoesNotContain(outcome.Events, line => line.StartsWith("SWEEP_ESCALATION ", StringComparison.Ordinal));
        Assert.Equal(0, surfaced);
        Assert.Empty(await attentionStore.ListAsync(replay.Goal.Id.Value));
    }

    [Xunit.Fact]
    public async Task OperatorOwnedWaitBesideGateWaitsKeepsOperatorOnlyRemedyAndDecision()
    {
        var replay = CreateReplay(includeOperatorWait: true);
        var sweep = RunSweep(replay);
        var blocker = GetUnmergedBlocker(sweep);

        Assert.Equal(TerminalGoalRemedySafetyClass.OperatorOnly, blocker.Remedy.SafetyClass);
        Assert.StartsWith($"attention show {replay.GoalPrefix}", blocker.Command);
        Assert.Contains(replay.OperatorWaitPrefix!, blocker.Command, StringComparison.Ordinal);
        foreach (var gateWaitPrefix in replay.GateWaitPrefixes)
        {
            Assert.DoesNotContain(gateWaitPrefix, blocker.Command, StringComparison.Ordinal);
        }

        var outcome = CreateCoordinator(replay).Process(sweep);
        var escalation = Assert.Single(outcome.Events, line => line.StartsWith("SWEEP_ESCALATION ", StringComparison.Ordinal));
        Assert.Contains("reason=not-auto-runnable", escalation, StringComparison.Ordinal);

        var attentionStore = CollaborationItemStore.ForDirectory(replay.Workspace.OrchestratorDirectory);
        var surfaced = await TerminalGoalSweepAttention.SurfaceAsync(replay.Kernel, sweep, attentionStore);

        Assert.Equal(1, surfaced);
        var item = Assert.Single(await attentionStore.ListAsync(replay.Goal.Id.Value));
        Assert.Equal(CollaborationItemType.Decision, item.Type);
        Assert.Equal(CollaborationItemStatus.Raised, item.Status);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void HoldDescriptionListsOnlyOperatorRequiredWaits(bool includeOperatorWait)
    {
        var replay = CreateReplay(includeOperatorWait);
        var acceptance = GoalAcceptanceStatusProjector.Build(
            replay.Kernel, replay.Goal, replay.Workspace.ExecutionDirectory, TrunkBranchName.Default);
        var blocker = GetUnmergedBlocker(RunSweep(replay));

        Assert.NotNull(acceptance.AcceptanceHoldDescription);
        foreach (var description in new[] { acceptance.AcceptanceHoldDescription, blocker.Evidence })
        {
            Assert.Contains("no passed acceptance outcome for candidate", description, StringComparison.Ordinal);
            foreach (var gateWaitPrefix in replay.GateWaitPrefixes)
            {
                Assert.DoesNotContain(gateWaitPrefix, description, StringComparison.Ordinal);
            }

            if (replay.OperatorWaitPrefix is { } operatorWaitPrefix)
            {
                Assert.Contains($"1 pending human wait(s) (ProspectiveAcceptanceEvidence {operatorWaitPrefix})",
                    description, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain("pending human wait", description, StringComparison.Ordinal);
            }
        }
    }

    [Xunit.Fact]
    public void GateOwnedWaitsAfterPassedGateKeepExistingAttentionPath()
    {
        var replay = CreateReplay();
        var root = replay.Workspace.ExecutionDirectory;
        var branchSha = RunGitOutput(root, "rev-parse", GoalWorktrees.BranchName(replay.Goal.Id)).Trim();
        var mainSha = RunGitOutput(root, "rev-parse", TrunkBranchName.Default).Trim();
        GoalOperationJournal.AcceptanceGatePassed(root, replay.Goal, "acceptance", branchSha, mainSha, "fixture pass");

        var blocker = GetUnmergedBlocker(RunSweep(replay));

        Assert.Equal(TerminalGoalRemedySafetyClass.OperatorOnly, blocker.Remedy.SafetyClass);
        Assert.StartsWith($"attention show {replay.GoalPrefix}", blocker.Command);
        Assert.Contains("acceptance passed", blocker.Evidence, StringComparison.Ordinal);
        foreach (var gateWaitPrefix in replay.GateWaitPrefixes)
        {
            Assert.Contains(gateWaitPrefix, blocker.Command, StringComparison.Ordinal);
            Assert.Contains(gateWaitPrefix, blocker.Evidence, StringComparison.Ordinal);
        }
    }

    private Replay CreateReplay(bool includeOperatorWait = false)
    {
        var root = _root = CreateAcceptanceRepository();
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Do work", AgentRole.Developer);
        var goal = kernel.CreateGoal("Land a verified branch after prospective evidence", [task]);
        _goalId = goal.Id;
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
            "manual", root, 0, "passed", string.Empty, DateTimeOffset.UtcNow));
        CreateGoalBranchScenario(root, goal.Id, "src/prospective-evidence.txt", "goal work");
        var workspace = InfrastructureTestSupport.CreateSetUpWorkspace(root);
        kernel = WithGoalStatus(kernel, goal.Id, GoalStatus.Verified);

        // Replay pending requests already persisted for the goal.
        const string gateOwner = "acceptance-gate";
        string[] selectors = [nameof(GateOwnedProspectiveWaitSweepTests)];
        var gateWaitPrefixes = new List<string>();
        for (var index = 1; index <= 4; index++)
        {
            var question = $"Verify acceptance criterion {index}.";
            var wait = kernel.RequestHumanInputDeduplicated(goal.Id, null, question,
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: gateOwner, testNames: selectors,
                plannerEvidence: new PlannerEvidencePayload(index, $"criterion-{index}", "post-implementation",
                    gateOwner, question, "Candidate needs acceptance evidence.", null, null, selectors)).Request;
            gateWaitPrefixes.Add(wait.Id.Value[..8]);
        }

        var operatorWait = includeOperatorWait
            ? kernel.RequestHumanInputDeduplicated(goal.Id, null, "Confirm the operator observation.",
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator").Request
            : null;
        var verifiedGoal = kernel.GetGoal(goal.Id);
        Assert.Equal(GoalStatus.Verified, verifiedGoal.Status);
        Assert.Equal(includeOperatorWait ? 5 : 4, kernel.BuildGoalAcceptanceSummary(goal.Id).PendingHumanInputCount);
        return new Replay(workspace, kernel, verifiedGoal, gateWaitPrefixes, operatorWait?.Id.Value[..8]);
    }

    private static TerminalGoalSweepResult RunSweep(Replay replay) =>
        TerminalGoalSweep.Run(replay.Kernel, replay.Workspace.ExecutionDirectory, TrunkBranchName.Default,
            replay.Goal.Id, workspace: replay.Workspace);

    private static TerminalGoalSweepBlocker GetUnmergedBlocker(TerminalGoalSweepResult sweep)
    {
        var blocker = Assert.Single(Assert.Single(sweep.Goals).Blockers);
        Assert.Equal("completed-branch-unmerged", blocker.Kind);
        return blocker;
    }

    private static ReconcileSweepRemediationCoordinator CreateCoordinator(Replay replay) =>
        new(new ReconcileSweepRemediationStore(replay.Workspace.SqliteStatePath), ReconcileSweepOptions.Default,
            _ => throw new InvalidOperationException("The sweep must not execute acceptance for this blocker."),
            _ => "candidate-sha");

    public override async ValueTask DisposeAsync()
    {
        if (_root is { } root)
        {
            CleanupAcceptanceRepository(root, _goalId);
        }

        await base.DisposeAsync();
    }

    private sealed record Replay(
        OrchestratorWorkspace Workspace,
        AgentOrchestratorKernel Kernel,
        Goal Goal,
        IReadOnlyList<string> GateWaitPrefixes,
        string? OperatorWaitPrefix)
    {
        public string GoalPrefix => Goal.Id.Value[..8];
    }
}
