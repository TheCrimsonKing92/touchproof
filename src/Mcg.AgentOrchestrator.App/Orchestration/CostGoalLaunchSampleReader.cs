using System.Globalization;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CostGoalLaunchSampleReader
{
    internal const string ClassMarker = "LAUNCH_LOCK_BY_CLASS";
    private const string SummarySuffix = ".launch-lock-summary.txt";
    private static readonly Regex SummaryFile = new(
        @"^(?<attempt>.+-(?<time>\d{17})-[0-9a-f]{32})\.(?<lane>.+)\.launch-lock-summary\.txt$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal readonly record struct SummaryEntry(string Path, string Attempt, DateTimeOffset Time);
    internal readonly record struct LaunchClassRecord(string Class, long Launches, long GitCli, decimal CreateMs,
        double? WaitTotal, double? WaitMax);

    internal static List<SummaryEntry> Discover(string attemptsDirectory, ref int skipped)
    {
        var files = new List<SummaryEntry>();
        foreach (var goal in Entries(attemptsDirectory, null, ref skipped))
            DiscoverDirectory(goal, files, ref skipped);
        return files;
    }

    private static void DiscoverDirectory(string directory, List<SummaryEntry> files, ref int skipped,
        string? attemptId = null)
    {
        var pattern = attemptId is null ? "*" + SummarySuffix : attemptId + ".*" + SummarySuffix;
        foreach (var path in Entries(directory, pattern, ref skipped))
        {
            var match = SummaryFile.Match(Path.GetFileName(path));
            if (!match.Success || !DateTimeOffset.TryParseExact(match.Groups["time"].Value, "yyyyMMddHHmmssfff",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            { skipped++; continue; }
            var attempt = match.Groups["attempt"].Value;
            if (attemptId is null || string.Equals(attempt, attemptId, StringComparison.Ordinal))
                files.Add(new(path, Path.Combine(directory, attempt), time));
        }
    }

    private static string[] Entries(string directory, string? searchPattern, ref int skipped)
    {
        try { return searchPattern is null ? Directory.GetDirectories(directory) : Directory.GetFiles(directory, searchPattern); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; return []; }
    }

    internal static string[]? ReadLines(string path)
    {
        try { return File.ReadAllLines(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static List<SummaryEntry> Discover(string gateId)
    {
        if (!Path.IsPathFullyQualified(gateId) || Path.GetDirectoryName(gateId) is not { } directory)
            return [];

        var files = new List<SummaryEntry>();
        var skipped = 0;
        DiscoverDirectory(directory, files, ref skipped, Path.GetFileName(gateId));
        return files;
    }

    internal static double? Sample(string gateId, string? className)
    {
        var hasReadableSummary = false;
        decimal launches = 0;
        foreach (var file in Discover(gateId))
        {
            if (ReadLines(file.Path) is not { } lines) continue;
            hasReadableSummary = true;
            foreach (var line in lines)
            {
                if (line.StartsWith(ClassMarker, StringComparison.Ordinal) && TryParseClass(line, out var record) &&
                    (className is null || string.Equals(record.Class, className, StringComparison.Ordinal)))
                    launches += record.Launches;
            }
        }
        return hasReadableSummary ? (double)launches : null;
    }

    internal static bool TryParseClass(string line, out LaunchClassRecord record)
    {
        record = default;
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 6 || tokens[0] != ClassMarker) return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in tokens.Skip(1))
        {
            var separator = token.IndexOf('=');
            var key = separator < 0 ? token : token[..separator];
            if (key is "wait_ms_total" or "wait_max_ms") continue;
            if (separator <= 0 || separator == token.Length - 1 ||
                !fields.TryAdd(key, token[(separator + 1)..])) return false;
        }
        if (fields.Count != 5 || !fields.TryGetValue("pid", out var pid) ||
            !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !fields.TryGetValue("class", out var className) || className.Any(char.IsWhiteSpace) ||
            !fields.TryGetValue("launches", out var count) || !Count(count, out var launches) ||
            !fields.TryGetValue("create_ms_total", out var milliseconds) ||
            !decimal.TryParse(milliseconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var createMs) ||
            !fields.TryGetValue("by_entry", out var byEntry)) return false;
        var entries = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in byEntry.Split(','))
        {
            var separator = item.IndexOf(':');
            if (separator <= 0 || !Count(item[(separator + 1)..], out var entryCount) ||
                !entries.TryAdd(item[..separator], entryCount)) return false;
        }
        if (!entries.TryGetValue("GitCli", out var git)) return false;
        record = new(className, launches, git, createMs,
            ReadMilliseconds(tokens, "wait_ms_total"), ReadMilliseconds(tokens, "wait_max_ms"));
        return true;
    }

    internal static double? ReadMilliseconds(string[] tokens, string key)
    {
        double? measurement = null;
        foreach (var token in tokens)
        {
            if (token == key) return null;
            if (token.Length <= key.Length || token[key.Length] != '=' ||
                !token.StartsWith(key, StringComparison.Ordinal)) continue;
            if (measurement.HasValue ||
                !double.TryParse(token.AsSpan(key.Length + 1), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0) return null;
            measurement = value;
        }
        return measurement;
    }

    internal static bool Count(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
