using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// One immutable fact snapshot owns the object memo and the cat-file session.
internal sealed class GoalBranchObjectReader(string executionDirectory, Func<string, string, byte[]>? readStoredObject = null) : IDisposable
{
    private readonly object sync = new();
    private readonly Dictionary<string, Commit> commits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyDictionary<string, TreeEntry>> trees = new(StringComparer.Ordinal);
    private FrozenSet<string> shallowCommits = FrozenSet<string>.Empty;
    private HandleListLaunchedProcess? process;
    private GitCli.ProcessCompletion? completion;
    private PipeDrain? errors;
    private bool unavailable;
    private bool storedAncestryConfirmed;

    internal int? LiveProcessId
    {
        get
        {
            lock (sync) return process is { HasExited: false } child ? child.Id : null;
        }
    }

    // Null means no unique merge base. Paint both histories down all parents until
    // every queued commit is older in the graph than an already discovered common commit.
    internal string? FindUniqueMergeBase(string first, string second)
    {
        lock (sync)
        {
            var nodes = new Dictionary<string, PaintedCommit>(StringComparer.Ordinal);
            var queue = new PriorityQueue<PaintedCommit, (long Date, int Order)>();
            var candidates = new HashSet<PaintedCommit>();
            var pending = 0;
            var order = 0;
            Paint(first, PaintFlags.First);
            Paint(second, PaintFlags.Second);
            while (pending > 0)
            {
                var node = queue.Dequeue();
                node.Queued = false;
                var flags = node.Flags;
                if ((flags & PaintFlags.Stale) == 0)
                {
                    pending--;
                    if (flags == (PaintFlags.First | PaintFlags.Second))
                    {
                        candidates.Add(node);
                        flags |= PaintFlags.Stale;
                    }
                }
                foreach (var parent in node.Commit.Parents) Paint(parent, flags);
            }

            candidates.RemoveWhere(node => (node.Flags & PaintFlags.Stale) != 0);
            if (candidates.Count > 1)
            {
                // Commit dates are only a scheduling heuristic. A skewed date can leave
                // stale propagation queued between two candidates when the paint stops.
                var candidateIds = candidates.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
                var ancestors = new Stack<string>(candidates.SelectMany(node => node.Commit.Parents));
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (candidateIds.Count > 1 && ancestors.TryPop(out var ancestor))
                {
                    if (!visited.Add(ancestor)) continue;
                    candidateIds.Remove(ancestor);
                    foreach (var parent in ReadCommit(ancestor).Parents) ancestors.Push(parent);
                }
                return candidateIds.Count == 1 ? candidateIds.Single() : null;
            }
            return candidates.Count == 1 ? candidates.Single().Id : null;

            void Paint(string id, PaintFlags flags)
            {
                if (!nodes.TryGetValue(id, out var node))
                {
                    node = new PaintedCommit(id, ReadCommit(id));
                    nodes.Add(id, node);
                }
                var combined = node.Flags | flags;
                if (combined == node.Flags) return;
                if ((node.Flags & PaintFlags.Stale) != 0) return;
                var stale = (combined & PaintFlags.Stale) != 0;
                if (node.Queued && stale) pending--;
                node.Flags = combined;
                if (node.Queued) return;
                node.Queued = true;
                if (!stale) pending++;
                queue.Enqueue(node, (~node.Commit.CommitterDate, order++));
            }
        }
    }

    internal string ReadCommitTree(string id)
    {
        lock (sync) return ReadCommit(id).Tree;
    }

    internal IReadOnlyList<string> ReadCommitParents(string id)
    {
        lock (sync) return ReadCommit(id).Parents;
    }

    // Object reads load shallow metadata before exposing the effective commit parents.
    internal bool HasShallowHistory
    {
        get { lock (sync) return shallowCommits.Count != 0; }
    }

