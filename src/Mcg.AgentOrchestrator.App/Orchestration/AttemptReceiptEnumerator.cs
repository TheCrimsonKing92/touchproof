namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AttemptReceiptEnumerator
{
    internal const string SearchPattern = "*.attempt.json";

    internal static IEnumerable<string> Enumerate(string root, DateTimeOffset? notOlderThan = null)
    {
        var paths = Directory.EnumerateFiles(root, SearchPattern, SearchOption.AllDirectories);
        return notOlderThan is { } bound
            ? paths.Where(path => File.GetLastWriteTimeUtc(path) >= bound.UtcDateTime)
            : paths;
    }
}
