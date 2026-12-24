using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis;
namespace Mcg.AgentOrchestrator.Infrastructure;

// Owns file-local extracts for a bounded set of worktrees, never resolved cross-file membership.
internal sealed partial class AcceptanceTestClassSourceCache
{
    // Retain enough active goal trees to avoid evicting each goal before the next conductor tick.
    internal const int MaxWorktrees = 16;
    private const int MaxRetainedValidatedWorktrees = 4 * MaxWorktrees;
    private static readonly AcceptanceTestClassSourceCache Shared = new();
    private static readonly AsyncLocal<AcceptanceTestClassSourceCache?> Scoped = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, WorktreeEntry> _worktrees = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _gates = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recency = new();
    private readonly Dictionary<string, WorktreeEntry> _retainedValidatedWorktrees = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _validatedRecency = new();
    private readonly Func<string, AcceptanceTestClassSourceExtractStore?> _resolveStore;
    private long _parsedFileCount;

    internal AcceptanceTestClassSourceCache() => _resolveStore = AcceptanceTestClassSourceExtractStore.Resolve;

    // A null directory disables persistence for isolated first-level cache tests.
    internal AcceptanceTestClassSourceCache(string? storeDirectory) => _resolveStore =
        _ => storeDirectory is null ? null : new AcceptanceTestClassSourceExtractStore(storeDirectory);

    internal static AcceptanceTestClassSourceCache Current => Scoped.Value ?? Shared;

    internal static IDisposable Use(AcceptanceTestClassSourceCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var previous = Scoped.Value;
        Scoped.Value = cache;
        return new Scope(() => Scoped.Value = previous);
    }

    internal long ParsedFileCount => Interlocked.Read(ref _parsedFileCount);

    internal IReadOnlyList<AcceptanceTestClassSourceScanner.FileExtract> Extract(
        string worktreePath, IReadOnlyList<string> paths,
        Func<string, AcceptanceTestClassSourceScanner.FileExtract>? extractFile = null,
        SelectionSourceTexts? sourceTexts = null,
        ImpactReplayTestSourceIndex.ParsedSources? parsedSources = null,
        Func<string, AcceptanceTestClassSourceScanner.FileExtract>? extractText = null) =>
        Extract(worktreePath, paths, extractFile, sourceTexts, parsedSources, extractText, requireSyntaxStatus: false);

    internal IReadOnlyList<AcceptanceTestClassSourceScanner.FileExtract> ExtractValidated(
        string worktreePath, IReadOnlyList<string> paths, SelectionSourceTexts? sourceTexts, bool retainValidatedExtracts)
    {
        if (retainValidatedExtracts) ArgumentNullException.ThrowIfNull(sourceTexts);
        return Extract(worktreePath, paths, extractFile: null, sourceTexts, parsedSources: null, extractText: null,
            requireSyntaxStatus: true, retainValidatedExtracts);
    }

