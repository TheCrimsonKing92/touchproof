using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ReverseDependencyEvidenceAttemptReceiptMemo
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static ReverseDependencyEvidenceAttemptReceiptMemo Shared { get; } = new();

    private readonly object sync = new();
    private readonly Dictionary<string, Window> windows = new(Paths);
    private readonly Func<string, (string[] Receipts, string[] Children)> list;

    private sealed record Window(Dictionary<string, Entry> Receipts, Dictionary<string, Listing> Directories);
    private sealed record Listing(DateTime Write, DateTime ScanStart, string[] Receipts, string[] Children);

    internal ReverseDependencyEvidenceAttemptReceiptMemo(
        Func<string, (string[] Receipts, string[] Children)>? list = null)
    {
        this.list = list ?? ListDirectory;
    }

    internal static (string[] Receipts, string[] Children) ListDirectory(string directory) =>
        (Directory.GetFiles(directory, AttemptReceiptEnumerator.SearchPattern, SearchOption.TopDirectoryOnly),
         Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly));

    private sealed record Entry(DateTime AttemptWrite, ConductorParallelAcceptanceAttempt Metadata,
        DateTime? ResultWrite = null, ConductorParallelAcceptanceRunArtifact? Result = null);

    internal IReadOnlyList<ReverseDependencyEvidenceCostInputs.Attempt> ReadWindow(
        string root, DateTimeOffset bound, Func<ConductorParallelAcceptanceAttempt, bool> qualifies)
    {
        root = Path.GetFullPath(root);
        lock (sync)
        {
            windows.TryGetValue(root, out var previous);
            var next = new Window(new(Paths), new(Paths));
            var attempts = new List<ReverseDependencyEvidenceCostInputs.Attempt>();
            foreach (var path in ReceiptPaths(root, previous, next))
            {
                var write = File.GetLastWriteTimeUtc(path);
                if (write < bound.UtcDateTime) continue;
                var entry = previous is not null && previous.Receipts.TryGetValue(path, out var cached) && cached.AttemptWrite == write
                    ? cached
                    : new Entry(write, Parse<ConductorParallelAcceptanceAttempt>(path, "attempt"));
                if (entry.Metadata.CompletedAt is null) continue;

                if (qualifies(entry.Metadata))
                {
                    var resultPath = path[..^".attempt.json".Length] + ".result.json";
                    entry = ReadResult(entry, resultPath);
                    // Older completed attempts without attribution still belong to the denominator.
                    attempts.Add(new(entry.Metadata, entry.Result));
                    if (ResultWrite(resultPath) != entry.ResultWrite) continue;
                }
                if (File.GetLastWriteTimeUtc(path) == write)
                    next.Receipts[path] = entry;
            }
            // Publish only a complete scan. A failed enumeration cannot establish absence.
            windows[root] = next;
            return attempts;
        }
    }

    private IEnumerable<string> ReceiptPaths(string root, Window? previous, Window next)
    {
        var scanStart = DateTime.UtcNow;
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var directory))
        {
            Listing listing;
            try
            {
                var write = Directory.GetLastWriteTimeUtc(directory);
                // A racing write can share the timestamp observed before the original listing.
                if (previous is not null && previous.Directories.TryGetValue(directory, out var cached)
                    && cached.Write == write && write < cached.ScanStart.AddSeconds(-2))
                {
                    listing = cached;
                }
                else
                {
                    var (receipts, children) = list(directory);
                    listing = new Listing(write, scanStart, receipts, children);
                }
            }
            catch (DirectoryNotFoundException) when (directory != root)
            {
                continue;
            }

            next.Directories[directory] = listing;
            foreach (var child in listing.Children)
                pending.Enqueue(child);
            foreach (var path in listing.Receipts)
                yield return path;
        }
    }

    private static Entry ReadResult(Entry entry, string path)
    {
        var write = ResultWrite(path);
        if (entry.ResultWrite == write) return entry;
        var result = write.HasValue ? Parse<ConductorParallelAcceptanceRunArtifact>(path, "result") : null;
        return entry with { ResultWrite = write, Result = result };
    }

    private static DateTime? ResultWrite(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    private static T Parse<T>(string path, string kind) where T : class =>
        JsonSerializer.Deserialize<T>(SelectionFileReadProbe.ReadAllText(path), Json)
            ?? throw new InvalidDataException($"Null {kind} receipt: {path}");
}
