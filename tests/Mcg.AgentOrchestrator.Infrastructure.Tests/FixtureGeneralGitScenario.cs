using static InProcessGitFunnelCensusShapeParityTests;

internal static class FixtureGeneralGitScenario
{
    internal static (string Checkout, string[] Arguments) SeedForm(string root, string variant)
    {
        var main = Path.Combine(root, "main");
        var linked = Path.Combine(root, "linked");
        Seed(main);
        switch (variant)
        {
            case "add-paths":
            case "add-directory":
            case "add-dot":
            case "add-A":
            case "add-all":
                Write(main, ".gitignore", "/ignored/\n");
                Write(main, "ignored/cache.txt", "ignored\n");
                Write(main, "notes/.gitignore", "*.tmp\n!keep.tmp\n");
                Write(main, "notes/cache.tmp", "ignored\n");
                Write(main, "notes/keep.tmp", "included\n");
                Write(main, "notes/draft.txt", "draft\n");
                Write(main, ".git/info/exclude", ".orchestrator/\r\n");
                Write(main, ".orchestrator/log.txt", "ignored\n");
                File.Delete(Path.Combine(main, "seed.txt"));
                return (main, variant switch
                {
                    "add-paths" => ["add", "seed.txt", "notes/draft.txt", "notes/keep.tmp"],
                    "add-directory" => ["add", "notes/"],
                    "add-dot" => ["add", "."],
                    "add-A" => ["add", "-A"],
                    _ => ["add", "--all"]
                });
            case "add-linked":
                RunReal(main, "worktree", "add", "-b", "topic", linked, "main");
                Write(linked, ".gitignore", "notes/\n");
                Write(linked, "later.txt", "preserve this candidate work\n");
                return (linked, ["add", "later.txt"]);
            case "add-detached-all":
                RunReal(main, "worktree", "add", "--detach", linked, "HEAD");
                Write(linked, "later.txt", "detached candidate work\n");
                return (linked, ["add", "-A"]);
            case "add-beside-nested-worktree":
            case "status-nested-worktree":
                var nested = Path.Combine(main, ".orchestrator-worktrees", "candidate");
                RunReal(main, "worktree", "add", "-b", "topic", nested, "main");
                Write(main, ".gitignore", ".orchestrator/\n");
                Write(main, "later.txt", "new work beside the linked checkout\n");
                return (main, variant == "add-beside-nested-worktree"
                    ? ["add", "later.txt"]
                    : ["status", "--porcelain=v2", "--branch"]);
            case "status-v1":
            case "status-v2":
            case "status-linked":
                var checkout = main;
                if (variant == "status-linked")
                {
                    RunReal(main, "worktree", "add", "-b", "topic", linked, "main");
                    checkout = linked;
                }
                Write(checkout, "gone.txt", "gone\n");
                Write(checkout, "missing.txt", "missing from the worktree\n");
                RunReal(checkout, "add", "gone.txt", "missing.txt");
                RunReal(checkout, "commit", "-m", "Seed status paths");
                RunReal(checkout, "rm", "gone.txt");
                File.Delete(Path.Combine(checkout, "missing.txt"));
                Write(checkout, "seed.txt", "indexed change\n");
                Write(checkout, "new.txt", "new payload with a different size from the deletion\n");
                RunReal(checkout, "add", "seed.txt", "new.txt");
                Write(checkout, "seed.txt", "working change\n");
                Write(checkout, ".gitignore", "ignored/\n");
                Write(checkout, "ignored/secret.txt", "ignored\n");
                Write(checkout, "untracked/draft.txt", "shown as a directory\n");
                return (checkout, variant == "status-v1" ? ["status", "--porcelain"] : ["status", "--porcelain=v2", "--branch"]);
            case "diff-context":
                Write(main, "seed.txt", "function label\n    zero\n    one\n    two\n    three\n    replace this\n    four\n    five\n    six\n    seven\n");
                RunReal(main, "add", "seed.txt");
                RunReal(main, "commit", "-m", "Seed context");
                Write(main, "seed.txt", "function label\n    zero\n    one\n    two\n    three\n    replaced\n    four\n    five\n    six\n    seven\n");
                return (main, ["diff", "HEAD"]);
            case "diff-no-newline":
                Write(main, "seed.txt", "working without a newline");
                return (main, ["diff", "HEAD"]);
            case "diff-add":
                RunReal(main, "worktree", "add", "-b", "topic", linked, "main");
                Write(linked, "later.txt", "preserve this candidate work\n");
                RunReal(linked, "add", "later.txt");
                return (linked, ["diff", "HEAD"]);
            case "diff-delete":
                File.Delete(Path.Combine(main, "seed.txt"));
                return (main, ["diff", "HEAD"]);
            case "status-with-auto-merge-tree":
            case "diff-with-auto-merge-tree":
                RunReal(main, "worktree", "add", "-b", "topic", linked, "main");
                // Revert can leave the auto-merge tree in the common directory.
                // Seed it explicitly to cover that state across Git versions.
                RunReal(main, "update-ref", "AUTO_MERGE", "HEAD^{tree}");
                Write(linked, "seed.txt", "modified after revert\n");
                Write(linked, ".gitignore", ".orchestrator/\n");
                return (linked, variant == "status-with-auto-merge-tree"
                    ? ["status", "--porcelain=v2", "--branch"]
                    : ["diff", "HEAD"]);
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, null);
        }
    }

    private static void Write(string root, string path, string text)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }
}
