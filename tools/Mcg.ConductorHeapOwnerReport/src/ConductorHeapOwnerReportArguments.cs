using System.Globalization;

namespace Mcg.ConductorHeapOwnerReport;

public sealed record ConductorHeapOwnerReportArguments(string? DumpPath, int Top, int Pid, bool HeapDump, bool Help)
{
    public static ConductorHeapOwnerReportArguments Parse(string[] args) => args switch
    {
        ["--help"] => new(null, 20, 0, false, true),
        ["heap", var path] when IsPath(path) => new(path, 20, 0, false, false),
        ["heap", var path, "--top", var top] when IsPath(path) => new(path, Positive(top, "--top"), 0, false, false),
        ["native", "--pid", var pid] => new(null, 20, Positive(pid, "--pid"), false, false),
        ["native", "--pid", var pid, "--heap-dump"] => new(null, 20, Positive(pid, "--pid"), true, false),
        _ => throw new ArgumentException("Expected heap DUMP-PATH [--top N], native --pid N [--heap-dump], or --help.")
    };

    private static bool IsPath(string path) => !string.IsNullOrWhiteSpace(path) && !path.StartsWith('-');

    private static int Positive(string text, string option) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0
            ? number
            : throw new ArgumentException($"{option} requires a positive integer.");
}
