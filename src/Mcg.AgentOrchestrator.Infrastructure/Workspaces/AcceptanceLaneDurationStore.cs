using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Three samples are the minimum at which one anomalous run cannot control a median: with one
// sample it determines the value, and with two it still moves the midpoint by half its deviation.
// Below three, the reviewed authored seed remains the safer ordering hint. The median of the latest
// five samples tolerates two anomalies once full while adapting to a lasting lane or host cost shift
// after three new gate runs; a larger window would preserve the staleness this store exists to remove.
// Ordering cannot affect a gate verdict, so responsiveness is preferable to a slower estimator.
internal static class AcceptanceLaneDurationStore
{
    internal const int MinimumSamples = 3;
    internal const int TrailingSampleCount = 5;
    internal const string FileName = "acceptance-lane-durations.jsonl";
    private const int CurrentVersion = 1;
    private static readonly AsyncLocal<RecordingScope?> CurrentScope = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    internal static IDisposable PushRecordingScope(string worktreePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        var path = ResolveStorePath(worktreePath);
        var scope = new RecordingScope(CurrentScope.Value, path, LoadSnapshot(path));
        CurrentScope.Value = scope;
        return scope;
    }

    internal static string ResolveStorePath(string worktreePath) =>
        Path.Combine(
            AcceptancePartitionVerdictCache.ResolveHostStateRoot(worktreePath),
            ".orchestrator",
            FileName);

    internal static double ResolveSortSeconds(AcceptanceManifestCheck check) =>
        check.SelectedCosts?.Seconds ?? CurrentScope.Value?.ResolveSortSeconds(check) ??
        AcceptanceLaneSortEstimate.Resolve(null, [], check.EstimatedSerialSeconds, check.PackerWallSeconds);

