namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class UserPathSandboxClassifier(UserPathSandboxRoots roots, Func<string, bool> directoryExists)
{
    private const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

    internal UserPathAssessment Classify(string rawPath) => Classify(rawPath, null);

    internal UserPathAssessment Classify(string rawPath, ICollection<string>? staleEntries)
    {
        var entryCount = 0;
        var staleCount = 0;
        foreach (var (raw, empty, stale) in InspectEntries(rawPath))
        {
            if (!empty) entryCount++;
            if (stale)
            {
                staleCount++;
                staleEntries?.Add(raw);
            }
        }

        return new(rawPath.Length, entryCount, staleCount);
    }

    internal string RemoveStaleEntries(string rawPath) =>
        string.Join(';', InspectEntries(rawPath).Where(entry => !entry.Stale).Select(entry => entry.Raw));

    private IEnumerable<(string Raw, bool Empty, bool Stale)> InspectEntries(string rawPath)
    {
        var testsRoot = NormalizeAbsolutePath(roots.LowTempTestsRoot)
            ?? throw new ArgumentException("The Low temp test root must be an absolute Windows path.");
        var localLowRoot = NormalizeAbsolutePath(roots.LowLocalApplicationDataRoot)
            ?? throw new ArgumentException("The Low application data root must be an absolute Windows path.");
        var testsPrefix = testsRoot.TrimEnd('\\') + "\\";
        var localLowPrefix = localLowRoot.TrimEnd('\\') + "\\";
        foreach (var raw in rawPath.Split(';'))
        {
            var entry = raw.Trim();
            var unquoted = entry.Length >= 2 && entry[0] == '"' && entry[^1] == '"' ? entry[1..^1] : entry;
            var stale = NormalizeAbsolutePath(unquoted) is { } path &&
                (path.Equals(testsRoot, Comparison) || path.StartsWith(testsPrefix, Comparison) ||
                 (path.StartsWith(localLowPrefix, Comparison) &&
                  path.AsSpan(localLowPrefix.Length).StartsWith("cbe-p-", Comparison))) &&
                !directoryExists(path);
            yield return (raw, entry.Length == 0, stale);
        }
    }

    // Normalize drive and UNC paths lexically. Path.GetFullPath on Windows can look up short file names.
    private static string? NormalizeAbsolutePath(string entry)
    {
        var path = entry.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", Comparison))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", Comparison))
            path = path[4..];

        var drivePath = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        if (!drivePath && !path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var start = drivePath ? 3 : 2;
        var tail = path.AsSpan(start);
        if (tail.IndexOfAny("\"<>|:*?".AsSpan()) >= 0 || tail.IndexOfAnyInRange('\0', '\u001f') >= 0) return null;

        var components = path[start..].Split('\\');
        var rootComponents = drivePath ? 0 : 2;
        if (!drivePath && (components.Length < 2 || components[0] is "" or "." or ".." ||
                           components[1] is "" or "." or "..")) return null;

        var count = rootComponents;
        for (var index = rootComponents; index < components.Length; index++)
        {
            var component = components[index];
            if (component is "" or ".") continue;
            if (component == "..")
            {
                if (count > rootComponents) count--;
            }
            else
            {
                components[count++] = component;
            }
        }

        return path[..start] + string.Join("\\", components, 0, count);
    }

    internal static UserPathSandboxClassifier ForCurrentUser()
    {
        var localApplicationData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localApplicationData))
            localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(localApplicationData))
            throw new InvalidOperationException("Local application data has no absolute path.");

        var roots = new UserPathSandboxRoots(
            TempRootJanitor.ResolveLowIntegrityOwnedRootParent(localApplicationData),
            DotnetBuildStorageLayout.ResolveLowLocalApplicationDataRoot(localApplicationData));
        return new(roots, Directory.Exists);
    }
}

internal sealed record UserPathSandboxRoots(string LowTempTestsRoot, string LowLocalApplicationDataRoot);

internal sealed record UserPathAssessment(int LengthChars, int EntryCount, int StaleSandboxEntryCount)
{
    internal const int ThresholdChars = 8_000;
    internal bool IsUnhealthy => LengthChars > ThresholdChars || StaleSandboxEntryCount > 0;
}
