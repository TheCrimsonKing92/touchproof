using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.GateLaunchSummaryTotals;
using static Mcg.AgentOrchestrator.App.Orchestration.RoutineGateLaunchWindow;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsTrendCommand
{
    private const string TrendSchema = "mcg.gate-stats-trend";
    private const int TrendSchemaVersion = 1;
    private const string AdoptionEvent = "FLEET_BUILD_ADOPTED";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory,
        string conductEventsLogPath, TextWriter output, TextWriter error, TimeProvider? clock = null,
        string? repositoryDirectory = null)
    {
        var (since, windowSize, json) = ParseOptions(args);
        var events = ReadConductEvents(conductEventsLogPath).OrderBy(item => item.At).ToArray();
        var periods = new List<Adoption>();
        foreach (var adoption in events.OfType<Adoption>())
            if (!string.Equals(periods.LastOrDefault()?.Commit, adoption.Commit, StringComparison.OrdinalIgnoreCase))
                periods.Add(adoption);

        var summaryRoots = SummaryRoots(orchestratorDirectory, repositoryDirectory);
        var gates = ReadRoutineGates(orchestratorDirectory, summaryRoots, since, (source, issue) => Warn(error, source, issue))
            .OrderBy(gate => gate.StartedAt).ThenBy(gate => gate.Identity, StringComparer.Ordinal).ToArray();
        var runs = ReadFullVerifications(events.OfType<FullEvent>(), summaryRoots, since, error);
        var gatesByPeriod = gates.ToLookup(gate => Attribute(periods, gate.StartedAt, gate.Identity));
        var runsByPeriod = runs.ToLookup(run => Attribute(periods, run.StartedAt, run.Report.AttemptId));
        var firstPeriod = since is { } boundary ? Math.Max(0, PeriodAt(periods, boundary)) : 0;
        var builds = periods.Skip(firstPeriod).Select((period, i) =>
            new BuildRow(period.Commit, Utc(period.At), Summarize(gatesByPeriod[i + firstPeriod]),
                runsByPeriod[i + firstPeriod].Select(run => run.Report).ToArray())).ToArray();
        WindowRow? window = null;
        if (windowSize is { } size)
        {
            var windowGates = gates.TakeLast(size).ToArray();
            window = new WindowRow(size, windowGates.Length, Summarize(windowGates));
        }
        var payload = new Payload(new(since is { } time ? Utc(time) : null, windowSize), builds, window);

        if (json)
            output.WriteLine(AgentReadEnvelope.Serialize(TrendSchema, TrendSchemaVersion, payload, JsonOptions, clock));
        else
            Print(payload, output);
    }

    private static (DateTimeOffset? Since, int? Window, bool Json) ParseOptions(IReadOnlyList<string> args)
    {
        DateTimeOffset? since = null;
        int? window = null;
        var json = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i];
            if (!seen.Add(flag)) throw Usage($"Duplicate option {flag}.");
            switch (flag)
            {
                case "--since":
                    if (++i == args.Count || !TryTime(args[i], out var time))
                        throw Usage("--since requires an ISO 8601 timestamp with Z or an explicit offset.");
                    since = time;
                    break;
                case "--window":
                    if (++i == args.Count || !int.TryParse(args[i], NumberStyles.None, Invariant, out var size) || size <= 0)
                        throw Usage("--window requires a positive integer.");
                    window = size;
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw Usage($"Unknown gate-stats trend option {flag}.");
            }
        }
        return (since, window, json);
    }

    private static IEnumerable<ConductEvent> ReadConductEvents(string log)
    {
        var seen = new HashSet<ConductEvent>();
        foreach (var path in ConductEventLogGenerations.OldestFirst(log, DateTimeOffset.MinValue))
        {
            var lineNumber = 0;
            foreach (var line in ConductEventLogGenerations.ReadFileLines(path))
            {
                lineNumber++;
                if (!line.Contains(AdoptionEvent, StringComparison.Ordinal) &&
                    !line.Contains(MainFullVerificationCoordinator.Event, StringComparison.Ordinal)) continue;
                if (ParseConductEvent(line, $"{path}:{lineNumber}") is { } item && seen.Add(item))
                    yield return item;
            }
        }
    }

    private static ConductEvent? ParseConductEvent(string line, string source)
    {
        using var document = ParseJson(line, source);
        var root = document.RootElement;
        var detail = JsonString(root, "detail");
        if (detail is null) throw BadRecord(source, "expected a conduct event detail");
        var adopted = IsEvent(detail, AdoptionEvent);
        if (!adopted && !IsEvent(detail, MainFullVerificationCoordinator.Event))
            return null;

        var fields = Fields(detail);
        var outcome = fields.GetValueOrDefault("result", string.Empty);
        if (!adopted && outcome is not ("started" or "passed" or "failed" or
            MainFullVerificationResult.PassedWithUnconfirmed or "incomplete" or "interrupted"))
            return null;
        var commit = fields.GetValueOrDefault("commit");
        if (commit is null || commit.Length == 0 || !commit.All(Uri.IsHexDigit) ||
            !TryTime(JsonString(root, "timestamp"), out var at))
            throw BadRecord(source, "expected a commit and an ISO 8601 event timestamp");
        if (adopted) return new Adoption(at, commit);
        if (outcome == "started") return new FullEvent(at, commit, outcome, at);
        if (ReadNumber(fields.GetValueOrDefault("durationSeconds")) is not { } seconds ||
            seconds > at.UtcTicks / (decimal)TimeSpan.TicksPerSecond)
            throw BadRecord(source, "expected a valid full-verification durationSeconds");
        return new FullEvent(at, commit, outcome, at.ToUniversalTime().AddTicks(-(long)(seconds * TimeSpan.TicksPerSecond)));
    }

    private static IEnumerable<FullRun> ReadFullVerifications(IEnumerable<FullEvent> events, IReadOnlySet<string> summaryRoots,
        DateTimeOffset? since, TextWriter error)
    {
        var intervals = FullIntervals(events).Where(run => since is null || run.Start >= since).OrderBy(run => run.Start).ToArray();
        if (intervals.Length == 0) yield break;
        var artifacts = summaryRoots.SelectMany(root => ReadOperatorArtifacts(Path.Combine(root, "operator"))).ToArray();
        foreach (var interval in intervals)
        {
            var matches = artifacts.Where(artifact => artifact.StartedAt >= interval.ArtifactStart && artifact.StartedAt <= interval.End)
                .Take(2).ToArray();
            var artifact = matches.Length == 1 ? matches[0] : null;
            var id = artifact?.Id ?? $"{MainFullVerificationRunner.RunId(interval.Commit)}@{Utc(interval.Start)}";
            if (matches.Length > 1) Warn(error, id, "multiple operator attempts match the full-verification interval");
            var launches = ReadLaunches(artifact?.Summaries ?? [], id, (source, issue) => Warn(error, source, issue));
            var partial = interval.Outcome is "running" or "interrupted" or "incomplete" ||
                launches.Total is null || launches.Git is null || artifact is { MissingSummary: true };
            yield return new FullRun(interval.Start,
                new(id, Utc(interval.Start), interval.Outcome, launches.Total, launches.Git, partial));
        }
    }

    private static IEnumerable<FullInterval> FullIntervals(IEnumerable<FullEvent> events)
    {
        var starts = new Dictionary<string, FullEvent>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in events)
        {
            if (item.Outcome == "started")
            {
                if (starts.TryGetValue(item.Commit, out var earlier))
                    yield return new(earlier.Commit, earlier.At, earlier.At, item.At, "running");
                starts[item.Commit] = item;
                continue;
            }
            var start = starts.Remove(item.Commit, out var recorded) ? recorded.At : item.EstimatedStart;
            // Publication of the start event and initialization of the verifier can overlap.
            var artifactStart = item.EstimatedStart < start ? item.EstimatedStart : start;
            yield return new(item.Commit, start, artifactStart, item.At, item.Outcome);
        }
        foreach (var start in starts.Values)
            yield return new(start.Commit, start.At, start.At, DateTimeOffset.MaxValue, "running");
    }

    private static int Attribute(List<Adoption> periods, DateTimeOffset start, string identity)
    {
        var index = PeriodAt(periods, start);
        return index >= 0 ? index : throw BadRecord(identity,
            $"missing FLEET_BUILD_ADOPTED history at or before {Utc(start)}; restore the conduct event logs or use --since to start later");
    }

    private static int PeriodAt(List<Adoption> periods, DateTimeOffset time) => periods.FindLastIndex(period => period.At <= time);

    private static RoutineStats Summarize(IEnumerable<RoutineGate> gates)
    {
        var all = gates.ToArray();
        var solo = all.Where(gate => !gate.Train).ToArray();
        var train = all.Where(gate => gate.Train).ToArray();
        var total = all.Select(gate => gate.TotalMs).Order().ToArray();
        var longest = all.Select(gate => gate.LongestLaneMs).OfType<decimal>().Order().ToArray();
        return new(solo.Length, train.Length,
            new(Minutes(Median(total)), Minutes(P90(total)), total.Length),
            new(Minutes(Median(longest)), longest.Length),
            new(LaunchMedian(solo, launch => launch.Git), LaunchMedian(train, launch => launch.Git)),
            new(LaunchMedian(solo, launch => launch.Total), LaunchMedian(train, launch => launch.Total)));
    }

    private static MedianMetric LaunchMedian(IEnumerable<RoutineGate> gates, Func<Launches, decimal?> select)
    {
        var values = gates.Select(gate => select(gate.Launches)).OfType<decimal>().Order().ToArray();
        return new(Median(values), values.Length);
    }

    private static decimal? P90(decimal[] values) =>
        values.Length == 0 ? null : values[(int)Math.Ceiling(values.Length * 0.9m) - 1];

    // Retain the scale of the display value when the decimal is written as a JSON number.
    private static decimal? Minutes(decimal? milliseconds) => milliseconds is { } value
        ? decimal.Parse((value / 60_000).ToString("F3", Invariant), Invariant) : null;

    private static void Print(Payload payload, TextWriter output)
    {
        const string unavailable = "unavailable";
        output.WriteLine($"filters\tsince={payload.Filters.Since ?? unavailable}\twindow={payload.Filters.Window?.ToString(Invariant) ?? unavailable}");
        for (var i = 0; i < payload.Builds.Length; i++)
        {
            var row = payload.Builds[i];
            var ordinal = (i + 1).ToString(Invariant);
            output.WriteLine($"build={ordinal}\tcommit={row.Commit}\tadopted_at={row.AdoptedAt}\t{RoutineCells(row)}");
            foreach (var run in row.FullVerifications)
                output.WriteLine($"full_verification\tbuild={ordinal}\tattempt={run.AttemptId}\tstarted_at={run.StartedAt}\toutcome={run.Outcome}\t" +
                    $"total_launches={Value(run.TotalLaunches)}\tgit_launches={Value(run.GitLaunches)}\tpartial={(run.Partial ? "true" : "false")}");
        }
        if (payload.Window is { } window)
            output.WriteLine(FormattableString.Invariant($"window\trequested={window.Requested}\tactual={window.Actual}\t{RoutineCells(window)}"));
    }

    private static string RoutineCells(RoutineStats stats) => string.Join('\t',
        FormattableString.Invariant($"solo={stats.SoloCount}\ttrain={stats.TrainCount}"),
        $"total_min_median={Value(stats.TotalMinutes.Median)}\ttotal_min_p90={Value(stats.TotalMinutes.P90)}",
        FormattableString.Invariant($"total_samples={stats.TotalMinutes.Samples}"),
        MetricCells("longest_lane_min_median", "longest_lane_samples", stats.LongestLaneMinutes),
        LaunchCells("git_launches", stats.GitLaunches), LaunchCells("total_launches", stats.TotalLaunches));

    private static string LaunchCells(string name, LaunchSplit split) => string.Join('\t',
        MetricCells(name + "_solo_median", name + "_solo_samples", split.Solo),
        MetricCells(name + "_train_median", name + "_train_samples", split.Train));

    private static string MetricCells(string median, string samples, MedianMetric metric) =>
        FormattableString.Invariant($"{median}={Value(metric.Median)}\t{samples}={metric.Samples}");

    private static string Value(decimal? value) => value?.ToString(Invariant) ?? "unavailable";
    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("O", Invariant);
    private static bool IsEvent(string detail, string name) =>
        detail == name || detail.StartsWith(name + " ", StringComparison.Ordinal);

    private static ArgumentException Usage(string issue) => new($"{issue} {CliCommandHelp.GateStatsUsage}");
    private static void Warn(TextWriter error, string source, string issue) =>
        error.WriteLine($"gate-stats trend: {source}: {issue}.");

    private abstract record ConductEvent(DateTimeOffset At, string Commit);
    private sealed record Adoption(DateTimeOffset At, string Commit) : ConductEvent(At, Commit);
    private sealed record FullEvent(DateTimeOffset At, string Commit, string Outcome, DateTimeOffset EstimatedStart) : ConductEvent(At, Commit);
    private sealed record FullInterval(string Commit, DateTimeOffset Start, DateTimeOffset ArtifactStart, DateTimeOffset End, string Outcome);
    private sealed record FullRun(DateTimeOffset StartedAt, FullVerification Report);
    private sealed record FullVerification(string AttemptId, string StartedAt, string Outcome, decimal? TotalLaunches, decimal? GitLaunches, bool Partial);
    private sealed record Filters(string? Since, int? Window);
    private sealed record Payload(Filters Filters, BuildRow[] Builds, WindowRow? Window);
    private sealed record MedianMetric(decimal? Median, int Samples);
    private sealed record DurationMetric(decimal? Median, decimal? P90, int Samples);
    private sealed record LaunchSplit(MedianMetric Solo, MedianMetric Train);
    private record RoutineStats(int SoloCount, int TrainCount, DurationMetric TotalMinutes, MedianMetric LongestLaneMinutes,
        LaunchSplit GitLaunches, LaunchSplit TotalLaunches);

    private sealed record BuildRow : RoutineStats
    {
        public BuildRow(string commit, string adoptedAt, RoutineStats stats, FullVerification[] fullVerifications) : base(stats)
        {
            Commit = commit;
            AdoptedAt = adoptedAt;
            FullVerifications = fullVerifications;
        }

        public string Commit { get; }
        public string AdoptedAt { get; }
        public FullVerification[] FullVerifications { get; }
    }

    private sealed record WindowRow : RoutineStats
    {
        public WindowRow(int requested, int actual, RoutineStats stats) : base(stats)
        {
            Requested = requested;
            Actual = actual;
        }

        public int Requested { get; }
        public int Actual { get; }
    }
}
