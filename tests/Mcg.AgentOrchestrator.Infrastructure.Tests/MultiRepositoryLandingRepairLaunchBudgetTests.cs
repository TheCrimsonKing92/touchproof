using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;
using Xunit;
using Xunit.v3;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using Role = MultiRepositoryAcceptanceGateSeedTemplate.RepositoryRole;

// Parallel-safe: each case owns its repositories; launch observation is AsyncLocal-filtered and chained.
public sealed class MultiRepositoryLandingRepairLaunchBudgetTests
{
    private const int LaunchCeiling = 1018;
    private const string Baseline = "Baseline 2baa20854: 1,352 real git launches";
    private const string CensusTotalPrefix = "GitLaunches MultiRepositoryLandingRepairTests total = ";

    [Fact]
    public void LandingRepairCases_WarmSeed_ReportsRealGitLaunches()
    {
        var cases = DiscoverLandingRepairCases().OrderBy(testCase => testCase.Name, StringComparer.Ordinal).ToArray();
        var caseNames = cases.Select(testCase => testCase.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(cases.Length, caseNames.Count);
        Assert.Equal(19, cases.Length); // The 18 pinned cases and the setup regression.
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
        var totalsByForm = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var commandIndex = GitCli.HardeningArguments.Count;
        foreach (var (name, method, arguments) in cases)
        {
            var forms = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var launches = new GitLaunches();
            using (launches)
            using (FixtureGitLaunchBudget.ObserveThreadStarts(start =>
            {
                if (start.ArgumentList.Count <= commandIndex || start.ArgumentList[commandIndex] != "rev-parse")
                    return;
                var form = "rev-parse " + string.Join(' ', start.ArgumentList.Skip(commandIndex + 1).Select(NormalizeArgument));
                forms[form] = forms.GetValueOrDefault(form) + 1;
            }))
                method.Invoke(new MultiRepositoryLandingRepairTests(seed), BindingFlags.DoNotWrapExceptions,
                    binder: null, parameters: arguments, culture: null);

            var commands = launches.Commands;
            var count = commands.Length;
            Assert.Equal(commands.Count(command => command == "rev-parse"), forms.Values.Sum());
            output.WriteLine($"GitLaunches {nameof(MultiRepositoryLandingRepairTests)}.{name} = {count}");
            foreach (var (form, launchesForForm) in forms)
            {
                output.WriteLine($"  {form} = {launchesForForm}");
                totalsByForm[form] = totalsByForm.GetValueOrDefault(form) + launchesForForm;
            }
            total += count;
        }

        output.WriteLine($"{CensusTotalPrefix}{total}; cases = {cases.Length}");
        output.WriteLine("rev-parse totals by form");
        foreach (var (form, count) in totalsByForm)
            output.WriteLine($"  {form} = {count}");
        output.WriteLine(Baseline);
        Assert.InRange(total, 1, LaunchCeiling - 1);
    }

    private static string NormalizeArgument(string argument) =>
        Path.IsPathFullyQualified(argument) ? "<path>" :
            Regex.Replace(argument, @"(?<![0-9a-f])(?:[0-9a-f]{64}|[0-9a-f]{40}|[0-9a-f]{32})(?![0-9a-f])",
                match => match.Length == 32 ? "<goal-id>" : "<object-id>", RegexOptions.CultureInvariant);

    [Fact]
    public void CensusReceipt_StatesTotalBelowCeilingAndBaseline()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var lines = File.ReadAllLines(Path.Combine(root, "docs", "triage", "landing-repair-revparse-census-79a851d1.txt"));
        var totalLine = Assert.Single(lines, line => line.StartsWith(CensusTotalPrefix, StringComparison.Ordinal));
        var fields = totalLine[CensusTotalPrefix.Length..].Split("; ");
        Assert.Equal(2, fields.Length);
        Assert.Equal("cases = 19", fields[1]);
        var total = int.Parse(fields[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(total, 1, LaunchCeiling - 1);
        var casePrefix = $"GitLaunches {nameof(MultiRepositoryLandingRepairTests)}.";
        var caseRows = lines.Where(line => line.StartsWith(casePrefix, StringComparison.Ordinal)).ToArray();
        Assert.Equal(19, caseRows.Length);
        var caseTotal = 0;
        foreach (var (name, _, _) in DiscoverLandingRepairCases())
        {
            var prefix = $"{casePrefix}{name} = ";
            var row = Assert.Single(caseRows, line => line.StartsWith(prefix, StringComparison.Ordinal));
            caseTotal += int.Parse(row[prefix.Length..], System.Globalization.CultureInfo.InvariantCulture);
        }
        Assert.Equal(total, caseTotal);
        var formHeader = Array.IndexOf(lines, "rev-parse totals by form");
        Assert.True(formHeader >= 0);
        Assert.Contains(lines.Skip(formHeader + 1),
            line => line.StartsWith("  rev-parse ", StringComparison.Ordinal));
        Assert.Contains(Baseline, lines);
    }

    [Fact]
    public void LandingRepairReads_CandidateCheckoutUnderWrapper_LaunchNoGit()
    {
        using var fixture = new MultiRepositoryAcceptanceGateFixture();
        var repair = new MultiRepositoryLandingRepair(fixture.Repositories.Workspace, fixture.Repositories.Registry);
        var checkout = fixture.SecondaryWorktree;
        var branch = GoalRepositoryWorktreeLayout.BranchName(fixture.Goal.Id, "crosswalk");
        var main = fixture.Repositories.Crosswalk.IntegrationBranch;
        var mainRef = "refs/heads/" + main;
        var goalRef = "refs/heads/" + branch;
        var expectedMain = FixtureRefFileReader.Read(checkout, mainRef);
        var expectedGoal = FixtureRefFileReader.Read(checkout, goalRef);
        var expectedHead = FixtureRefFileReader.Read(checkout, "HEAD");
        var marker = DirectGit(checkout, "rev-parse", "--path-format=absolute", "--git-path", "MERGE_HEAD");
        var common = DirectGit(checkout, "rev-parse", "--path-format=absolute", "--git-common-dir");
        Assert.Equal("false", DirectGit(checkout, "config", "--local", "--get", "core.trustctime"));
        Assert.False(GitRevisionReader.HasConclusiveWorkTreeConfig(Path.Combine(common, "config"), out _));
        Assert.False(GitRevisionReader.TryLocateRefStore(checkout, Environment.GetEnvironmentVariable, out _, out _));

        var received = new List<(string, string)>();
        var underlyingRunner = LandingExecutor.GitRunner;
        using var runner = LandingExecutor.UseGitRunner((directory, arguments) =>
        {
            received.Add((directory, string.Join(' ', arguments)));
            return underlyingRunner(directory, arguments);
        });
        var launches = 0;
        using (FixtureGitLaunchBudget.ObserveThreadStarts(_ => launches++))
        {
            Assert.False(MultiRepositoryLandingRepair.InProgressOperation(checkout));
            File.WriteAllText(marker, expectedHead + "\n");
            try { Assert.True(MultiRepositoryLandingRepair.InProgressOperation(checkout)); }
            finally { File.Delete(marker); }
            Assert.Equal(expectedMain, MultiRepositoryLandingRepair.ReadBranchTip(checkout, main, verify: false));
            Assert.Equal(expectedGoal, MultiRepositoryLandingRepair.ReadBranchTip(checkout, branch, verify: true));
            Assert.Equal(expectedHead, MultiRepositoryLandingRepair.ReadWorktreeHead(checkout));
            Assert.Equal(expectedMain, repair.ReadIntegrationBase("crosswalk").Tip);
        }
        Assert.Equal(0, launches);
        Assert.Equal(new[]
        {
            (checkout, "rev-parse " + mainRef),
            (checkout, "rev-parse --verify " + goalRef),
            (checkout, "rev-parse HEAD"),
            (fixture.Repositories.Crosswalk.CheckoutPath, "rev-parse " + mainRef),
        }, received);
    }

    private static string DirectGit(string checkout, params string[] arguments)
    {
        var result = GitCli.RunDirect(checkout, arguments);
        Assert.True(result.Succeeded, result.Error);
        return result.Output.TrimEnd('\r', '\n');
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
    public void CompensatedTupleSetup_WarmSeed_LaunchesNoGit()
    {
        // Warm both templates before observing the complete constructor.
        using (var warm = new GoalRepositoriesTestFixture(useAcceptanceGateSeed: true)) { }
        var construction = new GitLaunches();
        var adds = InProcessGitFunnel.Observe();
        var starts = new List<string>();
        MultiRepositoryAcceptanceGateFixture fixture;
        using (construction)
        using (adds)
        using (FixtureGitLaunchBudget.ObserveThreadStarts(start => starts.Add(start.FileName)))
            fixture = new MultiRepositoryAcceptanceGateFixture();

        using (fixture)
        {
            Assert.Empty(construction.Commands);
            Assert.Empty(adds.Launched);
            Assert.Empty(starts);
            Assert.Equal(2, adds.Served.Count(shape => shape == "worktree-add"));
            Assert.True(GoalRepositoryDispatchProvisioning.TryProvision(fixture.Goal, fixture.Goal.Tasks.Single(),
                out var failure), failure);

            var tuple = fixture.Tuple();
            var checkout = fixture.Repositories.Crosswalk.CheckoutPath;
            var original = FixtureRefFileReader.Read(checkout, "main");
            var candidate = FixtureRefFileReader.Read(fixture.SecondaryWorktree, "HEAD");
            var compensation = new GitLaunches();
            var operations = InProcessGitFunnel.Observe();
            using (compensation)
            using (operations)
            using (FixtureGitLaunchBudget.ObserveThreadStarts(start => starts.Add(start.FileName)))
                fixture.RecordCompensatedLandingFailure(tuple);

            Assert.Empty(compensation.Commands);
            Assert.Empty(operations.Launched);
            Assert.Empty(starts);
            Assert.Contains("merge-commit", operations.Served);
            Assert.Contains("revert", operations.Served);
            Assert.Equal($"{original} {candidate}", DirectGit(checkout, "show", "-s", "--format=%P", "main^"));
            Assert.Equal(DirectGit(checkout, "rev-parse", original + "^{tree}"),
                DirectGit(checkout, "rev-parse", "main^{tree}"));
        }
    }

    [Fact]
    public void Constructor_WarmSeed_ReducesCompleteFixtureLaunches()
    {
        // With the home add and both tracked-path commits already served, crosswalk provisioning
        // accounted for all 7 launches: symbolic-ref, rev-parse, two show-ref calls and three
        // worktree commands (list twice, add once). One in-process worktree add replaces all seven,
        // so the maximum, exact total and worktree count are all zero.
        // Seed initialization is one-time work, warmed separately before observation.
        const int maximumGitLaunches = 0;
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
            Assert.Contains("worktree-add", funnel.Served);
            Assert.Equal(0, gitCliCommands.Length);
            Assert.Equal(0, gitCliCommands.Count(command => command == "worktree"));
            Assert.Empty(probeCommands);
        }
        finally
        {
            try { fixture?.Dispose(); }
            finally { SharedTestSupport.RemoveTempDirectory(root); }
        }
    }

    [Fact]
    public void CreateHomeWorktree_AcceptanceSeed_ServesAddMatchingRealAdd()
    {
        using var repositories = new GoalRepositoriesTestFixture(useAcceptanceGateSeed: true);
        var goal = repositories.CreateGoal();
        var home = repositories.Home.CheckoutPath;
        var tip = DirectGit(home, "rev-parse", "refs/heads/main");
        var launches = new GitLaunches();
        var funnel = InProcessGitFunnel.Observe();
        string path;
        using (launches)
        using (funnel)
            path = repositories.CreateHomeWorktree(goal);

        Assert.Contains("worktree-add", funnel.Served);
        Assert.DoesNotContain("worktree", launches.Commands);
        Assert.DoesNotContain("worktree", funnel.Launched);

        var branch = "refs/heads/goal/" + goal.Id.Value[..8];
        Assert.Equal(branch, DirectGit(path, "symbolic-ref", "HEAD"));
        Assert.Equal(tip, DirectGit(home, "rev-parse", branch));
        Assert.Contains($"worktree {path.Replace('\\', '/')}\0HEAD {tip}\0branch {branch}\0",
            DirectGit(home, "worktree", "list", "--porcelain", "-z"), StringComparison.Ordinal);
        var gitFile = Path.Combine(path, ".git");
        var registration = DirectGit(path, "rev-parse", "--absolute-git-dir");
        Assert.Equal("gitdir: " + registration.Replace('\\', '/'), File.ReadAllText(gitFile).TrimEnd());
        Assert.Equal(gitFile.Replace('\\', '/'), File.ReadAllText(Path.Combine(registration, "gitdir")).TrimEnd());
        Assert.Equal(File.ReadAllBytes(Path.Combine(home, "example.txt")),
            File.ReadAllBytes(Path.Combine(path, "example.txt")));
        Assert.Equal(DirectGit(home, "show", $"{tip}:example.txt"),
            File.ReadAllText(Path.Combine(path, "example.txt")).TrimEnd('\r', '\n'));
        Assert.Equal("", DirectGit(path, "status", "--porcelain"));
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
            Assert.Contains("# branch.oid " + FixtureRefFileReader.Read(paths[index], "HEAD"),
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
