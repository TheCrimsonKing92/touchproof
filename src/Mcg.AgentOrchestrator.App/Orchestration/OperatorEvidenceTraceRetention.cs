namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorEvidenceTraceRetention
{
    private static readonly HashSet<string> ProtectedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "control-receipts", "efficiency-outcomes", "checkpoint-conflicts"
    };

    internal static void Sweep(string orchestratorDirectory, DateTimeOffset now, List<EvidenceRetentionDecision> decisions)
    {
        var root = new DirectoryInfo(Path.Combine(orchestratorDirectory, "operator-evidence"));
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(root.FullName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EnumerationFailed(root.FullName, ex);
            return;
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            Preserve(root.FullName, "operator-evidence-trace-reparse-point");
            return;
        }
        if (!attributes.HasFlag(FileAttributes.Directory)) return;

        var traces = new List<(string Path, DateTime LastWriteUtc, long Length)>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            try
            {
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if (directory == root && ProtectedDirectories.Contains(entry.Name)) continue;
                    if (entry is DirectoryInfo child)
                    {
                        if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(child);
                        continue;
                    }
                    if (entry is not FileInfo file || !file.Extension.Equals(".etl", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        var flags = file.Attributes;
                        if (flags.HasFlag(FileAttributes.ReparsePoint))
                            Preserve(file.FullName, "operator-evidence-trace-reparse-point");
                        else if (!flags.HasFlag(FileAttributes.Device))
                            traces.Add((file.FullName, file.LastWriteTimeUtc, file.Length));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        EnumerationFailed(entry.FullName, ex);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                EnumerationFailed(directory.FullName, ex);
            }
        }

        var ranked = traces.OrderByDescending(trace => trace.LastWriteUtc)
            .ThenBy(trace => Path.GetRelativePath(root.FullName, trace.Path), StringComparer.Ordinal);
        var rank = 0;
        foreach (var trace in ranked)
        {
            rank++;
            if (rank <= 2)
                Preserve(trace.Path, "operator-evidence-trace-newest");
            else if (now - trace.LastWriteUtc <= TimeSpan.FromDays(7))
                Preserve(trace.Path, "operator-evidence-trace-within-age");
            else
            {
                var (deleted, failure) = StorageRetentionMaintenance.TryDeleteExclusive(trace.Path);
                decisions.Add(new(EvidenceArtifactFamily.OperatorEvidenceTraces,
                    deleted ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                    trace.Path, null, EvidenceOwnerResolution.Unrecorded,
                    deleted ? "operator-evidence-trace-past-age" : "operator-evidence-trace-locked",
                    BytesAttempted: trace.Length, BytesReclaimed: deleted ? trace.Length : 0,
                    FailureExceptionType: failure));
            }
        }

        void Preserve(string path, string reason) =>
            decisions.Add(new(EvidenceArtifactFamily.OperatorEvidenceTraces, EvidenceRetentionAction.Preserved,
                path, null, EvidenceOwnerResolution.Unrecorded, reason));

        void EnumerationFailed(string path, Exception error) =>
            decisions.Add(new(EvidenceArtifactFamily.OperatorEvidenceTraces, EvidenceRetentionAction.DeferredLocked,
                path, null, EvidenceOwnerResolution.Unrecorded, "operator-evidence-trace-enumeration-failed",
                FailureExceptionType: error.GetType().Name));
    }
}
