using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GateLaunchSummaryTotals
{
    internal const string SoloAttemptDirectory = "acceptance-gate-attempts";
    internal const string SummarySuffix = ".launch-lock-summary.txt";
    internal static IReadOnlyList<string> ImageFields { get; } = ["git", "powershell", "pwsh", "icacls", "cmd", "dotnet", "other"];
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static readonly Regex Token = new(
        """(?:^| )(?<key>[A-Za-z_]+)=(?:"(?<quoted>(?:\\"|[^"])*)"|(?<plain>[^ "]+))(?= |$)""",
        RegexOptions.CultureInvariant);
    private static readonly Regex OperatorArtifact = new(
        @"\A(?<id>operator-gate-(?<time>\d{17})-[0-9a-f]{32})(?:\.|\z)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static Launches ReadLaunches(IEnumerable<string> files, string identity, Action<string, string> warn)
    {
        var paths = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) warn(identity, "launch-lock summaries unavailable");
        var totals = paths.Select(path => ReadLaunchFile(path, warn)).ToArray();
        return new(SumAvailable(totals.Select(item => item.Total)), SumAvailable(totals.Select(item => item.Git)));
    }

    private static Launches ReadLaunchFile(string path, Action<string, string> warn)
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
                    if (!TryParseImage(line, out var name, out var counts) || !classes.Add(name))
                        imageValid = false;
                    else
                        git = (git ?? 0) + counts[0]; // git is the first column of the shared image parser.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn(path, ex.Message);
            return new(null, null);
        }
        if (total == 0 && imageValid && classes.Count == 0) git = 0;
        if (!imageValid || git > total) git = null;
        if (total is null || git is null) warn(path, "total and/or git launch count unavailable");
        return new(total, git);
    }

    internal static bool TryParseImage(string line, out string name, out long[] counts)
    {
        name = "";
        counts = new long[ImageFields.Count];
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens[0] != "LAUNCH_LOCK_BY_IMAGE") return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in tokens.Skip(1))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0 || separator == token.Length - 1 || token.Any(char.IsWhiteSpace)) return false;
            var field = token[..separator];
            // Only required fields participate in validation; future metadata is ignored.
            if (field is "pid" or "class" || ImageFields.Contains(field, StringComparer.Ordinal))
                if (!fields.TryAdd(field, token[(separator + 1)..])) return false;
        }
        if (!fields.TryGetValue("pid", out var pid) ||
            !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !fields.TryGetValue("class", out var className)) return false;
        for (var i = 0; i < ImageFields.Count; i++)
            if (!fields.TryGetValue(ImageFields[i], out var count) || !CostGoalLaunchSampleReader.Count(count, out counts[i]))
                return false;
        name = className;
        return true;
    }

    private static decimal? SumAvailable(IEnumerable<decimal?> counts)
    {
        var values = counts.ToArray();
        return values.Length > 0 && values.All(value => value.HasValue) ? values.Sum() : null;
    }

    internal static IEnumerable<OperatorAttempt> ReadOperatorArtifacts(string directory)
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

    internal static HashSet<string> SummaryRoots(string orchestratorDirectory, string? repositoryDirectory)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(Path.Combine(orchestratorDirectory, SoloAttemptDirectory))
        };
        // Generated prefixes are repository-local even when project state is elsewhere.
        if (repositoryDirectory is not null)
            roots.Add(Path.GetFullPath(Path.Combine(repositoryDirectory, ".orchestrator", SoloAttemptDirectory)));
        return roots;
    }

    private static long? ReadCount(string? text) =>
        long.TryParse(text, NumberStyles.None, Invariant, out var number) ? number : null;

    internal static Dictionary<string, string> Fields(string line)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match token in Token.Matches(line))
            fields.TryAdd(token.Groups["key"].Value, token.Groups["quoted"] is { Success: true } quoted
                ? quoted.Value.Replace("\\\"", "\"", StringComparison.Ordinal) : token.Groups["plain"].Value);
        return fields;
    }

    internal sealed record OperatorAttempt(string Id, DateTimeOffset StartedAt, string[] Summaries, bool MissingSummary);
    internal sealed record Launches(decimal? Total, decimal? Git);
}
