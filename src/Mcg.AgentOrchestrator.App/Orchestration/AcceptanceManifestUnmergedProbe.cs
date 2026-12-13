using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceManifestUnmergedProbe
{
    internal static bool IsUnmerged(string worktreePath, string manifestPath)
    {
        var relativePath = Path.GetRelativePath(worktreePath, manifestPath)
            .Replace(Path.DirectorySeparatorChar, '/');
        if (Path.IsPathRooted(relativePath) || relativePath is "." or ".." ||
            relativePath.StartsWith("../", StringComparison.Ordinal))
            return false;

        GitCli.GitResult result;
        try
        {
            result = GitCli.RunWithRawUtf8Output(worktreePath, "ls-files", "--stage", "-z", "--", ":(literal)" + relativePath);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        if (!result.ProcessStarted || result.DrainTimedOut || !result.Succeeded || !result.Output.EndsWith('\0'))
            return false;

        foreach (var entry in result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\t');
            if (separator < 0 || !entry.AsSpan(separator + 1).SequenceEqual(relativePath))
                continue;

            // Git emits mode, object ID and stage before the path separator.
            var metadata = entry[..separator].Split(' ');
            if (metadata.Length == 3 && metadata[0].Length > 0 && metadata[1].Length > 0 &&
                int.TryParse(metadata[2], NumberStyles.None, CultureInfo.InvariantCulture, out var stage) && stage > 0)
                return true;
        }

        return false;
    }
}
