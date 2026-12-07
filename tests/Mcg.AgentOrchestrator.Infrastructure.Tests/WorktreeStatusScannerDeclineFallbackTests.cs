using Mcg.AgentOrchestrator.Infrastructure;
using Site = WorktreeStatusScannerParityTests.Site;
using Scenario = WorktreeStatusScannerParityTests.Scenario;

// Each row owns its repository and observes launches on its own thread.
public sealed class WorktreeStatusScannerDeclineFallbackTests
{
    public static TheoryData<Site> Cases()
    {
        var rows = new TheoryData<Site>();
        foreach (var site in Enum.GetValues<Site>()) rows.Add(site);
        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ForcedDecline_UsesOriginalStatusResult(Site site) =>
        WorktreeStatusScannerParityTests.Verify(site, Scenario.Modified, force: true);

    [Theory]
    [InlineData('\u007f', true, @"\177")]
    [InlineData('\u007f', false, @"\177")]
    [InlineData('\u0001', true, @"\001")]
    [InlineData('\u0001', false, @"\001")]
    public void ControlCharacterPath_DeclinesAndUsesQuotedGitStatus(char control, bool tracked, string escape)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "Requires a scanner-supported OS.");
        Assert.SkipWhen(Path.GetInvalidFileNameChars().Contains(control),
            $"This platform disallows U+{(int)control:X4} in filenames.");

        using var fixture = new WorktreeTreeDigestFixture();
        var name = $"control{control}.txt";
        var path = Path.Combine(fixture.Repo, name);
        File.WriteAllText(path, "initial\n");
        if (tracked)
        {
            fixture.Git("add", "--", name);
            fixture.Git("commit", "-m", "track control-character path");
            File.WriteAllText(path, "modified content\n");
        }

        string[] arguments = ["status", "--short"];
        var expected = fixture.Git(arguments);
        var statusPrefix = tracked ? " M" : "??";
        Assert.Equal($"{statusPrefix} \"control{escape}.txt\"\n", expected);

        var launches = new List<string[]>();
        var previous = GitCli.StartedInfoObserver;
        GitCli.StartedInfoObserver = start =>
        {
            previous?.Invoke(start);
            var command = start.ArgumentList.Skip(GitCli.HardeningArguments.Count).ToArray();
            if (command is ["status", ..]) launches.Add(command);
        };
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;
        try
        {
            Assert.True(WorkerGitContext.TryRunGit(fixture.Repo, arguments, out var actual,
                requireComplete: true, scanStatus: true));
            Assert.Equal(expected, actual);
        }
        finally
        {
            GitCli.StartedInfoObserver = previous;
        }

        var reason = tracked ? "unsupported tracked path" : "control character in a worktree path";
        Assert.Equal(before + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.EndsWith($": {reason}", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(arguments, Assert.Single(launches));
    }
}
