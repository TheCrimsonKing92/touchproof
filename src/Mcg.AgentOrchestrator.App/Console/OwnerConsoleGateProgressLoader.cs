using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleGateProgressLoader(string logPath, string manifestPath, string durationPath, TimeProvider clock,
    string? executorConfigPath = null, int? coreBudget = null,
    OwnerConsoleJsonlTail? conductTail = null, OwnerConsoleJsonlTail? durationTail = null,
    OwnerConsoleHostRowOwner? owners = null, Func<string, string>? readManifest = null,
    Func<string, IReadOnlyList<RemoteLaneExecutorEntry>>? readExecutors = null,
    Func<string, string, AcceptanceGateLanePlan?>? readLanePlan = null,
    Func<GateLoadContextProbe.LiveGateOccupant, DateTimeOffset?>? occupantStartedAt = null,
    string? operatorAttemptDirectory = null)
{
    private static readonly OwnerConsoleGateFailureNames FailureNames = new();
    private readonly OwnerConsoleJsonlTail _conductTail = conductTail ?? new(logPath);
    private readonly OwnerConsoleJsonlTail _durationTail = durationTail ?? new(durationPath);
    private readonly OwnerConsoleStampedFileCache<ManifestFacts> _manifest =
        new(manifestPath, path => ParseManifest((readManifest ?? File.ReadAllText)(path)));
    private readonly OwnerConsoleStampedFileCache<OwnerConsoleGateExecutorSlots[]>? _executors =
        executorConfigPath is null ? null :
            new(executorConfigPath, path => ReadExecutorSlots(path, readExecutors));
    private readonly OwnerConsoleGateLanePlanCache _lanePlans = new(readLanePlan);
    private readonly OwnerConsoleMainVerificationProgress _mainVerification = new(manifestPath, operatorAttemptDirectory,
        directory => Directory.EnumerateFiles(directory, $"operator-gate-*.{GateHeartbeatArtifacts.FileName}"));

    internal OwnerConsoleGateProgress? Load(IReadOnlyDictionary<string, string> titles)
    {
        try
        {
            var now = clock.GetUtcNow();
            var events = _conductTail.Select("gate-progress", OwnerConsoleGateProgress.ParseEvent, 1_048_576)
                .OfType<OwnerConductEvent>().ToArray();
            var manifest = _manifest.Get();
            var executors = LoadExecutorSlots();
            var history = File.Exists(durationPath)
                ? _durationTail.Select("lane-duration", ParseDuration, long.MaxValue).OfType<OwnerConsoleGateDuration>().ToArray()
                : [];
            var capacity = new OwnerConsoleGateCapacity(executors,
                Math.Min(manifest.MaxConcurrentShards, coreBudget ?? Math.Max(1, Environment.ProcessorCount / 2)), owners);
            var lanePlans = _lanePlans.BeginLoad();
            var gate = OwnerConsoleGateProgressReader.Build(now, events, manifest.Lanes, history,
                id => titles.FirstOrDefault(pair => pair.Key.StartsWith(id, StringComparison.Ordinal)).Value,
                capacity: capacity.LocalBudget, executors: executors, readPlan: lanePlans.Read);
            var evidence = _conductTail.Select("host-evidence", OwnerConsoleHostEvidenceRuns.Parse, 1_048_576).ToArray();
            var reproductions = _conductTail.Select("train-reproduction", OwnerConsoleGateProgress.ParseEvent, 1_048_576)
                .OfType<OwnerConductEvent>().ToArray();
            var result = gate with
            {
                Ended = OwnerConsoleGateEnd.Read(events),
                Capacity = capacity,
                HostActivity = OwnerConsoleHostEvidenceRuns.Fold(evidence, now),
                EvidenceEnded = evidence.Select(entry => entry?.End).OfType<OwnerConsoleEvidenceAttemptEnd>().ToArray(),
                Lanes = OwnerConsoleGateReproduction.Attach(gate with { Lanes = LoadLanes(gate.Lanes) }, reproductions),
                OtherLiveGates = gate.OtherLiveGates?.Select(other => other with
                {
                    Lanes = OwnerConsoleGateReproduction.Attach(other with { Lanes = LoadLanes(other.Lanes) }, reproductions)
                }).ToArray(),
                MemberViews = gate.MemberViews?.ToDictionary(pair => pair.Key, pair => Enrich(pair.Value)),
                Executions = gate.Executions?.Select(Enrich).ToArray()
            };
            result = result with
            {
                AcceptanceOccupants = OwnerConsoleAcceptanceOccupants.Capture(result, now, occupantStartedAt,
                    (occupant, prefix, start) => _mainVerification.Build(occupant, prefix, start, now, manifest.Lanes, history,
                        lanePlans.Read, capacity, executors.Where(executor => executor.Enabled).Sum(executor => Math.Max(0, executor.Slots))))
            };
            lanePlans.Complete();
            return result;

            OwnerConsoleGateProgress Enrich(OwnerConsoleGateProgress snapshot) => snapshot with
            {
                Capacity = capacity,
                ConcurrentRuns = snapshot.ConcurrentRuns?.Select(Enrich).ToArray(),
                Lanes = OwnerConsoleGateReproduction.Attach(snapshot with { Lanes = LoadLanes(snapshot.Lanes) }, reproductions)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or
            InvalidOperationException or FormatException or ArgumentException or NotSupportedException or System.Security.SecurityException or
            GateLoadContextProbe.LoadProbeUnavailableException)
        {
            return null;
        }
    }

    private OwnerConsoleGateExecutorSlots[] LoadExecutorSlots()
    {
        if (_executors is null) return [];
        try { return _executors.Get(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Stamp capture can fail before the configuration parser handles the path itself.
            return ReadExecutorSlots(executorConfigPath!, readExecutors);
        }
    }

    private static OwnerConsoleGateExecutorSlots[] ReadExecutorSlots(string path,
        Func<string, IReadOnlyList<RemoteLaneExecutorEntry>>? readExecutors) =>
        (readExecutors ?? RemoteLaneExecutorConfiguration.LoadExecutors)(path)
            .Select(executor => new OwnerConsoleGateExecutorSlots(executor.Id, executor.Slots, executor.AdmissionEnabled))
            .ToArray();

    private sealed record ManifestFacts(int MaxConcurrentShards, IReadOnlyList<OwnerConsoleGateManifestLane> Lanes);

    private static ManifestFacts ParseManifest(string text)
    {
        using var manifest = JsonDocument.Parse(text);
        var engine = manifest.RootElement.GetProperty("engine");
        var maxConcurrentShards = engine.TryGetProperty("maxConcurrentShards", out var shards) &&
            shards.ValueKind == JsonValueKind.Number && shards.TryGetInt32(out var value) && value > 0 ? value : 1;
        var lanes = engine.GetProperty("infrastructureTestLanes").EnumerateArray()
            .Select(lane => new OwnerConsoleGateManifestLane(lane.GetProperty("name").GetString()!,
                lane.GetProperty("estimatedSerialSeconds").GetDouble())).ToArray();
        return new(maxConcurrentShards, lanes);
    }

    private static IReadOnlyList<OwnerConsoleGateLane> LoadLanes(IReadOnlyList<OwnerConsoleGateLane> lanes) =>
        OwnerConsoleGateConfirmation.Attach(lanes.Select(row =>
        {
            if (row.State != OwnerConsoleGateLaneState.Done || row.Outcome != "failed" || row.IsAttribution) return row;
            var results = FailureNames.ReadOutcomes(row);
            return row with { FailingTestNames = results.FailureNames, SkippedTestCount = results.SkippedCount };
        }).ToArray(), FailureNames);

    private static OwnerConsoleGateDuration? ParseDuration(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return new(root.GetProperty("laneName").GetString()!, root.GetProperty("durationSeconds").GetDouble(),
                root.GetProperty("recordedAt").GetDateTimeOffset());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return null; }
    }
}
