using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsCpuCommand
{
    private static readonly Regex SummaryFile = new(
        @"^(?<attempt>.+-(?<time>\d{17})-[0-9a-f]{32})\.(?<lane>.+)\.launch-lock-summary\.txt$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory, TextWriter output)
    {
        var flags = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i];
            if (flag is not ("--last" or "--top") || ++i >= args.Count ||
                !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value <= 0 || !flags.TryAdd(flag, value))
                throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        }

        var skipped = 0;
        var files = new List<(string Path, string Attempt, DateTimeOffset Time)>();
        foreach (var goal in Entries(Path.Combine(orchestratorDirectory, "acceptance-gate-attempts"), true, ref skipped))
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
        var totals = new Dictionary<string, ClassTotal>(StringComparer.Ordinal);
        foreach (var attempt in attempts)
        foreach (var file in attempt)
        {
            string[] lines;
            try { lines = File.ReadAllLines(file.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; continue; }
            var hasCpuLine = false;
            foreach (var line in lines)
            {
                if (!line.StartsWith(CostGoalCpuSampleReader.ClassMarker, StringComparison.Ordinal)) continue;
                hasCpuLine = true;
                if (!CostGoalCpuSampleReader.TryParse(line, out var record)) { skipped++; continue; }
                if (!totals.TryGetValue(record.Class, out var total)) totals.Add(record.Class, total = new());
                total.Attempts.Add(attempt.Key);
                total.Child += record.ChildMs;
                total.InProcess += record.InProcessMs;
                total.ChildKernel += record.ChildKernelMs;
            }
            if (!hasCpuLine) skipped++;
        }

        foreach (var pair in totals.OrderByDescending(pair => pair.Value.Child)
                     .ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(flags.GetValueOrDefault("--top", 20)))
            output.WriteLine(FormattableString.Invariant(
                $"class={pair.Key}\tgates={pair.Value.Attempts.Count}\tchild_cpu_ms={pair.Value.Child:F3}\tinproc_active_share_ms={pair.Value.InProcess:F3}\tchild_kernel_ms={CliGateStatsLaunchesCommand.FormatMilliseconds(pair.Value.ChildKernel)}"));
        output.WriteLine(FormattableString.Invariant($"attempts={attempts.Length}\tskipped={skipped}"));
    }

    private static string[] Entries(string directory, bool directories, ref int skipped)
    {
        try { return directories ? Directory.GetDirectories(directory) : Directory.GetFiles(directory, "*.launch-lock-summary.txt"); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; return []; }
    }

    private sealed class ClassTotal
    {
        internal HashSet<string> Attempts { get; } = new(StringComparer.Ordinal);
        internal double Child;
        internal double InProcess;
        internal double? ChildKernel = 0;
    }
}
