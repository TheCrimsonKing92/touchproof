using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

[Xunit.Collection("IsolatedProcessSpawningShardF")]
public sealed class DocsOnlyTesterNotApplicableTests
{
    private const string TesterOwnerCriterion = "Verify that the examples render. Tester owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string TesterExecutorCriterion = "Check the links in the guide. Developer owns; Tester executes. TEST-VERIFIABLE.";
    private const string DocsPath = "docs/guide.md";
    private const string SourcePath = "src/Behavior.cs";

    [Xunit.Fact]
    public void DocsOnlyCandidateWithoutTesterCriterion_CompletesTesterNotApplicableAndDispatchesReviewer()
    {
        const string anotherDoc = "README.txt";
        using var scenario = new Scenario(["Describe the Tester workflow. Developer owns; Acceptance executes."],
            [DocsPath, anotherDoc]);

        var result = scenario.Driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Permissive);

        Xunit.Assert.IsNotType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Xunit.Assert.Empty(scenario.Escalations);
        Xunit.Assert.Equal([AgentRole.Reviewer], scenario.Dispatches);
        Xunit.Assert.Equal(WorkTaskStatus.Completed, scenario.Tester.Status);
        Xunit.Assert.Null(scenario.Tester.LastDispatch);

        var restored = AgentOrchestratorKernel.FromSnapshot(scenario.Kernel.ExportSnapshot());
        var restoredTester = restored.GetTask(scenario.Goal.Id, scenario.Tester.Id);
        var verdict = Xunit.Assert.Single(restoredTester.VerificationHistory);
        Xunit.Assert.Equal(TaskOutcomeRules.TesterNotApplicable.Token, verdict.CompletionVerdictRule);
        Xunit.Assert.True(verdict.CompletionVerdictVerifiedSuccess);
        Xunit.Assert.Equal(scenario.CandidateSha, verdict.ReviewedCommit);
        Xunit.Assert.Contains(DocsPath, verdict.StandardOutput, StringComparison.Ordinal);
        Xunit.Assert.Contains(anotherDoc, verdict.StandardOutput, StringComparison.Ordinal);

