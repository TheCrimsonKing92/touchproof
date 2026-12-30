using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class LandingExecutorProspectiveEvidenceTests : Xunit.IClassFixture<IsolatedDotnetRootFixture>
{
    [Fact]
    public void WaitIntroducedAtFinalCallbackPreventsIndividualRefPublication()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal) = LandingExecutorGitFixture.CreateAcceptedCandidate(repo, "src/late-wait.txt");
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            var integrationBefore = LandingExecutorGitFixture.ReadGit(repo, "for-each-ref", "--format=%(objectname)", "refs/heads/integration");
            HumanInputRequest? wait = null;
            var callbacks = 0;

            var result = LandingExecutor.Execute(kernel, goal, workspace, mutationBlocker: () =>
            {
                if (++callbacks == 2)
                    wait = kernel.RequestHumanInputDeduplicated(goal.Id, null, "Late required evidence",
                        kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "Acceptance").Request;
                return null;
            });

            Assert.Equal(2, callbacks);
            Assert.NotNull(wait);
            Assert.False(result.MainAdvanced);
            Assert.Contains(wait.Id.Value, result.Message, StringComparison.Ordinal);
            Assert.False(wait.IsCompleted);
            Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            Assert.Equal(integrationBefore, LandingExecutorGitFixture.ReadGit(repo, "for-each-ref", "--format=%(objectname)", "refs/heads/integration"));
            Assert.DoesNotContain(GoalOperationJournal.Read(repo, goal.Id).Entries,
                entry => entry.Operation == "conductor:land" && entry.Status == GoalOperationStatus.Completed);
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_WriterFails_EscalatesWithFailureAndKeepsMain(bool blockEventFile)
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal) = LandingExecutorGitFixture.CreateAcceptedCandidate(repo, "src/writer-failure.txt");
            var candidate = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", GoalWorktrees.BranchName(goal.Id));
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            Assert.NotEqual(mainBefore, candidate);
            var wait = kernel.RequestHumanInputDeduplicated(goal.Id, goal.Tasks.Single().Id,
                "Named gate results", kind: HumanWaitKind.ProspectiveAcceptanceEvidence,
                evidenceOwner: "acceptance-gate", testNames: [ProspectiveEvidenceGateFixture.IncidentClass]).Request;
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);
            var eventsDirectory = Path.Combine(workspace.OrchestratorDirectory, "blocked-events");
            var writer = new GoalLifecycleEventWriter(eventsDirectory);
            var blockedPath = blockEventFile ? writer.EventFilePath(goal.Id) : eventsDirectory;
            if (blockEventFile)
                Directory.CreateDirectory(blockedPath);
            else
                File.WriteAllText(blockedPath, "A file cannot be an events directory.");
            kernel.SetEventWriter(new Mcg.AgentOrchestrator.Infrastructure.Tests.LegacyWriter
            {
                OnTimelineEntry = entry =>
                {
                    if (entry.Kind == ProgressKind.HumanInputReceived)
                        GoalEventsJournal.Deliver(eventsDirectory, entry, wait.Id.Value);
                }
            });

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.False(result.MainAdvanced);
            Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
            Assert.Equal(2, escalation.Decision!.Rung);
            Assert.Contains(wait.Id.Value[..8], escalation.Reason, StringComparison.Ordinal);
            Assert.Contains(nameof(HumanWaitKind.ProspectiveAcceptanceEvidence), escalation.Reason, StringComparison.Ordinal);
            Assert.Contains("submission failed:", escalation.Reason, StringComparison.Ordinal);
            Assert.Contains(blockEventFile ? nameof(UnauthorizedAccessException) : nameof(IOException), escalation.Reason, StringComparison.Ordinal);
            Assert.Contains(blockedPath, escalation.Reason, StringComparison.Ordinal);
            Assert.False(wait.IsCompleted);
            Assert.Null(wait.Answer);
            Assert.Empty(wait.AnswerHistory);
            Assert.Equal(wait.Id, Assert.Single(kernel.GetPendingHumanInput(goal.Id)).Id);
            Assert.DoesNotContain(goal.Timeline, entry => entry.Kind == ProgressKind.HumanInputReceived);
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void PassingNamedGateEvidenceLandsCandidateWithoutRungTwoEscalation()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal) = LandingExecutorGitFixture.CreateAcceptedCandidate(repo, "src/named-evidence.txt");
            var candidate = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", GoalWorktrees.BranchName(goal.Id));
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            Assert.NotEqual(mainBefore, candidate);
            var wait = kernel.RequestHumanInputDeduplicated(goal.Id, goal.Tasks.Single().Id,
                "Named gate results", kind: HumanWaitKind.ProspectiveAcceptanceEvidence,
                evidenceOwner: "acceptance-gate", testNames: [ProspectiveEvidenceGateFixture.IncidentClass]).Request;
            var (attemptId, trx, _) = ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.True(result.MainAdvanced);
            Assert.IsNotType<LandingDecision.Escalate>(result.Decision);
            var mainAfter = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            Assert.NotEqual(mainBefore, mainAfter);
            Assert.Equal(result.MergeCommitSha, mainAfter);
            Assert.Equal(0, GitCli.Run(repo, "merge-base", "--is-ancestor", candidate, "main").ExitCode);
            Assert.Equal("goal work", LandingExecutorGitFixture.ReadGit(repo, "show", "main:src/named-evidence.txt"));
            Assert.True(wait.IsCompleted);
            Assert.Contains(attemptId, wait.Answer, StringComparison.Ordinal);
            Assert.Contains(trx, wait.Answer, StringComparison.Ordinal);
            Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void FailedNamedRowEscalatesAtRungTwoWithWaitAndTestDetailsAndKeepsMain()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal) = LandingExecutorGitFixture.CreateAcceptedCandidate(repo, "src/failed-evidence.txt");
            var candidate = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", GoalWorktrees.BranchName(goal.Id));
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            var names = ProspectiveEvidenceGateFixture.IncidentRows;
            var wait = kernel.RequestHumanInputDeduplicated(goal.Id, goal.Tasks.Single().Id,
                "Named gate results", kind: HumanWaitKind.ProspectiveAcceptanceEvidence,
                evidenceOwner: "acceptance-gate", testNames: names).Request;
            var rows = ProspectiveEvidenceGateFixture.PassingRows.ToArray();
            rows[^1] = (rows[^1].Name, "Failed");
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory, goal, candidate, rows);

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.False(result.MainAdvanced);
            Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
            Assert.Equal(2, escalation.Decision!.Rung);
            Assert.Contains(wait.Id.Value[..8], escalation.Reason, StringComparison.Ordinal);
            Assert.Contains(nameof(HumanWaitKind.ProspectiveAcceptanceEvidence), escalation.Reason, StringComparison.Ordinal);
            Assert.Contains(names[^1], escalation.Reason, StringComparison.Ordinal);
            Assert.False(wait.IsCompleted);
            Assert.Null(wait.Answer);
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }
}
