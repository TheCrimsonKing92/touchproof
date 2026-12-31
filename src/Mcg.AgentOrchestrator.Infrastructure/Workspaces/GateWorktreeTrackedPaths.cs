using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GateWorktreeTrackedPaths
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static IEnumerable<string>? ReadWithFallback(string root)
    {
        var paths = Read(root);
        if (paths is not null) return paths;

        var result = GitCli.Run(root, "ls-files", "-z", "--cached");
        return GateWorktreeStatusReader.InspectionSucceeded(result)
            ? result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : null;
    }

    internal static HashSet<string>? Read(string root)
    {
        try
        {
            foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE" })
                if (Environment.GetEnvironmentVariable(name) is not null) return null;

            var git = Path.Combine(root, ".git");
            if (!Directory.Exists(git))
            {
                var pointer = ReadFile(git, 9, 4096);
                if (pointer is null) return null;
                var text = Utf8.GetString(pointer).TrimEnd('\r', '\n');
                if (!text.StartsWith("gitdir: ", StringComparison.Ordinal) || text.Length <= 8) return null;
                git = Path.GetFullPath(text[8..], root);
            }

            // Linked worktrees have their own index, even when objects and refs are shared.
            var bytes = ReadFile(Path.Combine(git, "index"), 32, 64 * 1024 * 1024);
            if (bytes is null || GitIndexFileReader.ReadIndex(bytes, out var entries, out _) is not null)
                return null;
            return new HashSet<string>(entries.Keys, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static byte[]? ReadFile(string path, int minimum, int maximum)
    {
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            file.Length < minimum || file.Length > maximum) return null;
        using var stream = file.OpenRead();
        var bytes = new byte[(int)file.Length];
        stream.ReadExactly(bytes);
        return stream.ReadByte() == -1 ? bytes : null;
    }
}
