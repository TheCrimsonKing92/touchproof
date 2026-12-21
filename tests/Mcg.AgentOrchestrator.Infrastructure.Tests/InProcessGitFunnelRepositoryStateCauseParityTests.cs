using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using static InProcessGitFunnelCensusShapeParityTests;
using static InProcessGitRepositoryStateCauses;
using SeedVariant = InProcessGitFunnelRepositoryStateSeedTemplate.Variant;

[LiveTreeStructural]
public sealed class InProcessGitFunnelRepositoryStateCauseParityTests
{
    [Fact]
    public void Census_RanksAndAccountsForEveryEligibleLaunch()
    {
        var document = ReadCensus();
        var denominator = Regex.Match(document, @"The census denominator is \*\*(\d+)\*\*");
        Assert.True(denominator.Success);
        var total = int.Parse(denominator.Groups[1].Value, CultureInfo.InvariantCulture);
        var rows = ReadCensusRows(document);
        Assert.NotEmpty(rows);
        var ranked = new List<(int Count, string Shape, string Cause)>();
        var cumulative = 0;
        foreach (var row in rows)
        {
            Assert.Equal(7, row.Length);
            Assert.Contains(row[0], new[] { "commit", "worktree", "show" });
            Assert.StartsWith("`" + row[0] + " ", row[1]);
            Assert.NotEqual("`-`", row[3]);
            var count = int.Parse(row[4], CultureInfo.InvariantCulture);
            Assert.True(count > 0);
            ranked.Add((count, row[1].Trim('`'), row[3].Trim('`')));
            cumulative += count;
            Assert.Equal(Share(count, total), row[5]);
            Assert.Equal(Share(cumulative, total), row[6]);
        }
        Assert.Equal(total, cumulative);
        Assert.Equal(ranked.Count, ranked.Select(row => (row.Shape, row.Cause)).Distinct().Count());
        Assert.Equal(ranked.OrderByDescending(row => row.Count).ThenBy(row => row.Shape, StringComparer.Ordinal)
            .ThenBy(row => row.Cause, StringComparer.Ordinal).ToArray(), ranked.ToArray());
    }

    public static TheoryData<string, string, string, string> ServedCases => new()
    {
        { "remove-dirty", "worktree <value> <value> <value> <value>", "worktree-remove-double-force", DirtyOrUnreadableWorkingTree },
        { "remove-active", "worktree <value> <value> <value> <value>", "worktree-remove-double-force", CommitInProgress },
        { "list-active", "worktree <value> --porcelain", "worktree-list-porcelain", CommitInProgress },
        { "list-active-z", "worktree <value> --porcelain <value>", "worktree-list-porcelain", CommitInProgress },
        { "show-active", "show <value>", "show-blob", CommitInProgress },
        { "show-active-linked", "show <value>", "show-blob", CommitInProgress },
        { "commit-autocrlf", "commit -m <value>", "commit-message", UnsupportedConfigSemantics },
        { "commit-autocrlf-input", "commit -m <value>", "commit-message", UnsupportedConfigSemantics },
        { "add-configured-start", "worktree <value> -b <value> <value> <value>", "worktree-add", UnresolvedWorktreeStart },
    };

    [Fact]
    public void Census_ServedRowsCoverAtLeastSeventyPercent()
    {
        var document = ReadCensus();
        var servedCases = ServedCases.Select(row => (row.Data.Item2, row.Data.Item3, row.Data.Item4)).ToHashSet();
        var rows = ReadCensusRows(document);
        var served = 0;
        foreach (var row in rows)
        {
            var key = (row[1].Trim('`'), row[2].Trim('`'), row[3].Trim('`'));
            if (servedCases.Remove(key)) served += int.Parse(row[4], CultureInfo.InvariantCulture);
        }

        Assert.Empty(servedCases);
        Assert.Equal(ReadCensusCount(document, "The credited served count is"), served);
        var total = rows.Sum(row => int.Parse(row[4], CultureInfo.InvariantCulture));
        var allScopes = ReadCensusCount(document, "The baseline count across both scopes is");
        var inScope = ReadCensusCount(document, "The baseline count inside counting scopes is");
        Assert.Equal(total + inScope, allScopes);
        Assert.True(100L * served >= 70L * allScopes,
            $"The parity cases cover {served} of {allScopes} baseline launches. At least 70% is required.");
    }

