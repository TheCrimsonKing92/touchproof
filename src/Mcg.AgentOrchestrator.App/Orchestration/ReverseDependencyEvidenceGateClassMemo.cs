using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ReverseDependencyEvidenceGateClassMemo
{
    internal static ReverseDependencyEvidenceGateClassMemo Shared { get; } = new();

    private readonly Func<string, IReadOnlyList<string>, string?, SelectionSourceTexts?, IReadOnlyList<string>> reader;
    private readonly ConcurrentDictionary<Key, Entry> entries = new();

    internal ReverseDependencyEvidenceGateClassMemo(
        Func<string, IReadOnlyList<string>, string?, SelectionSourceTexts?, IReadOnlyList<string>>? read = null)
    {
        reader = read ?? ReverseDependencyEvidenceGateClasses.Read;
    }

    internal IReadOnlyList<string> Read(string worktree, IReadOnlyList<string> changedFiles,
        string? projectHomeDirectory, string? candidateSha, SelectionSourceTexts? sourceTexts = null)
    {
        if (string.IsNullOrWhiteSpace(candidateSha))
            return reader(worktree, changedFiles, projectHomeDirectory, sourceTexts);

        var files = changedFiles.ToArray();
        var membership = files.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var home = string.IsNullOrWhiteSpace(projectHomeDirectory) ? null : DirectoryKey(projectHomeDirectory);
        var key = new Key(DirectoryKey(worktree), home,
            candidateSha, System.Text.Json.JsonSerializer.Serialize(membership));
        var entry = entries.GetOrAdd(key, static _ => new Entry());
        lock (entry)
        {
            // Publish only a complete snapshot. A failed scan leaves the next caller free to retry.
            return entry.Classes ??= Array.AsReadOnly(reader(worktree, files, projectHomeDirectory, sourceTexts).ToArray());
        }
    }

    private static string DirectoryKey(string directory)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
    }

    private sealed record Key(string Root, string? Home, string Candidate, string Files);

    private sealed class Entry
    {
        internal IReadOnlyList<string>? Classes { get; set; }
    }
}
