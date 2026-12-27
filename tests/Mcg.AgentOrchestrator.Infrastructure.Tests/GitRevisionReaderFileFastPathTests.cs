using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = GitRefFileResolverParityTests.Fixture;

// Parallel-safe: fixture-owned repositories/readers and flow-scoped census windows.
public sealed class GitRevisionReaderFileFastPathTests
{
    [Theory]
    [InlineData("HEAD")]
    [InlineData("refs/heads/fixture-main")]
    [InlineData("fixture-main")]
    [InlineData("HEAD^{commit}")]
    [InlineData("HEAD^{tree}")]
    [InlineData("fixture-main^{commit}")]
    [InlineData("refs/heads/fixture-main^{tree}")]
    public void ColdRef_WithRemoteAndUpstream_ResolvesWithoutGitLaunch(string revision)
    {
        using var fixture = new Fixture();
        using var reader = new GitRevisionReader(admissionReads: 0);
        fixture.Git("remote", "add", "origin", "https://example.test/repo.git");
        fixture.Git("config", "branch.fixture-main.remote", "origin");
        fixture.Git("config", "branch.fixture-main.merge", "refs/heads/fixture-main");
        fixture.Git("config", "user.name", "Reader");
        fixture.Git("config", "user.email", "reader@example.test");
        var expected = GitCli.RunDirect(fixture.Repo, "rev-parse", "--verify", revision);
        Assert.True(expected.Succeeded, expected.Error);
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, revision, out var fileValue));
        Assert.Equal(expected.Output.Trim(), fileValue);
        AssertResolutionAndCommands(reader, fixture.Repo, revision, expected.Output.Trim());
        Assert.Null(reader.GetReader(fixture.Repo));
    }

    [Theory]
    [InlineData("""[remote "a\"b#;c"]""", """remote.a"b#;c.url""")]
    [InlineData("""[remote "a\\b"]""", """remote.a\b.url""")]
    [InlineData("""[remote "a\qb"]""", "remote.aqb.url")]
    public void ColdRef_WithEscapedSubsection_MatchesGit(string header, string key)
    {
        using var fixture = new Fixture();
        const string url = "https://example.test/repo.git#fragment";
        File.AppendAllText(Path.Combine(fixture.Repo, ".git", "config"), $"\n{header} # note\n\turl = \"{url}\"\n");
        var readConfig = GitCli.Run(fixture.Repo, "config", "--local", "--get", key);
        Assert.True(readConfig.Succeeded, readConfig.Error);
        Assert.Equal(url, readConfig.Output.Trim());

        var expected = GitCli.RunDirect(fixture.Repo, "rev-parse", "--verify", "HEAD");
        Assert.True(expected.Succeeded, expected.Error);
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out var actual));
        Assert.Equal(expected.Output.Trim(), actual);
    }

    [Theory]
    [InlineData("[includeIf \"gitdir:elsewhere/\"]\npath = other.conf")]
    [InlineData("[extensions]\nobjectFormat = sha256")]
    [InlineData("[core]\nworktree = elsewhere")]
    [InlineData("[core]\nfilemode = fa\\\nlse")]
    [InlineData("[remote \"origin\" ]\nurl = https://example.test/repo.git")]
    [InlineData("[remote \"origin\"]\nurl = \"unterminated")]
    [InlineData("[remote \"origin\"]\npromisor = true")]
    [InlineData("[remote \"origin\"]\npartialclonefilter = blob:none")]
    [InlineData("[user]\nuseConfigOnly = nonsense")]
    [InlineData("[user]\nname")]
    [InlineData("[user]\nemail")]
    [InlineData("[branch]\nautoSetupMerge = nonsense")]
    [InlineData("[branch]\nautoSetupRebase = nonsense")]
    [InlineData("[branch]\nsort")]
    public void ColdRef_WithUnsupportedConfiguration_DeclinesInProcessResolution(string config)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Repo, ".git", "config");
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out _));
        File.AppendAllText(path, $"\n{config}\n");

        Assert.False(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out var actual));
        Assert.Empty(actual);
    }

    [Fact]
    public void ColdRef_WithQuotedFileMode_ResolvesLikeGit()
    {
        using var fixture = new Fixture();
        File.AppendAllText(Path.Combine(fixture.Repo, ".git", "config"), "\n[core]\nfilemode = \"false\"\n");

        var expected = GitCli.RunDirect(fixture.Repo, "rev-parse", "--verify", "HEAD");
        Assert.True(expected.Succeeded, expected.Error);
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out var actual));
        Assert.Equal(expected.Output.Trim(), actual);
    }

    [Fact]
    public void ShowCurrentBranch_WithValuelessSort_DeclinesLikeGit()
    {
        using var fixture = new Fixture();
        string[] arguments = ["branch", "--show-current"];
        var config = Path.Combine(fixture.Repo, ".git", "config");
        File.AppendAllText(config, "\n[branch]\n\tsort = refname\n");
        Assert.True(GitMetadataLookup.TryAnswer(fixture.Repo, arguments, static _ => null, out var branch));
        Assert.Equal("fixture-main", branch.TrimEnd());

        File.AppendAllText(config, "\n[branch]\n\tsort\n");
        var native = GitCli.RunDirect(fixture.Repo, arguments);
        Assert.False(native.Succeeded);
        Assert.Contains("branch.sort", native.Error);
        Assert.False(GitMetadataLookup.TryAnswer(fixture.Repo, arguments, static _ => null, out var actual));
        Assert.Empty(actual);
    }

    [Theory]
    [InlineData("caf\u00e9")]
    [InlineData("refs/heads/caf\u00e9")]
    public void ColdRef_WithNonAsciiName_LeavesResolutionToGit(string revision)
    {
        using var fixture = new Fixture();
        fixture.Git("branch", "caf\u00e9");
        fixture.Git("pack-refs", "--all");
        var expected = fixture.Oracle("HEAD");
        Assert.Equal(expected, fixture.Oracle(revision));
        Assert.True(GitRefFileResolver.TryResolve(fixture.Repo, "HEAD", out var asciiHead));
        Assert.Equal(expected, asciiHead);
        Assert.True(GitRefFileResolver.TryResolveFullReference(fixture.Repo, "HEAD", out var fullHead, static _ => null));
        Assert.Equal(expected, fullHead);

        Assert.False(GitRefFileResolver.TryResolve(fixture.Repo, revision, out var actual));
        Assert.Empty(actual);
        Assert.False(GitRefFileResolver.TryResolveFullReference(fixture.Repo, revision, out actual, static _ => null));
        Assert.Empty(actual);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingBranch_ConfirmsAbsenceLikeGit(bool withIrrelevantConfig)
    {
        using var fixture = new Fixture();
        using var reader = new GitRevisionReader(admissionReads: 0);
        if (withIrrelevantConfig)
            File.AppendAllText(Path.Combine(fixture.Repo, ".git", "config"), "\n[reader-unsupported]\nvalue = true\n");

        const string revision = "refs/heads/absent";
        var oracle = GitCli.RunDirect(fixture.Repo, "rev-parse", "--verify", "--quiet", revision);
        Assert.True(oracle.ProcessStarted);
        Assert.Equal(1, oracle.ExitCode);
        Assert.Equal(!oracle.Succeeded, GitRevisionReader.TryConfirmBranchAbsent(fixture.Repo, "absent"));
        AssertResolutionAndCommands(reader, fixture.Repo, revision, null, "cat-file");
        Assert.NotNull(reader.GetReader(fixture.Repo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObjectExpressions_KeepBatchAndAbbreviationConfirmation(bool abbreviated)
    {
        using var fixture = new Fixture();
        using var reader = new GitRevisionReader(admissionReads: 0);
        var head = fixture.Oracle("HEAD");
        var revision = abbreviated ? head[..12] : head + "~0^{tree}";
        var expected = fixture.Oracle(revision);
        Assert.False(GitRefFileResolver.TryResolve(fixture.Repo, revision, out _));
        AssertResolutionAndCommands(reader, fixture.Repo, revision, expected,
            abbreviated ? ["cat-file", "rev-parse"] : ["cat-file"]);
        Assert.NotNull(reader.GetReader(fixture.Repo));
    }

    [Fact]
    public void BranchCreatedAfterReaderStart_UsesFreshFileEvidence()
    {
        using var fixture = new Fixture();
        using var reader = new GitRevisionReader(admissionReads: 0);
        Assert.True(reader.TryResolve(fixture.Repo, "HEAD~0", out _));
        var process = Assert.IsType<GitRevisionReader.ReaderProcess>(reader.GetReader(fixture.Repo));
        fixture.Git("branch", "late");
        var expected = fixture.Oracle("refs/heads/late");
        AssertResolutionAndCommands(reader, fixture.Repo, "refs/heads/late", expected);
        Assert.Same(process, reader.GetReader(fixture.Repo));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("linked")]
    [InlineData("separate")]
    [InlineData("sha256")]
    public void LooseCommitExpressions_MatchGitWithoutAdmittingReader(string layout)
    {
        using var fixture = new Fixture(sha256: layout == "sha256");
        using var reader = new GitRevisionReader();
        var directory = fixture.Repo;
        if (layout == "linked")
        {
            directory = Path.Combine(fixture.Root, "linked");
            fixture.Git("worktree", "add", "-b", "linked", directory);
        }
        else if (layout == "separate")
            fixture.Git("init", "--separate-git-dir=" + Path.Combine(fixture.Root, "metadata"));
        var head = GitCli.RunDirect(directory, "rev-parse", "HEAD").Output.Trim();
        foreach (var revision in new[] { "HEAD^{commit}", "HEAD^{tree}", "fixture-main^{commit}",
            head, head + "^{commit}", head + "^{tree}",
            GitCli.RunDirect(directory, "rev-parse", "HEAD^{tree}").Output.Trim(),
            GitCli.RunDirect(directory, "rev-parse", "HEAD^{tree}").Output.Trim() + "^{tree}" })
        {
            var expected = GitCli.RunDirect(directory, "rev-parse", "--verify", revision);
            Assert.True(expected.Succeeded, expected.Error);
            AssertResolutionAndCommands(reader, directory, revision, expected.Output.Trim());
            Assert.Null(reader.GetReader(directory));
        }
    }

    private static void AssertResolutionAndCommands(GitRevisionReader reader, string directory, string revision,
        string? expected, params string[] commands)
    {
        // The scoped census can observe launches even when another census already owns the hook.
        var ((found, objectId), launches) = FixtureGitLaunchBudget.Measure(revision,
            () => (reader.TryResolve(directory, revision, out var actual), actual));

        Assert.Equal(expected is not null, found);
        Assert.Equal(expected ?? string.Empty, objectId);
        Assert.Equal(commands.Length, launches.Total);
        var expectedCommands = commands.GroupBy(command => command)
            .Select(group => KeyValuePair.Create(group.Key, group.LongCount()));
        var actualCommands = launches.Git.Subcommands
            .Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Launches));
        Assert.Equal(expectedCommands.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            actualCommands.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }
}
