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
            CopyDirectory(new DirectoryInfo(source), Directory.CreateDirectory(destination));
        }
        catch (Exception error)
        {
            // Filesystem exceptions can contain the private source path.
            throw new IOException($"Git seed template copy failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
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

    private static void CopyDirectory(DirectoryInfo source, DirectoryInfo destination)
    {
        RequireIndependentEntry(source);
        RequireIndependentEntry(destination);
        foreach (var file in source.EnumerateFiles())
        {
            RequireIndependentEntry(file);
            var target = new FileInfo(Path.Combine(destination.FullName, file.Name));
            if (target.Exists)
            {
                RequireIndependentEntry(target);
                var attributes = target.Attributes;
                var writable = attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden);
                if (writable != attributes) target.Attributes = writable;
            }

            var copy = file.CopyTo(target.FullName, overwrite: true);
            PreserveMetadata(file, copy);
        }

        foreach (var child in source.EnumerateDirectories())
        {
            CopyDirectory(child, destination.CreateSubdirectory(child.Name));
        }

        PreserveMetadata(source, destination);
    }

    private static void RequireIndependentEntry(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Git seed template copy encountered a reparse point.");
    }

    private static void PreserveMetadata(FileSystemInfo source, FileSystemInfo destination)
    {
        // The source metadata was cached when its attributes were read, before copying its contents.
        var attributes = source.Attributes;
        var creation = source.CreationTimeUtc;
        var lastWrite = source.LastWriteTimeUtc;
        var lastAccess = source.LastAccessTimeUtc;
        var destinationAttributes = destination.Attributes;
        if ((destinationAttributes & FileAttributes.ReadOnly) != 0)
            destination.Attributes = destinationAttributes & ~FileAttributes.ReadOnly;

        destination.CreationTimeUtc = creation;
        destination.LastWriteTimeUtc = lastWrite;
        destination.LastAccessTimeUtc = lastAccess;
        destination.Attributes = attributes;
        destination.Refresh();
        if (destination.Attributes != attributes || destination.CreationTimeUtc != creation ||
            destination.LastWriteTimeUtc != lastWrite || destination.LastAccessTimeUtc != lastAccess)
        {
            throw new IOException("Git seed template copy could not preserve filesystem metadata.");
        }
    }

    private static void TryRemove(string path)
    {
        try { SharedTestSupport.RemoveTempDirectory(path); }
        catch (Exception) { /* The assembly temp root cleanup also owns this directory. */ }
    }
}
