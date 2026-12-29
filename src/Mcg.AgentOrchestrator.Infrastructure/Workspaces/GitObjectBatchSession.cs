using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GitObjectBatchSession(string directory) : IDisposable
{
    internal sealed record TreeEntry(string Id, bool IsTree)
    {
        internal string Mode { get; init; } = "";
    }

    private readonly object sync = new();
    private readonly Dictionary<string, IReadOnlyDictionary<string, TreeEntry>> trees = new(StringComparer.Ordinal);
    private HandleListLaunchedProcess? process;
    private GitCli.ProcessCompletion? completion;
    private PipeDrain? errors;
    private Encoding outputEncoding = Encoding.UTF8;
    private bool unavailable;

    internal (string Id, string TreeId) ReadCommit(string revision) => Read(revision + "^{commit}", "commit", (id, bytes) =>
    {
        var end = Array.IndexOf(bytes, (byte)'\n');
        if (end != "tree ".Length + id.Length || !bytes.AsSpan().StartsWith("tree "u8))
            throw new InvalidDataException("Invalid Git commit tree header.");
        var tree = Encoding.ASCII.GetString(bytes, "tree ".Length, id.Length);
        if (!IsObjectId(tree)) throw new InvalidDataException("Invalid Git commit tree identity.");
        return (id, tree);
    });

    internal IReadOnlyDictionary<string, TreeEntry> ReadTree(string id)
    {
        lock (sync)
        {
            EnsureAvailable();
            if (trees.TryGetValue(id, out var cached)) return cached;
            return trees[id] = Read(id, "tree", static (identity, bytes) => ParseTree(bytes, identity.Length / 2));
        }
    }

    internal byte[] ReadBlob(string id) => Read(id, "blob", static (_, bytes) => bytes);

    internal string DecodeBlob(byte[] bytes)
    {
        using var content = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(content, outputEncoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private T Read<T>(string specification, string type, Func<string, byte[], T> decode)
    {
        lock (sync)
        {
            EnsureAvailable();
            Task<(string Id, byte[] Bytes)>? request = null;
            try
            {
                if (specification.IndexOfAny(['\0', '\r', '\n']) >= 0)
                    throw new InvalidDataException("Invalid Git batch object specification.");
                var child = process ?? Start();
                // Kill the child first on timeout so synchronous Windows pipe I/O unblocks.
                request = Task.Run(() => Exchange(child, specification, type));
                var (id, bytes) = request.WaitAsync(TimeSpan.FromMilliseconds(GitCli.DefaultTimeoutMilliseconds))
                    .GetAwaiter().GetResult();
                return decode(id, bytes);
            }
            catch (Exception ex) when (IsProcessFailure(ex))
            {
                unavailable = true;
                Stop(abort: true, request);
                throw new InvalidOperationException("Git class evidence unavailable.", ex);
            }
        }
    }

    private HandleListLaunchedProcess Start()
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        string[] args = ["cat-file", "--batch"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        var suppressed = GitCli.ApplyLaunchSettings(info, readCommand: true);
        completion = GitCli.ProcessCompletion.Begin(Volatile.Read(ref GitCli.CompletionObserver),
            "cat-file", TimeProvider.System);
        using (LaunchLockTelemetry.Attribution.IsActive ? LaunchLockSiteCapture.BeginGit(args) : null)
            process = suppressed
                ? HandleListProcessLauncher.StartSuppressed(info, entry: LaunchLockEntryPoint.GitCli)
                : HandleListProcessLauncher.Start(info, LaunchLockEntryPoint.GitCli);
        var child = process ?? throw new IOException("Unable to start Git object session.");
        completion?.Started();
        errors = PipeDrain.Start(child.StandardError, "git-class-evidence-stderr");
        if (GitCli.LaunchObserver is { } observer) GitCli.NotifyLaunch(observer, args);
        outputEncoding = child.StandardOutput.CurrentEncoding;
        return child;
    }

    private static (string Id, byte[] Bytes) Exchange(HandleListLaunchedProcess child, string specification, string type)
    {
        child.StandardInput.Write(specification + "\n");
        child.StandardInput.Flush();
        var stream = child.StandardOutput.BaseStream;
        var header = new StringBuilder();
        int value;
        while ((value = stream.ReadByte()) != '\n')
        {
            if (value < 0 || value > 127 || header.Length >= 128)
                throw new IOException("Invalid Git batch header.");
            header.Append((char)value);
        }

        var fields = header.ToString().Split(' ');
        if (fields.Length != 3 || !IsObjectId(fields[0]) || fields[1] != type ||
            (IsObjectId(specification) && !fields[0].Equals(specification, StringComparison.OrdinalIgnoreCase)) ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size > Array.MaxLength)
            throw new IOException("Unexpected Git batch object identity, type or size.");
        var bytes = GC.AllocateUninitializedArray<byte>(size);
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != '\n' || child.HasExited) throw new IOException("Incomplete Git batch exchange.");
        return (fields[0], bytes);
    }

    private static IReadOnlyDictionary<string, TreeEntry> ParseTree(ReadOnlySpan<byte> bytes, int idSize)
    {
        var entries = new Dictionary<string, TreeEntry>(StringComparer.Ordinal);
        while (!bytes.IsEmpty)
        {
            var space = bytes.IndexOf((byte)' ');
            if (space is < 1 or > 6) throw new InvalidDataException("Invalid Git tree mode.");
            var mode = bytes[..space];
            foreach (var digit in mode)
                if (digit is < (byte)'0' or > (byte)'7') throw new InvalidDataException("Invalid Git tree mode.");
            bytes = bytes[(space + 1)..];
            var end = bytes.IndexOf((byte)0);
            if (end < 1 || bytes.Length - end <= idSize || bytes[..end].Contains((byte)'/'))
                throw new InvalidDataException("Invalid Git tree entry.");
            // A reversible byte key keeps unrelated non-UTF-8 names distinct.
            var name = Encoding.Latin1.GetString(bytes[..end]);
            var id = Convert.ToHexStringLower(bytes.Slice(end + 1, idSize));
            if (!entries.TryAdd(name, new(id, mode.SequenceEqual("40000"u8) || mode.SequenceEqual("040000"u8))
                { Mode = Encoding.ASCII.GetString(mode) }))
                throw new InvalidDataException("Duplicate Git tree entry.");
            bytes = bytes[(end + 1 + idSize)..];
        }
        return entries;
    }

    private static bool IsObjectId(string id) => id.Length is 40 or 64 && id.All(Uri.IsHexDigit);

    private void EnsureAvailable()
    {
        if (unavailable) throw new InvalidOperationException("Git class evidence unavailable.");
    }

    public void Dispose()
    {
        lock (sync)
        {
            unavailable = true;
            Stop(abort: false, request: null);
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

    private static bool IsProcessFailure(Exception ex) => ex is IOException or InvalidDataException or InvalidOperationException or
        Win32Exception or UnauthorizedAccessException or ArgumentException or NotSupportedException or TimeoutException;
}
