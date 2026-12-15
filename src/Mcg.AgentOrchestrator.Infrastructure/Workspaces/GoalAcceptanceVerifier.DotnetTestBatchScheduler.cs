using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceDotnetTestBatchGroup<TCheck>(int Index, TCheck[] Checks, bool IsInfrastructurePartition);

internal static class AcceptanceDotnetTestBatchScheduler
{
    internal static bool CanOverlap<TCheck>(
        IReadOnlyList<TCheck> checks,
        bool slotLeaseAndBuildPhasePresent,
        int budget,
        Func<TCheck, bool> isMtpDotnetTest,
        Func<TCheck, bool> isInfrastructurePartition,
        Func<TCheck, IReadOnlyCollection<string>> exclusiveResourceKeys)
    {
        if (!slotLeaseAndBuildPhasePresent || budget <= 1 || checks.Any(check => !isMtpDotnetTest(check)))
            return false;

        var partitions = checks.Select((check, index) => (check, index))
            .Where(item => isInfrastructurePartition(item.check)).ToArray();
        if (partitions.Length == 0 || partitions.Length == checks.Count ||
            partitions[^1].index - partitions[0].index + 1 != partitions.Length)
            return false;

        var partitionKeys = partitions.SelectMany(item => exclusiveResourceKeys(item.check))
            .Select(key => key.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !checks.Where(check => !isInfrastructurePartition(check))
            .SelectMany(exclusiveResourceKeys).Any(key => partitionKeys.Contains(key.Trim()));
    }

    internal static IReadOnlyList<AcceptanceDotnetTestBatchGroup<TCheck>> Group<TCheck>(
        IReadOnlyList<TCheck> checks,
        Func<TCheck, bool> isInfrastructurePartition)
    {
        var groups = new List<AcceptanceDotnetTestBatchGroup<TCheck>>();
        for (var index = 0; index < checks.Count;)
        {
            var isPartition = isInfrastructurePartition(checks[index]);
            var count = isPartition
                ? checks.Skip(index).TakeWhile(isInfrastructurePartition).Count()
                : 1;
            groups.Add(new(index, checks.Skip(index).Take(count).ToArray(), isPartition));
            index += count;
        }
        return groups;
    }

    internal static async Task<IReadOnlyList<TPart>> RunAsync<TCheck, TPart>(
        IReadOnlyList<AcceptanceDotnetTestBatchGroup<TCheck>> groups,
        int budget,
        Task buildCompleted,
        Func<bool> prebuildPassed,
        Func<bool> sharedApparatusInvalidated,
        Func<AcceptanceDotnetTestBatchGroup<TCheck>, SemaphoreSlim, CancellationToken, Task<TPart>> runPartitionGroup,
        Func<TCheck, CancellationToken, Task<(TPart Part, bool StopBatch)>> runSingleCheck,
        CancellationToken cancellationToken,
        Func<TCheck, AcceptanceLaneWaitCollector.Occurrence?>? observe = null,
        Func<TCheck, IReadOnlyCollection<string>>? exclusiveResourceKeys = null)
        where TPart : class
    {
        using var slots = new SemaphoreSlim(budget);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var failures = new ConcurrentQueue<Exception>();
        var parts = new TPart?[groups.Sum(group => group.Checks.Length)];
        var keyGates = new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        var keyGatesByGroup = new IReadOnlyList<SemaphoreSlim>?[parts.Length];
        var followersEligible = false;

        async Task RunGroupAsync(AcceptanceDotnetTestBatchGroup<TCheck> group)
        {
            AcceptanceLaneWaitCollector.Occurrence? wait = null;
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                if (sharedApparatusInvalidated())
                    return;
                if (group.IsInfrastructurePartition)
                {
                    parts[group.Index] = await runPartitionGroup(group, slots, stop.Token).ConfigureAwait(false);
                    return;
                }

                if (observe is not null)
                {
                    try { wait = observe(group.Checks[0]); }
                    catch (Exception) { /* An optional observer has no scheduling authority. */ }
                    wait?.Expect("scheduler-slot");
                }
                // The first group may own prebuild. Its pre-eligibility slot acquisition
                // remains unknown rather than being counted as ready-and-waiting.
                if (followersEligible)
                {
                    wait?.Ready();
                    wait?.Start("scheduler-slot");
                }
                var groupKeyGates = keyGatesByGroup[group.Index] ?? [];
                var acquiredKeys = 0;
                var acquiredSlot = false;
                try
                {
                    // A check waiting for an exclusive key leaves the shared slots available.
                    foreach (var keyGate in groupKeyGates)
                    {
                        await keyGate.WaitAsync(stop.Token).ConfigureAwait(false);
                        acquiredKeys++;
                    }

                    await slots.WaitAsync(stop.Token).ConfigureAwait(false);
                    acquiredSlot = true;
                    wait?.End("scheduler-slot", "slot-acquired");

                    stop.Token.ThrowIfCancellationRequested();
                    if (sharedApparatusInvalidated())
                        return;
                    var run = await runSingleCheck(group.Checks[0], stop.Token).ConfigureAwait(false);
                    parts[group.Index] = run.Part;
                    if (run.StopBatch)
                        await stop.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (acquiredSlot)
                        slots.Release();
                    while (acquiredKeys > 0)
                        groupKeyGates[--acquiredKeys].Release();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Stopped invocations have no verdict. Gate cancellation is propagated after draining.
            }
            catch (Exception exception)
            {
                failures.Enqueue(exception);
                await stop.CancelAsync().ConfigureAwait(false);
            }
            finally { wait?.Stop(stop.IsCancellationRequested ? "cancelled" : "scheduler-ended"); }
        }

        var started = new List<Task>(groups.Count);
        try
        {
            if (exclusiveResourceKeys is not null)
            {
                foreach (var group in groups.Where(group => !group.IsInfrastructurePartition))
                {
                    var keys = exclusiveResourceKeys(group.Checks[0]);
                    if (keys.Count == 0)
                        continue;

                    var groupKeyGates = new List<SemaphoreSlim>(keys.Count);
                    foreach (var key in InfrastructureShardResources.OrderKeys(keys).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!keyGates.TryGetValue(key, out var keyGate))
                        {
                            keyGate = new SemaphoreSlim(1, 1);
                            keyGates.Add(key, keyGate);
                        }
                        groupKeyGates.Add(keyGate);
                    }
                    keyGatesByGroup[group.Index] = groupKeyGates;
                }
            }

            // Preserve the first plan entry's build attribution and prevent a second consumer
            // from building in the same artifacts while the shared prebuild is still running.
            var owner = RunGroupAsync(groups[0]);
            started.Add(owner);
            await Task.WhenAny(buildCompleted, owner).ConfigureAwait(false);
            if (prebuildPassed() && !stop.IsCancellationRequested)
            {
                followersEligible = true;
                foreach (var group in groups.Skip(1))
                    started.Add(RunGroupAsync(group));
            }
            else
            {
                // A failed or absent prebuild retains the serial failure path and its receipts.
                await owner.ConfigureAwait(false);
                foreach (var group in groups.Skip(1))
                {
                    if (stop.IsCancellationRequested || sharedApparatusInvalidated())
                        break;
                    await RunGroupAsync(group).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                await Task.WhenAll(started).ConfigureAwait(false);
            }
            finally
            {
                foreach (var keyGate in keyGates.Values)
                    keyGate.Dispose();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (failures.TryPeek(out var failure))
            ExceptionDispatchInfo.Capture(failure).Throw();
        return parts.Where(part => part is not null).Select(part => part!).ToArray();
    }
}