    [Theory]
    [MemberData(nameof(ServedCases))]
    public void ServedRepositoryState_MatchesRealGit(string scenario, string masked, string shape, string baselineCause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var actualRoot = Path.Combine(temp, "actual");
            var expectedRoot = Path.Combine(temp, "expected");
            var (actualCaller, actualArgs) = ArrangeServedState(actualRoot, scenario);
            var (expectedCaller, expectedArgs) = ArrangeServedState(expectedRoot, scenario);

            var recorder = Path.Combine(temp, "served.tsv");
            using var observation = InProcessGitFunnel.Observe();
            WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult actual;
            using (InProcessGitFunnel.RecordTo(recorder))
                actual = InfrastructureTestSupport.RunGitProbe(actualCaller, actualArgs, IdentityDates);
            Assert.Equal(new[] { shape }, observation.Served);
            Assert.Empty(observation.LaunchRecords);
            Assert.Null(actual.ChildProcessId);
            Assert.Equal(new[] { "served", actualArgs[0], masked, "outside-scope", "-", shape, "-" },
                Assert.Single(File.ReadAllLines(recorder)).Split('\t'));
            Assert.Contains(baselineCause, Unserved);

            using var realOnly = InProcessGitFunnel.Observe(realOnly: true);
            var expected = InfrastructureTestSupport.RunGitProbe(expectedCaller, expectedArgs, IdentityDates);
            Assert.NotNull(expected.ChildProcessId);
            Assert.Equal(0, expected.ExitCode);
            Assert.Equal(expected.ExitCode, actual.ExitCode);
            Assert.Equal(NormalizePaths(expected.StandardOutput, expectedRoot), NormalizePaths(actual.StandardOutput, actualRoot));
            Assert.Equal(NormalizePaths(expected.StandardError, expectedRoot), NormalizePaths(actual.StandardError, actualRoot));
            Assert.Equal(ReadGitState(expectedRoot), ReadGitState(actualRoot));
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Fact]
    public void CopiedRepositoryStateVariants_MatchDirectRealGitBuild()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var committedHeads = new HashSet<string>(StringComparer.Ordinal);
            foreach (var variant in Enum.GetValues<SeedVariant>())
            {
                var direct = Path.Combine(root, variant.ToString(), "direct");
                var copy = Path.Combine(root, variant.ToString(), "copy");
                BuildVariantDirectlyWithRealGit(direct, variant);
                InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(copy, variant);

                foreach (var path in new[] { ".git/config", ".git/index" })
                    Assert.Equal(File.ReadAllBytes(Path.Combine(direct, path)), File.ReadAllBytes(Path.Combine(copy, path)));

                var head = CompareGitOutput("rev-parse", "HEAD");
                if (variant is SeedVariant.BinaryBlobCommitted or SeedVariant.ExecutableCommitted or SeedVariant.LargeBlobCommitted)
                    Assert.True(committedHeads.Add(head), $"Seed variant {variant} repeated an existing committed HEAD.");
                CompareGitOutput("fsck", "--strict");
                CompareGitOutput("ls-files", "--stage");
                CompareGitOutput("status", "--porcelain=v2", "--branch");
                CompareGitOutput("reflog", "show", "--all");

                var directHooks = Path.Combine(direct, ".git", "hooks");
                var copyHooks = Path.Combine(copy, ".git", "hooks");
                var hookEntries = HookEntries(directHooks);
                Assert.Equal(hookEntries, HookEntries(copyHooks));
                foreach (var entry in hookEntries)
                {
                    var expected = Path.Combine(directHooks, entry);
                    var actual = Path.Combine(copyHooks, entry);
                    if (Directory.Exists(expected))
                        Assert.True(Directory.Exists(actual));
                    else
                        Assert.Equal(File.ReadAllBytes(expected), File.ReadAllBytes(actual));
                }

                string CompareGitOutput(params string[] args)
                {
                    using var realOnly = InProcessGitFunnel.Observe(realOnly: true);
                    var expected = InfrastructureTestSupport.RunGitProbe(direct, args, IdentityDates);
                    var actual = InfrastructureTestSupport.RunGitProbe(copy, args, IdentityDates);
                    Assert.NotNull(expected.ChildProcessId);
                    Assert.NotNull(actual.ChildProcessId);
                    Assert.True(expected.Succeeded, expected.ToString());
                    Assert.True(actual.Succeeded, actual.ToString());
                    Assert.False(expected.StandardOutputTruncated || actual.StandardOutputTruncated);
                    Assert.False(expected.StandardErrorTruncated || actual.StandardErrorTruncated);
                    Assert.Equal(expected.StandardOutputByteCount, actual.StandardOutputByteCount);
                    Assert.Equal(expected.StandardErrorByteCount, actual.StandardErrorByteCount);
                    Assert.Equal(expected.StandardOutput, actual.StandardOutput);
                    Assert.Equal(expected.StandardError, actual.StandardError);
                    return actual.StandardOutput;
                }
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }

