using System.Collections.Immutable;
using System.Globalization;

namespace Mcg.AgentOrchestrator.Infrastructure;

// A completed entry is an immutable answer for one operation on an ordered commit pair.
internal sealed class CommitPairReadMemo
{
    private static readonly StringComparer DirectoryComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static CommitPairReadMemo Shared { get; } = new(4096);

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _completed = new(new KeyComparer());
    private readonly LinkedList<Entry> _recency = new();
    private readonly Dictionary<Key, Lazy<object>> _inFlight = new(new KeyComparer());

    internal CommitPairReadMemo(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    // On a failed or incomplete read, callers can apply their original command-result handling.
    internal sealed record Answer<T>(T Value, GitCli.GitResult? UncacheableCommand);

    internal Answer<ImmutableArray<string>> ChangedFiles(string directory, string baseline, string candidate,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, baseline, candidate, Operation.ChangedFiles, runner ?? GitCli.Run,
            static (first, second) => ["diff", "--name-only", $"{first}...{second}"],
            static result => (result.Succeeded, (result.Output ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToImmutableArray()));

    internal Answer<string> MergeBase(string directory, string first, string second,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, first, second, Operation.MergeBase, runner ?? GitCli.Run,
            static (left, right) => ["merge-base", left, right],
            static result =>
            {
                var id = result.Output?.Trim() ?? string.Empty;
                return (result.Succeeded && IsFullCommitId(id), id);
            });

    internal string? ResolveMergeBaseScalar(string directory, string first, string second)
    {
        var answer = MergeBase(directory, first, second,
            static (root, args) => GitCli.Run(root, GitCli.DefaultTimeoutMilliseconds, args));
        return answer.UncacheableCommand is { Succeeded: false } or { DrainTimedOut: true } ||
            answer.Value.Length < 7 || !answer.Value.All(Uri.IsHexDigit) ? null : answer.Value;
    }

    internal Answer<bool> IsAncestor(string directory, string ancestor, string descendant,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, ancestor, descendant, Operation.IsAncestor, runner ?? GitCli.Run,
            static (first, second) => ["merge-base", "--is-ancestor", first, second],
            // GitCli also reports exit 1 with an error diagnostic for process or pipe failures.
            static result => (result.Succeeded || (result.ExitCode == 1 && string.IsNullOrEmpty(result.Error)), result.Succeeded));

    internal Answer<int> MergeCommitCount(string directory, string baseline, string candidate,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, baseline, candidate, Operation.MergeCommitCount, runner ?? GitCli.Run,
            static (first, second) => ["rev-list", "--merges", "--count", $"{first}..{second}"],
            static result =>
            {
                var parsed = int.TryParse(result.Output?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count);
                return (result.Succeeded && parsed, count);
            });

    private Answer<T> Read<T>(string directory, string first, string second, Operation operation,
        Func<string, string[], GitCli.GitResult> run, Func<string, string, string[]> arguments,
        Func<GitCli.GitResult, (bool Valid, T Value)> decode)
    {
        var common = EligibleCommonDirectory(directory, operation, out var objectIdLength);
        if (common is null ||
            !TryResolveCommit(directory, first, objectIdLength, out var firstId) ||
            !TryResolveCommit(directory, second, objectIdLength, out var secondId))
            return Execute(first, second);

        var key = new Key(operation, common, firstId, secondId);
        Lazy<object> pending;
        lock (_gate)
        {
            if (_completed.TryGetValue(key, out var hit))
            {
                _recency.Remove(hit);
                _recency.AddFirst(hit);
                return (Answer<T>)hit.Value.Answer;
            }
            if (!_inFlight.TryGetValue(key, out pending!))
            {
                pending = new Lazy<object>(() => ExecuteAndPublish(key, () => Execute(firstId, secondId)));
                _inFlight.Add(key, pending);
            }
        }
        return (Answer<T>)pending.Value;

        Answer<T> Execute(string left, string right)
        {
            var command = run(directory, arguments(left, right));
            var (valid, value) = decode(command);
            return new(value, valid && command.ProcessStarted && !command.DrainTimedOut ? null : command);
        }
    }

    private Answer<T> ExecuteAndPublish<T>(Key key, Func<Answer<T>> execute)
    {
        try
        {
            var answer = execute();
            if (answer.UncacheableCommand is null)
            {
                lock (_gate)
                {
                    _completed.Add(key, _recency.AddFirst(new Entry(key, answer)));
                    if (_completed.Count > _capacity)
                    {
                        _completed.Remove(_recency.Last!.Value.Key);
                        _recency.RemoveLast();
                    }
                }
            }
            return answer;
        }
        finally
        {
            lock (_gate) _inFlight.Remove(key);
        }
    }

    private static bool TryResolveCommit(string directory, string revision, int objectIdLength, out string id)
    {
        id = revision;
        // Callers pass canonical commit IDs from earlier Git reads, or revisions that must
        // be resolved freshly. The command itself validates object availability on a miss.
        return (revision.Length == objectIdLength && IsFullCommitId(revision)) ||
            (!revision.EndsWith("^{tree}", StringComparison.Ordinal) &&
                GitRefFileResolver.TryResolve(directory, revision, out id) &&
                id.Length == objectIdLength && IsFullCommitId(id));
    }

    private static bool IsFullCommitId(string id) => id.Length is 40 or 64 &&
        id.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string? EligibleCommonDirectory(string directory, Operation operation, out int objectIdLength)
    {
        objectIdLength = 0;
        // These controls are inherited by worker sessions and have no effect on
        // repository selection or on read-only queries with redirected streams.
        var environment = new Dictionary<string, string>(DirectoryComparer);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            var canonical = OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name;
            if (canonical.StartsWith("GIT_", StringComparison.Ordinal) && canonical is not
                ("GIT_EDITOR" or "GIT_ASKPASS" or "GIT_PAGER" or "GIT_OPTIONAL_LOCKS"))
                environment[name] = (string)entry.Value!;
        }
        var common = GitRevisionReader.ResolveCommonDirectoryFromEnvironment(directory, environment);
        if (common is null) return null;

        try
        {
            if (GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "shallow")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "info", "grafts")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "refs", "replace")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "reftable")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "packed-refs.lock")) ||
                !GitRevisionReader.TryReadPackedRefs(common, out var packed) ||
                packed.Any(entry => entry.Name.StartsWith("refs/replace/", StringComparison.Ordinal)) ||
                !GitRevisionReader.HasConclusiveWorkTreeConfig(Path.Combine(common, "config"), out objectIdLength) ||
                operation == Operation.ChangedFiles && !HasStableDiffConfiguration(directory, common))
                return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(common));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // The unmodified diff command honors path quoting, rename detection, ordering and
    // submodule settings. With any of those overrides, preserve the invocation as-is.
    private static bool HasStableDiffConfiguration(string directory, string common)
    {
        if (!WorktreeDirtyTreeHasher.TryGetConfigurationSources(Environment.GetEnvironmentVariable, out var sources) ||
            GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(directory, ".gitmodules")))
            return false;

        sources.Add(Path.Combine(common, "config"));
        if (!GitRevisionReader.TryLocateRefStore(directory, Environment.GetEnvironmentVariable, out var git, out _))
            return false;
        sources.Add(Path.Combine(git, "config.worktree"));

        foreach (var source in sources)
        {
            if (source == "/dev/null" || OperatingSystem.IsWindows() && source.Equals("NUL", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Path.IsPathFullyQualified(source)) return false;
            if (!GitRevisionReader.WorkTreeMetadataEntryExists(source)) continue;
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return false;

            using var stream = File.OpenRead(source);
            const int limit = 65536;
            if (stream.Length > limit) return false;
            var bytes = new byte[(int)stream.Length + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length == bytes.Length) return false;
            var config = new System.Text.UTF8Encoding(false, true).GetString(bytes, 0, length);
            if (config.Contains('\0') || !GitScanConfigRelevance.TryReadAssignments(config, out var assignments, out _) ||
                assignments.Any(setting =>
                    setting.Kind == GitScanConfigRelevance.Setting.Include ||
                    (setting.Section, setting.Key) is ("core", "quotepath" or "attributesfile") or
                        ("diff", "renames" or "renamelimit" or "orderfile" or "ignoresubmodules" or "algorithm") or
                        ("submodule", "ignore") or ("feature", "manyfiles")))
                return false;
        }
        return true;
    }

    private enum Operation { ChangedFiles, MergeBase, IsAncestor, MergeCommitCount }
    private readonly record struct Key(Operation Operation, string CommonDirectory, string First, string Second);
    private sealed record Entry(Key Key, object Answer);

    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        public bool Equals(Key x, Key y) => x.Operation == y.Operation &&
            DirectoryComparer.Equals(x.CommonDirectory, y.CommonDirectory) && x.First == y.First && x.Second == y.Second;

        public int GetHashCode(Key key) => HashCode.Combine(key.Operation, DirectoryComparer.GetHashCode(key.CommonDirectory),
            key.First, key.Second);
    }
}
