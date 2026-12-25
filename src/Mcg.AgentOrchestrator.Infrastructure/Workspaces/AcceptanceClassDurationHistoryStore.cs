using Mcg.AgentOrchestrator.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Successful attempt observations only, oldest first in a bounded per-class window.
internal static class AcceptanceClassDurationHistoryStore
{
    internal const string FileName = "acceptance-class-duration-history.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal sealed record Sample(string AttemptId, string Lane, string ClassName, double Seconds,
        double? SlotHeldSeconds = null, int? SlotCount = null, int? ConcurrentLaneCount = null,
        [property: JsonConverter(typeof(LaunchCountConverter))] decimal? Launches = null,
        [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double? CreateMilliseconds = null);
    internal sealed record MedianObservation(double Seconds, int SampleCount);
    private sealed record Store(int Version, Dictionary<string, List<Sample>> Classes);

    internal static string ResolveStorePath(string worktreePath) => Path.Combine(HostLedgerStateDirectory.Resolve(worktreePath), FileName);

    internal static IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input> ReadModelInputs(
        string worktreePath, int window, out string? failureReason) =>
        ReadModelInputs(worktreePath, window, includeLaunchCosts: false, out failureReason, out _);

    internal static IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input> ReadModelInputs(
        string worktreePath, int window, out string? failureReason, out AcceptanceClassLaunchCosts launchCosts) =>
        ReadModelInputs(worktreePath, window, includeLaunchCosts: true, out failureReason, out launchCosts);

    private static IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input> ReadModelInputs(
        string worktreePath, int window, bool includeLaunchCosts, out string? failureReason,
        out AcceptanceClassLaunchCosts launchCosts)
    {
        failureReason = null;
        launchCosts = AcceptanceClassLaunchCosts.Empty;
        try
        {
            var store = Read(ResolveStorePath(worktreePath));
            var inputs = store.Classes.Where(pair => pair.Value.Count > 0)
                .ToDictionary(pair => pair.Key, pair =>
                {
                    var samples = pair.Value.TakeLast(window).ToArray();
                    var held = samples.Where(sample => sample.SlotHeldSeconds.HasValue)
                        .Select(sample => sample.SlotHeldSeconds!.Value).ToArray();
                    var slots = samples.Where(sample => sample.SlotCount.HasValue)
                        .Select(sample => (double)sample.SlotCount!.Value).ToArray();
                    return new AcceptanceLaneWallModel.Input(NearestRankP75(samples.Select(sample => sample.Seconds)),
                        held.Length == 0 ? null : AcceptanceBalancedLanePacker.Median(held),
                        slots.Length == 0 ? null : (int)Math.Ceiling(AcceptanceBalancedLanePacker.Median(slots)));
                }, StringComparer.Ordinal);
            if (includeLaunchCosts) launchCosts = ReadLaunchCosts(store, window);
            return inputs;
        }
        catch (Exception error)
        {
            failureReason = "class-history-read:" + error.GetType().Name;
            return new Dictionary<string, AcceptanceLaneWallModel.Input>(StringComparer.Ordinal);
        }
    }

    internal static AcceptanceClassLaunchCosts ReadLaunchCosts(string worktreePath, int window, out string? failureReason)
    {
        failureReason = null;
        try { return ReadLaunchCosts(Read(ResolveStorePath(worktreePath)), window); }
        catch (Exception error)
        {
            failureReason = "class-history-read:" + error.GetType().Name;
            return AcceptanceClassLaunchCosts.Empty;
        }
    }

    private static AcceptanceClassLaunchCosts ReadLaunchCosts(Store store, int window)
    {
        var costs = new Dictionary<string, (decimal Launches, double CreateMilliseconds)>(StringComparer.Ordinal);
        foreach (var (name, history) in store.Classes)
        {
            var samples = history.TakeLast(window)
                .Where(sample => sample.Launches.HasValue && sample.CreateMilliseconds.HasValue).ToArray();
            if (samples.Length == 0) continue;
            var launches = samples.Select(sample => sample.Launches.GetValueOrDefault()).Order().ToArray();
            var middle = launches.Length / 2;
            var medianLaunches = launches.Length % 2 == 0
                ? launches[middle - 1] + (launches[middle] - launches[middle - 1]) / 2
                : launches[middle];
            costs.Add(name, (medianLaunches,
                AcceptanceBalancedLanePacker.Median(samples.Select(sample => sample.CreateMilliseconds.GetValueOrDefault()))));
        }
        return AcceptanceClassLaunchCosts.FromMedians(costs);
    }

