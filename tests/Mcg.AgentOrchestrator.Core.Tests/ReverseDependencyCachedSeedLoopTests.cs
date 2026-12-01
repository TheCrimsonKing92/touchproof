using Mcg.AgentOrchestrator.Core;
using Repository = ReverseDependencyChangedLineSeedTests.Repository;

// Parallel-safe: no. The background tasks deliberately change the process-wide default cache.
[Collection(nameof(ReverseDependencyCachedSeedLoopTests))]
public sealed class ReverseDependencyCachedSeedLoopTests(ITestOutputHelper output)
{
    [CollectionDefinition(nameof(ReverseDependencyCachedSeedLoopTests), DisableParallelization = true)]
    public sealed class DefaultCacheCollection;

    private static readonly TimeSpan HangTimeout = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task CachedScenario_UnderDefaultCacheChurn_HitsInAll500Iterations()
    {
        const int iterationCount = 500;
        const int defaultCacheCapacity = 4;
        var ranges = new Dictionary<string, IReadOnlyList<(int, int)>>
        {
            [Repository.Source] = [(5, 5), (50, 51)]
        };

        using var stop = new CancellationTokenSource();
        using var fillRequested = new SemaphoreSlim(0, 1);
        using var overfilled = new SemaphoreSlim(0, 1);
        using var cleared = new SemaphoreSlim(0, 1);
        var fillTask = Task.Run(async () =>
        {
            var repositories = new List<Repository>();
            try
            {
                // Each root contributes a distinct fingerprint. The fifth snapshot evicts the oldest.
                for (var index = 0; index <= defaultCacheCapacity; index++)
                    repositories.Add(new Repository());

                while (!stop.IsCancellationRequested)
                {
                    await fillRequested.WaitAsync(stop.Token);
                    foreach (var repository in repositories)
                    {
                        var selection = repository.ReadThroughDefaultCache();
                        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, selection.Outcome);
                        Assert.Equal(ReverseDependencyCacheDisposition.Miss, selection.CacheReceipt?.Disposition);
                    }
                    overfilled.Release();
                }
            }
            finally
            {
                foreach (var repository in repositories)
                    repository.Dispose();
            }
        });
        var clearTask = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await overfilled.WaitAsync(stop.Token);
                ReverseDependencyTestImpactReader.ClearCacheForTests();
                cleared.Release();
            }
        });
        var backgroundTasks = Task.WhenAll(fillTask, clearTask);

        var attempted = 0;
        var failed = 0;
        var churnCycles = 0;
        var diagnostics = new List<string>();
        try
        {
            await RunChurnCycleAsync();
            for (var iteration = 1; iteration <= iterationCount; iteration++)
            {
                attempted++;
                string? failure = null;
                var churnCycle = Task.CompletedTask;
                try
                {
                    using var repository = new Repository();
                    var baseline = repository.Read(bypassCache: false);

                    // A shared-cache baseline would be gone before the selected read.
                    churnCycle = RunChurnCycleAsync();
                    await churnCycle;

                    var selected = repository.Read(ranges, bypassCache: false);
                    var baselineClassesMatch = baseline.TestClassNames.SequenceEqual(["ChangedTypeTests", "UntouchedTypeTests"]);
                    var selectedClassesMatch = selected.TestClassNames.SequenceEqual(["ChangedTypeTests"]);
                    if (baseline.Outcome != ReverseDependencySelectionOutcome.Resolved
                        || !baselineClassesMatch
                        || selected.Outcome != ReverseDependencySelectionOutcome.Resolved
                        || !selectedClassesMatch
                        || selected.CacheReceipt?.Disposition != ReverseDependencyCacheDisposition.Hit)
                    {
                        failure = $"baseline={baseline.Outcome} [{string.Join(", ", baseline.TestClassNames)}], "
                            + $"selected={selected.Outcome} [{string.Join(", ", selected.TestClassNames)}], "
                            + $"cache={selected.CacheReceipt?.Disposition.ToString() ?? "missing"}";
                    }
                }
                catch (Exception exception) when (churnCycle.IsCompletedSuccessfully)
                {
                    failure = exception.ToString();
                }

                if (failure is not null)
                {
                    failed++;
                    if (diagnostics.Count < 5)
                        diagnostics.Add($"Iteration {iteration}: {failure}");
                }
            }
        }
        finally
        {
            stop.Cancel();
            try
            {
                await backgroundTasks.WaitAsync(HangTimeout);
            }
            catch (OperationCanceledException) when (backgroundTasks.IsCanceled)
            {
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException("Default-cache churn tasks did not stop after cancellation.", exception);
            }
        }

        var summary = $"attempted={attempted} failed={failed} churnCycles={churnCycles}";
        output.WriteLine(summary);
        Assert.True(attempted == iterationCount && failed == 0 && churnCycles == attempted + 1,
            string.Join(Environment.NewLine, diagnostics.Prepend(summary)));

        async Task RunChurnCycleAsync()
        {
            fillRequested.Release();
            var cycleFinished = cleared.WaitAsync(HangTimeout, stop.Token);
            var finished = await Task.WhenAny(cycleFinished, fillTask, clearTask);
            await finished;
            Assert.Same(cycleFinished, finished);
            Assert.True(await cycleFinished, "The default-cache overfill and clear cycle did not finish.");
            churnCycles++;
        }
    }
}
