using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the git fixture owns a unique repository and configures git locally.
public sealed class DispatchWorktreeCommitterLargeChangeTests
{
    private const string GoalIdText = "0a09cd85d2974c208a8117d15f3cb2f8";

    [Xunit.Fact]
    public void CommitOnBehalfCommitsEveryPathPastOldCommandLineLimit()
    {
        var repository = Path.Combine(Path.GetTempPath(), $"mcg-committer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repository);
        try
        {
            Git(repository, "init", "--initial-branch=main");
            File.AppendAllText(Path.Combine(repository, ".git", "config"), """

                [core]
                    autocrlf = false
                    hooksPath = .git/fixture-hooks
                [commit]
                    gpgSign = false
                    cleanup = whitespace
                [user]
                    name = Large Change Test
                    email = large-change@test.invalid

                """);
            File.WriteAllText(Path.Combine(repository, "base.txt"), "base\n");
            Git(repository, "add", "base.txt");
            Git(repository, "commit", "-m", "Base");
            var baseHead = Git(repository, "rev-parse", "HEAD").Trim();

            var expectedPaths = CreatePaths(600);
            foreach (var path in expectedPaths)
            {
                File.WriteAllText(Path.Combine(repository, path), "new content\n");
            }

            var dirtyPaths = GitCli.ParseCommitWorthyStatusPaths(Git(repository, "status", "--short", "--untracked-files=all"));
            Xunit.Assert.Equal(expectedPaths, dirtyPaths.OrderBy(path => path, StringComparer.Ordinal));
            Xunit.Assert.True(dirtyPaths.Sum(path => path.Length) > 40_000);
            var message = BuildMessage(dirtyPaths);

            var result = new DispatchWorktreeCommitter().TryCommitWorktreeEdits(repository, message, dirtyPaths);

            Xunit.Assert.True(result.Succeeded, result.Diagnostic);
            Xunit.Assert.Equal("1", Git(repository, "rev-list", "--count", $"{baseHead}..HEAD").Trim());
            Xunit.Assert.Equal(baseHead, Git(repository, "rev-parse", "HEAD^").Trim());
            var committedPaths = Git(repository, "diff-tree", "--no-commit-id", "--name-only", "-z", "-r", "HEAD")
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
            Xunit.Assert.Equal(expectedPaths, committedPaths.OrderBy(path => path, StringComparer.Ordinal));
            Xunit.Assert.Empty(Git(repository, "status", "--porcelain=v1", "--untracked-files=all"));
            Xunit.Assert.Equal($"{message.Subject}\n\n{message.Body}",
                Git(repository, "log", "-1", "--format=%B").TrimEnd('\r', '\n'));
        }
        finally
        {
            // Git object files can be read-only on Windows.
            foreach (var file in Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(repository, recursive: true);
        }
    }

    [Xunit.Fact]
    public void FilesLineListsFirstFiftyPathsThenRemainder()
    {
        var paths = CreatePaths(600).Reverse().ToArray();
        var filesLine = ReadFilesLine(BuildMessage(paths));

        Xunit.Assert.Equal($"Files: {string.Join(", ", paths.Take(50))}, and 550 more", filesLine);
    }

    [Xunit.Fact]
    public void FiftyPathMessageHasNoRemainder()
    {
        var paths = CreatePaths(50);

        Xunit.Assert.Equal($"Files: {string.Join(", ", paths)}", ReadFilesLine(BuildMessage(paths)));
    }

    [Xunit.Fact]
    public void TwoPathMessageIsUnchangedByteForByte()
    {
        var message = BuildMessage(["src/Feature.cs", "docs/Notes.md"]);
        var expected = "Developer(0a09cd85): Readable commit subjects\n\n" +
            "Task: Implement change\nSummary: Completed work.\nFiles: src/Feature.cs, docs/Notes.md\n\n" +
            $"Goal: {GoalIdText}\nTask-Id: task-1\nDispatch: dispatch-1";

        Xunit.Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes($"{message.Subject}\n\n{message.Body}"));
    }

    private static string[] CreatePaths(int count) =>
        Enumerable.Range(0, count).Select(index => $"{index:D3}-{new string('x', 64)}.txt").ToArray();

    private static OrchestratorCommitMessage BuildMessage(IReadOnlyList<string> paths)
    {
        var task = new TaskSpec(new TaskId("task-1"), "Implement change", AgentRole.Developer);
        var goal = new Goal(new GoalId(GoalIdText), "Readable commit subjects", [task]);
        return OrchestratorCommitMessage.ForWorker(goal, task, "dispatch-1", "Completed work.", paths);
    }

    private static string ReadFilesLine(OrchestratorCommitMessage message) =>
        Xunit.Assert.Single(message.Body.Split('\n'), line => line.StartsWith("Files: ", StringComparison.Ordinal));

    private static string Git(string repository, params string[] arguments)
    {
        var result = GitCli.RunWithRawUtf8Output(repository, arguments);
        Xunit.Assert.True(result.Succeeded && result.ProcessStarted && !result.DrainTimedOut,
            $"git {string.Join(' ', arguments)}: {result.ExitCode}: {result.Error}");
        return result.Output;
    }
}
