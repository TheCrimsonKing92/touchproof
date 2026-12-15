using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class MainVerificationCheckoutHostMarker
{
    internal const string PurposeDirectoryName = "main-full-verification-worktrees";
    private const string Suffix = ".host-root";
    private const string GitDirectoryPrefix = "gitdir: ";
    private static readonly Encoding MarkerEncoding = new UTF8Encoding(false, true);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static IDisposable Write(string checkout, string hostRoot)
    {
        var normalizedHostRoot = NormalizeExistingHostRoot(hostRoot)
            ?? throw new ArgumentException("The host root must be a fully qualified path to an existing directory.", nameof(hostRoot));
        var markerPath = GetMarkerPath(checkout)
            ?? throw new ArgumentException("The checkout must have a parent directory.", nameof(checkout));
        var contents = MarkerEncoding.GetBytes(normalizedHostRoot + "\n");
        var stream = File.Open(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                stream.Write(contents);
        }
        catch
        {
            File.Delete(markerPath);
            throw;
        }

        return new MarkerLease(markerPath);
    }

    internal static string? ReadHostRoot(string checkout)
    {
        try
        {
            var markerPath = GetMarkerPath(checkout);
            if (markerPath is null || !File.Exists(markerPath))
                return null;

            var contents = MarkerEncoding.GetString(File.ReadAllBytes(markerPath));
            if (contents.EndsWith("\r\n", StringComparison.Ordinal))
                contents = contents[..^2];
            else if (contents.EndsWith('\n'))
                contents = contents[..^1];

            return NormalizeExistingHostRoot(contents);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string? ResolveTrustedHostRoot(string checkout)
    {
        if (ReadHostRoot(checkout) is not { } hostRoot)
            return null;

        try
        {
            var checkoutPath = NormalizePath(checkout);
            var purposeDirectory = NormalizePath(OrchestratorTempRoot.GetPurposeDirectory(PurposeDirectoryName));
            if (!string.Equals(Path.GetDirectoryName(checkoutPath), purposeDirectory, PathComparison))
                return null;

            // Git's linked-worktree pointer names <common>/worktrees/<checkout>.
            var gitFile = File.ReadLines(Path.Combine(checkoutPath, ".git"), MarkerEncoding).FirstOrDefault();
            if (gitFile is null || !gitFile.StartsWith(GitDirectoryPrefix, StringComparison.Ordinal) ||
                gitFile.Length == GitDirectoryPrefix.Length)
                return null;

            var gitDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitFile[GitDirectoryPrefix.Length..], checkoutPath));
            var worktreesDirectory = new DirectoryInfo(gitDirectory).Parent;
            if (worktreesDirectory?.Name.Equals("worktrees", PathComparison) != true ||
                !string.Equals(worktreesDirectory.Parent?.Parent?.FullName, hostRoot, PathComparison) ||
                !Directory.Exists(Path.Combine(hostRoot, ".orchestrator")))
                return null;

            return hostRoot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? GetMarkerPath(string checkout)
    {
        var path = NormalizePath(checkout);
        return Path.GetDirectoryName(path) is null ? null : path + Suffix;
    }

    private static string? NormalizeExistingHostRoot(string hostRoot)
    {
        if (hostRoot.AsSpan().ContainsAny('\r', '\n') || !Path.IsPathFullyQualified(hostRoot))
            return null;

        var path = NormalizePath(hostRoot);
        return Directory.Exists(path) ? path : null;
    }

    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private sealed class MarkerLease(string path) : IDisposable
    {
        private string? _path = path;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _path, null) is not { } markerPath)
                return;

            try { File.Delete(markerPath); }
            catch (DirectoryNotFoundException) { }
        }
    }
}
