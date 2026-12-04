using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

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
        var events = new List<Event>();
        foreach (var file in RotatedGenerations(path).Append(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadEvents(file, projectNames, events, cancellationToken);
        }

        // Stable ordering preserves rotation chronology and line order when timestamps tie.
        var ordered = events.OrderBy(item => item.At).ToArray();
        var index = Array.FindLastIndex(ordered, IsOutcome);
        if (index < 0 || ordered[index].Name != Failed) return null;

        var failure = ordered[index];
        var attempt = failure.Field("attempt");
        var tick = failure.Field("tick");
        var phase = failure.Field("phase");
        Event? schema = null;
        var boundaryIndex = index - 1;
        while (boundaryIndex >= 0 && ordered[boundaryIndex].Name != Staging && !IsOutcome(ordered[boundaryIndex]))
            boundaryIndex--;

        var staging = boundaryIndex >= 0 && ordered[boundaryIndex].Name == Staging ? ordered[boundaryIndex] : null;
        var stagedAttempt = staging?.Field("attempt");
        var knownAttempt = attempt ?? stagedAttempt;
        var first = staging is null ? boundaryIndex + 1 : boundaryIndex;
        for (var i = index - 1; i >= first; i--)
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

    private static string[] RotatedGenerations(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var pattern = new Regex($@"^{Regex.Escape(stem)}-(?<stamp>\d{{14}})(?:-(?<index>\d+))?{Regex.Escape(extension)}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        try
        {
            return Directory.EnumerateFiles(directory, $"{stem}-*{extension}")
                .Select(file => (File: file, Match: pattern.Match(Path.GetFileName(file))))
                .Where(item => item.Match.Success)
                .OrderBy(item => item.Match.Groups["stamp"].Value, StringComparer.Ordinal)
                .ThenBy(item => BigInteger.TryParse(item.Match.Groups["index"].Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : BigInteger.Zero)
                .Select(item => item.File).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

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
