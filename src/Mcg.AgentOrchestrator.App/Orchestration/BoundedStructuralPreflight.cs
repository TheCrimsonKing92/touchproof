namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoundedStructuralPreflight
{
    internal static readonly TimeSpan DefaultBound = TimeSpan.FromSeconds(10);

    internal static DeveloperCompletionStructuralFindings Run(Func<DeveloperCompletionStructuralFindings> evaluate,
        TimeSpan? bound = null, CancellationToken cancellationToken = default, TimeProvider? time = null) =>
        Await(Task.Run(evaluate, CancellationToken.None), bound, cancellationToken, time);

    internal static DeveloperCompletionStructuralFindings Await(Task<DeveloperCompletionStructuralFindings> work,
        TimeSpan? bound = null, CancellationToken cancellationToken = default, TimeProvider? time = null)
    {
        try
        {
            return work.WaitAsync(bound ?? DefaultBound, time ?? TimeProvider.System, cancellationToken)
                .GetAwaiter().GetResult();
        }
        catch
        {
            // An abandoned wait cannot publish evidence to that caller. Observe any later scan fault.
            _ = work.ContinueWith(static completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
}
