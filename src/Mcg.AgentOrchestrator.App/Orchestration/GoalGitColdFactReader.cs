using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using ConfigSetting = Mcg.AgentOrchestrator.Infrastructure.GitScanConfigRelevance.Setting;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class GoalGitColdFactReader
{
    internal const int DefaultMaxFileReads = 4096;
    private const string HeadsPrefix = "refs/heads/";
    private const string SymbolicPrefix = "ref: ";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly int maxFileReads;
    private readonly int maxCommitVisits;

    internal GoalGitColdFactReader(int maxFileReads = DefaultMaxFileReads, int maxCommitVisits = DefaultMaxFileReads)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxFileReads);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCommitVisits);
        this.maxFileReads = maxFileReads;
        this.maxCommitVisits = maxCommitVisits;
    }

    internal abstract record Result
    {
        internal sealed record Available(IReadOnlyDictionary<string, string> GoalTips, string IntegrationTip,
            IReadOnlyCollection<string> WorktreePaths, string? HeadRef, string? HeadCommit, string CommonDirectory,
            MergedEvidence MergedFacts) : Result;

        internal sealed record Unavailable(string Reason) : Result;
    }

    internal abstract record MergedEvidence
    {
        internal sealed record Available(IReadOnlySet<string> Branches) : MergedEvidence;
        internal sealed record Unavailable(string Reason) : MergedEvidence;
    }

    internal Result Read(string executionDirectory, string integrationBranch,
        Func<string, GoalBranchObjectReader>? objectReaderFactory = null)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("GIT_DIR") is not null ||
                Environment.GetEnvironmentVariable("GIT_COMMON_DIR") is not null ||
                Environment.GetEnvironmentVariable("GIT_WORK_TREE") is not null ||
                Environment.GetEnvironmentVariable("GIT_OBJECT_DIRECTORY") is not null ||
                Environment.GetEnvironmentVariable("GIT_NAMESPACE") is not null ||
                Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT") is not null ||
                Environment.GetEnvironmentVariable("GIT_CONFIG_PARAMETERS") is not null)
                return new Result.Unavailable("Git environment override");

            return new ReadAttempt(maxFileReads, maxCommitVisits, objectReaderFactory).Read(executionDirectory, HeadsPrefix + integrationBranch);
        }
        catch (UnprovenMetadataException exception)
        {
            return new Result.Unavailable(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                            ArgumentException or NotSupportedException)
        {
            return new Result.Unavailable("Unreadable repository metadata");
        }
    }

    private sealed class UnprovenMetadataException(string reason) : Exception(reason);

    private sealed class ReadAttempt(int remainingFileReads, int maxCommitVisits,
        Func<string, GoalBranchObjectReader>? objectReaderFactory)
    {
        internal Result.Available Read(string executionDirectory, string integrationRef)
        {
            ValidateRefName(integrationRef);
            var (commonDirectory, mainWorktree, localDirectory) = ReadLayout(executionDirectory);
            if (GitRefStoreReader.EntryExists(Path.Combine(commonDirectory, "reftable")))
                throw new UnprovenMetadataException("Unsupported ref storage");

            var objectIdLength = ReadObjectIdLength(commonDirectory);
            var head = ValidateHead(localDirectory, objectIdLength);
            if (localDirectory != commonDirectory) ValidateHead(commonDirectory, objectIdLength);
            // Enumerate loose refs first so concurrent pack-refs cannot move a ref out of both views.
            var loose = ReadLooseGoalPaths(commonDirectory);
            var packed = ReadPackedRefs(commonDirectory, objectIdLength);
            var goalTips = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in packed.Keys.Concat(loose.Keys).Distinct(StringComparer.Ordinal))
            {
                if (loose.TryGetValue(name, out var path) &&
                    !string.Equals(path, ResolveMetadataPath(commonDirectory, name), StringComparison.Ordinal))
                    throw new UnprovenMetadataException("Ambiguous loose and packed ref names");
                if (!name.StartsWith(GoalGitFactIndex.GoalBranchRefPrefix, StringComparison.Ordinal)) continue;
                if (name != integrationRef)
                    goalTips.Add(name[HeadsPrefix.Length..], ResolveRef(commonDirectory, name, loose, packed, objectIdLength));
            }

            var integrationTip = ResolveRef(commonDirectory, integrationRef, loose, packed, objectIdLength);
            var headRef = head.StartsWith(SymbolicPrefix, StringComparison.Ordinal) ? head[SymbolicPrefix.Length..] : null;
            var headCommit = headRef is null ? head.ToLowerInvariant() : headRef == integrationRef ? integrationTip : null;
            return new Result.Available(goalTips, integrationTip, ReadWorktrees(commonDirectory, mainWorktree),
                headRef, headCommit, commonDirectory, ReadMerged(executionDirectory, commonDirectory,
                    integrationRef, integrationTip, headRef, headCommit, goalTips));
        }

        private MergedEvidence ReadMerged(string root, string commonDirectory, string integrationRef,
            string tip, string? headRef, string? headCommit, IReadOnlyDictionary<string, string> goalTips)
        {
            if (headRef != integrationRef || headCommit != tip)
                return new MergedEvidence.Unavailable("HEAD is not attached to the integration tip");

            var objects = new MergeTrainGitObjectReader(commonDirectory);
            // The reader caches parsed commits, so each distinct visit consumes one read,
            // including validation of tips outside HEAD's history. Bypass graph shortcuts.
            var remaining = maxCommitVisits;
            byte[] ReadCommit(string id, string type)
            {
                if (remaining == 0) throw new IOException("Commit visit limit exceeded");
                remaining--;
                return objects.Read(id, type);
            }

            using var reader = objectReaderFactory?.Invoke(root) ?? new GoalBranchObjectReader(root, ReadCommit);
            if (!GoalBranchMergedSetReader.TryRead(reader, tip, goalTips, out var merged))
                return new MergedEvidence.Unavailable("Incomplete integration ancestry");

            if (integrationRef.StartsWith(GoalGitFactIndex.GoalBranchRefPrefix, StringComparison.Ordinal))
                merged = merged.Append(integrationRef[HeadsPrefix.Length..]).ToHashSet(StringComparer.Ordinal);
            return new MergedEvidence.Available(merged);
        }

        private (string CommonDirectory, string MainWorktree, string LocalDirectory) ReadLayout(string executionDirectory)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(executionDirectory));
            ValidateDirectoryChain(root);
            var gitEntry = Path.Combine(root, ".git");
            if (IsDirectory(gitEntry))
            {
                if (GitRefStoreReader.EntryExists(Path.Combine(gitEntry, "commondir")))
                    throw new UnprovenMetadataException("Unsupported common Git directory layout");
                return (gitEntry, root, gitEntry);
            }

            var pointer = ReadLine(gitEntry, "Unsupported Git directory layout");
            const string gitdirPrefix = "gitdir: ";
            if (!pointer.StartsWith(gitdirPrefix, StringComparison.Ordinal) || pointer.Length == gitdirPrefix.Length)
                throw new UnprovenMetadataException("Malformed Git directory pointer");

            var local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pointer[gitdirPrefix.Length..], root));
            ValidateDirectoryChain(local);
            var common = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                ReadLine(Path.Combine(local, "commondir"), "Malformed common Git directory pointer"), local));
            ValidateDirectoryChain(common);
            var main = Path.GetDirectoryName(common);
            if (main is null || Path.GetFileName(common) != ".git" ||
                !string.Equals(Path.GetDirectoryName(local), Path.Combine(common, "worktrees"), PathComparison))
                throw new UnprovenMetadataException("Unsupported common Git directory layout");

            return (common, main, local);
        }

        private static void ValidateDirectoryChain(string directory)
        {
            for (string? path = directory; path is not null; path = Path.GetDirectoryName(path))
            {
                if (!IsDirectory(path))
                    throw new UnprovenMetadataException("Missing Git directory");
            }
        }

        private string ValidateHead(string directory, int objectIdLength)
        {
            var head = ReadLine(Path.Combine(directory, "HEAD"), "Malformed HEAD");
            if (head.StartsWith(SymbolicPrefix, StringComparison.Ordinal))
                ValidateRefName(head[SymbolicPrefix.Length..]);
            else if (!GitRefStoreReader.ValidId(head, objectIdLength))
                throw new UnprovenMetadataException("Malformed HEAD");
            return head;
        }

        private int ReadObjectIdLength(string commonDirectory)
        {
            // Use the shared config parser so the layout and format are proved with one budgeted open.
            var path = Path.Combine(commonDirectory, "config");
            RequireFile(path);
            CountFileRead();
            using var stream = File.OpenRead(path);
            var bytes = new byte[65537];
            var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (count == bytes.Length)
                throw new UnprovenMetadataException("Oversized Git config");
            var config = new UTF8Encoding(false, true).GetString(bytes, 0, count);
            if (config.Contains('\0') || !GitScanConfigRelevance.TryReadAssignments(config, out var assignments, out _))
                throw new UnprovenMetadataException("Malformed Git config");

            var version = "0";
            string? objectFormat = null;
            foreach (var assignment in assignments)
            {
                if (assignment.Kind is ConfigSetting.Include or ConfigSetting.UnknownExtension ||
                    (assignment.Section == "core" && assignment.Key == "worktree"))
                    throw new UnprovenMetadataException("Unsupported Git config");
                if (assignment.Kind is not (ConfigSetting.Bare or ConfigSetting.WorktreeConfig or
                    ConfigSetting.RepositoryFormatVersion or ConfigSetting.ObjectFormat)) continue;

                if (!assignment.TryParseValue(out var value))
                    throw new UnprovenMetadataException("Malformed Git config");
                switch (assignment.Kind)
                {
                    case ConfigSetting.Bare or ConfigSetting.WorktreeConfig when GitScanConfigRelevance.ParseBoolean(value) == false:
                        break;
                    case ConfigSetting.RepositoryFormatVersion when value is "0" or "1":
                        version = value;
                        break;
                    case ConfigSetting.ObjectFormat when value is "sha1" or "sha256":
                        objectFormat = value;
                        break;
                    default:
                        throw new UnprovenMetadataException("Unsupported Git config");
                }
            }

            if ((objectFormat is not null && version != "1") || !IsDirectory(Path.Combine(commonDirectory, "objects")))
                throw new UnprovenMetadataException("Unsupported Git repository format");
            return objectFormat == "sha256" ? 64 : 40;
        }

        private Dictionary<string, (string Name, string Id)> ReadPackedRefs(string commonDirectory, int objectIdLength)
        {
            var packed = new Dictionary<string, (string Name, string Id)>(PathComparer);
            if (GitRefStoreReader.IsPackedRefsLocked(commonDirectory))
                throw new UnprovenMetadataException("Locked packed refs");
            var path = GitRefStoreReader.PackedRefsPath(commonDirectory);
            if (!GitRefStoreReader.EntryExists(path)) return packed;

            RequireFile(path);
            CountFileRead();
            if (!GitRefStoreReader.TryReadPackedRefs(commonDirectory, out var entries) || !GitRefStoreReader.EntryExists(path))
                throw new UnprovenMetadataException("Unprovable packed refs");
            foreach (var (id, name) in entries)
            {
                if (!GitRefStoreReader.ValidId(id, objectIdLength) || !packed.TryAdd(name, (name, id)))
                    throw new UnprovenMetadataException("Malformed or ambiguous packed ref");
            }
            return packed;
        }

        private Dictionary<string, string> ReadLooseGoalPaths(string commonDirectory)
        {
            var paths = new Dictionary<string, string>(PathComparer);
            var goalRef = GoalGitFactIndex.GoalBranchRefPrefix.TrimEnd('/');
            var goalDirectory = ResolveMetadataPath(commonDirectory, goalRef);
            // Probe each parent, including its on-disk case and reparse status, before enumerating.
            var attributes = FindRefEntry(commonDirectory, goalRef);
            if (attributes is null) return paths;
            if (!IsDirectory(attributes.Value))
                throw new UnprovenMetadataException("Unsupported goal ref directory");

            var directories = new Stack<string>();
            directories.Push(goalDirectory);
            var inspected = 0;
            while (directories.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    // Every loose file needs a read. Bound enumeration independently for directory-only trees.
                    if (++inspected > DefaultMaxFileReads * 2)
                        throw new UnprovenMetadataException("Goal ref enumeration limit exceeded");
                    var name = Path.GetRelativePath(commonDirectory, entry).Replace(Path.DirectorySeparatorChar, '/');
                    ValidateRefName(name);
                    var entryAttributes = RequirePlainEntry(entry);
                    if (IsDirectory(entryAttributes)) directories.Push(entry);
                    else if (!paths.TryAdd(name, entry) || paths.Count > remainingFileReads)
                        throw new UnprovenMetadataException("Ambiguous goal refs or file read limit exceeded");
                }
            }
            return paths;
        }

        private string ResolveRef(string commonDirectory, string name, Dictionary<string, string> loose,
            Dictionary<string, (string Name, string Id)> packed, int objectIdLength)
        {
            // Git bounds symbolic dereferences even when the file-read budget has room.
            const int maxRefDepth = 5;
            for (var depth = 0; depth < maxRefDepth; depth++)
            {
                ValidateRefName(name);
                var path = ResolveMetadataPath(commonDirectory, name);
                var hasLoose = loose.TryGetValue(name, out var loosePath);
                if (hasLoose && !string.Equals(loosePath, path, StringComparison.Ordinal))
                    throw new UnprovenMetadataException("Ambiguous loose ref name");
                if (!hasLoose)
                {
                    hasLoose = FindRefEntry(commonDirectory, name).HasValue;
                }
                if (GitRefStoreReader.EntryExists(path + ".lock"))
                    throw new UnprovenMetadataException("Locked loose ref");
                if (packed.TryGetValue(name, out var packedRef))
                {
                    if (packedRef.Name != name) throw new UnprovenMetadataException("Ambiguous packed ref name");
                    if (!hasLoose) return packedRef.Id;
                }
                if (!hasLoose) throw new UnprovenMetadataException("Unresolvable branch ref");

                var line = ReadLine(path, "Malformed loose ref");
                if (GitRefStoreReader.ValidId(line, objectIdLength)) return line;
                if (!line.StartsWith(SymbolicPrefix, StringComparison.Ordinal))
                    throw new UnprovenMetadataException("Malformed or unsupported loose ref object ID");

                name = line[SymbolicPrefix.Length..];
            }
            throw new UnprovenMetadataException("Cyclic or over-depth symbolic ref");
        }

        private IReadOnlyCollection<string> ReadWorktrees(string commonDirectory, string mainWorktree)
        {
            var paths = new List<string> { mainWorktree };
            var worktrees = Path.Combine(commonDirectory, "worktrees");
            if (!GitRefStoreReader.EntryExists(worktrees)) return paths;
            if (!IsDirectory(worktrees)) throw new UnprovenMetadataException("Malformed worktree directory");

            foreach (var entry in Directory.EnumerateDirectories(worktrees))
            {
                RequirePlainEntry(entry);
                var gitdir = ReadLine(Path.Combine(entry, "gitdir"), "Malformed worktree registration");
                if (!Path.IsPathFullyQualified(gitdir) || Path.GetFileName(gitdir) != ".git" ||
                    gitdir.Any(char.IsControl) || Path.GetDirectoryName(gitdir) is not { Length: > 0 } path)
                    throw new UnprovenMetadataException("Malformed worktree registration");

                // The registration proves the reported path even if the linked directory is gone.
                paths.Add(path);
            }
            return paths;
        }

        private string ReadLine(string path, string malformedReason)
        {
            RequireFile(path);
            CountFileRead();
            var line = GitRefStoreReader.ReadBranchMetadataLine(path);
            if (line is null || line.Contains('\0')) throw new UnprovenMetadataException(malformedReason);
            return line;
        }

        private void CountFileRead()
        {
            if (remainingFileReads == 0) throw new UnprovenMetadataException("File read limit exceeded");
            remainingFileReads--;
        }
    }

    private static void ValidateRefName(string name)
    {
        if (!name.StartsWith("refs/", StringComparison.Ordinal) || !GitRefStoreReader.IsBranchRefName(name) ||
            name.Any(char.IsWhiteSpace) || Path.IsPathRooted(name) ||
            name.StartsWith("refs/bisect/", PathComparison) || name.StartsWith("refs/worktree/", PathComparison) ||
            name.StartsWith("refs/rewritten/", PathComparison) ||
            (OperatingSystem.IsWindows() && name.Split('/').Any(GitRefStoreReader.IsAmbiguousWindowsRefComponent)))
            throw new UnprovenMetadataException("Invalid or unsupported ref name");
    }

    private static string ResolveMetadataPath(string commonDirectory, string name)
    {
        var path = Path.GetFullPath(Path.Combine(commonDirectory, name.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(commonDirectory + Path.DirectorySeparatorChar, PathComparison))
            throw new UnprovenMetadataException("Reference path escapes repository metadata");
        return path;
    }

    private static FileAttributes? FindRefEntry(string commonDirectory, string name)
    {
        FileAttributes? attributes = null;
        var current = commonDirectory;
        foreach (var component in name.Split('/'))
        {
            if (attributes.HasValue && !IsDirectory(attributes.Value))
                throw new UnprovenMetadataException("Malformed loose ref directory");

            var next = Path.Combine(current, component);
            if (!GitRefStoreReader.EntryExists(next)) return null;
            if (OperatingSystem.IsWindows())
            {
                var inspected = 0;
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    var actual = Path.GetFileName(entry);
                    if (++inspected > DefaultMaxFileReads ||
                        (actual.Equals(component, PathComparison) && !actual.Equals(component, StringComparison.Ordinal)))
                        throw new UnprovenMetadataException("Ambiguous loose ref path");
                    if (actual == component) break;
                }
            }
            attributes = RequirePlainEntry(next);
            current = next;
        }
        return attributes;
    }

    private static bool IsDirectory(string path) =>
        GitRefStoreReader.EntryExists(path) && IsDirectory(RequirePlainEntry(path));

    private static bool IsDirectory(FileAttributes attributes) => (attributes & FileAttributes.Directory) != 0;

    private static void RequireFile(string path)
    {
        if (IsDirectory(RequirePlainEntry(path))) throw new UnprovenMetadataException("Expected a Git metadata file");
    }

    private static FileAttributes RequirePlainEntry(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnprovenMetadataException("Unsupported Git metadata entry");
        return attributes;
    }
}
