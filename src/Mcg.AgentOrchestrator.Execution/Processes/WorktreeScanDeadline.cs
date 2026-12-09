namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record WorktreeScanDeadline(TimeProvider Clock, TimeSpan Budget)
{
    private static readonly WorktreeScanDeadline Default = new(TimeProvider.System, TimeSpan.FromSeconds(60));
    private static readonly AsyncLocal<Func<string, string, WorktreeScanDeadline?>?> Overrides = new();

    internal static WorktreeScanDeadline ForScan(string root, string site) => Overrides.Value?.Invoke(root, site) ?? Default;

    internal static IDisposable UseFactory(Func<string, string, WorktreeScanDeadline?> factory)
    {
        var scope = new RestoreFactory(Overrides.Value);
        Overrides.Value = factory;
        return scope;
    }

    private sealed class RestoreFactory(Func<string, string, WorktreeScanDeadline?>? previous) : IDisposable
    {
        public void Dispose() => Overrides.Value = previous;
    }
}

internal sealed record WorktreeScanDeadlineFailure(int EntriesObserved, long ElapsedMs)
{
    internal const string Kind = "scan-deadline";

    internal string Describe() => FormattableString.Invariant($"{Kind}; entries={EntriesObserved}; elapsed_ms={ElapsedMs}");
}
