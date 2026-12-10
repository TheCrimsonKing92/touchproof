using Mcg.AgentOrchestrator.Infrastructure;
using ConfigSetting = Mcg.AgentOrchestrator.Infrastructure.GitScanConfigRelevance.Setting;

public sealed class WorktreeChangeSetConfigRelevanceTests
{
    [Theory]
    [InlineData("core", null, "excludesFile")]
    [InlineData("core", null, "ignoreCase")]
    [InlineData("core", null, "autocrlf")]
    [InlineData("core", null, "eol")]
    [InlineData("core", null, "fileMode")]
    [InlineData("core", null, "symlinks")]
    [InlineData("core", null, "precomposeUnicode")]
    [InlineData("core", null, "protectNTFS")]
    [InlineData("core", null, "checkStat")]
    [InlineData("core", null, "trustctime")]
    [InlineData("core", null, "untrackedCache")]
    [InlineData("core", null, "fsmonitor")]
    [InlineData("core", null, "splitIndex")]
    [InlineData("core", null, "worktree")]
    [InlineData("core", null, "bare")]
    [InlineData("index", null, "version")]
    [InlineData("index", null, "inventedKey")]
    [InlineData("index", "invented", "inventedKey")]
    [InlineData("status", null, "showUntrackedFiles")]
    [InlineData("status", null, "inventedKey")]
    [InlineData("status", "invented", "inventedKey")]
    [InlineData("extensions", null, "worktreeConfig")]
    [InlineData("extensions", null, "inventedKey")]
    [InlineData("extensions", "invented", "inventedKey")]
    [InlineData("filter", "driver", "clean")]
    [InlineData("filter", "driver", "process")]
    [InlineData("feature", null, "manyFiles")]
    [InlineData("include", null, "path")]
    [InlineData("includeIf", "gitdir:repo/", "path")]
    [InlineData("core", null, "attributesFile")]
    [InlineData("core", null, "safecrlf")]
    [InlineData("core", null, "sparseCheckout")]
    [InlineData("core", null, "abbrev")]
    [InlineData("core", null, "compression")]
    [InlineData("advice", null, "detachedHead")]
    [InlineData("color", null, "ui")]
    [InlineData("mailmap", null, "blob")]
    public void Relevance_MinimumListAndWildcardFamilies_AreScanRelevant(string section, string? subsection, string key)
    {
        Assert.NotEqual(ConfigSetting.Irrelevant, GitScanConfigRelevance.Classify(section, subsection, key));
    }

    [Theory]
    [InlineData("commitGraph", "changedPathsVersion")]
    [InlineData("commitGraph", "generationVersion")]
    [InlineData("commitGraph", "readChangedPaths")]
    [InlineData("core", "commitGraph")]
    [InlineData("core", "deltaBaseCacheLimit")]
    [InlineData("core", "disambiguate")]
    [InlineData("core", "lockfilePid")]
    [InlineData("core", "maxTreeDepth")]
    [InlineData("core", "multiPackIndex")]
    [InlineData("core", "packedGitLimit")]
    [InlineData("core", "packedGitWindowSize")]
    [InlineData("core", "restrictInheritedHandles")]
    [InlineData("core", "useNanosec")]
    [InlineData("core", "warnAmbiguousRefs")]
    [InlineData("feature", "experimental")]
    [InlineData("fetch", "negotiationAlgorithm")]
    [InlineData("fetch", "writeCommitGraph")]
    [InlineData("gc", "writeCommitGraph")]
    [InlineData("mailmap", "file")]
    [InlineData("pack", "readReverseIndex")]
    [InlineData("pack", "useBitmapBoundaryTraversal")]
    [InlineData("pack", "usePathWalk")]
    [InlineData("pack", "useSparse")]
    [InlineData("push", "default")]
    public void Relevance_GitStartupValidators_AreUnmodeled(string section, string key)
    {
        Assert.Equal(ConfigSetting.Unmodeled, GitScanConfigRelevance.Classify(section, null, key));
    }

