namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class HostAttributionSampler(TimeProvider clock, ProcessOwnerRegistry registry, HostAttributionSampler.INativeReader native)
{
    internal static readonly TimeSpan SamplePeriod = TimeSpan.FromSeconds(5);

    private readonly Dictionary<long, GroupReading> _previousGroups = [];
    private HostAttributionCounters _previousHost, _previousConductor;
    private long? _previousTimestamp;

    internal static IDisposable? Start(string worktreePath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var registry = new ProcessOwnerRegistry();
        if (!registry.TryInstall())
        {
            registry.Dispose();
            return null;
        }
        try
        {
            return new HostAttributionSession(registry, new HostAttributionStore(
                HostAttributionStore.Beside(GateHostSampleLedger.ResolveStorePath(worktreePath))));
        }
        catch
        {
            registry.Dispose();
            throw;
        }
    }

    internal HostAttributionSample? TakeSample()
    {
        var now = clock.GetTimestamp();
        var observedAt = clock.GetUtcNow();
        var elapsed = _previousTimestamp is { } previous ? clock.GetElapsedTime(previous, now).Ticks : 0;
        var hostReading = native.ReadHost();
        var conductorReading = native.ReadConductor();
        var owners = new Dictionary<string, HostAttributionMeters>(StringComparer.Ordinal);
        foreach (var owner in HostAttributionSample.OwnerNames)
            owners.Add(owner, HostAttributionMeters.Zero);

        owners[HostAttributionSample.Conductor] = conductorReading.Since(_previousConductor, elapsed);
        var seen = new HashSet<long>();
        var gateRunning = false;
        registry.Observe(entry =>
        {
            var current = native.ReadGroup(entry);
            var hadBaseline = _previousGroups.TryGetValue(entry.Id, out var baseline);
            if (!current.Available)
            {
                if (entry.RetireWhenEmpty && entry.Handle is null)
                {
                    registry.Drop(entry.Id);
                    return;
                }
                if (!hadBaseline && entry.JobName is not null)
                    return; // Reserved, but the holder has yet to create its named job.

                seen.Add(entry.Id);
                // Keep the group known, but a delta needs a reading from the previous sample.
                _previousGroups[entry.Id] = new(default, default, baseline.Active, Available: false);
                Accumulate(entry.Owner, default, default);
                return;
            }

            var validBaseline = hadBaseline || !entry.Existing;
            if (validBaseline)
            {
                var group = current.Total.Since(hadBaseline ? baseline.Total : HostAttributionCounters.Zero, elapsed);
                var model = current.Model.Since(hadBaseline ? baseline.Model : HostAttributionCounters.Zero, elapsed);
                Accumulate(entry.Owner, group, model);
                gateRunning |= entry.Owner == ProcessOwnerKind.Gate && group.ProcessesCreated > 0;
            }
            else
            {
                Accumulate(entry.Owner,
                    new(null, current.Total.CommittedBytes, null, null, null),
                    new(null, current.Model.CommittedBytes, null, null, null));
            }

            gateRunning |= entry.Owner == ProcessOwnerKind.Gate && (current.Active || hadBaseline && baseline.Active);
            if (entry.Final.HasValue || entry.RetireWhenEmpty && !current.Active)
            {
                if (!entry.Final.HasValue)
                    registry.Drop(entry.Id);
                native.Forget(entry.Id);
                return;
            }

            seen.Add(entry.Id);
            _previousGroups[entry.Id] = current;
        });
        foreach (var id in _previousGroups.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            native.Forget(id);
            _previousGroups.Remove(id);
        }

        var host = hostReading.Since(_previousHost, elapsed);
        _previousHost = hostReading;
        _previousConductor = conductorReading;
        _previousTimestamp = now;
        if (elapsed <= 0)
            return null;

        var used = owners.Values.Aggregate(HostAttributionMeters.Zero, (sum, value) => sum.Add(value));
        owners[HostAttributionSample.NonOrchestrator] = host.Remainder(used);
        return new(observedAt, Environment.ProcessId, gateRunning, host, owners);

        void Accumulate(ProcessOwnerKind kind, HostAttributionMeters group, HostAttributionMeters model)
        {
            if (kind == ProcessOwnerKind.Worker)
            {
                model = model.AtMost(group);
                owners[HostAttributionSample.WorkerModel] = owners[HostAttributionSample.WorkerModel].Add(model);
                var children = group.Remainder(model);
                owners[HostAttributionSample.WorkerBuildTest] = owners[HostAttributionSample.WorkerBuildTest].Add(children);
                return;
            }
            var name = kind switch
            {
                ProcessOwnerKind.Evidence => HostAttributionSample.Evidence,
                ProcessOwnerKind.Repair => HostAttributionSample.Repair,
                ProcessOwnerKind.Gate => HostAttributionSample.Gate,
                ProcessOwnerKind.Conductor => HostAttributionSample.Conductor,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown process owner.")
            };
            owners[name] = owners[name].Add(group);
        }
    }

    internal readonly record struct GroupReading(
        HostAttributionCounters Total, HostAttributionCounters Model, bool Active, bool Available);

    internal interface INativeReader
    {
        HostAttributionCounters ReadHost();
        HostAttributionCounters ReadConductor();
        GroupReading ReadGroup(ProcessOwnerRegistration entry);
        void Forget(long id) { }
    }
}
