using System.Text;

internal static class InProcessGitFunnelShowFormsSeedTemplate
{
    internal enum Variant { Default, LargeBlob, InvalidUtf8, ZeroDate }

    private static readonly IReadOnlyDictionary<string, string> CommitDates = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_DATE"] = "2026-01-01T03:04:05+01:00",
        ["GIT_COMMITTER_DATE"] = "2026-01-02T03:04:05+02:30"
    };

    private static readonly Lazy<string>[] Templates = Enum.GetValues<Variant>()
        .Select(variant => new Lazy<string>(() => BuildOutsideCallerScope(variant),
            LazyThreadSafetyMode.ExecutionAndPublication))
        .ToArray();
    private static readonly int[] BuildCounts = new int[Templates.Length];

    internal static int BuildCount(Variant variant) => Volatile.Read(ref BuildCounts[(int)variant]);

    internal static void CopyTo(string destination, Variant variant)
    {
        var source = Templates[(int)variant].Value;
        try
        {
            CopyDirectory(new DirectoryInfo(source), Directory.CreateDirectory(destination));
        }
        catch (Exception error) when (error is not SeedCopyException)
        {
            // Filesystem exceptions can contain the private source path.
            throw new IOException($"Show-forms Git seed copy failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
    }

    internal static SortedDictionary<string, byte[]> ReadFiles(Variant variant)
    {
        var root = Templates[(int)variant].Value;
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            ReadDirectory(new DirectoryInfo(root));
        }
        catch (Exception error) when (error is not SeedCopyException)
        {
            throw new IOException($"Show-forms Git seed snapshot failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }

        return files;

        void ReadDirectory(DirectoryInfo directory)
        {
            RequireIndependentEntry(directory);
            foreach (var file in directory.EnumerateFiles())
            {
                RequireIndependentEntry(file);
                files.Add(Path.GetRelativePath(root, file.FullName), File.ReadAllBytes(file.FullName));
            }

            foreach (var child in directory.EnumerateDirectories())
                ReadDirectory(child);
        }
    }

    private static string BuildOutsideCallerScope(Variant variant)
    {
        // Use a dedicated thread so synchronous waiting cannot inline setup into a caller's observation scope.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        return Task.Factory.StartNew(() => Build(variant), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
    }

    private static string Build(Variant variant)
    {
        Interlocked.Increment(ref BuildCounts[(int)variant]);
        string? path = null;
        try
        {
            var root = SharedTestSupport.CreateTempDirectory();
            path = root;
            using var observation = InProcessGitFunnel.Observe(realOnly: true);
            RunRealGit(root, "init", "-b", "main");
            RunRealGit(root, "config", "user.name", "Show Tests");
            RunRealGit(root, "config", "user.email", "show@example.com");
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            File.WriteAllText(Path.Combine(root, "nested", "child.txt"), "child\n");
            var blob = variant switch
            {
                Variant.LargeBlob => Encoding.UTF8.GetBytes(new string('x', 4097)),
                Variant.InvalidUtf8 => new byte[] { 0xff },
                _ => Encoding.UTF8.GetBytes("seed é\r\nsecond line with no ending")
            };
            File.WriteAllBytes(Path.Combine(root, "seed.txt"), blob);
            RunRealGit(root, "add", "seed.txt", "nested/child.txt");
            if (variant == Variant.ZeroDate)
                InProcessGitFunnelCensusShapeParityTests.RunReal(root, "commit", "-m", "Seed");
            else
                RunRealGit(root, "commit", "-m", "Seed");

            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryRemove(root);
            return root;
        }
        catch (Exception error)
        {
            if (path is not null) TryRemove(path);
            // Git and the filesystem can both include the private path in their diagnostics.
            throw new InvalidOperationException(
                $"Show-forms Git seed setup failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
    }

    private static void RunRealGit(string root, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(root, arguments, CommitDates);
        Assert.NotNull(result.ChildProcessId);
        Assert.True(result.Succeeded, result.ToString());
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
            throw new SeedCopyException("Show-forms Git seed encountered a reparse point.");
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
            throw new SeedCopyException("Show-forms Git seed copy could not preserve filesystem metadata.");
        }
    }

    private static void TryRemove(string path)
    {
        try { SharedTestSupport.RemoveTempDirectory(path); }
        catch (Exception) { /* The assembly temp root cleanup also owns this directory. */ }
    }

    private sealed class SeedCopyException(string message) : IOException(message);
}
