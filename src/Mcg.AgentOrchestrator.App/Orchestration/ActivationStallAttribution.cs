using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.TickStepLedgerReader;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ActivationStallAttribution
{
    // Allow ordinary tick-to-tick variation of 25%, but reject a substantially faster control.
    internal const double DominantPhaseDurationRatioTolerance = 1.25;

    internal sealed record Tick(int Number, string[] Goals, Dictionary<string, double> Phases, GoalWalk? Walk,
        string? Generation = null);
    internal sealed record Decision(bool StateDriven, string Evidence);

    internal static Decision Classify(Tick? stalled, Tick? restored, string? forced = null)
    {
        static KeyValuePair<string, double> Dominant(Tick? tick) =>
            tick?.Phases.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .FirstOrDefault() ?? default;

        static bool Complete(Tick? tick) => tick is { Number: > 0, Goals.Length: > 0, Walk: { } walk } &&
            walk.Tick == tick.Number && walk.Goals == tick.Goals.Length &&
            tick.Goals.All(id => !string.IsNullOrWhiteSpace(id)) &&
            tick.Goals.Distinct(StringComparer.Ordinal).Count() == walk.Goals &&
            tick.Phases.Count >= 2 &&
            tick.Phases.TryGetValue("per-goal-walk", out var duration) && duration == walk.ElapsedMs &&
            tick.Phases.All(p => !string.IsNullOrWhiteSpace(p.Key) && double.IsFinite(p.Value) && p.Value >= 0);

        static string Describe(Tick? tick, KeyValuePair<string, double> phase) => tick is null
            ? "unavailable"
            : FormattableString.Invariant($"generation={tick.Generation ?? "unavailable"} tick={tick.Number} goals={string.Join(',', tick.Goals)} dominant={phase.Key ?? "unavailable"} elapsed_ms={phase.Value} slowest={tick.Walk?.Slowest ?? "unavailable"} walk_steps={tick.Walk?.WalkSteps ?? "unavailable"}");

        var left = Dominant(stalled);
        var right = Dominant(restored);
        var ratio = Math.Max(left.Value, right.Value) / Math.Min(left.Value, right.Value);
        var reason = forced;
        if (reason is null)
        {
            if (!Complete(stalled) || !Complete(restored) || !double.IsFinite(ratio) || ratio < 1)
                reason = "insufficient-timings";
            else if (stalled!.Generation is not null && stalled.Generation == restored!.Generation)
                reason = "same-generation";
            else if (!stalled.Goals.ToHashSet(StringComparer.Ordinal).SetEquals(restored!.Goals))
                reason = "different-goals";
            else if (left.Key != right.Key)
                reason = "different-phase";
            else if (ratio > DominantPhaseDurationRatioTolerance)
                reason = "outside-tolerance";
        }
        var compared = double.IsFinite(ratio) ? ratio.ToString("G", CultureInfo.InvariantCulture) : "unavailable";
        return new(reason is null, $"stalled={Describe(stalled, left)} restored={Describe(restored, right)} " +
            $"ratio={compared} tolerance={DominantPhaseDurationRatioTolerance.ToString(CultureInfo.InvariantCulture)} reason={reason ?? "matching-phase"}");
    }

    // One collector per child. Only completed ticks can replace the comparison sample.
    internal sealed class Collector
    {
        private readonly string _generation = Guid.NewGuid().ToString("N");
        private readonly HashSet<string> _goals = new(StringComparer.Ordinal);
        private Dictionary<string, double> _phases = new(StringComparer.Ordinal);
        private GoalWalk? _walk;
        private int? _tick;
        private bool _invalid;
        internal Tick? Latest { get; private set; }
        internal Tick? First { get; private set; }
        private bool _completed;
        private int _lastNumber;

        internal void Observe(string line)
        {
            if (line.StartsWith("GOAL goal=", StringComparison.Ordinal))
            {
                // Only the walk summary's complete cohort can support attribution.
                if (_walk is not null && Field(line, "goal") is { Length: > 0 } goal)
                    _goals.Add(goal);
                return;
            }
            var end = line.StartsWith("TICK_END ", StringComparison.Ordinal);
            // The disposition summary also uses TICK_END before the activation heartbeat.
            if (end && Field(line, "activation") != "true") return;
            // Ledger publication can follow the heartbeat. Scan time is nested in other phases.
            if (line.StartsWith("PHASE_TIMING ", StringComparison.Ordinal) && Field(line, "phase") == "worktree-scan")
                return;
            if (!end && (!line.StartsWith("PHASE_TIMING ", StringComparison.Ordinal) || Field(line, "goal") != null))
                return;

            if (!int.TryParse(Field(line, "tick"), out var number) || number <= 0 ||
                (_tick.HasValue && number != _tick)) _invalid = true;
            _tick = number;
            if (!end)
            {
                if (Field(line, "phase") is not { Length: > 0 } phase ||
                    !double.TryParse(Field(line, "elapsed_ms"), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ||
                    !double.IsFinite(ms) || ms < 0 || !_phases.TryAdd(phase, ms))
                    _invalid = true;
                else if (phase == "per-goal-walk")
                    _walk = ReadGoalWalk(line);
                return;
            }

            if (!_invalid && number > _lastNumber && _walk is not null)
            {
                Latest = new(number, _goals.Order(StringComparer.Ordinal).ToArray(), _phases, _walk, _generation);
                if (!_completed) First = Latest;
            }
            _lastNumber = Math.Max(number, _lastNumber);
            _completed = true;
            _walk = null;
            _tick = null;
            _invalid = false;
            _phases = new(StringComparer.Ordinal);
            _goals.Clear();
        }
    }
}

// The supervisor is the single writer. A terminal receipt replaces pending atomically
// before effects, while the child continues to see the hold through compensation.
internal sealed class ActivationAttributionStore(string directory)
{
    internal sealed record Pending(string Id, string Failed, string Retained, DateTimeOffset Deadline,
        ActivationStallAttribution.Tick? Stalled, string? Decision = null, string? Evidence = null);

    internal string DirectoryPath => directory;
    internal static string HoldPath(string root) => Path.Combine(root, "activation-attribution.json");
    private string History(string commit) =>
        Path.Combine(directory, $"activation-state-{Path.GetFileName(commit)}.json");

    internal Pending? Read() => File.Exists(HoldPath(directory))
        ? JsonSerializer.Deserialize<Pending>(File.ReadAllText(HoldPath(directory)))
            ?? throw new InvalidDataException("Invalid activation attribution.")
        : null;

    internal void Write(Pending pending)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.WriteAllText(HoldPath(directory), JsonSerializer.Serialize(pending));
    }

    internal bool WasStateDriven(string commit) => ConductorGitRevisionReader.IsValid(commit) &&
        File.Exists(History(commit)) &&
        JsonSerializer.Deserialize<Pending>(File.ReadAllText(History(commit))) is { Decision: "state-driven" } prior &&
        string.Equals(prior.Failed, commit, StringComparison.OrdinalIgnoreCase);

    internal void Release(Pending decision)
    {
        if (decision.Decision == "state-driven" && ConductorGitRevisionReader.IsValid(decision.Failed))
            AtomicFile.WriteAllText(History(decision.Failed), JsonSerializer.Serialize(decision));
        File.Delete(HoldPath(directory));
    }
}
