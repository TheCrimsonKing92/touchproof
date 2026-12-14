using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record GateStatsSlotWaitsReport(DateTimeOffset Since, DateTimeOffset Until, int MinimumWaitMs,
    IReadOnlyList<GateStatsSlotWaitsReport.Row> Rows)
{
    internal sealed record Row(string Kind, string Outcome, int Count, long? P50Ms, long? P90Ms, long? P95Ms, long? P99Ms);

    internal static GateStatsSlotWaitsReport Read(string path, DateTimeOffset since, DateTimeOffset until)
    {
        var kinds = Enum.GetValues<BuildSlotRequesterKind>().Select(BuildSlotWaitConductEvents.Name).ToArray();
        var outcomes = Enum.GetValues<BuildSlotWaitOutcome>().Select(BuildSlotWaitConductEvents.Name).ToArray();
        var samples = (from kind in kinds from outcome in outcomes select (kind, outcome))
            .ToDictionary(key => key, _ => new List<long>());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ConductEventLogGenerations.OldestFirst(path, since))
        foreach (var line in ConductEventLogGenerations.ReadFileLines(file))
        {
            var sample = Parse(line, since, until);
            if (sample is { } wait && samples.TryGetValue((wait.Kind, wait.Outcome), out var bucket) &&
                (wait.Id is null || seen.Add(wait.Id)))
                bucket.Add(wait.WaitMs);
        }

        var rows = new List<Row>();
        foreach (var kind in kinds)
        {
            rows.Add(Summarize(kind, "all", outcomes.SelectMany(outcome => samples[(kind, outcome)])));
            foreach (var outcome in outcomes)
                rows.Add(Summarize(kind, outcome, samples[(kind, outcome)]));
        }
        return new(since.ToUniversalTime(), until.ToUniversalTime(), BuildSlotWaitMeter.MinimumRecordedWaitMs, rows);
    }

    internal void Print(TextWriter output)
    {
        output.WriteLine(FormattableString.Invariant(
            $"form=slot-waits sinceInclusive={Since:O} untilExclusive={Until:O} minimumWaitMs={MinimumWaitMs} (shorter waits excluded)"));
        foreach (var row in Rows)
            output.WriteLine(FormattableString.Invariant(
                $"kind={row.Kind} outcome={row.Outcome} count={row.Count} p50Ms={Cell(row.P50Ms)} p90Ms={Cell(row.P90Ms)} p95Ms={Cell(row.P95Ms)} p99Ms={Cell(row.P99Ms)}"));

        static string Cell(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";
    }

    private static Row Summarize(string kind, string outcome, IEnumerable<long> sample)
    {
        var sorted = sample.Order().ToArray();
        return new(kind, outcome, sorted.Length, Rank(50), Rank(90), Rank(95), Rank(99));

        long? Rank(int percentile) => sorted.Length == 0 ? null : sorted[(int)((sorted.Length * (long)percentile + 99) / 100 - 1)];
    }

    private static (string Kind, string Outcome, long WaitMs, string? Id)? Parse(
        string line, DateTimeOffset since, DateTimeOffset until)
    {
        // A concurrent append can leave the final line incomplete while the report is reading it.
        try
        {
            using var document = JsonDocument.Parse(line);
            var record = document.RootElement;
            if (ReadString(record, "eventKind") != BuildSlotWaitConductEvents.EventKind ||
                !DateTimeOffset.TryParse(ReadString(record, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var at) || at < since || at >= until ||
                ReadString(record, "detail") is not { } detail)
                return null;

            string? kind = null, outcome = null;
            long waitMs = 0;
            foreach (var field in detail.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (field.StartsWith("kind=", StringComparison.Ordinal)) kind = field[5..];
                else if (field.StartsWith("outcome=", StringComparison.Ordinal)) outcome = field[8..];
                else if (field.StartsWith("waitMs=", StringComparison.Ordinal))
                    long.TryParse(field.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out waitMs);
            }
            return kind is not null && outcome is not null && waitMs >= BuildSlotWaitMeter.MinimumRecordedWaitMs
                ? (kind, outcome, waitMs, ReadString(record, "event_id")) : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
