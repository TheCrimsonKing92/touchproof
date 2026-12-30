using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Reads existing evidence only. Each TRX contributes atomically, including failed tests.
internal static class GateStatsReader
{
    internal sealed record LaneObservation(int Version, string LaneName, double DurationSeconds, DateTimeOffset RecordedAt);
    internal sealed record GateAttempt(string Id, DateTimeOffset RecordedAt, IReadOnlyDictionary<string, double> Classes);
    internal sealed record TestResult(string Class, string? Test, string? Outcome, double Seconds);
    internal sealed record LaneRun(string Lane, int Run, IReadOnlyList<TestResult> Results);
    internal sealed record GateRunAttempt(string Id, DateTimeOffset RecordedAt, IReadOnlyList<LaneRun> Runs);
    private sealed record TrxFile(string Path, string Attempt, DateTimeOffset Time, string Lane,
        FinishedAttemptSummaryReader.TrxEntry? Summary = null);
    private sealed record AttemptFiles(string Key, DateTimeOffset Time, IReadOnlyList<TrxFile> Files,
        string? SummaryGoal = null);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string AttemptPattern = @"(?<attempt>.+-(?<time>\d{17})-[0-9a-f]{32})";
    private static readonly Regex AttemptId = new("^" + AttemptPattern + "$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex AttemptFile = new(
        "^" + AttemptPattern + @"\.(?<lane>.+)\.trx$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex RunSuffix = new(@"^(?<lane>.+)-run-(?<run>\d+)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static IReadOnlyList<(string Attempt, DateTimeOffset Time, string Lane, int Retry)> DiscoverWaitRuns(
        string directory, out int skipped)
    {
        var groups = DiscoverAttempts(directory, null, int.MaxValue, out skipped);
        var runs = new List<(string, DateTimeOffset, string, int)>();
        foreach (var group in groups)
        foreach (var file in group.Files)
        {
            var suffix = RunSuffix.Match(file.Lane);
            var retry = 0;
            if (suffix.Success && !int.TryParse(suffix.Groups["run"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out retry)) { skipped++; continue; }
            runs.Add((group.Key, file.Time, suffix.Success ? suffix.Groups["lane"].Value : file.Lane, retry));
        }
        return runs;
    }

    internal static IReadOnlyList<LaneObservation> ReadLaneObservations(string directory, out int skipped)
    {
        skipped = 0;
        var observations = new List<LaneObservation>();
        try
        {
            foreach (var line in SharedJsonlFile.ReadLines(Path.Combine(directory, AcceptanceLaneDurationStore.FileName)))
            {
                try
                {
                    var row = JsonSerializer.Deserialize<LaneObservation>(line, JsonOptions);
                    if (row is null || row.Version != 1 || string.IsNullOrWhiteSpace(row.LaneName) ||
                        !double.IsFinite(row.DurationSeconds) || row.DurationSeconds <= 0 || row.RecordedAt == default)
                        skipped++;
                    else observations.Add(row);
                }
                catch (JsonException) { skipped++; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        return observations;
    }

    // Reuse the same identity and run-ordinal parsing without discarding unreadable evidence.
    internal static IReadOnlyList<LaneRun> ReadAttemptRuns(string prefix, ICollection<string> problems)
    {
        var runs = new List<LaneRun>();
        try
        {
            foreach (var path in Directory.GetFiles(Path.GetDirectoryName(prefix)!, Path.GetFileName(prefix) + ".*.trx"))
            {
                var match = AttemptFile.Match(Path.GetFileName(path));
                if (!match.Success || match.Groups["attempt"].Value != Path.GetFileName(prefix)) continue;
                var lane = match.Groups["lane"].Value;
                var suffix = RunSuffix.Match(lane);
                var run = 0;
                if (suffix.Success && !int.TryParse(suffix.Groups["run"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out run))
                {
                    problems.Add($"{Path.GetFileName(path)}: invalid run ordinal");
                    continue;
                }
                var results = ReadTrx(path);
                if (results is null) problems.Add($"{Path.GetFileName(path)}: malformed or unreadable TRX");
                else runs.Add(new(suffix.Success ? suffix.Groups["lane"].Value : lane, run, results));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"{Path.GetFileName(prefix)} TRX discovery: {ex.GetType().Name}");
        }
        return runs.OrderBy(run => run.Lane, StringComparer.Ordinal).ThenBy(run => run.Run).ToArray();
    }

    internal static IReadOnlyList<GateAttempt> ReadGateAttempts(string directory, string? lane, int last, out int skipped)
    {
        var groups = DiscoverAttempts(directory, lane, last, out skipped, includeSummaries: true);
        var attempts = new List<GateAttempt>();
        foreach (var group in groups)
        {
            var totals = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var file in group.Files)
            {
                if (file.Summary is { } entry)
                {
                    // Skipped-only classes contribute zero even when their rows lacked durations.
                    foreach (var name in entry.SkippedOnlyClasses ?? [])
                        totals.TryAdd(name, 0);
                    if (entry.DurationsComplete && entry.UnattributedSeconds == 0)
                        foreach (var (name, seconds) in entry.ExecutedSecondsByClass)
                            totals[name] = totals.GetValueOrDefault(name) + seconds;
                    else if (entry.ExecutedSecondsByClass.Count != 0 || entry.UnattributedSeconds != 0 ||
                        (int.TryParse(entry.Counters.GetValueOrDefault("executed"), out var executed) && executed > 0) ||
                        (entry.SkippedOnlyClasses is not { Count: > 0 } &&
                            int.TryParse(entry.Counters.GetValueOrDefault("total"), out var total) && total > 0))
                        skipped++;
                    continue;
                }
                var results = ReadTrx(file.Path);
                if (results is null) { skipped++; continue; }
                foreach (var result in results)
                    totals[result.Class] = totals.GetValueOrDefault(result.Class) + result.Seconds;
            }
            attempts.Add(new(group.Key, group.Time, totals));
        }
        return attempts;
    }

    internal static IReadOnlyList<GateRunAttempt> ReadGateRuns(string directory, int last, out int skipped,
        IReadOnlySet<string>? tests = null)
    {
        var groups = DiscoverAttempts(directory, null, last, out skipped);
        var attempts = new List<GateRunAttempt>();
        foreach (var group in groups)
        {
            var runs = new List<LaneRun>();
            foreach (var file in group.Files)
            {
                var suffix = RunSuffix.Match(file.Lane);
                var run = 0;
                if (suffix.Success && !int.TryParse(suffix.Groups["run"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out run)) { skipped++; continue; }
                var results = ReadTrx(file.Path, tests);
                if (results is null) { skipped++; continue; }
                runs.Add(new(suffix.Success ? suffix.Groups["lane"].Value : file.Lane, run, results));
            }
            attempts.Add(new(group.Key, group.Time, runs));
        }
        return attempts;
    }

    private static IReadOnlyList<AttemptFiles> DiscoverAttempts(string directory, string? lane, int last,
        out int skipped, bool includeSummaries = false)
    {
        skipped = 0;
        var files = new List<TrxFile>();
        var summaries = new List<AttemptFiles>();
        var root = Path.Combine(directory, "acceptance-gate-attempts");
        foreach (var goal in Entries(root, true, ref skipped))
        {
            var present = includeSummaries ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
            foreach (var path in Entries(goal, false, ref skipped))
            {
                var match = AttemptFile.Match(Path.GetFileName(path));
                if (!match.Success) { skipped++; continue; }
                var id = match.Groups["attempt"].Value;
                present?.Add(id);
                var fileLane = match.Groups["lane"].Value;
                if (lane is not null && !lane.Equals(fileLane, StringComparison.OrdinalIgnoreCase)) continue;
                if (!TryReadAttemptTime(match, out var time)) { skipped++; continue; }
                files.Add(new(path, Path.Combine(goal, id), time, fileLane));
            }
            if (present is null) continue;
            var suffix = FinishedAttemptEvidenceSummary.ArtifactSuffix;
            foreach (var path in Entries(goal, false, ref skipped, "*" + suffix))
            {
                var name = Path.GetFileName(path);
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                var id = name[..^suffix.Length];
                if (!present.Add(id)) continue;
                var match = AttemptId.Match(id);
                if (!match.Success || !TryReadAttemptTime(match, out var time)) { skipped++; continue; }
                summaries.Add(new(Path.Combine(goal, id), time, [], goal));
            }
        }

        var ordered = files.GroupBy(file => file.Attempt, StringComparer.Ordinal)
            .Select(group => new AttemptFiles(group.Key, group.First().Time, group.ToArray()))
            .Concat(summaries).OrderByDescending(group => group.Time).ThenBy(group => group.Key, StringComparer.Ordinal);
        var attempts = new List<AttemptFiles>();
        foreach (var group in ordered)
        {
            if (attempts.Count >= last) break;
            if (group.SummaryGoal is not { } goal)
            {
                attempts.Add(group);
                continue;
            }

            var id = Path.GetFileName(group.Key);
            var view = FinishedAttemptSummaryReader.TryRead(goal, id);
            if (view is null) { skipped++; continue; }
            var summaryFiles = new List<TrxFile>();
            foreach (var (path, entry) in view.Trx)
            {
                // Gate stats discovers top-level TRX files only.
                if (path.Contains('/')) continue;
                var match = AttemptFile.Match(path);
                if (!match.Success || !id.Equals(match.Groups["attempt"].Value, StringComparison.OrdinalIgnoreCase)) continue;
                var fileLane = match.Groups["lane"].Value;
                if (lane is not null && !lane.Equals(fileLane, StringComparison.OrdinalIgnoreCase)) continue;
                summaryFiles.Add(new(path, group.Key, group.Time, fileLane, entry));
            }
            if (summaryFiles.Count > 0) attempts.Add(group with { Files = summaryFiles });
        }
        return attempts;
    }

    private static bool TryReadAttemptTime(Match match, out DateTimeOffset time) =>
        DateTimeOffset.TryParseExact(match.Groups["time"].Value, "yyyyMMddHHmmssfff", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out time);

    private static string[] Entries(string directory, bool directories, ref int skipped, string searchPattern = "*.trx")
    {
        try
        {
            return directories ? Directory.GetDirectories(directory) : Directory.GetFiles(directory, searchPattern);
        }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; return []; }
    }

    internal static IReadOnlyList<TestResult>? ReadTrx(string path) => ReadTrx(path, null);

    internal static IReadOnlyList<TestResult>? ReadTrx(string path, IReadOnlySet<string>? tests)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var document = XDocument.Load(stream);
            if (document.Root?.Name.LocalName != "TestRun" ||
                !document.Root.Elements().Any(element => element.Name.LocalName == "Results")) return null;
            var definitions = document.Descendants().Where(element => element.Name.LocalName == "UnitTest")
                .Where(element => element.Attribute("id") is not null)
                .GroupBy(element => (string)element.Attribute("id")!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var results = new List<TestResult>();
            foreach (var result in document.Descendants().Where(element => element.Name.LocalName == "UnitTestResult"))
            {
                if (!TimeSpan.TryParse((string?)result.Attribute("duration"), CultureInfo.InvariantCulture, out var duration) ||
                    duration < TimeSpan.Zero) return null;
                definitions.TryGetValue((string?)result.Attribute("testId") ?? "", out var definition);
                var identity = AcceptanceTrxTestIdentityResolver.Resolve(result, definition);
                var name = definition?.Descendants().FirstOrDefault(element => element.Name.LocalName == "TestMethod")
                    ?.Attribute("className")?.Value.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    var selector = identity is null ? "" : AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity);
                    var separator = selector.LastIndexOf('.');
                    if (separator <= 0) return null;
                    name = selector[..separator];
                }
                // Validate every row before filtering so excluded tests cannot hide a malformed file.
                if (tests is null || (identity is not null && tests.Contains(identity)))
                    results.Add(new(name, identity, (string?)result.Attribute("outcome"), duration.TotalSeconds));
            }
            return results;
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { return null; }
    }
}
