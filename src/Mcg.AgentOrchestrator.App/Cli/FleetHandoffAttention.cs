using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class FleetHandoffAttention
{
    private const string Failed = "LOOP_HANDOFF_FAILED";
    private const string Staging = "LOOP_HANDOFF_STAGING";
    private const string SchemaUpgrade = "LOOP_HANDOFF_SCHEMA_UPGRADE";
    private const string Adopted = "ACTIVATION_ADOPTED";
    private const string Handoff = "LOOP_HANDOFF";
    private static readonly Regex FieldStart = new(@"(?:^|\s)(?<key>[A-Za-z][A-Za-z0-9_-]*)=",
        RegexOptions.CultureInvariant);

    internal sealed record Failure(DateTimeOffset At, string? Attempt, string? GoalId, string Phase,
        string Reason, string StoreSummary);

    private sealed record Event(DateTimeOffset At, string Name, Dictionary<string, string> Fields)
    {
        internal string? Field(string name) => Fields.GetValueOrDefault(name);
    }

    internal static Failure? ReadUnresolved(string path, IReadOnlySet<string> projectNames,
        CancellationToken cancellationToken)
    {
        var ordered = NewestEvents(path, projectNames, cancellationToken);
        var index = Array.FindIndex(ordered, IsOutcome);
        if (index < 0 || ordered[index].Name != Failed) return null;

        var failure = ordered[index];
        var attempt = failure.Field("attempt");
        var tick = failure.Field("tick");
        var phase = failure.Field("phase");
        Event? schema = null;
        var boundary = PreviousBoundary(ordered, index);
        var staging = boundary >= 0 && ordered[boundary].Name == Staging ? ordered[boundary] : null;
        var stagedAttempt = staging?.Field("attempt");
        var knownAttempt = attempt ?? stagedAttempt;
        var last = boundary < 0 ? ordered.Length - 1 : staging is null ? boundary - 1 : boundary;
        for (var i = index + 1; i <= last; i++)
        {
            var candidate = ordered[i];
            var candidateAttempt = candidate.Field("attempt") ?? stagedAttempt;
            if (tick != candidate.Field("tick") ||
                (knownAttempt is not null && candidateAttempt is not null && candidateAttempt != knownAttempt)) continue;
            if (candidate.Name == SchemaUpgrade)
            {
                schema ??= candidate;
                phase ??= candidate.Field("phase") ?? "schema-upgrade";
            }
            else
            {
                phase ??= candidate.Field("phase");
            }
        }

        return new(failure.At, attempt, failure.Field("goal"), phase ?? "unknown",
            failure.Field("reason") ?? "unknown", DescribeStores(failure, schema));
    }

    private static bool IsOutcome(Event item) => item.Name is Failed or Adopted or Handoff;

    private static string DescribeStores(Event failure, Event? schema)
    {
        var stores = failure.Field("stores");
        if (string.IsNullOrEmpty(stores)) stores = schema?.Field("stores");
        var pending = failure.Field("pending") ?? schema?.Field("pending");
        var compatibility = (failure.Field("compatibility") ?? schema?.Field("compatibility")) switch
        {
            "expand" => " (compatibility expand)",
            "breaking" => " (compatibility breaking)",
            _ => ", compatibility unknown (the successor plan did not report it); treated as breaking"
        };
        if (pending is null)
            return (string.IsNullOrEmpty(stores) ? "Pending schema stores are unknown" : $"Stores requiring the schema step are {stores}") + compatibility;
        if (pending.Length == 0) return "No pending schema stores";

        var versioned = stores?.Split(',') ?? [];
        var entries = pending.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => versioned.FirstOrDefault(store => store.StartsWith(name + ":", StringComparison.Ordinal)) ?? name);
        return $"Pending schema stores are {string.Join(", ", entries)}{compatibility}";
    }

    private static Event[] NewestEvents(string path, IReadOnlySet<string> projectNames,
        CancellationToken cancellationToken)
    {
        var events = new List<Event>();
        Event[] ordered = [];
        DateTimeOffset? earliest = null;
        foreach (var file in ConductEventLogGenerations.NewestFirst(path, writerNamesOnly: true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Backdated events can arrive after a rotation. Keep checking any generation that
            // could change the newest outcome or the preceding context of a failure.
            if (earliest is { } cutoff && !ConductEventLogGenerations.MayContainEventsSince(file, cutoff)) continue;
            var start = events.Count;
            ReadEvents(file, projectNames, events, cancellationToken);
            if (events.Count == start) continue;
            events.Reverse(start, events.Count - start);
            ordered = events.OrderByDescending(item => item.At).ToArray();
            var outcome = Array.FindIndex(ordered, IsOutcome);
            if (outcome < 0) continue;
            var boundary = ordered[outcome].Name == Failed ? PreviousBoundary(ordered, outcome) : outcome;
            earliest = boundary < 0 ? null : ordered[boundary].At;
        }
        return ordered;
    }

    private static int PreviousBoundary(Event[] events, int outcome) =>
        Array.FindIndex(events, outcome + 1, item => item.Name == Staging || IsOutcome(item));

    private static void ReadEvents(string path, IReadOnlySet<string> projectNames, List<Event> events,
        CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!line.Contains(Handoff, StringComparison.Ordinal) && !line.Contains(Adopted, StringComparison.Ordinal))
                    continue;
                if (ConductorStatusSnapshotReader.ParseEventLine(line) is not { } item) continue;

                var parts = item.Detail.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                var name = parts[0];
                if (name is not (Handoff or Adopted) && !name.StartsWith("LOOP_HANDOFF_", StringComparison.Ordinal)) continue;

                var fields = ParseFields(parts.Length == 2 ? parts[1] : "");
                if (fields.TryGetValue("project", out var project) && !projectNames.Contains(project)) continue;
                events.Add(new(item.At, name, fields));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Dictionary<string, string> ParseFields(string detail)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var boundaries = FieldStart.Matches(detail);
        for (var i = 0; i < boundaries.Count; i++)
        {
            var boundary = boundaries[i];
            var key = boundary.Groups["key"].Value;
            if (key == "detail") break;
            var end = i + 1 < boundaries.Count ? boundaries[i + 1].Index : detail.Length;
            var value = detail[(boundary.Index + boundary.Length)..end].Trim();
            if (value.Length > 0 || key == "pending") fields.TryAdd(key, value);
        }
        return fields;
    }
}
