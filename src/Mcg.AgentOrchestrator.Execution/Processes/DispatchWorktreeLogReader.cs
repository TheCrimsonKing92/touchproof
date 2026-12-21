namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class DispatchWorktreeLogReader
{
    internal readonly record struct Result(int CommitCount, string PathText);

    internal static Result? TryRead(
        Func<string, string[], GitCli.GitResult> runGit, string workingDirectory, DateTimeOffset dispatchedAt)
    {
        // Git paths cannot contain NUL. Emit only the full commit id and keep Git's path quoting.
        var log = runGit(workingDirectory, ["log", "--name-only", "--format=%x00%H%x00", $"--since={dispatchedAt:O}"]);
        if (!log.ProcessStarted || !log.Succeeded || log.DrainTimedOut)
            return null;

        if (log.Output.Length == 0)
            return new Result(0, string.Empty);

        var parts = log.Output.Split('\0');
        if (parts[0].Length != 0 || parts.Length < 3 || parts.Length % 2 == 0)
            return null;

        var pathBlocks = new string[parts.Length / 2];
        for (var index = 0; index < pathBlocks.Length; index++)
        {
            var commitId = parts[2 * index + 1];
            if (commitId.Length is not (40 or 64) || !commitId.All(char.IsAsciiHexDigit))
                return null;

            pathBlocks[index] = parts[2 * index + 2];
        }

        return new Result(pathBlocks.Length, string.Join('\n', pathBlocks));
    }
}
