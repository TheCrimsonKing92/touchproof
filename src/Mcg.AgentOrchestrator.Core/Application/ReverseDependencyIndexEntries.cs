using IndexedSourceFile = Mcg.AgentOrchestrator.Core.ReverseDependencyTestImpactReader.IndexedSourceFile;

namespace Mcg.AgentOrchestrator.Core;

// The cache gate protects ownership changes. Lazy evaluation shares parse work across
// concurrent misses and runs outside that gate. A build lease pins its inputs until
// publication (or failure), including when another snapshot is evicted mid-build.
internal sealed class ReverseDependencyIndexEntries(IdentifierStringPool pool)
{
    private readonly Dictionary<FileKey, Entry> _files = new(new FileKeyComparer());
    private readonly Dictionary<string, SymbolEntry> _symbols = new(StringComparer.Ordinal);
    internal int RetainedCount { get; private set; }
    internal long EstimatedRetainedBytes { get; private set; }

    internal Entry Acquire(string root, string path, bool isTarget, string hash, string source, out bool needsScan)
    {
        needsScan = false;
        var key = new FileKey(root, path, isTarget, hash);
        if (!_files.TryGetValue(key, out var entry))
        {
            if (!_symbols.TryGetValue(hash, out var symbols))
            {
                symbols = new SymbolEntry(hash, source, pool);
                _symbols.Add(hash, symbols);
                needsScan = true;
            }
            symbols.FileCount++;
            entry = new Entry(key with { Hash = symbols.Hash }, symbols);
            _files.Add(entry.Key, entry);
        }
        entry.Builds++;
        return entry;
    }

    internal void ReleaseBuild(Entry entry)
    {
        entry.Builds--;
        DropUnused(entry);
    }

    internal void Retain(Entry entry)
    {
        if (entry.Snapshots++ != 0) return;
        RetainedCount++;
        EstimatedRetainedBytes += entry.EstimatedBytes;
        if (entry.Symbols.RetainedFiles++ == 0)
            EstimatedRetainedBytes += entry.Symbols.EstimatedBytes;
    }

    internal void ReleaseSnapshot(Entry entry)
    {
        if (--entry.Snapshots != 0) return;
        RetainedCount--;
        EstimatedRetainedBytes -= entry.EstimatedBytes;
        if (--entry.Symbols.RetainedFiles == 0)
            EstimatedRetainedBytes -= entry.Symbols.EstimatedBytes;
        DropUnused(entry);
    }

    private void DropUnused(Entry entry)
    {
        if (entry.Builds != 0 || entry.Snapshots != 0) return;
        _files.Remove(entry.Key);
        if (--entry.Symbols.FileCount == 0) _symbols.Remove(entry.Key.Hash);
    }

    // Root and absolute path together identify the repository and its relative path.
    // Test-project ownership is the only contextual value stored on the file record.
    internal readonly record struct FileKey(string Root, string Path, bool IsTarget, string Hash);

    private sealed class FileKeyComparer : IEqualityComparer<FileKey>
    {
        public bool Equals(FileKey x, FileKey y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Root, y.Root) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Path, y.Path) &&
            x.IsTarget == y.IsTarget && x.Hash == y.Hash;

        public int GetHashCode(FileKey key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Root),
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.Path), key.IsTarget, key.Hash);
    }

    internal sealed class Entry(FileKey key, SymbolEntry symbols)
    {
        private readonly Lazy<IndexedSourceFile?> _file = new(() => symbols.Parsed.Value is { } parsed
            ? new IndexedSourceFile(key.Path, key.IsTarget, parsed.Symbols)
            : null);
        internal FileKey Key { get; } = key;
        internal SymbolEntry Symbols { get; } = symbols;
        internal IndexedSourceFile? File => _file.Value;
        internal long EstimatedBytes => 168 + SourceCacheSizeEstimate.StringBytes(Key.Path);
        internal int Builds { get; set; }
        internal int Snapshots { get; set; }
    }

    internal sealed class SymbolEntry(string hash, string source, IdentifierStringPool pool)
    {
        internal string Hash { get; } = hash;
        internal Lazy<ParsedSymbols?> Parsed { get; } = new(() =>
            CSharpTestClassScanner.TryReadSourceSymbols(source, pool, out var symbols)
                ? new ParsedSymbols(symbols, EstimateSymbols(symbols))
                : null);
        internal long EstimatedBytes => 144 + SourceCacheSizeEstimate.StringBytes(Hash) + Parsed.Value!.EstimatedBytes;
        internal int FileCount { get; set; }
        internal int RetainedFiles { get; set; }
    }

    internal sealed record ParsedSymbols(CSharpTestClassScanner.SourceSymbols Symbols, long EstimatedBytes);

    private static long EstimateSymbols(CSharpTestClassScanner.SourceSymbols symbols) =>
        112 + 8L * (symbols.DeclaredTypes.Count + symbols.TestClassNames.Count) +
        symbols.DeclaredTypes.Sum(EstimateType);

    private static long EstimateType(CSharpTestClassScanner.SourceTypeDeclaration type) =>
        160 + 8L * (type.Members.Count + type.NestedTypes.Count) +
        EstimateSet(type.ReferencedIdentifiers) + EstimateSet(type.UnattributedIdentifiers) +
        EstimateSet(type.UnattributedLines) +
        type.Members.Sum(member => 48 + EstimateSet(member.ReferencedIdentifiers)) +
        type.NestedTypes.Sum(EstimateType);

    private static long EstimateSet<T>(IReadOnlySet<T>? set) =>
        (set as CompactIdentifierSet<T>)?.EstimatedBytes ?? 0;
}
