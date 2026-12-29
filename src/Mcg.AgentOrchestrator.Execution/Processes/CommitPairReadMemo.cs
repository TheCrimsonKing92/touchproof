using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// A completed entry is an immutable answer for one operation on an ordered commit pair.
internal sealed class CommitPairReadMemo
{
    private static readonly StringComparer DirectoryComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Lazy<string?> SystemAttributesPath = new(() =>
    {
        var command = GitCli.Run(AppContext.BaseDirectory, "var", "GIT_ATTR_SYSTEM");
        var path = command.Output?.TrimEnd('\r', '\n') ?? string.Empty;
        return command is { Succeeded: true, ProcessStarted: true, DrainTimedOut: false } &&
            Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) ? path : null;
    });
    internal static CommitPairReadMemo Shared { get; } = new(4096);

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _completed = new(new KeyComparer());
    private readonly LinkedList<Entry> _recency = new();
    private readonly Dictionary<Key, PendingRead> _inFlight = new(new KeyComparer());

    private readonly int _visitLimit;

    internal CommitPairReadMemo(int capacity, int visitLimit = InProcessCommitAncestry.VisitLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _visitLimit = visitLimit;
    }

    // On a failed or incomplete read, callers can apply their original command-result handling.
    internal sealed record Answer<T>(T Value, GitCli.GitResult? UncacheableCommand);

    internal Answer<ImmutableArray<string>> ChangedFiles(string directory, string baseline, string candidate,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, baseline, candidate, Operation.ChangedFiles, runner ?? GitCli.Run,
            static (first, second) => ["diff", "--name-only", $"{first}...{second}"],
            DecodeChangedFiles);

    internal Answer<ImmutableArray<string>> ChangedFilesBetweenCommits(string directory, string baseline, string candidate,
        Func<string, string[], GitCli.GitResult> runner,
        Func<string, string, string, Answer<ImmutableArray<string>>?> readPaths) =>
        Read(directory, baseline, candidate, Operation.ChangedFilesBetweenCommits, runner,
            static (first, second) => ["diff", "--name-only", "--no-ext-diff", first, second],
            DecodeChangedFiles, inProcess: (_, first, second) => readPaths(directory, first, second));

    private static (bool Valid, ImmutableArray<string> Value) DecodeChangedFiles(GitCli.GitResult result) =>
        (result.Succeeded, (result.Output ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToImmutableArray());

    internal Answer<(string PatchId, string FailureReason)> StablePatchId(string directory, string baseline, string candidate,
        Func<string, string, Answer<(string PatchId, string FailureReason)>> compute) =>
        Read(directory, baseline, candidate, Operation.StablePatchId, compute);

    internal Answer<string> MergeBase(string directory, string first, string second,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, first, second, Operation.MergeBase, runner ?? GitCli.Run,
            static (left, right) => ["merge-base", left, right],
            static result =>
            {
                var id = result.Output?.Trim() ?? string.Empty;
                return (result.Succeeded && IsFullCommitId(id), id);
            }, inProcess: ReadMergeBase, singleParentAnswer: static baseline => baseline);

    private Answer<string>? ReadMergeBase(string common, string first, string second)
    {
        if (InProcessCommitAncestry.MergeBase(common, first, second, out var id, _visitLimit) is { } reason)
        {
            InProcessCommitAncestry.Record(reason);
            return null;
        }
        return id is null ? new("", new GitCli.GitResult(1, "", "")) : new(id, null);
    }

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
            static result => (result.Succeeded || (result.ExitCode == 1 && string.IsNullOrEmpty(result.Error)), result.Succeeded),
            inProcess: ReadAncestry);

    private Answer<bool>? ReadAncestry(string common, string first, string second)
    {
        if (InProcessCommitAncestry.IsAncestor(common, first, second, out var answer, _visitLimit) is { } reason)
        {
            InProcessCommitAncestry.Record(reason);
            return null;
        }
        return new(answer, null);
    }

    internal Answer<int> MergeCommitCount(string directory, string baseline, string candidate,
        Func<string, string[], GitCli.GitResult>? runner = null) =>
        Read(directory, baseline, candidate, Operation.MergeCommitCount, runner ?? GitCli.Run,
            static (first, second) => ["rev-list", "--merges", "--count", $"{first}..{second}"],
            static result =>
            {
                var parsed = int.TryParse(result.Output?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count);
                return (result.Succeeded && parsed, count);
            }, singleParentAnswer: static _ => 0);

    private Answer<T> Read<T>(string directory, string first, string second, Operation operation,
        Func<string, string[], GitCli.GitResult> run, Func<string, string, string[]> arguments,
        Func<GitCli.GitResult, (bool Valid, T Value)> decode,
        Func<string, string, string, Answer<T>?>? inProcess = null, Func<string, T>? singleParentAnswer = null) =>
        Read(directory, first, second, operation, (left, right) =>
        {
            var command = run(directory, arguments(left, right));
            var (valid, value) = decode(command);
            return new Answer<T>(value, valid && command.ProcessStarted && !command.DrainTimedOut ? null : command);
        }, inProcess, run == GitCli.Run ? singleParentAnswer : null);

    private Answer<T> Read<T>(string directory, string first, string second, Operation operation,
        Func<string, string, Answer<T>> execute,
        Func<string, string, string, Answer<T>?>? inProcess = null, Func<string, T>? singleParentAnswer = null)
    {
        var checkAttributes = operation is Operation.ChangedFilesBetweenCommits or Operation.StablePatchId;
        bool CandidateHead(string operand) => operation == Operation.ChangedFilesBetweenCommits && operand == "HEAD";
        var common = EligibleCommonDirectory(directory, operation, checkAttributes, out var objectIdLength, out var git, out var decline);
        if (common is null ||
            !TryResolveCommit(directory, first, objectIdLength, out var firstId) ||
            !TryResolveCommit(directory, second, objectIdLength, out var secondId))
        {
            if (inProcess is not null && IsFullCommitId(first) && (IsFullCommitId(second) || CandidateHead(second)) &&
                decline is { } reason)
                InProcessCommitAncestry.Record(reason);
            return execute(first, second);
        }

        // These diff commands let Git distinguish revisions from paths. Even an ignored
        // path can change that decision, so use the original operands and skip the memo.
        if (checkAttributes &&
            (HasDiffOperandPath(directory, first, firstId) || HasDiffOperandPath(directory, second, secondId)))
            return execute(first, second);

        // Candidate diffs also depend on mutable attributes, even for an unchanged, clean HEAD.
        var attributes = checkAttributes ? ReadDiffAttributes(directory, common, git) : null;
        if (checkAttributes && attributes is null) return execute(first, second);

        var key = new Key(operation, common, firstId, secondId);
        PendingRead pending;
        lock (_gate)
        {
            if (_completed.TryGetValue(key, out var hit))
            {
                _recency.Remove(hit);
                if (hit.Value.Attributes == attributes)
                {
                    _recency.AddFirst(hit);
                    return (Answer<T>)hit.Value.Answer;
                }
                _completed.Remove(key);
            }
            if (!_inFlight.TryGetValue(key, out pending!))
            {
                pending = new(attributes, new Lazy<object>(() => ExecuteAndPublish(key, attributes,
                    ReadOnMiss,
                    () => !checkAttributes || ReadDiffAttributes(directory, common, git) == attributes)));
                _inFlight.Add(key, pending);
            }
        }
        return pending.Attributes == attributes ? (Answer<T>)pending.Answer.Value : execute(first, second);

        Answer<T> ReadOnMiss()
        {
            // The linear range shortcut still requires literal commit ids.
            if (singleParentAnswer is not null &&
                first.Length == objectIdLength && IsFullCommitId(first) &&
                second.Length == objectIdLength && IsFullCommitId(second) &&
                LinearCommitPairReader.TryProveLinearRange(common, first, second, out _))
                return new Answer<T>(singleParentAnswer(first), null);

            bool Eligible(string operand) =>
                (operand.Length == objectIdLength && IsFullCommitId(operand)) ||
                (operation == Operation.MergeBase && (operand == "HEAD" || operand.StartsWith("refs/", StringComparison.Ordinal)));

            if (inProcess is not null && Eligible(first) && (Eligible(second) || CandidateHead(second)) &&
                inProcess(common, firstId, secondId) is { } answer)
                return answer;

            return execute(firstId, secondId);
        }
    }

    private static bool HasDiffOperandPath(string directory, string revision, string resolvedId) =>
        Path.Exists(Path.Combine(directory, revision)) ||
        (revision != resolvedId && Path.Exists(Path.Combine(directory, resolvedId)));

    private Answer<T> ExecuteAndPublish<T>(Key key, string? attributes, Func<Answer<T>> execute, Func<bool> canPublish)
    {
        try
        {
            var answer = execute();
            if (answer.UncacheableCommand is null && canPublish())
            {
                lock (_gate)
                {
                    _completed.Add(key, _recency.AddFirst(new Entry(key, attributes, answer)));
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

    private static string? EligibleCommonDirectory(string directory, Operation operation, bool checkAttributes,
        out int objectIdLength, out string git, out InProcessCommitAncestry.Decline? decline)
    {
        decline = null;
        objectIdLength = 0;
        git = string.Empty;
        // These controls are inherited by worker sessions and have no effect on
        // repository selection or on read-only queries with redirected streams.
        var environment = new Dictionary<string, string>(DirectoryComparer);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            var canonical = OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name;
            if (checkAttributes && canonical == "GIT_ATTR_NOSYSTEM" && (string)entry.Value! == "1") continue;
            if (canonical.StartsWith("GIT_", StringComparison.Ordinal) && canonical is not
                ("GIT_EDITOR" or "GIT_ASKPASS" or "GIT_PAGER" or "GIT_OPTIONAL_LOCKS"))
                environment[name] = (string)entry.Value!;
        }
        var common = GitRevisionReader.ResolveCommonDirectoryFromEnvironment(directory, environment);
        if (common is null)
        {
            decline = InProcessCommitAncestry.EnvironmentOverride();
            return null;
        }

        try
        {
            if (InProcessCommitAncestry.CheckHistory(common, checkMetadata: true) is { } reason)
            {
                decline = reason;
                return null;
            }
            decline = InProcessCommitAncestry.CheckRefStorage(common);
            if (decline is not null)
                return null;
            if (!GitRevisionReader.HasConclusiveWorkTreeConfig(Path.Combine(common, "config"), out objectIdLength) ||
                (operation is Operation.ChangedFiles or Operation.ChangedFilesBetweenCommits or Operation.StablePatchId &&
                    !HasStableDiffConfiguration(directory, common, operation, out git)))
                return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(common));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Diff commands honor attributes, path quoting, rename detection, ordering and submodule settings.
    // Repository-local and user attributes can change without a commit.
    private static bool HasStableDiffConfiguration(string directory, string common, Operation operation, out string git)
    {
        git = string.Empty;
        if (GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "info", "attributes")) ||
            !WorktreeDirtyTreeHasher.TryGetConfigurationSources(Environment.GetEnvironmentVariable, out var sources) ||
            GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(directory, ".gitmodules")))
            return false;

        // GIT_CONFIG_GLOBAL replaces user config files only. Git still reads its default attributes.
        var userConfigDirectory = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(userConfigDirectory))
        {
            var home = WorktreeDirtyTreeHasher.EffectiveHome(Environment.GetEnvironmentVariable);
            if (string.IsNullOrEmpty(home)) return false;
            userConfigDirectory = Path.Combine(home, ".config");
        }
        var userAttributes = Path.Combine(userConfigDirectory, "git", "attributes");
        if (!Path.IsPathFullyQualified(userAttributes) || GitRevisionReader.WorkTreeMetadataEntryExists(userAttributes))
            return false;

        sources.Add(Path.Combine(common, "config"));
        if (!GitRevisionReader.TryLocateRefStore(directory, Environment.GetEnvironmentVariable, out git, out _))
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
                        ("submodule", "ignore") or ("feature", "manyfiles") ||
                    (operation == Operation.StablePatchId && setting.Section is "diff" or "patchid")))
                return false;
        }
        return true;
    }

    private static string? ReadDiffAttributes(string directory, string common, string git)
    {
        try
        {
            if (Directory.EnumerateFiles(git, "sharedindex.*").Any()) return null;
            var sources = new List<(string Path, string Name)> { (Path.Combine(git, "index"), "index") };
            // System config and system attributes are independent Git inputs.
            if (Environment.GetEnvironmentVariable("GIT_ATTR_NOSYSTEM") != "1")
            {
                var system = WorktreeDirtyTreeHasher.TryGetAttributeSources(common, Environment.GetEnvironmentVariable,
                    out var defaults, out _) && defaults.Count == 2 ? defaults[0] : SystemAttributesPath.Value;
                if (system is null) return null;
                sources.Add((system, "system"));
            }

            // Git uses the index when a worktree .gitattributes is missing. Include the index
            // and walk ignored directories too, since status omits their attribute files.
            var directories = new Stack<DirectoryInfo>();
            directories.Push(new DirectoryInfo(directory));
            const int maxDirectories = 2048;
            var directoryCount = 1;
            while (directories.TryPop(out var current))
            {
                var attributes = Path.Combine(current.FullName, ".gitattributes");
                if (GitRevisionReader.WorkTreeMetadataEntryExists(attributes))
                    sources.Add((attributes, Path.GetRelativePath(directory, attributes)));
                foreach (var child in current.EnumerateDirectories())
                {
                    if (DirectoryComparer.Equals(child.Name, ".git")) continue;
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0 || ++directoryCount > maxDirectories)
                        return null;
                    directories.Push(child);
                }
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var budget = 16 * 1024 * 1024;
            foreach (var (path, name) in sources.OrderBy(source => source.Name, StringComparer.Ordinal))
            {
                if (!Path.IsPathFullyQualified(path)) return null;
                if (!GitRevisionReader.WorkTreeMetadataEntryExists(path)) continue;
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    return null;
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = file.Length;
                if (length > budget) return null;
                var bytes = new byte[(int)length];
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) return null;
                budget -= bytes.Length;
                hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
                hash.AppendData(SHA256.HashData(bytes));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private enum Operation { ChangedFiles, ChangedFilesBetweenCommits, MergeBase, IsAncestor, MergeCommitCount, StablePatchId }
    private readonly record struct Key(Operation Operation, string CommonDirectory, string First, string Second);
    private sealed record Entry(Key Key, string? Attributes, object Answer);
    private sealed record PendingRead(string? Attributes, Lazy<object> Answer);

    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        public bool Equals(Key x, Key y) => x.Operation == y.Operation &&
            DirectoryComparer.Equals(x.CommonDirectory, y.CommonDirectory) && x.First == y.First && x.Second == y.Second;

        public int GetHashCode(Key key) => HashCode.Combine(key.Operation, DirectoryComparer.GetHashCode(key.CommonDirectory),
            key.First, key.Second);
    }
}
