using ReverseDependencyIndex = Mcg.AgentOrchestrator.Core.ReverseDependencyTestImpactReader.ReverseDependencyIndex;

namespace Mcg.AgentOrchestrator.Core;

internal sealed class ReverseDependencyIndexCache
{
    private const int MaximumRetainedSnapshots = 4;
    internal static ReverseDependencyIndexCache Default { get; } = new(IdentifierStringPool.Process);

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CachedIndex>> _byFingerprint = new(StringComparer.Ordinal);
    private readonly LinkedList<CachedIndex> _recency = new();
    private readonly IdentifierStringPool? _sharedPool;
    private IdentifierStringPool _pool;
    private ReverseDependencyIndexEntries _entries;
    private long _indexBytes;

    internal ReverseDependencyIndexCache(IdentifierStringPool? pool = null)
    {
        _sharedPool = pool;
        _pool = pool ?? new();
        _entries = new(_pool);
    }

    internal IdentifierStringPool Pool
    {
        get
        {
            lock (_gate)
            {
                return _pool;
            }
        }
    }

    internal bool TryGet(string fingerprint, out ReverseDependencyIndex index, out int retainedSnapshotCount)
    {
        lock (_gate)
        {
            if (!_byFingerprint.TryGetValue(fingerprint, out var node))
            {
                index = null!;
                retainedSnapshotCount = _byFingerprint.Count;
                return false;
            }

            _recency.Remove(node);
            _recency.AddFirst(node);
            index = node.Value.Index;
            retainedSnapshotCount = _byFingerprint.Count;
            return true;
        }
    }

    internal BuildLease BeginBuild(string root,
        IEnumerable<(string Path, bool IsTarget, string Hash, string Source)> sources, int count)
    {
        lock (_gate)
        {
            var files = new BuildFile[count];
            var next = 0;
            foreach (var (path, isTarget, hash, source) in sources)
            {
                var entry = _entries.Acquire(root, path, isTarget, hash, source, out var needsScan);
                files[next++] = new(entry, needsScan);
            }
            return new BuildLease(_gate, _entries, files);
        }
    }

    internal int Retain(string fingerprint, ReverseDependencyIndex index, BuildLease build)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(build.Owner, _entries)) return _byFingerprint.Count;
            if (_byFingerprint.TryGetValue(fingerprint, out var existing))
            {
                _recency.Remove(existing);
                _recency.AddFirst(existing);
                return _byFingerprint.Count;
            }

            var indexBytes = 256 + SourceCacheSizeEstimate.StringBytes(fingerprint) +
                index.Files.Count * 48L + index.KnownMembersByType.Sum(pair => 96 + 24L * pair.Value.Count);
            foreach (var file in build.Files) _entries.Retain(file.Entry);
            _indexBytes += indexBytes;
            var node = _recency.AddFirst(new CachedIndex(fingerprint, index, build.Files, indexBytes));
            _byFingerprint.Add(fingerprint, node);
            while (_byFingerprint.Count > MaximumRetainedSnapshots)
            {
                var expired = _recency.Last!;
                _recency.RemoveLast();
                _byFingerprint.Remove(expired.Value.Fingerprint);
                _indexBytes -= expired.Value.EstimatedBytes;
                foreach (var file in expired.Value.Files) _entries.ReleaseSnapshot(file.Entry);
            }

            return _byFingerprint.Count;
        }
    }

    internal SourceCacheSizeEstimate MeasureSize()
    {
        lock (_gate) return new(_entries.RetainedCount, _indexBytes + _entries.EstimatedRetainedBytes);
    }

    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _byFingerprint.Count;
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _byFingerprint.Clear();
            _recency.Clear();
            _pool = _sharedPool ?? new();
            _entries = new(_pool);
            _indexBytes = 0;
        }
    }

    internal readonly record struct BuildFile(ReverseDependencyIndexEntries.Entry Entry, bool NeedsScan);

    internal sealed class BuildLease(object gate, ReverseDependencyIndexEntries owner, BuildFile[] files) : IDisposable
    {
        private bool _disposed;
        internal ReverseDependencyIndexEntries Owner { get; } = owner;
        internal BuildFile[] Files { get; } = files;

        public void Dispose()
        {
            lock (gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var file in Files) Owner.ReleaseBuild(file.Entry);
            }
        }
    }

    private sealed record CachedIndex(string Fingerprint, ReverseDependencyIndex Index, BuildFile[] Files, long EstimatedBytes);
}
