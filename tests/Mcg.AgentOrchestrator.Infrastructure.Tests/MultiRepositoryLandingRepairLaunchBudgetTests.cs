using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Xunit.v3;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using Role = MultiRepositoryAcceptanceGateSeedTemplate.RepositoryRole;

// Parallel-safe: each case owns its repositories; launch observation is AsyncLocal-filtered and chained.
public sealed class MultiRepositoryLandingRepairLaunchBudgetTests
{
    [Fact]
    public void LandingRepairCases_WarmSeed_ReportsRealGitLaunches()
    {
        var cases = DiscoverLandingRepairCases().OrderBy(testCase => testCase.Name, StringComparer.Ordinal).ToArray();
        var caseNames = cases.Select(testCase => testCase.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(cases.Length, caseNames.Count);
        Assert.All(BaselineCases, name => Assert.Contains(name, caseNames));

        // Baseline and candidate use the same warm-seed, sequential, in-process replay.
        // Each scope includes the case's own fixture setup and disposal.
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            MultiRepositoryAcceptanceGateSeedTemplate.CopyTo(Path.Combine(root, "home"), Role.Home);
            MultiRepositoryAcceptanceGateSeedTemplate.CopyTo(Path.Combine(root, "second"), Role.Second);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }

        // The fixture already substitutes gate commands. Keep OS relabeling out of the
        // replay so the same Git work is measurable in a Low-integrity test process.
        using var labels = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(new FixtureIntegrityLabeler());
        var seed = new MultiRepositoryLandingRepairTests.RepositorySeed();
        var output = TestContext.Current.TestOutputHelper!;
        var total = 0;
        foreach (var (name, method, arguments) in cases)
        {
            var launches = new GitLaunches();
            using (launches)
                method.Invoke(new MultiRepositoryLandingRepairTests(seed), BindingFlags.DoNotWrapExceptions,
                    binder: null, parameters: arguments, culture: null);

            var count = launches.Commands.Length;
            output.WriteLine($"GitLaunches {nameof(MultiRepositoryLandingRepairTests)}.{name} = {count}");
            total += count;
        }

        output.WriteLine($"GitLaunches {nameof(MultiRepositoryLandingRepairTests)} total = {total}; cases = {cases.Length}");
        // The warm, sequential replay at a94b109a0dc4cdceb787bfdd97670568c896a3ff measured 18 cases.
        const int baselineGitLaunches = 2717;
        Assert.InRange(total, 1, baselineGitLaunches / 2);
    }

