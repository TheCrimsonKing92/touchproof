internal static class InProcessGitFunnelEquivalenceSeedTemplate
{
    private static readonly Lazy<string> Template = new(
        BuildOutsideCallerScope, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static void CopyTo(string destination)
    {
        var source = Template.Value;
        try
        {
            GitSeedDirectoryCopy.CopyDirectory(new DirectoryInfo(source), Directory.CreateDirectory(destination),
                "Equivalence Git seed copy");
        }
        catch (Exception error)
        {
            // Filesystem exceptions can contain the private source path.
            var errorType = error is GitSeedDirectoryCopy.SeedCopyException ? nameof(IOException) : error.GetType().Name;
            throw new IOException($"Equivalence Git seed copy failed ({errorType}, 0x{error.HResult:X8}).");
        }
    }

    internal static SortedDictionary<string, byte[]> ReadFiles()
    {
        var root = Template.Value;
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            files.Add(Path.GetRelativePath(root, path), File.ReadAllBytes(path));
        }

        return files;
    }

    private static string BuildOutsideCallerScope()
    {
        // Use a dedicated thread so synchronous waiting cannot inline setup into a caller's observation scope.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        return Task.Factory.StartNew(Build, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .GetAwaiter().GetResult();
    }

    private static string Build()
    {
        string? path = null;
        try
        {
            var root = SharedTestSupport.CreateTempDirectory();
            path = root;
            InProcessGitFunnelEquivalenceTests.BuildSeedWithRealGit(root);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryRemove(root);
            return root;
        }
        catch (Exception error)
        {
            if (path is not null) TryRemove(path);
            // Git and the filesystem can both include the private path in their diagnostics.
            throw new InvalidOperationException(
                $"Equivalence Git seed setup failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
    }

    private static void TryRemove(string path)
    {
        try { SharedTestSupport.RemoveTempDirectory(path); }
        catch (Exception) { /* The assembly temp root cleanup also owns this directory. */ }
    }
}
