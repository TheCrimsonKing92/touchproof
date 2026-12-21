using static InProcessGitFunnelCensusShapeParityTests;

internal static class InProcessGitFunnelRepositoryStateSeedTemplate
{
    internal enum Variant
    {
        AutocrlfTrueStaged,
        AutocrlfInputStaged,
        BinaryBlobCommitted,
        LongLineStaged,
        ExecutableCommitted,
        InvalidUtf8Staged,
        IdentityNameUnsetStaged,
        LargeBlobCommitted,
    }

    private const string CopyLabel = "Repository-state Git seed";
    internal static readonly DateTime PinnedWorkFileTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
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
            GitSeedDirectoryCopy.CopyDirectory(new DirectoryInfo(source), Directory.CreateDirectory(destination), CopyLabel);
        }
        catch (Exception error) when (error is not GitSeedDirectoryCopy.SeedCopyException)
        {
            throw new IOException($"{CopyLabel} copy failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
    }

    internal static SortedDictionary<string, byte[]> ReadFiles(Variant variant)
    {
        var root = Templates[(int)variant].Value;
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                files.Add(Path.GetRelativePath(root, path), File.ReadAllBytes(path));
        }
        catch (Exception error)
        {
            throw new IOException($"{CopyLabel} snapshot failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }

        return files;
    }

    private static string BuildOutsideCallerScope(Variant variant)
    {
        // A dedicated thread keeps the one-time setup outside caller launch observations.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        return Task.Factory.StartNew(() => Build(variant), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
    }

    private static string Build(Variant variant)
    {
        Interlocked.Increment(ref BuildCounts[(int)variant]);
        string? root = null;
        try
        {
            var repository = SharedTestSupport.CreateTempDirectory();
            root = repository;
            BuildVariant(repository, variant);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryRemove(repository);
            return repository;
        }
        catch (Exception error)
        {
            if (root is not null) TryRemove(root);
            throw new InvalidOperationException(
                $"{CopyLabel} setup failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
    }

    private static void BuildVariant(string root, Variant variant)
    {
        var tracked = Path.Combine(root, "seed.txt");
        if (variant == Variant.ExecutableCommitted)
        {
            // A mode-only update can retain stat data from the initial add.
            RunReal(root, "init", "-b", "main");
            RunReal(root, "config", "user.name", "Census Tests");
            RunReal(root, "config", "user.email", "census@example.com");
            File.WriteAllText(tracked, "seed\n");
            PinWorkFileTime(tracked);
            RunReal(root, "add", "seed.txt");
            RunReal(root, "commit", "-m", "Seed");
            RunReal(root, "update-index", "--chmod=+x", "seed.txt");
            RunReal(root, "commit", "-m", "Commit fixture");
            return;
        }

        InProcessGitFunnelSeedTemplate.CopyTo(root);
        switch (variant)
        {
            case Variant.AutocrlfTrueStaged:
            case Variant.AutocrlfInputStaged:
                RunReal(root, "config", "core.autocrlf", variant == Variant.AutocrlfTrueStaged ? "true" : "input");
                File.WriteAllText(tracked, "seed\r\nstaged\r\n");
                break;
            case Variant.BinaryBlobCommitted:
                File.WriteAllBytes(tracked, [1, 0, 2]);
                break;
            case Variant.LongLineStaged:
                File.WriteAllText(tracked, new string('x', 500) + "\n");
                break;
            case Variant.InvalidUtf8Staged:
                File.WriteAllBytes(tracked, [0xff, 0xfe, 10]);
                break;
            case Variant.IdentityNameUnsetStaged:
                RunReal(root, "config", "--unset", "user.name");
                File.WriteAllText(tracked, "staged\n");
                break;
            case Variant.LargeBlobCommitted:
                File.WriteAllText(tracked, new string('x', 8192));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, "No repository-state seed was arranged.");
        }

        PinWorkFileTime(tracked);
        RunReal(root, "add", "seed.txt");
        if (variant == Variant.BinaryBlobCommitted)
            RunReal(root, "commit", "-m", "Commit fixture");
        if (variant == Variant.LargeBlobCommitted)
            RunReal(root, "commit", "-m", "Large blob");
    }

    private static void PinWorkFileTime(string path)
    {
        File.SetCreationTimeUtc(path, PinnedWorkFileTime);
        File.SetLastWriteTimeUtc(path, PinnedWorkFileTime);
    }

    private static void TryRemove(string path)
    {
        try { SharedTestSupport.RemoveTempDirectory(path); }
        catch (Exception) { /* The assembly temp root cleanup also owns this directory. */ }
    }
}
