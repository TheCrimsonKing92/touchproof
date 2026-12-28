using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

public sealed class FreshFindingEvidenceConductorTests
{
    [Fact]
    public void QualifiedContinuation_WaitsForDistinctAdvisoryRequests()
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false, advisoryReviewSiblings: true);
        var receipt = fixture.Receipt();
        fixture.Attach(receipt);
        Assert.True(fixture.Select(out var continuation, out var diagnostic), diagnostic);
        Assert.Equal(FreshFindingEvidenceFixture.FindingId, Assert.Single(continuation!.Selections).FindingId);
        var executions = new List<string>();
        void Run(string request)
        {
            Assert.Equal(0, fixture.Launches);
            Assert.Null(fixture.Reviewer.FindingEvidenceReviewContinuation);
            executions.Add(request);
        }

        var first = fixture.Driver(Run).AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.IsType<ConductorAdvanceOutcome.Held>(first.Outcome);
        Assert.Contains("OtherTests", Assert.Single(executions));
        Assert.Empty(fixture.Causes);
        Assert.Equal(0, fixture.Launches);

        fixture.Reload();
        fixture.Driver(Run).AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(2, executions.Count);
        Assert.Contains("ThirdTests", executions[1]);
        Assert.Equal(1, fixture.Launches);
        Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
        var delivered = Assert.IsType<FindingEvidenceReviewContinuation>(fixture.Reviewer.LastDispatch!.FindingEvidenceReviewContinuation);
        Assert.Equal(receipt.ReceiptId, Assert.Single(delivered.Selections).ReceiptId);
        var summary = ClosingSummary(fixture.Goal);
        Assert.Equal(1, summary.CoalescedSelectionCount);
        Assert.Equal(1, summary.ReviewerCallsAvoided);
        Assert.Equal(1, summary.PaidVerificationCallsAvoided);
        var witness = Assert.Single(summary.EligibilityWitnesses);
        Assert.Equal(receipt.ReceiptId, witness.ReceiptId);
        Assert.Equal(AgentRole.Reviewer, witness.Role);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TesterReceiptClosureRetainsOriginAndResumesReviewer(bool reload)
    {
        using var fixture = new FreshFindingEvidenceFixture(unresolvedTesterFinding: true);
        fixture.ReexecuteTesterAfterVerdict(needsClosure: true);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);
        var receipt = fixture.Receipt();
        fixture.Attach(receipt);
        var origin = fixture.Tester.LastVerification!;
        var driver = fixture.Driver();
        Assert.True(FindingReceiptClosureDiagnosis.Evaluate(fixture.Goal, fixture.Tester,
            FreshFindingEvidenceFixture.Candidate).IsClosable);

        driver.BuildReceiptClosureOrDeliveryRetry(fixture.Goal, fixture.Tester,
            FreshFindingEvidenceFixture.Candidate, origin.MergedReviewFindings!, [receipt.ReceiptId], "fresh exact evidence");

        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        Assert.Equal("conductor finding-receipt-closure", fixture.Tester.LastVerification!.Command);
        Assert.Equal(origin.DispatchStartedAt, fixture.Tester.LastVerification.DispatchStartedAt);
        Assert.Equal(origin.CandidateIdentity, fixture.Tester.LastVerification.CandidateIdentity);
        if (reload) fixture.Reload();
        Assert.True(fixture.Select(out var selected, out var reason), reason);
        var selection = Assert.Single(selected!.Selections);
        Assert.Equal(origin.CompletedAt, selection.SourceVerificationAt);
        Assert.Equal(origin.DispatchStartedAt, selection.SourceDispatchAt);
        Assert.Equal(receipt.ReceiptId, selection.ReceiptId);
        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(1, fixture.Launches);
        Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
        AssertCoveredContinuationAccounting(fixture.Goal);
        fixture.Reload();
        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(1, fixture.Launches);
        AssertCoveredContinuationAccounting(fixture.Goal);
    }

    [Fact]
    public void ClosedTesterWithoutAuthoritativeOriginCannotResumeReviewer()
    {
        using var fixture = new FreshFindingEvidenceFixture(unresolvedTesterFinding: true);
        fixture.ReexecuteTesterAfterVerdict(needsClosure: true);
        var receipt = fixture.Receipt();
        fixture.Attach(receipt);
        fixture.Driver().BuildReceiptClosureOrDeliveryRetry(fixture.Goal, fixture.Tester,
            FreshFindingEvidenceFixture.Candidate, fixture.Tester.LastVerification!.MergedReviewFindings!,
            [receipt.ReceiptId], "fresh evidence");
        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        var snapshot = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([snapshot with
        {
            Tasks = snapshot.Tasks.Select(task => task.RequiredRole == AgentRole.Tester ? task with
            {
                VerificationHistory = [task.LastVerification!]
            } : task).ToArray()
        }], []));

        Assert.False(fixture.Select(out _, out _));
        var result = fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(0, fixture.Launches);
        Assert.Empty(fixture.Causes);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("corrupt")]
    [InlineData("missing")]
    [InlineData("zero-test")]
    [InlineData("partial")]
    [InlineData("wrong-test")]
    [InlineData("duplicate-arm")]
    public void NegativeControlRequiresIntactExecutedRequestedCoverage(string control)
    {
        using var fixture = new FreshFindingEvidenceFixture(negativeControl: true);
        var receipt = fixture.Receipt(redMethods: control == "wrong-test" ? ["UnrelatedGuard"] : null);
        var green = receipt.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var red = receipt.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.SourceReverted);
        Assert.True(FindingEvidenceTrxCoverage.HasPassedSelections(green, receipt.Request));
        Assert.True(FindingEvidenceTrxCoverage.HasContentBoundRedTrxCoverage(red, [FreshFindingEvidenceFixture.TestClass]));
        var path = red.TestResultPaths!.Single();
        if (control == "corrupt") File.AppendAllText(path, "corrupted");
        if (control == "missing") File.Delete(path);
        receipt = control switch
        {
            "zero-test" => receipt with { Arms = [green, red with { ExecutedTestCount = 0 }] },
            "partial" => receipt with { Arms = [green, red with { NotRunSelections = receipt.Request.Selections }] },
            "duplicate-arm" => receipt with { Arms = [green, red, red] },
            _ => receipt
        };
        fixture.Attach(receipt);
        Assert.Equal(control == "valid", fixture.Select(out _, out _));

        var result = fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(control == "valid" ? 1 : 0, fixture.Launches);
        if (control != "valid")
        {
            Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            Assert.Empty(fixture.Causes);
        }
        else Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void HeldSameCandidateResumesOnceWithExactFreshReceipt()
    {
        using var fixture = new FreshFindingEvidenceFixture();
        var driver = fixture.Driver();
        Assert.NotNull(UnchangedCandidateRule.Evaluate(fixture.Goal, fixture.Reviewer, fixture.Identity));
        Assert.IsType<ConductorAdvanceOutcome.Held>(driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome);
        Assert.Equal(0, fixture.Launches);
        var fresh = fixture.Receipt();
        fixture.Attach(fresh);

        driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(1, fixture.Launches);
        Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
        var continuation = Assert.IsType<FindingEvidenceReviewContinuation>(fixture.Reviewer.FindingEvidenceReviewContinuation);
        Assert.Equal(fresh.ReceiptId, Assert.Single(continuation.Selections).ReceiptId);
        Assert.Equal(FreshFindingEvidenceFixture.Now, continuation.PriorVerificationAt);
        Assert.Equal(fixture.Identity, fixture.Reviewer.LastDispatch!.CandidateIdentity);
        Assert.Contains("absent-from-recorded-review-context", continuation.Render(), StringComparison.Ordinal);
        Assert.Equal(WorkTaskStatus.Running, fixture.Reviewer.Status);
        Assert.NotEqual(GoalStatus.Completed, fixture.Goal.Status);
        var brief = fixture.Kernel.BuildTaskBrief(fixture.Goal.Id, fixture.Reviewer.Id, targetHeadCommit: FreshFindingEvidenceFixture.Candidate).Content;
        Assert.Contains(fresh.ReceiptId, brief, StringComparison.Ordinal);
        Assert.Contains("evidence_receipt:", brief, StringComparison.Ordinal);
        Assert.Contains("normal acceptance remain required", brief, StringComparison.Ordinal);
        AssertCoveredContinuationAccounting(fixture.Goal);

        fixture.Reload();
        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(1, fixture.Launches);
        Assert.Single(fixture.Causes);
        AssertCoveredContinuationAccounting(fixture.Goal);
    }

    private static void AssertCoveredContinuationAccounting(Goal goal)
    {
        var summary = ClosingSummary(goal);
        Assert.Equal(1, summary.BatchSize);
        Assert.Equal(1, summary.Covered);
        Assert.Equal(0, summary.NewlyExecuted);
        Assert.Equal(0, summary.CoalescedSelectionCount);
        Assert.StartsWith("Reviewer: FINDING_EVIDENCE_REVIEW_CONTINUATION", summary.RoutingReason);
    }

    private static FindingRoundBatchAccounting.Summary ClosingSummary(Goal goal)
    {
        var item = Assert.Single(goal.Timeline.Where(item => item.Message.StartsWith("finding-evidence batch-closed;", StringComparison.Ordinal)));
        return JsonSerializer.Deserialize<FindingRoundBatchAccounting.Summary>(item.Message[item.Message.IndexOf('{')..])!;
    }

    [Theory]
    [InlineData("zero-test")]
    [InlineData("partial")]
    [InlineData("failed")]
    [InlineData("wrong-candidate")]
    [InlineData("wrong-finding")]
    [InlineData("wrong-request")]
    [InlineData("wrong-outcome-request")]
    [InlineData("wrong-round")]
    [InlineData("wrong-basis")]
    [InlineData("superseded")]
    [InlineData("corrupt")]
    [InlineData("missing-exact-test")]
    public void InvalidReceiptCannotReleaseActualConductorHold(string invalid)
    {
        using var fixture = new FreshFindingEvidenceFixture();
        var receipt = fixture.Receipt(methods: invalid == "missing-exact-test" ? ["DifferentGuard"] : null);
        var arm = receipt.Arms!.Single();
        receipt = invalid switch
        {
            "zero-test" => receipt with { Arms = [arm with { ExecutedTestCount = 0 }] },
            "partial" => receipt with { Arms = [arm with { NotRunSelections = receipt.Request.Selections }] },
            "failed" => receipt with { Passed = false },
            "wrong-candidate" => receipt with { CandidateSha = new string('f', 40) },
            "wrong-finding" => receipt with { RequestDispositions = [receipt.RequestDispositions!.Single() with { FindingStableId = "other" }] },
            "wrong-request" => receipt with { RequestDispositions = [receipt.RequestDispositions!.Single() with { RequestIdentity = "other" }] },
            "wrong-round" => receipt with { FindingRoundFingerprint = "other" },
            "wrong-basis" => receipt with { ExecutionBasisIdentity = "other" },
            _ => receipt
        };
        fixture.Attach(receipt);
        if (invalid == "wrong-outcome-request")
            fixture.Kernel.RecordFindingEvidenceOutcome(fixture.Goal.Id, fixture.Tester.Id, FreshFindingEvidenceFixture.FindingId,
                new FindingEvidenceOutcome(true, receipt.ReceiptId, ResultReason: FindingEvidenceOutcomeReason.ValidEvidence,
                    RequestedSelectionIdentity: "unrelated-request"), null);
        if (invalid == "corrupt") File.AppendAllText(arm.TestResultPaths!.Single(), "corrupted");
        if (invalid == "superseded")
            fixture.Kernel.RecordFindingEvidenceRequestDispositions(fixture.Goal.Id, fixture.Tester.Id,
                [receipt.RequestDispositions!.Single() with
                {
                    Decision = FindingEvidenceRequestDecision.Superseded,
                    Reason = "A later selection superseded this execution"
                }]);
        Assert.False(fixture.Select(out _, out _));

        var result = fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(0, fixture.Launches);
        Assert.Empty(fixture.Causes);
    }

    [Fact]
    public void CompleteRoundBatchesBothRequiredRequests()
    {
        using var fixture = new FreshFindingEvidenceFixture(twoRequests: true);
        var first = fixture.Receipt();
        fixture.Attach(first);
        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(0, fixture.Launches);
        var second = fixture.Receipt("second-request", id: "second-receipt");
        fixture.Attach(second, "second-request");

        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(1, fixture.Launches);
        Assert.Equal(new[] { first.ReceiptId, second.ReceiptId }.Order(),
            fixture.Reviewer.FindingEvidenceReviewContinuation!.Selections.Select(item => item.ReceiptId).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordedCompositeRequiresEverySourceReceiptToBeComplete(bool partial)
    {
        using var fixture = new FreshFindingEvidenceFixture(twoRequests: true, compositeRequest: true);
        var first = fixture.Receipt();
        var second = fixture.Receipt("second-request", id: "second-receipt");
        if (partial) first = first with { Arms = [first.Arms!.Single() with { NotRunSelections = first.Request.Selections }] };
        fixture.RecordCompositeReuse(first, second);

        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(partial ? 0 : 1, fixture.Launches);
        if (!partial) Assert.Equal(2, fixture.Reviewer.FindingEvidenceReviewContinuation!.Selections.Count);
    }

    [Fact]
    public void EvidenceExecutedBeforeVerdictButDeliveredAfterwardIsFresh()
    {
        using var fixture = new FreshFindingEvidenceFixture();
        fixture.Attach(fixture.Receipt());
        Assert.True(fixture.Tester.LastVerification!.CompletedAt < fixture.Reviewer.VerificationHistory.Last().CompletedAt);
        Assert.True(fixture.Select(out var selected, out var reason), reason);
        Assert.Equal(fixture.Reviewer.VerificationHistory.Last().CompletedAt, selected!.PriorVerificationAt);
    }

    [Fact]
    public void ExecutionAfterVerdictAlsoDeliversOneContinuation()
    {
        using var fixture = new FreshFindingEvidenceFixture();
        fixture.ReexecuteTesterAfterVerdict();
        fixture.Attach(fixture.Receipt());
        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(1, fixture.Launches);
        Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
    }

    [Fact]
    public void FailedReviewerReceivesFreshEvidenceWithoutAnOperatorRetry()
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Reviewer.Status);
        fixture.Attach(fixture.Receipt());

        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(1, fixture.Launches);
        Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
        Assert.Equal(RetryCause.NewTestFinding, fixture.Reviewer.FindingEvidenceReviewContinuation!.Cause);
        Assert.Single(fixture.Goal.Timeline.Where(item => item.Kind == ProgressKind.TaskRetried && item.TaskId == fixture.Reviewer.Id));
        Assert.NotEqual(GoalStatus.Completed, fixture.Goal.Status);
    }

    [Fact]
    public void ReviewerRequestedPassingEvidenceRedispatchesTheSameReviewer()
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false, classReviewRequest: true);
        var reviewer = fixture.Reviewer;
        var prior = reviewer.LastVerification!;
        Assert.Equal(WorkTaskStatus.Failed, reviewer.Status);
        Assert.Equal(FreshFindingEvidenceFixture.Candidate, prior.ReviewedCommit);
        Assert.Equal(fixture.Identity, prior.CandidateIdentity);
        Assert.False(fixture.Select(out _, out var before));
        Assert.Equal($"required-evidence-incomplete:{FreshFindingEvidenceFixture.FindingId}", before);

        var executions = new List<string>();
        var driver = fixture.Driver(request =>
        {
            Assert.Equal(0, fixture.Launches);
            executions.Add(request);
        });
        for (var advance = 0; advance < 3 && fixture.Launches == 0; advance++)
        {
            var outcome = driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome;
            if (outcome is ConductorAdvanceOutcome.Held held)
                Assert.DoesNotContain("Reviewer evidence continuation held", held.Reason);
        }

        Assert.Contains(FreshFindingEvidenceFixture.TestClass, Assert.Single(executions));
        var round = reviewer.VerificationHistory.Single(record => record.CompletedAt == prior.CompletedAt);
        var receipt = Assert.Single(round.FindingEvidenceReceipts!);
        Assert.True(receipt.Accepted);
        Assert.True(receipt.Passed);
        Assert.Equal(prior.ReviewedCommit, receipt.CandidateSha);
        Assert.Equal(1, fixture.Launches);
        Assert.Equal(RetryCause.NewTestFinding, Assert.Single(fixture.Causes));
        var continuation = Assert.IsType<FindingEvidenceReviewContinuation>(reviewer.LastDispatch!.FindingEvidenceReviewContinuation);
        var selection = Assert.Single(continuation.Selections);
        Assert.Equal(reviewer.Id.Value, selection.SourceTaskId);
        Assert.Equal(prior.DispatchStartedAt, selection.SourceDispatchAt);
        Assert.Equal(receipt.ReceiptId, selection.ReceiptId);
        Assert.DoesNotContain(fixture.Goal.Timeline, item =>
            item.Message.Contains("Reviewer evidence continuation held", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("prior-verification", "prior-verification: observed=null; expected=\"present\"")]
    [InlineData("prior-verification-role", "prior-verification-role: observed=\"Tester\"; expected=\"Reviewer\"")]
    [InlineData("candidate-identity", "candidate-identity: observed=null; expected=\"candidate:v1:patch:base:manifest\"")]
    [InlineData("different-identity",
        "candidate-identity: observed=\"candidate:v1:other:base:manifest\"; expected=\"candidate:v1:patch:base:manifest\"")]
    [InlineData("reviewed-commit",
        "reviewed-commit: observed=\"other-commit\"; expected=\"70e934810b0d94e45d596acd7b287cf798697691\"")]
    [InlineData("dispatch-time", "dispatch-time: observed=null; expected=\"present\"")]
    [InlineData("review-finding-round", "review-finding-round: observed=null; expected=\"present\"")]
    public void ContinuationReportsFirstFailedVerificationPrerequisite(string failure, string expected)
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false);
        fixture.Attach(fixture.Receipt());
        Assert.True(fixture.Select(out _, out var baselineReason), baselineReason);
        var reviewer = failure == "prior-verification-role" ? fixture.Tester : fixture.UpdateReviewerSnapshot(snapshot =>
        {
            var prior = snapshot.LastVerification!;
            var changed = failure switch
            {
                "prior-verification" => null,
                "candidate-identity" => prior with { CandidateIdentity = null },
                "different-identity" => prior with { CandidateIdentity = new("other", "base", "manifest") },
                "reviewed-commit" => prior with { ReviewedCommit = "other-commit" },
                "dispatch-time" => prior with { DispatchStartedAt = null },
                "review-finding-round" => prior with { StandardOutput = "", AuthoritativeStandardOutput = null },
                _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
            };
            return snapshot with { LastVerification = changed, VerificationHistory = changed is null ? [] : [changed] };
        });

        Assert.False(FindingEvidenceReceiptSelector.TrySelectReviewContinuation(fixture.Goal, reviewer,
            FreshFindingEvidenceFixture.Candidate, fixture.Identity, request => request,
            ConductorDriver.BuildFindingEvidenceExecutionBasisIdentity(fixture.Settings), out var continuation, out var reason));
        Assert.Null(continuation);
        Assert.Equal(expected, reason);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("goal")]
    [InlineData("task")]
    [InlineData("dispatch-time")]
    [InlineData("candidate-sha")]
    public void ContinuationReportsDeliveredContextPrerequisite(string failure)
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false);
        fixture.Attach(fixture.Receipt());
        Assert.True(fixture.Select(out _, out var baselineReason), baselineReason);
        var dispatchAt = fixture.Reviewer.LastVerification!.DispatchStartedAt!.Value - FreshFindingEvidenceFixture.ProcessStartDelay;
        var wrongTime = dispatchAt.AddMinutes(1);
        fixture.UpdateReviewerSnapshot(snapshot => WithReviewerDelivery(snapshot, context => failure switch
        {
            "missing" => null,
            "goal" => context with { GoalId = "wrong-goal" },
            "task" => context with { TaskId = "wrong-task" },
            "dispatch-time" => context with { DispatchAt = wrongTime },
            "candidate-sha" => context with { CandidateSha = "other-commit" },
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        }));

        Assert.False(fixture.Select(out var continuation, out var reason));
        Assert.Null(continuation);
        var expected = failure switch
        {
            "missing" => "delivered-context: observed=null; expected=\"present\"",
            "goal" => $"delivered-context-goal: observed=\"wrong-goal\"; expected=\"{fixture.Goal.Id.Value}\"",
            "task" => $"delivered-context-task: observed=\"wrong-task\"; expected=\"{fixture.Reviewer.Id.Value}\"",
            "dispatch-time" => "delivered-context-dispatch-time: " +
                $"observed={JsonSerializer.Serialize(wrongTime.ToString("O", CultureInfo.InvariantCulture))}; " +
                $"expected={JsonSerializer.Serialize(dispatchAt.ToString("O", CultureInfo.InvariantCulture))}",
            "candidate-sha" => $"delivered-context-candidate-sha: observed=\"other-commit\"; expected=\"{FreshFindingEvidenceFixture.Candidate}\"",
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        };
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void ReviewerContinuationHoldNamesMissingDeliveredContext()
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false);
        var receipt = fixture.Receipt();
        fixture.Attach(receipt);
        Assert.True(fixture.Select(out _, out var baselineReason), baselineReason);
        var reviewer = fixture.UpdateReviewerSnapshot(snapshot => WithReviewerDelivery(snapshot, _ => null));

        var observation = fixture.Driver().BuildReceiptClosureOrDeliveryRetry(fixture.Goal, reviewer,
            FreshFindingEvidenceFixture.Candidate, reviewer.LastVerification!.MergedReviewFindings!, [receipt.ReceiptId],
            "fresh exact evidence");

        Assert.Equal(FailedGoalFindingObservationKind.FindingEvidenceDeliveryRecorded, observation.Kind);
        Assert.Equal(reviewer.Id, observation.TargetTaskId);
        Assert.Contains("delivered-context: observed=null; expected=\"present\"", observation.Evidence);
        Assert.Contains(receipt.ReceiptId, observation.Evidence);
    }

    [Fact]
    public void UnselectableReviewerContinuationRoutesOneFreshReviewerRetry()
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false, classReviewRequest: true);
        var reviewer = fixture.UpdateReviewerSnapshot(snapshot => WithReviewerDelivery(snapshot, _ => null));
        var prior = reviewer.LastVerification!;

        var result = fixture.Driver(request => Assert.Contains(FreshFindingEvidenceFixture.TestClass, request))
            .AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsNotType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(RetryCause.CriterionEvidenceOwnerMismatch, Assert.Single(fixture.Causes));
        var round = reviewer.VerificationHistory.Single(record => record.CompletedAt == prior.CompletedAt);
        var receipt = Assert.Single(round.FindingEvidenceReceipts!);
        Assert.True(receipt.Passed);
        var retry = Assert.Single(fixture.Goal.Timeline.Where(item =>
            item.Kind == ProgressKind.TaskRetried && item.TaskId == reviewer.Id));
        Assert.Contains("delivered-context: observed=null; expected=\"present\"", retry.Message);
        Assert.Contains(receipt.ReceiptId, retry.Message);
    }

    [Fact]
    public void UnselectableReviewerContinuationAtDeliveryCapEscalatesNamingGuard()
    {
        using var fixture = new FreshFindingEvidenceFixture(retryReview: false, classReviewRequest: true);
        // A matching reviewed commit would route passing evidence to the historical delivery hold first.
        var reviewer = fixture.UpdateReviewerSnapshot(snapshot =>
        {
            var prior = snapshot.LastVerification! with { ReviewedCommit = "other-commit" };
            return snapshot with { LastVerification = prior, VerificationHistory = [prior] };
        });
        var goal = fixture.Goal;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            goal.Append(new ProgressEvent(goal.Id, reviewer.Id, ProgressKind.TaskRetried,
                $"{TaskRetryCauseReceiptLegacyReader.FindingEvidenceOnDemandPrefix} candidate_sha={FreshFindingEvidenceFixture.Candidate}; " +
                $"finding_ids={FreshFindingEvidenceFixture.FindingId}; receipt_ids=prior-{attempt};",
                FreshFindingEvidenceFixture.Now.AddMinutes(attempt)));
        }

        fixture.Reload();
        var driver = fixture.Driver(request => Assert.Contains(FreshFindingEvidenceFixture.TestClass, request));
        var outcome = driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome;

        Assert.True(outcome is ConductorAdvanceOutcome.Escalated, $"Expected delivery cap escalation, got {outcome}");
        var escalation = Assert.IsType<ConductorAdvanceOutcome.Escalated>(outcome);
        Assert.Contains("Finding-evidence delivery retry cap reached", escalation.Reason);
        Assert.Contains($"reviewed-commit: observed=\"other-commit\"; expected=\"{FreshFindingEvidenceFixture.Candidate}\"", escalation.Reason);
        var receipt = Assert.Single(fixture.Reviewer.LastVerification!.FindingEvidenceReceipts!);
        Assert.True(receipt.Passed);
        Assert.Contains(receipt.ReceiptId, escalation.Reason);
        Assert.Equal(0, fixture.Launches);
        Assert.Empty(fixture.Causes);
        Assert.Equal(2, fixture.Goal.Timeline.Count(item =>
            item.Kind == ProgressKind.TaskRetried && item.TaskId == reviewer.Id));
    }

    private static TaskSnapshot WithReviewerDelivery(TaskSnapshot snapshot,
        Func<FindingEvidenceReviewContext, FindingEvidenceReviewContext?> update)
    {
        var dispatch = Assert.Single(snapshot.DispatchHistory!);
        var changed = dispatch with { FindingEvidenceReviewContext = update(dispatch.FindingEvidenceReviewContext!) };
        return snapshot with { LastDispatch = changed, DispatchHistory = [changed] };
    }

    [Fact]
    public void RemainingSourceFindingKeepsSourceCorrectionRoute()
    {
        using var fixture = new FreshFindingEvidenceFixture(sourceFinding: true);
        fixture.Attach(fixture.Receipt());
        Assert.False(fixture.Select(out _, out var reason));
        Assert.Equal("source-correction-or-required-request-unavailable", reason);
        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);
        Assert.Equal(0, fixture.Launches);
        Assert.Empty(fixture.Causes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WrongGoalOrDispatchLineageCannotResume(bool wrongGoal)
    {
        using var fixture = new FreshFindingEvidenceFixture();
        fixture.Attach(fixture.Receipt());
        var snapshot = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
        var tasks = snapshot.Tasks.Select(task => task.RequiredRole == AgentRole.Tester ? task with
        {
            DispatchHistory = wrongGoal ? task.DispatchHistory!.Select(dispatch => dispatch with { GoalId = GoalId.New() }).ToArray() : task.DispatchHistory,
            LastDispatch = wrongGoal ? task.LastDispatch! with { GoalId = GoalId.New() } : task.LastDispatch,
            LastVerification = wrongGoal ? task.LastVerification : task.LastVerification! with { DispatchStartedAt = FreshFindingEvidenceFixture.Now.AddDays(-1) },
            VerificationHistory = wrongGoal ? task.VerificationHistory : task.VerificationHistory!.Select(record => record with { DispatchStartedAt = FreshFindingEvidenceFixture.Now.AddDays(-1) }).ToArray()
        } : task).ToArray();
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([snapshot with { Tasks = tasks }], []));
        var goal = fixture.Goal;
        Assert.False(FindingEvidenceReceiptSelector.TrySelectReviewContinuation(goal,
            goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer), FreshFindingEvidenceFixture.Candidate,
            fixture.Identity, request => request, ConductorDriver.BuildFindingEvidenceExecutionBasisIdentity(fixture.Settings), out _, out _));
        Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Driver().AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive).Outcome);
        Assert.Equal(0, fixture.Launches);
        Assert.Empty(fixture.Causes);
    }

    [Fact]
    public void OrdinaryPeerReceiptAndLegacyUnknownDeliveryStayHeld()
    {
        using var fixture = new FreshFindingEvidenceFixture();
        fixture.Attach(fixture.Receipt());
        var snapshot = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
        var changedTasks = snapshot.Tasks.Select(task => task.RequiredRole == AgentRole.Reviewer
            ? task with { DispatchHistory = task.DispatchHistory!.Select(dispatch => dispatch with { FindingEvidenceReviewContext = null }).ToArray() }
            : task).ToArray();
        var goal = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([snapshot with { Tasks = changedTasks }], [])).Goals.Single();
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        Assert.False(FindingEvidenceReceiptSelector.TrySelectReviewContinuation(goal, reviewer,
            FreshFindingEvidenceFixture.Candidate, fixture.Identity, request => request,
            ConductorDriver.BuildFindingEvidenceExecutionBasisIdentity(fixture.Settings), out _, out var reason));
        Assert.Equal("delivered-context: observed=null; expected=\"present\"", reason);
        Assert.NotNull(UnchangedCandidateRule.Evaluate(goal, reviewer, fixture.Identity));
    }

    [Fact]
    public void ExactReceiptAlreadyDeliveredCannotBuyAnotherReview()
    {
        using var fixture = new FreshFindingEvidenceFixture();
        fixture.Attach(fixture.Receipt());
        var snapshot = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
        var tasks = snapshot.Tasks.Select(task => task.RequiredRole == AgentRole.Reviewer ? task with
        {
            DispatchHistory = task.DispatchHistory!.Select(dispatch => dispatch with
            {
                FindingEvidenceReviewContext = FindingEvidenceReviewContext.Capture(fixture.Goal, fixture.Reviewer,
                    FreshFindingEvidenceFixture.Candidate, dispatch.DispatchedAt)
            }).ToArray()
        } : task).ToArray();
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([snapshot with { Tasks = tasks }], []));
        Assert.False(fixture.Select(out _, out var reason));
        Assert.Equal("evidence-already-delivered", reason);

        fixture.Driver().AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(0, fixture.Launches);
        Assert.Empty(fixture.Causes);
    }
}
