using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed partial class AcceptanceTestClassSourceCache
{
    private readonly Dictionary<CachedFile, int> _fileReferences = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Dictionary<string, CachedFile>, int> _fileMapReferences = new(ReferenceEqualityComparer.Instance);
    private long _estimatedRetainedBytes;

    internal SourceCacheSizeEstimate MeasureSize()
    {
        lock (_sync) return new(_fileReferences.Count, _estimatedRetainedBytes);
    }

    // Called under _sync. A validated record can occur in both worktree maps.
    private void AccountFileReplacement(Dictionary<string, CachedFile>? previous, Dictionary<string, CachedFile>? next)
    {
        if (ReferenceEquals(previous, next)) return;
        if (next is not null)
        {
            var references = _fileMapReferences.GetValueOrDefault(next);
            _fileMapReferences[next] = references + 1;
            if (references > 0) next = null;
        }
        if (previous is not null)
        {
            var references = _fileMapReferences[previous] - 1;
            if (references == 0) _fileMapReferences.Remove(previous);
            else
            {
                _fileMapReferences[previous] = references;
                previous = null;
            }
        }

        if (next is not null)
        {
            foreach (var (path, file) in next)
            {
                if (ReferenceEquals(previous?.GetValueOrDefault(path), file)) continue;
                var references = _fileReferences.GetValueOrDefault(file);
                _fileReferences[file] = references + 1;
                _estimatedRetainedBytes += 48;
                if (references == 0) _estimatedRetainedBytes += file.EstimatedBytes + SourceCacheSizeEstimate.StringBytes(path);
            }
        }
        if (previous is not null)
        {
            foreach (var (path, file) in previous)
            {
                if (ReferenceEquals(next?.GetValueOrDefault(path), file)) continue;
                var references = _fileReferences[file] - 1;
                _estimatedRetainedBytes -= 48;
                if (references == 0)
                {
                    _fileReferences.Remove(file);
                    _estimatedRetainedBytes -= file.EstimatedBytes + SourceCacheSizeEstimate.StringBytes(path);
                }
                else _fileReferences[file] = references;
            }
        }
    }

    private static long EstimateExtract(FileExtract extract)
    {
        var bytes = 160 + extract.Constants.Sum(item => 40 + SourceCacheSizeEstimate.StringBytes(item.Value)) +
            extract.Classes.Sum(item => 104 + EstimateExpression(item.Collection) +
                item.Traits.Sum(trait => 40 + EstimateExpression(trait.Key) + EstimateExpression(trait.Value) +
                    (trait.Method is null ? 0 : SourceCacheSizeEstimate.StringBytes(trait.Method))));
        if (extract.Ancestry is { } ancestry)
        {
            bytes += 80 + 40L * ancestry.GlobalUsings.Count + ancestry.Classes.Sum(item =>
                112L + 8L * item.Attributes.Count + item.Scopes.Sum(scope => 64L + 40L * scope.Usings.Count));
        }
        return bytes;
    }

    private static long EstimateExpression(CollectionExpression expression) => 40 +
        (expression.Kind == CollectionExpressionKind.Literal ? SourceCacheSizeEstimate.StringBytes(expression.Value) : 0);
}
