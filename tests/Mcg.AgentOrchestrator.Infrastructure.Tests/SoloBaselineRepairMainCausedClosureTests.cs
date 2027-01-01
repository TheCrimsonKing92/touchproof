using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SoloBaselineRepairMainCausedClosureTests
{
    [Theory]
    [InlineData("passed")]
    [InlineData("pending")]
    [InlineData("failed")]
    [InlineData("different-row")]
    [InlineData("candidate-only")]
    [InlineData("candidate-changed")]
    public void OnlyExactBaselinePassAfterMainOnlyMoveClosesAffectedFinding(string evidence)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var goal = fixture.Goal;
        Directory.CreateDirectory(Path.GetDirectoryName(GoalOperationJournal.PathFor(workspace.ExecutionDirectory, goal.Id))!);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var finding = SoloRepairReplaySupport.Finding() with
        {
            Candidate = fixture.Context.CandidateSha, Main = fixture.Context.MainSha, Baseline = fixture.Context.MainSha,
            Inherited = false, Reason = "capture unavailable", BaselineCheck = "current", Attempt = "current"
        };
        store.Retain(goal.Id.Value, [finding]);
        var launches = new List<SoloRepairCheckRequest>();
        var attempts = new SoloRepairCheckAttemptCoordinator(workspace,
            new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build")), (path, _) =>
            {
                var attempt = Assert.IsType<SoloRepairCheckAttempt>(JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllText(path)));
                if (attempt.Batch is { } batch)
                    launches.AddRange(batch.Members.Select(member => member.Request));
                else
                    launches.Add(attempt.Request);
                return new SpawnProcessIdentity(1, DateTimeOffset.UnixEpoch, "test-child");
            }, _ => SpawnTrackedProcessStatus.LiveMatch);
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, fixture.CreateVerifier(fixture.Repo),
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => null,
            () => throw new InvalidOperationException("Unexpected routing."), _ => GoalLifecycleFacts.None,
            (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Unexpected inline execution."), checkAttempts: attempts,
            readRecheckScope: (_, _, _) => new(true, ["tests/Sample.Tests/SoloTests.cs"],
                ReverseDependencyTestSelection.Resolved(["SoloTests"]), new Dictionary<string, IReadOnlyList<string>>
                {
                    ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"]
                }) { Reason = "resolved" });

        void Advance() => coordinator.TryAdvance(goal, goal.Id.Value[..8],
            ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = int.MaxValue }, pass: Guid.NewGuid());

        void MoveMain()
        {
            fixture.Git("checkout", "main");
            fixture.Git("commit", "--allow-empty", "-m", "Advance main");
            var main = fixture.Git("rev-parse", "HEAD");
            fixture.Git("checkout", "candidate");
            fixture.Git("merge", "--no-edit", "main");
            if (evidence == "candidate-changed")
                fixture.Git("commit", "--allow-empty", "-m", "Independent candidate work");
            fixture.Context = new(fixture.Git("rev-parse", "HEAD"), main, fixture.Git("rev-parse", "HEAD^{tree}"), main);
        }

        MoveMain();
        Assert.True(coordinator.TryDeclineAdmission(goal, fixture.Context.CandidateSha, fixture.Context.MainSha, out _));
        Advance();
        var request = Assert.Single(launches);
        Assert.True(request.RunBaseline);
        Assert.Equal(fixture.Context.MainSha, request.BaselineSha);
        Assert.Equal(finding.Identity, request.Finding.Identity);
        if (evidence != "pending")
        {
            var root = Directory.CreateDirectory(store.ResultDirectory(request.Key)).FullName;
            SoloAcceptanceArtifact WriteArm(string file, bool passed, string identity)
            {
                var path = Path.Combine(root, file);
                SoloAttributedFailureRouteFixture.WriteTrx(path, passed, identity);
                return new(path, SoloBaselineRepairStore.Digest(File.ReadAllBytes(path)));
            }

            var candidate = WriteArm("candidate.trx", true, finding.Identity);
            var baseline = evidence == "candidate-only" ? candidate : WriteArm("baseline.trx", evidence != "failed",
                evidence == "different-row" ? "Sample.Tests.SoloTests.Other" : finding.Identity);
            var receipt = new SoloRepairCheckReceipt(evidence == "failed" ? "inherited" : "passed",
                "Focused attribution.", [baseline], [candidate]) { LaneEnvironmentVerified = true };
            var proof = Path.Combine(root, "focused-result.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SoloRepairVerifierResult(request.ProofIdentity, receipt, ProjectBound: true));
            File.WriteAllBytes(proof, bytes);
            Assert.True(store.TryClaimCheck(request.Key));
            store.CompleteCheck(request.Key, receipt with { Proof = new(proof, SoloBaselineRepairStore.Digest(bytes)) });
            Advance();
        }

        if (evidence != "passed")
        {
            var retained = store.ReadFindings(goal.Id.Value);
            Assert.Contains(retained, item => item.Key == finding.Key);
            if (evidence == "failed")
            {
                Assert.Contains(retained, item => item.Inherited && item.HasSameSelection(finding) &&
                    item.MatchesAttributionPair(fixture.Context.CandidateSha, fixture.Context.MainSha));
            }
            Assert.Empty(store.ReadRetiredFindings(goal.Id.Value));
            if (evidence is "pending" or "failed")
            {
                Assert.True(coordinator.TryDeclineAdmission(goal, fixture.Context.CandidateSha, fixture.Context.MainSha, out var reason));
                Assert.Equal(SoloHoldReasons.RepairPending, reason);
            }
            return;
        }

        var retired = Assert.Single(store.ReadRetiredFindings(goal.Id.Value));
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal($"main-caused-resolved:{finding.Identity}@{fixture.Context.CandidateSha}/{fixture.Context.MainSha}:{request.Key}",
            retired.SupersedingAttempt);
        Assert.False(coordinator.TryDeclineAdmission(goal, fixture.Context.CandidateSha, fixture.Context.MainSha, out _));
        Assert.Null(coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => fixture.Context.MainSha));

        MoveMain();
        Advance();
        Assert.Single(launches);
        Assert.False(coordinator.HasLiveRechecks(goal));
        Assert.Null(coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => fixture.Context.MainSha));
    }
}
