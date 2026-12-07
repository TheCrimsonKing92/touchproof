using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloRepairFindingRecheckEligibilityTests;
using static SoloRepairWorkflowTests;

// Each test owns its temporary repository, worktree and repair store.
public sealed class SoloRepairRecheckScopeReaderTests
{
    private const string ScriptPath = "scripts/goal-helper.psm1";
    private const string JsonPath = "src/Sample.App/goal-settings.json";
    private const string TouchedTestPath = "tests/Sample.Tests/SoloTests.cs";
    private const string OtherTest = "Sample.Tests.OtherTests.Fails";
    private static readonly TimeSpan CleanlinessWaitLimit = TimeSpan.FromMinutes(2);

    [Theory]
    [InlineData(true, "resolved:empty-diff")]
    [InlineData(false, "candidate-dirty")]
    public async Task EmptyDiffTickReadStartsPendingAndResolvesTheBackgroundHeadCheck(bool headMatches, string reason)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);
        Assert.NotEqual(candidate, main);
        if (headMatches)
            fixture.Git("-C", checkout, "checkout", "--detach", main);

        var tickContext = new AsyncLocal<bool>();
        var tickThread = 0;
        var headThread = 0;
        var inheritedTickContext = false;
        long headLaunches = 0;
        long statusLaunches = 0;
        var memo = new SoloRepairCandidateCleanlinessMemo(headCheck: (path, revision) =>
        {
            headThread = Environment.CurrentManagedThreadId;
            inheritedTickContext = tickContext.Value;
            var (matches, launches) = FixtureGitLaunchBudget.Measure("background candidate head",
                () => SoloRepairRecheckScopeReader.HasCandidateHead(path, revision));
            headLaunches = launches.Count("rev-parse");
            statusLaunches = launches.Count("status");
            return matches;
        });
        var coordinator = CreateCoordinator(Workspace(fixture), fixture, memo);

        var tickRead = Task.Factory.StartNew(() => FixtureGitLaunchBudget.Measure("tick empty-diff scope", () =>
        {
            tickThread = Environment.CurrentManagedThreadId;
            tickContext.Value = true;
            return coordinator.ReadRecheckScope(fixture.Goal, main, main);
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var (pending, tickLaunches) = await tickRead.WaitAsync(CleanlinessWaitLimit);
        Assert.Equal("candidate-cleanliness-pending", pending.Reason);
        Assert.False(pending.CanSuppress);
        Assert.Equal(0L, tickLaunches.Count("rev-parse"));
        Assert.Equal(0L, tickLaunches.Count("status"));

        await WaitForCandidateCleanliness(memo.WhenHeadReady(fixture.Goal.Id));
        Assert.NotEqual(tickThread, headThread);
        Assert.False(inheritedTickContext);
        Assert.Equal(1L, headLaunches);
        Assert.Equal(0L, statusLaunches);
        var resolved = coordinator.ReadRecheckScope(fixture.Goal, main, main);
        Assert.Equal(reason, resolved.Reason);
        Assert.Equal(headMatches, resolved.CanSuppress);
        Assert.Equal(headMatches, resolved.DiffKnown);
        Assert.Empty(resolved.ChangedPaths);
    }

    [Fact]
    public async Task EmptyDiffTickReadsShareOneHeadCheckAndKeepAFault()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (_, main, _) = CreateMappedWorktree(fixture);
        using var releaseHead = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var released = false;
        var memo = new SoloRepairCandidateCleanlinessMemo(headCheck: (_, _) =>
        {
            Interlocked.Increment(ref checks);
            started.TrySetResult();
            if (!releaseHead.Wait(CleanlinessWaitLimit))
                throw new TimeoutException("The candidate head check was not released.");
            released = true;
            throw new IOException("Worktree HEAD read failed.");
        });
        var coordinator = CreateCoordinator(Workspace(fixture), fixture, memo);
        SoloRepairRecheckScope Read() => coordinator.ReadRecheckScope(fixture.Goal, main, main);

        Assert.Equal("candidate-cleanliness-pending", Read().Reason);
        var completion = memo.WhenHeadReady(fixture.Goal.Id);
        try
        {
            await started.Task.WaitAsync(CleanlinessWaitLimit);
            Assert.Equal("candidate-cleanliness-pending", Read().Reason);
            Assert.Same(completion, memo.WhenHeadReady(fixture.Goal.Id));
        }
        finally
        {
            releaseHead.Set();
            await WaitForCandidateCleanliness(completion);
        }

        Assert.True(released, "The candidate head check did not reach the injected I/O failure.");
        var error = Read();
        Assert.Equal("candidate-cleanliness-error", error.Reason);
        Assert.False(error.CanSuppress);
        Assert.Same(error, Read());
        Assert.Same(completion, memo.WhenHeadReady(fixture.Goal.Id));
        Assert.Equal(1, Volatile.Read(ref checks));
    }

    [Fact]
    public async Task TickReadStartsPendingAndResolvesToTheSynchronousScope()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, _) = CreateMappedWorktree(fixture);
        var tickThread = 0;
        var checkThread = 0;
        long backgroundStatusLaunches = 0;
        var memo = new SoloRepairCandidateCleanlinessMemo((checkout, revision) =>
        {
            checkThread = Environment.CurrentManagedThreadId;
            var (clean, counts) = FixtureGitLaunchBudget.Measure("background candidate cleanliness",
                () => SoloRepairRecheckScopeReader.IsCleanCandidate(checkout, revision));
            backgroundStatusLaunches = counts.Count("status");
            return clean;
        });
        var coordinator = CreateCoordinator(workspace, fixture, memo);

        var tickRead = Task.Factory.StartNew(() => FixtureGitLaunchBudget.Measure("tick recheck scope", () =>
        {
            tickThread = Environment.CurrentManagedThreadId;
            return coordinator.ReadRecheckScope(fixture.Goal, candidate, main);
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var (pending, tickLaunches) = await tickRead.WaitAsync(CleanlinessWaitLimit);
        await WaitForCandidateCleanliness(memo.WhenReady(fixture.Goal.Id));

        Assert.Equal("candidate-cleanliness-pending", pending.Reason);
        Assert.False(pending.CanSuppress);
        Assert.Equal(0L, tickLaunches.Count("status"));
        Assert.Equal(1L, backgroundStatusLaunches);
        Assert.NotEqual(tickThread, checkThread);

        var resolved = coordinator.ReadRecheckScope(fixture.Goal, candidate, main);
        var synchronous = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal("resolved", resolved.Reason);
        Assert.True(resolved.CanSuppress);
        Assert.Equal(synchronous.Reason, resolved.Reason);
        Assert.Equal(synchronous.CanSuppress, resolved.CanSuppress);
        Assert.Equal(synchronous.DiffKnown, resolved.DiffKnown);
        Assert.Equal(synchronous.ChangedPaths.ToArray(), resolved.ChangedPaths.ToArray());
        Assert.Equal(synchronous.Selection.TestClassNames.ToArray(), resolved.Selection.TestClassNames.ToArray());
    }

    [Theory]
    [InlineData(true, "candidate-dirty", false)]
    [InlineData(false, "resolved", true)]
    public async Task TickReadUsesTheCompletedWorktreeCleanliness(bool dirty, string reason, bool canSuppress)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);
        if (dirty)
            File.AppendAllText(Path.Combine(checkout, TouchedTestPath), "\n// Uncommitted change.\n");
        var memo = new SoloRepairCandidateCleanlinessMemo();
        var coordinator = CreateCoordinator(workspace, fixture, memo);

        var pending = coordinator.ReadRecheckScope(fixture.Goal, candidate, main);
        await WaitForCandidateCleanliness(memo.WhenReady(fixture.Goal.Id));
        Assert.Equal("candidate-cleanliness-pending", pending.Reason);

        var resolved = coordinator.ReadRecheckScope(fixture.Goal, candidate, main);
        Assert.Equal(reason, resolved.Reason);
        Assert.Equal(canSuppress, resolved.CanSuppress);
    }

    [Fact]
    public async Task TickReadsShareOneCheckUntilEitherRevisionChanges()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);
        using var releaseCheck = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long statusLaunches = 0;
        var headChecks = 0;
        var memo = new SoloRepairCandidateCleanlinessMemo((path, revision) =>
        {
            started.TrySetResult();
            if (!releaseCheck.Wait(CleanlinessWaitLimit))
                throw new TimeoutException("The candidate cleanliness check was not released.");
            var (clean, launches) = FixtureGitLaunchBudget.Measure("background candidate cleanliness",
                () => SoloRepairRecheckScopeReader.IsCleanCandidate(path, revision));
            Interlocked.Add(ref statusLaunches, launches.Count("status"));
            return clean;
        }, headCheck: (path, revision) =>
        {
            Interlocked.Increment(ref headChecks);
            return SoloRepairRecheckScopeReader.HasCandidateHead(path, revision);
        });
        var coordinator = CreateCoordinator(workspace, fixture, memo);

        SoloRepairRecheckScope Read(string branch, string integration) =>
            coordinator.ReadRecheckScope(fixture.Goal, branch, integration);

        var first = Read(candidate, main);
        var firstCompletion = memo.WhenReady(fixture.Goal.Id);
        try
        {
            await started.Task.WaitAsync(CleanlinessWaitLimit);
            Assert.Equal("candidate-cleanliness-pending", first.Reason);
            Assert.Equal("candidate-cleanliness-pending", Read(candidate, main).Reason);
            Assert.Same(firstCompletion, memo.WhenReady(fixture.Goal.Id));
        }
        finally
        {
            releaseCheck.Set();
            await WaitForCandidateCleanliness(firstCompletion);
        }

        Assert.Equal("resolved", Read(candidate, main).Reason);
        Assert.Same(firstCompletion, memo.WhenReady(fixture.Goal.Id));
        Assert.Equal(1L, Volatile.Read(ref statusLaunches));

        var newCandidate = AddCandidateFile(fixture, checkout, TouchedTestPath, """
            namespace Sample.Tests;
            public class SoloTests { [Xunit.Fact] public void Fails() { } }
            """);
        await AssertNewPair(newCandidate, main, 2);

        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Move main without changing the merge base");
        var newMain = fixture.Git("rev-parse", "HEAD");
        await AssertNewPair(newCandidate, newMain, 3);

        Assert.Equal(0, Volatile.Read(ref headChecks));
        // An empty-diff pair supersedes the previous pair.
        Assert.Equal("candidate-cleanliness-pending", Read(main, main).Reason);
        await WaitForCandidateCleanliness(memo.WhenHeadReady(fixture.Goal.Id));
        Assert.Equal("candidate-dirty", Read(main, main).Reason);
        Assert.Equal(1, Volatile.Read(ref headChecks));
        Assert.Equal(3L, Volatile.Read(ref statusLaunches));
        await AssertNewPair(newCandidate, newMain, 4);
        Assert.Equal(1, Volatile.Read(ref headChecks));

        async Task AssertNewPair(string branch, string integration, long expectedStatusLaunches)
        {
            var pending = Read(branch, integration);
            await WaitForCandidateCleanliness(memo.WhenReady(fixture.Goal.Id));
            Assert.Equal("candidate-cleanliness-pending", pending.Reason);
            Assert.Equal("resolved", Read(branch, integration).Reason);
            Assert.Equal(expectedStatusLaunches, Volatile.Read(ref statusLaunches));
        }
    }

    [Fact]
    public async Task TickReadKeepsACompletedErrorForThePair()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, _) = CreateMappedWorktree(fixture);
        var memo = new SoloRepairCandidateCleanlinessMemo((_, _) => throw new IOException("Worktree read failed."));
        var coordinator = CreateCoordinator(workspace, fixture, memo);

        var pending = coordinator.ReadRecheckScope(fixture.Goal, candidate, main);
        var completion = memo.WhenReady(fixture.Goal.Id);
        await WaitForCandidateCleanliness(completion);
        Assert.Equal("candidate-cleanliness-pending", pending.Reason);

        var error = coordinator.ReadRecheckScope(fixture.Goal, candidate, main);
        Assert.Equal("candidate-cleanliness-error", error.Reason);
        Assert.False(error.CanSuppress);
        Assert.Same(error, coordinator.ReadRecheckScope(fixture.Goal, candidate, main));
        Assert.Same(completion, memo.WhenReady(fixture.Goal.Id));
    }

    private static SoloBaselineRepairCoordinator CreateCoordinator(OrchestratorWorkspace workspace,
        SoloAttributedFailureRouteFixture fixture, SoloRepairCandidateCleanlinessMemo memo) =>
        new(workspace, fixture.Kernel, new ControlledVerifier(fixture.Root),
            _ => throw new InvalidOperationException("Unexpected revision discovery."), _ => null,
            () => throw new InvalidOperationException("Unexpected routing."),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Unexpected inline execution."), candidateCleanliness: memo);

    private static Task WaitForCandidateCleanliness(Task completion) => completion.WaitAsync(CleanlinessWaitLimit);

    [Fact]
    public void LargeDiffWithoutBuildSystemFilesResolvesDespiteUnmappedScriptAndJson()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (candidate, main, checkout) = CreateLargeDiff(fixture);
        var scope = SoloRepairRecheckScopeReader.Read(Workspace(fixture), fixture.Goal, candidate, main);

        Assert.True(scope.ChangedPaths.Count >= 80);
        Assert.False(RepositoryChangeClassifier.Classify(scope.ChangedPaths).HasBuildSystemChanges);
        Assert.Contains(ScriptPath, scope.ChangedPaths);
        Assert.Contains(JsonPath, scope.ChangedPaths);

        var roots = LaneTestSourceRootResolver.Resolve(checkout);
        var projects = ChangedFileTestClassPathMapper.TestProjectDirectories(AcceptanceGateEngineSettings.Load(checkout));
        var sources = new ImpactReplayTestSourceIndex(LaneTestSourceRootResolver.SourceFiles(checkout, roots),
            new ImpactReplayChangedSourceRouting(checkout).TestProjects, checkout);
        var classes = AcceptanceTestClassSourceScanner.Scan(checkout);
        foreach (var path in new[] { ScriptPath, JsonPath })
        {
            var mapping = ChangedFileTestClassPathMapper.Read([path], sources, classes, projects);
            Assert.Equal(ReverseDependencySelectionOutcome.Resolved, mapping.Outcome);
            Assert.Empty(mapping.TestClassNames);
        }

        Assert.Equal("resolved", scope.Reason);
        Assert.True(scope.CanSuppress);
    }

    [Fact]
    public void LargeDiffScopeAffectsOnlyFindingsItReaches()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (candidate, main, _) = CreateLargeDiff(fixture);
        var scope = SoloRepairRecheckScopeReader.Read(Workspace(fixture), fixture.Goal, candidate, main);
        var eligibility = new SoloRepairFindingRecheckEligibility(scope);
        var finding = SoloRepairReplayTests.Finding();

        var untouched = eligibility.Decide(finding with { Identity = OtherTest });
        Assert.False(untouched.Affected);
        Assert.Equal("no-hit", untouched.Reason);
        var touched = eligibility.Decide(finding);
        Assert.True(touched.Affected);
        Assert.Equal("closure-hit", touched.Reason);
        Assert.Equal(TouchedTestPath, touched.ChangedPath);
    }

    [Fact]
    public void GenuinelyUnknownScopesStayNonSuppressible()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);

        AssertNonSuppressible("scope-unknown:merge-base-failed", new string('f', 40));
        AssertNonSuppressible("scope-unknown:diff-failed", candidate, (_, _) => new(1, "", "diff failed"));
        fixture.Git("-C", checkout, "checkout", "--detach", main);
        AssertNonSuppressible("candidate-dirty", candidate);
        var buildCandidate = AddCandidateFile(fixture, checkout, "Directory.Build.props", "<Project />");
        AssertNonSuppressible("scope-unknown:build-system", buildCandidate);

        void AssertNonSuppressible(string reason, string revision, Func<string, string[], GitCli.GitResult>? readDiff = null)
        {
            var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, revision, main, readDiff);
            Assert.Equal(reason, scope.Reason);
            Assert.False(scope.CanSuppress);
        }
    }

    [Fact]
    public void EmptyDiffRejectsCheckoutHeadMismatch()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);
        Assert.NotEqual(main, candidate);
        Assert.Equal(candidate, fixture.Git("-C", checkout, "rev-parse", "HEAD"));

        var mismatch = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, main, main);
        Assert.Empty(mismatch.ChangedPaths);
        Assert.Equal("candidate-dirty", mismatch.Reason);
        Assert.False(mismatch.CanSuppress);

        fixture.Git("-C", checkout, "checkout", "--detach", main);
        var match = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, main, main);
        Assert.Empty(match.ChangedPaths);
        Assert.Equal("resolved:empty-diff", match.Reason);
        Assert.True(match.CanSuppress);
    }

    [Fact]
    public void FocusedPassRetiresUntouchedFindingWhenUnmappedScriptIsInTheDiff()
    {
        using var scenario = new SoloRepairFindingRetirementTests.Scenario();
        const string path = "scripts/solo-tool.ps1";
        scenario.ReadLiveScope(knownScope: true, mappedPath: path);
        Assert.Contains(path, scenario.Scope.ChangedPaths);
        Assert.Equal("resolved", scenario.Scope.Reason);

        var untouched = scenario.OlderFinding('1');
        var touched = scenario.OlderFinding('2') with { Identity = OtherTest };
        Assert.NotEqual(scenario.Candidate, untouched.Candidate);
        scenario.Retain(untouched, touched);
        scenario.Advance();
        var untouchedCheck = Assert.Single(scenario.Launches, check => check.Finding.Key == untouched.Key);
        var touchedCheck = Assert.Single(scenario.Launches, check => check.Finding.Key == touched.Key);
        scenario.CompletePassingChecks();
        scenario.Advance();

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var (active, focusedRetired) = reopened.ReadRepairCandidates(scenario.Goal.Id.Value);
        Assert.Equal("passed", reopened.ReadVerifiedCheck(touchedCheck.Key, touchedCheck.ProofIdentity)?.Outcome);
        Assert.Equal(touched.Key, Assert.Single(active).Key);
        var retirement = Assert.Single(focusedRetired);
        Assert.Equal(untouched.Key, retirement.Finding.Key);
        Assert.Equal(untouchedCheck.Key, retirement.SupersedingAttempt);
    }

    private static (string Candidate, string Main, string Checkout) CreateLargeDiff(SoloAttributedFailureRouteFixture fixture)
    {
        const string appDirectory = "src/Sample.App";
        const string testProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        var (_, main, checkout) = CreateMappedWorktree(fixture, prepareMain: _ =>
        {
            Write($"{appDirectory}/Sample.App.csproj", "<Project />");
            Write($"{appDirectory}/Seed.cs", "namespace Sample.App; public class Seed { }");
            Write(testProject, """
                <Project><ItemGroup><ProjectReference Include="../../src/Sample.App/Sample.App.csproj" /></ItemGroup></Project>
                """);
            fixture.Git("add", appDirectory, testProject);
        });

        for (var index = 0; index < 80; index++)
            Write($"{appDirectory}/Feature{index}.cs", $"namespace Sample.App; public class Feature{index} {{ }}");
        Write(ScriptPath, "function Get-GoalSetting { 'sample' }");
        Write(JsonPath, "{}");
        Write("docs/recheck.md", "A goal-sized diff.");
        Write("docs/recheck-example.md", "Example configuration.");
        fixture.Git("add", appDirectory, ScriptPath, "docs");
        fixture.Git("commit", "-m", "Add a mixed candidate diff");
        var candidate = fixture.Git("rev-parse", "HEAD");
        fixture.Git("-C", checkout, "checkout", "--detach", candidate);
        return (candidate, main, checkout);

        void Write(string path, string contents)
        {
            var absolute = Path.Combine(fixture.Repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllText(absolute, contents);
        }
    }
}