    internal static BatchReport CreateBatchReport(IReadOnlyList<AcceptanceManifestCheck> dispatchedChecks,
        IReadOnlyList<AcceptanceManifestCheck> deferredChecks, Func<string, ExecutionTiming?> remoteTiming,
        Action<string>? progress, AcceptanceSelectedExecutionSession selectedExecution) =>
        new(dispatchedChecks.Concat(deferredChecks)
                .Where(check => GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _)).ToArray(),
            dispatchedChecks.Count(check => check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase)),
            remoteTiming, progress, selectedExecution.ReadSelectedProjectClassCosts(dispatchedChecks.Concat(deferredChecks)));

    internal sealed record ExecutionTiming(TimeSpan Elapsed, string Status, string Location);

    internal static string FormatLaneDuration(AcceptanceManifestCheck check, double predicted, ExecutionTiming? execution)
    {
        var actual = execution?.Elapsed.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ??
            "unavailable";
        var lane = GoalAcceptanceVerifier.QuoteProgressToken(check.Name);
        var indivisible = check.SelectedCosts?.Indivisible == true ? "true" : "false";
        var fallbackOversized = check.SelectedCosts?.FallbackOversized == true ? " fallback_oversized=true" : "";
        return FormattableString.Invariant(
            $"LANE_DURATION lane={lane} predicted_seconds={predicted:0.###} actual_seconds={actual} status={execution?.Status ?? "not-started"} location={execution?.Location ?? "unassigned"} indivisible={indivisible}{fallbackOversized}");
    }

    internal sealed class BatchReport : IDisposable
    {
        private readonly IReadOnlyDictionary<AcceptanceManifestCheck, double> _predictions;
        private readonly ConcurrentDictionary<AcceptanceManifestCheck, ExecutionTiming> _local = new();
        private readonly Func<string, ExecutionTiming?> _remoteTiming;
        private readonly Action<string>? _progress;

        internal BatchReport(IReadOnlyList<AcceptanceManifestCheck> checks, int executableLaneCount,
            Func<string, ExecutionTiming?> remoteTiming, Action<string>? progress,
            IEnumerable<(string Name, bool IsFallback)>? projectClassCosts = null)
        {
            _predictions = checks.Distinct().ToDictionary(check => check, ResolveSortSeconds);
            _remoteTiming = remoteTiming;
            _progress = progress;
            try
            {
                var selected = new HashSet<string>(StringComparer.Ordinal);
                var fallback = new HashSet<string>(StringComparer.Ordinal);
                var oversized = 0;
                foreach (var check in _predictions.Keys)
                {
                    if (check.SelectedCosts is not { } costs) continue;
                    selected.UnionWith(costs.ClassSeconds.Keys);
                    if (costs.FallbackClasses is { } fallbackClasses) fallback.UnionWith(fallbackClasses);
                    if (costs.FallbackOversized) oversized++;
                }
                foreach (var (name, isFallback) in projectClassCosts ?? [])
                {
                    selected.Add(name);
                    if (isFallback) fallback.Add(name);
                }

                WriteProgress(FormattableString.Invariant(
                    $"SELECTED_COST selected={selected.Count} measured={selected.Count - fallback.Count} fallback={fallback.Count} lanes={executableLaneCount} fallback_oversized={oversized}"));
            }
            catch (Exception) { /* Timing observations cannot change the gate verdict. */ }
        }

        internal async Task<(AcceptanceCheckResult Result, bool Retried)> MeasureLocalAsync(
            AcceptanceManifestCheck check, TimeProvider timeProvider,
            Func<Task<(AcceptanceCheckResult Result, bool Retried)>> execute, Func<bool>? superseded = null)
        {
            if (!_predictions.ContainsKey(check)) return await execute().ConfigureAwait(false);
            var started = timeProvider.GetTimestamp();
            try
            {
                var run = await execute().ConfigureAwait(false);
                if (!run.Result.TestResultIsExplicitCrossAttemptReuse)
                    Record(run.Result.Passed ? "passed" : "failed");
                return run;
            }
            catch (Exception exception)
            {
                Record(exception is OperationCanceledException ? "canceled" : "failed");
                throw;
            }

            // A local takeover that lost the lane leaves the deciding remote execution's timing in place.
            void Record(string status)
            {
                if (superseded?.Invoke() != true)
                    _local[check] = new(timeProvider.GetElapsedTime(started), status, "local");
            }
        }

        public void Dispose()
        {
            foreach (var (check, predicted) in _predictions)
            {
                try
                {
                    WriteProgress(FormatLaneDuration(check, predicted, _local.GetValueOrDefault(check) ?? _remoteTiming(check.Name)));
                }
                catch (Exception) { /* Timing observations cannot change the gate verdict. */ }
            }
        }

        private void WriteProgress(string line)
        {
            Console.WriteLine(line);
            _progress?.Invoke(line);
        }
    }

    internal static (double? MedianSeconds, int Samples) ResolveObservedSeconds(AcceptanceManifestCheck check) =>
        CurrentScope.Value?.ResolveObservedSeconds(check) ?? (null, 0);

    internal static (double? MedianSeconds, int Samples) ResolveLocalEstimate(AcceptanceManifestCheck check) =>
        CurrentScope.Value?.ResolveLocalEstimate(check) ?? (null, 0);

    internal static void Record(
        AcceptanceManifestCheck check,
        AcceptanceCheckResult result,
        TimeSpan elapsed) =>
        CurrentScope.Value?.Record(check, result, elapsed);

    internal static void RecordCheck(string checkName, bool passed, TimeSpan elapsed) =>
        CurrentScope.Value?.RecordCheck(checkName, passed, elapsed);

    internal static void Flush() => CurrentScope.Value?.Flush();

    private static Snapshot LoadSnapshot(string path)
    {
        try
        {
            var samples = new Dictionary<LaneKey, Queue<double>>();
            var nameSamples = new Dictionary<string, Queue<double>>(StringComparer.Ordinal);
            foreach (var line in SharedJsonlFile.ReadAllLines(path))
            {
                if (TryDeserialize(line) is not { } observation ||
                    observation.Version != CurrentVersion ||
                    string.IsNullOrWhiteSpace(observation.LaneName) ||
                    string.IsNullOrWhiteSpace(observation.FilterHash) ||
                    !IsValidDuration(observation.DurationSeconds))
                {
                    continue;
                }

                var key = new LaneKey(observation.LaneName, observation.FilterHash);
                if (!samples.TryGetValue(key, out var trailing))
                {
                    trailing = new Queue<double>(TrailingSampleCount);
                    samples.Add(key, trailing);
                }

                if (trailing.Count == TrailingSampleCount)
                {
                    trailing.Dequeue();
                }

                trailing.Enqueue(observation.DurationSeconds);

                if (!nameSamples.TryGetValue(observation.LaneName, out var nameTrailing))
                {
                    nameTrailing = new Queue<double>(TrailingSampleCount);
                    nameSamples.Add(observation.LaneName, nameTrailing);
                }

                if (nameTrailing.Count == TrailingSampleCount)
                {
                    nameTrailing.Dequeue();
                }

                nameTrailing.Enqueue(observation.DurationSeconds);
            }

            return new Snapshot(samples.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<double>)pair.Value.ToArray()),
                nameSamples.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<double>)pair.Value.ToArray(),
                    StringComparer.Ordinal));
        }
        catch (Exception exception) when (IsNonFatalStoreFailure(exception))
        {
            return Snapshot.Empty;
        }
    }

    private static AcceptanceLaneDurationObservation? TryDeserialize(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<AcceptanceLaneDurationObservation>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryCreateKey(AcceptanceManifestCheck check, out LaneKey key)
    {
        key = default;
        if (!GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out var filter))
        {
            return false;
        }

        key = new LaneKey(check.Name, GoalAcceptanceVerifier.ShortHash(filter));
        return true;
    }

    private static bool IsValidDuration(double seconds) =>
        double.IsFinite(seconds) && seconds > 0;

    private static bool IsNonFatalStoreFailure(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private readonly record struct LaneKey(string LaneName, string FilterHash);

    private sealed record AcceptanceLaneDurationObservation(
        int Version,
        string LaneName,
        string FilterHash,
        double DurationSeconds,
        DateTimeOffset RecordedAt);

    private sealed class Snapshot(
        IReadOnlyDictionary<LaneKey, IReadOnlyList<double>> samples,
        IReadOnlyDictionary<string, IReadOnlyList<double>> nameSamples)
    {
        internal static Snapshot Empty { get; } = new(
            new Dictionary<LaneKey, IReadOnlyList<double>>(),
            new Dictionary<string, IReadOnlyList<double>>(StringComparer.Ordinal));

        internal IReadOnlyList<double> NameSamples(string laneName) =>
            nameSamples.TryGetValue(laneName, out var values) ? values : [];

        internal (double? MedianSeconds, int Samples) ResolveObservedSeconds(LaneKey key)
        {
            if (!samples.TryGetValue(key, out var values)) return (null, 0);
            return (TryResolve(key, out var seconds) ? seconds : null, values.Count);
        }

        internal (double? MedianSeconds, int Samples) ResolveLocalEstimate(LaneKey key)
        {
            var current = ResolveObservedSeconds(key);
            return AcceptanceLaneLocalEstimate.Resolve(current.MedianSeconds, current.Samples, NameSamples(key.LaneName));
        }

        internal bool TryResolve(LaneKey key, out double seconds)
        {
            seconds = default;
            if (!samples.TryGetValue(key, out var values) || values.Count < MinimumSamples)
            {
                return false;
            }

            var ordered = values.Order().ToArray();
            var middle = ordered.Length / 2;
            seconds = ordered.Length % 2 == 1
                ? ordered[middle]
                : (ordered[middle - 1] + ordered[middle]) / 2d;
            return true;
        }
    }

    private sealed class RecordingScope(
        RecordingScope? previous,
        string path,
        Snapshot snapshot) : IDisposable
    {
        private readonly ConcurrentQueue<AcceptanceLaneDurationObservation> _observations = new();
        private int _flushed;
        private int _disposed;

        internal (double? MedianSeconds, int Samples) ResolveObservedSeconds(AcceptanceManifestCheck check) =>
            TryCreateKey(check, out var key) ? snapshot.ResolveObservedSeconds(key) : (null, 0);

        internal (double? MedianSeconds, int Samples) ResolveLocalEstimate(AcceptanceManifestCheck check) =>
            TryCreateKey(check, out var key) ? snapshot.ResolveLocalEstimate(key) : (null, 0);

        internal double ResolveSortSeconds(AcceptanceManifestCheck check) =>
            TryCreateKey(check, out var key)
                ? AcceptanceLaneSortEstimate.Resolve(
                    snapshot.TryResolve(key, out var observedSeconds) ? observedSeconds : null,
                    snapshot.NameSamples(key.LaneName),
                    check.EstimatedSerialSeconds,
                    check.PackerWallSeconds)
                : check.EstimatedSerialSeconds;

        internal void Record(
            AcceptanceManifestCheck check,
            AcceptanceCheckResult result,
            TimeSpan elapsed)
        {
            if (!result.Passed ||
                result.TestResultIsExplicitCrossAttemptReuse ||
                !TryCreateKey(check, out var key) ||
                !IsValidDuration(elapsed.TotalSeconds))
            {
                return;
            }

            _observations.Enqueue(new AcceptanceLaneDurationObservation(
                CurrentVersion,
                key.LaneName,
                key.FilterHash,
                elapsed.TotalSeconds,
                DateTimeOffset.UtcNow));
        }

        internal void RecordCheck(string checkName, bool passed, TimeSpan elapsed)
        {
            if (!passed || string.IsNullOrWhiteSpace(checkName) ||
                checkName.StartsWith("infrastructure tests:", StringComparison.Ordinal) ||
                !IsValidDuration(elapsed.TotalSeconds))
            {
                return;
            }

            _observations.Enqueue(new AcceptanceLaneDurationObservation(
                CurrentVersion, checkName, "check", elapsed.TotalSeconds, DateTimeOffset.UtcNow));
        }

        internal void Flush()
        {
            if (Interlocked.Exchange(ref _flushed, 1) != 0 || _observations.IsEmpty)
            {
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                SharedJsonlFile.AppendLines(
                    path,
                    _observations.Select(observation => JsonSerializer.Serialize(observation, JsonOptions)));
            }
            catch (Exception exception) when (IsNonFatalStoreFailure(exception))
            {
                // Observations affect scheduling only; store failure must never affect the gate verdict.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (ReferenceEquals(CurrentScope.Value, this))
            {
                CurrentScope.Value = previous;
            }
        }
    }
}
