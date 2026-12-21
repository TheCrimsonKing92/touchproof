using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its repository, runner, and commit dates.
public sealed class DispatchWorktreeCommitterSingleLogTests
{
    private static readonly DateTimeOffset Cutoff = new(2025, 3, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BeforeCutoff = Cutoff.AddMinutes(-1);
    private static readonly DateTimeOffset AfterCutoff = Cutoff.AddMinutes(1);

    [Fact]
    public void BlankLinesInPathsOutput_MatchesOriginalPair()
    {
        using var repository = new Repository();
        repository.CommitFile("second.txt");
        repository.CommitFile("first.txt");

        GitCli.GitResult Run(string directory, string[] args)
        {
            var result = GitCli.RunWithRawUtf8Output(directory, args);
            if (args.SequenceEqual(FramedArguments()))
                Assert.Contains("\n\n", result.Output.Replace("\r\n", "\n", StringComparison.Ordinal));
            if (args.SequenceEqual(PathsArguments()))
                result = result with { Output = "\n" + result.Output + "\n\n" };
            return result;
        }

        AssertOneLogMatchesOriginal(repository, 2, ["first.txt", "second.txt"], Run);
    }

    [Fact]
    public void CommitIdShapedPathNames_MatchOriginalPair()
    {
        using var repository = new Repository();
        repository.CommitFile("first.txt");
        var commitId = repository.Head;
        var longId = new string('a', 64);
        repository.StageFile(commitId);
        repository.StageFile(longId);
        repository.Commit(AfterCutoff, "Add id-shaped paths");

        AssertOneLogMatchesOriginal(repository, 2,
            new[] { commitId, longId, "first.txt" }.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [Fact]
    public void CrLfLineEndings_MatchOriginalPair()
    {
        using var repository = new Repository();
        var blob = repository.Git("rev-parse", "HEAD:base.txt").Trim();
        // Disable NTFS path validation for this index-only edit. The path never enters the worktree.
        CheckedOutput(GitCli.RunWithStandardInput(repository.Root, 30_000, $"100644 {blob}\twith\rcr.txt\0",
            "-c", "core.protectNTFS=false", "update-index", "-z", "--index-info"));
        repository.Commit(AfterCutoff, "Add a path containing CR");

        GitCli.GitResult Run(string directory, string[] args)
        {
            var result = GitCli.RunWithRawUtf8Output(directory, args);
            if (args[0] == "log")
            {
                Assert.Contains('\n', result.Output);
                result = result with
                {
                    Output = result.Output.Replace("\r\n", "\n", StringComparison.Ordinal)
                        .Replace("\n", "\r\n", StringComparison.Ordinal)
                };
            }

            return result;
        }

        AssertOneLogMatchesOriginal(repository, 1, ["\"with\\rcr.txt\""], Run);
    }

    [Fact]
    public void NonAsciiPathNames_MatchOriginalPair()
    {
        using var repository = new Repository();
        repository.CommitFile("café.txt");

        AssertOneLogMatchesOriginal(repository, 1, ["\"caf\\303\\251.txt\""]);
    }

    [Fact]
    public void Renames_MatchOriginalPair()
    {
        using var repository = new Repository();
        repository.Git("mv", "base.txt", "renamed.txt");
        repository.Commit(AfterCutoff, "Rename base.txt");
        Assert.StartsWith("R100", repository.Git("log", "-1", "--format=", "--name-status").Trim());

        AssertOneLogMatchesOriginal(repository, 1, ["renamed.txt"]);
    }

    [Fact]
    public void EmptyCommits_MatchOriginalPair()
    {
        using var repository = new Repository();
        repository.Commit(AfterCutoff, "First empty commit", "--allow-empty");
        repository.Commit(AfterCutoff, "Second empty commit", "--allow-empty");

        AssertOneLogMatchesOriginal(repository, 2, []);
    }

    [Fact]
    public void MergeCommits_MatchOriginalPair()
    {
        using var repository = new Repository();
        repository.MergeSideBranch();

        AssertOneLogMatchesOriginal(repository, 1, []);
    }

    [Fact]
    public void CommitExactlyAtCutoff_MatchesOriginalPair()
    {
        using var repository = new Repository();
        repository.StageFile("boundary.txt");
        repository.Commit(Cutoff, "Commit exactly at dispatch");
        Assert.Equal(Cutoff.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            repository.Git("show", "-s", "--format=%ct").Trim());
        repository.CommitFile("later.txt");

        AssertOneLogMatchesOriginal(repository, 2, ["boundary.txt", "later.txt"]);
    }

    [Fact]
    public void HeadMovement_SingleLogMatchesOriginalPairOnStableSnapshot()
    {
        using var repository = new Repository();
        repository.CommitFile("first.txt");
        var initialHead = repository.Head;

        GitCli.GitResult MoveAfterCount(string directory, string[] args)
        {
            var result = GitCli.RunWithRawUtf8Output(directory, args);
            if (args.SequenceEqual(CountArguments()))
                repository.CommitFile("second.txt");
            return result;
        }

        var straddling = InspectOriginalPair(repository, MoveAfterCount);
        var movedHead = repository.Head;
        Assert.NotEqual(initialHead, movedHead);
        Assert.Equal(1, straddling.CommitCount);
        Assert.Equal(["first.txt", "second.txt"], straddling.ChangedPaths);

        AssertOneLogMatchesOriginal(repository, 2, ["first.txt", "second.txt"]);
        Assert.Equal(movedHead, repository.Head);
    }

    [Fact]
    public void TruncatedFrame_FallsBackToOriginalPairResult()
    {
        using var repository = new Repository();
        repository.CommitFile("kept.txt");

        GitCli.GitResult TruncateFrame(string directory, string[] args)
        {
            var result = GitCli.RunWithRawUtf8Output(directory, args);
            if (!args.SequenceEqual(FramedArguments()))
                return result;

            Assert.StartsWith("\0" + repository.Head + "\0", CheckedOutput(result));
            return result with { Output = result.Output[..12] };
        }

        var (inspection, logs) = InspectFramed(repository, TruncateFrame);
        AssertFallbackLogSequence(logs);
        AssertEquivalent(InspectOriginalPair(repository), inspection);
        Assert.Equal(["kept.txt"], inspection.Evidence.ChangedPaths);
    }

    [Theory]
    [InlineData("dispatch-log", false, 17, false)]
    [InlineData("changed-paths", false, 0, true)]
    [InlineData("head", false, 17, false)]
    [InlineData("head", true, 17, false)]
    [InlineData("status", true, 17, false)]
    public void ErrorReceipts_MatchOriginalPairReceipts(string operation, bool framedSucceeds, int exitCode, bool timedOut)
    {
        using var repository = new Repository();
        repository.CommitFile("changed.txt");

        GitCli.GitResult Run(string directory, string[] args)
        {
            if (args.SequenceEqual(FramedArguments()) && !framedSucceeds)
                return new GitCli.GitResult(23, "", "framed diagnostic");

            var invokedOperation = args[0] switch
            {
                "rev-parse" => "head",
                "status" => "status",
                "log" when args.SequenceEqual(CountArguments()) => "dispatch-log",
                "log" when args.SequenceEqual(PathsArguments()) => "changed-paths",
                _ => ""
            };
            // A later failure must lose to an earlier one in the original sequence.
            if (invokedOperation == operation)
                return new GitCli.GitResult(exitCode, "partial", " first\r\n  line ", DrainTimedOut: timedOut);
            if (invokedOperation == "changed-paths")
                return new GitCli.GitResult(19, "", "later diagnostic");

            return GitCli.RunWithRawUtf8Output(directory, args);
        }

        var (inspection, logs) = InspectFramed(repository, Run);
        if (framedSucceeds)
            Assert.Equal(FramedArguments(), Assert.Single(logs));
        else
            AssertFallbackLogSequence(logs);
        AssertEquivalent(InspectOriginalPair(repository, Run), inspection);
        Assert.Equal("git-inspection-failed", inspection.UnavailableReason);
        Assert.Equal($"operation={operation}; exit_code={exitCode}; drain_timed_out={(timedOut ? "true" : "false")}; detail=first line",
            inspection.GitReceipt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SuccessfulInspection_IssuesExactlyOneLog(bool hasCommits)
    {
        using var repository = new Repository();
        if (hasCommits)
            repository.CommitFile("changed.txt");

        AssertOneLogMatchesOriginal(repository, hasCommits ? 1 : 0, hasCommits ? ["changed.txt"] : []);
    }

    [Theory]
    [InlineData("non-zero exit")]
    [InlineData("drain timeout")]
    [InlineData("process did not start")]
    [InlineData("non-hex id")]
    [InlineData("short id")]
    [InlineData("text before frame")]
    [InlineData("extra NUL")]
    public void FallbackCases_IssueOriginalPairAfterFramedAttempt(string failure)
    {
        using var repository = new Repository();
        repository.CommitFile("changed.txt");
        var validFrame = $"\0{repository.Head}\0\n\nchanged.txt\n";
        var attempted = failure switch
        {
            "non-zero exit" => new GitCli.GitResult(2, validFrame, "failed"),
            "drain timeout" => new GitCli.GitResult(0, validFrame, "", DrainTimedOut: true),
            "process did not start" => new GitCli.GitResult(0, "", "", ProcessStarted: false),
            "non-hex id" => new GitCli.GitResult(0, $"\0{new string('g', 40)}\0\n", ""),
            "short id" => new GitCli.GitResult(0, "\0abcd\0\n", ""),
            "text before frame" => new GitCli.GitResult(0, "stray text\n" + validFrame, ""),
            "extra NUL" => new GitCli.GitResult(0, validFrame + "\0", ""),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        };

        var (inspection, logs) = InspectFramed(repository, (directory, args) =>
            args.SequenceEqual(FramedArguments()) ? attempted : GitCli.RunWithRawUtf8Output(directory, args));
        AssertFallbackLogSequence(logs);
        AssertEquivalent(InspectOriginalPair(repository), inspection);
        Assert.Equal(["changed.txt"], inspection.Evidence.ChangedPaths);
    }

    [Fact]
    public void EmptyFramedPaths_UseIntegrationMergeChangedPaths()
    {
        using var repository = new Repository();
        var (originalHead, sideHead) = repository.MergeSideBranch();
        AssertOneLogMatchesOriginal(repository, 1, []);

        var task = new TaskSpec(TaskId.New(), "Integrate side branch", AgentRole.Developer);
        ConductorConflictIntegrationMarker.Write(task, repository.Root, originalHead, sideHead);

        var integrationPaths = IntegrationMergeChangedPaths.Read(repository.Root, GitCli.RunWithRawUtf8Output);
        Assert.NotNull(integrationPaths);
        Assert.Equal(["side.txt"], integrationPaths);
        AssertOneLogMatchesOriginal(repository, 1, integrationPaths.ToArray());
    }

    private static string[] FramedArguments() => ["log", "--name-only", "--format=%x00%H%x00", $"--since={Cutoff:O}"];

    private static string[] CountArguments() => ["log", "--format=%H", $"--since={Cutoff:O}"];

    private static string[] PathsArguments() => ["log", "--name-only", "--format=", $"--since={Cutoff:O}"];

    private static void AssertOneLogMatchesOriginal(Repository repository, int count, string[] paths,
        Func<string, string[], GitCli.GitResult>? runGit = null)
    {
        var (inspection, logs) = InspectFramed(repository, runGit);
        Assert.Equal(FramedArguments(), Assert.Single(logs));
        AssertEquivalent(InspectOriginalPair(repository, runGit), inspection);
        Assert.True(inspection.IsAvailable, inspection.GitReceipt);
        Assert.Equal(count, inspection.Evidence.CommitsAfterDispatch);
        Assert.Equal(paths, inspection.Evidence.ChangedPaths);
    }

    private static void AssertFallbackLogSequence(List<string[]> logs)
    {
        Assert.Collection(logs,
            args => Assert.Equal(FramedArguments(), args),
            args => Assert.Equal(CountArguments(), args),
            args => Assert.Equal(PathsArguments(), args));
    }

    private static (GoalWorktreeInspectionResult Inspection, List<string[]> Logs) InspectFramed(
        Repository repository, Func<string, string[], GitCli.GitResult>? runGit = null)
    {
        runGit ??= GitCli.RunWithRawUtf8Output;
        var logs = new List<string[]>();
        var committer = new DispatchWorktreeCommitter(runGit: (directory, args) =>
        {
            if (args[0] == "log")
                logs.Add(args);
            return runGit(directory, args);
        }, fileExists: path => File.Exists(path) || Directory.Exists(path), framedDispatchLog: true);

        return (committer.InspectGoalWorktree(repository.Root, GoalId.New(), Cutoff, expectedBranch: "goal"), logs);
    }

    private static void AssertEquivalent(OriginalInspection expected, GoalWorktreeInspectionResult actual)
    {
        Assert.Equal(expected.UnavailableReason is null, actual.IsAvailable);
        Assert.Equal(expected.UnavailableReason, actual.UnavailableReason);
        Assert.Equal(expected.CommitCount, actual.Evidence.CommitsAfterDispatch);
        Assert.Equal(expected.ChangedPaths, actual.Evidence.ChangedPaths);
        Assert.Equal(expected.GitReceipt, actual.GitReceipt);
    }

    private static OriginalInspection InspectOriginalPair(Repository repository,
        Func<string, string[], GitCli.GitResult>? runGit = null)
    {
        runGit ??= GitCli.RunWithRawUtf8Output;
        var directory = repository.Root;
        var head = runGit(directory, ["rev-parse", "HEAD"]);
        var status = runGit(directory, ["status", "--short", "--untracked-files=all"]);
        var dispatch = runGit(directory, CountArguments());
        var changedPaths = runGit(directory, PathsArguments());

        foreach (var (operation, result) in new[] { ("head", head), ("status", status), ("dispatch-log", dispatch), ("changed-paths", changedPaths) })
        {
            if (result.Succeeded && !result.DrainTimedOut)
                continue;

            var detailOutput = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
            var detail = DispatchWorktreeCommitter.NormalizeDiagnosticText(detailOutput);
            return new OriginalInspection(0, [], "git-inspection-failed",
                $"operation={operation}; exit_code={result.ExitCode}; drain_timed_out={result.DrainTimedOut.ToString().ToLowerInvariant()}; " +
                $"detail={detail[..Math.Min(detail.Length, 256)]}");
        }

        var count = dispatch.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
        var paths = changedPaths.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (count > 0 && paths.Length == 0 && IntegrationMergeChangedPaths.Read(directory, runGit) is { } integrationPaths)
            paths = [.. integrationPaths];
        return new OriginalInspection(count, paths, null, "git-inspection-succeeded");
    }

    private sealed record OriginalInspection(int CommitCount, string[] ChangedPaths, string? UnavailableReason, string GitReceipt);

    private static string CheckedOutput(GitCli.GitResult result)
    {
        Assert.True(result.Succeeded && result.ProcessStarted && !result.DrainTimedOut,
            $"Git exited {result.ExitCode} (drain timeout: {result.DrainTimedOut}): {result.Error}");
        return result.Output;
    }

    private sealed class Repository : IDisposable
    {
        internal Repository()
        {
            Directory.CreateDirectory(Root);
            try
            {
                Git("init", "--initial-branch=goal", "--object-format=sha1");
                File.AppendAllText(Path.Combine(Root, ".git", "config"), """

                    [user]
                        name = Framed log fixture
                        email = framed-log@test.invalid
                    [core]
                        autocrlf = false
                        quotepath = true
                    [commit]
                        gpgSign = false
                    [log]
                        showSignature = false
                    [diff]
                        renames = true

                    """);
                StageFile("base.txt");
                Commit(BeforeCutoff.AddMinutes(-1), "Base");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "mcg-framed-log-" + Guid.NewGuid().ToString("N"));

        internal string Head => Git("rev-parse", "HEAD").Trim();

        internal string Git(params string[] args) => CheckedOutput(GitCli.RunWithRawUtf8Output(Root, args));

        internal void StageFile(string path)
        {
            File.WriteAllText(Path.Combine(Root, path), path + "\n");
            Git("add", "--", path);
        }

        internal void CommitFile(string path)
        {
            StageFile(path);
            Commit(AfterCutoff, $"Add {path}");
        }

        internal void Commit(DateTimeOffset date, string message, params string[] extraArgs) =>
            DatedGit(date, ["commit", "-m", message, .. extraArgs]);

        internal (string OriginalHead, string SideHead) MergeSideBranch()
        {
            Git("switch", "-c", "side");
            StageFile("side.txt");
            Commit(BeforeCutoff, "Side change before dispatch");
            var sideHead = Head;
            Git("switch", "goal");
            var originalHead = Head;
            DatedGit(AfterCutoff, ["merge", "--no-ff", "--no-edit", "side"]);
            Assert.Equal($"{originalHead} {sideHead}", Git("show", "-s", "--format=%P").Trim());
            return (originalHead, sideHead);
        }

        private void DatedGit(DateTimeOffset date, string[] args) =>
            CheckedOutput(GitCli.RunWithEnvironment(Root, new Dictionary<string, string>
            {
                ["GIT_AUTHOR_DATE"] = date.ToString("O"),
                ["GIT_COMMITTER_DATE"] = date.ToString("O")
            }, args));

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Root, recursive: true);
        }
    }
}