    private static double NearestRankP75(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) throw new ArgumentException("A percentile requires observations.", nameof(values));
        var rank = (int)Math.Ceiling(0.75 * sorted.Length);
        return sorted[rank - 1];
    }

    private static bool ValidModelFields(Sample sample) =>
        (sample.SlotHeldSeconds is null || double.IsFinite(sample.SlotHeldSeconds.Value) && sample.SlotHeldSeconds >= 0) &&
        (sample.SlotCount is null || sample.SlotCount > 0) &&
        (sample.ConcurrentLaneCount is null || sample.ConcurrentLaneCount > 0);

    private static bool ValidLaunchFields(Sample sample) =>
        sample.Launches is null or >= 0 &&
        (sample.CreateMilliseconds is null || double.IsFinite(sample.CreateMilliseconds.Value) && sample.CreateMilliseconds >= 0);

    internal static IReadOnlyDictionary<string, double> ReadMedians(string worktreePath, int window) =>
        ReadMedians(worktreePath, window, out _);

    internal static IReadOnlyDictionary<string, double> ReadMedians(string worktreePath, int window,
        out string? failureReason) => ReadMedianObservations(worktreePath, window, out failureReason)
        .ToDictionary(pair => pair.Key, pair => pair.Value.Seconds, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, MedianObservation> ReadMedianObservations(string worktreePath, int window,
        out string? failureReason) => ReadObservations(worktreePath, window,
            samples => new MedianObservation(AcceptanceBalancedLanePacker.Median(samples), samples.Length), out failureReason);

    internal static IClassDurationHistory ReadMaximumObservations(string worktreePath) =>
        new AcceptanceClassDurationHistoryAdapter(ReadObservations(worktreePath,
            new AcceptanceBalancedLanePoolSettings().HistoryWindow, samples => samples.Max(), out _));

    private static IReadOnlyDictionary<string, T> ReadObservations<T>(string worktreePath, int window,
        Func<double[], T> summarize, out string? failureReason)
    {
        failureReason = null;
        try
        {
            return Read(ResolveStorePath(worktreePath)).Classes.Where(pair => pair.Value.Count > 0)
                .ToDictionary(pair => pair.Key, pair =>
                {
                    var samples = pair.Value.TakeLast(window).Select(sample => sample.Seconds).ToArray();
                    return summarize(samples);
                }, StringComparer.Ordinal);
        }
        catch (Exception error)
        {
            failureReason = "class-history-read:" + error.GetType().Name;
            return new Dictionary<string, T>(StringComparer.Ordinal);
        }
    }

    internal static string? RecordAttempt(string worktreePath, string attemptId, IReadOnlyList<Sample> samples,
        int window, bool completed, bool passed)
    {
        if (!completed || !passed || samples.Count == 0) return null;
        if (window is < 1 or > 100 || string.IsNullOrWhiteSpace(attemptId) || samples.Any(sample =>
                sample.AttemptId != attemptId || string.IsNullOrWhiteSpace(sample.ClassName) ||
                string.IsNullOrWhiteSpace(sample.Lane) || !double.IsFinite(sample.Seconds) || sample.Seconds < 0 ||
                !ValidModelFields(sample) || !ValidLaunchFields(sample)))
            return "class-history-invalid-sample";
        var acquired = false;
        Mutex? mutex = null;
        try
        {
            var path = Path.GetFullPath(ResolveStorePath(worktreePath));
            var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            mutex = new Mutex(false, "mcg-class-history-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return "class-history-lock-timeout";
            var store = Read(path);
            foreach (var group in samples.GroupBy(sample => sample.ClassName, StringComparer.Ordinal))
            {
                var history = store.Classes.GetValueOrDefault(group.Key) ?? [];
                if (history.Any(sample => sample.AttemptId == attemptId)) continue;
                // A scanner-missed class can also match a constrained lane. Never count a
                // duplicate execution as two observations for the same attempt.
                history.Add(group.OrderByDescending(sample => sample.Seconds).ThenBy(sample => sample.Lane, StringComparer.Ordinal).First());
                store.Classes[group.Key] = history.TakeLast(window).ToList();
            }
            foreach (var name in store.Classes.Keys.ToArray()) store.Classes[name] = store.Classes[name].TakeLast(window).ToList();
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(store, JsonOptions));
            return null;
        }
        catch (Exception error) { return "class-history-write:" + error.GetType().Name; }
        finally
        {
            try { if (acquired) mutex!.ReleaseMutex(); } catch (Exception) { }
            mutex?.Dispose();
        }
    }

    private static Store Read(string path)
    {
        try
        {
            var store = JsonSerializer.Deserialize<Store>(SelectionFileReadProbe.ReadAllText(path), JsonOptions);
            if (store is null || store.Version != 1 || store.Classes is null || store.Classes.Any(pair =>
                    pair.Value is null || pair.Value.Any(sample => sample is null || sample.ClassName != pair.Key ||
                        string.IsNullOrWhiteSpace(sample.AttemptId) || string.IsNullOrWhiteSpace(sample.Lane) ||
                        !double.IsFinite(sample.Seconds) || sample.Seconds < 0 || !ValidModelFields(sample))))
                throw new InvalidDataException("Invalid class duration history store.");
            // A bad launch observation invalidates its sample while the rest of the store remains usable.
            foreach (var history in store.Classes.Values)
                history.RemoveAll(sample => !ValidLaunchFields(sample));
            return store;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { return new(1, new(StringComparer.Ordinal)); }
    }

    private sealed class LaunchCountConverter : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                // Mark an unrepresentable count so validation drops just this row.
                JsonTokenType.Number => reader.TryGetDecimal(out var value) ? value : -1,
                JsonTokenType.String when reader.GetString() is "NaN" or "Infinity" or "-Infinity" => -1,
                _ => throw new JsonException()
            };

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }
}
