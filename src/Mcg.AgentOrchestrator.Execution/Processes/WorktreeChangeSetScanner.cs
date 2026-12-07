using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ConfigSetting = Mcg.AgentOrchestrator.Infrastructure.GitScanConfigRelevance.Setting;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class WorktreeChangeSetScanner
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static long fallbackCount;
    [ThreadStatic] private static long threadFallbackCount;
    [ThreadStatic] private static string? lastDeclineReason;

    internal static long FallbackCount => Interlocked.Read(ref fallbackCount);
    internal static long ThreadFallbackCount => threadFallbackCount;
    internal static string? LastDeclineReason => lastDeclineReason;

    internal sealed record Result(string Head, IReadOnlyDictionary<string, WorktreeDirtyTreeHasher.Entry> HeadEntries,
        IReadOnlyDictionary<string, string?> Touched, bool FileMode)
    {
        internal IReadOnlyList<string> IgnoredFiles { get; init; } = [];
        internal required IReadOnlyDictionary<string, WorktreeDirtyTreeHasher.Entry?> PreparedEntries { get; init; }
    }

    internal static bool TryScan(string root, Func<string, string?> environment,
        Func<string, Func<string, string?>, string?> resolveHeadTree,
        Func<string, IReadOnlyDictionary<string, WorktreeDirtyTreeHasher.Entry>?> readHead,
        [NotNullWhen(true)] out Result? result, Func<string, bool>? ignoredFilePredicate = null,
        string site = "unattributed", LaunchLockAttribution? attribution = null)
    {
        var scan = new Scan(root, ignoredFilePredicate);
        lastDeclineReason = null;
        try
        {
            if (scan.TryRead(environment, resolveHeadTree, readHead, out result)) return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            scan.Decline(exception.GetType().Name);
        }
        result = null;
        lastDeclineReason = scan.Reason;
        Interlocked.Increment(ref fallbackCount);
        threadFallbackCount++;
        (attribution ?? LaunchLockTelemetry.Attribution).RecordScannerDecline(site, scan.Problem ?? "unknown");
        return false;
    }

    private sealed class Scan(string root, Func<string, bool>? ignoredFilePredicate)
    {
        private const string UnsupportedGitlink = "unsupported gitlink worktree shape";
        private readonly Dictionary<string, FileState> observed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> spellings = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> trackedDirectories = new(StringComparer.Ordinal);
        private readonly HashSet<string> trackedFiles = new(StringComparer.Ordinal);
        private readonly HashSet<string> gitlinks = new(StringComparer.Ordinal);
        private readonly HashSet<string> ignoredIndexOnlyPaths = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> touched = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WorktreeDirtyTreeHasher.Entry?> preparedEntries = new(StringComparer.Ordinal);
        private readonly List<string>? ignoredFiles = ignoredFilePredicate is null ? null : [];
        private string? cacheTreeRoot;
        private bool fileMode = true;
        private bool? symlinks = OperatingSystem.IsWindows() ? null : true;
        private bool ignoreCase;
        private bool worktreeConfigEnabled;

        internal string? Reason { get; private set; }
        internal string? Problem { get; private set; }

        internal bool Decline(string problem, [CallerFilePath] string source = "", [CallerLineNumber] int line = 0)
        {
            if (Problem is null)
            {
                Problem = problem;
                Reason = $"{Path.GetFileName(source)}:{line}: {problem}";
            }
            return false;
        }

        internal bool TryRead(Func<string, string?> environment,
            Func<string, Func<string, string?>, string?> resolveHeadTree,
            Func<string, IReadOnlyDictionary<string, WorktreeDirtyTreeHasher.Entry>?> readHead, out Result? result)
        {
            result = null;
            if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
                !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
                root != Path.GetFullPath(root))
                return Decline("worktree platform or root");
            if (environment("GIT_CONFIG") is not null || environment("GIT_ATTR_SOURCE") is not null ||
                environment("GIT_TEST_ASSUME_DIFFERENT_OWNER") is not null ||
                !GitRevisionReader.TryLocateRefStore(root, environment, out var git, out var common))
                return Decline("repository discovery");
            if (!WorktreeDirtyTreeHasher.TryGetConfigurationSources(environment, out var sources))
                return Decline("configuration sources");
            foreach (var source in sources)
            {
                if ((OperatingSystem.IsWindows() && source.Equals("NUL", StringComparison.OrdinalIgnoreCase)) ||
                    (!OperatingSystem.IsWindows() && source == "/dev/null")) continue;
                if (!ReadText(source, out var config) || !ReadConfig(config, local: false)) return false;
            }
            if (!ReadText(Path.Combine(common, "config"), out var localConfig) || localConfig.Length == 0)
                return Decline("local configuration");
            if (!ReadConfig(localConfig, local: true)) return false;
            if (worktreeConfigEnabled &&
                (!ReadText(Path.Combine(git, "config.worktree"), out var worktreeConfig) ||
                    !ReadConfig(worktreeConfig, local: false, worktree: true))) return false;
            if (OperatingSystem.IsWindows() && fileMode) return Decline("Windows executable-mode detection");

            var home = WorktreeDirtyTreeHasher.EffectiveHome(environment);
            var xdg = environment("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home) ||
                (xdg is not null && !Path.IsPathFullyQualified(xdg)))
                return Decline("user ignore location");
            xdg ??= Path.Combine(home, ".config");
            var rules = new List<IgnoreRule>();
            if (!ReadRules(Path.Combine(xdg, "git", "ignore"), "", rules) ||
                !ReadRules(Path.Combine(common, "info", "exclude"), "", rules)) return false;
            // Read root rules before the HEAD listing. Unsupported root patterns are common,
            // and their decline should not add a listing launch to a clean status fallback.
            if (!ReadRules(Path.Combine(root, ".gitignore"), "", rules)) return false;

            var indexPath = Path.Combine(git, "index");
            if (!TryObserve(indexPath, out var indexState) || indexState.Kind != FileKind.Regular ||
                indexState.Length is < 32 or > 64 * 1024 * 1024)
                return Decline("index file shape");
            byte[] bytes;
            using (var stream = File.OpenRead(indexPath))
            {
                bytes = new byte[(int)indexState.Length];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) return Decline("index grew during read");
            }
            if (!ReadIndex(bytes, out var index)) return false;
            var head = resolveHeadTree(root, environment);
            if (head is null || head.Length != 40 || !head.All(Uri.IsHexDigit))
                return Decline("HEAD tree identity or object format");
            head = head.ToLowerInvariant();
            // A valid root cache-tree for this index identifies the same entries as HEAD.
            // In reporting mode this can satisfy a process-free caller on a cold tree cache.
            var headEntries = cacheTreeRoot == head
                ? index.ToDictionary(pair => pair.Key,
                    pair => new WorktreeDirtyTreeHasher.Entry(pair.Value.Mode, pair.Value.Id), StringComparer.Ordinal)
                : readHead(head);
            if (headEntries is null) return Decline("unsupported HEAD listing");
            foreach (var (path, entry) in index)
                if (!RegisterTracked(path, entry.Mode)) return false;
            foreach (var (path, entry) in headEntries)
                if (!RegisterTracked(path, entry.Mode)) return false;
            if (trackedFiles.Contains(".gitignore") && observed[Path.Combine(root, ".gitignore")].Kind == FileKind.Missing)
                return Decline("missing tracked root ignore source");

            if (!Walk(rules, headEntries, head.Length)) return false;
            foreach (var path in trackedFiles)
            {
                var entry = index.GetValueOrDefault(path);
                var baseline = headEntries.GetValueOrDefault(path);
                var fullPath = FullPath(path);
                var gitlink = gitlinks.Contains(path);
                if (!TryObserve(fullPath, out var current, gitlink)) return false;
                if (gitlink || current.Kind == FileKind.Link || entry?.Mode == "120000" || baseline?.Mode == "120000")
                {
                    if (!ReadSpecialEntry(path, fullPath, current, gitlink, entry, baseline, head.Length)) return false;
                    continue;
                }
                if (current.Kind == FileKind.Missing)
                {
                    touched[path] = "000000";
                    continue;
                }
                if (current.Kind != FileKind.Regular) return Decline("tracked path changed file kind");
                var mode = fileMode ? (current.Executable ? "100755" : "100644") : entry?.Mode ?? baseline!.Mode;
                if (entry is null || baseline is null || entry.Id != baseline.Id ||
                    entry.Mode != baseline.Mode || mode != entry.Mode)
                {
                    touched[path] = mode;
                    continue;
                }
                if (entry.StatMatches(current, indexState)) continue;
                if (!WorktreeDirtyTreeHasher.TryHashBlob(fullPath, head.Length, out var id))
                    return Decline("tracked blob hash or carriage return");
                if (id != entry.Id) touched[path] = mode;
            }
            if (!WorktreeDirtyTreeHasher.AttributeSourcesAreSafe(root, common, environment, headEntries, touched.Keys, ReadText))
                return Decline("attribute sources or conversions");
            if (!string.Equals(head, resolveHeadTree(root, environment), StringComparison.OrdinalIgnoreCase) ||
                !observed.All(pair => ReadState(pair.Key) == pair.Value))
                return Decline("HEAD, index or filesystem changed during scan");
            result = new(head, headEntries, touched, fileMode)
            {
                IgnoredFiles = (IReadOnlyList<string>?)ignoredFiles ?? Array.Empty<string>(),
                PreparedEntries = preparedEntries,
            };
            return true;
        }

        private bool ReadSpecialEntry(string path, string fullPath, FileState current, bool gitlink, IndexEntry? index,
            WorktreeDirtyTreeHasher.Entry? baseline, int idLength)
        {
            WorktreeDirtyTreeHasher.Entry? working = null;
            if (current.Kind != FileKind.Missing)
            {
                if (gitlink)
                {
                    if (current.Kind != FileKind.Directory) return Decline(UnsupportedGitlink);
                    if (Directory.EnumerateFileSystemEntries(fullPath).Any())
                    {
                        if (ReadState(Path.Combine(fullPath, ".git")).Kind != FileKind.Missing)
                            return Decline("populated repository at gitlink path: .git present, nested HEAD requires Git");
                        return Decline(UnsupportedGitlink);
                    }
                    // An empty directory cannot supply a commit to the HEAD-seeded index.
                    if (baseline?.Mode == "160000") working = baseline;
                }
                else if (current.Kind == FileKind.Link)
                {
                    if (!TryReadLinkEntry(current, idLength, out working)) return false;
                }
                else
                {
                    if (current.Kind != FileKind.Regular) return Decline("tracked link changed to unsupported file kind");
                    if (symlinks is null && baseline?.Mode == "120000")
                        return Decline("tracked symbolic link stored as a regular file with unresolved core.symlinks");
                    var executable = fileMode ? current.Executable : baseline?.Mode == "100755";
                    var mode = symlinks == false && baseline?.Mode == "120000" ? "120000" :
                        executable ? "100755" : "100644";
                    if (!WorktreeDirtyTreeHasher.TryHashBlob(fullPath, idLength, out var id))
                        return Decline("tracked link replacement blob hash or carriage return");
                    working = new(mode, id);
                }
            }

            if (working != baseline || index?.Mode != baseline?.Mode || index?.Id != baseline?.Id)
            {
                touched[path] = working?.Mode ?? "000000";
                // Only the real index knows about an ignored, force-added path.
                preparedEntries[path] = ignoredIndexOnlyPaths.Contains(path) ? null : working;
            }
            return true;
        }

        private bool TryReadLinkEntry(FileState state, int idLength,
            [NotNullWhen(true)] out WorktreeDirtyTreeHasher.Entry? entry)
        {
            entry = null;
            if (symlinks != true) return Decline("symbolic link with unresolved or disabled core.symlinks");
            if (state.LinkTarget is not { } target)
                return Decline("unsupported symbolic link target representation");
            entry = new("120000", WorktreeDirtyTreeHasher.HashLinkTarget(target, idLength));
            return true;
        }

        private bool ReadConfig(string text, bool local, bool worktree = false)
        {
            if (!GitScanConfigRelevance.TryReadAssignments(text, out var assignments, out var error))
                return Decline(error);
            foreach (var assignment in assignments)
            {
                if (assignment.Kind == ConfigSetting.Irrelevant) continue;
                if (!assignment.TryParseValue(out var value))
                    return Decline(assignment.Kind == ConfigSetting.Command
                        ? "unsupported config syntax"
                        : $"unparsable value for {assignment.Name}");
                if (worktree) return Decline($"configuration sources: {assignment.Name}");

                var boolean = GitScanConfigRelevance.ParseBoolean(value);
                switch (assignment.Kind)
                {
                    case ConfigSetting.FileMode when local && boolean.HasValue: fileMode = boolean.Value; break;
                    case ConfigSetting.IgnoreCase when local && boolean.HasValue: ignoreCase = boolean.Value; break;
                    case ConfigSetting.Bare or ConfigSetting.AutoCrlf when boolean == false: break;
                    case ConfigSetting.Boolean when boolean.HasValue:
                        if (assignment.Name.Equals("core.symlinks", StringComparison.OrdinalIgnoreCase)) symlinks = boolean;
                        break;
                    case ConfigSetting.LogAllRefUpdates when boolean.HasValue ||
                        string.Equals(value, "always", StringComparison.OrdinalIgnoreCase): break;
                    case ConfigSetting.RepositoryFormatVersion when local && value is "0" or "1": break;
                    case ConfigSetting.ObjectFormat when local && value == "sha1": break;
                    case ConfigSetting.WorktreeConfig when local && boolean.HasValue:
                        worktreeConfigEnabled = boolean.Value;
                        break;
                    case ConfigSetting.Command or ConfigSetting.Text when value is not null: break;
                    case ConfigSetting.Include: return Decline("unmodeled config section");
                    case ConfigSetting.LegacyCorePath: return Decline("unmodeled core setting");
                    case ConfigSetting.ObjectFormat or ConfigSetting.WorktreeConfig or ConfigSetting.UnknownExtension:
                        return Decline($"repository extension: {assignment.Name}");
                    default: return Decline($"unmodeled config setting: {assignment.Name}");
                }
            }
            return true;
        }

        private bool ReadIndex(byte[] bytes, out Dictionary<string, IndexEntry> index)
        {
            index = new(StringComparer.Ordinal);
            var end = bytes.Length - 20;
            if (!bytes.AsSpan(0, 4).SequenceEqual("DIRC"u8)) return Decline("index signature");
            var version = ReadUInt(bytes, 4);
            if (version is not (2 or 3)) return Decline("index version");
            if (!SHA1.HashData(bytes.AsSpan(0, end)).AsSpan().SequenceEqual(bytes.AsSpan(end)))
                return Decline("index checksum");
            var count = ReadUInt(bytes, 8);
            var offset = 12;
            ReadOnlySpan<byte> previous = default;
            for (uint i = 0; i < count; i++)
            {
                const int headerLength = 62;
                var start = offset;
                if (end - start < headerLength) return Decline("truncated index entry");
                var flags = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(start + 60));
                if ((flags & 0x8000) != 0) return Decline("assume-valid index entry");
                if ((flags & 0x3000) != 0) return Decline("nonzero index stage");
                if ((flags & 0x4000) != 0) return Decline("extended index entry flags");
                var mode = ReadUInt(bytes, start + 24) switch
                {
                    0x81a4 => "100644",
                    0x81ed => "100755",
                    0xa000 => "120000",
                    0xe000 => "160000",
                    _ => null,
                };
                if (mode is null) return Decline("unsupported index mode");
                var nameLength = flags & 0xfff;
                var nameStart = start + headerLength;
                offset = start + ((headerLength + nameLength + 8) & ~7);
                if (nameLength is 0 or 0xfff || offset > end ||
                    bytes.AsSpan(nameStart + nameLength, offset - nameStart - nameLength).ContainsAnyExcept((byte)0))
                    return Decline("index name length or padding");
                var name = bytes.AsSpan(nameStart, nameLength);
                if (previous.SequenceCompareTo(name) >= 0) return Decline("unsorted or duplicate index entry");
                previous = name;
                var path = Utf8.GetString(name);
                var ctime = ReadTime(bytes, start);
                var mtime = ReadTime(bytes, start + 8);
                if (ctime.Nanoseconds >= 1_000_000_000 || mtime.Nanoseconds >= 1_000_000_000)
                    return Decline("invalid index timestamp");
                var id = Convert.ToHexStringLower(bytes.AsSpan(start + 40, 20));
                index.Add(path, new(mode, id, ctime, mtime,
                    ReadUInt(bytes, start + 16), ReadUInt(bytes, start + 20), ReadUInt(bytes, start + 28),
                    ReadUInt(bytes, start + 32), ReadUInt(bytes, start + 36)));
            }
            if (version != 2) return Decline("index version without extended flags");
            if (offset < end)
            {
                if (end - offset < 8) return Decline("truncated index extension");
                if (!bytes.AsSpan(offset, 4).SequenceEqual("TREE"u8))
                    return Decline("unmodeled index extension");
                var size = ReadUInt(bytes, offset + 4);
                if (size > end - offset - 8) return Decline("index extension length");
                if (!ReadCacheTree(bytes.AsSpan(offset + 8, (int)size), index.Count)) return false;
                if (offset + 8 + size != end) return Decline("additional index extension");
            }
            return true;
        }

        private bool ReadCacheTree(ReadOnlySpan<byte> bytes, int indexEntryCount)
        {
            var pending = new Stack<int>();
            pending.Push(1);
            var rootNode = true;
            while (pending.TryPop(out var remaining))
            {
                if (remaining == 0) continue;
                var nameEnd = bytes.IndexOf((byte)0);
                if (nameEnd < 0 || (nameEnd == 0) != rootNode || bytes[..nameEnd].Contains((byte)'/'))
                    return Decline("cache tree path");
                bytes = bytes[(nameEnd + 1)..];
                var headerEnd = bytes.IndexOf((byte)'\n');
                if (headerEnd < 0) return Decline("cache tree header");
                var header = bytes[..headerEnd];
                var separator = header.IndexOf((byte)' ');
                if (separator < 1 ||
                    !System.Buffers.Text.Utf8Parser.TryParse(header[..separator], out int entries, out var entryDigits) ||
                    entryDigits != separator || entries < -1 ||
                    !System.Buffers.Text.Utf8Parser.TryParse(header[(separator + 1)..], out int children, out var childDigits) ||
                    childDigits != header.Length - separator - 1 || children < 0)
                    return Decline("cache tree counts");
                var headerSize = headerEnd + 1 + (entries >= 0 ? 20 : 0);
                if (headerSize > bytes.Length) return Decline("cache tree object id");
                if (ignoredFilePredicate is not null && rootNode && entries == indexEntryCount)
                    cacheTreeRoot = Convert.ToHexStringLower(bytes.Slice(headerEnd + 1, 20));
                bytes = bytes[headerSize..];
                pending.Push(remaining - 1);
                pending.Push(children);
                rootNode = false;
            }
            return bytes.IsEmpty || Decline("trailing cache tree data");
        }

        private static uint ReadUInt(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));

        private static Timestamp ReadTime(byte[] bytes, int offset) =>
            new(ReadUInt(bytes, offset), ReadUInt(bytes, offset + 4));

        private bool RegisterTracked(string path, string mode)
        {
            if (!WorktreeDirtyTreeHasher.ValidPath(path) || path.Any(char.IsControl))
                return Decline("unsupported tracked path");
            var parts = path.Split('/');
            var prefix = "";
            foreach (var part in parts[..^1])
            {
                prefix += part;
                if (!RegisterPath(prefix, part)) return false;
                if (trackedFiles.Contains(prefix)) return Decline("tracked file and directory overlap");
                trackedDirectories.Add(prefix);
                prefix += "/";
            }
            if (!RegisterPath(path, parts[^1])) return false;
            if (trackedDirectories.Contains(path)) return Decline("tracked directory and file overlap");
            trackedFiles.Add(path);
            if (mode == "160000") gitlinks.Add(path);
            return true;
        }

        private bool RegisterPath(string path, string name)
        {
            if (path.Length > 1024 || !WorktreeDirtyTreeHasher.ValidPath(name) || name.Contains('/') ||
                name.Equals("git~1", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) && name != ".gitignore" ||
                name.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) && name != ".gitattributes" ||
                (OperatingSystem.IsWindows() && (name.IndexOfAny(['~', '*', '?', '"', '<', '>', '|', '¹', '²', '³']) >= 0 ||
                    GitRevisionReader.IsAmbiguousWindowsRefComponent(name))))
                return Decline("unsupported path component");
            if (spellings.TryGetValue(path, out var existing) && existing != path)
                return Decline("case alias");
            spellings[path] = path;
            return true;
        }

        private bool Walk(List<IgnoreRule> rootRules, IReadOnlyDictionary<string, WorktreeDirtyTreeHasher.Entry> headEntries,
            int idLength)
        {
            if (!TryObserve(root, out var rootState) || rootState.Kind != FileKind.Directory)
                return Decline("worktree root shape");
            var pending = new Stack<(string Relative, List<IgnoreRule> Rules, bool Ignored)>();
            pending.Push(("", rootRules, false));
            while (pending.TryPop(out var directory))
            {
                var fullDirectory = FullPath(directory.Relative);
                var rules = directory.Rules;
                // Ignore rules in a subtree entered only for reporting cannot re-include its entries.
                if (directory.Relative.Length > 0 &&
                    (ignoredFilePredicate is null || !directory.Ignored || trackedDirectories.Contains(directory.Relative)))
                {
                    rules = [.. rules];
                    if (!ReadRules(Path.Combine(fullDirectory, ".gitignore"), directory.Relative + "/", rules)) return false;
                }
                foreach (var full in Directory.EnumerateFileSystemEntries(fullDirectory))
                {
                    var name = Path.GetFileName(full);
                    if (directory.Relative.Length == 0 && name == ".git") continue;
                    var path = directory.Relative.Length == 0 ? name : directory.Relative + "/" + name;
                    if (name.Any(char.IsControl)) return Decline("control character in a worktree path");
                    var gitlink = gitlinks.Contains(path);
                    if (!RegisterPath(path, name) || !TryObserve(full, out var state, gitlink)) return false;
                    if (state.Kind == FileKind.Missing || state.Mount != rootState.Mount)
                        return Decline(gitlink ? UnsupportedGitlink : "disappearing entry or mount boundary");
                    if (gitlink) continue; // Gitlink paths are leaves, even when the worktree entry is a directory.
                    var isDirectory = state.Kind == FileKind.Directory;
                    if ((isDirectory && trackedFiles.Contains(path)) || (!isDirectory && trackedDirectories.Contains(path)))
                        return Decline("worktree entry kind differs from tracked path");
                    var ignored = directory.Ignored || IsIgnored(path, isDirectory, rules);
                    if (isDirectory)
                    {
                        if (!ignored || trackedDirectories.Contains(path) || ignoredFilePredicate is not null)
                            pending.Push((path, rules, ignored));
                    }
                    else if (trackedFiles.Contains(path))
                    {
                        if (ignored && !headEntries.ContainsKey(path)) ignoredIndexOnlyPaths.Add(path);
                    }
                    else if (!ignored)
                    {
                        if (state.Kind == FileKind.Link)
                        {
                            if (!TryReadLinkEntry(state, idLength, out var entry)) return false;
                            preparedEntries[path] = entry;
                            touched[path] = entry.Mode;
                        }
                        else touched[path] = null;
                    }
                    else if (ignoredFilePredicate?.Invoke(path) == true)
                    {
                        if (state.Kind == FileKind.Link) return Decline("ignored planning input is a symbolic link");
                        ignoredFiles!.Add(path);
                    }
                }
            }
            return true;
        }

        private string FullPath(string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

        private bool ReadRules(string source, string prefix, List<IgnoreRule> rules)
        {
            if (!ReadText(source, out var text)) return false;
            // A missing tracked .gitignore can be read from the index by Git.
            if (observed[source].Kind == FileKind.Missing && Path.GetFileName(source) == ".gitignore" &&
                trackedFiles.Contains(prefix + ".gitignore")) return Decline("missing tracked ignore source");
            if (text.StartsWith('\uFEFF')) text = text[1..];
            foreach (var raw in text.Split('\n'))
            {
                var line = TrimIgnoreTrailingSpaces(raw.EndsWith('\r') ? raw[..^1] : raw);
                if (line.Length == 0 || line[0] == '#') continue;
                if (line.Length > 1024 || line.Any(c => c < ' ' || c == '\u007f'))
                    return Decline("unsupported ignore pattern");
                var negated = line[0] == '!';
                if (negated)
                {
                    line = line[1..];
                    if (line.Length == 0) continue;
                }
                var directoryOnly = line.EndsWith('/');
                if (directoryOnly) line = line[..^1];
                var fullPath = line.Contains('/');
                if (line.StartsWith('/')) line = line[1..];
                if (line.Length == 0 || line.Contains("//", StringComparison.Ordinal))
                    return Decline("unsupported ignore path");
                if (!WorktreeIgnorePatternMatcher.TryCompile(line, ignoreCase, out var pattern, out var reason))
                    return Decline(reason);
                // A leading **/ consumes zero or more directories relative to the ignore file.
                rules.Add(new(prefix, directoryOnly, fullPath, pattern, negated));
            }
            return true;
        }

        private static string TrimIgnoreTrailingSpaces(string line)
        {
            var end = line.Length;
            while (end > 0 && line[end - 1] == ' ') end--;
            if (end == line.Length) return line;

            // Only the first space after an odd run of backslashes is escaped.
            var startOfEscapes = end;
            while (startOfEscapes > 0 && line[startOfEscapes - 1] == '\\') startOfEscapes--;
            return line[..(end + (end - startOfEscapes) % 2)];
        }

        private bool IsIgnored(string path, bool directory, List<IgnoreRule> rules)
        {
            // ReadRules appends in precedence order, so the first match from the end wins.
            for (var i = rules.Count - 1; i >= 0; i--)
            {
                var rule = rules[i];
                if ((rule.DirectoryOnly && !directory) || !path.StartsWith(rule.Prefix, StringComparison.Ordinal)) continue;
                var relative = path[rule.Prefix.Length..];
                if (!rule.FullPath) relative = relative[(relative.LastIndexOf('/') + 1)..];
                if (rule.Pattern.IsMatch(relative)) return !rule.Negated;
            }
            return false;
        }

        private bool ReadText(string path, out string text)
        {
            text = "";
            path = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (!Path.IsPathFullyQualified(path) || path != Path.GetFullPath(path))
                return Decline("ambiguous metadata location");
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                var kind = ReadState(parent).Kind;
                if (kind is not (FileKind.Directory or FileKind.Missing)) return Decline("metadata parent shape");
            }
            if (!TryObserve(path, out var state)) return false;
            if (state.Kind == FileKind.Missing) return true;
            if (state.Kind != FileKind.Regular || state.Length > 1024 * 1024)
                return Decline("metadata file shape or size");
            var bytes = new byte[(int)state.Length];
            using var stream = File.OpenRead(path);
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || bytes.AsSpan().Contains((byte)0))
                return Decline("metadata length changed or contains NUL");
            text = Utf8.GetString(bytes);
            return true;
        }

        private bool TryObserve(string path, out FileState state, bool gitlink = false)
        {
            state = ReadState(path);
            if (state.Kind == FileKind.Unsupported)
                return Decline(gitlink ? UnsupportedGitlink : "unsupported filesystem entry");
            if (observed.TryGetValue(path, out var previous) && state != previous)
                return Decline("filesystem entry changed");
            observed[path] = state;
            return true;
        }
    }

    private sealed record IgnoreRule(string Prefix, bool DirectoryOnly, bool FullPath,
        WorktreeIgnorePatternMatcher Pattern, bool Negated);

    private sealed record IndexEntry(string Mode, string Id, Timestamp Creation, Timestamp Write,
        uint Device, uint Inode, uint Uid, uint Gid, uint Size)
    {
        internal bool StatMatches(FileState file, FileState index) =>
            // Require an older whole second even if this Git build stores nanoseconds.
            // A zero-size (possibly smudged) index entry is never trusted.
            Size != 0 && file.Length == Size && file.Write.Seconds < index.Write.Seconds &&
            file.Creation == Creation && file.Write == Write && file.Device == Device &&
            file.Inode == Inode && file.Uid == Uid && file.Gid == Gid;
    }

    private enum FileKind { Missing, Regular, Directory, Link, Unsupported }

    private readonly record struct Timestamp(long Seconds, uint Nanoseconds)
    {
        internal static Timestamp FromUtc(DateTime value)
        {
            var ticks = value.Ticks - DateTime.UnixEpoch.Ticks;
            return ticks < 0 ? new(-1, 0) : new(ticks / TimeSpan.TicksPerSecond, (uint)(ticks % TimeSpan.TicksPerSecond) * 100);
        }
    }

    private readonly record struct FileState(FileKind Kind, long Length = 0, Timestamp Creation = default,
        Timestamp Write = default, uint Device = 0, uint Inode = 0, uint Uid = 0, uint Gid = 0,
        bool Executable = false, ulong Mount = 0, string? LinkTarget = null);

    private static FileState ReadState(string path)
    {
        if (OperatingSystem.IsLinux()) return ReadLinuxState(path);
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Device | FileAttributes.Offline)) != 0)
                return new(FileKind.Unsupported);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // Directory reparse points include junctions. Only file symlinks are verified here.
                if ((attributes & FileAttributes.Directory) != 0 || new FileInfo(path).LinkTarget is not { } target)
                    return new(FileKind.Unsupported);
                // Git for Windows translates native separators and path prefixes in readlink.
                return new(FileKind.Link, LinkTarget:
                    target.IndexOfAny(['\\', ':', '\uFFFD']) < 0 && Utf8.GetByteCount(target) < 260 ? target : null);
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                var directory = new DirectoryInfo(path);
                return new(FileKind.Directory, Creation: Timestamp.FromUtc(directory.CreationTimeUtc),
                    Write: Timestamp.FromUtc(directory.LastWriteTimeUtc));
            }
            var file = new FileInfo(path);
            return new(FileKind.Regular, file.Length, Timestamp.FromUtc(file.CreationTimeUtc), Timestamp.FromUtc(file.LastWriteTimeUtc));
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    private static FileState ReadLinuxState(string path)
    {
        const uint basicAndMountId = 0x17ff; // STATX_BASIC_STATS | STATX_MNT_ID
        if (Statx(-100, path, 0x100, basicAndMountId, out var stat) != 0) // AT_FDCWD, AT_SYMLINK_NOFOLLOW
            return Marshal.GetLastPInvokeError() is 2 or 20 ? default : new(FileKind.Unsupported);
        if ((stat.Mask & basicAndMountId) != basicAndMountId) return new(FileKind.Unsupported);
        var kind = (stat.Mode & 0xf000) switch
        {
            0x4000 => FileKind.Directory,
            0x8000 => FileKind.Regular,
            0xa000 => FileKind.Link,
            _ => FileKind.Unsupported,
        };
        var device = (stat.DeviceMinor & 0xff) | ((stat.DeviceMajor & 0xfff) << 8) | ((stat.DeviceMinor & ~0xffu) << 12);
        var target = kind == FileKind.Link ? new FileInfo(path).LinkTarget : null;
        if (target is not null && (target.Contains('\uFFFD') || Utf8.GetByteCount(target) != stat.Size)) target = null;
        return new(kind, stat.Size, new(stat.ChangeSeconds, stat.ChangeNanos), new(stat.WriteSeconds, stat.WriteNanos),
            device, (uint)stat.Inode, stat.Uid, stat.Gid, (stat.Mode & 0x40) != 0, stat.MountId, target);
    }

    // statx has a fixed Linux UAPI layout, including on 32-bit systems.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(24)] internal uint Gid;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal long Size;
        [FieldOffset(96)] internal long ChangeSeconds;
        [FieldOffset(104)] internal uint ChangeNanos;
        [FieldOffset(112)] internal long WriteSeconds;
        [FieldOffset(120)] internal uint WriteNanos;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong MountId;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStatx stat);
}
