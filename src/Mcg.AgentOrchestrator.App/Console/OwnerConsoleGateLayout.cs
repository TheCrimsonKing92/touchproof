using System.Globalization;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Presentation only: all observations, including failure names and host ages, arrive in the snapshot.
internal static class OwnerConsoleGateLayout
{
    private enum RowKind { Lane, Check, Confirming, Baseline }

    internal static IReadOnlyList<string> Lines(OwnerConsoleGateProgress? gate, int width, bool expanded,
        IDictionary<int, OwnerConsoleFieldSnapshot>? fields = null, bool showLaneCount = false)
    {
        width = Math.Max(1, width);
        if (gate is null) return [Fit("gate: unavailable", width)];
        var lines = new List<string>();
        if (gate.ConcurrentRuns is { Count: > 1 } runs)
        {
            lines.Add($"GATE {runs.Count} live executions");
            foreach (var run in runs)
            {
                if (fields is not null) fields[lines.Count] = new OwnerConsoleGateFieldProjection(run).FieldSnapshot();
                lines.Add(OwnerConsoleGateFormatter.RunLine(run));
            }
        }
        else if (!gate.Live)
        {
            if (gate.AcceptanceOccupants is not [{ LaneProgress: not null }])
                lines.Add(OwnerConsoleGateFormatter.StatusSegment(gate) + OwnerConsoleGateFormatter.Identity(gate));
            var failed = gate.FinishedAt is null ? [] : gate.Lanes.Where(row => !row.IsAttribution && Failed(row)).ToArray();
            if (failed.Length > 0)
            {
                lines.Add("FAILED");
                var columns = new Columns(failed, width);
                foreach (var row in failed)
                {
                    var start = lines.Count;
                    lines.Add(columns.Row(row));
                    lines.AddRange((row.FailingTestNames ?? []).Select(name => "     " + name));
                    if (fields is not null) for (var i = start; i < lines.Count; i++) fields[i] = OwnerConsoleGateFieldProjection.LaneFields(row);
                }
            }
        }
        else
        {
            var observed = OwnerConsoleGateConfirmation.Attach(gate.Lanes);
            var linked = observed.Select(row => row.Confirmation?.SourceName).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var ordinary = observed.Where(row => Kind(row) != RowKind.Baseline && !linked.Contains(row.Name)).ToArray();
            var count = OwnerConsoleGateCount.Of(gate);
            var skipped = ordinary.Where(row => row.State == OwnerConsoleGateLaneState.Skipped).ToArray();
            var failed = ordinary.Where(Failed).ToArray();
            var running = ordinary.Where(row => row.State == OwnerConsoleGateLaneState.Running).ToArray();
            var queued = ordinary.Where(row => row.State == OwnerConsoleGateLaneState.Queued).ToArray();
            var planned = ordinary.Where(row => row.State == OwnerConsoleGateLaneState.Planned).ToArray();
            var unknownAuxiliary = ordinary.Where(row => Kind(row) != RowKind.Lane &&
                row.State == OwnerConsoleGateLaneState.Done && row.Outcome is not ("passed" or "failed")).ToArray();
            var baseline = gate.Lanes.Where(row => Kind(row) == RowKind.Baseline).ToArray();
            var passed = ordinary.Where(Passed).ToArray();
            var printed = failed.Concat(running).Concat(queued).Concat(planned).Concat(skipped)
                .Concat(unknownAuxiliary)
                .Concat(expanded ? baseline.Concat(passed) : []).ToArray();
            var columns = new Columns(printed, width);
            var header = $"GATE {gate.Kind} | elapsed {(int)gate.Elapsed.TotalMinutes}m";
            if (gate.Failing)
                lines.AddRange(Wrap(header + " | " + OwnerConsoleGateConfirmation.Header(failed.Where(row => !row.IsAttribution).ToArray()), width));
            else lines.Add(header);
            if (showLaneCount) lines.Add(OwnerConsoleGateFormatter.CountText(gate));
            if (gate.ExecutionId is not null) lines.Add("Execution: " + gate.ExecutionId);
            if (gate.OuterAttemptId is not null) lines.Add("Outer attempt: " + gate.OuterAttemptId);
            var memberStart = lines.Count;
            lines.AddRange(OwnerConsoleGateMemberLines.Lines(gate.Members));
            if (fields is not null) for (var i = 0; i < gate.Members.Count; i++)
                fields[memberStart + i] = OwnerConsoleGateFieldProjection.MemberFields(gate.Members[i]);
            lines.Add($" x {count.Failed} failed   > {count.Running} running   + {count.Passed} passed   = {count.Cached} cached   . {count.Queued} queued");
            if (skipped.Length > 0) lines[^1] += $"   - {skipped.Length} skipped";
            if (gate.LanePlanAvailable == false) lines[^1] += "  (lane plan unavailable)";
            if (!gate.Failing || showLaneCount) lines.Add(OwnerConsoleGateFormatter.ProgressLine(gate));
            Section("FAILED", failed, failureNames: true);
            Section("RUNNING (longest pole first)", running, sort: true);
            Section("QUEUED", queued);
            Section("PLANNED (unobserved)", planned);
            Section("SKIPPED", skipped);
            Section("AUXILIARY (outcome unknown)", unknownAuxiliary);
            var toggle = expanded ? "(Enter to collapse)" : "(Enter to expand)";
            if (baseline.Length > 0)
            {
                var counts = Counts((baseline.Count(Failed), "failed"),
                    (baseline.Count(row => row.State == OwnerConsoleGateLaneState.Running), "running"),
                    (baseline.Count(row => row.State == OwnerConsoleGateLaneState.Queued), "queued"),
                    (baseline.Count(Passed), "passed"));
                lines.Add($"BASELINE  {baseline.Length} comparison runs" + (counts.Length == 0 ? "" : ": " + counts) + " " + toggle);
                if (expanded)
                    foreach (var row in baseline.OrderBy(BaselineOrder))
                    { if (fields is not null) fields[lines.Count] = OwnerConsoleGateFieldProjection.LaneFields(row); lines.Add(columns.Row(row)); }
            }
            if (passed.Length > 0)
            {
                lines.Add("PASSED  " + Counts((passed.Count(row => Kind(row) == RowKind.Lane), "lanes"),
                    (passed.Count(row => Kind(row) == RowKind.Check), "checks"),
                    (passed.Count(row => Kind(row) == RowKind.Confirming), "confirmations")) + " " + toggle);
                if (expanded) Section(null, passed);
            }
            if (count.Unknown > 0) lines.Add($"DONE  {count.Unknown} without a recorded outcome");
            var whereStart = lines.Count;
            lines.AddRange(OwnerConsoleGateWhereLine.Lines(gate, ordinary, width));
            if (fields is not null) for (var i = whereStart; i < lines.Count; i++) fields[i] = new OwnerConsoleGateFieldProjection(gate).CapacityFields();

            void Section(string? heading, OwnerConsoleGateLane[] rows, bool sort = false, bool failureNames = false)
            {
                if (rows.Length == 0) return;
                if (heading is not null) lines.Add(heading);
                var groups = rows.GroupBy(Kind).OrderBy(group => group.Key).ToArray();
                foreach (var group in groups)
                {
                    if (groups.Length > 1) lines.Add("  " + (group.Key switch
                    { RowKind.Lane => "lanes", RowKind.Check => "checks", _ => "confirming" }));
                    var ordered = sort ? group.OrderBy(RunningOrder).ThenByDescending(RunningPole).ThenBy(row => row.Name, StringComparer.Ordinal) : group.AsEnumerable();
                    foreach (var row in ordered)
                    {
                        var start = lines.Count;
                        if (fields is not null) fields[start] = OwnerConsoleGateFieldProjection.LaneFields(row);
                        lines.Add(columns.Row(row));
                        if (!failureNames || Kind(row) == RowKind.Confirming) continue;
                        lines.AddRange((row.FailingTestNames ?? []).Select(name => "     " + name));
                        if (row.SkippedTestCount > 0) lines.Add($"     ({row.SkippedTestCount} skipped, not failures)");
                        if (row.Confirmation is { } confirmation)
                            lines.AddRange(Wrap(confirmation.Line, width, "     "));
                        foreach (var reproduction in row.Reproductions ?? [])
                            lines.AddRange(Wrap(reproduction.Line, width, "     "));
                        if (fields is not null) for (var i = start; i < lines.Count; i++) fields[i] = OwnerConsoleGateFieldProjection.LaneFields(row);
                    }
                }
            }
        }
        foreach (var occupant in gate.AcceptanceOccupants ?? [])
        {
            if (occupant.LaneProgress is { } progress)
            {
                var sectionFields = fields is null ? null : new Dictionary<int, OwnerConsoleFieldSnapshot>();
                var section = Lines(progress, width, expanded, sectionFields, showLaneCount: true);
                if (fields is not null && sectionFields is not null)
                    foreach (var (index, value) in sectionFields) fields[lines.Count + index] = value;
                lines.AddRange(section);
            }
            else if (occupant.Kind == OwnerConsoleAcceptanceOccupantKind.MainVerification &&
                (gate.Live || gate.ConcurrentRuns is { Count: > 1 }))
            {
                lines.Add("GATE " + occupant.Header);
            }
        }
        foreach (var other in gate.OtherLiveGates ?? [])
        {
            if (fields is not null) fields[lines.Count] = new OwnerConsoleGateFieldProjection(other).FieldSnapshot();
            lines.Add($"ALSO ON HOST  gate {other.Kind} {Members(other)} {(int)other.Elapsed.TotalMinutes}m");
        }
        foreach (var run in gate.HostActivity ?? [])
        {
            if (fields is not null) fields[lines.Count] = OwnerConsoleFieldSnapshot.Create(run.GoalId + "/" + run.Attempt,
                new("goal", "Goal ID", run.GoalId), new("label", "Label", run.Label), new("started", "Started at", run.StartedAt.ToString("O")),
                new("age", "Age", run.Age.ToString("c")), new("attempt", "Attempt", run.Attempt));
            lines.Add($"ALSO ON HOST  {run.GoalId[..Math.Min(8, run.GoalId.Length)]} evidence" +
                (run.Label.Length == 0 ? "" : " (" + run.Label + ")") + $" {(int)run.Age.TotalMinutes}m");
        }
        return lines.Select(line => Fit(Ascii(line), width)).ToArray();
    }

