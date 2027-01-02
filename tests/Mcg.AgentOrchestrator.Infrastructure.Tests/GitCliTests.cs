using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawning")]
public sealed class GitCliTests
{
    [Xunit.Fact(DisplayName = "GitCli_Run_succeeds_for_valid_git_command")]
    public void GitCliRunSucceedsForValidGitCommand()
    {
        var repo = CreateSeededRepository();
        try
        {
            var result = GitCli.Run(repo, "rev-parse", "HEAD");

            Assert.True(result.Succeeded);
            Assert.True(result.ProcessStarted);
            Assert.Equal(0, result.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(result.Output));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_Run_returns_nonzero_exit_code_for_failing_command")]
    public void GitCliRunReturnsNonzeroExitCodeForFailingCommand()
    {
        var repo = CreateSeededRepository();
        try
        {
            var result = GitCli.Run(repo, "rev-parse", "--verify", "refs/heads/branch-that-does-not-exist");

            Assert.False(result.Succeeded);
            Assert.True(result.ProcessStarted);
            Assert.True(result.ExitCode != 0);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Theory(DisplayName = "GitCli_InspectAheadBehind_returns_typed_divergence_counts")]
    [Xunit.InlineData("main")]
    [Xunit.InlineData("master")]
    public void GitCliInspectAheadBehindReturnsTypedDivergenceCounts(string integrationBranch)
    {
        var repo = CreateSeededRepository();
        try
        {
            RunGit(repo, "branch", "-M", integrationBranch);
            if (integrationBranch == "master")
                Assert.False(GitCli.Run(repo, "rev-parse", "--verify", "refs/heads/main").Succeeded);
            RunGit(repo, "checkout", "-b", "feature");
            File.WriteAllText(Path.Combine(repo, "feature.txt"), "feature");
            RunGit(repo, "add", "-A");
            RunGit(repo, "commit", "-m", "Feature");
            RunGit(repo, "checkout", integrationBranch);
            File.WriteAllText(Path.Combine(repo, "main.txt"), "main");
            RunGit(repo, "add", "-A");
            RunGit(repo, "commit", "-m", "Main");
            RunGit(repo, "checkout", "feature");

            var result = GitCli.InspectAheadBehind(repo, integrationBranch);

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(1, result.Ahead);
            Assert.Equal(1, result.Behind);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_InspectAheadBehind_rejects_malformed_output")]
    public void GitCliInspectAheadBehindRejectsMalformedOutput()
    {
        var result = GitCli.InspectAheadBehind(new GitCli.GitResult(0, "not-counts", string.Empty));

        Assert.False(result.Succeeded);
        Assert.Null(result.Ahead);
        Assert.Null(result.Behind);
        Assert.Contains("malformed", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "GitCli_InspectAheadBehind_preserves_command_failure")]
    public void GitCliInspectAheadBehindPreservesCommandFailure()
    {
        var result = GitCli.InspectAheadBehind(new GitCli.GitResult(128, string.Empty, "repository unreadable"));

        Assert.False(result.Succeeded);
        Assert.Null(result.Ahead);
        Assert.Null(result.Behind);
        Assert.Contains("repository unreadable", result.Error, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "GitCli_Run_captures_stdout_output")]
    public void GitCliRunCapturesStdoutOutput()
    {
        var repo = CreateSeededRepository();
        try
        {
            var result = GitCli.Run(repo, "log", "--oneline", "-1");

            Assert.True(result.Succeeded);
            Assert.True(result.Output.Contains("Seed", StringComparison.Ordinal));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_Run_with_explicit_timeout_succeeds_for_fast_command")]
    public void GitCliRunWithExplicitTimeoutSucceedsForFastCommand()
    {
        var repo = CreateSeededRepository();
        try
        {
            var result = GitCli.Run(repo, 5_000, "rev-parse", "HEAD");

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.ExitCode);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_returns_false_for_clean_worktree")]
    public void GitCliIsWorktreeDirtyReturnsFalseForCleanWorktree()
    {
        var repo = CreateSeededRepository();
        try
        {
            Assert.False(GitCli.IsWorktreeDirty(repo));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_returns_true_when_untracked_file_present")]
    public void GitCliIsWorktreeDirtyReturnsTrueWhenUntrackedFilePresent()
    {
        var repo = CreateSeededRepository();
        try
        {
            File.WriteAllText(Path.Combine(repo, "untracked.txt"), "new content");

            Assert.True(GitCli.IsWorktreeDirty(repo));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_ignores_orchestrator_owned_context_artifacts")]
    public void GitCliIsWorktreeDirtyIgnoresOrchestratorOwnedContextArtifacts()
    {
        var repo = CreateSeededRepository();
        try
        {
            File.WriteAllText(Path.Combine(repo, ".orchestrator-handoff.md"), "durable handoff");
            var contextDirectory = Path.Combine(repo, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            File.WriteAllText(Path.Combine(contextDirectory, "planner-plan.md"), "durable plan");

            Assert.False(GitCli.IsWorktreeDirty(repo));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_ignores_exact_legacy_PowerShell_module_cache")]
    public void GitCliIsWorktreeDirtyIgnoresExactLegacyPowerShellModuleCache()
    {
        var repo = CreateSeededRepository();
        try
        {
            var cachePath = Path.Combine(repo, "Microsoft", "Windows", "PowerShell", "ModuleAnalysisCache");
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.WriteAllText(cachePath, "cache");

            var inspection = GitCli.InspectWorktreeStatus(repo);

            Assert.True(inspection.Succeeded);
            Assert.False(inspection.IsDirty);
            Assert.Empty(inspection.CommitWorthyPaths);
            Assert.False(GitCli.IsWorktreeDirty(repo));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_ignores_pwsh7_hashed_module_caches_only")]
    public void GitCliIsWorktreeDirtyIgnoresPwsh7HashedModuleCachesOnly()
    {
        var repo = CreateSeededRepository();
        try
        {
            var cacheDirectory = Path.Combine(repo, "Microsoft", "PowerShell");
            Directory.CreateDirectory(cacheDirectory);
            foreach (var cacheKey in new[] { "0AC089E4", "25C2BDE3", "3E0AA4F8", "5FCCE3F0", "903B99E5" })
            {
                File.WriteAllText(Path.Combine(cacheDirectory, $"ModuleAnalysisCache-{cacheKey}"), "cache");
            }

            var cacheOnly = GitCli.InspectWorktreeStatus(repo);

            Assert.True(cacheOnly.Succeeded);
            Assert.False(cacheOnly.IsDirty);
            File.WriteAllText(Path.Combine(cacheDirectory, "ModuleAnalysisCache-source"), "real work");

            var withLookalike = GitCli.InspectWorktreeStatus(repo);

            Assert.True(withLookalike.IsDirty);
            Assert.Equal(["Microsoft/PowerShell/ModuleAnalysisCache-source"], withLookalike.CommitWorthyPaths);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_does_not_hide_PowerShell_cache_siblings")]
    public void GitCliIsWorktreeDirtyDoesNotHidePowerShellCacheSiblings()
    {
        var repo = CreateSeededRepository();
        try
        {
            var siblingPath = Path.Combine(repo, "Microsoft", "Windows", "PowerShell", "ModuleAnalysisCache.source");
            Directory.CreateDirectory(Path.GetDirectoryName(siblingPath)!);
            File.WriteAllText(siblingPath, "source");

            var inspection = GitCli.InspectWorktreeStatus(repo);

            Assert.True(inspection.Succeeded);
            Assert.True(inspection.IsDirty);
            Assert.Equal(["Microsoft/Windows/PowerShell/ModuleAnalysisCache.source"], inspection.CommitWorthyPaths);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_returns_true_when_staged_change_present")]
    public void GitCliIsWorktreeDirtyReturnsTrueWhenStagedChangePresent()
    {
        var repo = CreateSeededRepository();
        try
        {
            File.WriteAllText(Path.Combine(repo, "seed.txt"), "modified content");
            RunGit(repo, "add", "-A");

            Assert.True(GitCli.IsWorktreeDirty(repo));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_IsWorktreeDirty_returns_false_after_changes_are_committed")]
    public void GitCliIsWorktreeDirtyReturnsFalseAfterChangesAreCommitted()
    {
        var repo = CreateSeededRepository();
        try
        {
            File.WriteAllText(Path.Combine(repo, "new.txt"), "content");
            RunGit(repo, "add", "-A");
            RunGit(repo, "commit", "-m", "Add new.txt");

            Assert.False(GitCli.IsWorktreeDirty(repo));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "GitCli_Run_returns_sentinel_result_for_nonexistent_working_directory")]
    public void GitCliRunReturnsSentinelResultForNonexistentWorkingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n"));

        var result = GitCli.Run(path, "status");

        Assert.False(result.Succeeded);
        Assert.True(result.ExitCode != 0);
    }

    [Xunit.Fact]
    public void Run_NonexistentExecutable_ReportsNotStarted()
    {
        var executable = Path.Combine(Path.GetTempPath(), $"missing-git-{Guid.NewGuid():N}.exe");

        var result = GitCli.RunExecutable(
            executable,
            Path.GetTempPath(),
            5_000,
            "status");

        Assert.False(result.Succeeded);
        Assert.False(result.ProcessStarted);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Xunit.Theory]
    [Xunit.InlineData(nameof(GitCli.Run))]
    [Xunit.InlineData(nameof(GitCli.RunWithUtf8Output))]
    [Xunit.InlineData(nameof(GitCli.RunWithRawUtf8Output))]
    [Xunit.InlineData(nameof(GitCli.RunDirect))]
    [Xunit.InlineData(nameof(GitCli.RunForRepository))]
    [Xunit.InlineData(nameof(GitCli.RunWithEnvironment))]
    [Xunit.InlineData(nameof(GitCli.RunWithStandardInput))]
    [Xunit.InlineData(nameof(GitCli.RunExecutable))]
    public void RunEntryPoint_DefaultsBothStreamsToBomFreeUtf8(string entryPoint)
    {
        var repo = CreateSeededRepository();
        var captured = new List<ProcessStartInfo>();
        var previous = GitCli.StartInfoObserver;
        try
        {
            GitCli.StartInfoObserver = captured.Add;
            var result = entryPoint switch
            {
                nameof(GitCli.Run) => GitCli.Run(repo, "status", "--porcelain"),
                nameof(GitCli.RunWithUtf8Output) => GitCli.RunWithUtf8Output(repo, "status", "--porcelain"),
                nameof(GitCli.RunWithRawUtf8Output) => GitCli.RunWithRawUtf8Output(repo, "status", "--porcelain"),
                nameof(GitCli.RunDirect) => GitCli.RunDirect(repo, "status", "--porcelain"),
                nameof(GitCli.RunForRepository) => GitCli.RunForRepository(repo, "status", "--porcelain"),
                nameof(GitCli.RunWithEnvironment) => GitCli.RunWithEnvironment(repo,
                    new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" }, "status", "--porcelain"),
                nameof(GitCli.RunWithStandardInput) => GitCli.RunWithStandardInput(repo, 5_000,
                    "seed.txt\n", "hash-object", "--stdin"),
                nameof(GitCli.RunExecutable) => GitCli.RunExecutable("git", repo, 5_000, "--version"),
                _ => throw new ArgumentOutOfRangeException(nameof(entryPoint))
            };

            Assert.True(result.ProcessStarted, result.Error);
            Assert.True(result.Succeeded, result.Error);
            var start = Assert.Single(captured);
            Assert.NotNull(start.StandardOutputEncoding);
            Assert.Equal(65001, start.StandardOutputEncoding.CodePage);
            Assert.Empty(start.StandardOutputEncoding.GetPreamble());
            Assert.NotNull(start.StandardErrorEncoding);
            Assert.Equal(65001, start.StandardErrorEncoding.CodePage);
            Assert.Empty(start.StandardErrorEncoding.GetPreamble());
        }
        finally
        {
            GitCli.StartInfoObserver = previous;
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact]
    public void DefaultOutputEncodingsToUtf8_PreservesEachConfiguredStream()
    {
        var start = new ProcessStartInfo
        {
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.Latin1,
            StandardErrorEncoding = System.Text.Encoding.Unicode
        };

        GitCli.DefaultOutputEncodingsToUtf8(start);

        Assert.Same(System.Text.Encoding.Latin1, start.StandardOutputEncoding);
        Assert.Same(System.Text.Encoding.Unicode, start.StandardErrorEncoding);

        start.StandardErrorEncoding = null;
        GitCli.DefaultOutputEncodingsToUtf8(start);
        Assert.Same(System.Text.Encoding.Latin1, start.StandardOutputEncoding);
        Assert.NotNull(start.StandardErrorEncoding);
        Assert.Equal(65001, start.StandardErrorEncoding.CodePage);
        Assert.Empty(start.StandardErrorEncoding.GetPreamble());
    }

    [Xunit.Fact]
    public void RunForRepository_NonAsciiWorktreeName_ReadsIdenticallyTwice()
    {
        var repo = CreateSeededRepository();
        const string name = "detached ü space";
        var worktree = Path.Combine(repo, name);
        try
        {
            RunGit(repo, "worktree", "add", "--detach", worktree, "HEAD");

            var first = GitCli.RunForRepository(repo, "worktree", "list", "--porcelain");
            var second = GitCli.RunForRepository(repo, "worktree", "list", "--porcelain");

            Assert.True(first.Succeeded, first.Error);
            Assert.True(second.Succeeded, second.Error);
            Assert.Contains(name, first.Output, StringComparison.Ordinal);
            Assert.Equal(first.Output, second.Output);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact]
    public void PipeDrain_Utf8CharacterAcrossReadBoundary_PreservesText()
    {
        var start = new ProcessStartInfo { CreateNoWindow = true };
        GitCli.DefaultOutputEncodingsToUtf8(start);
        // PipeDrain reads 4096 bytes at a time, leaving the second byte of é for the next read.
        var expected = new string('o', 4095) + "é\n";
        using var bytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(expected));
        var drain = PipeDrain.Start(bytes, start.StandardOutputEncoding!, "split-utf8");

        Assert.True(drain.Join(Environment.TickCount64 + 5_000), "Split UTF-8 stream did not drain.");
        Assert.Null(drain.Failure);
        Assert.Equal(expected, drain.Text);
    }

    internal static string CreateSeededRepository() => SeededGitRepositoryTemplate.CreateCopy();

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(workingDirectory, arguments);
        if (!result.Succeeded)
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed with exit {result.ExitCode}: {result.StandardError}; {result}");
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
