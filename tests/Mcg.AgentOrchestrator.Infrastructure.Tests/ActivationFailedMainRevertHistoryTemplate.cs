using Repository = ActivationFailedMainRevertTests.Repository;

internal static class ActivationFailedMainRevertHistoryTemplate
{
    private sealed record Prepared(string Sandbox, string FirstParent, string GoalCommit, string Merge);

    private static readonly Dictionary<string, Prepared> Histories = new(StringComparer.Ordinal);
    private static Prepared? commonBase;

    internal static (string FirstParent, string GoalCommit, string Merge) CopyInto(string sandbox, string subject)
    {
        try
        {
            var history = GetHistory(subject);
            CopyRepository(history.Sandbox, sandbox);
            return (history.FirstParent, history.GoalCommit, history.Merge);
        }
        catch
        {
            SharedTestSupport.RemoveTempDirectory(sandbox);
            throw;
        }
    }

    private static Prepared GetHistory(string subject)
    {
        // Publish only completed builds. Copies can read the immutable source concurrently.
        lock (Histories)
        {
            if (Histories.TryGetValue(subject, out var history))
                return history;

            commonBase ??= Build(BuildBase);
            var seed = commonBase;
            history = Build(sandbox =>
            {
                var root = CopyRepository(seed.Sandbox, sandbox);
                Repository.RunGit(root, "merge", "--no-ff", "-m", subject, "goal/91849616");
                return seed with { Sandbox = sandbox, Merge = FixtureRefFileReader.Read(root, "HEAD") };
            });
            Histories.Add(subject, history);
            return history;
        }
    }

    private sealed class Builder : AcceptanceCohortWorkflowTests
    {
        internal static string ProcessRoot => EnsureSeedRepositoryProcessRoot();
    }

    private static Prepared Build(Func<string, Prepared> prepare)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(Builder.ProcessRoot, $"activation-{Guid.NewGuid():N}"));
        try
        {
            return prepare(sandbox.FullName);
        }
        catch
        {
            SharedTestSupport.RemoveTempDirectory(sandbox.FullName);
            throw;
        }
    }

    private static Prepared BuildBase(string sandbox)
    {
        var root = Directory.CreateDirectory(Path.Combine(sandbox, "repo")).FullName;
        void Git(params string[] args) => Repository.RunGit(root, args);
        void Commit(string name, string contents, string message)
        {
            File.WriteAllText(Path.Combine(root, name), contents);
            Git("add", "--", name);
            Git("commit", "-m", message);
        }

        Git("init", $"--initial-branch={Repository.Branch}", "--template=");
        Git("config", "user.name", "Activation Fixture");
        Git("config", "user.email", "activation@example.test");
        Git("config", "commit.gpgSign", "false");
        Git("config", "revert.reference", "false");
        Git("config", "core.hooksPath", CreateHooks(sandbox));
        Commit("change.txt", "before", "Baseline");
        Git("checkout", "-b", "goal/91849616");
        Commit("change.txt", "after", "Goal change");
        var goal = FixtureRefFileReader.Read(root, "HEAD");
        Git("checkout", Repository.Branch);
        Commit("integration.txt", "integration", "Integration-only change");
        return new Prepared(sandbox, FixtureRefFileReader.Read(root, "HEAD"), goal, string.Empty);
    }

    private static string CreateHooks(string sandbox) =>
        Directory.CreateDirectory(Path.Combine(sandbox, "hooks")).FullName.Replace('\\', '/');

    private static string CopyRepository(string source, string sandbox)
    {
        var repo = Path.Combine(source, "repo");
        var root = Directory.CreateDirectory(Path.Combine(sandbox, "repo")).FullName;
        foreach (var directory in Directory.EnumerateDirectories(repo, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(root, Path.GetRelativePath(repo, directory)));
        foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(root, Path.GetRelativePath(repo, file));
            File.Copy(file, target);
            // Git for Windows compares creation time and mtime against the copied index.
            File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(file));
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
        }

        // hooksPath is the only absolute value written by BuildBase. Git may quote it.
        var config = Path.Combine(root, ".git", "config");
        var original = File.ReadAllText(config);
        var sourcePath = source.Replace('\\', '/');
        var updated = original.Replace(sourcePath + "/hooks", CreateHooks(sandbox), StringComparison.Ordinal);
        if (updated == original || updated.Contains(sourcePath, StringComparison.OrdinalIgnoreCase) ||
            updated.Contains(source, StringComparison.OrdinalIgnoreCase) ||
            updated.Contains(source.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Failed to relocate activation fixture configuration.");
        File.WriteAllText(config, updated);
        if (!OperatingSystem.IsWindows())
            Repository.RunGit(root, "update-index", "--refresh");
        return root;
    }
}
