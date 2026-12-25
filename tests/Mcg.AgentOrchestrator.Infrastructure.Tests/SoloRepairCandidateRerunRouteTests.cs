using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloAttributedFailureRouteFixture;
using static Mcg.AgentOrchestrator.App.Orchestration.SoloCandidateRerunRouteDecision;

// Parallel-safe: the fixture owns each repository, receipt, index and repair database.
public sealed class SoloRepairCandidateRerunRouteTests
{
    [Theory]
    [InlineData("isolated", true)]
    [InlineData("lane", true)]
    [InlineData("inherited", false)]
    [InlineData("error", false)]
    [InlineData("not-executed", false)]
    [InlineData("digest-mismatch", false)]
    [InlineData("current-mismatch", false)]
    [InlineData("other-goal", false)]
    [InlineData("missing", false)]
    [InlineData("corrupt", false)]
    [InlineData("passed", false)]
    [InlineData("absent", false)]
    [InlineData("older-index-attempt", false)]
    [InlineData("mixed", false)]
    [InlineData("expired", true)]
    [InlineData("different-message", true)]
    public async Task CandidateFailureUsesTheDeveloperOnlyWithCompleteEvidence(string scenario, bool routeExpected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(singleRow: scenario != "mixed");
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var path = AcceptanceFailingTestIndex.PathForOrchestratorDirectory(workspace.OrchestratorDirectory);
        if (scenario is "lane" or "inherited")
            RecordLaneRerun(fixture, scenario == "inherited");
        else
            RecordCandidateRerun(fixture, scenario);
        fixture.Record(fixture.Summary with
        {
            CheckAttributions = [new(ManifestCheckName, AcceptanceFailureOrigin.Unattributed, "unknown")]
        });
        if (scenario == "current-mismatch")
            fixture.Context = fixture.Context with { CandidateTreeSha = "different-tree" };

        var receipt = fixture.Summary.SoloFailureReceipt!;
        var now = DateTimeOffset.UtcNow;
        var own = new AcceptanceFailingTestIndexRecord(AcceptanceFailingTestIndex.ContractVersion,
            AcceptanceFailingTestIndexKinds.GateFailure, receipt.GoalId, now, receipt.CandidateSha,
            ManifestCheckName, First, MessageFingerprint: AcceptanceFailingTestIndex.ComputeMessageFingerprint(
                "exact first line\nsecond line must stay out"),
            GateAttemptId: scenario == "older-index-attempt" ? "older" : receipt.AttemptId);
        if (scenario != "missing")
        {
            var index = new AcceptanceFailingTestIndex(path);
            index.Append([own], now);
            if (scenario == "mixed")
                index.Append([own with
                {
                    TestIdentity = Long,
                    MessageFingerprint = AcceptanceFailingTestIndex.ComputeMessageFingerprint(new string('x', 2100) + "\nsecond line")
                }], now);
            if (scenario == "corrupt") File.AppendAllText(path, "{broken\n");
            if (scenario is "other-goal" or "expired" or "different-message")
                index.Append([own with
                {
                    GoalId = "other", GateAttemptId = "other-attempt",
                    RecordedAt = now.AddHours(scenario == "expired" ? -73 : -1),
                    MessageFingerprint = scenario == "different-message" ? "other" : own.MessageFingerprint
                }], now);
        }

        var decision = Decide(fixture.Goal, fixture.Context, path, now);
        Assert.Equal(routeExpected ? Outcome.Route : Outcome.Baseline, decision.Outcome);
        var feedback = new List<string>();
        var preparations = 0;
        var handler = new SoloAcceptanceFailureHandler(() => fixture.Kernel, (_, _, _, _, _, _) => throw new InvalidOperationException(),
            () => now, _ => fixture.Context, (_, _, _) => 0,
            (goal, prefix, policy, route) =>
            {
                feedback.Add(route.Feedback!);
                return new(goal.Id.Value, prefix, policy.Name, new ConductorAdvanceOutcome.Executed(GoalLifecycleState.AcceptanceFailed, "Developer"));
            }, (_, _, _) => throw new InvalidOperationException());
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, fixture.CreateVerifier(fixture.Repo),
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => fixture.Context,
            () => handler, _ => GoalLifecycleFacts.None,
            (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException(), prepareAttribution: (_, _, _) =>
            {
                preparations++;
                return null;
            }, checkMainMergeBase: (_, _, _) => false);

        var result = coordinator.TryAdvance(fixture.Goal, "solo", ConductorAutonomyPolicy.Permissive);
        if (routeExpected)
        {
            Assert.Equal(First, Assert.Single(decision.Failure!.FailingTests));
            Assert.Equal(0, preparations);
            Assert.IsType<ConductorAdvanceOutcome.Executed>(result?.Outcome);
            var message = Assert.Single(feedback);
            Assert.Contains("failing_tests=" + First, message);
            Assert.Contains($"reproduced {First}: exact first line", message);
            Assert.Contains("(trx: ", message);
            Assert.DoesNotContain("second line must stay out", message);
        }
        else
        {
            Assert.Null(decision.Failure);
            Assert.Empty(feedback);
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
            Assert.Equal(SoloHoldReasons.RepairPending, held.Decision?.DiscriminatingEvidence);
        }
    }

