using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using static ConductorDriverSharedHelpers;

// Parallel-safe. Each test creates a separate Git repository and an in-memory goal.
public sealed class TesterFindingRouteUnavailableReasonTests
{
    private static readonly DateTimeOffset DispatchTime = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly ReviewFinding Finding = new("unroutable-source-defect", ReviewFindingState.Open,
        new("src/Example.cs", "Example.Check"), "The candidate drops the validation result.",
        FindingSeverity.Blocking, FindingCategory.Correctness);

    [Fact]
    public void CandidateCommittedOutsideDeveloperDispatchNamesNoDispatchOwner()
    {
        using var repository = new CandidateRepository();
        var goal = CreateGoal(repository, repeat: false,
            repository.DeveloperDispatch(repository.Candidate, repository.Candidate),
            repository.DeveloperDispatch(repository.OtherParent, repository.OtherParent),
            null);

        var escalation = ObserveUnavailableRoute(repository, goal);

        Assert.Contains("could not be routed to an upstream Developer task", escalation);
        Assert.Contains($"no Developer dispatch owns reviewed commit {repository.Candidate}", escalation);
        Assert.Contains($"reviewed_commit={repository.Candidate}", escalation);
        Assert.Contains($"first_parent_output_commit={repository.Output}", escalation);
        Assert.Contains($"developer_last_result_commits=[00000001={repository.Candidate}, " +
            $"00000002={repository.OtherParent}, 00000003=unavailable]", escalation);
    }

    [Fact]
    public void GoalWithoutUpstreamDeveloperNamesNoUpstreamDeveloper()
    {
        using var repository = new CandidateRepository();
        var goal = CreateGoal(repository, repeat: false);

        var escalation = ObserveUnavailableRoute(repository, goal);

        Assert.Contains("no upstream Developer task precedes Tester task", escalation);
        Assert.DoesNotContain("no Developer dispatch owns", escalation);
        Assert.DoesNotContain("upstream Developer tasks own", escalation);
        Assert.Contains("developer_last_result_commits=[none]", escalation);
    }

    [Fact]
    public void TwoOwningDevelopersNameMultipleOwners()
    {
        using var repository = new CandidateRepository();
        var owner = repository.DeveloperDispatch(repository.Base, repository.Candidate);
        var goal = CreateGoal(repository, repeat: false, owner, owner,
            repository.DeveloperDispatch(repository.OtherParent, repository.OtherParent));

        var escalation = ObserveUnavailableRoute(repository, goal);

        Assert.Contains($"2 upstream Developer tasks own reviewed commit {repository.Candidate} (00000001, 00000002)", escalation);
        Assert.DoesNotContain("no upstream Developer task precedes", escalation);
        Assert.DoesNotContain("no Developer dispatch owns", escalation);
        Assert.Contains($"developer_last_result_commits=[00000001={repository.Candidate}, " +
            $"00000002={repository.Candidate}, 00000003={repository.OtherParent}]", escalation);
    }

    [Fact]
    public void UniqueOwningDeveloperRemainsTarget()
    {
        using var repository = new CandidateRepository();
        var goal = CreateGoal(repository, repeat: false,
            repository.DeveloperDispatch(repository.Candidate, repository.Candidate),
            repository.DeveloperDispatch(repository.Base, repository.Candidate));
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        var owner = goal.Tasks.Single(task => task.Id.Value == "00000002000000000000000000000000");

        Assert.Same(owner, TesterFindingDeveloperTargetPolicy.Select(goal, tester, repository.Root));
        var trigger = MakeDriver(executionDirectory: repository.Root).BuildTesterDeveloperOwnedFindingTrigger(goal, tester);
        Assert.NotNull(trigger);
        Assert.Same(owner, trigger.TargetTask);
        Assert.Equal(TesterFindingTargetReason.UniqueOwner,
            TesterFindingTargetDiagnosis.Diagnose(goal, tester, repository.Root).Reason);
    }

    [Fact]
    public void RepeatedFindingWithoutTargetCarriesFirstTimeDiagnosis()
    {
        using var repository = new CandidateRepository();
        var dispatch = repository.DeveloperDispatch(repository.Candidate, repository.Candidate);
        var first = ObserveUnavailableRoute(repository, CreateGoal(repository, repeat: false, dispatch));
        var repeat = ObserveUnavailableRoute(repository, CreateGoal(repository, repeat: true, dispatch));

        var expectedDiagnosis = $"no Developer dispatch owns reviewed commit {repository.Candidate}. " +
            $"reviewed_commit={repository.Candidate} first_parent_output_commit={repository.Output} " +
            $"developer_last_result_commits=[00000001={repository.Candidate}].";
        Assert.Contains(expectedDiagnosis, first);
        Assert.Contains(expectedDiagnosis, repeat);
        Assert.Contains($"stable_id={Finding.StableId}", repeat);
        Assert.Contains("Operator decision required.", repeat);
    }

