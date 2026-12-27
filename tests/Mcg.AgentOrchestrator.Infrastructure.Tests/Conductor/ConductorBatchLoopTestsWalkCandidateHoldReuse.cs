using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

public sealed class ConductorBatchLoopTestsWalkCandidateHoldReuse
{
    [Fact]
    public void ConsecutiveWalksReusePreflightUntilEitherRevisionChanges()
    {
        using var fixture = new CandidateFixture();
        var calls = 0;
        fixture.Driver.OverrideDeveloperCompletionStructuralPreflightForTests(_ =>
        {
            Interlocked.Increment(ref calls);
            return CandidateFixture.Passed;
        }, CandidateFixture.Bound);

        fixture.Walk();
        Assert.Equal(1, calls);
        fixture.Walk();
        Assert.Equal(1, calls);
        var expectedPassNote = "developer-completion structural pre-check passed: " + CandidateFixture.Passed.Message +
            "\n" + MainDriftDeveloperRoute.NoDispatchedMainDiagnostic;
        Assert.Equal(2, fixture.Notes.Count(note => string.Equals(note, expectedPassNote, StringComparison.Ordinal)));

        fixture.CommitCandidate();
        fixture.Walk();
        Assert.Equal(2, calls);
        fixture.Walk();
        Assert.Equal(2, calls);

        fixture.Git("update-ref", "refs/heads/main", "HEAD");
        fixture.Walk();
        Assert.Equal(3, calls);
        fixture.Walk();
        Assert.Equal(3, calls);
    }

    [Fact]
    public void DirtyAndIgnoredSourceBypassReuseAndFailedComputationRetries()
    {
        using var fixture = new CandidateFixture();
        var calls = 0;
        fixture.Driver.OverrideDeveloperCompletionStructuralPreflightForTests(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new IOException("transient fixture read error");
            return CandidateFixture.Passed;
        }, CandidateFixture.Bound);

        fixture.Walk();
        Assert.Contains(fixture.Notes, note => note.Contains("pre-check skipped: IOException: transient fixture read error", StringComparison.Ordinal));
        fixture.Walk();
        fixture.Walk();
        Assert.Equal(2, calls);

        File.AppendAllText(Path.Combine(fixture.Worktree, "candidate.cs"), "// dirty\n");
        fixture.Walk();
        fixture.Walk();
        Assert.Equal(4, calls);
        fixture.Git("checkout", "--", "candidate.cs");

