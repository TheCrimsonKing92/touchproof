using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class DriverUsageReportReader
{
    internal static DriverUsageReport Read(OrchestratorWorkspace workspace, string context, DriverUsageInterval window)
    {
        var store = SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath);
        var associations = store.ListAssociations();
        var selected = associations.Where(pair => pair.Value.Context == context && pair.Value.Interval.Overlaps(window))
            .OrderBy(pair => pair.Value.Interval.From).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var workers = DriverUsageIntentHandler.FindWorkers(workspace.SqliteStatePath, selected.Select(pair => pair.Value.SourceSessionId).ToArray());
        var sessions = new List<DriverSessionUsage>();
        foreach (var (id, association) in selected)
        {
            var collection = store.ReadCollection(id);
            string? exclusion = null;
            if (workers.Contains(association.SourceSessionId)) exclusion = "source session belongs to a recorded worker dispatch";
            else if (associations.Any(other => other.Key != id && association.HasSameSource(other.Value) &&
                DriverUsageInterval.Intersect(association.Interval, other.Value.Interval) is { } ambiguous && ambiguous.Overlaps(window)))
                exclusion = "source session has overlapping registrations in the report window";

            var parent = collection?.ParentSourceSessionId ?? association.ParentSourceSessionId;
            var inherited = association.Surface == DriverSurface.ClaudeCode && parent is not null
                ? ReadParentKeys(store, associations, parent) : null;
            var others = association.Surface == DriverSurface.ClaudeCode && collection is { Observations.Count: > 0 } && exclusion is null
                ? associations.Where(other => other.Value.Surface == DriverSurface.ClaudeCode && !association.HasSameSource(other.Value) &&
                    !string.Equals(other.Value.ParentSourceSessionId, association.SourceSessionId, StringComparison.OrdinalIgnoreCase))
                    .Select(other => other.Key).ToArray() : [];
            var shared = store.FindSharedRecordKeys(id, others);
            var report = DriverUsageReconciler.Reconcile(id, association, window, collection, inherited, exclusion, shared);
            sessions.Add(report with { Originator = collection?.Originator, SourceVersion = collection?.SourceVersion, ObservedParent = parent });
        }

        var limitations = new HashSet<string>(StringComparer.Ordinal);
        var landings = ReadLandings(workspace.GoalLifecycleEventsDirectory, window, limitations);
        var links = landings.Count == 0 ? [] : SqliteOperatorIntentStore.OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory)
            .ReadDriverLandingLinks(landings.Select(landing => landing.GoalId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        var linkedLabels = links.Select(link => link.DriverSessionId).ToHashSet(StringComparer.Ordinal);
        var ambiguousLabels = associations.Values.Where(association => linkedLabels.Contains(association.DriverSessionId))
            .GroupBy(association => association.DriverSessionId, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any(association => !group.First().HasSameSource(association)))
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return DriverUsageReportScope.Create(context, window, sessions, landings, links, limitations.ToArray(), ambiguousLabels);
    }

    private static HashSet<string>? ReadParentKeys(SqliteDriverUsageStore store,
        IReadOnlyDictionary<string, DriverSessionAssociation> associations, string parent)
    {
        var parentIds = associations.Where(pair => pair.Value.Surface == DriverSurface.ClaudeCode &&
            string.Equals(pair.Value.SourceSessionId, parent, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key);
        var evidence = parentIds.Select(store.ReadCollection)
            .Where(collection => collection is { SourceChanged: false, Limitations.Count: 0, Observations.Count: > 0 }).ToArray();
        return evidence.Length == 0 ? null : evidence.SelectMany(collection => collection!.Observations)
            .Select(observation => observation.RecordKey).ToHashSet(StringComparer.Ordinal);
    }

    internal static IReadOnlyList<DriverUsageLanding> ReadLandings(string directory, DriverUsageInterval window, ISet<string> limitations)
    {
        string[] files;
        try { files = Directory.GetFiles(directory, "*.jsonl"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            limitations.Add("landing journal unavailable");
            return [];
        }

        var landings = new List<DriverUsageLanding>();
        foreach (var path in files)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (!line.Contains("GoalLanded", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        var root = document.RootElement;
                        if (ReadString(root, "eventType") != "GoalLanded") continue;
                        var id = ReadString(root, "goalId");
                        if (string.IsNullOrWhiteSpace(id) || !id.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase) ||
                            !root.TryGetProperty("timestamp", out var raw) || raw.ValueKind != JsonValueKind.String || !raw.TryGetDateTimeOffset(out var at))
                        {
                            limitations.Add("landing journal contains malformed GoalLanded records");
                            continue;
                        }
                        if (at < window.From || at >= window.To) continue;
                        var commit = ReadString(root, "admissionCandidateSha") ?? ReadString(root, "integrateSha") ?? ReadString(root, "branchTip");
                        landings.Add(new(id, at, commit, []));
                    }
                    catch (JsonException) { limitations.Add("landing journal contains malformed GoalLanded records"); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { limitations.Add("some landing journal files could not be read"); }
        }
        return landings;
    }

    private static string? ReadString(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
