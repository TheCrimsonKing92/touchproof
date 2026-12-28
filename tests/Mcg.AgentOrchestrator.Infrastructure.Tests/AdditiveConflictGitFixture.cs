using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Each fixture owns a unique real repository, its worktree and all repository-local configuration.
internal sealed class AdditiveConflictGitFixture : GoalWorktreeTestBase, IDisposable
{
    internal sealed record ConflictFile(string Path, string? Base, string Main, string Goal);

    internal const string WidgetPath = "src/Widget.cs";
    internal const string BaseText = "class Widget\n{\n}\n";
    internal const string MainText = "class Widget\n{\n    void Main() {}\n}\n";
    internal const string GoalText = "class Widget\n{\n    void Goal() {}\n}\n";
    internal const string MergedText = "class Widget\n{\n    void Main() {}\n    void Goal() {}\n}\n";
    private readonly UTF8Encoding encoding;
    private readonly string lineEnding;

    internal string Repository { get; }
    internal string Worktree { get; }
    internal GoalId GoalId { get; }
    internal string OriginalHead { get; }
    internal string MainHead { get; }

    internal AdditiveConflictGitFixture(
        IReadOnlyList<ConflictFile>? files = null, GoalId? goalId = null,
        bool bom = false, string lineEnding = "\n", string? attributes = null, string? mainCommitMessage = null,
        bool inProcessSetup = false)
    {
        // Dispatch integration resolves main explicitly, regardless of the host's init.defaultBranch.
        Repository = CreateReducedAcceptanceCohortRepository(renameInitialBranchToMain: true);
        GoalId = goalId ?? Mcg.AgentOrchestrator.Core.GoalId.New();
        encoding = new UTF8Encoding(bom);
        this.lineEnding = lineEnding;
        try
        {
            File.AppendAllText(Path.Combine(Repository, ".git", "config"),
                "\n[core]\n\tautocrlf = false\n[commit]\n\tgpgSign = false\n");
            files ??= [new(WidgetPath, BaseText, MainText, GoalText)];
            var basePaths = new List<string>();
            foreach (var file in files)
            {
                if (file.Base is null) continue;
                Write(Repository, file.Path, file.Base);
                basePaths.Add(file.Path);
            }
            if (attributes is not null)
            {
                Write(Repository, ".gitattributes", attributes);
                basePaths.Add(".gitattributes");
            }
            var writeInProcess = inProcessSetup && attributes is null;
            var identity = new FixtureRepositoryWriter.Identity("Worktree Tests", "tests@example.com", DateTimeOffset.Now);
            void CommitBase(string root)
            {
                // An add/add fixture intentionally has no file at the base commit.
                if (writeInProcess)
                {
                    new FixtureRepositoryWriter(root).CommitFiles(basePaths, "Fixture base", identity, allowEmpty: true);
                    return;
                }
                if (basePaths.Count > 0)
                    RunGit(root, ["add", "-f", "--", .. basePaths]);
                RunGit(root, "commit", "--allow-empty", "-m", "Fixture base");
            }
            if (attributes is not null || bom || lineEnding != "\n" ||
                !RegisteredWorktreeSnapshot.TryInstallBase(Repository, GoalId, basePaths, writeInProcess, CommitBase))
                CommitBase(Repository);
            Worktree = GoalWorktrees.Ensure(Repository, GoalId);
            var paths = files.Select(file => file.Path).ToArray();
            foreach (var file in files) Write(Worktree, file.Path, file.Goal);
            OriginalHead = CommitSide(Worktree, "Goal changes");
            foreach (var file in files) Write(Repository, file.Path, file.Main);
            MainHead = CommitSide(Repository, mainCommitMessage ?? "Main changes");

            string CommitSide(string root, string message)
            {
                if (writeInProcess)
                    return new FixtureRepositoryWriter(root).CommitFiles(paths, message, identity);
                RunGit(root, ["add", "-f", "--", .. paths]);
                RunGit(root, "commit", "-m", message);
                return InfrastructureTestSupport.TryReadGitHeadInProcess(root, out var head) && head is not null
                    ? head
                    : Git(root, "rev-parse", "HEAD").Trim();
            }
        }
        catch
        {
            DeleteDirectory(Repository);
            throw;
        }
    }

