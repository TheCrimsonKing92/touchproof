using Mcg.AgentOrchestrator.Infrastructure;

[CollectionDefinition(CommitPairReadMemoGitConfigCollection.Name, DisableParallelization = true)]
[ProcessLocalTestCollection("Git configuration overrides are process-local and each test uses its own repository.")]
public sealed class CommitPairReadMemoGitConfigCollection
{
    public const string Name = "CommitPairReadMemoGitConfig";
}

// Parallel-safe helper: unique repositories; synchronous thread-local launch observation.
internal sealed class CommitFactMemoRepository : IDisposable
{
    internal string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();
    internal string Base { get; }

    internal CommitFactMemoRepository()
    {
        Git("init", "--initial-branch=main");
        Git("config", "user.name", "Memo fixture");
        Git("config", "user.email", "memo@example.test");
        Git("config", "commit.gpgSign", "false");
        Git("commit", "--allow-empty", "-m", "base");
        Base = Git("rev-parse", "HEAD");
    }

    internal string Git(params string[] args) => GitAt(Root, args);

    // Call only from CommitPairReadMemoGitConfigCollection. The memo and Git both read
    // the process environment when deciding which configuration applies.
    internal static IDisposable UseDefaultGitConfig() => new DefaultGitConfigScope();

    private sealed class DefaultGitConfigScope : IDisposable
    {
        private readonly string? _global = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        private readonly string? _system = Environment.GetEnvironmentVariable("GIT_CONFIG_SYSTEM");
        private readonly string? _noSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");

        internal DefaultGitConfigScope()
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
            Environment.SetEnvironmentVariable("GIT_CONFIG_SYSTEM", null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", _noSystem);
            Environment.SetEnvironmentVariable("GIT_CONFIG_SYSTEM", _system);
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", _global);
        }
    }

    internal static string GitAt(string root, params string[] args)
    {
        // Keep hooks disabled during fixture writes without making read proofs
        // decline on a repository-local hooksPath override.
        if (args[0] is "commit" or "merge" or "checkout" or "reset" or "fetch")
            args = ["-c", $"core.hooksPath={Path.Combine(root, "no-hooks")}", .. args];
        var result = InfrastructureTestSupport.RunGitProbe(root, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    internal string Commit(string path, string text)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        Git("add", "--", path);
        Git("commit", "-m", "change " + path);
        return Git("rev-parse", "HEAD");
    }

    internal string MergeTip()
    {
        Git("checkout", "-B", "side", Base);
        Commit("side.txt", "side");
        Git("checkout", "-B", "candidate", Base);
        Commit("candidate.txt", "candidate");
        Git("merge", "--no-ff", "--no-edit", "side");
        return Git("rev-parse", "HEAD");
    }

    internal static List<string[]> Capture(Action action)
    {
        var launches = new List<string[]>();
        var previous = GitCli.StartInfoObserver;
        GitCli.StartInfoObserver = info =>
        {
            previous?.Invoke(info);
            launches.Add(info.ArgumentList.Skip(GitCli.HardeningArguments.Count).ToArray());
        };
        try { action(); }
        finally { GitCli.StartInfoObserver = previous; }
        return launches;
    }

    public void Dispose() => TempRootJanitor.DeleteTree(Root);
}
