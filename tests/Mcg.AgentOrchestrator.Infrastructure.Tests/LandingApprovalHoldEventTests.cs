using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static LandingExecutorGitFixture;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.LandingExecutorTestsDenylistOwnerHold;

// Parallel-safe: each test owns its git repository, conduct log and stores.
public sealed class LandingApprovalHoldEventTests : Xunit.IClassFixture<IsolatedDotnetRootFixture>
{
    [Fact]
    public void ProjectAll_ThreeHeldTicksThenApproval_RecordsOneCorrelatedEpisode()
    {
        using var scenario = new PassedCohortReceiptScenarioFixture();
        var goal = scenario.Goals[0];
        var candidate = scenario.CandidateRevisions[0];
        var path = scenario.Workspace.ConductEventsLogPath;
        var tracker = new ConductEventLogWriter(path).ApprovalHolds;

        for (var tick = 1; tick <= 3; tick++)
        {
            var held = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(Project(tick));
            Assert.Equal(GateReadyCandidateExclusionReason.LandingHeld, held.Reason);
            AssertHeld(Assert.Single(ReadEpisode(path)), goal, candidate);
            if (tick == 1)
                tracker = new ConductEventLogWriter(path).ApprovalHolds;
        }

        Approve(scenario.Workspace, goal, candidate);
        Assert.IsType<GateReadyCandidateProjectionResult.Ready>(Project(4));
        AssertEpisode(path, goal, candidate);

        GateReadyCandidateProjectionResult Project(int tick)
        {
            scenario.WarmAdmissionFacts();
            return GroupedAdmissionCandidateProjection.ProjectAll(scenario.Goals, scenario.Driver,
                ConductorAutonomyPolicy.Permissive, scenario.Kernel, tick, _ => { }, approvalEvents: tracker)[0].ProjectionResult;
        }
    }

    [Fact]
    public void Execute_DirectLanding_RecordsOneHoldAcrossRetriesAndReleasesOnApproval()
    {
        var repo = CreateGitRepository();
        try
        {
            var (workspace, kernel, goal) = CreateAcceptedCandidate(repo, Protected);
            var candidate = ReadGit(repo, "rev-parse", GoalWorktrees.BranchName(goal.Id));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var held = LandingExecutor.Execute(kernel, goal, workspace, policy: ConductorAutonomyPolicy.Permissive);
                Assert.False(held.MainAdvanced);
                Assert.Contains(LandingDenylistOwnerGate.HoldReasonPrefix,
                    Assert.IsType<LandingDecision.Escalate>(held.Decision).Reason);
                AssertHeld(Assert.Single(ReadEpisode(workspace.ConductEventsLogPath)), goal, candidate);
            }

            Approve(workspace, goal, candidate);
            Assert.True(LandingExecutor.Execute(kernel, goal, workspace, policy: ConductorAutonomyPolicy.Permissive).MainAdvanced);
            AssertEpisode(workspace.ConductEventsLogPath, goal, candidate);
        }
        finally { TryDeleteDirectory(repo); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_ConductorReleasesHoldRecordedByStandaloneLanding(bool rotateBeforeApproval)
    {
        var repo = CreateGitRepository();
        var previousWriter = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        try
        {
            var (workspace, kernel, goal) = CreateAcceptedCandidate(repo, Protected);
            var candidate = ReadGit(repo, "rev-parse", GoalWorktrees.BranchName(goal.Id));
            var path = workspace.ConductEventsLogPath;
            var conductor = new ConductEventLogWriter(path);
            conductor.Append("gate-progress", goal.Id.Value, "initial tick");
            conductor.ApprovalHolds.Observe([]);

            ConductorBatchLoop.CurrentConductEventLogWriter.Value = null;
            var held = LandingExecutor.Execute(kernel, goal, workspace, policy: ConductorAutonomyPolicy.Permissive);
            Assert.False(held.MainAdvanced);
            AssertHeld(Assert.Single(ReadEpisode(path)), goal, candidate);

            if (rotateBeforeApproval)
            {
                new ConductEventLogWriter(path, maxBytes: 1).Append("gate-progress", goal.Id.Value, "next tick");
                var archive = Assert.Single(ConductEventLogGenerations.ListRotated(path, writerNamesOnly: true));
                AssertHeld(Assert.Single(ReadEpisode(archive)), goal, candidate);
            }

            Approve(workspace, goal, candidate);
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = conductor;
            Assert.True(LandingExecutor.Execute(kernel, goal, workspace, policy: ConductorAutonomyPolicy.Permissive).MainAdvanced);
            AssertEpisode(path, goal, candidate);
        }
        finally
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = previousWriter;
            TryDeleteDirectory(repo);
        }
    }

    private static void AssertHeld(JsonElement held, Goal goal, string candidate)
    {
        Assert.Equal("landing-approval-held", held.GetProperty("eventKind").GetString());
        Assert.Equal("decision", held.GetProperty("operator").GetString());
        Assert.Equal(goal.Id.Value, held.GetProperty("goalId").GetString());
        var fields = held.GetProperty("landingApproval");
        Assert.Equal(goal.Id.Value, fields.GetProperty("goalId").GetString());
        Assert.Equal(candidate, fields.GetProperty("candidate").GetString());
        Assert.False(string.IsNullOrWhiteSpace(fields.GetProperty("holdId").GetString()));
        Assert.StartsWith("v1:", fields.GetProperty("fingerprint").GetString());
        Assert.Equal($"approve-policy-change {goal.Id.Value[..8]} {candidate} --text-file <reason-file>",
            fields.GetProperty("approveCommand").GetString());
        var match = Assert.Single(fields.GetProperty("matches").EnumerateArray());
        Assert.Equal("landing-policy", match.GetProperty("rule").GetString());
        Assert.Equal(Protected, match.GetProperty("path").GetString());
    }

    private static void AssertEpisode(string path, Goal goal, string candidate)
    {
        var episode = ConductEventLogGenerations.RequiredEventFiles(path, ConductEventLogWriter.DefaultRotatedGenerationCount)
            .Reverse().SelectMany(ReadEpisode).ToArray();
        Assert.Collection(episode, held => AssertHeld(held, goal, candidate), released =>
        {
            Assert.Equal("landing-approval-released", released.GetProperty("eventKind").GetString());
            Assert.Equal("outcome", released.GetProperty("operator").GetString());
            Assert.Equal(goal.Id.Value, released.GetProperty("goalId").GetString());
            Assert.Equal(candidate, released.GetProperty("landingApproval").GetProperty("candidate").GetString());
        });
        Assert.Equal(Identity(episode[0]), Identity(episode[1]));
        static (string? HoldId, string? Fingerprint) Identity(JsonElement row)
        {
            var fields = row.GetProperty("landingApproval");
            return (fields.GetProperty("holdId").GetString(), fields.GetProperty("fingerprint").GetString());
        }
    }

    private static JsonElement[] ReadEpisode(string path) => File.ReadLines(path).Select(line =>
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }).Where(row => row.GetProperty("eventKind").GetString() is "landing-approval-held" or "landing-approval-released").ToArray();
}
