using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record TreeBuildOutputIdentity(
    string[] BuildArguments, string Configuration, string SdkVersion, string OperatingSystem, string Architecture)
{
    internal bool IsComplete => BuildArguments is { Length: > 0 } && BuildArguments.All(argument => argument is not null) &&
        !string.IsNullOrWhiteSpace(Configuration) &&
        !string.IsNullOrWhiteSpace(SdkVersion) && !string.IsNullOrWhiteSpace(OperatingSystem) &&
        !string.IsNullOrWhiteSpace(Architecture);
}

internal enum TreeBuildOutputRefusal
{
    NotFound,
    IdentityDiffers,
    IdentityIncomplete,
    CacheIoFailure,
    ManifestMismatch,
    FileSetMismatch,
    HashMismatch,
    Expired,
    NotAttempted,
}

internal readonly record struct TreeBuildOutputRestore(
    TreeBuildOutputRefusal? Refusal, int FileCount = 0, string? Detail = null)
{
    internal bool Hit => Refusal is null;

    internal string? ReceiptReason
    {
        get
        {
            var reason = Refusal?.ToReceiptReason();
            return reason is null || Detail is null ? reason : $"{reason}:{Detail}";
        }
    }
}

internal sealed class TreeBuildOutputStore(
    string root, TimeProvider? clock = null, Func<string, string>? contentHash = null, long? maxBytes = null)
{
    internal const string DirectoryName = "tree-output-store";
    private const string ManifestName = "manifest.json";
    private const string OutputsName = "outputs";
    internal const int EntryLimit = 48;
    private const int ManifestVersion = 1;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly long? byteBudget = maxBytes is < 0
        ? throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "The byte budget must be zero or greater.")
        : maxBytes;

    private sealed record Manifest(
        int Version, string TreeDigest, TreeBuildOutputIdentity Identity, Dictionary<string, string> Files);

    private sealed class RestoreRollbackException(string staging, Exception cause) :
        InvalidOperationException($"Could not roll back a build output restore. Backups remain at {staging}.", cause);

    internal static string StoreDirectory(string storageRoot) => Path.Combine(storageRoot, DirectoryName);

    internal long? ByteBudget => byteBudget;

    internal static TreeBuildOutputStore? ForRepository(string worktree, long? maxBytes = null,
        DotnetBuildStorageRoot? storageRoot = null)
    {
        var result = GitCli.Run(worktree, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var common = result.Output.Trim();
        if (result.ExitCode != 0 || !Path.IsPathFullyQualified(common)) return null;
        var repository = TreeBuildOutputStore.HashKey(System.OperatingSystem.IsWindows() ? common.ToUpperInvariant() : common);
        var directory = StoreDirectory((storageRoot ?? DotnetBuildStorageLayout.CaptureStorageRoot()).RootPath);
        return new(Path.Combine(directory, repository), maxBytes: TreeBuildOutputStoreBudget.Resolve(maxBytes));
    }

    internal static string HashKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string IdentityKey(TreeBuildOutputIdentity identity) => HashKey(JsonSerializer.Serialize(identity, Json));
    internal static bool HasTreeDigest(string digest) => BuildReceipt.Digest(digest) != "unresolved";

    public string GetSizeReport()
    {
        long bytes = 0;
        if (Attributes(root) is not null)
        {
            using var gate = LockStore();
            bytes = ListEntries(ListTrees()).Sum(entry => EntryBytes(entry));
        }

        return FormattableString.Invariant(
            $"stored-bytes={bytes} size-budget-bytes={byteBudget?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
    }

    internal readonly record struct EntrySize(string Path, DateTime LastWriteTimeUtc, long Bytes, bool HasLinks);

    internal IReadOnlyList<EntrySize>? TryListEntrySizes(out bool skipped)
    {
        var hasSkippedEntries = false;
        void SkipEntry() => hasSkippedEntries = true;

        try
        {
            using var gate = LockStoreForSweep();
            var sizes = new List<EntrySize>();
            foreach (var entry in ListEntries(ListTrees(SkipEntry), SkipEntry))
            {
                RequireDirectory(entry.FullName);
                var hasLinks = false;
                var bytes = EntryBytes(entry, () => hasLinks = true);
                hasSkippedEntries |= hasLinks;
                sizes.Add(new(entry.FullName, entry.LastWriteTimeUtc, bytes, hasLinks));
            }
            skipped = hasSkippedEntries;
            return sizes;
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
            skipped = true;
            return null;
        }
    }

    internal bool TryRemoveEntry(EntrySize candidate)
    {
        try
        {
            using var gate = LockStoreForSweep();
            var entry = new DirectoryInfo(candidate.Path);
            var tree = entry.Parent;
            if (tree?.Parent is not { } store || !IsTreeName(tree.Name) ||
                !store.FullName.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), PathComparison))
                return false;

            RequireDirectory(tree.FullName);
            RequireDirectory(entry.FullName);
            if (entry.LastWriteTimeUtc != candidate.LastWriteTimeUtc) return false;

            var hasLinks = false;
            var bytes = EntryBytes(entry, () => hasLinks = true);
            if (hasLinks || bytes != candidate.Bytes || !DeleteDirectory(entry.FullName)) return false;

            // Removing an empty parent is housekeeping after the entry removal has succeeded.
            try
            {
                if (!tree.EnumerateFileSystemInfos().Any()) tree.Delete();
            }
            catch (Exception error) when (IsCacheFailure(error)) { }
            return true;
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
            return false;
        }
    }

    internal bool Publish(string treeDigest, TreeBuildOutputIdentity identity, string artifactsPath,
        CancellationToken cancellationToken = default, Action? validatePublication = null)
    {
        if (!HasTreeDigest(treeDigest) || !identity.IsComplete) return false;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RejectOverlappingRoots(artifactsPath);
            Directory.CreateDirectory(root);
            using var gate = LockStore();
            var entry = EntryPath(treeDigest, identity);
            Prune(entry, UtcNow());
            var staging = Path.Combine(root, "_staging");
            DeleteDirectory(staging);
            try
            {
                var outputs = Path.Combine(staging, OutputsName);
                Directory.CreateDirectory(outputs);
                var files = ListFiles(artifactsPath, buildOutputsOnly: true);
                if (files.Count == 0) return false;
                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (relative, source) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var copy = Path.Combine(outputs, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(source, copy);
                    hashes.Add(relative, HashFile(copy));
                }

                File.WriteAllText(Path.Combine(staging, ManifestName),
                    JsonSerializer.Serialize(new Manifest(ManifestVersion, treeDigest, identity, hashes), Json));
                cancellationToken.ThrowIfCancellationRequested();
                validatePublication?.Invoke();
                var tree = Path.GetDirectoryName(entry)!;
                Directory.CreateDirectory(tree);
                RequireDirectory(tree);
                // The previous snapshot remains available until the replacement is complete.
                DeleteDirectory(entry);
                var publishedAt = UtcNow();
                Directory.SetLastWriteTimeUtc(staging, publishedAt);
                Directory.Move(staging, entry);
                Prune(entry, publishedAt);
                return true;
            }
            finally
            {
                CleanupDirectory(staging);
            }
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
            WarnPublishFailure(error);
            return false;
        }
    }

    internal TreeBuildOutputRestore TryRestore(string treeDigest, TreeBuildOutputIdentity? identity,
        string targetArtifactsPath, CancellationToken cancellationToken = default,
        Action<string>? prepareStagedTarget = null, Action? validateTarget = null)
    {
        if (!HasTreeDigest(treeDigest)) return new(TreeBuildOutputRefusal.NotFound);
        if (identity is null || !identity.IsComplete) return new(TreeBuildOutputRefusal.IdentityIncomplete);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RejectOverlappingRoots(targetArtifactsPath);
            if (Attributes(root) is null) return new(TreeBuildOutputRefusal.NotFound);
            using var gate = LockStore();
            var now = UtcNow();
            var entry = EntryPath(treeDigest, identity);
            var tree = Path.GetDirectoryName(entry)!;
            TreeBuildOutputRestore? result = null;
            if (Attributes(tree) is not null)
            {
                RequireDirectory(tree);
                if (Attributes(entry) is not null)
                {
                    RequireDirectory(entry);
                    result = now - Directory.GetLastWriteTimeUtc(entry) > MaxAge
                        ? new(TreeBuildOutputRefusal.Expired)
                        : RestoreEntry(entry, treeDigest, identity, targetArtifactsPath,
                            cancellationToken, prepareStagedTarget, validateTarget);
                }
            }

            if (result is { Hit: true } hit)
            {
                // Once installed, the target is usable even if cache maintenance fails.
                var restoredAt = UtcNow();
                try { Directory.SetLastWriteTimeUtc(entry, restoredAt); }
                catch (Exception error) when (IsCacheFailure(error)) { }
                try { Prune(entry, restoredAt); }
                catch (Exception error) when (IsCacheFailure(error)) { }
                return hit;
            }

            Prune(result is { Refusal: not TreeBuildOutputRefusal.Expired } ? entry : null, now);
            return result ?? new(Attributes(tree) is null
                ? TreeBuildOutputRefusal.NotFound : TreeBuildOutputRefusal.IdentityDiffers);
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
            return new(TreeBuildOutputRefusal.CacheIoFailure, Detail: error.GetType().Name);
        }
    }

    private TreeBuildOutputRestore RestoreEntry(string entry, string treeDigest, TreeBuildOutputIdentity identity,
        string targetArtifactsPath, CancellationToken cancellationToken, Action<string>? prepareStagedTarget,
        Action? validateTarget)
    {
        var manifestPath = Path.Combine(entry, ManifestName);
        if ((Attributes(manifestPath) & FileAttributes.ReparsePoint) is not (null or 0))
            return new(TreeBuildOutputRefusal.ManifestMismatch);
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), Json);
        if (manifest is not { Version: ManifestVersion, Files.Count: > 0, Identity.IsComplete: true } ||
            manifest.TreeDigest != treeDigest || IdentityKey(manifest.Identity) != IdentityKey(identity))
            return new(TreeBuildOutputRefusal.ManifestMismatch);

        var outputs = ListFiles(Path.Combine(entry, OutputsName));
        if (outputs.Count != manifest.Files.Count ||
            outputs.Keys.Any(path => IsBuildMetadata(path.Split(Path.DirectorySeparatorChar, 2)[0])))
            return new(TreeBuildOutputRefusal.FileSetMismatch);
        // Use only paths enumerated under the snapshot root. Prove every hash before the first copy.
        foreach (var (relative, source) in outputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!manifest.Files.TryGetValue(relative, out var expected))
                return new(TreeBuildOutputRefusal.FileSetMismatch);
            if (HashFile(source) != expected)
                return new(TreeBuildOutputRefusal.HashMismatch);
        }

        StageAndInstall(outputs, manifest.Files, targetArtifactsPath, cancellationToken, prepareStagedTarget, validateTarget);
        return new(null, outputs.Count);
    }

    private void StageAndInstall(Dictionary<string, string> outputs, Dictionary<string, string> hashes,
        string targetPath, CancellationToken cancellationToken, Action<string>? prepareStagedTarget, Action? validateTarget)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        var parent = Path.GetDirectoryName(target) ?? throw new IOException("The artifacts root has no parent.");
        CheckDirectoryPath(target);
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".tree-restore-{Guid.NewGuid():N}");
        var payload = Path.Combine(staging, OutputsName);
        Directory.CreateDirectory(payload);
        var keepBackups = false;
        try
        {
            foreach (var (relative, source) in outputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var copy = Path.Combine(payload, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(source, copy);
                if (HashFile(copy) != hashes[relative])
                    throw new IOException("A stored build output changed during restore.");
            }

            prepareStagedTarget?.Invoke(payload);
            cancellationToken.ThrowIfCancellationRequested();
            InstallFiles(ListFiles(payload), target, staging, validateTarget);
        }
        catch (RestoreRollbackException)
        {
            keepBackups = true;
            throw;
        }
        finally
        {
            if (!keepBackups) CleanupDirectory(staging);
        }
    }

    private static void InstallFiles(Dictionary<string, string> files, string target, string staging, Action? validateTarget)
    {
        var installed = new List<(string Destination, string? Backup)>();
        var createdDirectories = new List<string>();
        var destinations = files.Select(file => (Source: file.Value, Destination: Path.Combine(target, file.Key))).ToArray();
        foreach (var (_, destination) in destinations)
        {
            CheckDirectoryPath(Path.GetDirectoryName(destination)!);
            if ((Attributes(destination) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) is not (null or 0))
                throw new IOException("The restore would replace a directory or link.");
        }
        try
        {
            foreach (var (source, destination) in destinations)
            {
                CreateTargetDirectory(Path.GetDirectoryName(destination)!, createdDirectories);
                if (File.Exists(destination))
                {
                    var backup = Path.Combine(staging, $"backup-{installed.Count}");
                    File.Replace(source, destination, backup);
                    installed.Add((destination, backup));
                }
                else
                {
                    File.Move(source, destination);
                    installed.Add((destination, null));
                }
            }
            validateTarget?.Invoke();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            try
            {
                foreach (var (destination, backup) in Enumerable.Reverse(installed))
                {
                    if (backup is null) File.Delete(destination);
                    else File.Move(backup, destination, overwrite: true);
                }
                foreach (var directory in Enumerable.Reverse(createdDirectories)) Directory.Delete(directory);
            }
            catch (Exception rollbackError) when (IsCacheFailure(rollbackError))
            {
                throw new RestoreRollbackException(staging, new AggregateException(error, rollbackError));
            }
            throw;
        }
    }

    private static void CreateTargetDirectory(string path, List<string> created)
    {
        if (Directory.Exists(path)) return;
        CreateTargetDirectory(Path.GetDirectoryName(path)!, created);
        Directory.CreateDirectory(path);
        created.Add(path);
    }

    internal static void CheckDirectoryPath(string path)
    {
        var ancestors = new Stack<string>();
        for (string? directory = path; directory is not null; directory = Path.GetDirectoryName(directory))
            ancestors.Push(directory);
        while (ancestors.TryPop(out var ancestor))
            if (Attributes(ancestor) is { } attributes &&
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("The build output path contains a file or link.");
    }

    private static Dictionary<string, string> ListFiles(string directory, bool buildOutputsOnly = false)
    {
        RequireDirectory(directory);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
        {
            foreach (var entry in new DirectoryInfo(parent).EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(directory, entry.FullName);
                if (buildOutputsOnly && parent == directory && IsBuildMetadata(relative)) continue;
                if (IsLink(entry.Attributes))
                    throw new IOException("Build output snapshots cannot contain links.");
                if (entry is DirectoryInfo) pending.Push(entry.FullName);
                else files.Add(relative, entry.FullName);
            }
        }
        return files;
    }

    private static bool IsBuildMetadata(string name) =>
        name.Equals(DotnetBuildEnvironmentManager.ArtifactsOwnerFileName, PathComparison) ||
        name.Equals(AcceptanceAttemptArtifactCustody.MarkerFileName, PathComparison) ||
        name.Equals("tmp", PathComparison) ||
        name.Equals("worker-host-builds", PathComparison);

    private FileStream LockStore()
    {
        RequireDirectory(root);
        // Coordinate publish, validation and eviction across processes. A busy store is a cache refusal.
        return new FileStream(Path.Combine(root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private FileStream LockStoreForSweep()
    {
        CheckDirectoryPath(root);
        if (Attributes(Path.Combine(root, ".lock")) is { } attributes && IsLink(attributes))
            throw new IOException("The build output store lock is a link.");
        return LockStore();
    }

    private string EntryPath(string treeDigest, TreeBuildOutputIdentity identity) =>
        Path.GetFullPath(Path.Combine(root, HashKey(treeDigest), IdentityKey(identity)));

    private static bool IsTreeName(string name) => name.Length == 64 && name.All(Uri.IsHexDigit);

    private IEnumerable<DirectoryInfo> ListTrees(Action? onLinkSkipped = null) =>
        new DirectoryInfo(root).EnumerateDirectories()
            .Where(directory => IsTreeName(directory.Name) && !IsLink(directory.Attributes, onLinkSkipped));

    private static IEnumerable<DirectoryInfo> ListEntries(IEnumerable<DirectoryInfo> trees, Action? onLinkSkipped = null)
    {
        foreach (var tree in trees)
        {
            RequireDirectory(tree.FullName);
            foreach (var entry in tree.EnumerateDirectories())
                if (!IsLink(entry.Attributes, onLinkSkipped))
                    yield return entry;
        }
    }

    private static bool IsLink(FileAttributes attributes, Action? onLinkSkipped = null)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0) return false;
        onLinkSkipped?.Invoke();
        return true;
    }

    private static long EntryBytes(DirectoryInfo entry, Action? onLinkSkipped = null)
    {
        var files = new FileSystemEnumerable<long>(entry.FullName, (ref FileSystemEntry file) => file.Length,
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry file) => !IsLink(file.Attributes),
            ShouldIncludePredicate = (ref FileSystemEntry file) => !IsLink(file.Attributes, onLinkSkipped) && !file.IsDirectory,
        };
        return files.Sum();
    }

    private DateTime UtcNow() => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private void Prune(string? requestedEntry, DateTime now)
    {
        var trees = ListTrees().ToArray();
        var entries = ListEntries(trees).OrderByDescending(entry => entry.LastWriteTimeUtc)
            .ThenBy(entry => entry.FullName, StringComparer.Ordinal).ToArray();
        var protectedEntry = entries.FirstOrDefault(entry => entry.FullName.Equals(requestedEntry, PathComparison));
        var otherSlots = EntryLimit - (protectedEntry is null ? 0 : 1);
        var retained = new List<DirectoryInfo>();
        foreach (var entry in entries)
        {
            if (entry == protectedEntry) retained.Add(entry);
            else if (otherSlots == 0 || now - entry.LastWriteTimeUtc > MaxAge) DeleteDirectory(entry.FullName);
            else
            {
                retained.Add(entry);
                otherSlots--;
            }
        }

        if (byteBudget is { } budget)
        {
            var byLastUse = retained.OrderBy(entry => entry.LastWriteTimeUtc)
                .ThenBy(entry => entry.FullName, StringComparer.Ordinal)
                .Select(entry => (Entry: entry, Bytes: EntryBytes(entry))).ToArray();
            foreach (var entry in OverBudget(byLastUse, protectedEntry, budget))
                DeleteDirectory(entry.FullName);
        }
        foreach (var tree in trees)
            if (!tree.EnumerateFileSystemInfos().Any()) tree.Delete();
    }

    internal static IEnumerable<DirectoryInfo> OverBudget(
        (DirectoryInfo Entry, long Bytes)[] byLastUse, DirectoryInfo? protectedEntry, long budget)
    {
        var total = byLastUse.Sum(item => item.Bytes);
        foreach (var (entry, bytes) in byLastUse)
        {
            if (total <= budget) yield break;
            if (entry == protectedEntry) continue;
            yield return entry;
            total -= bytes;
        }
    }

    private void RejectOverlappingRoots(string artifactsPath)
    {
        var storeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var artifacts = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artifactsPath));
        if (storeRoot.Equals(artifacts, PathComparison) ||
            storeRoot.StartsWith(artifacts + Path.DirectorySeparatorChar, PathComparison) ||
            artifacts.StartsWith(storeRoot + Path.DirectorySeparatorChar, PathComparison))
            throw new IOException("The output store and build artifacts must be separate.");
        CheckDirectoryPath(storeRoot);
        CheckDirectoryPath(artifacts);
    }

    private string HashFile(string path)
    {
        if (contentHash is not null) return contentHash(path);
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RequireDirectory(string path)
    {
        if ((Attributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("A build output directory is missing or is a link.");
    }

    private static bool DeleteDirectory(string path)
    {
        if (Attributes(path) is null) return false;
        RequireDirectory(path);
        RecursiveDirectoryRemoval.Delete(path);
        return true;
    }

    private static void CleanupDirectory(string path)
    {
        try { DeleteDirectory(path); }
        catch (Exception error) when (IsCacheFailure(error)) { }
    }

    internal static bool IsCacheFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;

    internal static void WarnPublishFailure(Exception error)
    {
        try { Console.Error.WriteLine($"warning: tree build output publication skipped: {error.GetType().Name}"); }
        catch (IOException) { }
    }
}

internal sealed class TreeBuildOutputReuse(
    Func<DotnetTestBuildPhase, DotnetBuildEnvironment, Task<TreeBuildOutputIdentityResolution>> resolveIdentityWithReason,
    Func<TreeBuildOutputStore?> resolveStore,
    Func<string, bool>? matchesLiveTree = null,
    Action<DotnetBuildEnvironment, string>? prepareStagedTarget = null,
    CancellationToken cancellationToken = default)
{
    internal TreeBuildOutputReuse(Func<TreeBuildOutputStore?> resolveStore,
        Func<DotnetTestBuildPhase, DotnetBuildEnvironment, Task<TreeBuildOutputIdentity?>> resolveIdentity,
        Func<string, bool>? matchesLiveTree = null,
        Action<DotnetBuildEnvironment, string>? prepareStagedTarget = null,
        CancellationToken cancellationToken = default)
        : this(async (phase, environment) =>
            {
                var identity = await resolveIdentity(phase, environment).ConfigureAwait(false);
                return identity is null
                    ? TreeBuildOutputIdentityResolution.Refused(TreeBuildOutputNotAttemptedReason.IdentityUnresolved)
                    : TreeBuildOutputIdentityResolution.Resolved(identity);
            }, resolveStore, matchesLiveTree, prepareStagedTarget, cancellationToken) { }

    internal TreeBuildOutputReuse(TreeBuildOutputStore store,
        Func<DotnetTestBuildPhase, DotnetBuildEnvironment, Task<TreeBuildOutputIdentity?>> resolveIdentity)
        : this(() => store, resolveIdentity) { }

    internal static TreeBuildOutputReuse ForProduction(string worktree, IAcceptanceRunExecutionContext? context,
        DotnetBuildStorageRoot storageRoot, long maxBytes) =>
        new((phase, environment) => TreeBuildOutputIdentityResolver.ResolveDetailedAsync(phase.BuildArguments, environment, worktree,
                context?.Settings.DeclaredToolHomes, context?.CancellationToken ?? CancellationToken.None),
            () => TreeBuildOutputStore.ForRepository(worktree, maxBytes, storageRoot),
            digest => WorktreeTreeDigest.TryCompute(worktree, out var live, out _) &&
                string.Equals(live, BuildReceipt.Digest(digest), StringComparison.Ordinal),
            (environment, staged) => PrepareProductionTarget(environment, staged, context?.ArtifactCustody),
            context?.CancellationToken ?? CancellationToken.None);

    internal static Task<Attempt?> TryRestoreAsync(DotnetTestBuildPhase phase, BuildReceiptSite? site) =>
        site?.Reuse is { } reuse ? reuse.RestoreAsync(phase, site.TreeDigest) : Task.FromResult<Attempt?>(null);

    private async Task<Attempt?> RestoreAsync(DotnetTestBuildPhase phase, string digest)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TreeBuildOutputStore.HasTreeDigest(digest))
        {
            phase.TreeOutputRestore = new(TreeBuildOutputRefusal.NotFound);
            return null;
        }

        var environment = phase.BuildEnvironment!;
        var wall = Stopwatch.StartNew();
        var restoreStarted = false;
        try
        {
            if (matchesLiveTree?.Invoke(digest) == false)
                return Refuse(TreeBuildOutputNotAttemptedReason.LiveTreeMismatch);
            if (resolveStore() is not { } store)
                return Refuse(TreeBuildOutputNotAttemptedReason.NoStore);
            var resolution = await resolveIdentityWithReason(phase, environment).ConfigureAwait(false);
            if (resolution.FailureReason is { } failureReason)
                return Refuse(failureReason, resolution.FailureDetail);
            if (resolution.Identity is not { IsComplete: true } identity)
                return Refuse(TreeBuildOutputNotAttemptedReason.IdentityIncomplete);

            var artifactsPath = environment.ArtifactsPath;
            restoreStarted = true;
            var restore = store.TryRestore(digest, identity, artifactsPath, cancellationToken, staged =>
            {
                ValidateTarget();
                prepareStagedTarget?.Invoke(environment, staged);
            }, ValidateTarget);
            phase.TreeOutputRestore = restore;
            (AcceptanceCheckResult Result, bool Retried)? buildResult = null;
            if (restore.Hit)
            {
                buildResult = (new AcceptanceCheckResult("build", true, 0, null,
                    artifactsPath, "goal-acceptance-verifier", environment.LeaseId,
                    wall.ElapsedMilliseconds, ResultSummary:
                    $"tree-output-reuse status=hit tree={digest} identity={TreeBuildOutputStore.IdentityKey(identity)} files={restore.FileCount}"), false);
            }
            return new Attempt(store, digest, identity, artifactsPath, matchesLiveTree, cancellationToken, buildResult);
        }
        catch (Exception error) when (TreeBuildOutputStore.IsCacheFailure(error) || error is Win32Exception)
        {
            phase.TreeOutputRestore = new(
                restoreStarted ? TreeBuildOutputRefusal.CacheIoFailure : TreeBuildOutputRefusal.NotAttempted,
                Detail: error.GetType().Name);
            return null;
        }

        Attempt? Refuse(string reason, string? failureDetail = null)
        {
            var detail = TreeBuildOutputNotAttemptedReason.Detail(reason);
            if (reason == TreeBuildOutputNotAttemptedReason.IdentityProbeNonzeroExit && !string.IsNullOrEmpty(failureDetail))
                detail += $"; {failureDetail}";
            phase.TreeOutputRestore = new(TreeBuildOutputRefusal.NotAttempted, Detail: detail);
            return null;
        }

        void ValidateTarget()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (matchesLiveTree?.Invoke(digest) == false)
                throw new IOException("The candidate tree changed during build output restore.");
        }
    }

    internal sealed record Attempt(TreeBuildOutputStore Store, string Digest, TreeBuildOutputIdentity Identity,
        string ArtifactsPath, Func<string, bool>? MatchesLiveTree, CancellationToken CancellationToken,
        (AcceptanceCheckResult Result, bool Retried)? BuildResult)
    {
        internal void PublishAfterBuild(AcceptanceCheckResult result)
        {
            if (!result.Passed || result.LockRemediationApplied ||
                !string.Equals(result.ArtifactsPath, ArtifactsPath, StringComparison.Ordinal)) return;
            CancellationToken.ThrowIfCancellationRequested();
            if (MatchesLiveTree?.Invoke(Digest) == false) return;
            Store.Publish(Digest, Identity, ArtifactsPath, CancellationToken, () =>
            {
                if (MatchesLiveTree?.Invoke(Digest) == false)
                    throw new IOException("The candidate tree changed during build output publication.");
            });
        }
    }

    internal static void PrepareProductionTarget(DotnetBuildEnvironment environment, string staged,
        AcceptanceAttemptArtifactCustodyContext? custody)
    {
        var artifacts = environment.ArtifactsPath;
        AcceptanceAttemptArtifactCustody.ThrowIfLiveCustodianBlocksTakeover(artifacts, custody?.AttemptId);
        var ownerName = DotnetBuildEnvironmentManager.ArtifactsOwnerFileName;
        var marker = Path.Combine(artifacts, ownerName);
        if (File.Exists(marker))
        {
            if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The build artifacts owner marker is a link.");
            using var json = JsonDocument.Parse(File.ReadAllText(marker));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("ownerToken", out var token) ||
                token.ValueKind != JsonValueKind.String || token.GetString() != environment.SlotOwnerToken)
                throw new IOException("The build artifacts belong to another lease.");
        }
        else
        {
            if (Directory.Exists(artifacts) && Directory.EnumerateFileSystemEntries(artifacts).Any())
                throw new IOException("The existing build artifacts have no owner marker.");
            var owner = new DotnetBuildEnvironmentManager.ArtifactsOwnerMarker(1, environment.SlotOwnerToken,
                Environment.ProcessId, Environment.MachineName, DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(staged, ownerName),
                JsonSerializer.Serialize(owner, DotnetBuildEnvironmentManager.JsonOptions));
        }

        if (custody is not null)
            AcceptanceAttemptArtifactCustody.Write(staged, custody.AttemptId, custody.LivenessCheckHint, custody.OwnerProcessId);

        // src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TreeBuildOutputStore.cs:244 stages beside the target.
        // Files copied there can inherit Low, which both File.Replace (:294) and File.Move (:299)
        // carry into the target. Prepare the staged files before either install operation.
        AcceptanceGateIntegrityNormalizer.Normalize(staged);
    }
}

internal static class TreeBuildOutputRefusalExtensions
{
    internal static string ToReceiptReason(this TreeBuildOutputRefusal refusal) => refusal switch
    {
        TreeBuildOutputRefusal.NotFound => "not-found",
        TreeBuildOutputRefusal.IdentityDiffers => "identity-differs",
        TreeBuildOutputRefusal.IdentityIncomplete => "identity-incomplete",
        TreeBuildOutputRefusal.CacheIoFailure => "cache-io-failure",
        TreeBuildOutputRefusal.ManifestMismatch => "manifest-mismatch",
        TreeBuildOutputRefusal.FileSetMismatch => "file-set-mismatch",
        TreeBuildOutputRefusal.HashMismatch => "hash-mismatch",
        TreeBuildOutputRefusal.Expired => "expired",
        TreeBuildOutputRefusal.NotAttempted => "not-attempted",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal))
    };
}
