using System.Collections.Concurrent;

namespace Mcg.AgentOrchestrator.Core;

internal sealed class IdentifierStringPool
{
    private readonly ConcurrentDictionary<string, string> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    internal IdentifierStringPool()
    {
        _lookup = _entries.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    internal string GetOrAdd(ReadOnlySpan<char> text)
    {
        if (_lookup.TryGetValue(text, out var existing))
            return existing;

        var identifier = new string(text);
        return _entries.GetOrAdd(identifier, identifier);
    }
}
