using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsTrendCommand
{
    private const string TrendSchema = "mcg.gate-stats-trend";
    private const int TrendSchemaVersion = 1;
    private const string AdoptionEvent = "FLEET_BUILD_ADOPTED";
    private const string SoloAttemptDirectory = "acceptance-gate-attempts";
    private const string AttemptSuffix = ".attempt.json";
    private const string SummarySuffix = ".launch-lock-summary.txt";
    private const string HeartbeatSuffix = ".gate-heartbeat.json";
    private const int MinimumRoutineMilliseconds = 300_000;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex IsoTime = new(
        @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex Token = new(
        """(?:^| )(?<key>[A-Za-z_]+)=(?:"(?<quoted>(?:\\"|[^"])*)"|(?<plain>[^ "]+))(?= |$)""",
        RegexOptions.CultureInvariant);
    private static readonly Regex OperatorArtifact = new(
        @"\A(?<id>operator-gate-(?<time>\d{17})-[0-9a-f]{32})(?:\.|\z)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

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

        var soloRoot = Path.GetFullPath(Path.Combine(orchestratorDirectory, SoloAttemptDirectory));
        var groupedRoot = Path.Combine(orchestratorDirectory, "grouped-gate-attempts");
        var summaryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { soloRoot };
        // The verifier's generated prefixes are repository-local even when project state is elsewhere.
        if (repositoryDirectory is not null)
            summaryRoots.Add(Path.GetFullPath(Path.Combine(repositoryDirectory, ".orchestrator", SoloAttemptDirectory)));
        var gates = ReadRoutineGates(soloRoot, groupedRoot, summaryRoots, since, error)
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

    private static IEnumerable<RoutineGate> ReadRoutineGates(string soloRoot, string groupedRoot,
        IReadOnlySet<string> summaryRoots, DateTimeOffset? since, TextWriter error)
    {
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
            if (lane is null) Warn(error, identity, "longest_lane_ms unavailable");
            var prefixes = train && breakdown.Value.Prefixes.Length > 0 ? breakdown.Value.Prefixes : [prefix];
            var launches = ReadLaunches(prefixes.SelectMany(SummaryFiles), identity, error);
            yield return new RoutineGate(identity, start, train, total.Value, lane, launches);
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

    private static Launches ReadLaunches(IEnumerable<string> files, string identity, TextWriter error)
    {
        var paths = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) Warn(error, identity, "launch-lock summaries unavailable");
        var totals = paths.Select(path => ReadLaunchFile(path, error)).ToArray();
        return new(SumAvailable(totals.Select(item => item.Total)), SumAvailable(totals.Select(item => item.Git)));
    }

    private static Launches ReadLaunchFile(string path, TextWriter error)
    {
        decimal? total = null;
        decimal? git = null;
        var summarySeen = false;
        var imageValid = true;
        var classes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in ConductEventLogGenerations.ReadFileLines(path))
            {
                if (line.StartsWith("LAUNCH_LOCK_SUMMARY ", StringComparison.Ordinal))
                {
                    total = summarySeen ? null : ReadCount(Fields(line).GetValueOrDefault("launches"));
                    summarySeen = true;
                }
                else if (line.StartsWith("LAUNCH_LOCK_BY_IMAGE ", StringComparison.Ordinal))
                {
                    if (!CliGateStatsLaunchesCommand.TryParseImage(line, out var name, out var counts) || !classes.Add(name))
                        imageValid = false;
                    else
                        git = (git ?? 0) + counts[0]; // git is the first column of the shared image parser.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(error, path, ex.Message);
            return new(null, null);
        }
        if (total == 0 && imageValid && classes.Count == 0) git = 0;
        if (!imageValid || git > total) git = null;
        if (total is null || git is null) Warn(error, path, "total and/or git launch count unavailable");
        return new(total, git);
    }

    private static decimal? SumAvailable(IEnumerable<decimal?> counts)
    {
        var values = counts.ToArray();
        return values.Length > 0 && values.All(value => value.HasValue) ? values.Sum() : null;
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
            var launches = ReadLaunches(artifact?.Summaries ?? [], id, error);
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

    private static IEnumerable<OperatorAttempt> ReadOperatorArtifacts(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        var groups = Directory.EnumerateFiles(directory, "operator-gate-*")
            .Select(path => (Path: path, Match: OperatorArtifact.Match(Path.GetFileName(path))))
            .Where(item => item.Match.Success).GroupBy(item => item.Match.Groups["id"].Value, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (!DateTimeOffset.TryParseExact(group.First().Match.Groups["time"].Value, "yyyyMMddHHmmssfff",
                    Invariant, DateTimeStyles.AssumeUniversal, out var start))
                continue;
            var files = group.Select(item => item.Path).ToArray();
            var summaries = files.Where(path => path.EndsWith(SummarySuffix, StringComparison.OrdinalIgnoreCase)).ToArray();
            var summaryStems = summaries.Select(path => path[..^SummarySuffix.Length]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = files.Any(path => path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase) && !summaryStems.Contains(path[..^4]));
            yield return new OperatorAttempt(group.Key, start, summaries, missing);
        }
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

    private static decimal? Median(decimal[] values) => values.Length switch
    {
        0 => null,
        var count when count % 2 == 0 => (values[count / 2 - 1] + values[count / 2]) / 2,
        var count => values[count / 2]
    };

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
    private static bool TryTime(string? text, out DateTimeOffset time)
    {
        time = default;
        return text is not null && IsoTime.IsMatch(text) &&
            DateTimeOffset.TryParse(text, Invariant, DateTimeStyles.None, out time);
    }

    private static decimal? ReadNumber(string? text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, Invariant, out var number) ? number : null;

    private static decimal? ReadMilliseconds(string? text) =>
        ReadNumber(text) is { } value && value <= (decimal)TimeSpan.MaxValue.TotalMilliseconds ? value : null;

    private static long? ReadCount(string? text) =>
        long.TryParse(text, NumberStyles.None, Invariant, out var number) ? number : null;

    private static bool IsEvent(string detail, string name) =>
        detail == name || detail.StartsWith(name + " ", StringComparison.Ordinal);

    private static Dictionary<string, string> Fields(string line)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match token in Token.Matches(line))
            fields.TryAdd(token.Groups["key"].Value, token.Groups["quoted"] is { Success: true } quoted
                ? quoted.Value.Replace("\\\"", "\"", StringComparison.Ordinal) : token.Groups["plain"].Value);
        return fields;
    }

    private static JsonDocument ParseJson(string json, string source)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException exception) { throw BadRecord(source, exception.Message); }
    }

    private static string? JsonString(JsonElement root, string name)
        => JsonField(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static JsonElement? JsonField(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static InvalidOperationException BadRecord(string source, string issue) =>
        new($"gate-stats trend: {source}: {issue}.");
    private static ArgumentException Usage(string issue) => new($"{issue} {CliCommandHelp.GateStatsUsage}");
    private static void Warn(TextWriter error, string source, string issue) =>
        error.WriteLine($"gate-stats trend: {source}: {issue}.");

    private abstract record ConductEvent(DateTimeOffset At, string Commit);
    private sealed record Adoption(DateTimeOffset At, string Commit) : ConductEvent(At, Commit);
    private sealed record FullEvent(DateTimeOffset At, string Commit, string Outcome, DateTimeOffset EstimatedStart) : ConductEvent(At, Commit);
    private sealed record FullInterval(string Commit, DateTimeOffset Start, DateTimeOffset ArtifactStart, DateTimeOffset End, string Outcome);
    private sealed record OperatorAttempt(string Id, DateTimeOffset StartedAt, string[] Summaries, bool MissingSummary);
    private sealed record Launches(decimal? Total, decimal? Git);
    private sealed record RoutineGate(string Identity, DateTimeOffset StartedAt, bool Train, decimal TotalMs, decimal? LongestLaneMs, Launches Launches);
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
