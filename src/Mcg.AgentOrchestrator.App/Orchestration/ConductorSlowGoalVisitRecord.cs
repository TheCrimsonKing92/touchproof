using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorSlowGoalVisitRecord(
    string Goal,
    string Outcome,
    ConductorHoldOwner? Owner,
    TimeSpan VisitElapsed,
    IReadOnlyList<ConductorTickStepLedger.WalkVisitStep> Steps,
    bool RepeatedInput,
    string UnavailableInputs)
{
    private const string Unavailable = "unavailable";

    internal string Format(int tick)
    {
        var topStep = Steps.FirstOrDefault();
        var steps = Steps.Count == 0 ? "none" : string.Join(',', Steps.Select(step =>
            $"{step.Name}:{Milliseconds(step.WallTicks)}:{Milliseconds(step.CpuTicks)}"));
        return FormattableString.Invariant($"PHASE_TIMING tick={tick} phase=slow-goal-visit goal={Goal} outcome={Outcome} owner={Owner?.ToString() ?? Unavailable} visit_ms={Milliseconds(VisitElapsed.Ticks)}") +
            $" top_step={topStep?.Name ?? Unavailable} top_step_wall_ms={Milliseconds(topStep?.WallTicks)} top_step_cpu_ms={Milliseconds(topStep?.CpuTicks)}" +
            $" steps={steps} repeated_input={(RepeatedInput ? "true" : "false")} unavailable_inputs={UnavailableInputs}";
    }

    private static string Milliseconds(long? ticks) => ticks is { } value
        ? (value / TimeSpan.TicksPerMillisecond).ToString(CultureInfo.InvariantCulture)
        : Unavailable;
}

internal sealed class ConductorSlowGoalVisitRecorder
{
    private readonly Dictionary<GoalId, VisitInputs> _previousVisits = new();

    internal Visit BeginVisit(Goal goal, string label, ConductorAutonomyPolicy policy, ParallelLandingOutcome? entryOutcome,
        ConductorTickStepLedger ledger, int tick, List<string> tickLines, List<GoalWalkTiming> timings)
    {
        var owner = entryOutcome?.Result.Outcome is ConductorAdvanceOutcome.Held { Owner: not ConductorHoldOwner.None } held
            ? held.Owner : (ConductorHoldOwner?)null;
        return new(this, goal, label, policy, owner, ledger, tick, tickLines, timings);
    }

    internal sealed class Visit(ConductorSlowGoalVisitRecorder recorder, Goal goal, string label,
        ConductorAutonomyPolicy policy, ConductorHoldOwner? owner, ConductorTickStepLedger ledger, int tick,
        List<string> tickLines, List<GoalWalkTiming> timings) : IDisposable
    {
        private readonly GoalId _goalId = goal.Id;
        private readonly VisitInputs _entryInputs = VisitInputs.Capture(goal, policy);
        private readonly Dictionary<string, ConductorTickStepLedger.WalkVisitTiming> _start = ledger.MarkWalkVisit(goal.Id);
        private readonly ConductorBatchLoop.DiagnosticTimer _clock = ConductorBatchLoop.StartDiagnosticTimer();
        private string? _outcome;

        internal void FinishGoalWalk(string outcome)
        {
            if (!_clock.IsRunning) return;

            _clock.Stop();
            _outcome = outcome;
            timings.Add(new(label, outcome, _clock.Elapsed));
        }

        public void Dispose()
        {
            if (_outcome is null) return;

            var current = _entryInputs with { Candidate = ledger.ReadWalkVisitCandidate() };
            var repeated = current.AreAvailable && recorder._previousVisits.TryGetValue(_goalId, out var previous) &&
                current == previous;
            if (_outcome == "goal-left-working-set")
                recorder._previousVisits.Remove(_goalId);
            else
                recorder._previousVisits[_goalId] = current;

            if (_clock.Elapsed < TimeSpan.FromSeconds(1)) return;

            var record = new ConductorSlowGoalVisitRecord(label, _outcome, owner, _clock.Elapsed,
                ledger.ReadWalkVisitSteps(_start), repeated, current.NameUnavailableInputs());
            ConductorBatchLoop.EmitProgress(record.Format(tick), tickLines);
        }
    }

    private sealed record VisitInputs(string? Candidate, string? Base, string? Policy, string Evidence, AttemptGeneration? Attempt)
    {
        internal bool AreAvailable => Candidate is not null && Base is not null && Policy is not null && Attempt is not null;

        internal static VisitInputs Capture(Goal goal, ConductorAutonomyPolicy policy)
        {
            var latest = goal.Tasks.MaxBy(task => task.LastDispatch?.DispatchedAt)?.LastDispatch;
            var evidence = string.Join(',', goal.Tasks.OrderBy(task => task.Id.Value, StringComparer.Ordinal).Select(task =>
                FormattableString.Invariant($"{task.Id.Value}:{task.LastVerification?.CompletedAt.UtcTicks}:{task.LastVerification?.Succeeded}")));
            return new(null, AvailableToken(latest?.BaseCommit), AvailableToken(policy.Name), evidence,
                latest is null ? null : new(latest.DispatchedAt, goal.AutomaticAcceptanceRetryCount, goal.OperatorAcceptanceRegateCount));
        }

        internal string NameUnavailableInputs()
        {
            if (AreAvailable) return "none";
            var names = new List<string>(4);
            if (Candidate is null) names.Add("candidate");
            if (Base is null) names.Add("base");
            if (Policy is null) names.Add("policy");
            if (Attempt is null) names.Add("attempt");
            return string.Join(',', names);
        }

        private static string? AvailableToken(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private readonly record struct AttemptGeneration(DateTimeOffset DispatchedAt, int AutomaticRetries, int OperatorRegates);
}
