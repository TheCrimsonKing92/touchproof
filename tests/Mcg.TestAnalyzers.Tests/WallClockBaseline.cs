using System.Text.Json;

namespace Mcg.TestAnalyzers.Tests;

internal readonly record struct ClockKey(string File, string Member, string Id);
internal readonly record struct ClockOccurrence(ClockKey Key, int Line, int Offset);
internal sealed record ClockBaselineEntry(string File, string Member, string Id, int Count)
{
    internal ClockKey Key => new(File, Member, Id);
}

internal static class WallClockBaseline
{
    internal static IReadOnlyList<ClockBaselineEntry> Read(string path)
    {
        using var content = File.OpenRead(path);
        return JsonSerializer.Deserialize<ClockBaselineEntry[]>(content, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException($"'{path}' must contain a baseline array.");
    }

    internal static string? Compare(
        IEnumerable<ClockOccurrence> diagnostics, IReadOnlyList<ClockBaselineEntry> baseline, int cap)
    {
        var expected = new Dictionary<ClockKey, int>();
        foreach (var entry in baseline)
        {
            if (entry is null || entry.Count <= 0 || !IsRepositoryPath(entry.File) ||
                string.IsNullOrWhiteSpace(entry.Member) || entry.Id != WallClockAnalyzer.DiagnosticId ||
                !expected.TryAdd(entry.Key, entry.Count))
                throw new InvalidDataException($"Invalid or duplicate baseline entry '{entry}'.");
        }

        var errors = new List<string>();
        var total = baseline.Sum(entry => (long)entry.Count);
        if (total > cap)
            errors.Add($"Baseline has {total} occurrences. The committed cap is {cap}.");

        // A linked source can be compiled by several projects or frameworks. Count each
        // physical occurrence once for a given key, even if several compilations report it.
        var actual = diagnostics.DistinctBy(diagnostic => (diagnostic.Key, diagnostic.Offset))
            .GroupBy(diagnostic => diagnostic.Key)
            .ToDictionary(group => group.Key, group => group.OrderBy(diagnostic => diagnostic.Line).ToArray());

        foreach (var key in expected.Keys.Union(actual.Keys)
                     .OrderBy(key => key.File, StringComparer.Ordinal)
                     .ThenBy(key => key.Member, StringComparer.Ordinal)
                     .ThenBy(key => key.Id, StringComparer.Ordinal))
        {
            var wanted = expected.GetValueOrDefault(key);
            var occurrences = actual.GetValueOrDefault(key) ?? [];
            if (wanted == occurrences.Length)
                continue;

            if (wanted < occurrences.Length)
            {
                var lines = string.Join(", ", occurrences.Select(occurrence => occurrence.Line));
                errors.Add($"{key.File}:{occurrences[0].Line}: {key.Id} {key.Member} has {occurrences.Length} occurrence(s), baseline has {wanted}. Current lines: {lines}.");
            }
            else
            {
                errors.Add($"{key.File}: {key.Id} {key.Member} has {occurrences.Length} occurrence(s), baseline has {wanted}. Remove the stale count.");
            }
        }

        return errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
    }

    private static bool IsRepositoryPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Contains('\\') && !Path.IsPathRooted(path) &&
        path.Split('/').All(segment => segment is not ("" or "." or ".."));
}
