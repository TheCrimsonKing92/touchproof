using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Owned by one console view; project identities survive refreshes and scope changes in that session.
internal sealed class OwnerConsoleBoardCollapse
{
    internal const string KeyHint = "c collapse";
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);

    internal static bool Enabled(OwnerConsoleViewModel? model) =>
        model?.BoardScope is { ProjectCount: > 1, Sections: not null };

    internal void Toggle(string project)
    {
        lock (_collapsed)
        {
            if (!_collapsed.Add(project)) _collapsed.Remove(project);
        }
    }

    internal IReadOnlySet<string> Snapshot()
    {
        lock (_collapsed) return new HashSet<string>(_collapsed, _collapsed.Comparer);
    }

    internal OwnerConsoleViewModel Apply(OwnerConsoleViewModel arranged)
    {
        if (!Enabled(arranged)) return arranged;
        var collapsed = Snapshot();
        var displayed = OwnerConsoleBoardSection.DisplayedRowCount(arranged.Board, true);
        var projects = arranged.Board.Take(displayed).Where(row => row.IsDiagnostic && collapsed.Contains(row.Project))
            .Select(row => row.Project).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return arranged with { Board = arranged.Board
            .Where(row => !projects.Contains(row.Project) || row.IsDiagnostic)
            .Select(row => row.IsDiagnostic && row.Collapsed != projects.Contains(row.Project)
                ? row with { Collapsed = !row.Collapsed } : row)
            .ToImmutableArray() };
    }
}
