namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ImpactReplaySummaryDurations(string goalDirectory, string attemptId)
{
    private readonly Lazy<FinishedAttemptSummaryReader.AttemptView?> _summary = new(() =>
        FinishedAttemptSummaryReader.TryRead(goalDirectory, attemptId));

    internal FinishedAttemptSummaryReader.TrxEntry? FindMissingTrxEntry(string path)
    {
        var relativePath = Path.GetRelativePath(goalDirectory, path);
        if (!StorageRetentionMaintenance.IsContainedRelativePath(relativePath))
            return null;

        return _summary.Value?.Trx.GetValueOrDefault(relativePath.Replace('\\', '/'));
    }

    internal (IReadOnlyList<(string? ClassName, double? Seconds)> Results, bool Complete)? ReadMissingTrx(string path)
    {
        if (FindMissingTrxEntry(path) is not { } entry) return null;

        var results = new List<(string? ClassName, double? Seconds)>();
        foreach (var (className, seconds) in entry.ExecutedSecondsByClass.OrderBy(item => item.Key, StringComparer.Ordinal))
            results.Add((className, seconds));
        if (entry.UnattributedSeconds > 0)
            results.Add((null, entry.UnattributedSeconds));
        return (results, entry.DurationsComplete);
    }
}