    private static IEnumerable<(string Name, MethodInfo Method, object?[] Arguments)> DiscoverLandingRepairCases()
    {
        var methods = typeof(MultiRepositoryLandingRepairTests).GetMethods(BindingFlags.Public |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        foreach (var method in methods)
        {
            var fact = method.GetCustomAttribute<FactAttribute>();
            if (fact is null)
                continue;

            Assert.False(fact.Explicit || fact.Skip is not null || fact.SkipUnless is not null || fact.SkipWhen is not null,
                $"The launch replay requires an unconditional case for {method.Name}.");
            Assert.True(!method.IsStatic && method.ReturnType == typeof(void),
                $"The launch replay requires a synchronous instance test for {method.Name}.");

            var rows = method.GetCustomAttributes().OfType<IDataAttribute>().ToArray();
            if (fact is not TheoryAttribute)
            {
                Assert.Empty(rows);
                Assert.Empty(method.GetParameters());
                yield return (method.Name, method, []);
                continue;
            }

            Assert.NotEmpty(rows);
            foreach (var row in rows)
            {
                var inline = Assert.IsType<InlineDataAttribute>(row);
                Assert.False(row.Explicit == true || row.Skip is not null ||
                    row.SkipUnless is not null || row.SkipWhen is not null,
                    $"The launch replay requires unconditional inline data for {method.Name}.");
                var arguments = inline.Data;
                var values = string.Join(", ", arguments.Select(argument => JsonSerializer.Serialize(argument)));
                yield return ($"{method.Name}({values})", method, arguments);
            }
        }
    }

    // Pin the independently executable cases at 828db2d1d so removing a row cannot lower the total.
    private static readonly string[] BaselineCases =
    [
        "Run_CandidateMovesBeforePublication_RestartsWithItsNewWork",
        "Run_CompensatedTuple_RebuildsCandidateAndRequiresRegating",
        "Run_ConflictCleanupFails_RetainsNamedReasonAndCanRetry",
        "Run_EmptyCompensation_ClearsRecoveryWithoutGitMutation",
        "Run_InterruptedPreparation_RestartsFromUntouchedCandidate",
        "Run_LaterRepositoryFails_RetainsEarlierRebuildForResume",
        "Run_MandatoryRefusal_LeavesRefsWorktreesAndRecordsUnchanged(false, \"no-failure-record\")",
        "Run_MandatoryRefusal_LeavesRefsWorktreesAndRecordsUnchanged(true, \"manual-repair-required\")",
        "Run_MultipleCompensations_UndoesThemInReverseApplicationOrder",
        "Run_PublicationInterrupted_ResumesWithoutDoubleRevert(false, false)",
        "Run_PublicationInterrupted_ResumesWithoutDoubleRevert(false, true)",
        "Run_PublicationInterrupted_ResumesWithoutDoubleRevert(true, false)",
        "Run_PublicationInterrupted_ResumesWithoutDoubleRevert(true, true)",
        "Run_RevertConflict_PreservesCandidateAndCanRetry",
        "Run_RevertConflict_ResolvedCandidateCanRetry",
        "Run_UnsafeInputs_RefusesBeforeMutation(\"branch\", \"repository-unavailable\")",
        "Run_UnsafeInputs_RefusesBeforeMutation(\"commit\", \"repository-unavailable\")",
        "Run_UnsafeInputs_RefusesBeforeMutation(\"dirty\", \"workspace-dirty\")"
    ];

    private sealed class FixtureIntegrityLabeler : IWorkerIntegrityLabeler
    {
        public bool SetIntegrity(string path, string level, bool recursive) => Path.Exists(path);

        public IntegrityLabelState Query(string path) =>
            new(Exists: Path.Exists(path), Low: false, Inheritable: Directory.Exists(path), Medium: true);
    }

    [Fact]
    public void Constructor_WarmSeed_ReducesCompleteFixtureLaunches()
    {
        // Baseline at f3b5a57f9: 14 (the existing seed-template test budget):
        // home worktree 1, crosswalk provisioning 7, change commits 3 each.
        // The tracked-path commits removed two add and two rev-parse launches.
        // Serving both commits leaves 8 real launches. GitLaunches includes RunGitProbe launches.
        // Seed initialization is one-time work, warmed separately before observation.
        const int maximumGitLaunches = 10;
        var root = SharedTestSupport.CreateTempDirectory();
        MultiRepositoryAcceptanceGateFixture? fixture = null;
        try
        {
            MultiRepositoryAcceptanceGateSeedTemplate.CopyTo(Path.Combine(root, "home"), Role.Home);
            MultiRepositoryAcceptanceGateSeedTemplate.CopyTo(Path.Combine(root, "second"), Role.Second);
            var launches = new GitLaunches();
            var funnel = InProcessGitFunnel.Observe();
            using (launches)
            using (funnel)
                fixture = new MultiRepositoryAcceptanceGateFixture();

            var gitCliCommands = launches.Commands;
            var probeCommands = funnel.Launched;
            Assert.True(gitCliCommands.Length <= maximumGitLaunches,
                $"Expected at most {maximumGitLaunches} fixture git launches; got {gitCliCommands.Length}: {string.Join(", ", gitCliCommands)}");
            Assert.Equal(new[] { "commit-pathspec", "commit-pathspec" },
                funnel.Served.Where(shape => shape.StartsWith("commit-", StringComparison.Ordinal)));
            Assert.DoesNotContain("commit", gitCliCommands);
            Assert.Equal(8, gitCliCommands.Length);
            Assert.Equal(4, gitCliCommands.Count(command => command == "worktree"));
            Assert.Equal(new[] { "worktree" }, probeCommands);
        }
        finally
        {
            try { fixture?.Dispose(); }
            finally { SharedTestSupport.RemoveTempDirectory(root); }
        }
    }

    [Fact]
    public void Repositories_FourCheckouts_ReducesLaunchesAndRetainsEachHead()
    {
        // Baseline: 20 (show-ref, rev-parse, status, diff and worktree on four paths).
        // New per-snapshot count/ceiling: 12. Remove four rev-parse calls using
        // status --porcelain=v2 --branch, and duplicate show-ref/worktree calls
        // from the two linked worktrees. Keep refs, HEAD, status, diff and registrations.
        const int maximumGitLaunches = 12;
        using var fixture = new MultiRepositoryAcceptanceGateFixture();
        var launches = new GitLaunches();
        string snapshot;
        using (launches)
            snapshot = MultiRepositoryLandingRepairTests.Repositories(fixture);

        var commands = launches.Commands;
        Assert.True(commands.Length <= maximumGitLaunches,
            $"Expected at most {maximumGitLaunches} snapshot git launches; got {commands.Length}: {string.Join(", ", commands)}");
        Assert.Equal(2, commands.Count(command => command == "show-ref"));
        Assert.Equal(2, commands.Count(command => command == "worktree"));
        Assert.Equal(4, commands.Count(command => command == "status"));
        Assert.Equal(4, commands.Count(command => command == "diff"));

        using var document = JsonDocument.Parse(snapshot);
        var checkouts = document.RootElement.GetProperty("Checkouts").EnumerateArray().ToArray();
        var paths = new[] { fixture.Repositories.Home.CheckoutPath, fixture.Repositories.Crosswalk.CheckoutPath,
            fixture.HomeWorktree, fixture.SecondaryWorktree };
        Assert.Equal(paths.Length, checkouts.Length);
        for (var index = 0; index < paths.Length; index++)
            Assert.Contains("# branch.oid " + RealGit(paths[index], "rev-parse", "HEAD"),
                checkouts[index].GetProperty("Status").GetString());
    }

    [Fact]
    public void Observer_RealGitCommand_CountsLaunch()
    {
        using var fixture = new GoalRepositoryWorktreeProvisionerFixture();
        var launches = new GitLaunches();
        using (launches)
            RealGit(fixture.CheckoutPath, "rev-parse", "HEAD");

        Assert.Equal(new[] { "rev-parse" }, launches.Commands);
    }
}