    [Theory]
    [InlineData("[core]\nwarnAmbiguousRefs = nonsense")]
    [InlineData("[core]\ndisambiguate = nonsense")]
    [InlineData("[push]\ndefault = nonsense")]
    [InlineData("[i18n]\ncommitEncoding")]
    [InlineData("[i18n]\nlogOutputEncoding")]
    [InlineData("[color \"adv\\ice\"]\nhint = nonsense")]
    [InlineData("[core]\nrepositoryFormatVersion = 1\n[extensions \"x\"]\ny = true")]
    [InlineData("[core]\nrepositoryFormatVersion = 1\n[extensions \"x\"]\nobjectFormat = sha1")]
    public void TryResolve_InvalidStartupConfig_MatchesGitRejection(string config)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out var head, fixture.ReadEnvironment));
        Assert.Equal(fixture.Git("rev-parse", "HEAD").Trim(), head);

        File.AppendAllText(Path.Combine(fixture.Repo, ".git", "config"), $"\n{config}\n");

        fixture.GitFails("rev-parse", "HEAD");
        Assert.False(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out _, fixture.ReadEnvironment));
    }

    [Theory]
    [InlineData("invented", null, "attributesFile")]
    [InlineData("core", null, "inventedKey")]
    [InlineData("core", "invented", "excludesFile")]
    [InlineData("filter", "driver", "inventedKey")]
    [InlineData("filter", null, "clean")]
    [InlineData("codex", null, "attr-include-worktree")]
    [InlineData("remote", "origin", "url")]
    [InlineData("branch", "fixture-main", "merge")]
    [InlineData("color", "invented", "header")]
    [InlineData("color", "Status", "header")]
    [InlineData("color", "status", "inventedKey")]
    public void Relevance_InventedSectionsAndKeys_AreIrrelevant(string section, string? subsection, string key)
    {
        Assert.Equal(ConfigSetting.Irrelevant, GitScanConfigRelevance.Classify(section, subsection, key));
    }

    [Fact]
    public void TryCompute_HostShapedConfigFiles_StaysInProcessAndMatchesGit()
    {
        using var fixture = new WorktreeTreeDigestFixture(
            systemConfig: """
                [credential]
                    helper = manager
                [credential "https://example.test/org"]
                    useHttpPath = true
                [diff "astextplain"]
                    textconv = astextplain
                [http]
                    sslVerify = true
                [http "https://example.test/"]
                    sslVerify
                [pull]
                    rebase = false
                """,
            globalConfig: """
                [core]
                    editor = "C:\\Program Files\\Editor\\editor.exe" -wait
                [user]
                    name = Digest Fixture
                    email = digest@example.test
                """,
            repositoryConfig: """
                [remote "origin"]
                    url = https://example.test/org/repo.git
                    fetch = +refs/heads/*:refs/remotes/origin/*
                [branch "fixture-main"]
                    remote = origin
                    merge = refs/heads/fixture-main
                """,
            worktreeConfig: """
                [codex]
                    enabled
                    state = ready # This backslash starts no continuation \
                    note = "first line\
                [include] # This is still part of the quoted value"
                """);
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");

        Assert.True(GitRevisionReader.TryConfirmWorkTree(fixture.Repo, fixture.ReadEnvironment));
        Assert.Equal("true", fixture.Git("rev-parse", "--is-inside-work-tree").Trim());
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD^{tree}", out var tree, fixture.ReadEnvironment));
        Assert.Equal(fixture.Git("rev-parse", "HEAD^{tree}").Trim(), tree);
        Assert.True(GitRevisionReader.TryReadCurrentBranch(fixture.Repo, out var branch, fixture.ReadEnvironment));
        Assert.Equal(fixture.Git("branch", "--show-current").Trim(), branch);
        AssertScannerMatchesGit(fixture);
    }

    [Fact]
    public void TryCompute_DisabledWorktreeConfig_IgnoresItsContents()
    {
        using var fixture = new WorktreeTreeDigestFixture(worktreeConfig: "[codex]\nenabled\n");
        // The final repository assignment wins. Git never opens the invalid worktree config.
        File.AppendAllText(Path.Combine(fixture.Repo, ".git", "config"), "\n[extensions]\nworktreeConfig = \"false\"\n");
        File.WriteAllText(Path.Combine(fixture.Repo, ".git", "config.worktree"), "[invalid header\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");

        AssertScannerMatchesGit(fixture);
    }

    [Theory]
    [InlineData("value = bad\\escape", "unsupported config syntax")]
    [InlineData("value = \"unclosed", "unsupported config syntax")]
    [InlineData("bad_key = value", "unsupported config assignment")]
    public void TryScan_IrrelevantAssignmentWithInvalidSyntax_Declines(string assignment, string reason)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        var config = fixture.ReadEnvironment("GIT_CONFIG_GLOBAL")!;
        File.WriteAllText(config, $"[codex]\n{assignment}\n");
        fixture.GitFails("config", "--file", config, "--list");

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment,
            (_, _) => throw new InvalidOperationException("The scan reached HEAD lookup."),
            _ => throw new InvalidOperationException("The scan reached the HEAD listing."), out _, out var deadline));
        Assert.Null(deadline);
        Assert.EndsWith(": " + reason, WorktreeChangeSetScanner.LastDeclineReason);
    }

    [Theory]
    [InlineData("color", "status")]
    [InlineData("status", "color")]
    public void TryScan_InvalidStatusColor_MatchesGitRejection(string section, string subsection)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        var statusArguments = new[] { "status", "--porcelain=v1", "--untracked-files=all" };
        Assert.Empty(fixture.Git(statusArguments));

        var config = fixture.ReadEnvironment("GIT_CONFIG_GLOBAL")!;
        File.WriteAllText(config, $"[{section} \"{subsection}\"]\nheader = nonsense\n");
        fixture.GitFails(statusArguments);

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment,
            (_, _) => throw new InvalidOperationException("The scan reached HEAD lookup."),
            _ => throw new InvalidOperationException("The scan reached the HEAD listing."), out _, out var deadline));
        Assert.Null(deadline);
        Assert.EndsWith($": unmodeled config setting: {section}.header", WorktreeChangeSetScanner.LastDeclineReason);
    }

    [Theory]
    [InlineData("[core]\nexcludesFile = missing\\\n-ignore\n", "unparsable value for core.excludesfile")]
    [InlineData("[includeIf \"gitdir:repo/\"]\npath = missing.gitconfig\n", "unmodeled config section")]
    [InlineData("[status]\nshowUntrackedFiles = no\n", "unmodeled config setting: status.showuntrackedfiles")]
    public void TryCompute_RelevantUnmodeledSetting_ModeledOrDeclinedNamedAndMatchesGit(string config, string reason)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: config);
        File.WriteAllText(Path.Combine(fixture.Repo, "new.txt"), "untracked\n");
        var expected = fixture.OriginalDigest();
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;

        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(before + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.EndsWith(": " + reason, WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Single(fixture.Launches, launch => launch.Arguments[0] == "status");
    }

    [Fact]
    public void TryCompute_IrrelevantKeyWithHasherSubstrings_HasherStaysInProcess()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: """
            [codex]
                attr-include-worktree = "C:\\repo\\worktree"
            """);
        AssertStatusFallbackHasherMatchesGit(fixture);
    }

    [Fact]
    public void TryCompute_QuotedEditorCommand_HasherStaysInProcess()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: """
            [core]
                editor = "C:\\Program Files\\Editor\\editor.exe" -wait
            """);
        AssertStatusFallbackHasherMatchesGit(fixture);
    }

    [Theory]
    [InlineData("[include]\npath = missing.gitconfig\n")]
    [InlineData("[core]\nattributesFile = missing-attributes\n")]
    public void TryCompute_RelevantIncludeOrAttributeSetting_HasherDeclinesAndMatchesGit(string config)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: config);
        ArrangeDirtyStatusFallback(fixture);
        var expected = fixture.OriginalDigest();

        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(new[] { "status", "read-tree", "add", "write-tree" },
            fixture.Launches.Select(launch => launch.Arguments[0]));
    }

    private static void ArrangeDirtyStatusFallback(WorktreeTreeDigestFixture fixture)
    {
        var info = Directory.CreateDirectory(Path.Combine(fixture.Repo, ".git", "info"));
        File.WriteAllText(Path.Combine(info.FullName, "exclude"), "[[:alpha:]].tmp\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");
    }

    private static void AssertStatusFallbackHasherMatchesGit(WorktreeTreeDigestFixture fixture)
    {
        ArrangeDirtyStatusFallback(fixture);
        var expected = fixture.OriginalDigest();

        Assert.Equal(expected, fixture.Compute());
        Assert.Contains("unsupported ignore pattern", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Single(fixture.Launches, launch => launch.Arguments[0] == "status");
        Assert.All(fixture.Launches, launch => Assert.True(launch.Arguments[0] is "status" or "ls-tree"));
    }

    private static void AssertScannerMatchesGit(WorktreeTreeDigestFixture fixture)
    {
        var expected = fixture.OriginalDigest();
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;

        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        Assert.All(fixture.Launches, launch => Assert.Equal("ls-tree", launch.Arguments[0]));
    }
}