    private static void RecordCandidateRerun(SoloAttributedFailureRouteFixture fixture, string scenario)
    {
        var rerun = fixture.WriteLiteralTrx("repeat.trx",
            CollisionTrx.Replace("exact first line", "different rerun message", StringComparison.Ordinal));
        var outcome = scenario switch
        {
            "passed" => "Passed",
            "not-executed" => "NotExecuted",
            _ => "Failed"
        };
        fixture.ReplaceProof(proof => proof with
        {
            Checks = proof.Checks.Select(item => item with
            {
                CandidateReruns = new Dictionary<string, SoloAcceptanceArtifact> { [First] = rerun },
                Check = item.Check with
                {
                    FailingTestAttributions = item.Check.FailingTestIdentities!.Select(identity =>
                        new AcceptanceTestFailureAttribution(identity, AcceptanceTestFailureOrigin.Unattributed, "unknown",
                            scenario == "absent" || identity != First ? null :
                                new(outcome, rerun.Path, scenario == "error" ? "runner error" : null))).ToArray()
                }
            }).ToArray()
        });
        if (scenario == "digest-mismatch") File.AppendAllText(rerun.Path, " ");
    }

    private static void RecordLaneRerun(SoloAttributedFailureRouteFixture fixture, bool inherited)
    {
        var proof = fixture.Proof();
        var item = Assert.Single(proof.Checks);
        var repeat = Assert.Single(item.Artifacts);
        var initialPath = Path.Combine(proof.Identity.ResultsRoot, "initial.trx");
        WriteTrx(initialPath, false, First);
        var initial = new SoloAcceptanceArtifact(initialPath,
            SoloAcceptanceFailureEvidenceWriter.Digest(File.ReadAllBytes(initialPath)));
        var invocation = $"{proof.Identity.AttemptId}:{AcceptanceArtifactFileNames.Slug(item.Check.Name)}:";
        var check = item.Check with
        {
            TestResultPaths = [initial.Path, repeat.Path],
            TestResultRunOrdinal = 1,
            FailingTestAttributions = [new(First, inherited ? AcceptanceTestFailureOrigin.Inherited :
                AcceptanceTestFailureOrigin.Unattributed, "baseline attribution")],
            LaneRerun = new(invocation + "0", [initial.Path], [First], "failing-trx",
                invocation + "1", [repeat.Path], [First], "failing-trx", AcceptanceLaneRerunEvidence.ConfirmedFailure)
        };
        check = AcceptanceLaneRerunAttributionReader.Attach(check, proof.Identity.GoalId,
            proof.Identity.CandidateSha, proof.Identity.MainSha);
        Assert.NotNull(check.LaneRerun!.Attribution);
        fixture.ReplaceProof(original => original with
        {
            Checks = [item with { Check = check, Artifacts = [initial, repeat],
                CandidateReruns = new Dictionary<string, SoloAcceptanceArtifact>() }]
        });
    }
}
