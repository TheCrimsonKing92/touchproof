using Observation = Mcg.AgentOrchestrator.Infrastructure.AcceptanceClassDurationHistoryStore.MedianObservation;

namespace Mcg.AgentOrchestrator.Infrastructure;

// The upstream store contains Infrastructure gate observations only. Freeze it for this consumer.
internal sealed class AcceptanceClassDurationHistoryAdapter : IClassDurationHistory
{
    private readonly IReadOnlyDictionary<string, Observation> _observations;

    internal AcceptanceClassDurationHistoryAdapter(IReadOnlyDictionary<string, double> seconds)
        : this(seconds.ToDictionary(pair => pair.Key, pair => new Observation(pair.Value, 1), StringComparer.Ordinal)) { }

    private AcceptanceClassDurationHistoryAdapter(IReadOnlyDictionary<string, Observation> observations) =>
        _observations = observations.Where(pair => double.IsFinite(pair.Value.Seconds) && pair.Value.Seconds >= 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    internal static IClassDurationHistory Read(string worktreePath) => new AcceptanceClassDurationHistoryAdapter(
        AcceptanceClassDurationHistoryStore.ReadMedianObservations(worktreePath,
            new AcceptanceBalancedLanePoolSettings().HistoryWindow, out _));

    public double? PredictSeconds(string projectQualifiedClass) => PredictSeconds(projectQualifiedClass, 1);

    public double? PredictSeconds(string projectQualifiedClass, int minimumSamples)
    {
        const string prefix = "Infrastructure.Tests:";
        if (!projectQualifiedClass.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var name = projectQualifiedClass[prefix.Length..];
        if (_observations.TryGetValue(name, out var exact))
            return exact.SampleCount >= minimumSamples ? exact.Seconds : null;
        var shortName = name[(name.LastIndexOf('.') + 1)..];
        var matches = _observations.Where(pair => pair.Key[(pair.Key.LastIndexOf('.') + 1)..] == shortName).Take(2).ToArray();
        return matches.Length == 1 && matches[0].Value.SampleCount >= minimumSamples ? matches[0].Value.Seconds : null;
    }
}
