using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Header inputs outlive the store readers. Cached rows are used only for header counts.
internal sealed class OwnerConsoleCollapsedSectionCache
{
    private readonly Dictionary<string, (ImmutableArray<OwnerConsoleBoardRow> Rows, DateTimeOffset? Landed)> _sections =
        new(StringComparer.OrdinalIgnoreCase);

    internal (ImmutableArray<OwnerConsoleBoardRow> Rows, DateTimeOffset? Landed) Get(string name) =>
        _sections.GetValueOrDefault(name, ([], null));

    internal void Remember(string name, ImmutableArray<OwnerConsoleBoardRow> rows, DateTimeOffset? landed) =>
        _sections[name] = (rows, landed);

    internal void Clear() => _sections.Clear();
}