    private static RowKind Kind(OwnerConsoleGateLane row) => row.IsAttribution ? RowKind.Confirming :
        row.Name.EndsWith(" [trusted main baseline]", StringComparison.Ordinal) ? RowKind.Baseline :
        (row.IsScheduled ?? row.IsManifestLane) ? RowKind.Lane : RowKind.Check;
    private static bool Failed(OwnerConsoleGateLane row) => row.State == OwnerConsoleGateLaneState.Done && row.Outcome == "failed";
    private static bool Passed(OwnerConsoleGateLane row) => row.State == OwnerConsoleGateLaneState.Cached ||
        row.State == OwnerConsoleGateLaneState.Done && row.Outcome == "passed";
    private static int BaselineOrder(OwnerConsoleGateLane row) => Failed(row) ? 0 : row.State switch
    { OwnerConsoleGateLaneState.Running => 1, OwnerConsoleGateLaneState.Queued => 2, _ => 3 };
    private static int RunningOrder(OwnerConsoleGateLane row) => row.MedianSeconds is not > 0 ? 2 : row.Elapsed.TotalSeconds > row.MedianSeconds ? 0 : 1;
    private static double RunningPole(OwnerConsoleGateLane row) => RunningOrder(row) switch
    { 0 => row.Elapsed.TotalSeconds - row.MedianSeconds!.Value, 1 => row.MedianSeconds!.Value - row.Elapsed.TotalSeconds, _ => row.Elapsed.TotalSeconds };
    private static string Counts(params (int Count, string Label)[] counts) => string.Join(", ", counts.Where(item => item.Count > 0).Select(item => $"{item.Count} {item.Label}"));
    private static string Members(OwnerConsoleGateProgress gate) => string.Join("+", gate.Members.Take(3).Select(member => member.Id[..Math.Min(8, member.Id.Length)])) +
        (gate.Members.Count > 3 ? "+" + (gate.Members.Count - 3) : "");
    private static string Ascii(string value) => new(value.Select(c => c is >= ' ' and <= '~' || c == '…' ? c : '?').ToArray());
    private static string Fit(string value, int width) => value.Length <= width ? value : value[..(width - 1)] + "…";
    private static IEnumerable<string> Wrap(string value, int width, string indent = "")
    {
        indent = indent[..Math.Min(indent.Length, width - 1)];
        var available = width - indent.Length;
        while (value.Length > available)
        {
            var split = value.LastIndexOf(' ', available, available + 1);
            if (split <= 0) split = available;
            yield return indent + value[..split];
            value = value[split..].TrimStart();
        }
        if (value.Length > 0) yield return indent + value;
    }
    private static string Bar(double fraction)
    {
        var filled = double.IsFinite(fraction) ? (int)Math.Floor(Math.Clamp(fraction, 0, 1) * 10) : 0;
        return "[" + new string('#', filled) + new string('-', 10 - filled) + "]";
    }

