using Scenario = MergeTrainFocusedRecheckTests.Scenario;

public sealed class MergeTrainFocusedRecheckSharedGreenTrain : IDisposable
{
    private readonly Lazy<Scenario> train;
    private readonly ManualResetEventSlim release = new();
    private Task? owner;
    private bool disposed;

    public MergeTrainFocusedRecheckSharedGreenTrain() => train = new(Build);

    internal int BuildCount { get; private set; }
    internal Scenario Train => train.Value;

    private Scenario Build()
    {
        BuildCount++;
        var ready = new TaskCompletionSource<Scenario>(TaskCreationOptions.RunContinuationsAsynchronously);
        // WithTrain owns cleanup. Keep its callback alive until xUnit releases this class fixture.
        owner = Task.Factory.StartNew(() =>
        {
            try
            {
                MergeTrainFocusedRecheckTests.WithTrain("green", true, scenario =>
                {
                    ready.SetResult(scenario);
                    release.Wait();
                });
            }
            catch (Exception error)
            {
                if (!ready.TrySetException(error))
                    throw;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return ready.Task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        release.Set();
        try { owner?.GetAwaiter().GetResult(); }
        finally { release.Dispose(); }
    }
}
