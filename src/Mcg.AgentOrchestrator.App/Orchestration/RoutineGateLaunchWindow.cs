using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.GateLaunchSummaryTotals;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class RoutineGateLaunchWindow
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const string AttemptSuffix = ".attempt.json";
    private const string HeartbeatSuffix = ".gate-heartbeat.json";
    private const int MinimumRoutineMilliseconds = 300_000;
    private static readonly Regex IsoTime = new(
        @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\z",
        RegexOptions.CultureInvariant);

    internal static IEnumerable<RoutineGate> ReadRoutineGates(string orchestratorDirectory,
        IReadOnlySet<string> summaryRoots, DateTimeOffset? since, Action<string, string> warn)
    {
        foreach (var candidate in ReadCandidates(orchestratorDirectory, summaryRoots, since, warn))
            yield return ReadGate(candidate, warn);
    }

    internal static RoutineGate ReadGate(Candidate candidate, Action<string, string> warn)
    {
        var launches = ReadLaunches(candidate.Prefixes.SelectMany(SummaryFiles), candidate.Identity, warn);
        return new(candidate.Identity, candidate.StartedAt, candidate.Train, candidate.TotalMs, candidate.LongestLaneMs, launches);
    }

    internal static IEnumerable<Candidate> ReadCandidates(string orchestratorDirectory,
        IReadOnlySet<string> summaryRoots, DateTimeOffset? since, Action<string, string> warn)
    {
        var soloRoot = Path.GetFullPath(Path.Combine(orchestratorDirectory, SoloAttemptDirectory));
        var groupedRoot = Path.Combine(orchestratorDirectory, "grouped-gate-attempts");
        var solo = AttemptFiles(soloRoot).Where(path => !string.Equals(Path.GetFileName(Path.GetDirectoryName(path)),
            "operator", StringComparison.OrdinalIgnoreCase));
        var grouped = AttemptFiles(groupedRoot);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, train) in solo.Select(path => (path, false)).Concat(grouped.Select(path => (path, true))))
        {
            var prefix = path[..^AttemptSuffix.Length];
            var id = Path.GetFileName(prefix);
            var log = prefix + ".out.log";
            if (!File.Exists(log)) continue;

            using var metadata = ParseJson(File.ReadAllText(path), path);
            var root = metadata.RootElement;
            var kind = JsonString(root, "kind");
            if (train && kind is not ("train" or "cohort")) throw BadRecord(path, "expected a train or cohort attempt kind");
            if (!train && kind is not (null or AcceptanceAttemptResultRecord.GateDispatchKind)) continue;
            if (!TryTime(JsonString(root, "startedAt"), out var start) ||
                JsonField(root, "attemptId") is { } recorded && (recorded.ValueKind != JsonValueKind.String || recorded.GetString() != id))
                throw BadRecord(path, "expected the matching attempt identity and a valid startedAt timestamp");
            var identity = $"{(train ? "grouped" : "solo")}/{Path.GetFileName(Path.GetDirectoryName(path))}/{id}";
            if (start < since || !seen.Add(identity)) continue;

            var breakdown = ReadBreakdown(log, train, summaryRoots);
            if (breakdown is null) continue;
            var outcome = breakdown.Value.Fields.GetValueOrDefault("outcome");
            var total = ReadMilliseconds(breakdown.Value.Fields.GetValueOrDefault("total_ms"));
            if (outcome is not ("completed" or "failed" or "faulted" or "cancelled") || total is null)
                throw BadRecord(log, "expected a gate-phase-breakdown outcome and valid total_ms");
            if (outcome is "faulted" or "cancelled" || total < MinimumRoutineMilliseconds) continue;

            var lane = ReadMilliseconds(breakdown.Value.Fields.GetValueOrDefault("longest_lane_ms"));
            if (lane is null) warn(identity, "longest_lane_ms unavailable");
            var prefixes = train && breakdown.Value.Prefixes.Length > 0 ? breakdown.Value.Prefixes : [prefix];
            yield return new Candidate(identity, start, train, total.Value, lane, prefixes);
        }
    }

    private static IEnumerable<string> AttemptFiles(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).SelectMany(directory => Directory.EnumerateFiles(directory, "*" + AttemptSuffix))
            : [];

    private static (Dictionary<string, string> Fields, string[] Prefixes)? ReadBreakdown(string log, bool train,
        IReadOnlySet<string> summaryRoots)
    {
        (Dictionary<string, string>, string[])? final = null;
        string? finalLine = null;
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in ConductEventLogGenerations.ReadFileLines(log))
        {
            if (!line.StartsWith("PHASE_PROGRESS ", StringComparison.Ordinal)) continue;
            if (!line.Contains("phase=gate-phase-breakdown", StringComparison.Ordinal) &&
                (!train || !line.Contains(HeartbeatSuffix, StringComparison.Ordinal))) continue;
            var fields = Fields(line);
            if (train && SummaryPrefix(fields.GetValueOrDefault("heartbeat"), summaryRoots) is { } prefix)
                prefixes.Add(prefix);
            if (fields.GetValueOrDefault("phase") != "gate-phase-breakdown") continue;
            var breakdown = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in (fields.GetValueOrDefault("target") ?? "").Split(';'))
            {
                var equals = field.IndexOf('=');
                if (equals > 0) breakdown.TryAdd(field[..equals], field[(equals + 1)..]);
            }
            // The same snapshot can be observed twice. Keep its references until a distinct breakdown.
            if (line == finalLine && final is { } previous)
                prefixes.UnionWith(previous.Item2);
            final = (breakdown, prefixes.ToArray());
            finalLine = line;
            prefixes.Clear();
        }
        return final;
    }

    private static string? SummaryPrefix(string? heartbeat, IReadOnlySet<string> summaryRoots)
    {
        if (heartbeat is null || !heartbeat.EndsWith(HeartbeatSuffix, StringComparison.Ordinal) ||
            heartbeat.Contains('\0') || !Path.IsPathFullyQualified(heartbeat)) return null;
        var path = Path.GetFullPath(heartbeat);
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        var separator = name.IndexOf('.');
        return separator > 0 && !string.Equals(Path.GetFileName(directory), "operator", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(directory) is { } summaryRoot && summaryRoots.Contains(summaryRoot)
            ? Path.Combine(directory, name[..separator]) : null;
    }

    private static IEnumerable<string> SummaryFiles(string prefix) =>
        Directory.Exists(Path.GetDirectoryName(prefix))
            ? Directory.EnumerateFiles(Path.GetDirectoryName(prefix)!, Path.GetFileName(prefix) + ".*" + SummarySuffix)
            : [];

    internal static decimal? Median(decimal[] values) => values.Length switch
    {
        0 => null,
        var count when count % 2 == 0 => (values[count / 2 - 1] + values[count / 2]) / 2,
        var count => values[count / 2]
    };

    internal static bool TryTime(string? text, out DateTimeOffset time)
    {
        time = default;
        return text is not null && IsoTime.IsMatch(text) &&
            DateTimeOffset.TryParse(text, Invariant, DateTimeStyles.None, out time);
    }

    internal static decimal? ReadNumber(string? text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, Invariant, out var number) ? number : null;

    internal static decimal? ReadMilliseconds(string? text) =>
        ReadNumber(text) is { } value && value <= (decimal)TimeSpan.MaxValue.TotalMilliseconds ? value : null;

    internal static JsonDocument ParseJson(string json, string source)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException exception) { throw BadRecord(source, exception.Message); }
    }

    internal static string? JsonString(JsonElement root, string name)
        => JsonField(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static JsonElement? JsonField(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    internal static InvalidOperationException BadRecord(string source, string issue) =>
        new($"gate-stats trend: {source}: {issue}.");

    internal sealed record RoutineGate(string Identity, DateTimeOffset StartedAt, bool Train, decimal TotalMs, decimal? LongestLaneMs, Launches Launches);
    internal sealed record Candidate(string Identity, DateTimeOffset StartedAt, bool Train, decimal TotalMs,
        decimal? LongestLaneMs, string[] Prefixes);
}
