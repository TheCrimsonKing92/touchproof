using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static partial class FocusedEvidenceParsedRootCache
{
    internal sealed class Store
    {
        private readonly int _capacity;
        private readonly long _sourceByteBudget;
        private readonly long _retainedByteBudget;
        private readonly Func<string, Stream> _openRead;
        private readonly object _sync = new();
        private readonly Dictionary<string, LinkedListNode<PathEntry>> _paths = new(PathComparer);
        private readonly LinkedList<PathEntry> _pathRecency = new();
        private readonly Dictionary<string, LinkedListNode<ContentEntry>> _contents = new(StringComparer.Ordinal);
        private readonly LinkedList<ContentEntry> _contentRecency = new();
        private long _contentVersion;
        private long _residentSourceBytes;
        private long _estimatedRetainedBytes;
        private readonly Dictionary<string, Dictionary<Fingerprint, Lazy<ParsedFile>>> _loads = new(PathComparer);
        private readonly Dictionary<string, PendingContent> _contentLoads = new(StringComparer.Ordinal);
        // A caller may hold only ParsedFile.Root. Keep its wrapper available for as long as that root is live.
        private readonly ConditionalWeakTable<CompilationUnitSyntax, ParsedFile> _wrappers = new();

        internal Store(int capacity, Func<string, Stream>? openRead = null)
            : this(capacity, FocusedEvidenceParsedRootCache.SourceByteBudget, openRead)
        {
        }

        internal Store(int capacity, long sourceByteBudget, Func<string, Stream>? openRead = null)
            : this(capacity, sourceByteBudget, FocusedEvidenceParsedRootCache.RetainedByteBudget, openRead)
        {
        }

        internal Store(int capacity, long sourceByteBudget, long retainedByteBudget, Func<string, Stream>? openRead = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceByteBudget);
            ArgumentOutOfRangeException.ThrowIfNegative(retainedByteBudget);
            _capacity = capacity;
            _sourceByteBudget = sourceByteBudget;
            _retainedByteBudget = retainedByteBudget;
            _openRead = openRead ?? File.OpenRead;
        }

        internal long SourceByteBudget => _sourceByteBudget;
        internal long RetainedByteBudget => _retainedByteBudget;
        internal long EstimatedRetainedBytes => MeasureSize().EstimatedBytes;

        internal SourceCacheSizeEstimate MeasureSize()
        {
            lock (_sync) return new(_contents.Count, _estimatedRetainedBytes);
        }

        internal int Count
        {
            get { lock (_sync) return _contents.Count; }
        }

        internal long ResidentSourceBytes
        {
            get { lock (_sync) return _residentSourceBytes; }
        }

        internal bool HasPathUnder(string directory)
        {
            var prefix = DirectoryPrefix(directory);
            lock (_sync) return _paths.Keys.Any(path => IsUnderPrefix(path, prefix));
        }

        internal ParsedFile Get(string path, Func<string, CompilationUnitSyntax> loadRoot) =>
            Get(path, (sourcePath, _) => loadRoot(sourcePath));

        internal ParsedFile Get(string path, Func<string, byte[], CompilationUnitSyntax> parse, Action? onParse = null)
        {
            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return LoadUncached(path, parse, onParse);
            }

            if (ContentKeyedRoot.Contains(fullPath))
                return LoadContent(path, fullPath, null, parse, onParse);

            if (!TryFingerprint(fullPath, out var fingerprint))
            {
                lock (_sync) RemovePath(fullPath);
                // Let the reader determine the exception when metadata is unavailable.
                return LoadUncached(path, parse, onParse);
            }

            Lazy<ParsedFile> pending;
            lock (_sync)
            {
                if (_paths.TryGetValue(fullPath, out var resident))
                {
                    var metadata = resident.Value;
                    if (metadata.Fingerprint == fingerprint && FindContent(metadata.Hash) is { } content)
                    {
                        _pathRecency.Remove(resident);
                        _pathRecency.AddFirst(resident);
                        return GetWrapper(metadata, content, path);
                    }
                    RemovePath(fullPath);
                }

                if (!_loads.TryGetValue(fullPath, out var versions))
                    _loads.Add(fullPath, versions = new());
                if (!versions.TryGetValue(fingerprint, out pending!))
                {
                    pending = new(() => Load(path, fullPath, fingerprint, parse, onParse),
                        LazyThreadSafetyMode.ExecutionAndPublication);
                    versions.Add(fingerprint, pending);
                }
            }

            return Relabel(pending.Value, path);
        }

        private ParsedFile Load(string path, string fullPath, Fingerprint fingerprint,
            Func<string, byte[], CompilationUnitSyntax> parse, Action? onParse)
        {
            try
            {
                return LoadContent(path, fullPath, fingerprint, parse, onParse);
            }
            finally
            {
                // Lazy preserves the original exception; drop the in-flight load so later calls can retry.
                lock (_sync)
                {
                    var versions = _loads[fullPath];
                    versions.Remove(fingerprint);
                    if (versions.Count == 0) _loads.Remove(fullPath);
                }
            }
        }

        private ParsedFile LoadContent(string path, string fullPath, Fingerprint? fingerprint,
            Func<string, byte[], CompilationUnitSyntax> parse, Action? onParse)
        {
            var bytes = ReadSourceBytes(path);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            PendingContent? pending = null;
            var ownsParse = false;
            ParsedContent? content;
            lock (_sync)
            {
                content = FindContent(hash)?.Content;
                if (content is null)
                {
                    if (!_contentLoads.TryGetValue(hash, out pending))
                    {
                        pending = new(() =>
                        {
                            var tree = parse(path, bytes).SyntaxTree;
                            // Traverse a path-specific root so the retained pathless root keeps
                            // the shared green tree without the materialized red descendants.
                            var file = Create(tree.WithFilePath(path).GetCompilationUnitRoot());
                            var pathlessRoot = tree.WithFilePath(string.Empty).GetCompilationUnitRoot();
                            return new ParsedContent(file with { Root = pathlessRoot }, EstimateRetainedBytes(file));
                        });
                        _contentLoads.Add(hash, pending);
                        ownsParse = true;
                    }
                    pending.Users++;
                }
            }

            try
            {
                content ??= pending!.Content.Value;
                // Other paths can use the completed parse while this path's notification runs.
                if (ownsParse) onParse?.Invoke();
                if (bytes.LongLength > _sourceByteBudget || content.EstimatedBytes > _retainedByteBudget ||
                    (fingerprint is { } before && (!TryFingerprint(fullPath, out var after) || after != before)))
                    return Relabel(content.File, path);

                lock (_sync)
                {
                    var entry = RememberContent(hash, content, bytes.LongLength);
                    if (fingerprint is not { } metadataFingerprint) return Relabel(entry.Content.File, path);

                    RemovePath(fullPath);
                    var metadata = new PathEntry(fullPath, metadataFingerprint, hash);
                    _paths.Add(fullPath, _pathRecency.AddFirst(metadata));
                    if (_paths.Count > _capacity) RemovePath(_pathRecency.Last!.Value.Path);
                    return GetWrapper(metadata, entry, path);
                }
            }
            finally
            {
                if (pending is not null)
                {
                    lock (_sync)
                    {
                        if (--pending.Users == 0) _contentLoads.Remove(hash);
                    }
                }
            }
        }

        private ContentEntry? FindContent(string hash)
        {
            if (!_contents.TryGetValue(hash, out var resident)) return null;
            _contentRecency.Remove(resident);
            _contentRecency.AddFirst(resident);
            return resident.Value;
        }

        private ContentEntry RememberContent(string hash, ParsedContent content, long sourceBytes)
        {
            if (FindContent(hash) is { } resident) return resident;
            while (_contents.Count >= _capacity || _residentSourceBytes > _sourceByteBudget - sourceBytes ||
                _estimatedRetainedBytes > _retainedByteBudget - content.EstimatedBytes)
            {
                var oldest = _contentRecency.Last!.Value;
                _contents.Remove(oldest.Hash);
                _contentRecency.RemoveLast();
                _residentSourceBytes -= oldest.SourceBytes;
                _estimatedRetainedBytes -= oldest.Content.EstimatedBytes;
            }

            var entry = new ContentEntry(hash, content, ++_contentVersion, sourceBytes);
            _contents.Add(hash, _contentRecency.AddFirst(entry));
            _residentSourceBytes += sourceBytes;
            _estimatedRetainedBytes += content.EstimatedBytes;
            return entry;
        }

        private void RemovePath(string fullPath)
        {
            if (_paths.Remove(fullPath, out var resident)) _pathRecency.Remove(resident);
        }

        private ParsedFile GetWrapper(PathEntry metadata, ContentEntry content, string path)
        {
            if (metadata.ContentVersion == content.Version &&
                metadata.Root is not null && metadata.Root.TryGetTarget(out var root) &&
                root.SyntaxTree.FilePath == path && _wrappers.TryGetValue(root, out var wrapper))
                return wrapper;

            var file = Relabel(content.Content.File, path);
            metadata.ContentVersion = content.Version;
            metadata.Root = new(file.Root);
            _wrappers.Add(file.Root, file);
            return file;
        }

        private ParsedFile LoadUncached(string path, Func<string, byte[], CompilationUnitSyntax> parse,
            Action? onParse)
        {
            var content = Parse(path, ReadSourceBytes(path), parse);
            onParse?.Invoke();
            return Relabel(content, path);
        }

        private byte[] ReadSourceBytes(string path)
        {
            using var source = _openRead(path);
            using var bytes = new MemoryStream();
            // A file can shrink during the read. Parse whatever was available through EOF.
            source.CopyTo(bytes);
            return bytes.ToArray();
        }

        private static ParsedFile Parse(string path, byte[] bytes, Func<string, byte[], CompilationUnitSyntax> parse)
        {
            var root = parse(path, bytes);
            if (root.SyntaxTree.FilePath.Length != 0)
                root = root.SyntaxTree.WithFilePath(string.Empty).GetCompilationUnitRoot();
            return Create(root);
        }

        private static ParsedFile Relabel(ParsedFile file, string path) =>
            file.Root.SyntaxTree.FilePath == path
                ? file
                : new(file.Root.SyntaxTree.WithFilePath(path).GetCompilationUnitRoot(), file.Names);

        private sealed record PathEntry(string Path, Fingerprint Fingerprint, string Hash)
        {
            internal long ContentVersion { get; set; }
            internal WeakReference<CompilationUnitSyntax>? Root { get; set; }
        }

        private sealed record ParsedContent(ParsedFile File, long EstimatedBytes);
        private sealed record ContentEntry(string Hash, ParsedContent Content, long Version, long SourceBytes);

        private sealed class PendingContent(Func<ParsedContent> parse)
        {
            internal Lazy<ParsedContent> Content { get; } = new(parse, LazyThreadSafetyMode.ExecutionAndPublication);
            internal int Users { get; set; }
        }
    }
}