    internal string Read(string path = WidgetPath) =>
        File.ReadAllText(Path.Combine(Worktree, path)).ReplaceLineEndings("\n");

    internal void AssertRestored()
    {
        var head = InfrastructureTestSupport.TryReadGitHeadInProcess(Worktree, out var currentHead) && currentHead is not null
            ? currentHead
            : Git(Worktree, "rev-parse", "HEAD").Trim();
        Assert.Equal(OriginalHead, head);
        var branchHead = InfrastructureTestSupport.RunGitProbe(Repository, ["rev-parse", GoalWorktrees.BranchName(GoalId)]);
        Assert.True(branchHead.Succeeded, branchHead.StandardError);
        Assert.Equal(OriginalHead, branchHead.StandardOutput.Trim());
        Assert.Equal("", Git(Worktree, "status", "--porcelain=v1", "--untracked-files=all"));
        if (GitProbeRefFileFastPath.TryAnswerMetadata(Worktree,
                ["rev-parse", "--path-format=absolute", "--git-path", "MERGE_HEAD"], false, out var mergeHead))
            Assert.False(File.Exists(mergeHead.StandardOutput.Trim()));
        else
            Assert.Equal(1, InfrastructureTestSupport.RunFixtureGit(
                Worktree, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"]).ExitCode);
        var branch = GitProbeRefFileFastPath.TryAnswerMetadata(Worktree, ["branch", "--show-current"], false, out var currentBranch)
            ? currentBranch.StandardOutput.Trim()
            : Git(Worktree, "symbolic-ref", "--short", "HEAD").Trim();
        Assert.Equal(GoalWorktrees.BranchName(GoalId), branch);
    }

    internal static string Git(string path, params string[] args)
    {
        var result = InfrastructureTestSupport.RunFixtureGit(path, args);
        Assert.True(result.Succeeded && !result.DrainTimedOut, $"git {string.Join(' ', args)}: {result.ExitCode}: {result.Error}");
        return result.Output;
    }

    internal static void Commit(string path, string message)
    {
        RunGit(path, "add", "-A");
        RunGit(path, "commit", "-m", message);
    }

    internal static string RatchetRegistry(int lines, int files, string comment) =>
        RegistryText(FileRow(WidgetPath, lines, comment), ClassRow(lines, files, comment));

    internal static string RegistryText(string rows, string classes) =>
        "internal static class SourceSizeRatchet\n{\n" +
        "    internal static SourceSizeCeiling[] SeededCeilings = new[]\n    {\n" + rows + "    };\n" +
        "    internal static SourceClassCeiling[] SeededClassCeilings = new[]\n    {\n" + classes + "    };\n}\n";

    internal static string FileRow(string path, int lines, string comment) =>
        $"        // {comment}\n        new SourceSizeCeiling(\"{path}\", {lines}),\n";

    internal static string ClassRow(int lines, int files, string comment) =>
        $"        // {comment}\n        new SourceClassCeiling(\"Widget\", {lines}, {files}),\n";

    internal static IReadOnlyList<ConflictFile> RatchetFiles(bool extraConflict = false, bool absentClass = false)
    {
        const string part = "partial class Widget\n{\n}\n";
        var files = new List<ConflictFile>
        {
            new(SourceSizeRatchet.SourcePath, RatchetRegistry(10, 1, "base"),
                RatchetRegistry(11, 1, "goal A"), RatchetRegistry(12, 2, "goal B")),
            new(WidgetPath, "// widget\n", "// widget\n", "// widget\n")
        };
        if (!absentClass) files.Add(new("src/WidgetPart.cs", part, part, part));
        if (extraConflict) files.Add(new("src/Other.cs", "base\n", "main\n", "goal\n"));
        return files;
    }

    private void Write(string root, string path, string text)
    {
        var fullPath = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, text.ReplaceLineEndings(lineEnding), encoding);
    }

    public void Dispose() => DeleteDirectory(Repository);
}