    private sealed class Columns
    {
        private readonly int _name, _elapsed, _median, _location, _outcome;
        internal Columns(OwnerConsoleGateLane[] rows, int width)
        {
            int Max(Func<OwnerConsoleGateLane, string> value) => rows.Select(row => value(row).Length).DefaultIfEmpty(0).Max();
            _elapsed = Max(Elapsed); _median = Max(Median); _location = Max(row => row.Location); _outcome = Max(Outcome);
            var fixedWidth = 3 + 2 + _elapsed + 3 + _median + 2 + _location + 2 + _outcome;
            _name = Math.Max(12, Math.Min(Math.Min(33, Max(Name)), width - fixedWidth));
        }
        internal string Row(OwnerConsoleGateLane row) =>
            $" {OwnerConsoleGateFormatter.Marker(row)} {Fit(Ascii(Name(row)), _name).PadRight(_name)}  {Elapsed(row).PadLeft(_elapsed)} / {Median(row).PadRight(_median)}  {Ascii(row.Location).PadRight(_location)}  {Outcome(row).PadRight(_outcome)}".TrimEnd();
        private static string Name(OwnerConsoleGateLane row) => row.IsAttribution ? OwnerConsoleGateFormatter.AttributionName(row) : row.Name;
        private static string Elapsed(OwnerConsoleGateLane row) => row.State is OwnerConsoleGateLaneState.Planned or OwnerConsoleGateLaneState.Queued or OwnerConsoleGateLaneState.Skipped ? "-" : ((int)row.Elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s";
        private static string Median(OwnerConsoleGateLane row) => row.MedianSeconds is { } seconds ? seconds.ToString("0.#", CultureInfo.InvariantCulture) + "s" : "?";
        private static string Outcome(OwnerConsoleGateLane row) => row.State switch
        {
            OwnerConsoleGateLaneState.Running => Bar(row.MedianSeconds is > 0 ? row.Elapsed.TotalSeconds / row.MedianSeconds.Value : 0) +
                (row.QuietSeconds is > 300 ? $" quiet {(int)(row.QuietSeconds.Value / 60)}m" : ""),
            OwnerConsoleGateLaneState.Done => row.Outcome is "passed" or "failed" ? row.Outcome : "done",
            OwnerConsoleGateLaneState.Cached => "cached", OwnerConsoleGateLaneState.Queued => "",
            OwnerConsoleGateLaneState.Planned => "planned / unobserved",
            OwnerConsoleGateLaneState.Skipped => "skipped: " + row.SkipReason,
            _ => throw new ArgumentOutOfRangeException(nameof(row))
        };
    }
}
