using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

// Reads the bounded class attribution emitted at host teardown; retries count as real launches.
internal static class CliGateStatsLaunchesCommand
{

    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory, TextWriter output)
    {
        var flags = new Dictionary<string, int>(StringComparer.Ordinal);
        var bySite = false;
        var byShape = false;
        var byImage = false;
        var byMethod = false;
        var scannerDeclines = false;
        string? classFilter = null;
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i];
            if (flag == "--by-method")
            {
                if (byMethod) throw new ArgumentException(CliCommandHelp.GateStatsUsage);
                byMethod = true;
                continue;
            }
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
        if (classFilter is not null && !bySite && !byShape && !byMethod)
            throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        if (new[] { bySite, byShape, byImage, byMethod, scannerDeclines }.Count(selected => selected) > 1)
            throw new ArgumentException(CliCommandHelp.GateStatsUsage);

        var skipped = 0;
        var attemptsDirectory = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts");
        var files = CostGoalLaunchSampleReader.Discover(attemptsDirectory, ref skipped);

        var attempts = files.GroupBy(file => file.Attempt, StringComparer.Ordinal)
            .OrderByDescending(group => group.First().Time).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Take(flags.GetValueOrDefault("--last", 10)).ToArray();
        var attemptWaits = attempts.ToDictionary(attempt => attempt.Key, _ => new AttemptWait(), StringComparer.Ordinal);
        var totals = new Dictionary<string, ClassTotal>(StringComparer.Ordinal);
        var siteTotals = new Dictionary<(string Site, string Git), long>();
        // Decimal keeps sums exact even when several valid Int64 fields exceed Int64 in aggregate.
        var shapeTotals = new Dictionary<(string Site, string Git, string Shape), decimal>();
        var imageTotals = new Dictionary<string, decimal[]>(StringComparer.Ordinal);
        var methodTotals = new Dictionary<(string Class, string Method), MethodTotal>();
        var declineTotals = new Dictionary<(string Site, string Reason), decimal>();
        var reconcileSites = bySite && classFilter is null;
        decimal remainder = 0;
        decimal noProvider = 0, beyondClasses = 0, beyondSites = 0;
        var hasCauses = false;
        foreach (var attempt in attempts)
        foreach (var file in attempt)
        {
            // Read atomically: an unreadable file contributes no partial totals.
            if (CostGoalLaunchSampleReader.ReadLines(file.Path) is not { } lines)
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
                    if (reconcileSites && GateLaunchSummaryTotals.Fields(line).TryGetValue("launches", out var launches) &&
                        CostGoalLaunchSampleReader.Count(launches, out var summaryCount))
                        remainder += summaryCount;
                    attemptWaits[attempt.Key].Add(line);
                    continue;
                }
                if (byMethod)
                {
                    const string marker = "LAUNCH_LOCK_BY_METHOD";
                    if (line != marker && !line.StartsWith(marker + " ", StringComparison.Ordinal)) continue;
                    if (!TryParseMethod(line, out var identity, out var sample))
                    { skipped++; continue; }
                    if (classFilter is not null && classFilter != identity.Class) continue;
                    var prior = methodTotals.GetValueOrDefault(identity);
                    methodTotals[identity] = new(prior.Launches + sample.Launches, prior.Git + sample.Git,
                        prior.Cpu + sample.Cpu, prior.Kernel + sample.Kernel);
                    continue;
                }
                if (byImage)
                {
                    if (!line.StartsWith("LAUNCH_LOCK_BY_IMAGE", StringComparison.Ordinal)) continue;
                    if (!GateLaunchSummaryTotals.TryParseImage(line, out var imageClass, out var counts))
                    { skipped++; continue; }
                    if (!imageTotals.TryGetValue(imageClass, out var images))
                        imageTotals.Add(imageClass, images = new decimal[GateLaunchSummaryTotals.ImageFields.Count]);
                    for (var i = 0; i < counts.Length; i++) images[i] += counts[i];
                    continue;
                }
                if (bySite)
                {
                    if (reconcileSites && line.StartsWith(LaunchLockTelemetry.UnattributedMarker, StringComparison.Ordinal) &&
                        TryParseFields(line, LaunchLockTelemetry.UnattributedMarker, 4, out var fields) &&
                        fields.TryGetValue("no_provider", out var missing) && CostGoalLaunchSampleReader.Count(missing, out var providers) &&
                        fields.TryGetValue("beyond_top_classes", out var classes) && CostGoalLaunchSampleReader.Count(classes, out var classCount) &&
                        fields.TryGetValue("beyond_top_sites", out var sites) && CostGoalLaunchSampleReader.Count(sites, out var siteCount))
                    {
                        hasCauses = true;
                        noProvider += providers;
                        beyondClasses += classCount;
                        beyondSites += siteCount;
                        continue;
                    }
                    if (!line.StartsWith("LAUNCH_LOCK_BY_SITE", StringComparison.Ordinal)) continue;
                    if (!TryParseSite(line, out var className, out var site, out var subcommand, out var count))
                    { skipped++; continue; }
                    if (reconcileSites) remainder -= count;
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
                if (!line.StartsWith(CostGoalLaunchSampleReader.ClassMarker, StringComparison.Ordinal)) continue;
                if (!CostGoalLaunchSampleReader.TryParseClass(line, out var record))
                { skipped++; continue; }
                if (!totals.TryGetValue(record.Class, out var total)) totals.Add(record.Class, total = new());
                total.Attempts.Add(attempt.Key);
                total.Launches += record.Launches;
                total.GitCli += record.GitCli;
                total.CreateMs += record.CreateMs;
                total.WaitMs += record.WaitTotal;
                total.WaitMaxMs = Max(total.WaitMaxMs, record.WaitMax);
            }
            if (!hasSummary)
                attemptWaits[attempt.Key].Add(line: null);
        }

        if (byMethod)
        {
            foreach (var pair in methodTotals.OrderByDescending(pair => pair.Value.Launches)
                         .ThenBy(pair => pair.Key.Class, StringComparer.Ordinal)
                         .ThenBy(pair => pair.Key.Method, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant(
                    $"class={pair.Key.Class}\tmethod={pair.Key.Method}\tlaunches={pair.Value.Launches}\tgit_launches={pair.Value.Git}\tchild_cpu_ms={pair.Value.Cpu:F3}"));
        }
        else if (byImage)
        {
            foreach (var pair in imageTotals.OrderByDescending(pair => pair.Value.Sum())
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant($"class={pair.Key}\ttotal={pair.Value.Sum()}") + "\t" +
                    string.Join('\t', GateLaunchSummaryTotals.ImageFields.Select((field, index) =>
                        $"{field}={pair.Value[index].ToString(CultureInfo.InvariantCulture)}")));
        }
        else if (bySite)
        {
            foreach (var pair in siteTotals.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key.Site, StringComparer.Ordinal)
                         .ThenBy(pair => pair.Key.Git, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
                output.WriteLine(FormattableString.Invariant(
                    $"site={pair.Key.Site}\tgit={pair.Key.Git}\tlaunches={pair.Value}"));
            if (remainder > 0)
                output.WriteLine(FormattableString.Invariant($"site=__remainder__\tgit=-\tlaunches={remainder}"));
            if (hasCauses)
                output.WriteLine(FormattableString.Invariant(
                    $"{LaunchLockTelemetry.UnattributedMarker} no_provider={noProvider} beyond_top_classes={beyondClasses} beyond_top_sites={beyondSites}"));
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

    private static double? Max(double? first, double? second) =>
        first is { } left && second is { } right ? Math.Max(left, right) : null;

    internal static string FormatMilliseconds(double? value) =>
        value is { } measured && double.IsFinite(measured) ? measured.ToString("F3", CultureInfo.InvariantCulture) : "unknown";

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
            !fields.TryGetValue("launches", out var count) || !CostGoalLaunchSampleReader.Count(count, out launches)) return false;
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
            !fields.TryGetValue("launches", out var count) || !CostGoalLaunchSampleReader.Count(count, out launches)) return false;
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
            !fields.TryGetValue("declines", out var count) || !CostGoalLaunchSampleReader.Count(count, out declines) ||
            declines == 0) return false;
        key = (site, reason);
        return true;
    }

    private readonly record struct MethodTotal(decimal Launches, decimal Git, decimal Cpu, decimal Kernel);

    private static bool TryParseMethod(string line, out (string Class, string Method) identity, out MethodTotal sample)
    {
        identity = default;
        sample = default;
        if (!TryParseFields(line, "LAUNCH_LOCK_BY_METHOD", null, out var fields) ||
            !fields.TryGetValue("class", out var name) || !fields.TryGetValue("method", out var method) ||
            name.Contains('\uFFFD') || method.Contains('\uFFFD') ||
            !fields.TryGetValue("launches", out var count) || !CostGoalLaunchSampleReader.Count(count, out var launches) ||
            !fields.TryGetValue("git_launches", out var gitCount) || !CostGoalLaunchSampleReader.Count(gitCount, out var git) ||
            !fields.TryGetValue("child_cpu_ms", out var cpuText) || !TryMilliseconds(cpuText, out var cpu) ||
            !fields.TryGetValue("child_kernel_ms", out var kernelText) || !TryMilliseconds(kernelText, out var kernel))
            return false;
        identity = (name, method);
        sample = new(launches, git, cpu, kernel);
        return true;
    }

    private static bool TryMilliseconds(string text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
        value <= long.MaxValue;

    private static bool TryParseFields(string line, string marker, int? fieldCount, out Dictionary<string, string> fields)
    {
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        fields = new(StringComparer.Ordinal);
        if (tokens.Length == 0 || tokens[0] != marker || (fieldCount.HasValue && tokens.Length != fieldCount + 1)) return false;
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
            var total = CostGoalLaunchSampleReader.ReadMilliseconds(tokens, "wait_ms_total");
            var p95 = CostGoalLaunchSampleReader.ReadMilliseconds(tokens, "wait_p95_ms");
            var max = CostGoalLaunchSampleReader.ReadMilliseconds(tokens, "wait_max_ms");
            Total = hasContribution ? Total + total : total;
            P95 = hasContribution ? CliGateStatsLaunchesCommand.Max(P95, p95) : p95;
            Max = hasContribution ? CliGateStatsLaunchesCommand.Max(Max, max) : max;
            hasContribution = true;
        }
    }
}