    internal IReadOnlyDictionary<string, TreeEntry> ReadTree(string id)
    {
        lock (sync)
        {
            EnsureAvailable();
            if (trees.TryGetValue(id, out var cached)) return cached;
            ReadOnlySpan<byte> bytes = ReadObject(id, "tree");
            var entries = new Dictionary<string, TreeEntry>(StringComparer.Ordinal);
            while (!bytes.IsEmpty)
            {
                var space = bytes.IndexOf((byte)' ');
                if (space is < 1 or > 6) throw new InvalidDataException("Invalid tree mode.");
                var mode = CanonicalMode(bytes[..space]);
                bytes = bytes[(space + 1)..];
                var end = bytes.IndexOf((byte)0);
                if (end < 1 || bytes.Length - end < 21 || bytes[..end].Contains((byte)'/'))
                    throw new InvalidDataException("Invalid tree entry.");

                // Latin-1 is a reversible byte key. Decode as UTF-8 only when Git
                // would emit the path, so an unchanged non-UTF-8 name is harmless.
                var name = Encoding.Latin1.GetString(bytes[..end]);
                var objectId = Convert.ToHexStringLower(bytes.Slice(end + 1, 20));
                if (name is "." or ".." || objectId.All(c => c == '0') ||
                    !entries.TryAdd(name, new TreeEntry(mode, objectId)))
                    throw new InvalidDataException("Invalid tree entry.");
                bytes = bytes[(end + 21)..];
            }
            trees.Add(id, entries);
            return entries;
        }
    }

    private Commit ReadCommit(string id)
    {
        EnsureAvailable();
        if (commits.TryGetValue(id, out var cached)) return cached;
        ReadOnlySpan<byte> bytes = ReadObject(id, "commit");
        var tree = ParseObjectId(TakeLine(ref bytes), "tree "u8);
        var parents = new List<string>();
        while (bytes.StartsWith("parent "u8))
            parents.Add(ParseObjectId(TakeLine(ref bytes), "parent "u8));

        long? date = null;
        for (var line = TakeLine(ref bytes); !line.IsEmpty; line = TakeLine(ref bytes))
        {
            if (line.StartsWith("parent "u8))
                throw new InvalidDataException("Misplaced parent header.");
            if (!line.StartsWith("committer "u8)) continue;
            var timezone = line.LastIndexOf((byte)' ');
            var name = line[..timezone].LastIndexOf((byte)' ');
            if (date is not null || name < "committer ".Length ||
                !long.TryParse(line[(name + 1)..timezone], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var seconds))
                throw new InvalidDataException("Invalid committer date.");
            date = seconds;
        }
        var commit = new Commit(tree, shallowCommits.Contains(id) ? [] : parents,
            date ?? throw new InvalidDataException("Missing committer date."));
        commits.Add(id, commit);
        return commit;
    }

