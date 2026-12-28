using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static WorktreeSetupTemplate;

// The process seed janitor owns the recipes. Only their file copies are ever handed to tests.
internal sealed class RegisteredWorktreeSnapshot : GoalWorktreeTestBase
{
    private sealed record Recipe(string Root, GoalId Goal);
    private static readonly Dictionary<string, Recipe> Recipes = new(StringComparer.Ordinal);

    internal static bool TryInstallLanding(string repository, GoalId goal, string templateKey)
    {
        // The template key covers the complete pre-candidate Git store, before the
        // goal-specific ref and reflog are created. Check the actual tip as well.
        var branch = GoalWorktrees.BranchName(goal);
        if (!Admits(repository) || !FixtureRefFileReader.TryRead(repository, branch, out var tip) ||
            Directory.Exists(Path.Combine(repository, "src"))) return false;
        var key = templateKey + ":" + tip + ":" + Inputs(repository);
        Install(repository, goal, key, null);
        return true;
    }

    internal static bool TryInstallBase(string repository, GoalId goal, IReadOnlyList<string> paths,
        bool inProcess, Action<string> commitBase)
    {
        // The mutable state store is excluded from copies. A force-staged file in
        // that store needs the original setup, as do repositories with attributes.
        if (!Admits(repository) || paths.Any(path =>
            path.Replace('\\', '/').StartsWith(".orchestrator/", StringComparison.OrdinalIgnoreCase)))
            return false;

        // Key before committing: the commit's clock varies. Build the actual base
        // once from these exact seed, index, path and file bytes and copy its objects
        // and refs together, so the copied registration always has the same parent.
        var key = $"base:{inProcess}:{Fingerprint(Path.Combine(repository, ".git"))}:{Inputs(repository)}";
        Install(repository, goal, key, commitBase);
        return true;
    }

    private static bool Admits(string repository)
    {
        var git = Path.Combine(repository, ".git");
        return Directory.Exists(git) && !Path.Exists(Path.Combine(git, "worktrees")) &&
            !Path.Exists(Path.Combine(repository, GoalWorktrees.DirectoryName)) &&
            !File.Exists(Path.Combine(git, "info", "attributes")) &&
            !File.Exists(Path.Combine(git, "index.lock")) &&
            !File.Exists(Path.Combine(git, "packed-refs")) &&
            !File.Exists(Path.Combine(git, "objects", "info", "alternates")) &&
            !Directory.EnumerateFiles(repository, ".gitattributes", SearchOption.AllDirectories).Any() &&
            GitPathQuery.TryQuery(repository, ["--git-dir"], _ => null, out _);
    }

    private static string Inputs(string repository)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var entry in Directory.EnumerateFileSystemEntries(repository).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (name is ".git" or ".orchestrator") continue;
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name + "\0"));
            hash.AppendData(Directory.Exists(entry)
                ? Convert.FromHexString(Fingerprint(entry))
                : System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(entry)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Install(string repository, GoalId goal, string key, Action<string>? commitBase)
    {
        Recipe recipe;
        lock (Recipes)
        {
            if (!Recipes.TryGetValue(key, out recipe!))
            {
                var root = Path.Combine(EnsureSeedRepositoryProcessRoot(), $"registered-{Guid.NewGuid():N}");
                try
                {
                    CopyFiles(repository, root, excludeStores: true);
                    commitBase?.Invoke(root);
                    GoalWorktrees.Ensure(root, goal);
                    recipe = new Recipe(root, goal);
                    Recipes.Add(key, recipe);
                }
                catch
                {
                    SharedTestSupport.RemoveTempDirectory(root);
                    throw;
                }
            }
        }

        var source = recipe.Root;
        var sourceTree = GoalWorktrees.WorktreePath(source, recipe.Goal);
        var oldName = Path.GetFileName(sourceTree);
        var target = GoalWorktrees.WorktreePath(repository, goal);
        var newName = Path.GetFileName(target);
        var git = Path.Combine(repository, ".git");
        var recipeGit = Path.Combine(source, ".git");
        if (commitBase is not null)
        {
            CopyFiles(recipeGit, git);
            foreach (var store in new[] { "refs", "logs/refs" })
            {
                var directory = Path.Combine(git, store, "heads", "goal");
                if (oldName != newName && File.Exists(Path.Combine(directory, oldName)))
                    File.Move(Path.Combine(directory, oldName), Path.Combine(directory, newName));
            }
            Refresh(repository);
        }
        else
        {
            CopyFiles(Path.Combine(recipeGit, "worktrees"), Path.Combine(git, "worktrees"));
            File.Copy(Path.Combine(recipeGit, "info", "exclude"), Path.Combine(git, "info", "exclude"), true);
        }

        var registrations = Path.Combine(git, "worktrees");
        var registration = Path.Combine(registrations, newName);
        if (oldName != newName) Directory.Move(Path.Combine(registrations, oldName), registration);
        CopyFiles(sourceTree, target);
        File.WriteAllText(Path.Combine(registration, "HEAD"), $"ref: refs/heads/{GoalWorktrees.BranchName(goal)}\n");
        var log = Path.Combine(registration, "logs", "HEAD");
        if (File.Exists(log))
            File.WriteAllText(log, File.ReadAllText(log).Replace(GoalWorktrees.BranchName(recipe.Goal),
                GoalWorktrees.BranchName(goal), StringComparison.Ordinal));
        MergeTrainRecheckFixtureTemplate.RepairWorktreeLinks(source, repository, "Registered worktree",
            _ => Path.Combine(GoalWorktrees.DirectoryName, newName, ".git"));
        Refresh(target);
    }

    private static void Refresh(string root)
    {
        var writer = new FixtureRepositoryWriter(root);
        if (OperatingSystem.IsWindows() && writer.TryPlanIndexRefresh(true, out var update))
        {
            update?.Invoke();
            return;
        }
        var result = GitCli.Run(root, "update-index", "--refresh");
        if (!result.Succeeded) throw new InvalidOperationException(result.Error);
    }
}
