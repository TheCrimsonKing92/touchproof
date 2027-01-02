using System.Globalization;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record TickStepObservation(DateTimeOffset Timestamp, int? Tick, string Step, double Milliseconds);

internal static class TickStepLedgerReader
{
    private const string Head = "PHASE_TIMING";

    internal sealed record GoalWalk(int Tick, double ElapsedMs, int Goals, string? Slowest, string? WalkSteps);

    internal static string? Field(string line, string key)
    {
        var start = line.IndexOf(" " + key + "=", StringComparison.Ordinal);
        if (start < 0) return null;
        start += key.Length + 2;
        var end = line.IndexOf(' ', start);
        return line[start..(end < 0 ? line.Length : end)];
    }

    internal static GoalWalk? ReadGoalWalk(string line)
    {
        var detail = line.StartsWith(Head + " ", StringComparison.Ordinal) ? line : ReadEvent(line)?.Detail;
        if (detail is null || Field(detail, "phase") != "per-goal-walk" ||
            Field(detail, "goal") is not null ||
            !int.TryParse(Field(detail, "tick"), out var tick) || tick <= 0 ||
            !int.TryParse(Field(detail, "goals"), out var goals) || goals < 0 ||
            !double.TryParse(Field(detail, "elapsed_ms"), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var elapsed) || !double.IsFinite(elapsed) || elapsed < 0)
            return null;

        return new(tick, elapsed, goals, Field(detail, "slowest"), Field(detail, "walk_steps"));
    }
    private static readonly Dictionary<string, IReadOnlyList<string>> StepGroups = new(StringComparer.Ordinal)
    {
        ["prewalk_steps"] = ConductorTickStepLedger.PrewalkNames,
        ["sweep_steps"] = ConductorTickStepLedger.SweepNames,
        ["owned_root_reap_steps"] = ConductorTickStepLedger.OwnedRootSubStepNames,
        ["kernel_reload_steps"] = ConductorTickStepLedger.KernelReloadNames,
        ["admission_steps"] = ConductorTickStepLedger.AdmissionNames,
        ["board_fill_steps"] = ConductorTickStepLedger.BoardFillNames,
        ["judge_panel_steps"] = ConductorJudgePanelStepNames.All
    };

    internal static IReadOnlyList<string> StepNames { get; } =
        Array.AsReadOnly(StepGroups.Values.SelectMany(names => names).Distinct(StringComparer.Ordinal).ToArray());

    internal static IReadOnlyList<TickStepObservation> Read(string logPath, DateTimeOffset? earliest = null)
    {
        var windowStart = earliest ?? DateTimeOffset.UtcNow.AddDays(-1);
        // Read the active file before listing rotations so a concurrent rotation cannot hide its rows.
        var active = ReadFile(logPath).ToArray();
        return active.Concat(ConductEventLogGenerations.RotatedOldestFirst(logPath, windowStart).SelectMany(ReadFile))
            .DistinctBy(sample => (sample.Timestamp, sample.Tick, sample.Step))
            .OrderBy(sample => sample.Timestamp)
            .ToArray();
    }

    private static IEnumerable<TickStepObservation> ReadFile(string path)
    {
        foreach (var line in ConductEventLogGenerations.ReadFileLines(path))
        {
            if (ReadEvent(line) is not { } timing) continue;
            foreach (var observation in ReadSteps(timing.Timestamp, timing.Detail))
                yield return observation;
        }
    }

    private static (DateTimeOffset Timestamp, string Detail)? ReadEvent(string line)
    {
        if (!line.Contains(Head, StringComparison.Ordinal)) return null;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("timestamp", out var timestamp) || timestamp.ValueKind != JsonValueKind.String ||
                !timestamp.TryGetDateTimeOffset(out var at) ||
                !root.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.String ||
                detail.GetString() is not { } text || !text.StartsWith(Head + " ", StringComparison.Ordinal))
                return null;

            return (at, text);
        }
        catch (JsonException) { return null; }
    }

    private static IEnumerable<TickStepObservation> ReadSteps(DateTimeOffset timestamp, string detail)
    {
        var tokens = detail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tickToken = tokens.FirstOrDefault(token => token.StartsWith("tick=", StringComparison.Ordinal));
        int? tick = tickToken is not null &&
            int.TryParse(tickToken.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : null;

        foreach (var token in tokens)
        {
            var separator = token.IndexOf('=');
            if (separator < 0 || !StepGroups.TryGetValue(token[..separator], out var names)) continue;
            foreach (var entry in token[(separator + 1)..].Split(','))
            {
                var fields = entry.Split(':', 3);
                if (fields.Length < 2 || !names.Contains(fields[0], StringComparer.Ordinal) ||
                    !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds) ||
                    !double.IsFinite(milliseconds) || milliseconds < 0) continue;

                yield return new(timestamp, tick, fields[0], milliseconds);
            }
        }
    }
}