    private static string ObserveUnavailableRoute(CandidateRepository repository, Goal goal)
    {
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        var driver = MakeDriver(executionDirectory: repository.Root);
        var trigger = driver.BuildTesterDeveloperOwnedFindingTrigger(goal, tester);
        Assert.NotNull(trigger);
        Assert.Null(trigger.TargetTask);

        Assert.True(TesterDeveloperOwnedFindingDecision.TryObserveSettledEvidence(
            driver, goal, tester, ConductorAutonomyPolicy.Permissive, [Finding], out var observation));
        Assert.Equal(FailedGoalFindingObservationKind.FindingRouteUnavailable, observation.Kind);
        return Assert.IsType<string>(observation.Evidence);
    }

    private static Goal CreateGoal(CandidateRepository repository, bool repeat, params TaskDispatchSnapshot?[] developerDispatches)
    {
        var (seed, goal) = SoftwareGoal();
        var snapshot = seed.ExportSnapshot().Goals.Single();
        var developer = snapshot.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        var developerVerification = new TaskVerificationSnapshot(
            "develop", repository.Root, 0, "ok", "", DispatchTime.AddMinutes(1));
        var tasks = developerDispatches.Select((dispatch, index) => developer with
        {
            Id = $"{index + 1:D8}000000000000000000000000",
            Status = WorkTaskStatus.Completed,
            LastDispatch = dispatch,
            DispatchHistory = dispatch is null ? [] : [dispatch],
            LastVerification = developerVerification,
            VerificationHistory = [developerVerification],
        }).ToList();

        var stdout = string.Join(Environment.NewLine,
            "WORKER_RESULT:", "files: none", "commands: inspect candidate", "tests: pass - focused checks passed",
            "commit: none", "blockers: none", $"findings: {JsonSerializer.Serialize(new[] { Finding })}",
            "verdict: needs-work", "model_fit: fixture/model - adequate - routing fixture",
            "skills: none", "confidence: high", "END_WORKER_RESULT");
        var first = new TaskVerificationSnapshot("test", repository.Root, 0, stdout, "",
            DispatchTime.AddMinutes(3), ReviewedCommit: repository.Candidate, MergedReviewFindings: [Finding],
            WorkerResultPresent: true, AuthoritativeStandardOutput: stdout, DispatchStartedAt: DispatchTime.AddMinutes(2));
        var current = repeat
            ? first with { DispatchStartedAt = DispatchTime.AddMinutes(4), CompletedAt = DispatchTime.AddMinutes(5) }
            : first;
        var testerDispatch = new TaskDispatchSnapshot("test-worker", "test", repository.Root,
            current.DispatchStartedAt!.Value, BaseCommit: repository.Candidate, ResultCommit: repository.Candidate);
        tasks.Add(snapshot.Tasks.Single(task => task.RequiredRole == AgentRole.Tester) with
        {
            Status = WorkTaskStatus.Failed,
            LastVerification = current,
            VerificationHistory = repeat ? [first, current] : [current],
            LastDispatch = testerDispatch,
            DispatchHistory = [testerDispatch],
        });

        var kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot(
            [snapshot with { Tasks = tasks, Timeline = [] }], []));
        return kernel.GetGoal(goal.Id);
    }

    private sealed class CandidateRepository : IDisposable
    {
        internal string Root { get; } = SharedTestSupport.CreateTempDirectory();
        internal string Base { get; }
        internal string Output { get; }
        internal string OtherParent { get; }
        internal string Candidate { get; }

        internal CandidateRepository()
        {
            Run("init", "--initial-branch=fixture");
            Run("config", "user.name", "Routing fixture");
            Run("config", "user.email", "routing@example.test");
            var treeSha = Run("write-tree");
            Base = Run("commit-tree", treeSha, "-m", "base");
            Output = Run("commit-tree", treeSha, "-p", Base, "-m", "worktree output");
            OtherParent = Run("commit-tree", treeSha, "-p", Base, "-m", "unrelated output");
            Candidate = Run("commit-tree", treeSha, "-p", Output, "-p", OtherParent, "-m", "reviewed merge");
            Run("update-ref", "refs/heads/fixture", Candidate);
        }

        internal TaskDispatchSnapshot DeveloperDispatch(string baseCommit, string resultCommit) =>
            new("test-worker", "develop", Root, DispatchTime, BaseCommit: baseCommit, ResultCommit: resultCommit);

        private string Run(params string[] arguments)
        {
            var result = InfrastructureTestSupport.RunGitProbe(Root, arguments);
            Assert.True(result.Succeeded, result.ToString());
            return result.StandardOutput.Trim();
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
    }
}
