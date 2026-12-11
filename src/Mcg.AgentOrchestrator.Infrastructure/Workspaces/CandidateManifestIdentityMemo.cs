using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class CandidateManifestIdentityMemo(
    Func<string, IReadOnlyList<string>, string?, string>? computeIdentity = null,
    Func<string, string?>? environment = null)
{
    private static readonly ConcurrentDictionary<(string Worktree, string? ProjectHome), CandidateManifestIdentityMemo>
        Partitions = new();
    private static int _partitionsAdded;
    private readonly object _gate = new();
    private (Key Key, string Identity)? _latest;

    internal static CandidateManifestIdentityMemo ForWorktree(string worktree, string? projectHome) =>
        Partitions.GetOrAdd((Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree)),
            string.IsNullOrWhiteSpace(projectHome) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectHome))),
            static unusedScope =>
            {
                // Bound retained history to one candidate per scope. Reclaim removed worktrees
                // when scopes are added, without expiring live candidates between ticks.
                if (Interlocked.Increment(ref _partitionsAdded) % 256 == 0)
                {
                    foreach (var scope in Partitions.Keys)
                        if (!Directory.Exists(scope.Worktree)) Partitions.TryRemove(scope, out _);
                }
                return new CandidateManifestIdentityMemo();
            });

    internal string GetOrCompute(string worktree, string integrationBranch, string mergeBase,
        IReadOnlyList<string> changedFiles, string? projectHome, out WorktreeScanDeadlineFailure? deadline,
        Func<Func<string>, string>? withPlanner = null)
    {
        if (!TryCreateKey(worktree, integrationBranch, mergeBase, changedFiles, projectHome, out var key, out deadline))
            return deadline is null ? Compute(changedFiles) : string.Empty;

        lock (_gate)
        {
            if (_latest is { } latest && latest.Key.Equals(key))
                return latest.Identity;

            var identity = Compute(key.ChangedFiles);
            // The plan reads from disk. Do not publish under a key whose inputs moved during the read.
            if (!string.IsNullOrWhiteSpace(identity) &&
                TryCreateKey(worktree, integrationBranch, mergeBase, key.ChangedFiles, projectHome, out var current, out deadline) &&
                key.Equals(current))
                _latest = (key, identity);
            return deadline is null ? identity : string.Empty;
        }

        string Compute(IReadOnlyList<string> files)
        {
            string ReadIdentity() => (computeIdentity ?? GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity)(
                worktree, files, projectHome);
            return withPlanner is null ? ReadIdentity() : withPlanner(ReadIdentity);
        }
    }

    private bool TryCreateKey(string worktree, string integrationBranch, string mergeBase,
        IReadOnlyList<string> changedFiles, string? projectHome, [NotNullWhen(true)] out Key? key,
        out WorktreeScanDeadlineFailure? deadline)
    {
        key = null;
        deadline = null;
        // The direct plan honors scoped and environment policy overrides. They are outside the candidate key.
        if (!AcceptanceShardPolicySwitches.ResolveChangeScoped(null) || AcceptanceShardPolicySwitches.ResolveFullShards(null))
            return false;
        try
        {
            var readEnvironment = environment ?? Environment.GetEnvironmentVariable;
            if (!GitRefFileResolver.TryResolveFullReference(worktree, $"refs/heads/{integrationBranch}",
                    out var mainRevision, readEnvironment) ||
                !TryReadTreeWithoutIgnoredPlanningInputs(worktree, changedFiles, readEnvironment, out var tree, out deadline))
                return false;

            var path = AcceptanceManifestLocator.Resolve(worktree, projectHome);
            var content = File.ReadAllBytes(path);
            using var reader = new StreamReader(new MemoryStream(content));
            var settings = AcceptanceGateEngineSettings.Parse(reader.ReadToEnd());
            var laneConfiguration = JsonSerializer.SerializeToUtf8Bytes(new
            {
                settings.LaneTestSourceRoots,
                settings.InfrastructureTestLanes,
                settings.BalancedLanePool
            });
            key = new(tree, mergeBase, mainRevision, changedFiles.ToArray(),
                Convert.ToHexString(SHA256.HashData(content)), Convert.ToHexString(SHA256.HashData(laneConfiguration)));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
            or ArgumentException or InvalidOperationException)
        {
            // Preserve the effective plan's own failure and unavailable-result behavior.
            return false;
        }
    }

    internal static bool TryReadTreeWithoutIgnoredPlanningInputs(string worktree, IReadOnlyList<string> changedFiles,
        Func<string, string?> environment, [NotNullWhen(true)] out string? tree, out WorktreeScanDeadlineFailure? deadline)
    {
        tree = null;
        deadline = null;
        var paths = changedFiles.Select(path => path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The changed-file list comes from line-oriented Git output, which can quote path names.
        if (paths.Any(path => Path.IsPathRooted(path) || path.StartsWith('"') || !WorktreeDirtyTreeHasher.ValidPath(path)))
            return false;

        var resolveHeadTree = Volatile.Read(ref WorktreeCleanTreeFastPath.HeadTreeResolver);
        if (resolveHeadTree is null ||
            !WorktreeChangeSetScanner.TryReadTickPlanningScan(worktree, environment, resolveHeadTree,
                IsIgnoredPlanningPath, nameof(CandidateManifestIdentityMemo), out var scan, out deadline))
            return false;

        // A ref can move without an index write. The manifest key still has to describe today's HEAD.
        if (WorktreeScanCache.Current is not null &&
            !string.Equals(scan.Head, resolveHeadTree(worktree, environment), StringComparison.OrdinalIgnoreCase))
            return false;

        var inspectedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in scan.IgnoredFiles)
        {
            if (MatchesChangedPath(path) || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                return false;

            var segments = path.Split('/');
            var generated = Array.FindIndex(segments, 0, segments.Length - 1, segment => segment is "bin" or "obj");
            if (generated < 0)
                return false;

            // The focused planner's source exclusions are relative to each project.
            for (var depth = segments.Length - 1; depth > generated; depth--)
            {
                var directory = Path.Combine(worktree, string.Join("/", segments, 0, depth));
                if (inspectedDirectories.Add(directory) && Directory.EnumerateFiles(directory, "*.csproj").Any())
                    return false;
            }
        }
        tree = scan.Head;
        return true;

        bool IsIgnoredPlanningPath(string path) =>
            path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("config/acceptance-manifest.json", StringComparison.OrdinalIgnoreCase) ||
            path.Equals(".orchestrator/acceptance-manifest.json", StringComparison.OrdinalIgnoreCase) ||
            MatchesChangedPath(path);

        bool MatchesChangedPath(string path)
        {
            if (paths.Contains(path)) return true;

            // A literal Git pathspec also matches descendants of a directory.
            var lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>();
            var prefix = path.AsSpan();
            for (var end = prefix.LastIndexOf('/'); end >= 0; end = prefix.LastIndexOf('/'))
            {
                prefix = prefix[..end];
                if (lookup.Contains(prefix)) return true;
            }

            return false;
        }
    }

    private sealed record Key(string TreeSha, string MergeBase, string MainRevision, string[] ChangedFiles,
        string ManifestContentHash, string LaneConfigurationIdentity)
    {
        public bool Equals(Key? other) => other is not null && TreeSha == other.TreeSha &&
            MergeBase == other.MergeBase && MainRevision == other.MainRevision &&
            ManifestContentHash == other.ManifestContentHash && LaneConfigurationIdentity == other.LaneConfigurationIdentity &&
            ChangedFiles.SequenceEqual(other.ChangedFiles, StringComparer.Ordinal);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(TreeSha, StringComparer.Ordinal);
            hash.Add(MergeBase, StringComparer.Ordinal);
            hash.Add(MainRevision, StringComparer.Ordinal);
            hash.Add(ManifestContentHash, StringComparer.Ordinal);
            hash.Add(LaneConfigurationIdentity, StringComparer.Ordinal);
            foreach (var file in ChangedFiles)
                hash.Add(file, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }
}