        var ignored = Path.Combine(fixture.Worktree, "ignored.cs");
        File.WriteAllText(ignored, "// ignored input\n");
        fixture.Walk();
        fixture.Walk();
        Assert.Equal(6, calls);
        File.Delete(ignored);
        fixture.Walk();
        fixture.Walk();
        Assert.Equal(7, calls);
    }

    [Fact]
    public void ProjectHomeManifestContentInvalidatesSameRevisions()
    {
        using var fixture = new CandidateFixture();
        var home = Directory.CreateDirectory(Path.Combine(fixture.Root, "project-home")).FullName;
        var manifest = Path.Combine(home, "acceptance-manifest.json");
        File.WriteAllText(manifest, "{}");
        var memo = new DeveloperCompletionStructuralPreflightMemo();
        var calls = 0;
        DeveloperCompletionStructuralFindings Read() => memo.Run(fixture.Goal.Id, fixture.Worktree, "main", home,
            () => { Interlocked.Increment(ref calls); return CandidateFixture.Passed; }, CandidateFixture.Bound);

        Read();
        Read();
        Assert.Equal(1, calls);
        File.WriteAllText(manifest, "{ }");
        Read();
        Read();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ConcurrentRequestsShareTheRunningComputation()
    {
        using var fixture = new CandidateFixture();
        var memo = new DeveloperCompletionStructuralPreflightMemo();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        DeveloperCompletionStructuralFindings Compute()
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return CandidateFixture.Passed;
        }

        Task<DeveloperCompletionStructuralFindings> Request(Action<string>? probe = null) => Task.Run(() =>
        {
            var ledger = new ConductorTickStepLedger(() => TimeSpan.Zero, probe);
            using var active = ledger.Activate();
            return ConductorTickStepLedger.Measure("walk-advance", () =>
                ConductorTickStepLedger.MeasureWalkAdvance(fixture.Goal.Id, () => null, () =>
                    memo.Run(fixture.Goal.Id, fixture.Worktree, "main", null, Compute, CandidateFixture.Bound)));
        });

        var first = Request();
        Task<DeveloperCompletionStructuralFindings>? second = null;
        try
        {
            await AwaitSignal(started.Task, "the first preflight computation to start");
            second = Request(name =>
            {
                if (name == "candidate-structural-memo-hit") joined.TrySetResult();
            });
            await AwaitSignal(joined.Task, "the second caller to join the running preflight");
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
            await AwaitSignal(second is null ? first : Task.WhenAll(first, second), "both preflight callers to return");
        }
        Assert.Same(CandidateFixture.Passed, await first);
        Assert.Same(CandidateFixture.Passed, await second!);
    }

    private static async Task AwaitSignal(Task signal, string eventName)
    {
        try { await signal.WaitAsync(CandidateFixture.Bound, TestContext.Current.CancellationToken); }
        catch (TimeoutException error) { throw new TimeoutException($"Timed out waiting for {eventName}.", error); }
    }

    private sealed class CandidateFixture : IDisposable
    {
        internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        internal static readonly DeveloperCompletionStructuralFindings Passed = new(false, "fixture structural check passed");
        internal string Root { get; } = ConductorDriverFixture.CreateTempDirectory();
        internal string Worktree { get; }
        internal Goal Goal { get; }
        internal ConductorDriver Driver { get; }
        internal List<string> Notes { get; } = [];

        internal CandidateFixture()
        {
            var (kernel, goal) = SoftwareGoal("Tester dispatch held across walks");
            var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != tester.Id))
                PassVerification(kernel, goal, task);
            Goal = kernel.GetGoal(goal.Id);
            Worktree = Directory.CreateDirectory(GoalWorktrees.WorktreePath(Root, goal.Id)).FullName;
            Git("init", "-b", "main");
            Git("config", "user.name", "Walk fixture");
            Git("config", "user.email", "walk@example.test");
            File.WriteAllText(Path.Combine(Worktree, ".gitignore"), "ignored.cs\n");
            File.WriteAllText(Path.Combine(Worktree, "candidate.cs"), "// base\n");
            Git("add", ".");
            Git("commit", "-m", "Base");
            Git("switch", "-c", "candidate");
            CommitCandidate();

            Driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: _ => DispatchStartOutcome.Deferred("Keep the Tester ready"),
                getPreReviewEvidenceContext: _ => new(ConductorDriver.TryResolveGitHead(Worktree), [], null, "fixture", false, false),
                recordTaskNote: (_, _, note) => Notes.Add(note), executionDirectory: Root);
            Driver.ConfigureDeveloperCompletionStructuralPreflightRetry(kernel);
        }

        internal void Walk()
        {
            var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(Driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Conservative).Outcome);
            Assert.Equal(GoalLifecycleState.WorkspaceReady, outcome.State);
            Assert.Equal("Keep the Tester ready", outcome.Reason);
        }

        internal void CommitCandidate()
        {
            File.AppendAllText(Path.Combine(Worktree, "candidate.cs"), "// candidate revision\n");
            Git("add", "candidate.cs");
            Git("commit", "-m", "Change candidate");
        }

        internal void Git(params string[] arguments)
        {
            var git = InfrastructureTestSupport.RunGitProbe(Worktree, arguments);
            Assert.True(git.Succeeded, $"git {string.Join(' ', arguments)}: {git.Classification} ({git.ExitCode}): {git.StandardError}");
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
    }
}
