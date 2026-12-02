using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class WorktreeChangeSetConfigKeyParityTests
{
    [Theory]
    [InlineData("""editor = C:\\Windows\\notepad.exe""")]
    [InlineData("""editor = "C:\\Program Files\\Notepad++\\notepad++.exe" -multiInst -nosession""")]
    [InlineData("""pager = C:\\Tools\\pager.exe""")]
    [InlineData("""sshCommand = "C:\\Program Files\\ssh.exe" -v""")]
    public void TryCompute_GlobalBackslashedEditor_StaysInProcessAndMatchesGit(string assignment)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: $"[core]\n{assignment}\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");
        var expected = fixture.OriginalDigest();
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;

        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        Assert.All(fixture.Launches, launch => Assert.Equal("ls-tree", launch.Arguments[0]));
    }

    [Fact]
    public void TryCompute_GlobalBackslashedExcludesFile_DeclinesNamedAndMatchesGit()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        // Windows paths already contain backslashes. Use one in the filename on Linux.
        var ignorePath = Path.Combine(fixture.Root, OperatingSystem.IsWindows() ? "global ignore" : @"global\ignore");
        File.WriteAllText(ignorePath, "ignore-me.txt\n");
        var escapedPath = ignorePath.Replace(@"\", @"\\").Replace("\"", "\\\"");
        File.WriteAllText(fixture.ReadEnvironment("GIT_CONFIG_GLOBAL")!, $"[core]\nexcludesFile = \"{escapedPath}\"\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "ignore-me.txt"), "untracked and excluded\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");

        Assert.Equal("ignore-me.txt", fixture.Git("check-ignore", "ignore-me.txt").Trim());
        AssertFallbackMatchesGit(fixture, "unmodeled core setting");
    }

    [Theory]
    [InlineData("[include]", """path = missing\\other.gitconfig""", "unmodeled config section")]
    [InlineData("[includeIf \"gitdir:repo/\"]", """path = missing\\other.gitconfig""", "unmodeled config section")]
    [InlineData("[core]", """attributesFile = missing\\attributes""", "unmodeled core setting")]
    public void TryCompute_BackslashedScanRelevantValue_StillDeclinesWithNamedReason(
        string section, string assignment, string reason)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: $"{section}\n{assignment}\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");

        AssertFallbackMatchesGit(fixture, reason);
    }

    [Fact]
    public void TryCompute_GlobalEditorContinuation_DeclinesBeforeFollowingAssignment()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "[core]\neditor = \\\nfilemode = true\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");

        AssertFallbackMatchesGit(fixture, "unsupported config syntax");
    }

    [Theory]
    [InlineData("  \"a#b; c\"\\t\\n\\b \t # trailing", "a#b; c\t\n\b")]
    [InlineData("  one\t two   ; trailing", "one\t two")]
    [InlineData(" \"a\\\\b\\\"c \"", "a\\b\"c ")]
    [InlineData("bad\\q", null)]
    [InlineData("\"unclosed", null)]
    [InlineData("continued\\", null)]
    public void TryParse_GitQuotingAndEscapes_DecodesOrRejects(string input, string? expected)
    {
        var parsed = GitConfigValueParser.TryParse(input, out var decoded);

        Assert.Equal(expected is not null, parsed);
        if (parsed) Assert.Equal(expected, decoded);
    }

    private static void AssertFallbackMatchesGit(WorktreeTreeDigestFixture fixture, string reason)
    {
        var expected = fixture.OriginalDigest();
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;

        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(before + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        var decline = WorktreeChangeSetScanner.LastDeclineReason;
        Assert.NotNull(decline);
        Assert.Matches($@"^WorktreeChangeSetScanner\.cs:[1-9][0-9]*: {Regex.Escape(reason)}\z", decline);
        Assert.Single(fixture.Launches, launch => launch.Arguments[0] == "status");
    }
}
