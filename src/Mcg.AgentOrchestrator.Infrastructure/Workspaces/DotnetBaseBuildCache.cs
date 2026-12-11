using System.Security.Cryptography;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record DotnetBaseBuildCacheProjectReceipt(
    string Project,
    string ProjectKey,
    string Status,
    string? Reason,
    string? ContentHash,
    string? MismatchedComponents = null);

internal sealed record DotnetBaseBuildCacheRestoreResult(
    string MainSha,
    IReadOnlyList<DotnetBaseBuildCacheProjectReceipt> Projects,
    IReadOnlyList<string> Evictions)
{
    public bool AllHit => Projects.Count > 0 && Projects.All(project => project.Status.Equals("hit", StringComparison.Ordinal));
}

internal sealed record DotnetBaseBuildCachePublishResult(
    string MainSha,
    IReadOnlyList<DotnetBaseBuildCacheProjectReceipt> Projects,
    IReadOnlyList<string> Evictions);

internal sealed class DotnetBaseBuildCache
{
    private const string CacheDirectoryName = "base-build-cache";
    private const string StagingDirectoryName = "_staging";
    private const string ManifestFileName = "manifest.json";
    private const int ManifestSchemaVersion = 2;
    private static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);
    private const int DefaultMaxEntries = 48;
    private readonly string _rootPath;
    private readonly int _maxEntries;
    private readonly TimeSpan _maxAge;
    private readonly Func<string, byte[]> _contentReader;

    public DotnetBaseBuildCache(
        string rootPath,
        int? maxEntries = null,
        TimeSpan? maxAge = null,
        Func<string, byte[]>? contentReader = null)
    {
        _rootPath = rootPath;
        _maxEntries = Math.Max(1, maxEntries ?? DefaultMaxEntries);
        _maxAge = maxAge ?? DefaultMaxAge;
        _contentReader = contentReader ?? File.ReadAllBytes;
    }

    public static DotnetBaseBuildCache Default() =>
        new(DotnetBuildEnvironmentManager.BaseBuildCacheRoot());

    public static DotnetBaseBuildCache Default(DotnetBuildStorageRoot storageRoot) =>
        new(DotnetBuildEnvironmentManager.BaseBuildCacheRoot(storageRoot));

    public static string DefaultRootPath(string isolatedRootBase) =>
        Path.Combine(isolatedRootBase, CacheDirectoryName);

    public DotnetBaseBuildCacheRestoreResult Probe(
        string mainSha,
        IReadOnlyList<string> projects,
        DotnetBaseBuildCacheIdentity identity)
    {
        Directory.CreateDirectory(_rootPath);
        var evictions = EvictExpiredAndOverflow();
        return new DotnetBaseBuildCacheRestoreResult(
            mainSha,
            ReadProjectReceipts(mainSha, artifactsPath: null, projects, identity),
            evictions);
    }

    public DotnetBaseBuildCacheRestoreResult Restore(
        string mainSha,
        string artifactsPath,
        IReadOnlyList<string> projects,
        DotnetBaseBuildCacheIdentity identity)
    {
        Directory.CreateDirectory(_rootPath);
        Directory.CreateDirectory(artifactsPath);
        var evictions = EvictExpiredAndOverflow();
        return new DotnetBaseBuildCacheRestoreResult(
            mainSha,
            ReadProjectReceipts(mainSha, artifactsPath, projects, identity),
            evictions);
    }

    private IReadOnlyList<DotnetBaseBuildCacheProjectReceipt> ReadProjectReceipts(
        string mainSha,
        string? artifactsPath,
        IReadOnlyList<string> projects,
        DotnetBaseBuildCacheIdentity identity)
    {
        var receipts = new List<DotnetBaseBuildCacheProjectReceipt>();

        foreach (var project in projects)
        {
            var projectKey = ProjectKey(project);
            if (!TryFingerprint(identity, project, out var fingerprint))
            {
                receipts.Add(new(project, projectKey, "miss", "not-found", null));
                continue;
            }
            var entryPath = EntryPath(mainSha, projectKey, fingerprint, identity);
            var manifest = TryReadManifest(entryPath);
            if (manifest is null)
            {
                receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "not-found", null,
                    DotnetBaseBuildCacheMissDetail.Describe(ReadSiblingComponents(entryPath, projectKey, fingerprint), identity.Components)));
                continue;
            }

            if (manifest.SchemaVersion != ManifestSchemaVersion ||
                !string.Equals(manifest.CompatibilityFingerprint, fingerprint, StringComparison.Ordinal) ||
                (identity.ProjectKeys.Length == 0 && !string.Equals(manifest.MainSha, mainSha, StringComparison.Ordinal)) ||
                !string.Equals(manifest.Project, project, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(manifest.ProjectKey, projectKey, StringComparison.Ordinal))
            {
                receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "invalid", null));
                continue;
            }

            string? currentHash;
            try
            {
                currentHash = ResolveEntryHash(entryPath, manifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "invalid", null));
                continue;
            }
            if (!string.Equals(currentHash, manifest.ContentHash, StringComparison.Ordinal))
            {
                receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "invalid", currentHash));
                continue;
            }

            if (artifactsPath is not null)
            {
                try
                {
                    ClearProjectArtifactRoots(artifactsPath, project);
                    foreach (var sourceRoot in ProjectArtifactRoots(entryPath, project))
                        CopyDirectory(sourceRoot, Path.Combine(artifactsPath, Path.GetRelativePath(entryPath, sourceRoot)));
                    // Recheck the copy, not only the source; source publication/eviction can race it.
                    if (!string.Equals(ProjectOutputHash(artifactsPath, project), manifest.ContentHash, StringComparison.Ordinal))
                        throw new InvalidDataException("Restored base-build payload hash did not match.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    ClearProjectArtifactRoots(artifactsPath, project);
                    receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "invalid", currentHash));
                    continue;
                }
            }

            Touch(entryPath);
            receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "hit", null, currentHash));
        }

        return receipts;
    }

    private IReadOnlyList<(string EntryName, string? Components)> ReadSiblingComponents(
        string entryPath, string projectKey, string fingerprint)
    {
        var siblings = new List<(string EntryName, string? Components)>();
        var parent = Path.GetDirectoryName(entryPath)!;
        try
        {
            if (!Directory.Exists(parent)) return siblings;
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                if (directory.Equals(entryPath, StringComparison.OrdinalIgnoreCase)) continue;
                var manifest = TryReadManifest(directory);
                if (manifest is not null && string.Equals(manifest.ProjectKey, projectKey, StringComparison.Ordinal) &&
                    !string.Equals(manifest.CompatibilityFingerprint, fingerprint, StringComparison.Ordinal))
                    siblings.Add((Path.GetFileName(directory), manifest.CompatibilityComponents));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must not turn a normal cache miss into a build failure.
            siblings.Clear();
        }
        return siblings;
    }

    public DotnetBaseBuildCachePublishResult Publish(
        string mainSha,
        string artifactsPath,
        IReadOnlyList<string> projects,
        DotnetBaseBuildCacheIdentity identity,
        IReadOnlyList<string>? reusedProjects = null)
    {
        Directory.CreateDirectory(_rootPath);
        var evictions = EvictExpiredAndOverflow();
        var receipts = new List<DotnetBaseBuildCacheProjectReceipt>();
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in reusedProjects ?? [])
        {
            if (!TryFingerprint(identity, project, out var fingerprint)) continue;
            var path = EntryPath(mainSha, ProjectKey(project), fingerprint, identity);
            if (Directory.Exists(path)) protectedPaths.Add(path);
        }
        foreach (var project in projects)
        {
            var projectKey = ProjectKey(project);
            if (!TryFingerprint(identity, project, out var fingerprint)) continue;
            var sourceRoots = ProjectArtifactRoots(artifactsPath, project)
                .Where(Directory.Exists)
                .ToArray();
            if (sourceRoots.Length != 2 || sourceRoots.Any(root => !Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any()))
            {
                receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "no-artifacts", null));
                continue;
            }

            var stagingPath = Path.Combine(_rootPath, StagingDirectoryName, $"{projectKey}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingPath);
            try
            {
                foreach (var sourceRoot in sourceRoots)
                {
                    var relativeRoot = Path.GetRelativePath(artifactsPath, sourceRoot);
                    CopyDirectory(sourceRoot, Path.Combine(stagingPath, relativeRoot));
                }

                var (hash, files) = HashDirectoryWithStats(
                    stagingPath,
                    excludeRootManifest: false,
                    _contentReader);
                File.WriteAllText(
                    Path.Combine(stagingPath, ManifestFileName),
                    JsonSerializer.Serialize(
                        new CacheEntryManifest(mainSha, project, projectKey, hash, DateTimeOffset.UtcNow, files, ManifestSchemaVersion,
                            fingerprint, string.IsNullOrEmpty(identity.Components) ? null : identity.Components),
                        new JsonSerializerOptions { WriteIndented = true }));

                var finalPath = EntryPath(mainSha, projectKey, fingerprint, identity);
                Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                if (Directory.Exists(finalPath))
                {
                    var existing = TryReadManifest(finalPath);
                    if (existing is null || existing.SchemaVersion != ManifestSchemaVersion ||
                        !string.Equals(existing.CompatibilityFingerprint, fingerprint, StringComparison.Ordinal) ||
                        (identity.ProjectKeys.Length == 0 && !string.Equals(existing.MainSha, mainSha, StringComparison.Ordinal)) ||
                        !string.Equals(existing.Project, project, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(existing.ProjectKey, projectKey, StringComparison.Ordinal) ||
                        !string.Equals(ResolveEntryHash(finalPath, existing, verifyContent: true), existing.ContentHash, StringComparison.Ordinal))
                    {
                        if (!TryDeleteDirectory(finalPath))
                        {
                            receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "invalid", null));
                            continue;
                        }
                    }
                }
                if (!Directory.Exists(finalPath))
                {
                    Directory.Move(stagingPath, finalPath);
                    protectedPaths.Add(finalPath);
                    Console.WriteLine($"BASE_BUILD_CACHE_STORE entry={Quote(Path.GetFileName(finalPath))} project={Quote(project)} main_sha={Quote(mainSha)} files={files.Count} bytes={files.Sum(file => file.Length)}");
                    Console.Out.Flush();
                    receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "published", null, hash));
                }
                else
                {
                    Touch(finalPath);
                    receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "hit", "already-published", hash));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cache publication cannot turn a successful cold build into a failed build.
                receipts.Add(new DotnetBaseBuildCacheProjectReceipt(project, projectKey, "miss", "invalid", null));
            }
            finally
            {
                TryDeleteDirectory(stagingPath);
            }
        }

        evictions.AddRange(EvictExpiredAndOverflow(protectedPaths));
        return new DotnetBaseBuildCachePublishResult(mainSha, receipts, evictions);
    }

    public static string ProjectOutputHash(string artifactsPath, string project)
    {
        var stagingPath = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("base-build-hash"), $"mcg-base-build-hash-{Guid.NewGuid():N}");
        try
        {
            foreach (var sourceRoot in ProjectArtifactRoots(artifactsPath, project).Where(Directory.Exists))
            {
                var relativeRoot = Path.GetRelativePath(artifactsPath, sourceRoot);
                CopyDirectory(sourceRoot, Path.Combine(stagingPath, relativeRoot));
            }

            return HashDirectory(stagingPath, excludeRootManifest: false, File.ReadAllBytes);
        }
        finally
        {
            TryDeleteDirectory(stagingPath);
        }
    }

    private List<string> EvictExpiredAndOverflow(IReadOnlySet<string>? protectedPaths = null)
    {
        var evicted = new List<string>();
        if (!Directory.Exists(_rootPath))
        {
            return evicted;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var entry in EnumerateEntries()
            .Where(entry => now - entry.LastWriteUtc > _maxAge && protectedPaths?.Contains(entry.Path) != true))
        {
            if (TryDeleteDirectory(entry.Path))
            {
                evicted.Add($"age:{entry.MainSha}/{entry.ProjectKey}");
            }
        }

        var remaining = EnumerateEntries()
            .OrderByDescending(entry => entry.LastWriteUtc)
            .ToArray();
        var victims = remaining.Where(entry => protectedPaths?.Contains(entry.Path) != true)
            .Reverse().Take(Math.Max(0, remaining.Length - _maxEntries)).Reverse();
        foreach (var entry in victims)
        {
            if (TryDeleteDirectory(entry.Path))
            {
                evicted.Add($"size:{entry.MainSha}/{entry.ProjectKey}");
            }
        }

        foreach (var eviction in evicted)
        {
            Console.WriteLine($"BASE_BUILD_CACHE_EVICT entry={Quote(eviction)}");
        }

        if (evicted.Count > 0)
        {
            Console.Out.Flush();
        }

        return evicted;
    }

    private IEnumerable<CacheEntry> EnumerateEntries()
    {
        foreach (var shaDirectory in Directory.EnumerateDirectories(_rootPath)
            .Where(path => !Path.GetFileName(path).Equals(StagingDirectoryName, StringComparison.OrdinalIgnoreCase)))
        {
            var name = Path.GetFileName(shaDirectory);
            var suffix = name[(name.LastIndexOf('-') + 1)..];
            if (File.Exists(Path.Combine(shaDirectory, ManifestFileName)) ||
                (suffix.Length == 64 && suffix.All(char.IsAsciiHexDigit) && suffix.Length < name.Length))
            {
                var manifest = TryReadManifest(shaDirectory);
                yield return new CacheEntry(manifest?.MainSha ?? "unknown", Path.GetFileName(shaDirectory),
                    shaDirectory, Directory.GetLastWriteTimeUtc(shaDirectory));
                continue;
            }
            foreach (var projectDirectory in Directory.EnumerateDirectories(shaDirectory))
            {
                yield return new CacheEntry(
                    Path.GetFileName(shaDirectory),
                    Path.GetFileName(projectDirectory),
                    projectDirectory,
                    Directory.GetLastWriteTimeUtc(projectDirectory));
            }
        }
    }

    private CacheEntryManifest? TryReadManifest(string entryPath)
    {
        try
        {
            var manifestPath = Path.Combine(entryPath, ManifestFileName);
            return File.Exists(manifestPath)
                ? JsonSerializer.Deserialize<CacheEntryManifest>(File.ReadAllText(manifestPath))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private string EntryPath(string mainSha, string projectKey, string fingerprint, DotnetBaseBuildCacheIdentity identity) =>
        identity.ProjectKeys.Length == 0
            ? Path.Combine(_rootPath, SanitizeSegment(mainSha), $"{projectKey}-{SanitizeSegment(fingerprint)}")
            : Path.Combine(_rootPath, $"{projectKey}-{SanitizeSegment(fingerprint)}");

    private static bool TryFingerprint(DotnetBaseBuildCacheIdentity identity, string project, out string fingerprint)
    {
        fingerprint = identity.Fingerprint;
        return identity.ProjectKeys.Length == 0 || DotnetBaseBuildCacheProjectKeys.TryGet(identity.ProjectKeys, project, out fingerprint);
    }

    private static void Touch(string entryPath)
    {
        try { Directory.SetLastWriteTimeUtc(entryPath, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static IEnumerable<string> ProjectArtifactRoots(string artifactsPath, string project)
    {
        var projectName = Path.GetFileNameWithoutExtension(project);
        yield return Path.Combine(artifactsPath, "bin", projectName);
        yield return Path.Combine(artifactsPath, "obj", projectName);
    }

    private static void ClearProjectArtifactRoots(string artifactsPath, string project)
    {
        foreach (var root in ProjectArtifactRoots(artifactsPath, project))
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    internal void ClearRestoredProjects(string artifactsPath, IReadOnlyList<string> projects)
    {
        foreach (var project in projects)
            ClearProjectArtifactRoots(artifactsPath, project);
    }

    private static string ProjectKey(string project)
    {
        var normalized = project.Replace('\\', '/');
        var name = Path.GetFileNameWithoutExtension(normalized);
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))[..12].ToLowerInvariant();
        return $"{SanitizeSegment(name)}-{hash}";
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray()).Trim('-', '.');
        return string.IsNullOrWhiteSpace(sanitized) ? "entry" : sanitized;
    }

    private static void CopyDirectory(string sourcePath, string destinationPath, bool skipRootManifest = false)
    {
        Directory.CreateDirectory(destinationPath);
        foreach (var directory in Directory.EnumerateDirectories(sourcePath, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destinationPath, Path.GetRelativePath(sourcePath, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
        {
            if (skipRootManifest && IsRootManifest(sourcePath, file))
            {
                continue;
            }

            var destination = Path.Combine(destinationPath, Path.GetRelativePath(sourcePath, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private string ResolveEntryHash(string entryPath, CacheEntryManifest manifest, bool verifyContent = false)
    {
        var roots = ProjectArtifactRoots(entryPath, manifest.Project).ToArray();
        var files = EnumerateFiles(entryPath, excludeRootManifest: true).ToArray();
        var validRoots = roots.All(root => Directory.Exists(root) && Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any()) &&
            files.All(file => roots.Any(root => file.FullName.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        if (!verifyContent && manifest.Files is not null && manifest.Files.All(file => file is not null))
        {
            var currentFiles = TryStatDirectory(entryPath, excludeRootManifest: true);
            if (currentFiles is not null && FileStatsMatch(manifest.Files, currentFiles))
            {
                return validRoots ? manifest.ContentHash : string.Empty;
            }
        }

        var hash = HashDirectory(entryPath, excludeRootManifest: true, _contentReader);
        return validRoots ? hash : string.Empty;
    }

    private static IReadOnlyList<CachedFileStat>? TryStatDirectory(string path, bool excludeRootManifest)
    {
        try
        {
            return EnumerateFiles(path, excludeRootManifest)
                .Select(file => new CachedFileStat(
                    RelativePath(path, file.FullName),
                    file.Length,
                    file.LastWriteTimeUtc.Ticks))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool FileStatsMatch(
        IReadOnlyList<CachedFileStat> expected,
        IReadOnlyList<CachedFileStat> actual)
    {
        if (expected.Count != actual.Count)
        {
            return false;
        }

        for (var index = 0; index < expected.Count; index++)
        {
            if (!string.Equals(expected[index].Path, actual[index].Path, StringComparison.Ordinal)
                || expected[index].Length != actual[index].Length
                || expected[index].LastWriteUtcTicks != actual[index].LastWriteUtcTicks)
            {
                return false;
            }
        }

        return true;
    }

    private static string HashDirectory(
        string path,
        bool excludeRootManifest,
        Func<string, byte[]> contentReader) =>
        HashDirectoryWithStats(path, excludeRootManifest, contentReader).Hash;

    private static (string Hash, IReadOnlyList<CachedFileStat> Files) HashDirectoryWithStats(
        string path,
        bool excludeRootManifest,
        Func<string, byte[]> contentReader)
    {
        using var sha = SHA256.Create();
        if (!Directory.Exists(path))
        {
            return (Convert.ToHexString(sha.ComputeHash([])).ToLowerInvariant(), []);
        }

        var files = new List<CachedFileStat>();
        foreach (var file in EnumerateFiles(path, excludeRootManifest))
        {
            var relative = RelativePath(path, file.FullName);
            files.Add(new CachedFileStat(relative, file.Length, file.LastWriteTimeUtc.Ticks));
            var nameBytes = System.Text.Encoding.UTF8.GetBytes(relative);
            sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
            sha.TransformBlock([0], 0, 1, null, 0);
            var content = contentReader(file.FullName);
            sha.TransformBlock(content, 0, content.Length, null, 0);
            sha.TransformBlock([0], 0, 1, null, 0);
        }

        sha.TransformFinalBlock([], 0, 0);
        return (Convert.ToHexString(sha.Hash!).ToLowerInvariant(), files);
    }

    private static IEnumerable<FileInfo> EnumerateFiles(string path, bool excludeRootManifest) =>
        new DirectoryInfo(path)
            .EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(file => !excludeRootManifest || !IsRootManifest(path, file.FullName))
            .OrderBy(file => Path.GetRelativePath(path, file.FullName), StringComparer.OrdinalIgnoreCase);

    private static string RelativePath(string rootPath, string filePath) =>
        Path.GetRelativePath(rootPath, filePath).Replace('\\', '/');

    private static bool IsRootManifest(string rootPath, string filePath) =>
        Path.GetRelativePath(rootPath, filePath).Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase);

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                RecursiveDirectoryRemoval.Delete(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Quote(string value) =>
        value.IndexOfAny([' ', '\t', '\r', '\n', '"']) < 0
            ? value
            : $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private sealed record CacheEntry(string MainSha, string ProjectKey, string Path, DateTimeOffset LastWriteUtc);

    private sealed record CacheEntryManifest(
        string MainSha,
        string Project,
        string ProjectKey,
        string ContentHash,
        DateTimeOffset CreatedAt,
        IReadOnlyList<CachedFileStat>? Files = null,
        int SchemaVersion = 0,
        string? CompatibilityFingerprint = null,
        string? CompatibilityComponents = null);

    private sealed record CachedFileStat(string Path, long Length, long LastWriteUtcTicks);
}
