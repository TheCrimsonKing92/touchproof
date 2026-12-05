using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Hook swaps forward all existing instrumentation; probes are synchronous and test-identity scoped.
public sealed class GitLaunchWindowCensusTests
{
    private const string LegacyTick = "TICK_GIT_CENSUS tick=1 elapsed_ms=20 git_launches=0 git_wall_ms=0 git_timed=0 git_subcommands=none git_call_sites=none";

    [Fact]
    public async Task Fallbacks_SumOnlyInTheCurrentWindow()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Git census fixture", [new TaskSpec(TaskId.New(), "Work", AgentRole.Developer)]);
        goal = Goal.FromSnapshot(goal.ToSnapshot() with { Status = GoalStatus.Verified });
        var branch = GoalWorktrees.BranchName(goal.Id);
        var main = new string('a', 40);
        var tip = new string('b', 40);
        var missingRoot = Path.Combine(Path.GetTempPath(), $"missing-reader-{Guid.NewGuid():N}");
        using var census = GitLaunchWindowCensus.Install();
        using var outside = CreateIndex();
        AssertFallback(outside);

        using var first = CreateIndex();
        using var second = CreateIndex();
        using var tickWindow = census.OpenWindow("tick");
        _ = outside.BuildGoalBranchFacts(goal);
        AssertFallback(first);
        await Task.Run(() => AssertFallback(second));
        Task independent;
        using (ExecutionContext.SuppressFlow())
            independent = Task.Run(() =>
            {
                using var separateWindow = census.OpenWindow("tick");
                using var separateIndex = CreateIndex();
                AssertFallback(separateIndex);
                var separateTotals = separateWindow.Close();
                Assert.Equal(1, separateTotals.TreeContentFallbacks);
                Assert.Equal(1, separateTotals.PatchEquivalenceFallbacks);
            });
        await independent;

        AssertRoundTrip(tickWindow.Close(), 2);
        using var empty = census.OpenWindow("tick");
        _ = first.BuildGoalBranchFacts(goal);
        _ = second.BuildGoalBranchFacts(goal);
        AssertRoundTrip(empty.Close(), 0);

        GoalGitFactIndex CreateIndex() => new(missingRoot, true,
            new Dictionary<string, string> { [branch] = tip }, new HashSet<string>(), new HashSet<string>(), main,
            gitRunner: (_, args) => args[0] switch
            {
                "cherry" => new(0, $"+ {tip}\n", ""),
                "merge-base" => new(1, "", ""),
                _ => throw new InvalidOperationException($"Unexpected git command {args[0]}")
            });

        void AssertFallback(GoalGitFactIndex index)
        {
            Assert.Equal(GoalBranchContentState.AbsentFromMain, index.BuildGoalBranchFacts(goal).ContentState);
            Assert.Equal(1, index.TreeContentFallbackCount);
            Assert.Equal(1, index.PatchEquivalenceFallbackCount);
        }

