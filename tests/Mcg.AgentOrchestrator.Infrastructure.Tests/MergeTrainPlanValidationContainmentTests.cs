using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each pass owns its Git repository, goal state, receipts and workspace cleanup.
public sealed class MergeTrainPlanValidationContainmentTests : AcceptanceCohortWorkflowTests
{
    private const string Collection = "SyntheticIsolated";
    private const string OffendingClass = "Synthetic.CandidateTests";
    private const string ContainmentMarker = "containment=plan-validation";
    private const string LaneRoot = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";

    [Fact]
    public void ConflictingIsolation_RoutesOffendingGoalAndKeepsPeerAdmissible()
    {
        var pass = RunAdmission(conflict: true);

        Assert.Equal(GoalStatus.AcceptanceFailed, pass.Candidate.Status);
        var failure = Assert.IsType<AcceptanceFailureSummary>(pass.Candidate.LatestAcceptanceFailure);
        Assert.Equal(pass.CandidateRevision, failure.BranchHeadSha);
        Assert.Equal(OffendingClass, Assert.Single(failure.FailedChecks));
        var attribution = Assert.Single(failure.CheckAttributions!);
        Assert.Equal(AcceptanceFailureOrigin.Introduced, attribution.Origin);
        Assert.Contains($"collection '{Collection}'", attribution.Evidence, StringComparison.Ordinal);
        Assert.Contains(OffendingClass, attribution.Evidence, StringComparison.Ordinal);
        Assert.False(pass.CandidateAdmissible);
        AssertRemainsAdmissible(pass.Peer, pass.PeerAdmissible);
        Assert.Null(pass.Run.Receipt);
        Assert.Empty(pass.Run.MemberResults);
        Assert.Equal(0, pass.BackgroundStarts);
    }

