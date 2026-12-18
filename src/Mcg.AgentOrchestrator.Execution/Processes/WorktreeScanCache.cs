using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WorktreeScanCache(
    Func<string, bool>? hasRunningDispatch = null, Func<string, string?>? environment = null)
{
    private static readonly AsyncLocal<WorktreeScanCache?> ActiveCache = new();
    private readonly object _gate = new();
    // Physical paths preserve the filesystem's spelling, including case-sensitive Windows directories.
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _activated;
    private volatile bool _active;
    private long _scans;
    private long _cacheHits;
    private long _scanWallTicks;

    internal static WorktreeScanCache? Current =>
        ActiveCache.Value is { _active: true } cache ? cache : null;

    internal Func<string, string?> EnvironmentReader { get; } = environment ?? Environment.GetEnvironmentVariable;
    internal long Scans => Interlocked.Read(ref _scans);
    internal long CacheHits => Interlocked.Read(ref _cacheHits);
    internal TimeSpan ScanWallTime => TimeSpan.FromTicks(Interlocked.Read(ref _scanWallTicks));
    internal string Format() => string.Create(CultureInfo.InvariantCulture, $"worktree-scan:{Scans}:{CacheHits}");

    internal IDisposable Activate()
    {
        lock (_gate)
        {
            if (_activated) throw new InvalidOperationException("A worktree scan cache can only be activated once.");
            _activated = _active = true;
        }
        var scope = new Activation(this, ActiveCache.Value);
        ActiveCache.Value = this;
        return scope;
    }

    // A null result delegates to the caller's original scan mode.
    internal WorktreeChangeSetScanner.SharedScan? Read(string root, Func<string, string?> readEnvironment,
        Func<string, Func<string, string?>, string?> resolveHeadTree, string site)
    {
        if (!_active) return null;
        if (WorktreeChangeSetScanner.IsDeclineForced || readEnvironment != EnvironmentReader ||
            ResolvePhysicalRoot(root) is not { } canonicalRoot)
        {
            Count(hit: false);
            return null;
        }

        Entry entry;
        lock (_gate)
        {
            if (!_active) return null;
            if (!_entries.TryGetValue(canonicalRoot, out entry!))
                _entries.Add(canonicalRoot, entry = new());
        }

        lock (entry)
        {
            if (!_active) return null;
            var running = hasRunningDispatch?.Invoke(canonicalRoot) ?? true;
            var before = ReadIndexIdentity(canonicalRoot);
            if (!running && entry.Reusable && entry.Identity == before && entry.Scan is { } cached)
                return Count(hit: true) ? cached : null;

            if (!Count(hit: false)) return null;
            WorktreeChangeSetScanner.SharedScan scan;
            var started = Stopwatch.GetTimestamp();
            try
            {
                scan = WorktreeChangeSetScanner.ReadSharedScan(canonicalRoot, readEnvironment, resolveHeadTree, site);
            }
            finally
            {
                Interlocked.Add(ref _scanWallTicks, Stopwatch.GetElapsedTime(started).Ticks);
            }
            var after = ReadIndexIdentity(canonicalRoot);
            entry.Reusable = after is not null && after == before;
            entry.Identity = after;
            entry.Scan = scan;
            return scan;
        }
    }

    private bool Count(bool hit)
    {
        lock (_gate)
        {
            if (!_active) return false;
            if (hit) Interlocked.Increment(ref _cacheHits);
            else Interlocked.Increment(ref _scans);
            return true;
        }
    }

    private IndexIdentity? ReadIndexIdentity(string root)
    {
        try
        {
            if (!GitRevisionReader.TryLocateRefStore(root, EnvironmentReader, out var git, out _)) return null;
            var path = Path.Combine(git, "index");
            return WorktreeChangeSetScanner.TryReadIndexStamp(path, out var stamp) ? new(path, stamp) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string? ResolvePhysicalRoot(string directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(directory) || directory != Path.GetFullPath(directory) ||
                directory.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            directory = Path.TrimEndingDirectorySeparator(directory);
            if (OperatingSystem.IsWindows()) return GitWindowsDirectoryPath.ResolvePhysicalPath(directory);
            if (!OperatingSystem.IsLinux()) return null;
            var resolved = RealPath(directory, IntPtr.Zero);
            if (resolved == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUTF8(resolved); }
            finally { Free(resolved); }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    private sealed record IndexIdentity(string Path, (bool Exists, long Length, long Seconds, uint Nanoseconds) Stamp);

    private sealed class Entry
    {
        internal IndexIdentity? Identity { get; set; }
        internal bool Reusable { get; set; }
        internal WorktreeChangeSetScanner.SharedScan? Scan { get; set; }
    }

    private sealed class Activation(WorktreeScanCache cache, WorktreeScanCache? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (cache._gate)
            {
                if (_disposed) return;
                _disposed = true;
                cache._active = false;
                cache._entries.Clear();
            }
            ActiveCache.Value = previous;
        }
    }
}
