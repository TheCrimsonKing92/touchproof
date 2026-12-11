using System.Collections.Concurrent;

namespace Mcg.AgentOrchestrator.Core;

internal sealed class IdentifierStringPool
{
    internal static IdentifierStringPool Process { get; } = new();

    private readonly ConcurrentDictionary<string, string> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private long _estimatedBytes;

    internal IdentifierStringPool()
    {
        _lookup = _entries.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    internal string GetOrAdd(ReadOnlySpan<char> text)
    {
        if (_lookup.TryGetValue(text, out var existing))
            return existing;

        return GetOrAdd(new string(text));
    }

    internal string GetOrAdd(string identifier)
    {
        if (_entries.TryGetValue(identifier, out var existing))
            return existing;
        if (!_entries.TryAdd(identifier, identifier))
            return _entries[identifier];

        Interlocked.Add(ref _estimatedBytes, 48 + SourceCacheSizeEstimate.StringBytes(identifier));
        return identifier;
    }

    internal SourceCacheSizeEstimate MeasureSize() => new(_entries.Count, Interlocked.Read(ref _estimatedBytes));
}
