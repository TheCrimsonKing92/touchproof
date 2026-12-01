using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class CandidateManifestIdentityMemo(
    Func<string, IReadOnlyList<string>, string?, string>? computeIdentity = null)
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
        IReadOnlyList<string> changedFiles, string? projectHome, Func<Func<string>, string>? withPlanner = null)
    {
        if (!TryCreateKey(worktree, integrationBranch, mergeBase, changedFiles, projectHome, out var key))
            return Compute(changedFiles);

        lock (_gate)
        {
            if (_latest is { } latest && latest.Key.Equals(key))
                return latest.Identity;

            var identity = Compute(key.ChangedFiles);
            // The plan reads from disk. Do not publish under a key whose inputs moved during the read.
            if (!string.IsNullOrWhiteSpace(identity) &&
                TryCreateKey(worktree, integrationBranch, mergeBase, key.ChangedFiles, projectHome, out var current) &&
                key.Equals(current))
                _latest = (key, identity);
            return identity;
        }

        string Compute(IReadOnlyList<string> files)
        {
            string ReadIdentity() => (computeIdentity ?? GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity)(
                worktree, files, projectHome);
            return withPlanner is null ? ReadIdentity() : withPlanner(ReadIdentity);
        }
    }

    private static bool TryCreateKey(string worktree, string integrationBranch, string mergeBase,
        IReadOnlyList<string> changedFiles, string? projectHome, [NotNullWhen(true)] out Key? key)
    {
        key = null;
        // The direct plan honors scoped and environment policy overrides. They are outside the candidate key.
        if (!AcceptanceShardPolicySwitches.ResolveChangeScoped(null) || AcceptanceShardPolicySwitches.ResolveFullShards(null))
            return false;
        try
        {
            var revisions = GitCli.Run(worktree, "rev-parse", "HEAD^{tree}", $"refs/heads/{integrationBranch}");
            if (!revisions.ProcessStarted || revisions.DrainTimedOut || revisions.ExitCode != 0 ||
                HasIgnoredPlanningInputs(worktree, changedFiles))
                return false;
            var objects = revisions.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (objects is not [var tree, var mainRevision])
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

    private static bool HasIgnoredPlanningInputs(string worktree, IReadOnlyList<string> changedFiles)
    {
        var paths = changedFiles.Select(path => path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignored = GitCli.RunWithRawUtf8Output(worktree,
            ["--icase-pathspecs", "ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--",
                "*.cs", "*.csproj", "config/acceptance-manifest.json", ".orchestrator/acceptance-manifest.json",
                .. paths.Select(path => $":(literal){path}")]);
        if (!ignored.ProcessStarted || ignored.DrainTimedOut || ignored.ExitCode != 0)
            return true;

        var inspectedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in ignored.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (paths.Contains(path) || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                return true;

            var segments = path.Split('/');
            var generated = Array.FindIndex(segments, 0, segments.Length - 1, segment => segment is "bin" or "obj");
            if (generated < 0)
                return true;

            // The focused planner's source exclusions are relative to each project.
            for (var depth = segments.Length - 1; depth > generated; depth--)
            {
                var directory = Path.Combine(worktree, string.Join("/", segments, 0, depth));
                if (inspectedDirectories.Add(directory) && Directory.EnumerateFiles(directory, "*.csproj").Any())
                    return true;
            }
        }
        return false;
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
