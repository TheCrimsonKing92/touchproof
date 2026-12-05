using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductEventLogGenerations
{
    private static readonly Regex WriterSuffix = new(@"\A(?<stamp>[0-9]{14})(?:-(?<index>[0-9]+))?\z",
        RegexOptions.CultureInvariant);

    internal static IEnumerable<string> OldestFirst(string activePath, DateTimeOffset earliest) =>
        RotatedOldestFirst(activePath, earliest).Append(activePath);

    internal static IEnumerable<string> NewestFirst(string activePath, bool writerNamesOnly = false)
    {
        yield return activePath;
        foreach (var path in RotatedNewestFirst(activePath, writerNamesOnly)) yield return path;
    }

    internal static IEnumerable<string> RotatedNewestFirst(string activePath, bool writerNamesOnly = false) =>
        ListForReader(activePath, writerNamesOnly).Reverse();

    internal static IEnumerable<string> RotatedOldestFirst(string activePath, DateTimeOffset earliest) =>
        ListRotated(activePath, writerNamesOnly: false).Where(path => MayContainEventsSince(path, earliest));

    internal static IEnumerable<string> RequiredEventFiles(string activePath, int rotatedCount) =>
        ListRotated(activePath, writerNamesOnly: false).Reverse().Take(rotatedCount).Prepend(activePath);

    // Maintenance and required writes need to distinguish a failed listing from an empty one.
    internal static IReadOnlyList<string> ListRotated(string activePath, bool writerNamesOnly)
    {
        var directory = Path.GetDirectoryName(activePath) is { Length: > 0 } parent ? parent : ".";
        var prefix = Path.GetFileNameWithoutExtension(activePath) + "-";
        var extension = Path.GetExtension(activePath);
        try
        {
            return Directory.EnumerateFiles(directory, prefix + "*" + extension, new EnumerationOptions
                {
                    MatchCasing = MatchCasing.CaseInsensitive,
                    AttributesToSkip = 0,
                    IgnoreInaccessible = false
                })
                .Select(path =>
                {
                    var name = Path.GetFileName(path);
                    var suffix = name.Substring(prefix.Length, name.Length - prefix.Length - extension.Length);
                    return (Path: path, Suffix: suffix, Stamp: WriterSuffix.Match(suffix));
                })
                .Where(item => !writerNamesOnly || item.Stamp.Success)
                .OrderBy(item => item.Stamp.Success ? item.Stamp.Groups["stamp"].Value : item.Suffix, StringComparer.Ordinal)
                .ThenBy(item => BigInteger.TryParse(item.Stamp.Groups["index"].Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : BigInteger.Zero)
                .ThenBy(item => item.Path, StringComparer.Ordinal)
                .Select(item => item.Path).ToArray();
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    private static IReadOnlyList<string> ListForReader(string activePath, bool writerNamesOnly)
    {
        try { return ListRotated(activePath, writerNamesOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static (DateTime LastWriteUtc, long Length) Inspect(string path)
    {
        var file = new FileInfo(path);
        // Length forces FileInfo to surface failed metadata reads, including a vanished file.
        var length = file.Length;
        return (file.LastWriteTimeUtc, length);
    }

    internal static bool MayContainEventsSince(string path, DateTimeOffset earliest)
    {
        try { return Inspect(path).LastWriteUtc >= earliest.UtcDateTime; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static IEnumerable<string> ReadFileLines(string path, Action<string>? opened = null)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { yield break; }
        catch (DirectoryNotFoundException) { yield break; }
        using (stream)
        using (var reader = new StreamReader(stream))
        {
            opened?.Invoke(path);
            while (reader.ReadLine() is { } line) yield return line;
        }
    }
}
