using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class ExitReconcileBuildControlSupport
{
    internal static async Task TerminalSweep_InapplicableBuild_RejectsWithoutConsumption(
        string control, string diagnostic)
    {
        using var fixture = new ExitReconcileBuildFixture();
        var invocation = await fixture.CompleteNativeDispatch();
        ApplyAndSweepControl(fixture, invocation, control, diagnostic);
    }

    internal static void ApplyControl(
        ExitReconcileBuildFixture fixture, WorkerBuildInvocation invocation, string control)
    {
        Assert.Equal(WorkerBuildOutcome.Success, invocation.Outcome);
        if (control == "tree")
            File.AppendAllText(Path.Combine(fixture.Build.RepositoryRoot, WorkerBuildRequestFixture.Source),
                "\npublic class AfterBuild { }");
        else
        {
            // These controls exercise consumption of legacy, database-only history.
            // The journal was already applied before the fixture rewrites that history.
            if (control != "scope")
                File.Delete(Assert.Single(fixture.Build.Journal.Files()));
            fixture.RewriteTask(task => control switch
            {
                "missing" => task with { WorkerBuildInvocations = [] },
                "scope" => task with { LastDispatch = task.LastDispatch! with
                {
                    WorkerBuildScope = task.LastDispatch.WorkerBuildScope! with { RetainedMetadataBase64 = "invalid!" }
                } },
                _ => task with { WorkerBuildInvocations = [control switch
                {
                    "prior-dispatch" => invocation with
                    {
                        DispatchAt = invocation.DispatchAt.AddTicks(-1), DispatchId = "prior-dispatch"
                    },
                    "other-dispatch" => invocation with { DispatchId = "other-unconsumed-dispatch" },
                    "worktree" => invocation with { WorktreeRoot = fixture.Build.Root },
                    "invalid-apparatus" => invocation with
                    {
                        Projects = [], Children = [], Outcome = WorkerBuildOutcome.CapacityBeforeStart, CompilerExitCode = null,
                        Observations = [new(WorkerBuildPhase.Requested, invocation.DispatchAt),
                            new(WorkerBuildPhase.WaitingForBuildSlot, invocation.DispatchAt),
                            new(WorkerBuildPhase.Completed, invocation.DispatchAt)]
                    },
                    _ => invocation with { Projects = [] }
                }] }
            });
        }

        fixture.Reload();
        switch (control)
        {
            case "missing":
                Assert.Empty(fixture.Task.WorkerBuildInvocations);
                break;
            case "scope":
                Assert.Equal("invalid!", fixture.Task.LastDispatch!.WorkerBuildScope!.RetainedMetadataBase64);
                break;
            case "tree":
                Assert.True(WorktreeTreeDigest.TryCompute(fixture.Build.RepositoryRoot, out var digest, out _));
                Assert.NotEqual(invocation.TreeDigest, digest);
                break;
            case "coverage":
            case "invalid-apparatus":
                Assert.Empty(fixture.StoredInvocation().Projects);
                break;
            case "worktree":
                Assert.NotEqual(invocation.WorktreeRoot, fixture.StoredInvocation().WorktreeRoot);
                break;
            default:
                Assert.NotEqual(invocation.DispatchId, fixture.StoredInvocation().DispatchId);
                Assert.False(fixture.StoredInvocation().Consumed);
                break;
        }
    }

    internal static void ApplyAndSweepControl(
        ExitReconcileBuildFixture fixture, WorkerBuildInvocation invocation, string control, string diagnostic)
    {
        ApplyControl(fixture, invocation, control);
        var runner = fixture.ControlledCompletionRunner();
        Assert.Equal(1, fixture.TerminalSweep(runner: runner));

        if (control is "missing" or "tree")
        {
            AssertPendingCompletion(fixture);
        }
        else
        {
            AssertRejected(fixture, "worker_build_host=" + diagnostic);
            Assert.Null(fixture.Task.CompletionBuildEvidence);
            Assert.Equal(0, fixture.CompletionLaunches);
        }
        var stored = fixture.Build.Operations.Load(fixture.Build.GoalId.Value)
            .GetTask(fixture.Build.GoalId, fixture.Build.TaskId).WorkerBuildInvocations;
        if (control == "missing") Assert.Empty(stored);
        else
        {
            var after = Assert.Single(stored);
            Assert.Equal(invocation.Id, after.Id);
            Assert.False(after.Consumed);
            Assert.Equal(invocation.Version, after.Version);
        }
    }

    internal static CompletionOutcome AssertPendingCompletion(
        ExitReconcileBuildFixture fixture, Action<BackgroundDispatchRunner>? afterReload = null)
    {
        var operation = Assert.IsType<CompletionBuildEvidenceOperation>(fixture.Task.CompletionBuildEvidence);
        Assert.Equal(CompletionBuildEvidencePhase.Pending, operation.Phase);
        Assert.Equal(new[] { WorkerBuildRequestFixture.Project }, operation.Projects);
        Assert.True(WorktreeTreeDigest.TryCompute(fixture.Build.RepositoryRoot, out var currentDigest, out _));
        Assert.Equal(currentDigest, operation.TreeDigest);
        Assert.Equal(fixture.Task.LastDispatch!.DispatchedAt, operation.DispatchAt);
        Assert.Null(fixture.Task.LastVerification);
        Assert.Null(fixture.Task.LastDispatch.ResultCommit);
        Assert.Equal(1, fixture.CompletionLaunches);
        fixture.Save();
        fixture.Reload();
        Assert.Equal(currentDigest, fixture.Task.CompletionBuildEvidence!.TreeDigest);
        var secondRunner = fixture.ControlledCompletionRunner();
        secondRunner.RefreshLatestProcess(fixture.Kernel, fixture.Build.GoalId, fixture.Build.TaskId);
        Assert.Equal(operation.Id, fixture.Task.CompletionBuildEvidence!.Id);
        Assert.Equal(1, fixture.CompletionLaunches);
        Assert.Null(fixture.Task.LastVerification);
        afterReload?.Invoke(secondRunner);
        fixture.ReleaseCompletion();
        secondRunner.RefreshLatestProcess(fixture.Kernel, fixture.Build.GoalId, fixture.Build.TaskId);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Task.Status);
        Assert.True(fixture.Task.LastVerification!.CompletionVerdictVerifiedSuccess, fixture.Describe());
        Assert.True(fixture.Task.CompletionBuildEvidence.Applied);
        Assert.NotNull(fixture.Task.LastDispatch.ResultCommit);
        Assert.Single(fixture.Task.VerificationHistory);
        Assert.Equal(1, fixture.CompletionLaunches);
        return CaptureCompletion(fixture);
    }

    private static CompletionOutcome CaptureCompletion(ExitReconcileBuildFixture fixture)
    {
        var build = fixture.Build;
        var task = fixture.Task;
        var storedTask = build.Operations.Load(build.GoalId.Value).GetTask(build.GoalId, build.TaskId);
        return new(task.Status, task.LastVerification!.CompletionVerdictVerifiedSuccess,
            task.CompletionBuildEvidence!.Applied, task.LastDispatch!.ResultCommit is not null,
            fixture.CompletionLaunches, task.VerificationHistory.Count, storedTask.WorkerBuildInvocations.Count);
    }

    internal sealed record CompletionOutcome(
        WorkTaskStatus Status,
        bool VerifiedSuccess,
        bool EvidenceApplied,
        bool HasResultCommit,
        int CompletionLaunches,
        int VerificationHistoryCount,
        int StoredInvocationCount);

    internal static RejectionOutcome CaptureRejection(ExitReconcileBuildFixture fixture)
    {
        var verification = Assert.IsType<TaskVerificationRecord>(fixture.Task.LastVerification);
        var after = fixture.StoredInvocation();
        var diagnostic = Assert.Single(verification.StandardError.Split('\n'),
            line => line.StartsWith("worker_build_host=", StringComparison.Ordinal)).TrimEnd('\r');
        return new(verification.Succeeded, verification.CompletionVerdictVerifiedSuccess,
            verification.OrchestratorFailureReason, fixture.Task.Status, diagnostic,
            after.Version, after.Consumed,
            fixture.Task.CompletionBuildEvidence is not null, fixture.CompletionLaunches);
    }

    internal sealed record RejectionOutcome(
        bool Succeeded,
        bool VerifiedSuccess,
        string? FailureReason,
        WorkTaskStatus Status,
        string Diagnostic,
        int StoredInvocationVersion,
        bool Consumed,
        bool HasCompletionEvidence,
        int CompletionLaunches);

    internal static void AssertRejected(ExitReconcileBuildFixture fixture, string diagnostic)
    {
        Assert.NotNull(fixture.Task.LastVerification);
        Assert.False(fixture.Task.LastVerification.Succeeded, fixture.Describe());
        Assert.False(fixture.Task.LastVerification.CompletionVerdictVerifiedSuccess, fixture.Describe());
        Assert.Contains(diagnostic, fixture.Task.LastVerification.StandardError);
        Assert.NotEqual(WorkTaskStatus.Completed, fixture.Task.Status);
        Assert.Null(fixture.Task.LastDispatch!.ResultCommit);
        Assert.DoesNotContain(fixture.Task.VerificationHistory, verification => verification.Succeeded);
        Assert.Contains(" M " + WorkerBuildRequestFixture.Source,
            fixture.Build.Git("status", "--short").Replace('\r', ' '));
    }
}
