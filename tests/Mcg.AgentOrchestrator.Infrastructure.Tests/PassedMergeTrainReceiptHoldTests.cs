using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: repositories, stores, cleanup hooks and captured gate starts are fixture-owned.
public sealed class PassedMergeTrainReceiptHoldTests(ITestOutputHelper output, CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    [Fact]
    public void PendingHumanInputEjectsFromReceiptReplayUntilKernelAnswer()
    {
        using var fixture = CreatePassedTrain(materializeReceipt: true);
        var goal = fixture.Goals[1];
        var wait = fixture.Kernel.RequestHumanInputDeduplicated(goal.Id, null,
            "Required legacy receipt", kind: HumanWaitKind.ProspectiveAcceptanceEvidence,
            evidenceOwner: "Acceptance").Request;
        var selection = ProjectTrainSelection(fixture.Driver, fixture.Goals);
        var landings = new List<ConductorLandingReceipt>();
        fixture.Driver.SuccessfulLandingSink = landings.Add;
        var held = fixture.Driver.RunMergeTrain(selection, fixture.Goals, ConductorAutonomyPolicy.Permissive,
            landFromReceiptOnly: true, expectedGateIdentity: fixture.Receipt.Identity.Value);

        Assert.Null(held.Receipt);
        Assert.Empty(held.MemberResults);
        var ejection = Assert.Single(held.Ejections);
        Assert.Equal(goal.Id, ejection.GoalId);
        Assert.Equal(MergeTrainEjectionReason.LandingEvidenceGap, ejection.Reason);
        Assert.Contains(wait.Id.Value, ejection.Detail, StringComparison.Ordinal);
        Assert.Equal(fixture.Receipt.Identity.ObservedMainRevision, RunGitOutput(fixture.Repo, "rev-parse", "main").Trim());
        Assert.Empty(RunGitOutput(fixture.Repo, "for-each-ref", "--format=%(objectname)", "refs/heads/integration").Trim());
        Assert.Empty(landings);
        Assert.All(fixture.Goals, member => Assert.Equal(GoalStatus.Verified, member.Status));
        Assert.False(wait.IsCompleted);
        Assert.Equal(0, fixture.Verifier.RunCount);
        Assert.Equal(0, fixture.Pending.StartCount);

        var replay = fixture.Driver.RunMergeTrain(selection, fixture.Goals, ConductorAutonomyPolicy.Permissive,
            landFromReceiptOnly: true, expectedGateIdentity: fixture.Receipt.Identity.Value);
        Assert.Null(replay.Receipt);
        Assert.Single(replay.Ejections);
        var store = new MergeTrainAcceptanceStore(Path.Combine(
            OrchestratorWorkspace.ForDirectory(fixture.Repo).OrchestratorDirectory, "merge-train-acceptance.db"));
        var persistedEjection = Assert.Single(store.ReadAttemptEjections(
            fixture.Receipt.GateAttemptId ?? fixture.Receipt.ReceiptId));
        Assert.Equal(ejection.Detail, persistedEjection.Detail);

        fixture.Kernel.SubmitHumanInput(wait.Id, "Operator verified the required receipt", supersedeSiblings: false);
        var landed = fixture.Driver.RunMergeTrain(selection, fixture.Goals, ConductorAutonomyPolicy.Permissive,
            landFromReceiptOnly: true, expectedGateIdentity: fixture.Receipt.Identity.Value);

        Assert.Equal(fixture.Receipt.ReceiptId, landed.Receipt?.ReceiptId);
        Assert.Equal(fixture.Receipt.Identity.Value, landed.Receipt?.Identity.Value);
        Assert.Equal(fixture.Receipt.GateTestResultPaths, landed.Receipt?.GateTestResultPaths);
        Assert.All(landed.MemberResults.Values, member => Assert.IsType<ConductorAdvanceOutcome.Executed>(member.Outcome));
        Assert.Equal(3, landings.Count);
        Assert.Equal(fixture.Receipt.Identity.TrainTreeRevision, RunGitOutput(fixture.Repo, "rev-parse", "main^{tree}").Trim());
        Assert.Equal("Operator verified the required receipt", wait.Answer);
        Assert.Equal(0, fixture.Verifier.RunCount);
        Assert.Equal(0, fixture.Pending.StartCount);
    }

    [Fact]
    [Trait("Category", "CrossTick")]
    public void CurrentBlockedReceipt_HoldsReadyMembersThenLandsWhenMemberBecomesReady()
    {
        using var fixture = CreatePassedTrain(materializeReceipt: true);
        fixture.SetBlocked(true);
        var ticks = new List<BatchTickSummary>();
        var landings = new List<ConductorLandingReceipt>();
        fixture.Driver.SuccessfulLandingSink = landings.Add;
        fixture.Driver.LandingMutationBlocker = () =>
        {
            output.WriteLine("RECEIPT_HOLD_PHASE landing=mutation-boundary");
            return null;
        };
        fixture.Run(fixture.CreateLoop(), 2, tick =>
        {
            ticks.Add(tick);
            if (tick.Tick == 1)
            {
                fixture.AssertHeld(tick, 1);
                Assert.Empty(landings);
                Assert.All(fixture.Goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
                fixture.SetBlocked(false);
            }
        });

        Assert.Equal(2, ticks.Count);
        Assert.Contains($"outcome=passed attempts=1 landings=3 receipt={fixture.Receipt.ReceiptId}",
            string.Join(" | ", ticks[1].ProgressLines ?? []));
        Assert.Equal(fixture.Goals.Select(goal => goal.Id.Value).Order(),
            landings.Select(landing => landing.GoalId).Order());
        Assert.All(fixture.Goals, goal => Assert.Equal(GoalStatus.Completed, goal.Status));
        Assert.Equal(3, landings.Count);
        var landedMain = RunGitOutput(fixture.Repo, "rev-parse", "main").Trim();
        Assert.NotEqual(fixture.Receipt.Identity.ObservedMainRevision, landedMain);
        Assert.All(landings, landing => Assert.Equal(landedMain, landing.LandingSha));
        Assert.Equal(fixture.Receipt.Identity.TrainTreeRevision,
            RunGitOutput(fixture.Repo, "rev-parse", "main^{tree}").Trim());
        Assert.Equal(0, fixture.Verifier.RunCount);
        Assert.Equal(0, fixture.Pending.StartCount);
        Assert.Single(fixture.EventLines("TRAIN_RECEIPT_HELD"));
        Assert.Empty(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
    }

    [Fact]
    public void CurrentBlockedReceipt_ReleasesOnceAtTickTenAndAllowsAdmission()
    {
        var fixture = new MemoryFixture { Blocked = true };
        var ticks = new List<MemoryTick>();
        for (var tick = 1; tick <= 12; tick++)
        {
            var result = fixture.Tick(tick);
            ticks.Add(result);
            if (tick < PassedMergeTrainReceiptHolds.PassedTrainReceiptHoldTickLimit)
            {
                fixture.AssertHeld(result, tick);
                Assert.Empty(result.Eligible);
                Assert.Null(ConductorMergeTrainSelector.Select(result.Candidates));
            }
            else
            {
                Assert.DoesNotContain("reason=PassedTrainReceiptHeld", string.Join(" | ", result.Progress), StringComparison.Ordinal);
                Assert.Equal(fixture.Goals, result.Eligible);
                Assert.Equal(fixture.Goals.Take(2).Select(goal => goal.Id),
                    ConductorMergeTrainSelector.Select(result.Candidates)!.Members.Select(member => member.GoalId));
            }
            if (tick == 10)
            {
                Assert.Single(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
            }
        }
        Assert.Equal(12, ticks.Count);
        Assert.Equal(9, fixture.EventLines("TRAIN_RECEIPT_HELD").Length);
        Assert.Contains($"receipt={fixture.Receipt.ReceiptId} reason=hold-limit",
            Assert.Single(fixture.EventLines("TRAIN_RECEIPT_RELEASED")));
        Assert.Empty(fixture.LandingRequests);
        Assert.All(fixture.Goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeldReceipt_MainOrBlockedMemberMoves_EndsHoldWithExistingStaleEvent(bool moveMember)
    {
        var fixture = new MemoryFixture { Blocked = true };
        fixture.AssertHeld(fixture.Tick(1), 1);
        if (moveMember)
        {
            fixture.Revisions[fixture.Goals[2].Id] = new string('d', 40);
        }
        else
        {
            fixture.MainRevision = new string('e', 40);
        }
        var tick = fixture.Tick(2);
        var moved = moveMember ? $"member:{fixture.Goals[2].Id.Value[..8]}" : "main";
        Assert.Contains($"receipt={fixture.Receipt.ReceiptId} moved={moved}",
            Assert.Single(fixture.EventLines("TRAIN_RECEIPT_STALE")));
        Assert.Single(fixture.EventLines("TRAIN_RECEIPT_HELD"));
        Assert.Empty(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
        Assert.DoesNotContain("reason=PassedTrainReceiptHeld", string.Join(" | ", tick.Progress), StringComparison.Ordinal);
        Assert.NotNull(ConductorMergeTrainSelector.Select(tick.Candidates));
        Assert.Empty(fixture.LandingRequests);
        Assert.All(fixture.Goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
        Assert.Empty(fixture.Holds.HeldGoalIds);
    }

    [Fact]
    [Trait("Category", "CrossTick")]
    public void BlockedReceipt_ReleasesAtTickTenAndReadmitsMembers()
    {
        using var fixture = CreatePassedTrain();
        fixture.SetBlocked(true);
        var ticks = new List<BatchTickSummary>();
        var landings = new List<ConductorLandingReceipt>();
        fixture.Driver.SuccessfulLandingSink = landings.Add;
        fixture.Run(fixture.CreateLoop(), 11, tick =>
        {
            ticks.Add(tick);
            if (tick.Tick < PassedMergeTrainReceiptHolds.PassedTrainReceiptHoldTickLimit)
            {
                fixture.AssertHeld(tick, tick.Tick);
                Assert.Empty(landings);
                Assert.Empty(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
                return;
            }

            var progress = tick.ProgressLines ?? [];
            Assert.DoesNotContain(progress, line => line.Contains("reason=PassedTrainReceiptHeld", StringComparison.Ordinal));
            if (tick.Tick == 10)
            {
                Assert.Equal($"TRAIN_RECEIPT_RELEASED train={fixture.Receipt.Identity.Value} " +
                    $"receipt={fixture.Receipt.ReceiptId} reason=hold-limit",
                    Assert.Single(progress.Where(line => line.StartsWith("TRAIN_RECEIPT_RELEASED ", StringComparison.Ordinal))));
            }
            else
            {
                Assert.Equal(1, fixture.Pending.StartCount);
                Assert.Equal(1, fixture.Pending.PendingCount);
                Assert.All(fixture.Goals.Take(2), goal =>
                    Assert.Contains(goal.Id.Value, fixture.Driver.GetActiveCohortGateMemberGoalIds()));
                Assert.DoesNotContain(progress, line => line.StartsWith("TRAIN_RECEIPT_RELEASED ", StringComparison.Ordinal));
            }
        });

        Assert.Equal(11, ticks.Count);
        Assert.Equal(9, fixture.EventLines("TRAIN_RECEIPT_HELD").Length);
        Assert.Single(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
        Assert.Empty(landings);
        Assert.Equal(0, fixture.Verifier.RunCount);
        Assert.All(fixture.Goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
    }

    [Fact]
    [Trait("Category", "CrossTick")]
    public void BatchLoop_HeldReceiptMainMoves_ReportsStaleAndReadmitsMembers()
    {
        using var fixture = CreatePassedTrain();
        fixture.SetBlocked(true);
        var landings = new List<ConductorLandingReceipt>();
        fixture.Driver.SuccessfulLandingSink = landings.Add;
        var ticks = new List<BatchTickSummary>();
        fixture.Run(fixture.CreateLoop(), 3, tick =>
        {
            ticks.Add(tick);
            if (tick.Tick == 1)
            {
                fixture.AssertHeld(tick, 1);
                Assert.Empty(landings);
                File.WriteAllText(Path.Combine(fixture.Repo, "unrelated-main.txt"), "later main");
                RunGit(fixture.Repo, "add", "unrelated-main.txt");
                RunGit(fixture.Repo, "commit", "-m", "Advance main during receipt hold");
                return;
            }

            var progress = tick.ProgressLines ?? [];
            Assert.DoesNotContain(progress, line => line.Contains("reason=PassedTrainReceiptHeld", StringComparison.Ordinal));
            Assert.DoesNotContain(progress, line => line.StartsWith("TRAIN_RECEIPT_HELD ", StringComparison.Ordinal));
            if (tick.Tick == 2)
            {
                Assert.Equal($"TRAIN_RECEIPT_STALE tick=2 train={fixture.Receipt.Identity.Value} " +
                    $"receipt={fixture.Receipt.ReceiptId} moved=main",
                    Assert.Single(progress.Where(line => line.StartsWith("TRAIN_RECEIPT_STALE ", StringComparison.Ordinal))));
            }
            Assert.Equal(1, fixture.Pending.StartCount);
            Assert.All(fixture.Goals.Take(2), goal =>
                Assert.Contains(goal.Id.Value, fixture.Driver.GetActiveCohortGateMemberGoalIds()));
        });

        Assert.Equal(3, ticks.Count);
        Assert.Single(fixture.EventLines("TRAIN_RECEIPT_HELD"));
        Assert.Single(fixture.EventLines("TRAIN_RECEIPT_STALE"));
        Assert.Empty(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
        Assert.Empty(landings);
        Assert.Equal(0, fixture.Verifier.RunCount);
        Assert.All(fixture.Goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
    }

    [Fact]
    public void CriterionEvidenceGap_HoldsEveryMemberIncludingSoloEligibleMember()
    {
        var fixture = new MemoryFixture();
        var blockedGoal = fixture.Goals[2];
        var member = fixture.Receipt.Identity.Members.Single(member => member.GoalId == blockedGoal.Id);
        fixture.Kernel.MapCriterionEvidenceOwner(blockedGoal.Id, 0, 1,
            CriterionEvidenceOwner.Operator, "test", expectedCandidateSha: member.CandidateRevision);
        Assert.Contains(blockedGoal.Id.Value, ConductorBatchLoop.TrainIneligibleCriterionEvidenceGoalIds(fixture.Goals));
        Assert.IsType<GateReadyCandidateProjectionResult.Ready>(fixture.Project(blockedGoal));
        // The candidate remains available for solo admission before the receipt policy runs.
        Assert.Contains(fixture.Candidates(), candidate => candidate.GoalId == blockedGoal.Id &&
            candidate.ProjectionResult is GateReadyCandidateProjectionResult.Ready);
        for (var tick = 1; tick <= 2; tick++)
        {
            var result = fixture.Tick(tick);
            fixture.AssertHeld(result, tick, "ineligible-criterion-evidence");
            Assert.Empty(result.Eligible);
            Assert.Empty(result.Candidates);
            Assert.Null(ConductorMergeTrainSelector.Select(result.Candidates));
            Assert.Empty(fixture.LandingRequests);
        }
        fixture.Kernel.MapCriterionEvidenceOwner(blockedGoal.Id, 0, 1,
            CriterionEvidenceOwner.Acceptance, "test", expectedCandidateSha: member.CandidateRevision);
        var readyTick = fixture.Tick(3);
        Assert.Contains($"outcome=passed attempts=1 landings=3 receipt={fixture.Receipt.ReceiptId}", string.Join(" | ", readyTick.Progress));
        Assert.Equal(fixture.Goals.Select(goal => goal.Id),
            Assert.Single(fixture.LandingRequests).Members.Select(member => member.GoalId));
        Assert.All(fixture.Goals, goal => Assert.Equal(GoalStatus.Completed, goal.Status));
        Assert.Equal(3, fixture.LandingRequests.SelectMany(selection => selection.Members).Count());
        Assert.Empty(readyTick.Eligible);
        Assert.Empty(readyTick.Candidates);
        Assert.Equal(2, fixture.EventLines("TRAIN_RECEIPT_HELD").Length);
        Assert.Empty(fixture.EventLines("TRAIN_RECEIPT_RELEASED"));
    }

    [Fact]
    public void ReceiptObservation_UnrelatedCompletedHistory_DoesNotResolveHeads()
    {
        var fixture = new MemoryFixture();
        var landed = fixture.Tick(1);
        Assert.Contains("outcome=passed", string.Join(" | ", landed.Progress));
        Assert.All(fixture.Goals, goal => Assert.Equal(GoalStatus.Completed, goal.Status));
        var resolved = new List<GoalId>();
        var observed = new List<string>();
        var receiptReads = new List<GoalId>();
        var selections = fixture.Find([], new HashSet<string>(),
            (_, _) => Assert.Fail("Unrelated history was checked for staleness."),
            (receipt, _) => observed.Add(receipt.ReceiptId), fixture.Goals, new HashSet<GoalId>(),
            goal => { resolved.Add(goal.Id); return ("later-candidate", "later-main"); },
            goalId => { receiptReads.Add(goalId); return [fixture.Receipt]; });
        Assert.Empty(selections);
        Assert.Empty(observed);
        Assert.Empty(resolved);
        Assert.Empty(receiptReads);
    }

    [Fact]
    public void ReceiptObservation_EligibleGoalWithoutReceipt_DoesNotResolveHeads()
    {
        var fixture = new MemoryFixture();
        var goal = fixture.Goals[0];
        var resolved = new List<GoalId>();
        var receiptReads = new List<GoalId>();
        var selections = fixture.Find([], new HashSet<string>(),
            (_, _) => Assert.Fail("A goal without a receipt was checked for staleness."),
            (_, _) => Assert.Fail("A goal without a receipt was observed."), [goal], new HashSet<GoalId> { goal.Id },
            member => { resolved.Add(member.Id); return ("candidate", "main"); },
            goalId => { receiptReads.Add(goalId); return []; });
        Assert.Empty(selections);
        Assert.Empty(resolved);
        Assert.Equal([goal.Id], receiptReads);
    }

    [Fact]
    public void HeldReceipt_MembersLeaveEligibility_StillReportsStaleMain()
    {
        var fixture = new MemoryFixture { Blocked = true };
        fixture.AssertHeld(fixture.Tick(1), 1);
        foreach (var member in fixture.Goals)
        {
            fixture.Kernel.CancelGoal(member.Id, "Leave admission eligibility during receipt hold");
        }
        fixture.MainRevision = new string('e', 40);
        var tick = fixture.Tick(2);
        Assert.All(fixture.Goals, goal => Assert.Equal(GoalStatus.Cancelled, goal.Status));
        Assert.Contains($"receipt={fixture.Receipt.ReceiptId} moved=main",
            Assert.Single(fixture.EventLines("TRAIN_RECEIPT_STALE")));
        Assert.Single(fixture.EventLines("TRAIN_RECEIPT_HELD"));
        Assert.DoesNotContain("reason=PassedTrainReceiptHeld", string.Join(" | ", tick.Progress), StringComparison.Ordinal);
        Assert.Empty(tick.Eligible);
        Assert.Empty(tick.Candidates);
        Assert.Empty(fixture.LandingRequests);
        Assert.Empty(fixture.Holds.HeldGoalIds);
    }

    [Fact]
    public void PendingLanding_SameMainNonMember_HoldsAdmission()
    {
        var fixture = new MemoryFixture(includeOutsider: true) { Blocked = true };
        var tick = fixture.Tick(1);

        AssertReceiptMembersHeld(fixture, tick);
        AssertPendingLandingHeld(fixture, tick);
    }

    [Fact]
    public void PendingLanding_SoloNonMember_UsesProjectionOutsideCandidateArray()
    {
        var fixture = new MemoryFixture(includeOutsider: true) { Blocked = true, OmitOutsiderCandidate = true };

        AssertPendingLandingHeld(fixture, fixture.Tick(1));
    }

    [Fact]
    public void PendingLanding_OverlappingHeldReceipts_UsesSmallestReceiptId()
    {
        var fixture = new MemoryFixture(includeOutsider: true) { Blocked = true };
        fixture.AdditionalReceipt = fixture.Receipt with { ReceiptId = "aaa-overlapping-receipt" };

        var tick = fixture.Tick(1);

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(tick.Results[fixture.Outsider!.Id.Value].Result.Outcome);
        Assert.Equal(ConductorHoldOwner.AcceptanceQueue, held.Owner);
        Assert.Equal("waiting for pending landing aaa-overlapping-receipt", held.Reason);
        Assert.DoesNotContain(tick.Eligible, goal => goal.Id == fixture.Outsider.Id);
        Assert.DoesNotContain(tick.Candidates, candidate => candidate.GoalId == fixture.Outsider.Id);
        Assert.Single(tick.Progress.Where(line => line.Contains("result=held reason=PendingLanding", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("expired-without-admission")]
    [InlineData("landed")]
    [InlineData("released")]
    public void PendingLanding_LandHeldBeforeMutation_ClearsOnExpiryOrResolution(string resolution)
    {
        using var fixture = CreatePassedTrain(materializeReceipt: true);
        fixture.Driver.LandingMutationBlocker = () => "Operator paused landing";
        var selection = ProjectTrainSelection(fixture.Driver, fixture.Goals);
        var outsider = CreateCompletedGoal(fixture.Kernel, "Independent gate candidate", fixture.Repo);
        var outsiderProjection = new GateReadyCandidateProjectionResult.Ready(new GateReadyCandidateProjection(
            outsider.Id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied,
            ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            ["src/outsider.cs"], ["resource:outsider"],
            new GateReadyMergeEvidence(new string('d', 40), fixture.Receipt.Identity.ObservedMainRevision,
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));
        var candidates = selection.Members.Select(member => new ConductorSpeculativeAcceptanceCandidate(
                member.GoalId, new GateReadyCandidateProjectionResult.Ready(member)))
            .Append(new ConductorSpeculativeAcceptanceCandidate(outsider.Id, outsiderProjection)).ToArray();
        Goal[] eligible = [.. fixture.Goals, outsider];
        var now = DateTimeOffset.UnixEpoch;
        var holds = new PassedMergeTrainReceiptHolds(() => now);
        var reportedStale = new HashSet<string>();
        var hasReceipt = true;
        var noAdmission = false;
        var observationGoalIds = new HashSet<GoalId>();
        var operations = new PassedMergeTrainReceiptAdmission.Operations(
            (_, _, _, _, _, observed, _) =>
            {
                observationGoalIds = observed.ToHashSet();
                return hasReceipt ? [(selection, fixture.Receipt)] : [];
            },
            (goal, _) => candidates.Single(candidate => candidate.GoalId == goal.Id).ProjectionResult,
            (train, _, policy) => fixture.Driver.RunMergeTrain(train, fixture.Goals, policy,
                landFromReceiptOnly: true, expectedGateIdentity: fixture.Receipt.Identity.Value));

        MemoryTick Apply(int tick)
        {
            var results = new Dictionary<string, ParallelLandingOutcome>();
            var progress = new List<string>();
            var admission = PassedMergeTrainReceiptAdmission.Apply(operations, ConductorAutonomyPolicy.Permissive,
                noAdmission ? [] : eligible, noAdmission ? [] : candidates, eligible, results, tick, [], holds, reportedStale,
                progress.Add, (line, _) => progress.Add(line),
                (goal, reason) => new ConductorAdvanceResult(goal.Id.Value, goal.Id.Value[..8], "Permissive",
                    new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, reason)
                    {
                        Owner = ConductorHoldOwner.AcceptanceQueue
                    }));
            return new(admission.Eligible, admission.Candidates, results, progress);
        }

        void AssertHeld(MemoryTick tick)
        {
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(tick.Results[outsider.Id.Value].Result.Outcome);
            Assert.Equal(ConductorHoldOwner.AcceptanceQueue, held.Owner);
            Assert.Equal($"waiting for pending landing {fixture.Receipt.ReceiptId}", held.Reason);
            Assert.DoesNotContain(tick.Eligible, goal => goal.Id == outsider.Id);
            Assert.DoesNotContain(tick.Candidates, candidate => candidate.GoalId == outsider.Id);
            Assert.Contains(tick.Progress, line => line.StartsWith("ADMISSION ", StringComparison.Ordinal) &&
                line.Contains($"result=held reason=PendingLanding train={fixture.Receipt.Identity.Value} " +
                    $"receipt={fixture.Receipt.ReceiptId} goal={outsider.Id.Value[..8]}", StringComparison.Ordinal));
        }

        void AssertCleared(MemoryTick tick)
        {
            Assert.Contains(outsider, tick.Eligible);
            Assert.Contains(tick.Candidates, candidate => candidate.GoalId == outsider.Id);
            Assert.False(tick.Results.ContainsKey(outsider.Id.Value));
            Assert.DoesNotContain(tick.Progress, line => line.Contains("reason=PendingLanding", StringComparison.Ordinal));
        }

        var first = Apply(1);
        AssertHeld(first);
        Assert.Contains(first.Progress, line => line.StartsWith("ACCEPTANCE_TRAIN ", StringComparison.Ordinal) &&
            line.Contains("landing held at mutation boundary", StringComparison.Ordinal));
        var expires = resolution is "expired" or "expired-without-admission";
        if (expires)
        {
            now += TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1);
            var beforeExpiry = Apply(2);
            AssertHeld(beforeExpiry);
            Assert.DoesNotContain(beforeExpiry.Progress, line => line.StartsWith("PENDING_LANDING_HOLD_EXPIRED ", StringComparison.Ordinal));
            now += TimeSpan.FromSeconds(1);
        }
        else if (resolution == "landed")
            fixture.Driver.LandingMutationBlocker = null;
        else
            hasReceipt = false;

        if (resolution == "expired-without-admission")
        {
            noAdmission = true;
            hasReceipt = false;
        }
        var cleared = Apply(3);
        if (noAdmission)
        {
            Assert.Empty(observationGoalIds);
            Assert.Empty(cleared.Results);
            Assert.Empty(holds.HeldGoalIds);
        }
        else
            AssertCleared(cleared);
        if (expires)
        {
            Assert.Contains(cleared.Progress, line => line ==
                $"PENDING_LANDING_HOLD_EXPIRED tick=3 receipt={fixture.Receipt.ReceiptId} reason=hold-limit limitMinutes=30");
            if (!noAdmission)
                Assert.Contains(cleared.Progress, line => line.StartsWith("ACCEPTANCE_TRAIN ", StringComparison.Ordinal) &&
                    line.Contains("landing held at mutation boundary", StringComparison.Ordinal));
            now += TimeSpan.FromMinutes(1);
        }
        else if (resolution == "landed")
            Assert.Contains(cleared.Progress, line => line.StartsWith("ACCEPTANCE_TRAIN ", StringComparison.Ordinal) &&
                line.Contains("outcome=passed", StringComparison.Ordinal));
        // The same held landing must not restart its budget or repeat the expiry notification.
        noAdmission = false;
        hasReceipt = expires;
        var next = Apply(4);
        AssertCleared(next);
        Assert.DoesNotContain(next.Progress, line => line.StartsWith("PENDING_LANDING_HOLD_EXPIRED ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingLanding_NoReceiptOrDifferentMain_LeavesAdmissionUnchanged(bool hasReceipt)
    {
        var fixture = new MemoryFixture(includeOutsider: true)
        {
            Blocked = true,
            HasReceipt = hasReceipt,
            OutsiderMainRevision = hasReceipt ? new string('e', 40) : null
        };
        var tick = fixture.Tick(1);

        AssertPendingLandingCleared(fixture, tick);
        if (hasReceipt)
        {
            AssertReceiptMembersHeld(fixture, tick);
            Assert.Equal([fixture.Outsider!], tick.Eligible);
            Assert.Equal([fixture.Outsider!.Id], tick.Candidates.Select(candidate => candidate.GoalId));
        }
        else
        {
            Assert.Empty(tick.Results);
            Assert.Equal(fixture.AllGoals, tick.Eligible);
            Assert.Equal(fixture.AllGoals.Select(goal => goal.Id), tick.Candidates.Select(candidate => candidate.GoalId));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingLanding_ReceiptReleasedOrLanded_ReadmitsNonMember(bool releaseByLimit)
    {
        var fixture = new MemoryFixture(includeOutsider: true) { Blocked = true };
        var clearTick = releaseByLimit ? PassedMergeTrainReceiptHolds.PassedTrainReceiptHoldTickLimit : 2;
        for (var tick = 1; tick < clearTick; tick++)
        {
            var held = fixture.Tick(tick);
            AssertReceiptMembersHeld(fixture, held);
            AssertPendingLandingHeld(fixture, held);
        }
        if (!releaseByLimit) fixture.Blocked = false;

        var cleared = fixture.Tick(clearTick);

        AssertPendingLandingCleared(fixture, cleared);
        Assert.Contains(cleared.Progress, line => releaseByLimit
            ? line.StartsWith("TRAIN_RECEIPT_RELEASED ", StringComparison.Ordinal) &&
              line.Contains($"receipt={fixture.Receipt.ReceiptId} reason=hold-limit", StringComparison.Ordinal)
            : line.StartsWith("ACCEPTANCE_TRAIN ", StringComparison.Ordinal) &&
              line.Contains($"outcome=passed attempts=1 landings=3 receipt={fixture.Receipt.ReceiptId}", StringComparison.Ordinal));
        AssertPendingLandingCleared(fixture, fixture.Tick(clearTick + 1));
    }

    private static void AssertReceiptMembersHeld(MemoryFixture fixture, MemoryTick tick)
    {
        foreach (var goal in fixture.Goals)
        {
            var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(tick.Results[goal.Id.Value].Result.Outcome);
            Assert.Equal(ConductorHoldOwner.AcceptanceQueue, outcome.Owner);
            Assert.Contains("reason=PassedTrainReceiptHeld", outcome.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain(tick.Eligible, eligible => eligible.Id == goal.Id);
            Assert.DoesNotContain(tick.Candidates, candidate => candidate.GoalId == goal.Id);
        }
    }

    private static void AssertPendingLandingHeld(MemoryFixture fixture, MemoryTick tick)
    {
        var goal = fixture.Outsider!;
        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(tick.Results[goal.Id.Value].Result.Outcome);
        Assert.Equal(ConductorHoldOwner.AcceptanceQueue, outcome.Owner);
        Assert.Equal($"waiting for pending landing {fixture.Receipt.ReceiptId}", outcome.Reason);
        Assert.DoesNotContain(tick.Eligible, eligible => eligible.Id == goal.Id);
        Assert.DoesNotContain(tick.Candidates, candidate => candidate.GoalId == goal.Id);
        Assert.Single(tick.Progress.Where(line => line.StartsWith("ADMISSION ", StringComparison.Ordinal) &&
            line.Contains("result=held reason=PendingLanding", StringComparison.Ordinal) &&
            line.Contains($"receipt={fixture.Receipt.ReceiptId} goal={goal.Id.Value[..8]}", StringComparison.Ordinal)));
    }

    private static void AssertPendingLandingCleared(MemoryFixture fixture, MemoryTick tick)
    {
        var goal = fixture.Outsider!;
        Assert.Contains(goal, tick.Eligible);
        Assert.Contains(tick.Candidates, candidate => candidate.GoalId == goal.Id);
        Assert.False(tick.Results.ContainsKey(goal.Id.Value));
        Assert.DoesNotContain(tick.Progress, line => line.Contains("reason=PendingLanding", StringComparison.Ordinal));
    }

    [Fact]
    public void ReceiptDecline_MemberNotReady_RefusesEachMemberBeforeAdmission()
    {
        var fixture = new MemoryFixture(memberCount: 2) { Blocked = true };
        var lines = fixture.Tick(1).Progress;
        var receipt = fixture.Receipt;
        var facts = $"reason=MemberNotReady member={fixture.Goals[^1].Id.Value[..8]} readiness=OwnerReviewHold moved=none release=none";
        var declined = Assert.Single(fixture.EventLines("TRAIN_RECEIPT_DECLINED"));
        Assert.EndsWith(facts, declined);
        var refusals = fixture.EventLines("TRAIN_RECEIPT_MEMBER_REFUSED");
        Assert.Equal(receipt.Identity.Members.Select(member =>
            $"TRAIN_RECEIPT_MEMBER_REFUSED tick=1 train={receipt.Identity.Value} receipt={receipt.ReceiptId} " +
            $"goal={member.GoalId.Value[..8]} {facts}"), refusals);
        var firstAdmission = lines.FindIndex(line => line.StartsWith("ADMISSION ", StringComparison.Ordinal));
        Assert.True(firstAdmission > lines.IndexOf(declined) + refusals.Length);
        Assert.Equal(refusals, lines.Skip(lines.IndexOf(declined) + 1).Take(refusals.Length));
    }

    [Fact]
    public void ReceiptDecline_UnresolvedMain_ReportsReceiptAndGoal()
    {
        var fixture = new MemoryFixture { MissingMain = true };
        fixture.Tick(1);
        var lines = fixture.EventLines("TRAIN_RECEIPT_DECLINED");
        Assert.Equal(fixture.Goals.Length, lines.Length);
        foreach (var goal in fixture.Goals)
            Assert.Contains(lines, line => line.Contains(
                $"receipt={fixture.Receipt.ReceiptId} reason=UnresolvedMain goal={goal.Id.Value[..8]}", StringComparison.Ordinal));
        Assert.Empty(fixture.LandingRequests);
    }

    [Fact]
    public void ReceiptDecline_EarlierSelectionKept_ReportsKeptReceipt()
    {
        var fixture = new MemoryFixture();
        fixture.AdditionalReceipt = fixture.Receipt with { ReceiptId = "second-receipt" };
        fixture.Tick(1);
        Assert.Contains($"receipt=second-receipt reason=EarlierSelectionKept kept={fixture.Receipt.ReceiptId}",
            Assert.Single(fixture.EventLines("TRAIN_RECEIPT_DECLINED")));
        Assert.Single(fixture.LandingRequests);
    }

    [Fact]
    public void ReceiptDecline_SuppressedPair_ReportsPair()
    {
        var fixture = new MemoryFixture();
        var members = fixture.Receipt.Identity.Members;
        GateReadyCandidateProjection Projection(GoalId id) =>
            Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
                fixture.Project(fixture.Goals.Single(goal => goal.Id == id))).Projection;
        var first = members[0].GoalId;
        var second = members[1].GoalId;
        fixture.Suppressed.Add(GroupedPairFingerprint.Compute(Projection(first), Projection(second)));
        fixture.Tick(1);
        Assert.Contains($"receipt={fixture.Receipt.ReceiptId} reason=SuppressedPair pair={first.Value[..8]},{second.Value[..8]}",
            Assert.Single(fixture.EventLines("TRAIN_RECEIPT_DECLINED")));
        Assert.Empty(fixture.LandingRequests);
    }

    [Fact]
    public void ReceiptDecline_IdentityCheckFailed_ReportsMembers()
    {
        var fixture = new MemoryFixture { CurrentIdentity = false };
        fixture.Tick(1);
        var line = Assert.Single(fixture.EventLines("TRAIN_RECEIPT_DECLINED"));
        Assert.Contains($"receipt={fixture.Receipt.ReceiptId} reason=IdentityCheckFailed", line);
        foreach (var goal in fixture.Goals)
            Assert.Contains($"{goal.Id.Value[..8]}:{fixture.Revisions[goal.Id]}", line);
        Assert.Empty(fixture.LandingRequests);
    }

    [Fact]
    public void SeniorityBlock_DeclinesEachWaitingReceiptWithoutCountingUnusedPass()
    {
        using var fixture = CreatePassedTrain();
        var store = Assert.IsType<MergeTrainAcceptanceStore>(fixture.Driver.MergeTrainReceiptStore);
        var identity = fixture.Receipt.Identity;
        var second = store.SaveGateReceipt(fixture.Receipt with
        {
            ReceiptId = "second-waiting-receipt",
            Identity = MergeTrainIdentity.Create(identity.Members, identity.ObservedMainRevision,
                identity.TrainTreeRevision, "second-manifest")
        });
        var holds = new PassedMergeTrainReceiptHolds();
        var senior = fixture.Goals[0].Id;
        for (var tick = 1; tick <= 12; tick++)
        {
            var lines = new List<string>();
            PassedMergeTrainReceiptAdmission.DeclineWaiting(store, holds, senior, drainAdmissionOnly: false, tick, lines, (line, list) => list.Add(line));
            Assert.Equal(2, lines.Count(line => line.StartsWith("TRAIN_RECEIPT_DECLINED ", StringComparison.Ordinal)));
            Assert.Equal(2 * identity.Members.Count, lines.Count(line => line.StartsWith("TRAIN_RECEIPT_MEMBER_REFUSED ", StringComparison.Ordinal)));
            foreach (var receipt in new[] { fixture.Receipt, second })
                Assert.Contains(lines, line => line.StartsWith($"TRAIN_RECEIPT_DECLINED tick={tick} ", StringComparison.Ordinal) &&
                    line.Contains($"receipt={receipt.ReceiptId} reason=SeniorityBlock senior={senior.Value[..8]}", StringComparison.Ordinal));
        }
        AssertUnusedExpiry(store, holds, fixture.Receipt, $"SeniorityBlock senior={senior.Value[..8]}");
    }

    [Fact]
    public void UnusedExpiry_CarriesLastDeclineReason()
    {
        using var fixture = CreatePassedTrain();
        var store = Assert.IsType<MergeTrainAcceptanceStore>(fixture.Driver.MergeTrainReceiptStore);
        var holds = new PassedMergeTrainReceiptHolds();
        for (var index = 0; index < fixture.Goals.Length; index++)
            PassedMergeTrainReceiptAdmission.DeclineWaiting(store, holds, fixture.Goals[index].Id, drainAdmissionOnly: false,
                index + 1, [], (_, _) => { });
        AssertUnusedExpiry(store, holds, fixture.Receipt, $"SeniorityBlock senior={fixture.Goals[^1].Id.Value[..8]}");
    }

    [Fact]
    public void UnusedExpiry_WithoutDecline_ReportsNoDeclineRecorded()
    {
        using var fixture = CreatePassedTrain();
        var store = Assert.IsType<MergeTrainAcceptanceStore>(fixture.Driver.MergeTrainReceiptStore);
        AssertUnusedExpiry(store, new(), fixture.Receipt, "Unobserved \"receipt not offered to this admission pass\"");
    }

    [Theory]
    [InlineData("existing", "MemberDecidedThisTick", "Defer", "receipt-admission", "next-pass")]
    [InlineData("senior", "SeniorityBlock", "Defer", "bypass-seniority", "senior-resolves")]
    [InlineData("stale", "StaleMember", "Retire", "merge-train-gate", "replacement-receipt")]
    [InlineData("missing", "MissingMember", "Retire", "membership-reconciliation", "membership-reconciled")]
    [InlineData("none", "NotSelected", "Defer", "receipt-admission", "next-eligible-selection")]
    [InlineData("main", "StaleMain", "Retire", "merge-train-gate", "replacement-receipt")]
    [InlineData("drain", "DrainAdmissionOnly", "Suppressed", "drain", "drain-exit")]
    public void AdmissionPass_RecordsOneDecisionPerWaitingReceipt(string scenario, string reason, string kind,
        string owner, string wake)
    {
        using var fixture = CreatePassedTrain();
        var store = Assert.IsType<MergeTrainAcceptanceStore>(fixture.Driver.MergeTrainReceiptStore);
        var snapshot = store.ReadWaitingPassedReceipts();
        Assert.NotEmpty(snapshot);
        var holds = new PassedMergeTrainReceiptHolds();
        RunAdmissionPass(fixture, store, holds, scenario, 1, []);
        foreach (var receipt in snapshot)
        {
            var wait = Assert.IsType<MergeTrainReceiptTransitions.Wait>(store.ReadReceiptWait(receipt.Identity.Value));
            var decision = Assert.IsType<MergeTrainReceiptTransitions.PassDecision>(wait.LastDecision);
            Assert.NotEqual(Guid.Empty, decision.Pass);
            Assert.Equal(decision.Pass, Assert.Single(wait.DecidedPasses!));
            Assert.StartsWith(reason + " ", decision.Reason, StringComparison.Ordinal);
            Assert.Equal(kind, decision.Kind.ToString());
            Assert.Equal(owner, decision.Owner);
            Assert.Equal(wake, decision.Wake);
            if (scenario == "drain") Assert.Empty(wait.CountedPasses ?? []);
            else Assert.Equal(decision.Pass, Assert.Single(wait.CountedPasses!));
        }
    }

    [Fact]
    public void SoloStartInSamePass_Replay54d11b73_RecordsDecisionEveryPass()
    {
        using var fixture = CreatePassedTrain();
        var store = Assert.IsType<MergeTrainAcceptanceStore>(fixture.Driver.MergeTrainReceiptStore);
        var holds = new PassedMergeTrainReceiptHolds();
        var train = fixture.Receipt.Identity.Value;
        var expected = $"MemberDecidedThisTick member={fixture.Goals[0].Id.Value[..8]}";
        var passes = new HashSet<Guid>();
        var lines = new List<string>();
        for (var tick = 1; tick <= 10; tick++)
        {
            RunAdmissionPass(fixture, store, holds, "existing", tick, lines);
            var wait = store.ReadReceiptWait(train)!;
            var decision = wait.LastDecision!;
            Assert.True(passes.Add(decision.Pass));
            Assert.Equal(tick, wait.DecidedPasses!.Count);
            Assert.Equal(MergeTrainReceiptTransitions.DecisionKind.Defer, decision.Kind);
            Assert.Equal(expected, decision.Reason);
            Assert.Equal("receipt-admission", decision.Owner);
            Assert.Equal("next-pass", decision.Wake);
            if (tick < 10) Assert.Null(store.TryReadInvalidation(train));
        }
        Assert.Contains(expected, store.TryReadInvalidation(train)!.Detail, StringComparison.Ordinal);
        Assert.Single(lines, line => line.StartsWith("TRAIN_RECEIPT_EXPIRED ", StringComparison.Ordinal) &&
            line.Contains($"lastDecline={expected}", StringComparison.Ordinal));
    }

    private static void RunAdmissionPass(Fixture fixture, MergeTrainAcceptanceStore store,
        PassedMergeTrainReceiptHolds holds, string scenario, int tick, List<string> lines)
    {
        var selection = ProjectTrainSelection(fixture.Driver, fixture.Goals);
        var candidates = selection.Members.Select(member => new ConductorSpeculativeAcceptanceCandidate(
            member.GoalId, new GateReadyCandidateProjectionResult.Ready(member))).ToArray();
        var results = new Dictionary<string, ParallelLandingOutcome>();
        if (scenario is "stale" or "main")
        {
            // A blocked observation reports movement only for a previously held receipt.
            var identity = fixture.Receipt.Identity;
            var original = identity.Members.ToDictionary(member => member.GoalId,
                member => (string?)member.CandidateRevision);
            holds.BeginPass();
            holds.Observe(fixture.Receipt, new(identity.ObservedMainRevision, original,
                new HashSet<GoalId> { fixture.Goals[^1].Id }, "main"));
        }
        if (scenario == "existing")
        {
            var id = fixture.Goals[0].Id.Value;
            results[id] = new(new ConductorAdvanceResult(id, id[..8], "Permissive",
                new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "solo-start")), SlotIndex: 0);
        }
        var operations = new PassedMergeTrainReceiptAdmission.Operations(
            (_, _, _, blocked, _, _, _) =>
            {
                if (scenario == "existing") return [(selection, fixture.Receipt)];
                if (scenario is "stale" or "main")
                {
                    var identity = fixture.Receipt.Identity;
                    var revisions = identity.Members.ToDictionary(member => member.GoalId,
                        member => (string?)member.CandidateRevision);
                    if (scenario == "stale") revisions[fixture.Goals[0].Id] = new string('a', 40);
                    blocked(fixture.Receipt, new(scenario == "main" ? new string('b', 40) : identity.ObservedMainRevision,
                        revisions, new HashSet<GoalId> { fixture.Goals[^1].Id }, "main"));
                }
                return [];
            },
            (goal, _) => candidates.Single(item => item.GoalId == goal.Id).ProjectionResult,
            (_, _, _) => throw new InvalidOperationException("Unexpected receipt landing."), ReceiptStore: store);
        PassedMergeTrainReceiptAdmission.Apply(operations, ConductorAutonomyPolicy.Permissive,
            fixture.Goals, candidates, scenario == "missing" ? fixture.Goals[1..] : fixture.Goals, results,
            tick, [], holds, [], lines.Add, (line, _) => lines.Add(line),
            (_, _) => throw new InvalidOperationException("Unexpected admission hold."),
            senior: scenario == "senior" ? fixture.Goals[0].Id : null, drainAdmissionOnly: scenario == "drain");
    }

    [Fact]
    public void UnusedExpiry_ReopenedStoreAndFreshHolds_CarryPersistedDecision()
    {
        using var fixture = CreatePassedTrain();
        var database = Path.Combine(OrchestratorWorkspace.ForDirectory(fixture.Repo).OrchestratorDirectory,
            "merge-train-acceptance.db");
        var train = fixture.Receipt.Identity.Value;
        var original = new MergeTrainAcceptanceStore(database);
        RunAdmissionPass(fixture, original, new(), "senior", 1, []);
        var first = original.ReadReceiptWait(train)!.LastDecision!;
        Assert.Equal($"SeniorityBlock senior={fixture.Goals[0].Id.Value[..8]}", first.Reason);
        var reopened = new MergeTrainAcceptanceStore(database);
        var fresh = new PassedMergeTrainReceiptHolds();
        var lines = new List<string>();
        for (var tick = 2; tick <= 10; tick++)
        {
            fresh.BeginPass();
            fresh.Reconcile(reopened, [], [], lines.Add);
        }
        var expired = new MergeTrainAcceptanceStore(database);
        Assert.Equal(first, expired.ReadReceiptWait(train)!.LastDecision);
        var invalidation = expired.TryReadInvalidation(train)!;
        Assert.Equal(MergeTrainInvalidationReason.UnusedPassedExpired, invalidation.Reason);
        Assert.Contains(first.Reason, invalidation.Detail, StringComparison.Ordinal);
        Assert.Single(lines, line => line.StartsWith("TRAIN_RECEIPT_EXPIRED ", StringComparison.Ordinal) &&
            line.Contains($"lastDecline={first.Reason}", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("no decline recorded", StringComparison.Ordinal));
    }

    private static void AssertUnusedExpiry(MergeTrainAcceptanceStore store, PassedMergeTrainReceiptHolds holds,
        MergeTrainReceipt receipt, string expected)
    {
        var events = new List<string>();
        for (var tick = 1; tick < MergeTrainReceiptTransitions.UnusedPassedTickLimit; tick++)
        {
            holds.BeginPass();
            holds.Reconcile(store, [], [], events.Add);
            Assert.Null(store.TryReadInvalidation(receipt.Identity.Value));
            Assert.Empty(events);
        }
        holds.BeginPass();
        holds.Reconcile(store, [], [], events.Add);
        Assert.Equal(MergeTrainInvalidationReason.UnusedPassedExpired, store.TryReadInvalidation(receipt.Identity.Value)?.Reason);
        Assert.Single(events, line => line.StartsWith($"TRAIN_RECEIPT_EXPIRED train={receipt.Identity.Value} " +
            $"receipt={receipt.ReceiptId} invalidation=UnusedPassedExpired lastDecline={expected}", StringComparison.Ordinal));
        var expiry = events.FindIndex(line => line.StartsWith(
            $"TRAIN_RECEIPT_EXPIRED train={receipt.Identity.Value} ", StringComparison.Ordinal));
        var refusals = receipt.Identity.Members.Select(member =>
            $"TRAIN_RECEIPT_MEMBER_REFUSED train={receipt.Identity.Value} receipt={receipt.ReceiptId} " +
            $"goal={member.GoalId.Value[..8]} reason=UnusedPassedExpired lastDecline={expected}").ToArray();
        Assert.Equal(refusals, events.Skip(expiry + 1).Take(refusals.Length));
        Assert.Equal(refusals, events.Where(line => line.StartsWith(
            $"TRAIN_RECEIPT_MEMBER_REFUSED train={receipt.Identity.Value} ", StringComparison.Ordinal)));
        holds.BeginPass();
        holds.Reconcile(store, [], [], events.Add);
        Assert.Empty(store.ReadWaitingPassedReceipts());
        Assert.Equal(events.Count, events.Distinct().Count());
    }

    private sealed record MemoryTick(Goal[] Eligible, ConductorSpeculativeAcceptanceCandidate[] Candidates,
        Dictionary<string, ParallelLandingOutcome> Results, List<string> Progress);

    // Only external observation and landing are substituted. Selector, tick budget,
    // exclusion reasons, event emission and admission filtering execute production code.
    private sealed class MemoryFixture
    {
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal[] Goals { get; }
        internal Goal? Outsider { get; }
        internal Goal[] AllGoals => Outsider is { } outsider ? [.. Goals, outsider] : Goals;
        internal MergeTrainReceipt Receipt { get; }
        internal MergeTrainReceipt? AdditionalReceipt { get; set; }
        internal PassedMergeTrainReceiptHolds Holds { get; } = new();
        internal Dictionary<GoalId, string> Revisions { get; } = [];
        internal string MainRevision { get; set; } = new string('a', 40);
        internal string? OutsiderMainRevision { get; set; }
        internal bool HasReceipt { get; set; } = true;
        internal bool MissingMain { get; set; }
        internal bool CurrentIdentity { get; set; } = true;
        internal HashSet<string> Suppressed { get; } = [];
        internal bool Blocked { get; set; }
        internal bool OmitOutsiderCandidate { get; set; }
        internal List<ConductorMergeTrainSelection> LandingRequests { get; } = [];
        private readonly List<string> _events = [];
        private readonly HashSet<string> _reportedStale = [];

        internal MemoryFixture(bool includeOutsider = false, int memberCount = 3)
        {
            Goals = Enumerable.Range(0, memberCount).Select(index =>
                CreateCompletedGoal(Kernel, $"Memory receipt member {index}", "in-memory")).ToArray();
            if (includeOutsider)
                Outsider = CreateCompletedGoal(Kernel, "Memory non-member", "in-memory");
            foreach (var goal in AllGoals)
            {
                Revisions[goal.Id] = new string('b', 40);
                Kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                {
                    AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
                });
                Kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                    "test", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: Revisions[goal.Id]);
            }
            var selection = new ConductorMergeTrainSelection(Goals.Select(goal =>
                ((GateReadyCandidateProjectionResult.Ready)Project(goal)).Projection).ToArray());
            var members = selection.BindMembers().Select(member => member.WithRebasedHead(new string('c', 40))).ToArray();
            Receipt = new MergeTrainReceipt("memory-passed-receipt",
                MergeTrainIdentity.Create(members, MainRevision, new string('c', 40), "memory-manifest"),
                MergeTrainGateOutcome.Passed, DateTimeOffset.UnixEpoch, 0, [], 0, []);
        }

        internal GateReadyCandidateProjectionResult Project(Goal goal) => MissingMain || (Blocked && goal.Id == Goals[^1].Id)
            ? new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.OwnerReviewHold)
            : new GateReadyCandidateProjectionResult.Ready(new GateReadyCandidateProjection(
                goal.Id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied,
                ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
                [$"src/{goal.Id.Value}.cs"], [$"resource:{goal.Id.Value}"],
                new GateReadyMergeEvidence(Revisions[goal.Id],
                    goal.Id == Outsider?.Id ? OutsiderMainRevision ?? MainRevision : MainRevision,
                    GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));

        internal ConductorSpeculativeAcceptanceCandidate[] Candidates() => AllGoals
            .Where(goal => goal.Status == GoalStatus.Verified)
            .Where(goal => !OmitOutsiderCandidate || goal.Id != Outsider?.Id)
            .Select(goal => new ConductorSpeculativeAcceptanceCandidate(goal.Id, Project(goal))).ToArray();

        internal IReadOnlyList<(ConductorMergeTrainSelection Selection, MergeTrainReceipt Receipt)> Find(
            IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates, IReadOnlySet<string> ineligible,
            Action<MergeTrainReceipt, string> stale,
            Action<MergeTrainReceipt, PassedMergeTrainReceiptHolds.Observation> blocked,
            IReadOnlyList<Goal> scopedGoals, IReadOnlySet<GoalId> observed,
            Func<Goal, (string?, string?)>? heads = null,
            Func<GoalId, IReadOnlyList<MergeTrainReceipt>>? receipts = null,
            Action<MergeTrainReceipt, PassedMergeTrainReceiptSelector.Decline>? declined = null) =>
            PassedMergeTrainReceiptSelector.Find(candidates, ineligible, stale, blocked, scopedGoals, observed,
                heads ?? (goal => (Revisions[goal.Id], MissingMain ? null : MainRevision)), Goals,
                receipts ?? (goalId => HasReceipt && goalId != Outsider?.Id
                    ? AdditionalReceipt is { } additional ? [Receipt, additional] : [Receipt]
                    : []), () => Suppressed,
                (selection, receipt) => CurrentIdentity && selection.Members.Select(member => member.GoalId)
                    .SequenceEqual(receipt.Identity.Members.Select(member => member.GoalId)), Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, declined);

        internal MemoryTick Tick(int tick)
        {
            var results = new Dictionary<string, ParallelLandingOutcome>();
            var progress = new List<string>();
            void Record(string line) { progress.Add(line); _events.Add(line); }
            var operations = new PassedMergeTrainReceiptAdmission.Operations(
                (candidates, ineligible, stale, blocked, scopedGoals, observed, declined) =>
                    Find(candidates, ineligible, stale, blocked, scopedGoals, observed, declined: declined),
                (goal, _) => Project(goal),
                (selection, _, _) =>
                {
                    LandingRequests.Add(selection);
                    // Stand in for the external landing mutation; the admission pass still
                    // selects the passed receipt and accounts for every member result.
                    foreach (var member in selection.Members)
                    {
                        var goal = Goals.Single(goal => goal.Id == member.GoalId);
                        foreach (var obligation in goal.OutstandingCriterionEvidenceObligations.ToArray())
                        {
                            Kernel.RecordCriterionEvidence(goal.Id, obligation.Id, CriterionEvidenceOwner.Acceptance,
                                member.CandidateRevision, Receipt.ReceiptId, CriterionEvidenceScopes.FullAcceptanceGate,
                                true, "In-memory landing boundary");
                        }
                        Kernel.CompleteGoal(goal.Id, "In-memory landing boundary");
                    }
                    return new ConductorMergeTrainRunResult(Receipt,
                        selection.Members.ToDictionary(member => member.GoalId.Value, member =>
                            Result(member.GoalId, new ConductorAdvanceOutcome.Done(GoalLifecycleState.CleanedUp))),
                        [], $"outcome=passed attempts=1 landings=3 receipt={Receipt.ReceiptId}");
                });
            var admission = PassedMergeTrainReceiptAdmission.Apply(operations, ConductorAutonomyPolicy.Permissive,
                AllGoals.Where(goal => goal.Status == GoalStatus.Verified).ToArray(), Candidates(), AllGoals,
                results, tick, [], Holds, _reportedStale, Record, (line, _) => Record(line),
                (goal, reason) => Result(goal.Id, new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, reason)
                {
                    Owner = ConductorHoldOwner.AcceptanceQueue
                }));
            return new(admission.Eligible, admission.Candidates, results, progress);
        }

        private static ConductorAdvanceResult Result(GoalId id, ConductorAdvanceOutcome outcome) =>
            new(id.Value, id.Value[..8], "Permissive", outcome);

        internal string[] EventLines(string tag) => _events.Where(line =>
            line.StartsWith(tag + " ", StringComparison.Ordinal)).ToArray();

        internal void AssertHeld(MemoryTick tick, int heldTicks, string reason = "OwnerReviewHold")
        {
            var line = Assert.Single(tick.Progress.Where(line => line.StartsWith("TRAIN_RECEIPT_HELD ", StringComparison.Ordinal)));
            Assert.StartsWith($"TRAIN_RECEIPT_HELD tick={heldTicks} train={Receipt.Identity.Value} ", line);
            Assert.Contains($"receipt={Receipt.ReceiptId} member={Goals[2].Id.Value[..8]} reason={reason} heldTicks={heldTicks}", line);
            foreach (var goal in Goals)
            {
                Assert.Contains(tick.Progress, line => line.StartsWith("ADMISSION ", StringComparison.Ordinal) &&
                    line.Contains("reason=PassedTrainReceiptHeld", StringComparison.Ordinal) &&
                    line.Contains($"goal={goal.Id.Value[..8]}", StringComparison.Ordinal));
                Assert.True(tick.Results[goal.Id.Value].Result.IsHeld);
                Assert.Equal(GoalStatus.Verified, goal.Status);
            }
            Assert.Empty(LandingRequests);
        }
    }
    private Fixture CreatePassedTrain(bool materializeReceipt = false)
    {
        output.WriteLine("RECEIPT_HOLD_PHASE setup=repository-start");
        var paths = new[]
        {
            "tests/Mcg.AgentOrchestrator.Core.Tests/HeldFirst.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/HeldSecond.cs",
            "tests/Mcg.AgentOrchestrator.Dashboard.Tests/HeldThird.cs"
        };
        var copy = template.Copy("receipt-hold", 3, (preparedRepo, ids) =>
        {
            Directory.CreateDirectory(Path.Combine(preparedRepo, "config"));
            File.WriteAllText(Path.Combine(preparedRepo, "config", "acceptance-manifest.json"), FakeAcceptanceManifest);
            RunGit(preparedRepo, "add", "config/acceptance-manifest.json");
            // Keep the common fixture setup in the seed commit, before any member branches exist.
            RunGit(preparedRepo, "commit", "--amend", "--no-edit");
            for (var index = 0; index < ids.Length; index++)
                CreateWorktreeCandidate(preparedRepo, ids[index], paths[index], $"member {index}");
        });
        var repo = copy.Repo;
        output.WriteLine("RECEIPT_HOLD_PHASE setup=repository-ready");
        var kernel = new AgentOrchestratorKernel();
        var goals = paths.Select((path, index) =>
        {
            output.WriteLine($"RECEIPT_HOLD_PHASE setup=member-start member={index}");
            var goal = copy.CreateCompletedGoal(kernel, index, $"Held train {index}");
            var candidate = copy.Revisions[index];
            kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
            {
                AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
            });
            kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                "test", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: candidate);
            output.WriteLine($"RECEIPT_HOLD_PHASE setup=member-ready member={index}");
            return goal;
        }).ToArray();
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        var verifier = new SequenceAcceptanceVerifier([]);
        var cleanup = CreateIsolatedCleanupContext(repo);
        var driver = new ConductorDriver(kernel, workspace, verifier,
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
            runAcceptanceAttemptsInCurrentProcess: true, cleanupHooks: cleanup.Hooks);
        var selection = ProjectTrainSelection(driver, goals);
        // Seed the passed gate boundary; the readiness scenario needs the actual train tree
        // and effective plan so the existing receipt-only landing path can replay it.
        var main = selection.Members[0].MainRevision;
        var bound = selection.BindMembers(id => kernel.GetGoal(id).AuthoritativeBrief.Version);
        var members = bound.Select(member => member.WithRebasedHead(member.CandidateRevision)).ToArray();
        var identity = MergeTrainIdentity.Create(members, main,
            RunGitOutput(repo, "rev-parse", "main^{tree}").Trim(), "held-train-fixture");
        if (materializeReceipt)
        {
            output.WriteLine("RECEIPT_HOLD_PHASE setup=materialization-start");
            using var train = GoalWorktrees.CreateMergeTrainWorkspace(repo, main, bound, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, cleanup.Hooks);
            Assert.Empty(train.Ejections);
            Assert.Equal(3, train.Members.Count);
            var changedFiles = train.Members.SelectMany(member => member.LandingPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var manifest = ((IGoalAcceptanceVerifier)verifier).ComputeEffectivePlanIdentity(train.Path, changedFiles);
            identity = MergeTrainIdentity.Create(train.Members, main, train.TreeRevision, manifest);
            Assert.NotEqual(RunGitOutput(repo, "rev-parse", "main^{tree}").Trim(), train.TreeRevision);
            output.WriteLine("RECEIPT_HOLD_PHASE setup=materialization-ready");
        }
        var seeded = new MergeTrainReceipt("held-train-fixture-receipt",
            identity,
            MergeTrainGateOutcome.Passed, DateTimeOffset.UnixEpoch, 0, [], 0,
            [WritePassingTrx(workspace.OrchestratorDirectory, "held-train-green.trx")], ValidForLanding: true);
        var store = new MergeTrainAcceptanceStore(
            Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        store.SaveGateReceipt(seeded);
        var receipt = Assert.Single(store.ReadPassedReceiptsForGoal(goals[0].Id));
        Assert.Equal(3, receipt.Identity.Members.Count);
        Assert.All(receipt.Identity.Members, member =>
        {
            Assert.NotNull(member.BriefVersion);
            Assert.Equal(kernel.GetGoal(member.GoalId).AuthoritativeBrief.Version, member.BriefVersion);
        });
        Assert.Equal(MergeTrainGateOutcome.Passed, receipt.Outcome);
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        Assert.Equal(0, verifier.RunCount);
        Assert.Empty(driver.GetActiveCohortGateMemberGoalIds());
        var pending = new BackgroundGateStartHarness();
        pending.Capture(driver);
        output.WriteLine($"RECEIPT_HOLD_PHASE setup=ready receipt={receipt.ReceiptId}");
        return new(repo, kernel, goals, driver, verifier, receipt, pending, output.WriteLine);
    }

    private sealed record Fixture(string Repo, AgentOrchestratorKernel Kernel, Goal[] Goals,
        ConductorDriver Driver, SequenceAcceptanceVerifier Verifier, MergeTrainReceipt Receipt,
        BackgroundGateStartHarness Pending, Action<string> Trace) : IDisposable
    {
        private string LogPath => Path.Combine(Repo, "held-conduct.jsonl");

        internal ConductorBatchLoop CreateLoop() => new ConductorBatchLoop(
            conductEventLogWriter: new ConductEventLogWriter(LogPath),
            janitorialPhaseProbe: phase => Trace($"RECEIPT_HOLD_PHASE loop={phase}"))
            .WithStepProbe(step => Trace($"RECEIPT_HOLD_PHASE step={step} completed=true"));

        internal void Run(ConductorBatchLoop loop, int count, Action<BatchTickSummary> onTick)
        {
            AdmissionFactsTestData.Warm(Driver, Kernel);
            var observedEventCount = File.Exists(LogPath) ? File.ReadAllLines(LogPath).Length : 0;
            Trace($"RECEIPT_HOLD_PHASE loop=start requestedTicks={count}");
            loop.Run(Kernel, Driver, ConductorAutonomyPolicy.Permissive,
                Path.Combine(Repo, "stop-does-not-exist"), maxIterations: count,
                watchInterval: TimeSpan.FromSeconds(1), sleepFunc: _ => false, onTick: tick =>
                {
                    Trace($"RECEIPT_HOLD_PHASE tick={tick.Tick} callback=start");
                    // Retain the loop's measured phase costs in the TRX, including a timed-out
                    // run whose temporary repository and conduct log are later cleaned up.
                    // These measurements are diagnostic only; assertions remain tick-based.
                    foreach (var timing in (tick.ProgressLines ?? []).Where(line =>
                                 line.StartsWith("PHASE_TIMING ", StringComparison.Ordinal)))
                    {
                        Trace($"RECEIPT_HOLD_PHASE timing={timing}");
                    }
                    // Release and stale events are emitted directly, outside the tick summary.
                    // Observe their actual JSON details once per tick, retaining duplicates so
                    // the existing exact-value and single-event assertions still detect faults.
                    var events = File.ReadAllLines(LogPath);
                    var receiptEvents = events.Skip(observedEventCount).Select(line =>
                    {
                        using var document = JsonDocument.Parse(line);
                        var kind = document.RootElement.GetProperty("eventKind").GetString();
                        return kind is "train-receipt-released" or "train-receipt-stale"
                            ? document.RootElement.GetProperty("detail").GetString()!
                            : null;
                    }).OfType<string>().ToArray();
                    observedEventCount = events.Length;
                    onTick(tick with { ProgressLines = (tick.ProgressLines ?? []).Concat(receiptEvents).ToArray() });
                    if (tick.Tick < count) AdmissionFactsTestData.Warm(Driver, Kernel);
                    Trace($"RECEIPT_HOLD_PHASE tick={tick.Tick} callback=returned");
                });
            Trace("RECEIPT_HOLD_PHASE loop=returned");
        }

        internal void SetBlocked(bool blocked)
        {
            var member = Receipt.Identity.Members.Single(member => member.GoalId == Goals[2].Id);
            if (blocked)
            {
                // An operator evidence gap only excludes grouped admission and still allows a solo
                // gate. Use the existing owner-review hold to keep this member Verified across ticks.
                string[] checks = ["owner-protected configuration"];
                Kernel.RecordAcceptanceFailure(Goals[2].Id, checks, member.CandidateRevision,
                    Receipt.Identity.ObservedMainRevision);
                var failure = Goals[2].LatestAcceptanceFailure!;
                GoalOperationJournal.OwnerReviewHoldEntered(Repo, Goals[2], member.CandidateRevision,
                    Receipt.Identity.ObservedMainRevision,
                    new OwnerReviewHoldReceipt(null, failure.OccurredAt, "Waiting for owner review."), checks);
                Assert.Equal(GateReadyCandidateExclusionReason.OwnerReviewHold,
                    Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(
                        Driver.ProjectGateReadyCandidate(Goals[2], ConductorAutonomyPolicy.Permissive)).Reason);
                Assert.Null(Driver.TryBuildParallelAcceptanceCandidate(Goals[2],
                    ConductorAutonomyPolicy.Permissive, 0, out _));
            }
            else
            {
                Kernel.ClearAcceptanceFailure(Goals[2].Id);
                Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
                    Driver.ProjectGateReadyCandidate(Goals[2], ConductorAutonomyPolicy.Permissive));
            }
        }

        internal string[] EventLines(string tag) => File.ReadAllLines(LogPath)
            .Where(line => line.Contains(tag + " ", StringComparison.Ordinal)).ToArray();

        internal void AssertHeld(BatchTickSummary tick, int heldTicks)
        {
            var progress = tick.ProgressLines ?? [];
            var line = Assert.Single(progress.Where(line => line.StartsWith("TRAIN_RECEIPT_HELD ", StringComparison.Ordinal)));
            Assert.StartsWith($"TRAIN_RECEIPT_HELD tick={heldTicks} train={Receipt.Identity.Value} ", line);
            Assert.Contains($"receipt={Receipt.ReceiptId} member={Goals[2].Id.Value[..8]} " +
                $"reason=OwnerReviewHold heldTicks={heldTicks}", line);
            foreach (var goal in Goals.Take(2))
            {
                Assert.Contains(progress, line => line.StartsWith("ADMISSION ", StringComparison.Ordinal) &&
                    line.Contains("reason=PassedTrainReceiptHeld", StringComparison.Ordinal) &&
                    line.Contains($"goal={goal.Id.Value[..8]}", StringComparison.Ordinal));
            }
            Assert.Equal(0, Verifier.RunCount);
            Assert.Equal(0, Pending.StartCount);
            Assert.All(Goals, goal =>
            {
                Assert.Equal(GoalStatus.Verified, goal.Status);
                Assert.False(Driver.ParallelAcceptanceAttemptCoordinator.HasLiveAttempt(goal.Id.Value));
            });
        }

        public void Dispose()
        {
            Trace("RECEIPT_HOLD_PHASE cleanup=start");
            DeleteDirectory(Repo);
            Trace("RECEIPT_HOLD_PHASE cleanup=returned");
        }
    }
}