        static string[] HookEntries(string path) => Directory.GetFileSystemEntries(path, "*", SearchOption.AllDirectories)
            .Select(entry => Path.GetRelativePath(path, entry)).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void CopiedRepositoryStateVariant_StaysIsolatedWhenOneCopyIsDirtied()
    {
        if (!OperatingSystem.IsWindows()) return;
        const SeedVariant variant = SeedVariant.AutocrlfTrueStaged;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var first = Path.Combine(root, "first");
            var second = Path.Combine(root, "second");
            var original = InProcessGitFunnelRepositoryStateSeedTemplate.ReadFiles(variant);
            InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(first, variant);
            InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(second, variant);
            AssertFilesMatch(first);
            AssertFilesMatch(second);

            RunReal(first, "commit", "-m", "Commit staged bytes");
            var tracked = Path.Combine(first, "seed.txt");
            File.WriteAllText(tracked, "another staged change\r\n");
            RunReal(first, "add", "seed.txt");
            RunReal(first, "config", "user.name", "Isolated Repository State Tests");
            File.WriteAllText(Path.Combine(first, "extra.txt"), "untracked\n");

            foreach (var path in new[] { "seed.txt", ".git/index", ".git/config", ".git/refs/heads/main" })
            {
                var relative = path.Replace('/', Path.DirectorySeparatorChar);
                Assert.False(original[relative].SequenceEqual(File.ReadAllBytes(Path.Combine(first, relative))), path);
            }
            Assert.True(File.Exists(Path.Combine(first, "extra.txt")));

            AssertFilesMatch(second);
            var templateAfter = InProcessGitFunnelRepositoryStateSeedTemplate.ReadFiles(variant);
            Assert.Equal(original.Keys, templateAfter.Keys);
            foreach (var (path, bytes) in original)
                Assert.Equal(bytes, templateAfter[path]);

            void AssertFilesMatch(string repository)
            {
                var paths = Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(repository, path)).Order(StringComparer.Ordinal);
                Assert.Equal(original.Keys, paths);
                foreach (var (path, bytes) in original)
                    Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(repository, path)));
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void RepositoryStateVariant_WarmTemplate_LaunchesNoSetupGitAndComparedOperationStillLaunches()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            foreach (var variant in Enum.GetValues<SeedVariant>())
            {
                InProcessGitFunnelRepositoryStateSeedTemplate.ReadFiles(variant);
                Assert.Equal(1, InProcessGitFunnelRepositoryStateSeedTemplate.BuildCount(variant));

                var copy = Path.Combine(root, variant.ToString());
                using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
                using (var observation = InProcessGitFunnel.Observe(realOnly: true))
                {
                    InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(copy, variant);
                    Assert.Empty(observation.Launched);
                    Assert.Equal(0, counter.Count);
                }

                string[] args = variant switch
                {
                    SeedVariant.AutocrlfTrueStaged or SeedVariant.AutocrlfInputStaged => ["commit", "-m", "Commit staged bytes"],
                    SeedVariant.LongLineStaged or SeedVariant.InvalidUtf8Staged or SeedVariant.IdentityNameUnsetStaged =>
                        ["commit", "-m", "Commit fixture"],
                    SeedVariant.BinaryBlobCommitted or SeedVariant.ExecutableCommitted or SeedVariant.LargeBlobCommitted =>
                        ["show", "HEAD:seed.txt"],
                    _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "No real-git comparison was arranged."),
                };
                using var expectedCounter = InfrastructureTestSupport.CountGitProbeLaunches();
                using var expectedObservation = InProcessGitFunnel.Observe(realOnly: true);
                var expected = InfrastructureTestSupport.RunGitProbe(copy, args, IdentityDates);
                Assert.NotNull(expected.ChildProcessId);
                Assert.Equal(new[] { args[0] }, expectedObservation.Launched);
                Assert.Equal(1, expectedCounter.Count);
                // Caller counters cannot see Git on the dedicated build thread.
                Assert.Equal(1, InProcessGitFunnelRepositoryStateSeedTemplate.BuildCount(variant));
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static void BuildVariantDirectlyWithRealGit(string root, SeedVariant variant)
    {
        Directory.CreateDirectory(root);
        RunReal(root, "init", "-b", "main");
        RunReal(root, "config", "user.name", "Census Tests");
        RunReal(root, "config", "user.email", "census@example.com");
        var tracked = Path.Combine(root, "seed.txt");
        File.WriteAllText(tracked, "seed\n");
        PinWorkFileTime();
        RunReal(root, "add", "seed.txt");
        RunReal(root, "commit", "-m", "Seed");

        switch (variant)
        {
            case SeedVariant.AutocrlfTrueStaged:
            case SeedVariant.AutocrlfInputStaged:
                RunReal(root, "config", "core.autocrlf", variant == SeedVariant.AutocrlfTrueStaged ? "true" : "input");
                File.WriteAllText(tracked, "seed\r\nstaged\r\n");
                AddSeed();
                break;
            case SeedVariant.BinaryBlobCommitted:
                File.WriteAllBytes(tracked, [1, 0, 2]);
                AddSeed();
                RunReal(root, "commit", "-m", "Commit fixture");
                break;
            case SeedVariant.LongLineStaged:
                File.WriteAllText(tracked, new string('x', 500) + "\n");
                AddSeed();
                break;
            case SeedVariant.ExecutableCommitted:
                RunReal(root, "update-index", "--chmod=+x", "seed.txt");
                RunReal(root, "commit", "-m", "Commit fixture");
                break;
            case SeedVariant.InvalidUtf8Staged:
                File.WriteAllBytes(tracked, [0xff, 0xfe, 10]);
                AddSeed();
                break;
            case SeedVariant.IdentityNameUnsetStaged:
                RunReal(root, "config", "--unset", "user.name");
                File.WriteAllText(tracked, "staged\n");
                AddSeed();
                break;
            case SeedVariant.LargeBlobCommitted:
                File.WriteAllText(tracked, new string('x', 8192));
                AddSeed();
                RunReal(root, "commit", "-m", "Large blob");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, "No direct repository-state fixture was arranged.");
        }

        void AddSeed()
        {
            PinWorkFileTime();
            RunReal(root, "add", "seed.txt");
        }

        void PinWorkFileTime()
        {
            var time = InProcessGitFunnelRepositoryStateSeedTemplate.PinnedWorkFileTime;
            File.SetCreationTimeUtc(tracked, time);
            File.SetLastWriteTimeUtc(tracked, time);
        }
    }

    private static string ReadCensus() => File.ReadAllText(Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(),
        "docs", "triage", "git-funnel-fallthrough-census-2026-12-16.md"));

    private static string[][] ReadCensusRows(string document) =>
        document.Split('\n').Where(line => line.StartsWith("| ", StringComparison.Ordinal)).Skip(2)
            .Select(line => line.TrimEnd().Trim('|').Split('|', StringSplitOptions.TrimEntries)).ToArray();

    private static int ReadCensusCount(string document, string label)
    {
        var match = Regex.Match(document, $@"{Regex.Escape(label)} \*\*(\d+)\*\*");
        Assert.True(match.Success, $"Missing census count for {label}.");
        return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static string Share(int count, int total) =>
        (100m * count / total).ToString("F2", CultureInfo.InvariantCulture) + "%";

    private static (string Caller, string[] Arguments) ArrangeServedState(string root, string scenario)
    {
        var main = Path.Combine(root, "main");
        var linked = Path.Combine(root, "linked");
        if (scenario is "commit-autocrlf" or "commit-autocrlf-input")
        {
            var variant = scenario == "commit-autocrlf" ? SeedVariant.AutocrlfTrueStaged : SeedVariant.AutocrlfInputStaged;
            InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(main, variant);
            var file = Path.Combine(main, "seed.txt");
            File.WriteAllText(file, scenario == "commit-autocrlf" ? "seed\r\nstaged\r\nunstaged\r\n" : "seed\nstaged\nunstaged\n");
            return (main, ["commit", "-m", "Commit staged bytes"]);
        }
        Seed(main);
        if (scenario == "add-configured-start")
        {
            RunReal(main, "config", "core.trustctime", "false");
            return (main, ["worktree", "add", "-b", "linked", linked, "main"]);
        }
        RunReal(main, "worktree", "add", "-b", "linked", linked, "HEAD");
        if (scenario == "remove-dirty")
        {
            File.WriteAllText(Path.Combine(linked, "seed.txt"), "unstaged change\n");
            File.WriteAllText(Path.Combine(linked, "untracked.txt"), "untracked\n");
        }
        if (scenario != "remove-dirty")
        {
            var markerRoot = scenario == "show-active" ? main : linked;
            var writer = new FixtureRepositoryWriter(markerRoot);
            File.WriteAllText(Path.Combine(writer.GitDirectory, "MERGE_HEAD"), RunReal(main, "rev-parse", "HEAD").Trim() + "\n");
        }
        return scenario switch
        {
            "remove-dirty" or "remove-active" => (main, ["worktree", "remove", "--force", "--force", linked]),
            "list-active" => (main, ["worktree", "list", "--porcelain"]),
            "list-active-z" => (linked, ["worktree", "list", "--porcelain", "-z"]),
            "show-active" => (main, ["show", "HEAD:seed.txt"]),
            "show-active-linked" => (linked, ["show", "HEAD:seed.txt"]),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
    }

    private static string[] ReadGitState(string root)
    {
        var main = Path.Combine(root, "main");
        var linked = Path.Combine(root, "linked");
        var state = new List<string>
        {
            RunReal(main, "show-ref"),
            RunReal(main, "cat-file", "--batch-all-objects", "--batch-check"),
            NormalizePaths(RunReal(main, "worktree", "list", "--porcelain", "-z"), root),
            RunReal(main, "ls-files", "--stage", "-z"),
            RunReal(main, "ls-files", "-v", "-z"),
            RunReal(main, "status", "--porcelain=v1", "-z", "--untracked-files=all"),
            RunReal(main, "reflog", "show", "--all", "--format=%H %gs"),
            RunReal(main, "fsck", "--strict"),
            Directory.Exists(linked).ToString(),
        };
        if (Directory.Exists(linked))
        {
            state.Add(RunReal(linked, "rev-parse", "HEAD"));
            state.Add(RunReal(linked, "ls-files", "--stage", "-z"));
            state.Add(RunReal(linked, "ls-files", "-v", "-z"));
            state.Add(RunReal(linked, "status", "--porcelain=v1", "-z", "--untracked-files=all"));
            state.Add(NormalizePaths(File.ReadAllText(Path.Combine(linked, ".git")), root));
        }
        var registrations = Path.Combine(main, ".git", "worktrees");
        state.Add(Directory.Exists(registrations).ToString());
        if (Directory.Exists(registrations))
        {
            foreach (var file in Directory.EnumerateFiles(registrations, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal))
            {
                if (Path.GetFileName(file) == "index") continue; // Logical entries are compared through Git above.
                state.Add(Path.GetRelativePath(registrations, file));
                state.Add(NormalizePaths(File.ReadAllText(file), root));
            }
        }
        return state.ToArray();
    }

    private static string NormalizePaths(string value, string root) => value
        .Replace(root.Replace('\\', '/'), "<fixture>", StringComparison.OrdinalIgnoreCase)
        .Replace(root, "<fixture>", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] AdditionalFallbackCauses =
    [
        BinaryShowBlob,
        CaseCollidingTreePaths,
        CommitBreakDetection,
        CommitInProgress,
        CommitRenameDetection,
        DirtyOrUnreadableWorkingTree,
        EmptyCommitMessage,
        HeadNotBranch,
        InvalidLinkedWorktreePointers,
        InvalidWorktreeBranch,
        LinkedWorktreeCaller,
        LockedWorktreeRegistration,
        MissingLinkedWorktreeBranch,
        MissingRegisteredWorktree,
        MissingRepositoryDirectories,
        NestedWorktreeTarget,
        OccupiedWorktreeTarget,
        PackedObjects,
        PackedRefs,
        PlannerIoError,
        ReplacementRefs,
        ShallowRepository,
        ShowArguments,
        ShowDiagnosticTooLong,
        UnreadableHead,
        UnreadableIndex,
        UnreadableShowBlob,
        UnreadableShowCommit,
        UnreadableShowTree,
        UnregisteredWorktreeTarget,
        UnresolvedWorktreeStart,
        UnsafeMetadata,
        UnsafeWorktreeDeletion,
        UnsafeWorktreeRegistration,
        UnsafeWorktreeTarget,
        UnsupportedCommitLineDiff,
        UnsupportedCommitPathspec,
        UnsupportedConfigValue,
        UnsupportedHooksPath,
        UnsupportedHost,
        UnsupportedIdentity,
        UnsupportedShowCommitDate,
        UnsupportedTreePath,
        UnsupportedWorktreeCommitMessage,
        UnsupportedWorktreeLockReason,
        WorktreeArguments,
        WorktreeBranchExists,
        WorktreeConfig,
        WorktreeLocalObjects,
        WorktreeLocalRefs,
        WorktreeRegistrationExists,
    ];

    public static TheoryData<string> FallbackCauses => new(AdditionalFallbackCauses);

    [Fact]
    public void FallbackCases_CoverTheReachableCauseInventory()
    {
        string[] otherFixtures =
        [
            AttributesFile, DuplicateConfigKey, Grafts, HookFiles, NothingToCommit, ObjectAlternates,
            ShowBlobTooLarge, SparseCheckout, UnsupportedConfigSection, UnsupportedConfigSemantics,
            UnsupportedConfigSyntax, WorktreeBranchCheckedOut,
        ];
        // CommitArguments is rejected by shape recognition. RegisteredLinkedWorktrees is checkout-only.
        var exercised = AdditionalFallbackCauses.Concat(otherFixtures).Order(StringComparer.Ordinal);
        var reachable = Unserved.Except([CommitArguments, RegisteredLinkedWorktrees]).Order(StringComparer.Ordinal);
        Assert.Equal(reachable.ToArray(), exercised.ToArray());
    }

    [Theory]
    [MemberData(nameof(FallbackCauses))]
    public void UnservedRepositoryState_RecordsCauseAndCountsRealLaunch(string cause)
    {
        if (OperatingSystem.IsWindows() == (cause == UnsupportedHost)) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var main = Path.Combine(temp, "main");
            SeedForCause(main, cause);
            var (caller, args) = ArrangeUnservedState(temp, main, cause);
            var causeDetail = cause == UnresolvedWorktreeStart ? "ref-name" : null;
            var row = RecordLaunch(temp, caller, args, causeDetail);
            Assert.Equal("launched", row[0]);
            Assert.Equal(args[0], row[1]);
            Assert.Equal(cause, row[6]);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    private static void SeedForCause(string main, string cause)
    {
        SeedVariant? variant = cause switch
        {
            BinaryShowBlob => SeedVariant.BinaryBlobCommitted,
            CommitBreakDetection => SeedVariant.LongLineStaged,
            UnreadableShowTree => SeedVariant.ExecutableCommitted,
            UnsupportedCommitLineDiff => SeedVariant.InvalidUtf8Staged,
            UnsupportedIdentity => SeedVariant.IdentityNameUnsetStaged,
            _ => null,
        };
        if (variant is SeedVariant seed)
            InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(main, seed);
        else
            Seed(main);
    }

    private static (string Caller, string[] Arguments) ArrangeUnservedState(string root, string main, string cause)
    {
        var git = Path.Combine(main, ".git");
        var target = Path.Combine(root, "target");
        string[] commit = ["commit", "-m", "Commit fixture"];
        string[] show = ["show", "HEAD:seed.txt"];
        string[] list = ["worktree", "list", "--porcelain"];
        string[] add = ["worktree", "add", "-b", "topic", target, "HEAD"];
        string[] remove = ["worktree", "remove", "--force", target];
        string Tip() => RunReal(main, "rev-parse", "HEAD").Trim();
        void Write(string relative, string data = "")
        {
            var file = Path.Combine(git, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, data);
        }

        switch (cause)
        {
            case BinaryShowBlob:
                return (main, show);
            case CaseCollidingTreePaths:
                var writer = new FixtureRepositoryWriter(main);
                var identity = new FixtureRepositoryWriter.Identity("Census Tests", "census@example.com", DateTimeOffset.UnixEpoch);
                var collision = writer.WriteSnapshot(new Dictionary<string, byte[]>
                {
                    ["seed.txt"] = [97],
                    ["SEED.txt"] = [98],
                }, [Tip()], "Case collision", identity);
                RunReal(main, "update-ref", "refs/heads/collision", collision);
                return (main, ["worktree", "add", "--detach", target, "collision"]);
            case CommitBreakDetection:
                return (main, commit);
            case CommitInProgress:
                Write("MERGE_HEAD", Tip() + "\n");
                return (main, commit);
            case CommitRenameDetection:
                RunReal(main, "mv", "seed.txt", "renamed.txt");
                return (main, commit);
            case EmptyCommitMessage:
                return (main, ["commit", "-m", " "]);
            case HeadNotBranch:
                RunReal(main, "checkout", "--detach", "HEAD");
                return (main, commit);
            case InvalidWorktreeBranch:
                return (main, ["worktree", "add", "-b", "HEAD", target, "main"]);
            case MissingRepositoryDirectories:
                return (root, commit);
            case OccupiedWorktreeTarget:
                File.WriteAllText(target, "occupied");
                return (main, add);
            case PackedObjects:
                RunReal(main, "repack", "-ad");
                return (main, show);
            case PackedRefs:
                RunReal(main, "pack-refs", "--all");
                return (main, show);
            case PlannerIoError:
                File.Delete(Path.Combine(git, "config"));
                return (main, show);
            case ReplacementRefs:
                Write("refs/replace/" + Tip(), Tip() + "\n");
                return (main, show);
            case ShallowRepository:
                Write("shallow", Tip() + "\n");
                return (main, show);
            case ShowArguments:
                return (main, ["show", ":seed.txt"]);
            case ShowDiagnosticTooLong:
                return (main, ["show", "HEAD:" + string.Join('/', Enumerable.Repeat(new string('x', 100), 42))]);
            case UnreadableHead:
                Write("HEAD", "invalid\n");
                return (main, commit);
            case UnreadableIndex:
                Write("index", "invalid index");
                return (main, commit);
            case UnreadableShowBlob:
                var blob = RunReal(main, "rev-parse", "HEAD:seed.txt").Trim();
                var blobPath = Path.Combine(git, "objects", blob[..2], blob[2..]);
                File.SetAttributes(blobPath, File.GetAttributes(blobPath) & ~FileAttributes.ReadOnly);
                File.Delete(blobPath);
                return (main, show);
            case UnreadableShowCommit:
                return (main, ["show", "absent:seed.txt"]);
            case UnreadableShowTree:
                return (main, show);
            case UnregisteredWorktreeTarget:
                return (main, remove);
            case UnresolvedWorktreeStart:
                return (main, ["worktree", "add", "-b", "topic", target, "absent"]);
            case UnsafeMetadata:
                Write("index.lock");
                return (main, commit);
            case UnsafeWorktreeRegistration:
                Write("worktrees.lock");
                return (main, list);
            case UnsafeWorktreeTarget:
                return (main, ["worktree", "add", "-b", "topic", Path.Combine(root, "tárget"), "HEAD"]);
            case UnsupportedCommitLineDiff:
                return (main, commit);
            case UnsupportedCommitPathspec:
                return (main, ["commit", "-m", "Commit fixture", "--", "absent.txt"]);
            case UnsupportedConfigValue:
                File.AppendAllText(Path.Combine(git, "config"), "[user]\n\tname = \"Quoted User\"\n");
                return (main, show);
            case UnsupportedHooksPath:
                Directory.CreateDirectory(Path.Combine(main, "active-hooks"));
                RunReal(main, "config", "core.hooksPath", "active-hooks");
                return (main, show);
            case UnsupportedHost:
                return (main, list);
            case UnsupportedIdentity:
                return (main, commit);
            case UnsupportedShowCommitDate:
                using (InProcessGitFunnel.Observe(realOnly: true))
                {
                    var utc = new Dictionary<string, string>(IdentityDates)
                    {
                        ["GIT_COMMITTER_DATE"] = "2026-01-02T03:04:05+00:00",
                    };
                    var seeded = InfrastructureTestSupport.RunGitProbe(main, ["commit", "--allow-empty", "-m", "UTC"], utc);
                    Assert.True(seeded.Succeeded, seeded.ToString());
                }
                return (main, ["show", "-s", "--format=%cI", "HEAD", "--"]);
            case UnsupportedTreePath:
                return (main, ["show", "HEAD:../seed.txt"]);
            case UnsupportedWorktreeCommitMessage:
                RunReal(main, "commit", "--allow-empty", "-m", "Subject\ncontinuation");
                return (main, add);
            case WorktreeArguments:
                return (main, ["worktree", "remove", "target"]);
            case WorktreeBranchExists:
                RunReal(main, "branch", "topic");
                return (main, add);
        }

        RunReal(main, "worktree", "add", "-b", "linked", target, "HEAD");
        switch (cause)
        {
            case DirtyOrUnreadableWorkingTree:
                File.WriteAllText(Path.Combine(target, "seed.txt"), "modified\n");
                return (main, remove);
            case InvalidLinkedWorktreePointers:
                Write("worktrees/target/gitdir", Path.Combine(main, ".git").Replace('\\', '/') + "\n");
                return (main, list);
            case LinkedWorktreeCaller:
                return (target, ["worktree", "add", "--detach", Path.Combine(root, "other"), "HEAD"]);
            case LockedWorktreeRegistration:
                RunReal(main, "worktree", "lock", target);
                return (main, ["worktree", "remove", "--force", "--force", target]);
            case MissingLinkedWorktreeBranch:
                File.Delete(Path.Combine(git, "refs", "heads", "linked"));
                return (target, show);
            case MissingRegisteredWorktree:
                SharedTestSupport.RemoveTempDirectory(target);
                return (main, ["worktree", "add", "--detach", Path.Combine(root, "other"), "HEAD"]);
            case NestedWorktreeTarget:
                RunReal(main, "worktree", "add", "--detach", Path.Combine(target, "nested"), "HEAD");
                return (main, remove);
            case UnsafeWorktreeDeletion:
                var readOnly = Path.Combine(target, "seed.txt");
                File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
                return (main, ["worktree", "remove", "--force", "--force", target]);
            case UnsupportedWorktreeLockReason:
                RunReal(main, "worktree", "lock", "--reason", "reason with \"quotes\"", target);
                return (main, list);
            case WorktreeConfig:
                Write("worktrees/target/config.worktree");
                return (target, show);
            case WorktreeLocalObjects:
                Directory.CreateDirectory(Path.Combine(git, "worktrees", "target", "objects"));
                return (target, show);
            case WorktreeLocalRefs:
                Directory.CreateDirectory(Path.Combine(git, "worktrees", "target", "refs", "bisect"));
                return (target, show);
            case WorktreeRegistrationExists:
                return (main, ["worktree", "add", "--detach", Path.Combine(main, "target"), "HEAD"]);
            default:
                throw new ArgumentOutOfRangeException(nameof(cause), cause, "No fallback fixture was arranged.");
        }
    }

    [Theory]
    [InlineData("commit", "commit -m <value>", "commit-message", "nothing-to-commit")]
    [InlineData("worktree", "worktree <value> <value> <value>", "worktree-add", "worktree-branch-checked-out")]
    [InlineData("show", "show <value>", "show-blob", "show-blob-too-large")]
    public void Recorder_NamesRepositoryStateRefusal(string command, string masked, string shape, string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            if (command == "show")
                InProcessGitFunnelRepositoryStateSeedTemplate.CopyTo(repository, SeedVariant.LargeBlobCommitted);
            else
                Seed(repository);
            string[] args = command switch
            {
                "commit" => ["commit", "-m", "--all"],
                "worktree" => ["worktree", "add", Path.Combine(temp, "target"), "main"],
                "show" => ["show", "HEAD:seed.txt"],
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };

            var row = RecordLaunch(temp, repository, args);

            Assert.Equal(new[] { "launched", command, masked, "outside-scope", "repository-state", shape, cause }, row);
            Assert.Contains(row[6], InProcessGitRepositoryStateCauses.Unserved);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Theory]
    [InlineData("packed-refs")]
    [InlineData("linked-worktree-caller")]
    [InlineData("registered-linked-worktrees")]
    [InlineData("dirty-or-unreadable-working-tree")]
    [InlineData("other")]
    public void Recorder_KeepsCheckoutCause(string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            var linked = Path.Combine(temp, "linked");
            Seed(repository);
            RunReal(repository, "branch", "topic");
            var caller = repository;
            switch (cause)
            {
                case "packed-refs":
                    File.WriteAllText(Path.Combine(repository, ".git", "packed-refs"), "# pack-refs with: sorted\n");
                    break;
                case "linked-worktree-caller":
                    RunReal(repository, "worktree", "add", "--detach", linked, "HEAD");
                    caller = linked;
                    break;
                case "registered-linked-worktrees":
                    RunReal(repository, "worktree", "add", linked, "topic");
                    break;
                case "dirty-or-unreadable-working-tree":
                    File.WriteAllText(Path.Combine(repository, "seed.txt"), "modified\n");
                    break;
                case "other":
                    AddInfoAttributes(repository);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(cause));
            }

            var row = RecordLaunch(temp, caller, ["checkout", "topic"]);

            Assert.Equal(new[] { "launched", "checkout", "checkout <value>", "outside-scope", "repository-state",
                "checkout-existing", cause }, row);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Fact]
    public void Recorder_KeepsFirstRefusalAndOmitsCauseForOtherDeclines()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            RunReal(repository, "remote", "add", "origin", ".");
            AddInfoAttributes(repository);
            var path = Path.Combine(temp, "recorder.tsv");
            using (InProcessGitFunnel.RecordTo(path))
            {
                InfrastructureTestSupport.RunGitProbe(repository, ["show", "HEAD:seed.txt"], IdentityDates);
                InfrastructureTestSupport.RunGitProbe(repository, ["status", "--porcelain"], IdentityDates);
                InfrastructureTestSupport.RunGitProbe(repository, ["show", "HEAD"], IdentityDates);
            }

            var rows = File.ReadAllLines(path).Select(line => line.Split('\t')).ToArray();
            Assert.Collection(rows,
                row => Assert.Equal(new[] { "launched", "show", "show <value>", "outside-scope",
                    "repository-state", "show-blob", "attributes-file" }, row),
                row => Assert.Equal(new[] { "launched", "status", "status --porcelain", "outside-scope",
                    "repository-state", "status-porcelain", "-" }, row),
                row => Assert.Equal(new[] { "launched", "show", "show <value>", "outside-scope",
                    "unsupported-shape", "-", "-" }, row));
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Theory]
    [InlineData("info/attributes", "*.txt -text\n", InProcessGitRepositoryStateCauses.AttributesFile)]
    [InlineData("info/grafts", "# fixture grafts\n", InProcessGitRepositoryStateCauses.Grafts)]
    [InlineData("info/sparse-checkout", "/seed.txt\n", InProcessGitRepositoryStateCauses.SparseCheckout)]
    [InlineData("objects/info/alternates", "", InProcessGitRepositoryStateCauses.ObjectAlternates)]
    [InlineData("hooks/pre-commit", "#!/bin/sh\nexit 0\n", InProcessGitRepositoryStateCauses.HookFiles)]
    public void Recorder_CountsGitFallbackForSharedRepositoryMetadata(string relativePath, string contents, string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            var metadata = Path.Combine(repository, ".git", relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
            File.WriteAllText(metadata, contents);

            var row = RecordLaunch(temp, repository, ["show", "HEAD:seed.txt"]);

            Assert.Equal(new[] { "launched", "show", "show <value>", "outside-scope",
                "repository-state", "show-blob", cause }, row);
            Assert.Contains(cause, InProcessGitRepositoryStateCauses.Unserved);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Theory]
    [InlineData("[core]\n\tautocrlf = true\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSemantics, "core.autocrlf")]
    [InlineData("[fixture]\n\tprivatekey = fixture-value\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSemantics, "unknown-rule")]
    [InlineData("[user]\n\temail = alternate@example.com\n", InProcessGitRepositoryStateCauses.DuplicateConfigKey, null)]
    [InlineData("[remote \"origin\"]\n\turl = .\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSection, null)]
    [InlineData("[commit]\n\tgpgsign\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSyntax, null)]
    public void Recorder_CountsGitFallbackForUnsupportedConfig(string config, string cause, string? causeDetail)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            File.AppendAllText(Path.Combine(repository, ".git", "config"), config);

            var row = RecordLaunch(temp, repository, ["worktree", "list", "--porcelain"], causeDetail);

            Assert.Equal(new[] { "launched", "worktree", "worktree <value> --porcelain", "outside-scope",
                "repository-state", "worktree-list-porcelain", cause }, row);
            Assert.Contains(cause, InProcessGitRepositoryStateCauses.Unserved);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    private static void AddInfoAttributes(string repository)
    {
        var info = Path.Combine(repository, ".git", "info");
        Directory.CreateDirectory(info);
        File.WriteAllText(Path.Combine(info, "attributes"), "*.txt -text\n");
    }

    private static string[] RecordLaunch(string temp, string repository, string[] args, string? expectedCauseDetail = null)
    {
        var path = Path.Combine(temp, "recorder.tsv");
        var before = Snapshot(temp);
        using (InProcessGitFunnel.RecordTo(path))
        using (var observation = InProcessGitFunnel.Observe())
        {
            observation.Launching += () => Assert.Equal(before, Snapshot(temp));
            var result = InfrastructureTestSupport.RunGitProbe(repository, args, IdentityDates);
            Assert.NotNull(result.ChildProcessId);
            Assert.Empty(observation.Served);
            var launch = Assert.Single(observation.LaunchRecords);
            Assert.Equal("repository-state", launch.Reason);
            Assert.Equal(args[0], launch.Command);
        }
        var row = Assert.Single(File.ReadAllLines(path)).Split('\t');
        if (expectedCauseDetail is not null)
        {
            var suffix = ":" + expectedCauseDetail;
            Assert.EndsWith(suffix, row[6], StringComparison.Ordinal);
            row[6] = row[6][..^suffix.Length];
        }
        return row;
    }

    private static string[] Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Directory.Exists(path)
                ? Path.GetRelativePath(root, path) + "/"
                : Path.GetRelativePath(root, path) + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .ToArray();
}
