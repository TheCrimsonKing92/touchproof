using System.Text;
using static InProcessGitFunnelCensusShapeParityTests;

internal static class InProcessGitFunnelSeedTemplate
{
    private static readonly Lazy<string> Template = new(
        BuildOutsideCallerScope, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static void CopyTo(string destination)
    {
        var source = Template.Value;
        try
        {
            GitSeedDirectoryCopy.CopyDirectory(new DirectoryInfo(source), Directory.CreateDirectory(destination),
                "Git seed template copy");
        }
        catch (Exception error)
        {
            // Filesystem exceptions can contain the private source path.
            var errorType = error is GitSeedDirectoryCopy.SeedCopyException ? nameof(IOException) : error.GetType().Name;
            throw new IOException($"Git seed template copy failed ({errorType}, 0x{error.HResult:X8}).");
        }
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
            RunReal(root, "init", "-b", "main");
            RunReal(root, "config", "user.name", "Census Tests");
            RunReal(root, "config", "user.email", "census@example.com");
            File.WriteAllText(Path.Combine(root, "seed.txt"), "seed\n", new UTF8Encoding(false));
            RunReal(root, "add", "seed.txt");
            RunReal(root, "commit", "-m", "Seed");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryRemove(root);
            return root;
        }
        catch (Exception error)
        {
            if (path is not null) TryRemove(path);
            // Git and the filesystem can both include the private path in their diagnostics.
            throw new InvalidOperationException(
                $"Git seed template setup failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
    }

    private static void TryRemove(string path)
    {
        try { SharedTestSupport.RemoveTempDirectory(path); }
        catch (Exception) { /* The assembly temp root cleanup also owns this directory. */ }
    }
}
