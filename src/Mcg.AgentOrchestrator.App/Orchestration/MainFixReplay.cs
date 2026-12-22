using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFixReplay
{
    private MainFixReplay() { }

    internal abstract record Result
    {
        internal sealed record NotSingleParent : Result;
        internal sealed record Conflict(IReadOnlyList<string> Paths) : Result;
        internal sealed record Clean(string Commit) : Result;
    }

    internal static Result Run(string root, string tip, string target)
    {
        var ancestry = GitCli.RunWithRawUtf8Output(root, "--no-lazy-fetch", "rev-list", "--parents", "-n", "1", target);
        var commits = ancestry.Output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!Completed(ancestry) || !ancestry.Succeeded || commits.Length == 0 ||
            commits[0] != target || !commits.All(IsObjectId))
            throw Unavailable("rev-list", ancestry);

        if (commits.Length != 2)
            return new Result.NotSingleParent();

        var merge = GitCli.RunWithRawUtf8Output(root, "--no-lazy-fetch", "merge-tree", "--write-tree", "--name-only",
            "--no-messages", "-z", $"--merge-base={commits[1]}", tip, target);
        var fields = merge.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (!Completed(merge) || !merge.Output.EndsWith('\0') || fields.Length == 0 || !IsObjectId(fields[0]))
            throw Unavailable("merge-tree", merge);

        if (merge.ExitCode == 1 && fields.Length > 1)
            return new Result.Conflict(fields[1..]);

        if (!merge.Succeeded || fields.Length != 1)
            throw Unavailable("merge-tree", merge);

        // The format: form adds no record terminator to the original message.
        var message = GitCli.RunWithRawUtf8Output(root, "--no-lazy-fetch", "log", "-1", "--no-show-signature", "--encoding=UTF-8",
            "--format=format:%B", target);
        if (!Completed(message) || !message.Succeeded)
            throw Unavailable("log", message);

        var commit = CreateCommit(root, fields[0], tip, message.Output);
        var id = commit.Output.Trim();
        if (!Completed(commit) || !commit.Succeeded || !IsObjectId(id))
            throw Unavailable("commit-tree", commit);

        return new Result.Clean(id);
    }

    private static GitCli.GitResult CreateCommit(string root, string tree, string parent, string message)
    {
        // A commit message can exceed the Windows process command-line limit.
        var messageDirectory = OrchestratorTempRoot.GetPurposeDirectory("main-fix-replay");
        var messagePath = Path.Combine(messageDirectory, $"{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(messagePath, message);
            return GitCli.RunWithRawUtf8Output(root,
                ["--no-lazy-fetch", "-c", "i18n.commitEncoding=UTF-8", .. ConductorGitIdentity.ConductorArguments,
                    "commit-tree", tree, "-p", parent, "-F", messagePath]);
        }
        finally
        {
            File.Delete(messagePath);
        }
    }

    private static bool Completed(GitCli.GitResult result) => result.ProcessStarted && !result.DrainTimedOut;

    private static bool IsObjectId(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    private static InvalidOperationException Unavailable(string command, GitCli.GitResult result) =>
        new($"main-fix-replay-unavailable command={command} started={result.ProcessStarted} " +
            $"exit={result.ExitCode} drain-timeout={result.DrainTimedOut} {result.Error.Trim()}");
}