    private static ReadOnlySpan<byte> TakeLine(ref ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)'\n');
        if (end < 0) throw new InvalidDataException("Incomplete commit header.");
        var line = bytes[..end];
        bytes = bytes[(end + 1)..];
        return line;
    }

    private static string ParseObjectId(ReadOnlySpan<byte> line, ReadOnlySpan<byte> prefix)
    {
        if (!line.StartsWith(prefix) || line.Length != prefix.Length + 40)
            throw new InvalidDataException("Invalid commit object id.");
        var id = Encoding.ASCII.GetString(line[prefix.Length..]);
        if (!id.All(Uri.IsHexDigit) || id.All(c => c == '0'))
            throw new InvalidDataException("Invalid commit object id.");
        return id.ToLowerInvariant();
    }

    private static string CanonicalMode(ReadOnlySpan<byte> value)
    {
        var mode = 0;
        foreach (var digit in value)
        {
            if (digit is < (byte)'0' or > (byte)'7')
                throw new InvalidDataException("Invalid tree mode.");
            mode = (mode << 3) | (digit - '0');
        }
        return (mode & 0xF000) switch
        {
            0x4000 => "040000",
            0x8000 => (mode & 0x40) != 0 ? "100755" : "100644",
            0xA000 => "120000",
            0xE000 => "160000",
            _ => throw new NotSupportedException("Unsupported Git tree mode.")
        };
    }

    private void EnsureAvailable()
    {
        if (unavailable) throw new IOException("Git object reader is unavailable.");
    }

    private byte[] ReadObject(string id, string type)
    {
        if (readStoredObject is not null)
        {
            if (!storedAncestryConfirmed)
            {
                if (!SupportsRawAncestry(Environment.GetEnvironmentVariable))
                    throw new NotSupportedException("Git history cannot be read from raw objects.");
                storedAncestryConfirmed = true;
            }
            return readStoredObject(id, type);
        }

        Task<byte[]>? request = null;
        try
        {
            var child = process ?? Start();
            // The Windows launcher uses synchronous anonymous pipes. On timeout,
            // terminate the child before closing the streams to unblock the exchange.
            request = Task.Run(() => Exchange(child, id, type));
            return request.WaitAsync(TimeSpan.FromMilliseconds(GitCli.DefaultTimeoutMilliseconds))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (IsProcessFailure(ex))
        {
            unavailable = true;
            Stop(abort: true, request);
            throw new IOException("Git object retrieval failed.", ex);
        }
    }

    private HandleListLaunchedProcess Start()
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = executionDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        string[] args = ["cat-file", "--batch"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        var suppressed = GitCli.ApplyLaunchSettings(info, readCommand: true);
        if (!SupportsRawAncestry(name => info.Environment.TryGetValue(name, out var value) ? value : null))
            throw new NotSupportedException("Git history cannot be read from raw objects.");

        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        completion = GitCli.ProcessCompletion.Begin(Volatile.Read(ref GitCli.CompletionObserver),
            "cat-file", TimeProvider.System);
        using (LaunchLockTelemetry.Attribution.IsActive ? LaunchLockSiteCapture.BeginGit(args) : null)
            process = suppressed
                ? HandleListProcessLauncher.StartSuppressed(info, entry: LaunchLockEntryPoint.GitCli)
                : HandleListProcessLauncher.Start(info, LaunchLockEntryPoint.GitCli);
        var child = process ?? throw new IOException("Unable to start git object reader.");
        completion?.Started();
        if (GitCli.LaunchObserver is { } observer) GitCli.NotifyLaunch(observer, args);
        errors = PipeDrain.Start(child.StandardError, "git-object-stderr");
        return child;
    }

    private bool SupportsRawAncestry(Func<string, string?> readEnvironment)
    {
        string[] overrides =
        [
            "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY",
            "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_SHALLOW_FILE", "GIT_GRAFT_FILE",
            "GIT_REPLACE_REF_BASE", "GIT_NO_REPLACE_OBJECTS", "GIT_NAMESPACE"
        ];
        if (overrides.Any(name => readEnvironment(name) is not null)) return false;

        var gitDirectory = Path.Combine(executionDirectory, ".git");
        var attributes = File.GetAttributes(gitDirectory);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
        if ((attributes & FileAttributes.Directory) == 0)
        {
            var pointer = GitRevisionReader.ReadBranchMetadataLine(gitDirectory);
            if (pointer is null || !pointer.StartsWith("gitdir: ", StringComparison.Ordinal)) return false;
            gitDirectory = Path.GetFullPath(pointer["gitdir: ".Length..], executionDirectory);
        }
        var commonDirectory = gitDirectory;
        var commonPath = Path.Combine(gitDirectory, "commondir");
        if (GitRevisionReader.WorkTreeMetadataEntryExists(commonPath))
        {
            var relativePath = GitRevisionReader.ReadBranchMetadataLine(commonPath);
            if (relativePath is null) return false;
            commonDirectory = Path.GetFullPath(relativePath, gitDirectory);
        }
        if (!Directory.Exists(commonDirectory) || HasHistoryOverrides(commonDirectory) ||
            (gitDirectory != commonDirectory && HasHistoryOverrides(gitDirectory))) return false;

        if (gitDirectory != commonDirectory &&
            GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(gitDirectory, "shallow"))) return false;

        var shallowPath = Path.Combine(commonDirectory, "shallow");
        if (GitRevisionReader.WorkTreeMetadataEntryExists(shallowPath))
        {
            try { shallowCommits = ReadShallowCommits(shallowPath); }
            catch (InvalidDataException) { return false; }
        }

        var packed = Path.Combine(commonDirectory, "packed-refs");
        return !GitRevisionReader.WorkTreeMetadataEntryExists(packed) ||
            !File.ReadLines(packed).Any(line =>
            {
                var separator = line.IndexOf(' ');
                return separator >= 0 &&
                    line.AsSpan(separator + 1).StartsWith("refs/replace/", StringComparison.OrdinalIgnoreCase);
            });
    }

    private static bool HasHistoryOverrides(string directory) =>
        GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(directory, "info", "grafts")) ||
        GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(directory, "refs", "replace")) ||
        GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(directory, "reftable"));

    private static FrozenSet<string> ReadShallowCommits(string path)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadOnlySpan<byte> remaining = File.ReadAllBytes(path);
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf((byte)'\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            if (newline >= 0 && line.EndsWith("\r"u8)) line = line[..^1];
            ids.Add(ParseObjectId(line, []));
            if (newline < 0) break;
            remaining = remaining[(newline + 1)..];
        }
        return ids.ToFrozenSet(ids.Comparer);
    }

    private static byte[] Exchange(HandleListLaunchedProcess child, string id, string type)
    {
        child.StandardInput.Write(id + "\n");
        child.StandardInput.Flush();
        var stream = child.StandardOutput.BaseStream;
        var header = new StringBuilder();
        int value;
        while ((value = stream.ReadByte()) != '\n')
        {
            if (value < 0 || value > 127 || header.Length >= 128)
                throw new IOException("Invalid git batch header.");
            header.Append((char)value);
        }
        var fields = header.ToString().Split(' ');
        if (fields.Length != 3 || !fields[0].Equals(id, StringComparison.OrdinalIgnoreCase) || fields[1] != type ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size > Array.MaxLength)
            throw new IOException("Unexpected git batch object identity, type or size.");
        var bytes = GC.AllocateUninitializedArray<byte>(size);
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != '\n') throw new IOException("Incomplete git batch object.");
        return bytes;
    }

    public void Dispose()
    {
        lock (sync)
        {
            unavailable = true;
            Stop(abort: false, request: null);
            commits.Clear();
            trees.Clear();
        }
    }

    private void Stop(bool abort, Task? request)
    {
        if (process is not { } child) return;
        process = null;
        try
        {
            if (!abort)
            {
                try { child.StandardInput.Close(); }
                catch (Exception ex) when (IsProcessFailure(ex)) { abort = true; }
            }
            if (abort || !child.WaitForExit(PipeDrain.DefaultTimeoutMilliseconds))
            {
                if (!child.HasExited)
                {
                    try { child.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (IsProcessFailure(ex)) { child.Kill(); }
                }
                child.WaitForExit(PipeDrain.DefaultTimeoutMilliseconds);
            }
        }
        catch (Exception ex) when (IsProcessFailure(ex)) { }
        finally
        {
            try { request?.WaitAsync(TimeSpan.FromMilliseconds(PipeDrain.DefaultTimeoutMilliseconds)).GetAwaiter().GetResult(); }
            catch (Exception ex) when (IsProcessFailure(ex)) { }
            errors?.Join(Environment.TickCount64 + PipeDrain.DefaultTimeoutMilliseconds);
            try { completion?.CompleteIfExited(child); }
            finally
            {
                try { child.Dispose(); }
                catch (Exception ex) when (IsProcessFailure(ex)) { }
                errors = null;
                completion = null;
            }
        }
    }

    private static bool IsProcessFailure(Exception ex) => ex is IOException or InvalidOperationException or
        Win32Exception or UnauthorizedAccessException or ArgumentException or NotSupportedException or TimeoutException;

    internal sealed record TreeEntry(string Mode, string Id)
    {
        internal bool IsTree => Mode == "040000";
    }

    private sealed record Commit(string Tree, IReadOnlyList<string> Parents, long CommitterDate);

    private sealed class PaintedCommit(string id, Commit commit)
    {
        internal string Id { get; } = id;
        internal Commit Commit { get; } = commit;
        internal PaintFlags Flags { get; set; }
        internal bool Queued { get; set; }
    }

    [Flags]
    private enum PaintFlags { First = 1, Second = 2, Stale = 4 }
}