        static void AssertRoundTrip(GitLaunchWindowCensus.Totals totals, long expected)
        {
            var detail = GitLaunchWindowCensus.FormatTick(1, 20, totals);
            Assert.Equal(expected, totals.PatchEquivalenceFallbacks);
            Assert.Equal($"{LegacyTick} treeContentFallbacks={expected} patchEquivalenceFallbacks={expected} planMemoDeclines=none", detail);
            Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
            Assert.NotNull(tick);
            Assert.Equal(expected, tick.TreeContentFallbacks);
            Assert.Equal(expected, tick.PatchEquivalenceFallbacks);
        }
    }

    [Fact]
    public void PatchEquivalenceFallbacks_RoundTripIndependentlyOfTreeFallbacks()
    {
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        GitLaunchWindowCensus.NotifyPatchEquivalenceFallback();

        var detail = GitLaunchWindowCensus.FormatTick(1, 20, window.Close());
        Assert.Contains(" treeContentFallbacks=0 patchEquivalenceFallbacks=1 ", detail);
        Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
        Assert.NotNull(tick);
        Assert.Equal(0, tick.TreeContentFallbacks);
        Assert.Equal(1, tick.PatchEquivalenceFallbacks);
    }

    [Fact]
    public void PlanMemoDeclines_PreserveInspectorAndScannerReasonsInTheCurrentWindow()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var candidate = new TickTestImpactPlanMemo.Candidate(fixture.Repo, head, head, head);
        var info = Directory.CreateDirectory(Path.Combine(fixture.Repo, ".git", "info"));
        File.WriteAllText(Path.Combine(info.FullName, "exclude"), "[[:alpha:]].tmp\n");
        var rooted = Path.Combine(fixture.Root, "outside.cs");
        using var census = GitLaunchWindowCensus.Install();
        _ = TickTestImpactPlanMemo.CanReuse(candidate, [rooted], fixture.ReadEnvironment);

        using var window = census.OpenWindow("tick");
        _ = TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment);
        var scannerReason = WorktreeChangeSetScanner.LastDeclineReason;
        Assert.NotNull(scannerReason);
        Assert.Contains("ignore pattern", scannerReason);
        var scannerLabel = "scanner:" + scannerReason;
        _ = TickTestImpactPlanMemo.CanReuse(candidate, [rooted], fixture.ReadEnvironment);
        _ = TickTestImpactPlanMemo.CanReuse(candidate, [rooted], fixture.ReadEnvironment);
        var totals = window.Close();

        var detail = GitLaunchWindowCensus.FormatTick(1, 20, totals);
        Assert.EndsWith($" planMemoDeclines=changed-path-invalid:2,{Uri.EscapeDataString(scannerLabel)}:1", detail);
        Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
        Assert.NotNull(tick);
        Assert.Equal(2, tick.PlanMemoDeclines.Count);
        Assert.Equal(2, tick.PlanMemoDeclines["changed-path-invalid"]);
        Assert.Equal(1, tick.PlanMemoDeclines[scannerLabel]);
        using var next = census.OpenWindow("tick");
        Assert.Empty(next.Close().PlanMemoDeclines);
    }

    [Fact]
    public void PlanMemoDeclines_GroupUnmodeledCoreSettingsUnderOneReason()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "[core]\nattributesFile = first-attributes\n");
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var candidate = new TickTestImpactPlanMemo.Candidate(fixture.Repo, head, head, head);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");

        _ = TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment);
        var reason = WorktreeChangeSetScanner.LastDeclineReason;
        Assert.NotNull(reason);
        Assert.EndsWith(": unmodeled core setting", reason);

        File.WriteAllText(fixture.ReadEnvironment("GIT_CONFIG_GLOBAL")!, "[core]\nattributesFile = second-attributes\n");
        _ = TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment);
        Assert.Equal(reason, WorktreeChangeSetScanner.LastDeclineReason);

        var label = "scanner:" + reason;
        var detail = GitLaunchWindowCensus.FormatTick(1, 20, window.Close());
        Assert.EndsWith($" planMemoDeclines={Uri.EscapeDataString(label)}:2", detail);
        Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
        Assert.NotNull(tick);
        Assert.Equal(new KeyValuePair<string, long>(label, 2), Assert.Single(tick.PlanMemoDeclines));
    }

    [Fact]
    public void PlanMemoDeclines_RoundTripFieldDelimiters()
    {
        const string reason = "scanner: config = 100%, malformed";
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        GitLaunchWindowCensus.NotifyPlanMemoDecline(reason);

        var detail = GitLaunchWindowCensus.FormatTick(1, 20, window.Close());
        Assert.EndsWith(" planMemoDeclines=scanner%3A%20config%20%3D%20100%25%2C%20malformed:1", detail);
        Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
        Assert.NotNull(tick);
        Assert.Equal(new KeyValuePair<string, long>(reason, 1), Assert.Single(tick.PlanMemoDeclines));
    }

    [Fact]
    public void PlanMemoDeclines_IgnoreEmptyReason()
    {
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        GitLaunchWindowCensus.NotifyPlanMemoDecline("");

        var detail = GitLaunchWindowCensus.FormatTick(1, 20, window.Close());
        Assert.EndsWith(" planMemoDeclines=none", detail);
        Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
        Assert.NotNull(tick);
        Assert.Empty(tick.PlanMemoDeclines);
    }

    [Fact]
    public void TryParseTick_LegacyLineDefaultsFallbacksToZero()
    {
        Assert.True(GitLaunchWindowCensus.TryParseTick(LegacyTick, out var tick));
        Assert.NotNull(tick);
        Assert.Equal(0, tick.TreeContentFallbacks);
        Assert.Equal(0, tick.PatchEquivalenceFallbacks);
        Assert.Empty(tick.PlanMemoDeclines);
    }

    [Theory]
    [InlineData("")]
    [InlineData("label")]
    [InlineData("%QQ:1")]
    [InlineData("%6Cabel:1")]
    [InlineData("label:1,label:2")]
    [InlineData("label:1\0")]
    public void TryParseTick_RejectsMalformedPlanMemoDeclines(string field)
    {
        Assert.False(GitLaunchWindowCensus.TryParseTick($"{LegacyTick} planMemoDeclines={field}", out var tick));
        Assert.Null(tick);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("x")]
    [InlineData("1\0")]
    [InlineData("9223372036854775808")]
    public void TryParseTick_RejectsMalformedFallbackCount(string field)
    {
        Assert.False(GitLaunchWindowCensus.TryParseTick($"{LegacyTick} treeContentFallbacks={field}", out var tick));
        Assert.Null(tick);
        Assert.False(GitLaunchWindowCensus.TryParseTick($"{LegacyTick} patchEquivalenceFallbacks={field}", out tick));
        Assert.Null(tick);
    }

    [Fact]
    public async Task FlowWindows_ExcludeUnrelatedWorkAndIncludeInheritedWork()
    {
        using var census = new GitLaunchWindowCensus();
        using var window = census.OpenWindow("tick");
        Task unrelated;
        using (ExecutionContext.SuppressFlow())
            unrelated = Task.Run(() =>
            {
                census.RecordLaunch("status", "Unrelated.Read");
                Assert.Null(census.BeginTiming("status", "Unrelated.Read"));
            });
        await unrelated;
        await Task.Run(() =>
        {
            var sink = census.BeginTiming("status", "Inherited.Read");
            census.RecordLaunch("status", "Inherited.Read");
            Assert.NotNull(sink);
            sink(new("status", 0, 17, null));
        });
        var totals = window.Close();
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 17), totals.Total);
        Assert.Equal("Inherited.Read", Assert.Single(totals.CallSites).Key);
    }

    [Fact]
    public void SequentialWindows_KeepCountsCallersAndDurationsSeparate()
    {
        HostCapacitySlotGitCensus.EnsureInstalled("window-census-tests");
        using var census = GitLaunchWindowCensus.Install();
        RaiseRead("outside", 100);
        using var first = census.OpenWindow("gate");
        RaiseRead("status", 4);
        RaiseRead("status", 6);
        RaiseWrite("update-ref", 15);
        var late = GitCli.CompletionObserver!("status");
        var a = first.Close();
        using var second = census.OpenWindow("tick");
        late?.Invoke(new("status", 0, 500, null));
        RaiseWrite("update-ref", 9);
        var b = second.Close();

        Assert.Equal("gate", a.Name);
        Assert.Equal(new GitLaunchWindowCensus.Measure(3, 3, 25), a.Total);
        Assert.Equal(new GitLaunchWindowCensus.Measure(2, 2, 10), a.Subcommands["status"]);
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 15), a.Subcommands["update-ref"]);
        Assert.Equal(new GitLaunchWindowCensus.Measure(2, 2, 10), a.CallSites["GitLaunchWindowCensusTests.RaiseRead"]);
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 15), a.CallSites["GitLaunchWindowCensusTests.RaiseWrite"]);
        Assert.Equal(2, a.Subcommands.Count);
        Assert.Equal(2, a.CallSites.Count);
        Assert.Equal("tick", b.Name);
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 9), b.Total);
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 9), Assert.Single(b.Subcommands).Value);
        Assert.Equal("update-ref", Assert.Single(b.Subcommands).Key);
        Assert.Equal("GitLaunchWindowCensusTests.RaiseWrite", Assert.Single(b.CallSites).Key);
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 9), Assert.Single(b.CallSites).Value);
        var detail = GitLaunchWindowCensus.FormatTick(1, 20, b);
        Assert.Contains("git_subcommands=update-ref:1", detail);
        Assert.True(GitLaunchWindowCensus.TryParseTick(detail, out var tick));
        Assert.NotNull(tick);
        Assert.Equal("update-ref", Assert.Single(tick.Subcommands).Key);
        Assert.Equal(1, Assert.Single(tick.Subcommands).Value);
        Assert.Equal(1, tick.Launches);
        Assert.Equal(9, tick.WallMs);
        using var empty = census.OpenWindow("empty");
        Assert.Equal(new GitLaunchWindowCensus.Measure(0, 0, 0), empty.Close().Total);
        Assert.Empty(empty.Close().CallSites);
    }

    [Fact]
    public void InstalledObservers_ReceiveEveryProbeAndAreRestoredOnDispose()
    {
        using var prior = new PriorHooks();
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        RaiseRead("status", 7);
        RaiseWrite("update-ref", 11);
        census.Dispose();
        Assert.Same(prior.Launch, GitCli.LaunchObserver);
        Assert.Same(prior.Completion, GitCli.CompletionObserver);
        RaiseRead("status", 3);
        Assert.Equal(3, prior.Launches);
        Assert.Equal(3, prior.Completions);
        Assert.Equal(21, prior.WallMs);
        Assert.Equal(new GitLaunchWindowCensus.Measure(2, 2, 18), window.Close().Total);
    }

    [Fact]
    public void StackedObserver_DisposeKeepsSuccessorAndBecomesPassThrough()
    {
        using var prior = new PriorHooks();
        using var first = GitLaunchWindowCensus.Install();
        var firstLaunch = GitCli.LaunchObserver;
        var firstCompletion = GitCli.CompletionObserver;
        using var window = first.OpenWindow("first");
        using var successor = GitLaunchWindowCensus.Install();
        var launch = GitCli.LaunchObserver;
        var completion = GitCli.CompletionObserver;
        first.Dispose();
        Assert.Same(launch, GitCli.LaunchObserver);
        Assert.Same(completion, GitCli.CompletionObserver);
        using var next = successor.OpenWindow("next");
        RaiseRead("status", 5);
        Assert.Equal(new GitLaunchWindowCensus.Measure(1, 1, 5), next.Close().Total);
        Assert.Equal(new GitLaunchWindowCensus.Measure(0, 0, 0), window.Close().Total);
        Assert.Equal(1, prior.Launches);
        Assert.Equal(1, prior.Completions);
        // Unwind the disposed pass-through before restoring this test's prior observer.
        successor.Dispose();
        Assert.Same(firstLaunch, Interlocked.CompareExchange(ref GitCli.LaunchObserver, prior.Launch, firstLaunch));
        Assert.Same(firstCompletion, Interlocked.CompareExchange(ref GitCli.CompletionObserver, prior.Completion, firstCompletion));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RaiseRead(string command, double wall)
    {
        var sink = GitCli.CompletionObserver?.Invoke(command);
        GitCli.LaunchObserver?.Invoke(command);
        sink?.Invoke(new(command, 0, wall, null));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RaiseWrite(string command, double wall)
    {
        var sink = GitCli.CompletionObserver?.Invoke(command);
        GitCli.LaunchObserver?.Invoke(command);
        sink?.Invoke(new(command, 0, wall, null));
    }

    private sealed class PriorHooks : IDisposable
    {
        private readonly Action<string>? previousLaunch;
        private readonly Func<string, Action<GitCli.GitProcessTiming>?>? previousCompletion;
        internal readonly Action<string> Launch;
        internal readonly Func<string, Action<GitCli.GitProcessTiming>?> Completion;
        internal int Launches, Completions;
        internal double WallMs;

        internal PriorHooks()
        {
            HostCapacitySlotGitCensus.EnsureInstalled("window-census-tests");
            var identity = HostCapacitySlotTimingWriter.CurrentTestName();
            Assert.NotEqual("<unknown>", identity);
            previousLaunch = Volatile.Read(ref GitCli.LaunchObserver);
            previousCompletion = Volatile.Read(ref GitCli.CompletionObserver);
            Launch = command =>
            {
                if (HostCapacitySlotTimingWriter.CurrentTestName() == identity) Launches++;
                previousLaunch?.Invoke(command);
            };
            Completion = command =>
            {
                var other = previousCompletion?.Invoke(command);
                if (HostCapacitySlotTimingWriter.CurrentTestName() != identity) return other;
                return timing => { Completions++; WallMs += timing.WallMs; other?.Invoke(timing); };
            };
            Assert.Same(previousLaunch, Interlocked.CompareExchange(ref GitCli.LaunchObserver, Launch, previousLaunch));
            Assert.Same(previousCompletion, Interlocked.CompareExchange(ref GitCli.CompletionObserver, Completion, previousCompletion));
        }

        public void Dispose()
        {
            Assert.Same(Launch, Interlocked.CompareExchange(ref GitCli.LaunchObserver, previousLaunch, Launch));
            Assert.Same(Completion, Interlocked.CompareExchange(ref GitCli.CompletionObserver, previousCompletion, Completion));
        }
    }
}
