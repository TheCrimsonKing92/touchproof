using System.Globalization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CostGoalCpuSampleReader
{
    internal const string ClassMarker = "LAUNCH_LOCK_CPU_BY_CLASS";

    internal readonly record struct CpuClassRecord(string Class, double ChildMs, double InProcessMs, double? ChildKernelMs);

    internal static double? Sample(string gateId, string? className)
    {
        var hasReadableSummary = false;
        double childMilliseconds = 0;
        foreach (var file in CostGoalLaunchSampleReader.Discover(gateId))
        {
            if (CostGoalLaunchSampleReader.ReadLines(file.Path) is not { } lines) continue;
            hasReadableSummary = true;
            foreach (var line in lines)
            {
                if (line.StartsWith(ClassMarker, StringComparison.Ordinal) && TryParse(line, out var record) &&
                    (className is null || string.Equals(record.Class, className, StringComparison.Ordinal)))
                    childMilliseconds += record.ChildMs;
            }
        }
        return hasReadableSummary ? childMilliseconds / 1000.0 : null;
    }

    internal static bool TryParse(string line, out CpuClassRecord record)
    {
        record = default;
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 5 || tokens[0] != ClassMarker ||
            !tokens[1].StartsWith("pid=", StringComparison.Ordinal) ||
            !int.TryParse(tokens[1].AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !tokens[2].StartsWith("class=", StringComparison.Ordinal) || tokens[2].Length <= 6 ||
            tokens[2].Any(char.IsWhiteSpace) ||
            !ReadCpu(tokens[3], "child_cpu_ms=", out var child) ||
            !ReadCpu(tokens[4], "inproc_cpu_ms_apportioned=", out var inProcess)) return false;
        foreach (var token in tokens.Skip(5))
        {
            if (token != "child_kernel_ms" && !token.StartsWith("child_kernel_ms=", StringComparison.Ordinal))
                return false;
        }
        double? childKernel = null;
        if (tokens.Length == 6 && ReadCpu(tokens[5], "child_kernel_ms=", out var kernel))
            childKernel = kernel;
        record = new(tokens[2][6..], child, inProcess, childKernel);
        return true;
    }

    private static bool ReadCpu(string token, string prefix, out double value)
    {
        value = 0;
        return token.StartsWith(prefix, StringComparison.Ordinal) &&
            double.TryParse(token.AsSpan(prefix.Length), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value) && value >= 0;
    }
}
