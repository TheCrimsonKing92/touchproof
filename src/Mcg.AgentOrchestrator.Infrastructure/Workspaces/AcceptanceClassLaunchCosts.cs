using System.Globalization;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class AcceptanceClassLaunchCosts
{
    private const string Prefix = "LAUNCH_LOCK_BY_CLASS ";
    private readonly IReadOnlyDictionary<string, (decimal Launches, double CreateMilliseconds)> costs;

    private AcceptanceClassLaunchCosts(IReadOnlyDictionary<string, (decimal Launches, double CreateMilliseconds)> costs)
    {
        this.costs = costs;
    }

    internal bool IsEmpty => costs.Count == 0;

    internal static AcceptanceClassLaunchCosts Empty { get; } = new(
        new Dictionary<string, (decimal Launches, double CreateMilliseconds)>(StringComparer.Ordinal));

    internal static AcceptanceClassLaunchCosts FromMedians(
        IReadOnlyDictionary<string, (decimal Launches, double CreateMilliseconds)> medians) =>
        medians.Count == 0 ? Empty : new(medians);

    internal (decimal Launches, double CreateMilliseconds)? ForClass(string className) =>
        costs.TryGetValue(className, out var cost) ? cost : null;

    internal decimal LaunchesFor(string className) => costs.GetValueOrDefault(className).Launches;

    internal double SerializedLaunchSecondsFor(string className) =>
        costs.GetValueOrDefault(className).CreateMilliseconds / 1000;

    internal static AcceptanceClassLaunchCosts Parse(IEnumerable<string> lines)
    {
        // Each record fits in Int64. A class can accumulate records from several files.
        var totals = new Dictionary<string, (decimal Launches, double CreateMilliseconds)>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (!TryParseLine(line, out var className, out var launches, out var createMilliseconds)) continue;
            var previous = totals.GetValueOrDefault(className);
            totals[className] = (previous.Launches + launches, previous.CreateMilliseconds + createMilliseconds);
        }
        return new(totals);
    }

    internal static AcceptanceClassLaunchCosts ReadFiles(IEnumerable<string> paths) => Parse(paths
        .Select(Path.GetFullPath)
        .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        .SelectMany(ReadOptionalLines));

    private static IEnumerable<string> ReadOptionalLines(string path)
    {
        StreamReader? reader;
        try { reader = File.OpenText(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { reader = null; }
        if (reader is null) yield break;

        using (reader)
            while (reader.ReadLine() is { } line)
                yield return line;
    }

    private static bool TryParseLine(string line, out string className, out long launches, out double createMilliseconds)
    {
        className = "";
        launches = 0;
        createMilliseconds = 0;
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        string? name = null, count = null, milliseconds = null;
        foreach (var token in line[Prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0) return false;
            var value = token[(separator + 1)..];
            switch (token[..separator])
            {
                case "class" when name is null: name = value; break;
                case "launches" when count is null: count = value; break;
                case "create_ms_total" when milliseconds is null: milliseconds = value; break;
                case "class" or "launches" or "create_ms_total": return false;
            }
        }

        if (string.IsNullOrWhiteSpace(name) || name == "(none)" ||
            !long.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out launches) ||
            !double.TryParse(milliseconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out createMilliseconds) ||
            !double.IsFinite(createMilliseconds))
            return false;

        className = name;
        return true;
    }
}
