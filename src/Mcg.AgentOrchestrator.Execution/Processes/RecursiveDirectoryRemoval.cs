namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct DirectoryRemovalRetry(
    int Attempts, TimeSpan Delay, bool DoubleDelay = false, bool RetryIoFailures = true);

internal static class RecursiveDirectoryRemoval
{
    internal const int AttemptLimit = 4;
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly EnumerationOptions AllEntries = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };

    internal static void Delete(string path) => Delete(path, out _, out _);

    internal static void Delete(
        string path, out int readOnlyCleared, out int attempts,
        DirectoryRemovalRetry? retry = null, Action<int, TimeSpan>? wait = null,
        Action? beforeTraversal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length >= Path.GetPathRoot(path)!.Length)
            path = trimmed;
        var policy = retry ?? new DirectoryRemovalRetry(AttemptLimit, RetryDelay);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(policy.Attempts);
        readOnlyCleared = 0;
        attempts = 0;
        var delay = policy.Delay;
        while (true)
        {
            attempts++;
            try
            {
                beforeTraversal?.Invoke();
                DeleteEntry(path, isRoot: true, ref readOnlyCleared);
                return;
            }
            catch (Exception ex) when (attempts < policy.Attempts &&
                (ex is UnauthorizedAccessException ||
                 policy.RetryIoFailures && ex is IOException and not DirectoryNotFoundException))
            {
                if (wait is not null)
                    wait(attempts, delay);
                else if (delay > TimeSpan.Zero)
                    Thread.Sleep(delay);
                if (policy.DoubleDelay)
                    delay += delay;
            }
        }
    }

    private static void DeleteEntry(string path, bool isRoot, ref int readOnlyCleared)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            var directory = (attributes & FileAttributes.Directory) != 0;
            var link = (attributes & FileAttributes.ReparsePoint) != 0;
            if (isRoot && !directory && !link)
                throw new DirectoryNotFoundException($"The path '{path}' is not a directory.");

            // Windows sets attributes on the link entry. Unix has no writable symlink mode.
            if ((attributes & FileAttributes.ReadOnly) != 0 && (!link || OperatingSystem.IsWindows()))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                readOnlyCleared++;
            }

            if (directory && !link)
                foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", AllEntries))
                    DeleteEntry(entry, isRoot: false, ref readOnlyCleared);

            if (directory)
                Directory.Delete(path);
            else
                File.Delete(path);
        }
        catch (FileNotFoundException ex) when (isRoot)
        {
            throw new DirectoryNotFoundException(ex.Message, ex);
        }
        catch (Exception ex) when (!isRoot && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A concurrent cleanup already removed this descendant.
        }
    }
}
