using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsLanePredictionCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const string AttemptWithoutLanePlan = "attempt-without-lane-plan";
    private static readonly string[] AttemptSuffixes = [AcceptanceGateLanePlan.ArtifactSuffix, ".result.json", ".attempt.json"];

    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory, string receiptPath, TextWriter output)
    {
        var (last, json) = ParseArguments(args);
        var reports = new List<GateReport>();
        var selected = SelectPlans(orchestratorDirectory, last);
        var goals = selected.Where(item => item.Lanes.Length > 0).Select(item => item.Attempt.GoalId)
            .ToHashSet(StringComparer.Ordinal);
        var receipts = ReadReceipts(receiptPath, goals, out var receiptDiagnostic);

        foreach (var (attempt, plannedLanes, diagnostic) in selected)
        {
            var diagnostics = new List<Diagnostic>();
            if (diagnostic is not null) diagnostics.Add(diagnostic);
            LaneReport[] lanes = plannedLanes.Length == 0 ? [] :
                CompareLanes(attempt, plannedLanes, receipts[attempt.GoalId], diagnostics);
            reports.Add(new(attempt.Id, attempt.GoalId, lanes, diagnostics.ToArray()));
        }
        if (receiptDiagnostic is not null) reports.Add(new(null, null, [], [receiptDiagnostic]));
        if (goals.Count == 0) reports.Add(new(null, null, [], [new("no-eligible-gates")]));

        if (json) output.WriteLine(JsonSerializer.Serialize(reports, Json));
        else WriteText(reports, output);
    }

    private static (int Last, bool Json) ParseArguments(IReadOnlyList<string> args)
    {
        int? last = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) json = true;
            else if (args[i] == "--last" && last is null && ++i < args.Count &&
                int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0)
                last = count;
            else throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        }
        return (last ?? 10, json);
    }

    private static List<(Attempt Attempt, PlannedLane[] Lanes, Diagnostic? Diagnostic)> SelectPlans(
        string directory, int last)
    {
        var selected = new List<(Attempt, PlannedLane[], Diagnostic?)>();
        foreach (var attempt in DiscoverAttempts(directory))
        {
            var (lanes, diagnostic) = attempt.HasLanePlan
                ? ReadPlan(attempt)
                : (Array.Empty<PlannedLane>(), new Diagnostic(AttemptWithoutLanePlan));
            selected.Add((attempt, lanes, diagnostic));
            if (lanes.Length > 0 && --last == 0) break;
        }
        return selected;
    }

    private static Attempt[] DiscoverAttempts(string directory)
    {
        var root = Path.Combine(directory, AcceptanceGateOutcomeLedger.AttemptRoot);
        string[] goals;
        try { goals = Directory.GetDirectories(root); }
        catch (DirectoryNotFoundException) { return []; }

        var attempts = new List<Attempt>();
        foreach (var goal in goals)
        {
            var goalAttempts = Directory.EnumerateFiles(goal, "*.json").Select(path => Path.GetFileName(path))
                .Select(name => (Name: name, Suffix: AttemptSuffixes.FirstOrDefault(suffix =>
                    name.EndsWith(suffix, StringComparison.Ordinal))))
                .Where(file => file.Suffix is not null)
                .GroupBy(file => file.Name[..^file.Suffix!.Length], StringComparer.Ordinal)
                .Select(group => new Attempt(Path.GetFileName(goal), group.Key, Path.Combine(goal, group.Key),
                    AttemptStart(group.Key), null, group.Any(file => file.Suffix == AcceptanceGateLanePlan.ArtifactSuffix)))
                .OrderByDescending(attempt => attempt.Start).ToArray();

            DateTimeOffset? next = null;
            for (var i = 0; i < goalAttempts.Length; i++)
            {
                var attempt = goalAttempts[i];
                // A timestamp shared by two attempts cannot identify either one for a legacy receipt.
                var sharedStart = i + 1 < goalAttempts.Length && attempt.Start == goalAttempts[i + 1].Start;
                attempts.Add(attempt with { NextStart = sharedStart ? attempt.Start : next });
                next = attempt.Start;
            }
        }
        return attempts.OrderByDescending(attempt => attempt.Start is null).ThenByDescending(attempt => attempt.Start)
            .ThenBy(attempt => attempt.Id, StringComparer.Ordinal).ThenBy(attempt => attempt.GoalId, StringComparer.Ordinal).ToArray();
    }

    private static DateTimeOffset? AttemptStart(string id)
    {
        // Older artifact names can end at the timestamp, without the current GUID suffix.
        var separator = id.LastIndexOf('-');
        return AcceptanceGateOutcomeLedger.RecordedAt(id) ??
            (separator >= 0 &&
                DateTimeOffset.TryParseExact(id.AsSpan(separator + 1), "yyyyMMddHHmmssfff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var start) ? start : null);
    }

    private static (PlannedLane[] Lanes, Diagnostic? Diagnostic) ReadPlan(Attempt attempt)
    {
        if (attempt.Start is null) return ([], new("invalid-attempt-timestamp"));
        try
        {
            using var stream = OpenArtifact(attempt.Prefix + AcceptanceGateLanePlan.ArtifactSuffix);
            using var document = JsonDocument.Parse(stream);
            var plan = document.RootElement;
            if (String(plan, "schemaVersion") != AcceptanceGateLanePlan.CurrentSchemaVersion ||
                String(plan, "attemptId") != attempt.Id)
                return ([], new("invalid-lane-plan-identity-or-schema"));
            var layout = Field(plan, "balancedLayout");
            if (layout.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return ([], new("no-balanced-layout"));
            var lanes = Field(layout, "lanes");
            if (lanes.ValueKind != JsonValueKind.Array) return ([], new("malformed-balanced-layout"));

            var scheduled = ReadScheduledLanes(Field(plan, "scheduled"));
            var skipped = ReadSkippedLanes(Field(plan, "skipped"));
            var planned = new Dictionary<string, PlannedLane>(StringComparer.Ordinal);
            foreach (var lane in lanes.EnumerateArray())
            {
                var name = String(lane, "name");
                if (string.IsNullOrWhiteSpace(name) || !planned.TryAdd(name,
                    new(name, Seconds(Field(lane, "predictedWallSeconds")), LargestUnit(Field(lane, "units")),
                        scheduled.Contains(name), skipped.GetValueOrDefault(name))))
                    return ([], new("invalid-planned-lane-name"));
            }

            var selected = Field(Field(plan, "selectedExecution"), "selectedLanePredictions");
            if (selected.ValueKind == JsonValueKind.Array)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var lane in selected.EnumerateArray())
                {
                    var name = String(lane, "laneName");
                    if (string.IsNullOrWhiteSpace(name) || !names.Add(name)) continue;
                    var seconds = Seconds(Field(lane, "predictedWallSeconds"));
                    planned[name] = planned.TryGetValue(name, out var existing)
                        ? existing with { PredictedWallSeconds = seconds }
                        : new(name, seconds, null, scheduled.Contains(name), skipped.GetValueOrDefault(name));
                }
            }

            return planned.Count == 0
                ? ([], new("no-balanced-lanes"))
                : (planned.Values.ToArray(), null);
        }
        catch (FileNotFoundException) { return ([], new(AttemptWithoutLanePlan)); }
        catch (DirectoryNotFoundException) { return ([], new(AttemptWithoutLanePlan)); }
        catch (JsonException) { return ([], new("malformed-lane-plan")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], new("lane-plan-unreadable"));
        }
    }

    private static HashSet<string> ReadScheduledLanes(JsonElement scheduled)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (scheduled.ValueKind != JsonValueKind.Array) return names;
        foreach (var lane in scheduled.EnumerateArray())
            if (lane.ValueKind == JsonValueKind.String && lane.GetString() is { } name) names.Add(name);
        return names;
    }

    private static Dictionary<string, string> ReadSkippedLanes(JsonElement skipped)
    {
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        if (skipped.ValueKind != JsonValueKind.Array) return reasons;
        foreach (var lane in skipped.EnumerateArray())
            if (String(lane, "name") is { } name && String(lane, "reason") is { } reason) reasons.TryAdd(name, reason);
        return reasons;
    }

    private static Unit? LargestUnit(JsonElement units)
    {
        if (units.ValueKind != JsonValueKind.Array) return null;
        var recorded = new List<Unit>();
        foreach (var unit in units.EnumerateArray())
        {
            var name = String(unit, "name");
            var kind = String(unit, "kind");
            if (string.IsNullOrWhiteSpace(name) || kind is not ("collection" or "class") ||
                Seconds(Field(unit, "predictedSeconds")) is not { } seconds)
                return null;
            recorded.Add(new(name, kind, seconds));
        }
        return recorded.OrderByDescending(unit => unit.Seconds).ThenBy(unit => unit.Name, StringComparer.Ordinal)
            .ThenBy(unit => unit.Kind, StringComparer.Ordinal).FirstOrDefault();
    }

    private static ILookup<string, Receipt> ReadReceipts(string path, HashSet<string> goals, out Diagnostic? diagnostic)
    {
        var receipts = new List<Receipt>();
        diagnostic = null;
        if (goals.Count == 0) return receipts.ToLookup(row => row.GoalId);
        var malformed = 0;
        try
        {
            using var stream = OpenArtifact(path);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var row = document.RootElement;
                    if (String(row, "goal_id") is not { } goal || !goals.Contains(goal) ||
                        String(row, "lane") is not { } lane) continue;
                    var id = Field(row, "attempt_id");
                    var at = Field(row, "recorded_at");
                    var run = Field(row, "run_ordinal");
                    if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined) ||
                        (id.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(id.GetString())))
                    {
                        malformed++;
                        continue;
                    }
                    receipts.Add(new(goal, lane, id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                        at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var time) ? time : null,
                        run.ValueKind == JsonValueKind.Number && run.TryGetInt32(out var ordinal) && ordinal >= 0 ? ordinal : null,
                        Seconds(Field(row, "wall_ms")) / 1000));
                }
                catch (JsonException) { malformed++; }
            }
            if (malformed > 0) diagnostic = new("malformed-receipt-rows", Count: malformed);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            receipts.Clear(); // A partial ledger cannot establish uniqueness.
            diagnostic = new("receipt-store-unreadable");
        }
        return receipts.ToLookup(row => row.GoalId, StringComparer.Ordinal);
    }

    private static LaneReport[] CompareLanes(Attempt attempt, PlannedLane[] plannedLanes,
        IEnumerable<Receipt> receipts, List<Diagnostic> diagnostics)
    {
        var planned = plannedLanes.ToDictionary(lane => lane.Name, StringComparer.Ordinal);
        var balancedPrefixes = planned.Keys.Select(NumberedLanePrefix).OfType<string>()
            .SelectMany(prefix => new[] { prefix, prefix + " selected" }).ToHashSet(StringComparer.Ordinal);
        var receiptGroups = receipts
            .Where(receipt => receipt.AttemptId is { } id ? id == attempt.Id :
                receipt.RecordedAt > attempt.Start && (attempt.NextStart is null || receipt.RecordedAt < attempt.NextStart))
            .Select(receipt => (Name: planned.ContainsKey(receipt.Lane) ? receipt.Lane : ReceiptLaneName(receipt.Lane), Receipt: receipt))
            .Where(item => planned.ContainsKey(item.Name) || (item.Receipt.AttemptId is not null &&
                NumberedLanePrefix(item.Name) is { } prefix && balancedPrefixes.Contains(prefix)))
            .ToLookup(item => item.Name, item => item.Receipt, StringComparer.Ordinal);
        return planned.Keys.Union(receiptGroups.Select(group => group.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => Compare(name, planned.GetValueOrDefault(name), receiptGroups[name], diagnostics)).ToArray();
    }

    private static string? NumberedLanePrefix(string name)
    {
        var separator = name.LastIndexOf(' ');
        return separator > 0 && int.TryParse(name.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture,
            out var ordinal) && ordinal > 0 ? name[..separator] : null;
    }

    private static string ReceiptLaneName(string checkName)
    {
        // The ledger records the check name, which can include the project prefix.
        var separator = checkName.LastIndexOf(": ", StringComparison.Ordinal);
        return separator < 0 ? checkName : checkName[(separator + 2)..];
    }

    private static LaneReport Compare(string name, PlannedLane? lane, IEnumerable<Receipt> receipts, List<Diagnostic> diagnostics)
    {
        var predicted = lane?.PredictedWallSeconds;
        var largest = lane?.Largest;
        if (lane?.SkipReason is { } skipReason)
        {
            diagnostics.Add(new("lane-not-executed", name, SkipReason: skipReason));
            return new(name, predicted, null, null, "lane-not-executed",
                largest?.Name ?? "unrecorded", largest?.Kind ?? "unrecorded", largest?.Seconds, []);
        }

        var matches = receipts.ToLookup(receipt => receipt.RunOrdinal);
        var firstRuns = matches[0].ToArray();
        var invalidRun = matches[null].Any();
        var actual = !invalidRun && firstRuns is [var first] ? first.WallSeconds : null;
        var actualReason = invalidRun ? "lane-receipt-invalid-run-ordinal" : firstRuns.Length switch
        {
            0 when lane is { Scheduled: true } => "lane-receipt-missing",
            0 when lane is not null => "lane-not-scheduled",
            0 => "lane-first-run-unavailable",
            > 1 => "lane-receipt-ambiguous",
            _ => actual is null ? "lane-receipt-wall-unavailable" : null
        };
        if (actualReason is not null)
            diagnostics.Add(new(actualReason, name, firstRuns.Length > 1 ? firstRuns.Length : null));
        var predictionReason = lane is null ? "no-prediction-for-executed-lane" : "predicted-wall-unavailable";
        if (predicted is null) diagnostics.Add(new(predictionReason, name));
        if (lane is not null && largest is null) diagnostics.Add(new("largest-unit-unrecorded", name));

        var ratio = predicted > 0 && actual is { } wall ? wall / predicted.Value : (double?)null;
        if (ratio is { } value && !double.IsFinite(value)) ratio = null;
        var ratioReason = ratio.HasValue ? null : actualReason ?? (predicted switch
        {
            null => predictionReason,
            0 => "predicted-wall-zero",
            _ => "ratio-out-of-range"
        });
        if (ratioReason is "predicted-wall-zero" or "ratio-out-of-range") diagnostics.Add(new(ratioReason, name));
        var reruns = new List<Rerun>();
        foreach (var run in matches.Where(group => group.Key > 0).OrderBy(group => group.Key))
        {
            var candidates = run.ToArray();
            if (candidates is [var rerun] && rerun.WallSeconds is { } seconds) reruns.Add(new(run.Key!.Value, seconds));
            else diagnostics.Add(new(candidates.Length > 1 ? "rerun-receipt-ambiguous" : "rerun-receipt-wall-unavailable",
                name, candidates.Length, run.Key));
        }
        return new(name, predicted, actual, ratio, ratioReason,
            largest?.Name ?? "unrecorded", largest?.Kind ?? "unrecorded", largest?.Seconds, reruns.ToArray());
    }

    private static void WriteText(IEnumerable<GateReport> reports, TextWriter output)
    {
        foreach (var report in reports)
        {
            var gate = report.Gate is { } id ? $"gate={Cell(id)}\t" : "";
            foreach (var lane in report.Lanes)
            {
                var reruns = lane.Reruns.Length == 0 ? "" : "\trerun_wall_seconds=" + string.Join(",",
                    lane.Reruns.Select(run => FormattableString.Invariant($"{run.RunOrdinal}:{Number(run.WallSeconds)}")));
                output.WriteLine($"{gate}lane={Cell(lane.Lane)}\tpredicted_wall_seconds={Number(lane.PredictedWallSeconds)}" +
                    $"\tactual_wall_seconds={Number(lane.ActualWallSeconds)}\tratio={Number(lane.Ratio, "n/a")}" +
                    $"\tlargest_unit={Cell(lane.LargestUnit)}\tlargest_unit_kind={lane.LargestUnitKind}" +
                    $"\tlargest_unit_seconds={Number(lane.LargestUnitSeconds)}{reruns}");
            }
            if (report.Lanes.Length > 0)
                output.WriteLine($"{gate}max_predicted_lane={LaneNames(report.MaxPredictedLane)}" +
                    $"\tmax_predicted_wall_seconds={Number(report.MaxPredictedWallSeconds)}" +
                    $"\tmax_actual_lane={LaneNames(report.MaxActualLane)}\tmax_actual_wall_seconds={Number(report.MaxActualWallSeconds)}" +
                    $"\tmax_actual_incomplete={(report.MaxActualIncomplete ? "true" : "false")}");
            foreach (var item in report.Diagnostics)
                output.WriteLine(gate + $"diagnostic={item.Reason}" +
                    (item.Lane is { } lane ? $"\tlane={Cell(lane)}" : "") +
                    (item.Count is { } count ? FormattableString.Invariant($"\tcount={count}") : "") +
                    (item.RunOrdinal is { } ordinal ? FormattableString.Invariant($"\trun_ordinal={ordinal}") : "") +
                    (item.SkipReason is { } reason ? $"\treason={Cell(reason)}" : ""));
        }
    }

    private static FileStream OpenArtifact(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var field) ? field : default;
    private static string? String(JsonElement row, string name)
    {
        var field = Field(row, name);
        return field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }
    private static double? Seconds(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0
            ? number : null;
    private static string Number(double? value, string missing = "-") => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? missing;
    private static string Cell(string value) => OneLineText.Flatten(value);
    private static string LaneNames(string[] names) => names.Length == 0 ? "-" : string.Join(",", names.Select(Cell));

    private sealed record Attempt(string GoalId, string Id, string Prefix, DateTimeOffset? Start, DateTimeOffset? NextStart,
        bool HasLanePlan);
    private sealed record PlannedLane(string Name, double? PredictedWallSeconds, Unit? Largest, bool Scheduled,
        string? SkipReason);
    private sealed record Unit(string Name, string Kind, double Seconds);
    private sealed record Receipt(string GoalId, string Lane, string? AttemptId, DateTimeOffset? RecordedAt,
        int? RunOrdinal, double? WallSeconds);
    private sealed record Rerun(int RunOrdinal, double WallSeconds);
    private sealed record Diagnostic(string Reason, string? Lane = null, int? Count = null, int? RunOrdinal = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SkipReason = null);
    private sealed record LaneReport(string Lane, double? PredictedWallSeconds, double? ActualWallSeconds,
        double? Ratio, string? RatioUnavailableReason, string LargestUnit, string LargestUnitKind,
        double? LargestUnitSeconds, Rerun[] Reruns);
    private sealed record GateReport(string? Gate, string? GoalId, LaneReport[] Lanes, Diagnostic[] Diagnostics)
    {
        public double? MaxPredictedWallSeconds { get; } = Lanes.Select(lane => lane.PredictedWallSeconds).Max();
        public double? MaxActualWallSeconds { get; } = Lanes.Select(lane => lane.ActualWallSeconds).Max();
        public string[] MaxPredictedLane => Lanes.Where(lane => lane.PredictedWallSeconds.HasValue &&
            lane.PredictedWallSeconds == MaxPredictedWallSeconds).Select(lane => lane.Lane).ToArray();
        public string[] MaxActualLane => Lanes.Where(lane => lane.ActualWallSeconds.HasValue &&
            lane.ActualWallSeconds == MaxActualWallSeconds).Select(lane => lane.Lane).ToArray();
        public bool MaxActualIncomplete => Lanes.Any(lane => lane.ActualWallSeconds is null);
    }
}
