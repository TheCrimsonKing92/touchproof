using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

// Reads the bounded class attribution emitted at host teardown; retries count as real launches.
internal static class CliGateStatsLaunchesCommand
{
    private static readonly string[] ImageFields = ["git", "powershell", "pwsh", "icacls", "cmd", "dotnet", "other"];
    private static readonly Regex SummaryFile = new(
        @"^(?<attempt>.+-(?<time>\d{17})-[0-9a-f]{32})\.(?<lane>.+)\.launch-lock-summary\.txt$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory, TextWriter output)
    {
        var flags = new Dictionary<string, int>(StringComparer.Ordinal);
        var bySite = false;
        var byShape = false;
        var byImage = false;
        var scannerDeclines = false;
        string? classFilter = null;
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i];
            if (flag == "--by-image")
            {
                if (byImage) throw new ArgumentException(CliCommandHelp.GateStatsUsage);
                byImage = true;
                continue;
            }
            if (flag == "--by-site")
            {
                if (bySite) throw new ArgumentException(CliCommandHelp.GateStatsUsage);
                bySite = true;
                continue;
            }
            if (flag == "--by-shape")
            {
                if (byShape) throw new ArgumentException(CliCommandHelp.GateStatsUsage);
                byShape = true;
                continue;
            }
            if (flag == "--scanner-declines")
            {
                if (scannerDeclines) throw new ArgumentException(CliCommandHelp.GateStatsUsage);
                scannerDeclines = true;
                continue;
            }
            if (flag == "--class")
            {
                if (classFilter is not null || ++i >= args.Count || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException(CliCommandHelp.GateStatsUsage);
                classFilter = args[i];
                continue;
            }
            if (flag is not ("--last" or "--top") || ++i >= args.Count ||
                !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value <= 0 || !flags.TryAdd(flag, value))
                throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        }
        if (classFilter is not null && !bySite && !byShape) throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        if ((byImage && (bySite || byShape)) || (bySite && byShape) ||
            (scannerDeclines && (bySite || byShape || byImage)))
            throw new ArgumentException(CliCommandHelp.GateStatsUsage);

        var skipped = 0;
        var attemptsDirectory = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts");
        var files = new List<(string Path, string Attempt, DateTimeOffset Time)>();
        foreach (var goal in Entries(attemptsDirectory, true, ref skipped))
        foreach (var path in Entries(goal, false, ref skipped))
        {
            var match = SummaryFile.Match(Path.GetFileName(path));
            if (!match.Success || !DateTimeOffset.TryParseExact(match.Groups["time"].Value, "yyyyMMddHHmmssfff",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            { skipped++; continue; }
            files.Add((path, Path.Combine(goal, match.Groups["attempt"].Value), time));
        }

        var attempts = files.GroupBy(file => file.Attempt, StringComparer.Ordinal)
            .OrderByDescending(group => group.First().Time).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Take(flags.GetValueOrDefault("--last", 10)).ToArray();
        var attemptWaits = attempts.ToDictionary(attempt => attempt.Key, _ => new AttemptWait(), StringComparer.Ordinal);
        var totals = new Dictionary<string, ClassTotal>(StringComparer.Ordinal);
        var siteTotals = new Dictionary<(string Site, string Git), long>();
        // Decimal keeps sums exact even when several valid Int64 fields exceed Int64 in aggregate.
        var shapeTotals = new Dictionary<(string Site, string Git, string Shape), decimal>();
        var imageTotals = new Dictionary<string, decimal[]>(StringComparer.Ordinal);
        var declineTotals = new Dictionary<(string Site, string Reason), decimal>();
        foreach (var attempt in attempts)
        foreach (var file in attempt)
        {
            // Read atomically: an unreadable file contributes no partial totals.
            string[] lines;
            try { lines = File.ReadAllLines(file.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                attemptWaits[attempt.Key].Add(line: null);
                skipped++;
                continue;
            }
            var hasSummary = false;
            foreach (var line in lines)
            {
                if (line.StartsWith("LAUNCH_LOCK_SUMMARY ", StringComparison.Ordinal) || line == "LAUNCH_LOCK_SUMMARY")
                {
                    hasSummary = true;
                    attemptWaits[attempt.Key].Add(line);
                    continue;
                }
                if (byImage)
                {
                    if (!line.StartsWith("LAUNCH_LOCK_BY_IMAGE", StringComparison.Ordinal)) continue;
                    if (!TryParseImage(line, out var imageClass, out var counts))
                    { skipped++; continue; }
                    if (!imageTotals.TryGetValue(imageClass, out var images))
                        imageTotals.Add(imageClass, images = new decimal[ImageFields.Length]);
                    for (var i = 0; i < counts.Length; i++) images[i] += counts[i];
                    continue;
                }
                if (bySite)
                {
                    if (!line.StartsWith("LAUNCH_LOCK_BY_SITE", StringComparison.Ordinal)) continue;
                    if (!TryParseSite(line, out var className, out var site, out var subcommand, out var count))
                    { skipped++; continue; }
                    if (classFilter is null || string.Equals(classFilter, className, StringComparison.Ordinal))
                        siteTotals[(site, subcommand)] = siteTotals.GetValueOrDefault((site, subcommand)) + count;
                    continue;
                }
                if (byShape)
                {
                    if (!line.StartsWith("LAUNCH_LOCK_BY_SHAPE", StringComparison.Ordinal)) continue;
                    if (!TryParseShape(line, out var className, out var key, out var count))
                    { skipped++; continue; }
                    if (classFilter is null || string.Equals(classFilter, className, StringComparison.Ordinal))
                        shapeTotals[key] = shapeTotals.GetValueOrDefault(key) + count;
                    continue;
                }
                if (scannerDeclines)
                {
                    if (!line.StartsWith(LaunchLockTelemetry.ScannerDeclineMarker, StringComparison.Ordinal)) continue;
                    if (!TryParseScannerDecline(line, out var key, out var count))
                    { skipped++; continue; }
                    declineTotals[key] = declineTotals.GetValueOrDefault(key) + count;
                    continue;
                }
                if (!line.StartsWith("LAUNCH_LOCK_BY_CLASS", StringComparison.Ordinal)) continue;
                if (!TryParse(line, out var name, out var launches, out var git, out var createMs, out var wait))
                { skipped++; continue; }
                if (!totals.TryGetValue(name, out var total)) totals.Add(name, total = new());
                total.Attempts.Add(attempt.Key);
                total.Launches += launches;
                total.GitCli += git;
                total.CreateMs += createMs;
                total.WaitMs += wait.Total;
                total.WaitMaxMs = Max(total.WaitMaxMs, wait.Max);
            }
            if (!hasSummary)
                attemptWaits[attempt.Key].Add(line: null);
        }

        if (byImage)
        {
            foreach (var pair in imageTotals.OrderByDescending(pair => pair.Value.Sum())
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant($"class={pair.Key}\ttotal={pair.Value.Sum()}") + "\t" +
                    string.Join('\t', ImageFields.Select((field, index) =>
                        $"{field}={pair.Value[index].ToString(CultureInfo.InvariantCulture)}")));
        }
        else if (bySite)
        {
            foreach (var pair in siteTotals.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key.Site, StringComparer.Ordinal)
                         .ThenBy(pair => pair.Key.Git, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant(
                    $"site={pair.Key.Site}\tgit={pair.Key.Git}\tlaunches={pair.Value}"));
        }
        else if (byShape)
        {
            foreach (var pair in shapeTotals.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key.Site, StringComparer.Ordinal)
                         .ThenBy(pair => pair.Key.Git, StringComparer.Ordinal)
                         .ThenBy(pair => pair.Key.Shape, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant(
                    $"site={pair.Key.Site}\tgit={pair.Key.Git}\tshape={pair.Key.Shape}\tlaunches={pair.Value}"));
        }
        else if (scannerDeclines)
        {
            foreach (var pair in declineTotals.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key.Site, StringComparer.Ordinal)
                         .ThenBy(pair => pair.Key.Reason, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant(
                    $"site={pair.Key.Site}\treason={pair.Key.Reason}\tdeclines={pair.Value}"));
        }
        else foreach (var pair in totals.OrderByDescending(pair => pair.Value.Launches)
                     .ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
            output.WriteLine(FormattableString.Invariant(
                $"class={pair.Key}\tgates={pair.Value.Attempts.Count}\tlaunches={pair.Value.Launches}\tgit_cli_launches={pair.Value.GitCli}\tcreate_ms_total={pair.Value.CreateMs:F3}\twait_ms_total={FormatMilliseconds(pair.Value.WaitMs)}\twait_max_ms={FormatMilliseconds(pair.Value.WaitMaxMs)}"));
        if (attempts.Length > 0)
        {
            output.WriteLine("Whole-attempt launch-lock wait (p95 is max across processes)");
            foreach (var attempt in attempts)
            {
                var wait = attemptWaits[attempt.Key];
                output.WriteLine($"attempt={Path.GetRelativePath(attemptsDirectory, attempt.Key)}\twait_ms_total={FormatMilliseconds(wait.Total)}\twait_p95_ms={FormatMilliseconds(wait.P95)}\twait_max_ms={FormatMilliseconds(wait.Max)}");
            }
        }
        output.WriteLine(FormattableString.Invariant($"attempts={attempts.Length}\tskipped={skipped}"));
    }

    private static string[] Entries(string directory, bool directories, ref int skipped)
    {
        try { return directories ? Directory.GetDirectories(directory) : Directory.GetFiles(directory, "*.launch-lock-summary.txt"); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; return []; }
    }

    private static bool TryParse(string line, out string name, out long launches, out long git, out decimal createMs,
        out (double? Total, double? Max) wait)
    {
        name = "";
        launches = git = 0;
        createMs = 0;
        wait = default;
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 6 || tokens[0] != "LAUNCH_LOCK_BY_CLASS") return false;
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
            !fields.TryGetValue("launches", out var count) || !Count(count, out launches) ||
            !fields.TryGetValue("create_ms_total", out var milliseconds) ||
            !decimal.TryParse(milliseconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out createMs) ||
            !fields.TryGetValue("by_entry", out var byEntry)) return false;
        var entries = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in byEntry.Split(','))
        {
            var separator = item.IndexOf(':');
            if (separator <= 0 || !Count(item[(separator + 1)..], out var entryCount) ||
                !entries.TryAdd(item[..separator], entryCount)) return false;
        }
        if (!entries.TryGetValue("GitCli", out git)) return false;
        name = className;
        wait = (ReadMilliseconds(tokens, "wait_ms_total"), ReadMilliseconds(tokens, "wait_max_ms"));
        return true;
    }

    private static double? ReadMilliseconds(string[] tokens, string key)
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

    private static double? Max(double? first, double? second) =>
        first is { } left && second is { } right ? Math.Max(left, right) : null;

    internal static string FormatMilliseconds(double? value) =>
        value is { } measured && double.IsFinite(measured) ? measured.ToString("F3", CultureInfo.InvariantCulture) : "unknown";

    private static bool Count(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseImage(string line, out string name, out long[] counts)
    {
        name = "";
        counts = new long[ImageFields.Length];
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
        for (var i = 0; i < ImageFields.Length; i++)
            if (!fields.TryGetValue(ImageFields[i], out var count) || !Count(count, out counts[i])) return false;
        name = className;
        return true;
    }

    private static bool TryParseSite(string line, out string name, out string site, out string git, out long launches)
    {
        name = site = git = "";
        launches = 0;
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 6 || tokens[0] != "LAUNCH_LOCK_BY_SITE") return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in tokens.Skip(1))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0 || separator == token.Length - 1 || token.Any(char.IsWhiteSpace) ||
                !fields.TryAdd(token[..separator], token[(separator + 1)..])) return false;
        }
        if (!fields.TryGetValue("pid", out var pid) ||
            !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !fields.TryGetValue("class", out var className) ||
            !fields.TryGetValue("site", out var caller) ||
            !fields.TryGetValue("git", out var subcommand) ||
            !fields.TryGetValue("launches", out var count) || !Count(count, out launches)) return false;
        name = className;
        site = caller;
        git = subcommand;
        return true;
    }

    private static bool TryParseShape(string line, out string name,
        out (string Site, string Git, string Shape) key, out long launches)
    {
        name = "";
        key = default;
        launches = 0;
        if (!TryParseFields(line, "LAUNCH_LOCK_BY_SHAPE", 6, out var fields) ||
            !fields.TryGetValue("class", out var className) ||
            !fields.TryGetValue("site", out var caller) ||
            !fields.TryGetValue("git", out var subcommand) ||
            !fields.TryGetValue("shape", out var shape) ||
            !fields.TryGetValue("launches", out var count) || !Count(count, out launches)) return false;
        name = className;
        key = (caller, subcommand, shape);
        return true;
    }

    private static bool TryParseScannerDecline(string line, out (string Site, string Reason) key, out long declines)
    {
        key = default;
        declines = 0;
        if (!TryParseFields(line, LaunchLockTelemetry.ScannerDeclineMarker, 4, out var fields) ||
            !fields.TryGetValue("site", out var site) ||
            !fields.TryGetValue("reason", out var reason) ||
            !fields.TryGetValue("declines", out var count) || !Count(count, out declines) || declines == 0) return false;
        key = (site, reason);
        return true;
    }

    private static bool TryParseFields(string line, string marker, int fieldCount, out Dictionary<string, string> fields)
    {
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        fields = new(StringComparer.Ordinal);
        if (tokens.Length != fieldCount + 1 || tokens[0] != marker) return false;
        foreach (var token in tokens.Skip(1))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0 || separator == token.Length - 1 || token.Any(char.IsWhiteSpace) ||
                !fields.TryAdd(token[..separator], token[(separator + 1)..])) return false;
        }
        return fields.TryGetValue("pid", out var pid) &&
            int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private sealed class ClassTotal
    {
        internal HashSet<string> Attempts { get; } = new(StringComparer.Ordinal);
        internal long Launches;
        internal long GitCli;
        internal decimal CreateMs;
        internal double? WaitMs = 0;
        internal double? WaitMaxMs = 0;
    }

    private sealed class AttemptWait
    {
        private bool hasContribution;
        internal double? Total { get; private set; }
        internal double? P95 { get; private set; }
        internal double? Max { get; private set; }

        internal void Add(string? line)
        {
            var tokens = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            var total = ReadMilliseconds(tokens, "wait_ms_total");
            var p95 = ReadMilliseconds(tokens, "wait_p95_ms");
            var max = ReadMilliseconds(tokens, "wait_max_ms");
            Total = hasContribution ? Total + total : total;
            P95 = hasContribution ? CliGateStatsLaunchesCommand.Max(P95, p95) : p95;
            Max = hasContribution ? CliGateStatsLaunchesCommand.Max(Max, max) : max;
            hasContribution = true;
        }
    }
}
