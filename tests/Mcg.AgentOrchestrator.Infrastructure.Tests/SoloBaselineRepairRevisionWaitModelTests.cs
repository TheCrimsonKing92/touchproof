using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Missing = Mcg.AgentOrchestrator.Infrastructure.SoloRepairMissingRevisions;
using Transition = Mcg.AgentOrchestrator.Infrastructure.SoloRepairCheckTransitionKind;
using WaitState = Mcg.AgentOrchestrator.Infrastructure.SoloRepairRevisionWaitState;

// Parallel-safe: the model and driver scenarios use private databases and workspaces.
public sealed class SoloBaselineRepairRevisionWaitModelTests
{
    private const string GoalKey = "revision-wait-goal";
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Fact]
    public void Both_revisions_resolve_before_the_bound_and_only_a_new_tick_starts_another_wait()
    {
        using var check = new SoloRepairCheckTestDatabase();
        var resolved = new SoloRepairRevisionWaitEvent.Resolved(GoalKey, Guid.NewGuid());
        Assert.Equal(new(Transition.Replayed, WaitState.Absent, 0, Missing.None),
            SoloBaselineRepairTransitions.Apply(check.Store, resolved));

        for (var count = 1; count <= 8; count++)
            Assert.Equal(new(Transition.Applied, WaitState.AwaitingCurrentRevisions, count, Missing.Candidate),
                Observe(check.Store, Guid.NewGuid(), Missing.Candidate));

        var ninthTick = Guid.NewGuid();
        Assert.Equal(new(Transition.Applied, WaitState.AwaitingCurrentRevisions, 9, Missing.Integration),
            Observe(check.Store, ninthTick, Missing.Integration));
        resolved = new(GoalKey, ninthTick);
        Assert.Equal(new(Transition.Applied, WaitState.Resolved, 9, Missing.None),
            SoloBaselineRepairTransitions.Apply(check.Store, resolved));
        Assert.Equal(new(Transition.Replayed, WaitState.Resolved, 9, Missing.None),
            SoloBaselineRepairTransitions.Apply(check.Store, resolved));
        Assert.Equal(new(Transition.Replayed, WaitState.Resolved, 9, Missing.None),
            Observe(check.Store, ninthTick, Missing.Integration));
        Assert.Equal(new(Transition.Applied, WaitState.AwaitingCurrentRevisions, 1, Missing.Candidate),
            Observe(check.Store, Guid.NewGuid(), Missing.Candidate));
    }

    [Fact]
    public void Partial_reads_and_reopen_preserve_the_count_and_replays_through_tick_ten()
    {
        using var check = new SoloRepairCheckTestDatabase();
        var first = Guid.NewGuid();
        var bothMissing = Missing.Candidate | Missing.Integration;
        Assert.Equal(new(Transition.Applied, WaitState.AwaitingCurrentRevisions, 1, bothMissing),
            Observe(check.Store, first, bothMissing));
        Assert.Equal(new(Transition.Applied, WaitState.AwaitingCurrentRevisions, 2, Missing.Integration),
            Observe(check.Store, Guid.NewGuid(), Missing.Integration));

        check.Reopen();
        Assert.Equal(new(Transition.Replayed, WaitState.AwaitingCurrentRevisions, 2, Missing.Integration),
            Observe(check.Store, first, bothMissing));
        Assert.Equal(new(Transition.Rejected, WaitState.AwaitingCurrentRevisions, 2, Missing.Integration,
                SoloRepairRevisionWaitRejection.ConflictingObservation),
            Observe(check.Store, first, Missing.Candidate));

        for (var count = 3; count <= 9; count++)
            Assert.Equal(new(Transition.Applied, WaitState.AwaitingCurrentRevisions, count, Missing.Candidate),
                Observe(check.Store, Guid.NewGuid(), Missing.Candidate));

        var tenth = Guid.NewGuid();
        Assert.Equal(new(Transition.Applied, WaitState.RevisionWaitEscalated, 10, Missing.Integration),
            Observe(check.Store, tenth, Missing.Integration));

        check.Reopen();
        Assert.Equal(Missing.Integration, SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(check.Store, GoalKey));
        Assert.Equal(new(Transition.Replayed, WaitState.RevisionWaitEscalated, 10, Missing.Integration),
            Observe(check.Store, tenth, Missing.Integration));
        var terminal = new SoloRepairRevisionWaitTransitionOutcome(Transition.Rejected, WaitState.RevisionWaitEscalated,
            10, Missing.Integration, SoloRepairRevisionWaitRejection.AlreadyEscalated);
        Assert.Equal(terminal, Observe(check.Store, Guid.NewGuid(), Missing.Candidate));
        Assert.Equal(terminal, SoloBaselineRepairTransitions.Apply(check.Store,
            new SoloRepairRevisionWaitEvent.Resolved(GoalKey, tenth)));
    }

    [Fact]
    public void Goal_walk_holds_and_escalates_missing_git_integration_on_pass_ten()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var goal = fixture.Goal;
        var worktree = GoalWorktrees.Ensure(fixture.Repo, goal.Id);
        var head = GitCli.Run(worktree, "rev-parse", "--verify", "HEAD");
        Assert.True(head.Succeeded, head.Error);
        var candidate = head.Output.Trim();
        fixture.Git("branch", "-m", workspace.IntegrationBranch, "revision-wait-saved-main");
        var integrationRef = $"{workspace.IntegrationBranch}^{{commit}}";
        Assert.Equal(128, GitCli.Run(worktree, "rev-parse", "--verify", integrationRef).ExitCode);

        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root);
        var driver = new ConductorDriver(fixture.Kernel, workspace, verifier, AgentCatalog.Default().Agents,
            WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var finding = SoloRepairReplaySupport.Finding() with { Candidate = candidate, Main = fixture.Context.MainSha };
        store.Retain(goal.Id.Value, [finding]);

        for (var pass = 1; pass <= 10; pass++)
        {
            driver.BeginTick(fixture.Kernel, pass);
            AssertRevisionHold(driver.AdvanceOnce(goal, Policy));
            driver.BeginTick(fixture.Kernel, pass);
            AssertRevisionHold(driver.AdvanceOnce(goal, Policy));
            var expected = pass == 10 ? Missing.Integration : (Missing?)null;
            Assert.Equal(expected, SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(store, goal.Id.Value));
        }

        fixture.Git("branch", "-m", "revision-wait-saved-main", workspace.IntegrationBranch);
        var main = GitCli.Run(worktree, "rev-parse", "--verify", integrationRef);
        Assert.True(main.Succeeded, main.Error);
        Assert.Equal(finding.Main, main.Output.Trim());
        driver.BeginTick(fixture.Kernel, 11);
        AssertRevisionHold(driver.AdvanceOnce(goal, Policy));
        var coordinator = Assert.IsType<SoloBaselineRepairCoordinator>(driver._soloBaselineRepair);
        Assert.True(coordinator.TryDeclineAdmission(goal, finding.Candidate, finding.Main, out var reason));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, reason);
        AssertRevisionHold(coordinator.ObserveAcceptedPair(goal, goal.Id.Value[..8], Policy,
            AcceptanceVerificationSummary.PassedWithNoUnmetCriteria with
            { BranchHeadSha = finding.Candidate, MainHeadSha = finding.Main }));
        Assert.Empty(verifier.NormalRuns);
        Assert.Empty(verifier.FocusedRuns);
        Assert.DoesNotContain(goal.Timeline, entry => entry.Message.StartsWith("SOLO_FRESH_GATE", StringComparison.Ordinal));
    }

    [Fact]
    public void Escalation_survives_failed_delivery_and_is_acknowledged_under_the_same_key()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var goal = fixture.Goal;
        var prefix = goal.Id.Value[..8];
        var finding = SoloRepairReplaySupport.Finding();
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, [finding]);
        for (var i = 1; i <= 9; i++)
            Observe(store, Guid.NewGuid(), Missing.Integration, goal.Id.Value);

        GateReadyCandidateRevisionPair current = new(finding.Candidate, null);
        var deliveries = new List<string>();
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel,
            new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root), _ => current, _ => null,
            () => throw new InvalidOperationException("The revision wait must hold before failure routing."),
            _ => new(true, false, false, false, false, false),
            (_, _, detail, key) =>
            {
                Assert.Equal(Missing.Integration, SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(store, goal.Id.Value));
                Assert.Contains("after 10 owning ticks", detail);
                Assert.EndsWith("still missing at escalation (integration revision).", detail);
                deliveries.Add(key);
                return deliveries.Count == 1
                    ? LandingEscalationWriteResult.Error
                    : LandingEscalationWriteResult.CompletedWithoutExternalSinks;
            },
            (_, _) => throw new InvalidOperationException("The revision wait must hold before slot acquisition."));

        AssertRevisionHold(coordinator.TryAdvance(goal, prefix, Policy, pass: Guid.NewGuid()));
        var delivery = Assert.Single(deliveries);
        Assert.Null(store.ReadCheck(delivery));

        current = new(finding.Candidate, finding.Main);
        AssertRevisionHold(coordinator.TryAdvance(goal, prefix, Policy, pass: Guid.NewGuid()));
        Assert.Equal(new[] { delivery, delivery }, deliveries);
        Assert.Equal("passed", store.ReadCheck(delivery)?.Outcome);
        AssertRevisionHold(coordinator.TryAdvance(goal, prefix, Policy, pass: Guid.NewGuid()));
        Assert.Equal(2, deliveries.Count);
    }

    [Fact]
    public void M3_documents_the_revision_wait_writer_exits_and_bound()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var start = doc.IndexOf("## M3.", StringComparison.Ordinal);
        var end = doc.IndexOf("## M4.", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Expected the M3 section before M4.");
        var section = doc[start..end];
        var rows = section.Split('\n').Where(row => row.Contains("| `SoloBaselineRepairTransitions.Apply` |")).ToArray();
        Assert.Contains(rows, row => row.StartsWith("| Absent or Resolved revision wait ", StringComparison.Ordinal) &&
            row.Contains("| AwaitingCurrentRevisions |") && row.Contains("counts as tick one"));
        Assert.Contains(rows, row => row.StartsWith("| AwaitingCurrentRevisions |", StringComparison.Ordinal) &&
            row.Contains("| Resolved |"));
        Assert.Contains(rows, row => row.StartsWith("| AwaitingCurrentRevisions |", StringComparison.Ordinal) &&
            row.Contains("| RevisionWaitEscalated |") &&
            row.Contains($"Bound of {SoloBaselineRepairTransitions.RevisionWaitTickLimit} owning ticks"));
        Assert.DoesNotContain("| Pending follow-up |", section);
        Assert.DoesNotContain("Revision wait, intake", section);
    }

    [Fact]
    public void Eleven_due_revision_waits_count_once_and_second_entry_point_replays()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (driver, store) = OpenDriver(fixture);
        var goals = Enumerable.Range(1, 11).Select(i => fixture.Kernel.CreateGoal($"Waiting sibling {i}")).ToArray();
        foreach (var goal in goals)
        {
            store.Retain(goal.Id.Value, [SoloRepairReplaySupport.Finding()]);
            Observe(store, Guid.NewGuid(), Missing.Integration, goal.Id.Value);
        }
        driver.BeginTick(fixture.Kernel, 1);
        var before = goals.Select(goal => RevisionRow(store, goal.Id.Value)).ToArray();
        Assert.All(before, row => Assert.Equal(2, row.Count));
        driver.ObserveDueSoloRepairWaits(Policy);
        Assert.Equal(before, goals.Select(goal => RevisionRow(store, goal.Id.Value)).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_revision_counts_focused_retirements_and_skips_stale_introduced_findings(bool focused)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (driver, store) = OpenDriver(fixture);
        var id = fixture.Goal.Id.Value;
        var finding = SoloRepairReplaySupport.Finding() with
        {
            Inherited = false,
            Reason = focused ? "capture unavailable" : null
        };
        store.Retain(id, [finding]);
        if (focused) Assert.True(store.Retire(id, finding, "focused-pass", focusedCheck: true));
        Observe(store, Guid.NewGuid(), Missing.Integration, id);

        driver.BeginTick(fixture.Kernel, 1);
        Assert.Equal(focused ? 2 : 1, RevisionRow(store, id).Count);
    }

    [Theory]
    [InlineData("width-full")]
    [InlineData("scope-unavailable")]
    [InlineData("draining")]
    [InlineData("census-failed")]
    public void Due_revision_wait_ages_without_admission_and_escalates_after_restart(string exclusion)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var attempts = Path.Combine(fixture.Root, "attempts");
        var (driver, store) = OpenDriver(fixture, new ConductorParallelAcceptanceAttemptCoordinator(
            attempts, TrunkBranchName.Default, runInline: true));
        var goal = fixture.Goal;
        if (exclusion == "census-failed")
        {
            var directory = Directory.CreateDirectory(Path.Combine(attempts, goal.Id.Value));
            File.WriteAllText(Path.Combine(directory.FullName, "corrupt.attempt.json"), "{");
        }
        store.Retain(goal.Id.Value, [SoloRepairReplaySupport.Finding()]);
        Observe(store, Guid.NewGuid(), Missing.Integration, goal.Id.Value);
        for (var tick = 2; tick <= 9; tick++)
        {
            driver.BeginTick(fixture.Kernel, tick);
            if (exclusion == "width-full") driver.ObserveDueSoloRepairWaits(Policy, acceptanceWidthFull: true);
            if (exclusion == "scope-unavailable") driver.ReconcileSoloRepairOnPass(goal, goal.Id.Value[..8], Policy);
            if (exclusion is "draining" or "census-failed")
            {
                var lines = new List<string>();
                var ledger = new ConductorTickStepLedger(() => TimeSpan.Zero, _ => { });
                using var pass = new ConductorTickPassLifecycle(tick, ledger, _ => { });
                var draining = exclusion == "draining";
                if (draining) pass.EnterDrain();
                void Admit() => Assert.Empty(new ConductorBatchLoop().RunParallelAcceptanceBatch(
                    [], [], new HashSet<GoalId>(), new HashSet<GoalId>(), fixture.Kernel, driver,
                    Policy with { AcceptanceWidth = 1 }, [], [], tick, lines, [], () => false, pass,
                    drainAdmissionOnly: draining));
                if (draining) pass.RunDrainAdmission(Admit);
                else Admit();
                Assert.Equal(!draining, lines.Any(line => line.Contains("reason=acceptance-capacity-state-unavailable")));
            }
            Assert.Equal(tick, RevisionRow(store, goal.Id.Value).Count);
            Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(store, goal.Id.Value));
        }
        var (restarted, reopened) = OpenDriver(fixture);
        restarted.BeginTick(fixture.Kernel, 10);
        Assert.Equal(10, RevisionRow(reopened, goal.Id.Value).Count);
        Assert.Equal(Missing.Integration, SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(reopened, goal.Id.Value));
    }

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded)]
    public void Terminal_parent_withdraws_revision_wait_and_replay_is_unchanged(GoalStatus status)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (driver, store) = OpenDriver(fixture);
        var id = fixture.Goal.Id.Value;
        for (var i = 0; i < 9; i++) Observe(store, Guid.NewGuid(), Missing.Integration, id);
        fixture.Goal.SetStatus(status);
        driver.BeginTick(fixture.Kernel, 1);
        var row = RevisionRow(store, id);
        Assert.Equal(nameof(WaitState.Withdrawn), row.State);
        Assert.Equal(9, row.Count);
        Assert.Contains(status.ToString(), row.Detail);
        Assert.NotNull(row.At);
        driver.BeginTick(fixture.Kernel, 1);
        driver.BeginTick(fixture.Kernel, 2);
        Assert.Equal(WaitState.Withdrawn, Observe(store, Guid.NewGuid(), Missing.Integration, id).State);
        Assert.Equal(row, RevisionRow(store, id));
    }

    [Fact]
    public void M3_documents_observe_due_withdrawn_exit_and_acceptance_queue_owner()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var section = doc[doc.IndexOf("## M3.", StringComparison.Ordinal)..doc.IndexOf("## M4.", StringComparison.Ordinal)];
        var rows = section.Split('\n');
        Assert.Contains(rows, row => row.Contains("SoloBaselineRepairCoordinator.ObserveDue") &&
            row.Contains("once per owning pass identity") && row.Contains("AcceptanceQueue"));
        foreach (var prefix in new[] { "| AwaitingCurrentRevisions |", "| AttributionWaiting or ProofUnresolved |" })
            Assert.Contains(rows, row => row.StartsWith(prefix, StringComparison.Ordinal) &&
                row.Contains("Completed, Cancelled or Superseded") && row.Contains("| Withdrawn |"));
    }

    private static (ConductorDriver Driver, SoloBaselineRepairStore Store) OpenDriver(
        SoloAttributedFailureRouteFixture fixture, ConductorParallelAcceptanceAttemptCoordinator? attempts = null)
    {
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var driver = new ConductorDriver(fixture.Kernel, workspace, new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true,
            parallelAcceptanceAttemptCoordinator: attempts)
        {
            CohortAttributionRevisionReader = _ => new(fixture.Context.CandidateSha, null)
        };
        return (driver, new(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName)));
    }

    private static (string State, long MissingRoles, string Ticks, int Count, string? Detail, long? At)
        RevisionRow(SoloBaselineRepairStore store, string id)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT state, missing, counted_ticks, json_array_length(counted_ticks), disposition_detail, disposition_at_utc_ticks
            FROM solo_repair_revision_wait WHERE goal = $goal
            """, ("$goal", id));
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5));
    }

    private static SoloRepairRevisionWaitTransitionOutcome Observe(SoloBaselineRepairStore store, Guid tick,
        Missing missing, string goal = GoalKey) =>
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairRevisionWaitEvent.MissingObserved(goal, tick, missing));

    private static void AssertRevisionHold(ConductorAdvanceResult? result)
    {
        Assert.NotNull(result);
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, hold.Decision?.DiscriminatingEvidence);
    }
}