        Xunit.Assert.False(scenario.Driver.TryRunDeveloperCompletionStructuralPreflight(
            scenario.Goal, scenario.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive,
            GoalLifecycleState.WorkspaceReady, out _));
        Xunit.Assert.Single(scenario.Tester.VerificationHistory);
        Xunit.Assert.Equal([AgentRole.Reviewer], scenario.Dispatches);
    }

    [Xunit.Fact]
    public void DocsOnlyCandidateWithTesterCriterion_DispatchesTesterAndEscalationNamesCriterion()
    {
        using var scenario = new Scenario([TesterOwnerCriterion, TesterExecutorCriterion], [DocsPath]);

        var escalation = scenario.CompleteTesterRoundsAndEvaluateRecovery();

        var ownerIndex = escalation.Reason.IndexOf(TesterOwnerCriterion, StringComparison.Ordinal);
        var executorIndex = escalation.Reason.IndexOf(TesterExecutorCriterion, StringComparison.Ordinal);
        Xunit.Assert.True(ownerIndex >= 0, escalation.Reason);
        Xunit.Assert.True(executorIndex > ownerIndex, escalation.Reason);
    }

    [Xunit.Fact]
    public void MixedDocsAndSourceCandidate_DispatchesTesterAndKeepsRecoveryReason()
    {
        using var scenario = new Scenario([TesterOwnerCriterion], [DocsPath, SourcePath]);

        var escalation = scenario.CompleteTesterRoundsAndEvaluateRecovery();

        var tester = scenario.Tester;
        var rounds = TesterInconclusiveRoundInputsReader.Read(scenario.Goal, tester)!;
        var evidence = DispatchFailureClassifier.Classify(tester, tester.LastVerification!).EvidenceSummary;
        Xunit.Assert.Equal(
            $"Tester task {tester.Id.Value[..8]} stayed verification-inconclusive on unchanged inputs; operator action required. {rounds.DescribeUnchanged(evidence)}",
            escalation.Reason);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void MissingOrEmptyCandidateDiff_DispatchesTester(bool missingIntegrationBranch)
    {
        using var scenario = new Scenario([], missingIntegrationBranch ? [DocsPath] : []);
        if (missingIntegrationBranch)
            RunGit(scenario.WorktreePath, "branch", "-D", TrunkBranchName.Default);

        scenario.AssertTesterDispatch();
    }

    private sealed class Scenario : IDisposable
    {
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly RoundClock _clock = new();
        private const string TesterCommand = "fixture-verify";

        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal TaskSpec Tester { get; }
        internal ConductorDriver Driver { get; }
        internal string WorktreePath { get; }
        internal string CandidateSha { get; }
        internal List<AgentRole> Dispatches { get; } = [];
        internal List<string> Escalations { get; } = [];

        internal Scenario(IReadOnlyList<string> criteria, IReadOnlyList<string> paths)
        {
            Kernel = new(_clock);
            Goal = GoalLifecycleCommands.CreateAndActivateGoal(Kernel, DefaultAgents(), "Route the Tester from the candidate diff");
            Kernel.SetGoalRefinedSpec(Goal.Id, new RefinedSpec(Goal.Objective, criteria, VerificationClass.TestVerifiable, [], []));
            Tester = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            foreach (var task in Goal.Tasks.TakeWhile(task => task.Id != Tester.Id))
                PassVerification(Kernel, Goal, task);

            WorktreePath = GoalWorktrees.WorktreePath(_root, Goal.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(WorktreePath)!);
            RunGit(_root, "init", "--initial-branch", TrunkBranchName.Default);
            RunGit(_root, "config", "user.name", "Conductor Test");
            RunGit(_root, "config", "user.email", "conductor-test@example.invalid");
            RunGit(_root, "commit", "--allow-empty", "-m", "Baseline");
            RunGit(_root, "checkout", "--detach");
            RunGit(_root, "worktree", "add", "-b", GoalWorktrees.BranchName(Goal.Id), WorktreePath, TrunkBranchName.Default);
            foreach (var path in paths)
            {
                var file = Path.Combine(WorktreePath, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "candidate content");
            }
            RunGit(WorktreePath, "add", "--all");
            RunGit(WorktreePath, "commit", "--allow-empty", "-m", "Candidate");
            var head = GitCli.Run(WorktreePath, "rev-parse", "HEAD");
            Xunit.Assert.True(head.Succeeded, head.Error);
            CandidateSha = head.Output.Trim();
            Kernel.ConfigureCandidateIdentityResolver(_ => new CandidateIdentity(CandidateSha, "baseline", "manifest"));

            Driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                executionDirectory: _root,
                getPreReviewEvidenceContext: _ => NoPreReviewContext(CandidateSha),
                dispatchAndStart: goal =>
                {
                    var task = goal.Tasks.First(task => task.Status == WorkTaskStatus.Assigned);
                    Dispatches.Add(task.RequiredRole);
                    Kernel.RecordTaskDispatch(goal.Id, task.Id, new("fixture", TesterCommand, WorktreePath, _clock.Next()));
                    return DispatchStartOutcome.Started();
                },
                writeEscalation: (_, _, reason) => Escalations.Add(reason));
            Driver.ConfigureDeveloperCompletionStructuralPreflightRetry(Kernel);
            Driver.OverrideDeveloperCompletionStructuralPreflightForTests(_ => new(false, "Fixture structural checks passed."),
                TimeSpan.FromSeconds(30));
        }

        internal void AssertTesterDispatch()
        {
            var result = Driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Permissive);
            Xunit.Assert.IsNotType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
            Xunit.Assert.Equal(AgentRole.Tester, Dispatches[^1]);
            Xunit.Assert.Equal(WorkTaskStatus.Running, Tester.Status);
            Xunit.Assert.DoesNotContain(Tester.VerificationHistory,
                round => round.CompletionVerdictRule == TaskOutcomeRules.TesterNotApplicable.Token);
        }

        internal FailedGoalRecoveryDecision CompleteTesterRoundsAndEvaluateRecovery()
        {
            AssertTesterDispatch();
            Xunit.Assert.Equal([AgentRole.Tester], Dispatches);
            RecordInconclusiveTesterResult();
            Kernel.RetryTask(Goal.Id, Tester.Id, "Repeat with unchanged inputs.", RetryCause.EnvironmentApparatusFailure);
            AssertTesterDispatch();
            Xunit.Assert.Equal([AgentRole.Tester, AgentRole.Tester], Dispatches);
            RecordInconclusiveTesterResult();

            var facts = Driver.BuildFailedGoalRecoveryFacts(Goal, ConductorAutonomyPolicy.Permissive, GoalLifecycleState.Failed);
            var escalation = FailedGoalRecoveryPolicy.Evaluate(facts);
            Xunit.Assert.Equal(FailedGoalRecoveryAction.Escalate, escalation.Action);
            Xunit.Assert.Equal("verification-inconclusive-unchanged-inputs", escalation.DiscriminatingEvidence);
            return escalation;
        }

        private void RecordInconclusiveTesterResult()
        {
            const string output = "WORKER_RESULT:\nfiles: none\ntests: inconclusive - Fixture receipts\nblockers: none\nEND_WORKER_RESULT";
            var started = Tester.LastDispatch!.DispatchedAt;
            Kernel.RecordDispatchExecutionResult(Goal.Id, Tester.Id,
                new(TesterCommand, WorktreePath, 0, output, "", _clock.Next(),
                    WorkerResultPresent: true, DispatchStartedAt: started));
            Xunit.Assert.Equal(WorkTaskStatus.Failed, Tester.Status);
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
    }

    private sealed class RoundClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Next() => UtcNow = UtcNow.AddSeconds(1);
    }
}