    [Fact]
    public void ValidCandidates_RecordNoFindingAndStayAdmissible()
    {
        var pass = RunAdmission(conflict: false);

        AssertRemainsAdmissible(pass.Candidate, pass.CandidateAdmissible);
        AssertRemainsAdmissible(pass.Peer, pass.PeerAdmissible);
        Assert.Equal(1, pass.BackgroundStarts);
        Assert.Contains("outcome=inflight", pass.Run.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(ContainmentMarker, pass.Run.Detail, StringComparison.Ordinal);

        var conflictingControl = RunAdmission(conflict: true);
        Assert.Equal(GoalStatus.AcceptanceFailed, conflictingControl.Candidate.Status);
        Assert.Contains(ContainmentMarker, conflictingControl.Run.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContainedFailure_EmitsExactlyOneOperatorEvent(bool conflict)
    {
        var pass = RunAdmission(conflict);
        var events = pass.Progress.Where(line => line.Contains(ContainmentMarker, StringComparison.Ordinal));
        if (conflict)
        {
            var line = Assert.Single(events);
            Assert.StartsWith("ACCEPTANCE_TRAIN ", line);
            Assert.Contains("manifest fallback: InvalidDataException:", line, StringComparison.Ordinal);
            Assert.EndsWith($" attributed={pass.Candidate.Id.Value[..8]}", line);
        }
        else
        {
            Assert.Empty(events);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FormatException_FallsBackWithoutAttribution(bool formatException)
    {
        var message = "Invalid plan\r\n" + new string('x', 600) + "diagnostic tail";
        Exception exception = formatException ? new FormatException(message) : new InvalidDataException(message);
        var pass = RunAdmission(conflict: false, exception);

        Assert.StartsWith($"manifest fallback: {exception.GetType().Name}: Invalid plan  ", pass.Run.Detail);
        Assert.DoesNotContain("diagnostic tail", pass.Run.Detail, StringComparison.Ordinal);
        Assert.Null(pass.Run.Receipt);
        Assert.Empty(pass.Run.MemberResults);
        Assert.Equal(0, pass.BackgroundStarts);
        AssertRemainsAdmissible(pass.Candidate, pass.CandidateAdmissible);
        AssertRemainsAdmissible(pass.Peer, pass.PeerAdmissible);
        var line = Assert.Single(pass.Progress, entry => entry.Contains(ContainmentMarker, StringComparison.Ordinal));
        Assert.Contains($"goals={pass.Candidate.Id.Value[..8]},{pass.Peer.Id.Value[..8]}", line, StringComparison.Ordinal);
        Assert.EndsWith("attributed=none attribution=unavailable", line);
    }

    private static Pass RunAdmission(bool conflict, Exception? exception = null)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            Directory.CreateDirectory(Path.Combine(repo, "config"));
            File.WriteAllText(Path.Combine(repo, "config", "acceptance-manifest.json"), """
                {
                  "version": 1,
                  "environmentContract": { "version": 1, "tools": [] },
                  "engine": {
                    "laneTestSourceRoots": ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests"],
                    "balancedLanePool": { "isolationConstraints": [{ "name": "ProcessSpawning" }] }
                  },
                  "checks": [{
                    "name": "infrastructure tests", "type": "dotnet-test",
                    "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"
                  }]
                }
                """);
            Directory.CreateDirectory(Path.Combine(repo, LaneRoot));
            File.WriteAllText(Path.Combine(repo, LaneRoot, "ExistingTests.cs"), """
                namespace Synthetic;
                [Xunit.Collection("SyntheticIsolated")]
                [Xunit.Trait("Isolation", "ProcessSpawning")]
                public class ExistingTests { [Xunit.Fact] public void Runs() {} }
                """);
            RunGit(repo, "add", "config/acceptance-manifest.json", $"{LaneRoot}/ExistingTests.cs");
            RunGit(repo, "commit", "-m", "Seed isolation collection");

            var kernel = new AgentOrchestratorKernel();
            var candidate = CreateCompletedGoal(kernel, "Add a test to an isolated collection", repo);
            var peer = CreateCompletedGoal(kernel, "Add an independent test", repo);
            var trait = conflict ? "" : """[Xunit.Trait("Isolation", "ProcessSpawning")]""";
            var revision = CreateWorktreeCandidate(repo, candidate.Id, $"{LaneRoot}/CandidateTests.cs", $$"""
                namespace Synthetic;
                [Xunit.Collection("SyntheticIsolated")]
                {{trait}}
                public class CandidateTests { [Xunit.Fact] public void Runs() {} }
                """);
            CreateWorktreeCandidate(repo, peer.Id, "tests/Mcg.AgentOrchestrator.Core.Tests/CandidateTests.cs", """
                namespace Independent;
                public class CandidateTests { [Xunit.Fact] public void Runs() {} }
                """);

            IGoalAcceptanceVerifier verifier = exception is null
                ? new SequenceAcceptanceVerifier([])
                : new ManifestThrowingAcceptanceVerifier(exception);
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(), cleanupHooks: CreateIsolatedCleanupContext(workspace.ExecutionDirectory).Hooks);
            var backgroundStarts = 0;
            driver.SetCohortGateBackgroundStartForTests(_ => backgroundStarts++);
            Goal[] goals = [candidate, peer];
            var policy = ConductorAutonomyPolicy.Permissive;
            var selection = ProjectTrainSelection(driver, goals);

            var run = driver.RunMergeTrain(selection, goals, policy, runGateInBackground: true);
            List<string> progress = [];
            PassedMergeTrainReceiptAdmission.RecordMergeTrainResult(selection, goals, policy, run,
                tryHold: null, results: [], tick: 1, progress, (line, lines) => lines.Add(line));

            Assert.Empty(driver.ReadSuppressedGroupedPairs());
            AssertNoMergeTrainWorkspaces(repo);
            var candidateAdmissible =
                driver.ProjectGateReadyCandidate(kernel.GetGoal(candidate.Id), policy) is GateReadyCandidateProjectionResult.Ready;
            var peerAdmissible =
                driver.ProjectGateReadyCandidate(kernel.GetGoal(peer.Id), policy) is GateReadyCandidateProjectionResult.Ready;
            return new(kernel.GetGoal(candidate.Id), kernel.GetGoal(peer.Id), revision, candidateAdmissible,
                peerAdmissible, run, progress, backgroundStarts);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    private static void AssertRemainsAdmissible(Goal goal, bool admissible)
    {
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Null(goal.LatestAcceptanceFailure);
        Assert.True(admissible);
    }

    private sealed record Pass(Goal Candidate, Goal Peer, string CandidateRevision, bool CandidateAdmissible,
        bool PeerAdmissible, ConductorMergeTrainRunResult Run, IReadOnlyList<string> Progress, int BackgroundStarts);
}
