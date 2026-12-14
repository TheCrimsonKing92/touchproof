using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// One offer owner per gate coordinator. The batch consumes results only after its host prebuild.
internal sealed class RemoteLaneEarlyOffer(RemoteLaneCoordinator coordinator) : IAsyncDisposable
{
    private static readonly ConditionalWeakTable<RemoteLaneCoordinator, RemoteLaneEarlyOffer> Owners = new();
    private readonly HashSet<string> _consulted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Offered> _adoptions = new(StringComparer.Ordinal);
    private readonly List<Task<RemoteLaneOutcome>> _startedTasks = [];
    private readonly ConcurrentDictionary<string, AcceptanceLaneDurationStore.ExecutionTiming> _timings = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private bool _hasStarted;
    private CancellationTokenSource? _cancellation;

    internal sealed record Context(Func<string, bool> Offer, Action<Check, RemoteLaneExecutorEntry>? Assigned,
        Func<Check, TimeSpan> Timeout, Func<Check, TimeSpan> Deadline, AcceptancePartitionVerdictCache? Cache,
        TimeProvider Time, Action<Check, string?, string, DateTimeOffset, TimeSpan, string>? Timeline = null);
    internal sealed record Offered(Task<RemoteLaneOutcome>? Remote, AcceptanceCheckResult? Reused,
        TimeSpan ReuseElapsed, RemoteLaneTakeover? Takeover = null);

    internal static RemoteLaneEarlyOffer For(RemoteLaneCoordinator coordinator) => Owners.GetValue(coordinator, value => new(value));
    internal Task OfferPassCompleted { get; private set; } = Task.CompletedTask;
    internal static IEnumerable<(Check Check, int Index)> Order(IReadOnlyList<Check> checks) => checks
        .Select((check, index) => (Check: check, Index: index))
        .OrderByDescending(shard => AcceptanceLaneDurationStore.ResolveSortSeconds(shard.Check)).ThenBy(shard => shard.Index);

    internal RemoteLaneEarlyOffer? Start(bool disabled, IReadOnlyList<Check> checks, Context context, CancellationToken token)
    {
        if (disabled || checks.Count == 0) return null;
        lock (_sync)
        {
            if (_hasStarted) return null;
            _hasStarted = true;
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            _cancellation = lifetime;
            OfferPassCompleted = Task.Run(async () =>
            {
                foreach (var shard in Order(checks))
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (await TryOfferAsync(shard.Check, context, lifetime.Token).ConfigureAwait(false) is not { } offered) continue;
                    _adoptions.Add(shard.Check.Name, offered);
                    if (offered.Remote is { } remote) _startedTasks.Add(remote);
                }
            }, CancellationToken.None);
            // A build failure can bypass adoption; keep faults observed while preserving them for the batch await.
            _ = OfferPassCompleted.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return this;
        }
    }

    // Called only after OfferPassCompleted: the background writer and batch reader never overlap.
    internal bool TryAdopt(string checkName, out Offered adopted) => _adoptions.Remove(checkName, out adopted!);

    internal AcceptanceLaneDurationStore.ExecutionTiming? GetExecutionTiming(string checkName) =>
        _timings.GetValueOrDefault(checkName);

    internal async Task<Offered?> TryOfferAsync(Check check, Context context, CancellationToken token)
    {
        if (_consulted.Contains(check.Name) || !coordinator.IsEligible(check) || !context.Offer(check.Name)) return null;
        token.ThrowIfCancellationRequested();
        var wait = coordinator.WaitCollector?.Begin(check.Name, "remote");
        wait?.Ready();
        wait?.Start("remote-claim");
        RemoteLaneExecutorEntry? entry;
        try { entry = await coordinator.ClaimForGateAsync(check, token).ConfigureAwait(false); }
        finally { wait?.End("remote-claim", token.IsCancellationRequested ? "cancelled" : "claim-returned"); }
        if (entry is null) return null;
        wait?.Admit();
        _consulted.Add(check.Name);
        var reuseStarted = context.Time.GetTimestamp();
        if (context.Cache?.TryReuse(check) is { } reused)
        {
            coordinator.Release(entry.Id, check.Name);
            return new(null, reused, context.Time.GetElapsedTime(reuseStarted));
        }
        var timeout = context.Timeout(check);
        var takeover = new RemoteLaneTakeover(coordinator.Clock, timeout,
            (phase, now, elapsed, fields) => context.Timeline?.Invoke(check, entry.Id, phase, now, elapsed, fields), token);
        context.Timeline?.Invoke(check, entry.Id, "remote-lane-offer", coordinator.Clock.GetUtcNow(), TimeSpan.Zero, "execution=remote");
        context.Assigned?.Invoke(check, entry);
        return new(RunAsync(), null, TimeSpan.Zero, takeover);

        async Task<RemoteLaneOutcome> RunAsync()
        {
            try
            {
                return await coordinator.RunRemoteAsync(check, entry, timeout, context.Deadline(check),
                    takeover.RemoteToken, wait, takeover, timing => _timings[check.Name] = timing).ConfigureAwait(false);
            }
            finally
            {
                takeover.ReleaseRemote();
                wait?.RecordExit();
            }
        }
    }

    internal void Cancel() => _cancellation?.Cancel();

    public async ValueTask DisposeAsync()
    {
        Cancel();
        try { await OfferPassCompleted.ConfigureAwait(false); } catch (Exception) { /* The batch observes pass failures. */ }
        try { await Task.WhenAll(_startedTasks).ConfigureAwait(false); } catch (Exception) { /* Drain before coordinator disposal. */ }
        _adoptions.Clear();
        _cancellation?.Dispose();
        _cancellation = null;
    }
}