    private IReadOnlyList<AcceptanceTestClassSourceScanner.FileExtract> Extract(
        string worktreePath, IReadOnlyList<string> paths,
        Func<string, AcceptanceTestClassSourceScanner.FileExtract>? extractFile,
        SelectionSourceTexts? sourceTexts, ImpactReplayTestSourceIndex.ParsedSources? parsedSources,
        Func<string, AcceptanceTestClassSourceScanner.FileExtract>? extractText, bool requireSyntaxStatus,
        bool retainValidatedExtracts = false)
    {
        var root = Path.GetFullPath(worktreePath);
        object gate;
        lock (_sync)
        {
            if (!_gates.TryGetValue(root, out gate!)) _gates[root] = gate = new object();
        }
        lock (gate)
        {
            // A path callback supplies extracts without the decoded text needed for a content key.
            // Validated source-text handoffs bypass disk extracts to preserve the selection read budget.
            var store = extractFile is not null || (requireSyntaxStatus && sourceTexts is not null)
                ? null
                : _resolveStore(root);
            WorktreeEntry? previous;
            WorktreeEntry? retainedValidated = null;
            lock (_sync)
            {
                _worktrees.TryGetValue(root, out previous);
                if (retainValidatedExtracts) _retainedValidatedWorktrees.TryGetValue(root, out retainedValidated);
            }
            var parsed = new CachedFile[paths.Count];
            var errors = new System.Runtime.ExceptionServices.ExceptionDispatchInfo?[paths.Count];
            // Cold scans dominate Developer preflight. Parse independent files concurrently,
            // but retain enumeration order for cross-file resolution and deterministic errors.
            Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
            {
                try
                {
                    parsed[index] = ReadFile(paths[index], previous, retainedValidated, store, extractFile, sourceTexts,
                        parsedSources, extractText, requireSyntaxStatus);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    errors[index] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                }
            });
            foreach (var error in errors) error?.Throw();
            var files = new Dictionary<string, CachedFile>(StringComparer.Ordinal);
            var extracts = new AcceptanceTestClassSourceScanner.FileExtract[paths.Count];
            for (var index = 0; index < paths.Count; index++)
            {
                var path = Path.GetFullPath(paths[index]);
                var cached = parsed[index];
                files.Add(path, cached);
                extracts[index] = cached.Extract;
            }

            lock (_sync)
            {
                // Publish exactly the enumerated paths, dropping removed files even on cache hits.
                // Forget or another root's eviction may have removed the entry during parsing.
                if (_worktrees.TryGetValue(root, out var published)) _recency.Remove(published.Recency);
                AccountFileReplacement(published?.Files, files);
                _worktrees[root] = new WorktreeEntry(files, _recency.AddLast(root));
                while (_worktrees.Count > MaxWorktrees)
                {
                    _gates.Remove(_recency.First!.Value);
                    _worktrees.Remove(_recency.First!.Value, out var expired);
                    AccountFileReplacement(expired!.Files, null);
                    _recency.RemoveFirst();
                }
                if (retainValidatedExtracts) RetainValidatedFiles(root, files);
            }

            // Publish the error status before refusing so an unchanged bad source stays a cache hit.
            if (requireSyntaxStatus)
            {
                for (var index = 0; index < paths.Count; index++)
                    if (parsed[index].HasSyntaxErrors == true)
                        throw new InvalidDataException($"Cannot parse test source '{paths[index]}'.");
            }
            return extracts;
        }
    }

    // Called under _sync. The ordinary worktree entry may be forgotten, evicted or replaced independently.
    private void RetainValidatedFiles(string root, Dictionary<string, CachedFile> files)
    {
        if (_retainedValidatedWorktrees.TryGetValue(root, out var published))
            _validatedRecency.Remove(published.Recency);
        AccountFileReplacement(published?.Files, files);
        _retainedValidatedWorktrees[root] = new WorktreeEntry(files, _validatedRecency.AddLast(root));
        if (_retainedValidatedWorktrees.Count > MaxRetainedValidatedWorktrees)
        {
            _retainedValidatedWorktrees.Remove(_validatedRecency.First!.Value, out var expired);
            AccountFileReplacement(expired!.Files, null);
            _validatedRecency.RemoveFirst();
        }
    }

    private CachedFile ReadFile(string inputPath, WorktreeEntry? previous, WorktreeEntry? retainedValidated,
        AcceptanceTestClassSourceExtractStore? store,
        Func<string, AcceptanceTestClassSourceScanner.FileExtract>? extractFile,
        SelectionSourceTexts? sourceTexts, ImpactReplayTestSourceIndex.ParsedSources? parsedSources,
        Func<string, AcceptanceTestClassSourceScanner.FileExtract>? extractText, bool requireSyntaxStatus)
    {
        var path = Path.GetFullPath(inputPath);
        // Stat before reading: never associate old contents with a later write's metadata.
        var info = new FileInfo(path);
        var length = info.Length;
        var lastWriteUtc = info.LastWriteTimeUtc;
        CachedFile? cached = null;
        previous?.Files.TryGetValue(path, out cached);
        if (cached is not null && cached.Length == length && cached.LastWriteUtc == lastWriteUtc &&
            (!requireSyntaxStatus || cached.HasSyntaxErrors.HasValue))
            return cached;

        // A 200-source fixture trace found that Roslyn parsing and file-local extraction on validated
        // misses dominated after Forget or a sibling scan, with 200 or 199 parses respectively.
        if (retainedValidated is not null && retainedValidated.Files.TryGetValue(path, out var retained) &&
            retained.Length == length && retained.LastWriteUtc == lastWriteUtc && retained.HasSyntaxErrors.HasValue &&
            sourceTexts!.CanUseFileStamp(path, length, lastWriteUtc))
            return retained;

        var parses = cached?.Parses ?? 0;
        bool? hasSyntaxErrors = null;
        AcceptanceTestClassSourceScanner.FileExtract extract;
        if (extractFile is not null)
            extract = AcceptanceSourceExtractIdentifiers.Canonicalize(extractFile(path));
        else
        {
            var text = sourceTexts is null ? SelectionFileReadProbe.ReadAllText(path)
                : sourceTexts.Read(path, out length, out lastWriteUtc);
            var hash = store is null ? null : AcceptanceTestClassSourceExtractStore.HashText(text);
            if (hash is not null && store!.TryRead(hash, requireSyntaxClean: requireSyntaxStatus, out extract))
                return new CachedFile(length, lastWriteUtc, AcceptanceSourceExtractIdentifiers.Canonicalize(extract),
                    parses, HasSyntaxErrors: requireSyntaxStatus ? false : null);
            // Hash and parse the same decoded string, even if the file changes during extraction.
            if (parsedSources is null && extractText is not null)
                extract = AcceptanceSourceExtractIdentifiers.Canonicalize(extractText(text));
            else
            {
                var syntax = parsedSources?.Parse(path, text, length, lastWriteUtc) ??
                    AcceptanceTestClassSourceScanner.ParseText(text, path).GetRoot();
                hasSyntaxErrors = syntax.ContainsDiagnostics &&
                    syntax.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
                extract = AcceptanceTestClassSourceScanner.ExtractRoot(syntax);
            }
            if (hash is not null)
            {
                if (requireSyntaxStatus && hasSyntaxErrors == false) store!.WriteSyntaxClean(hash, extract);
                else store!.Write(hash, extract);
            }
        }
        Interlocked.Increment(ref _parsedFileCount);
        return new CachedFile(length, lastWriteUtc, extract, parses + 1, hasSyntaxErrors);
    }

    internal void Forget(string worktreePath)
    {
        lock (_sync)
        {
            var root = Path.GetFullPath(worktreePath);
            _gates.Remove(root);
            if (_worktrees.Remove(root, out var entry))
            {
                _recency.Remove(entry.Recency);
                AccountFileReplacement(entry.Files, null);
            }
        }
    }

    internal int ParseCountForTests(string worktreePath, string path)
    {
        lock (_sync)
            return _worktrees.TryGetValue(Path.GetFullPath(worktreePath), out var entry) &&
                entry.Files.TryGetValue(Path.GetFullPath(path), out var file) ? file.Parses : 0;
    }

    internal IReadOnlyCollection<string> CachedPathsForTests(string worktreePath)
    {
        lock (_sync)
            return _worktrees.TryGetValue(Path.GetFullPath(worktreePath), out var entry)
                ? entry.Files.Keys.ToArray() : [];
    }

    internal AcceptanceTestClassSourceScanner.FileExtract ExtractForTests(string worktreePath, string path)
    {
        lock (_sync)
            return _worktrees[Path.GetFullPath(worktreePath)].Files[Path.GetFullPath(path)].Extract;
    }

    private sealed record CachedFile(long Length, DateTime LastWriteUtc,
        AcceptanceTestClassSourceScanner.FileExtract Extract, int Parses, bool? HasSyntaxErrors)
    {
        internal long EstimatedBytes { get; } = EstimateExtract(Extract);
    }
    private sealed record WorktreeEntry(Dictionary<string, CachedFile> Files, LinkedListNode<string> Recency);

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
        private Action? _restore = restore;
    }
}
