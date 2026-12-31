using System.Diagnostics.CodeAnalysis;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WorktreeIgnorePatternCache
{
    internal delegate bool Compiler(string line, bool ignoreCase,
        [NotNullWhen(true)] out WorktreeIgnorePatternMatcher? matcher, [NotNullWhen(false)] out string? reason);

    private readonly object gate = new();
    private readonly Dictionary<(string Line, bool IgnoreCase), Entry> entries = new();
    private readonly int capacity;
    private readonly Compiler compile;

    internal WorktreeIgnorePatternCache(int capacity, Compiler? compiler = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        this.capacity = capacity;
        compile = compiler ?? WorktreeIgnorePatternMatcher.CompileUncached;
    }

    internal int Count
    {
        get { lock (gate) return entries.Count; }
    }

    internal bool TryCompile(string line, bool ignoreCase,
        [NotNullWhen(true)] out WorktreeIgnorePatternMatcher? matcher, [NotNullWhen(false)] out string? reason)
    {
        var key = (line, ignoreCase);
        lock (gate)
        {
            if (entries.TryGetValue(key, out var entry))
            {
                matcher = entry.Matcher;
                reason = entry.Reason;
                return matcher is not null;
            }

            if (entries.Count < capacity)
            {
                var success = compile(line, ignoreCase, out matcher, out reason);
                entries.Add(key, new Entry(matcher, reason));
                return success;
            }
        }

        // Once full, the cache never evicts, so overflow misses can compile independently.
        return compile(line, ignoreCase, out matcher, out reason);
    }

    private readonly record struct Entry(WorktreeIgnorePatternMatcher? Matcher, string? Reason);
}
