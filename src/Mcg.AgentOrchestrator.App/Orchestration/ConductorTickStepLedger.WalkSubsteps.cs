using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorTickStepLedger
{
    private readonly Dictionary<(GoalId Goal, string Candidate, string Name), WalkSubstepSample> _walkSubsteps = new();
    private WalkSubstepGoal? _walkSubstepGoal;
    private long _walkCandidateMemoHits, _walkCandidateMemoMisses;
    private GoalId? _walkVisitGoal;
    private readonly List<WalkSubstepGoal> _walkVisitAdvances = [];

    internal static T MeasureWalkAdvance<T>(GoalId goal, Func<string?> readCandidate, Func<T> advance)
    {
        var ledger = Current.Value;
        if (ledger is null || !ledger.HasOwnedWalkFrame() || ledger._walkSubstepGoal?.Goal == goal)
            return advance();

        var previous = ledger._walkSubstepGoal;
        var scope = new WalkSubstepGoal(goal);
        ledger._walkSubstepGoal = scope;
        try { return advance(); }
        finally
        {
            ledger._walkSubstepGoal = previous;
            if (ledger._walkVisitGoal == goal)
                ledger._walkVisitAdvances.Add(scope);
            if (scope.Samples.Count != 0)
            {
                var candidate = scope.Candidate ?? readCandidate() ?? "unknown";
                foreach (var (name, sample) in scope.Samples)
                    AddWalkSubstep(ledger._walkSubsteps, (goal, candidate, name), sample);
            }
        }
    }

    internal Dictionary<string, WalkVisitTiming> MarkWalkVisit(GoalId goal)
    {
        _walkVisitGoal = goal;
        _walkVisitAdvances.Clear();
        lock (_gate)
        {
            return _steps.Where(entry => IsWalkVisitStep(entry.Key))
                .ToDictionary(entry => entry.Key.Name, entry => new WalkVisitTiming(
                    entry.Value.InclusiveWallTicks, entry.Value.InclusiveTicks, entry.Value.Calls,
                    entry.Value.WallTicks, entry.Value.Ticks), StringComparer.Ordinal);
        }
    }

    internal string? ReadWalkVisitCandidate() =>
        _walkVisitAdvances.LastOrDefault(scope => scope.Candidate is not null)?.Candidate;

    internal IReadOnlyList<WalkVisitStep> ReadWalkVisitSteps(Dictionary<string, WalkVisitTiming> start)
    {
        var steps = new Dictionary<string, (long WallTicks, long CpuTicks)>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var (key, timing) in _steps)
            {
                if (!IsWalkVisitStep(key)) continue;
                var before = start.GetValueOrDefault(key.Name);
                if (timing.Calls > before.Calls)
                    steps.Add(key.Name, (timing.WallTicks - before.SelfWallTicks, timing.Ticks - before.SelfCpuTicks));
            }
        }

        var substeps = new Dictionary<string, WalkSubstepSample>(StringComparer.Ordinal);
        foreach (var scope in _walkVisitAdvances)
        {
            foreach (var (name, sample) in scope.Samples)
                substeps[name] = substeps.GetValueOrDefault(name).Add(sample);
        }
        foreach (var (name, sample) in substeps)
            steps.TryAdd(name, (sample.WallTicks, sample.CpuTicks));

        return steps.Where(entry => entry.Value.WallTicks > 0 || entry.Value.CpuTicks > 0)
            .OrderByDescending(entry => entry.Value.WallTicks)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Take(3)
            .Select(entry => new WalkVisitStep(entry.Key, entry.Value.WallTicks, entry.Value.CpuTicks))
            .ToArray();
    }

    private static bool IsWalkVisitStep((string Phase, string Name) key) =>
        key.Phase == "walk";

    internal readonly record struct WalkVisitTiming(long InclusiveWallTicks, long InclusiveCpuTicks, long Calls,
        long SelfWallTicks, long SelfCpuTicks);
    internal sealed record WalkVisitStep(string Name, long WallTicks, long CpuTicks);

    internal static string? ObserveWalkSubstepCandidate(string? revision)
    {
        var ledger = Current.Value;
        if (ledger is not null && Environment.CurrentManagedThreadId == ledger._ownerThread &&
            ledger._walkSubstepGoal is { } scope && ConductorGitRevisionReader.IsValid(revision))
            scope.Candidate = revision;
        return revision;
    }

    internal static T MeasureWalkSubstep<T>(string name, Func<T> action)
    {
        using var timing = OpenWalkSubstep(name);
        return action();
    }

    internal static void MeasureWalkSubstep(string name, Action action)
    {
        using var timing = OpenWalkSubstep(name);
        action();
    }

    internal static IDisposable? OpenWalkSubstep(string name)
    {
        var ledger = Current.Value;
        if (ledger is null || Environment.CurrentManagedThreadId != ledger._ownerThread ||
            ledger._walkSubstepGoal is not { } scope)
            return null;

        return new WalkSubstepTimer(ledger, scope, name);
    }

    internal static void CountWalkCandidateMemo(bool hit)
    {
        var ledger = Current.Value;
        if (ledger is null || Environment.CurrentManagedThreadId != ledger._ownerThread || ledger._walkSubstepGoal is null)
            return;

        if (hit) ledger._walkCandidateMemoHits++;
        else ledger._walkCandidateMemoMisses++;
        ledger._probe?.Invoke(hit ? "candidate-structural-memo-hit" : "candidate-structural-memo-miss");
    }

    // These inclusive samples leave the existing exclusive walk-step accounting intact.
    internal string FormatWalkSubsteps()
    {
        if (_walkCandidateMemoHits == 0 && _walkCandidateMemoMisses == 0 &&
            !_walkSubsteps.Keys.Any(key => key.Candidate != "unknown"))
            return "";

        var totals = _walkSubsteps.GroupBy(entry => entry.Key.Name, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key}:{group.Aggregate(default(WalkSubstepSample), (total, entry) => total.Add(entry.Value)).Format()}");
        var hot = _walkSubsteps.Where(entry => entry.Key.Candidate != "unknown")
            .OrderByDescending(entry => entry.Value.WallTicks)
            .ThenBy(entry => entry.Key.Goal.Value, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Candidate, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Name, StringComparer.Ordinal)
            .Take(5)
            .Select(entry => $"{Prefix(entry.Key.Goal.Value)}@{Prefix(entry.Key.Candidate)}/{entry.Key.Name}:{entry.Value.Format()}");
        return FormattableString.Invariant($" walk_substeps={JoinWalkSubsteps(totals)} walk_substep_hot={JoinWalkSubsteps(hot)} walk_candidate_memo=hits:{_walkCandidateMemoHits},misses:{_walkCandidateMemoMisses}");
    }

    private static string Prefix(string value) => value[..Math.Min(8, value.Length)];

    private static string JoinWalkSubsteps(IEnumerable<string> entries)
    {
        var text = string.Join(',', entries);
        return text.Length == 0 ? "none" : text;
    }

    private static void AddWalkSubstep<TKey>(Dictionary<TKey, WalkSubstepSample> samples, TKey key,
        WalkSubstepSample sample) where TKey : notnull =>
        samples[key] = samples.GetValueOrDefault(key).Add(sample);

    private sealed class WalkSubstepGoal(GoalId goal)
    {
        internal GoalId Goal { get; } = goal;
        internal string? Candidate { get; set; }
        internal Dictionary<string, WalkSubstepSample> Samples { get; } = new(StringComparer.Ordinal);
    }

    private readonly record struct WalkSubstepSample(long WallTicks, long CpuTicks, long Calls)
    {
        internal WalkSubstepSample Add(WalkSubstepSample other) =>
            new(WallTicks + other.WallTicks, CpuTicks + other.CpuTicks, Calls + other.Calls);

        internal string Format() => FormattableString.Invariant(
            $"{WallTicks / TimeSpan.TicksPerMillisecond}:{CpuTicks / TimeSpan.TicksPerMillisecond}:{Calls}");
    }

    private sealed class WalkSubstepTimer(ConductorTickStepLedger ledger, WalkSubstepGoal goal, string name) : IDisposable
    {
        private readonly ConductorBatchLoop.DiagnosticTimer _wall = ConductorBatchLoop.StartDiagnosticTimer();
        private readonly TimeSpan _cpuStart = ledger._cpu();

        public void Dispose() => AddWalkSubstep(goal.Samples, name,
            new(_wall.Elapsed.Ticks, Math.Max(0, (ledger._cpu() - _cpuStart).Ticks), 1));
    }
}
