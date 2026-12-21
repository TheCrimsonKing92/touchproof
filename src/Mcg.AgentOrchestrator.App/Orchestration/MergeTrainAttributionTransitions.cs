using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Bisection = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainPrefixBisection;
using Recheck = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainMemberRecheck;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainAttributionTransitions
{
    internal enum Stage
    {
        AttributionRequested, InputSelected, PrefixRunning, MemberRechecked, Escalated,
        Culprit, MainBaselineRed, Inconclusive, Unavailable
    }

    internal enum Status { Applied, Replay, Rejected }
    internal enum Source { Bisection, MemberRecheck }
    internal sealed record Binding(string ReceiptId, string TrainId, string Main, Source Source);
    internal sealed record Unavailability(string Reason, IReadOnlyDictionary<string, string> Evidence);
    internal sealed record DroppedIdentity(string Identity, string Reason, IReadOnlyList<string> TrxPaths);
    internal sealed record Input(IReadOnlyList<string> Tests, IReadOnlyList<DroppedIdentity> Dropped,
        int Repetitions, Unavailability? Unavailable = null, IReadOnlyList<string>? TrxPaths = null);
    internal sealed record State(Binding Binding, IReadOnlyList<MergeTrainMemberBinding> Members)
    {
        internal Stage Stage { get; init; } = Stage.AttributionRequested;
        internal Input? Input { get; init; }
        internal int Budget { get; init; }
        internal int Green { get; init; }
        internal int Red { get; init; }
        internal int Prefix { get; init; }
        internal int Repetition { get; init; } = 1;
        internal IReadOnlyList<PrefixEvaluated> Evaluations { get; init; } = [];
        internal Bisection.Result? Verdict { get; init; }
        internal Recheck.Outcome? RecheckOutcome { get; init; }
        internal IReadOnlyDictionary<string, string>? Evidence { get; init; }
    }

    internal abstract record Event(Binding Binding);
    internal sealed record InputRead(Binding Binding, Input Input) : Event(Binding);
    internal sealed record StartPrefixes(Binding Binding, bool RunnerAvailable) : Event(Binding);
    internal sealed record PrefixEvaluated(Binding Binding, Bisection.Run Run, IReadOnlyList<string> Failed,
        Unavailability? Unavailable = null) : Event(Binding);
    internal sealed record RecheckAdmitted(Binding Binding) : Event(Binding);
    internal sealed record RecheckCompleted(Binding Binding, Recheck.Outcome Outcome) : Event(Binding);
    internal sealed record ResolveRecheck(Binding Binding) : Event(Binding);
    internal sealed record Decision(Status Status, State State, bool Saved = false)
    {
        internal State RequireAccepted() => Status == Status.Rejected
            ? throw new InvalidDataException("Attribution event does not match its recorded attempt.")
            : State;
    }

    internal sealed record Persistence(MergeTrainAcceptanceStore Store, Binding Binding)
    {
        private string InputKey => Binding.ReceiptId + "#attribution-input";
        private string PrefixKey(int prefix, int repetition) => $"{Binding.ReceiptId}#prefix-{prefix}-run-{repetition}";

        internal Input? ReadInput() => Read<Input>(InputKey);
        internal PrefixCheckpoint? ReadPrefix(int prefix, int repetition) =>
            Read<PrefixCheckpoint>(PrefixKey(prefix, repetition));

        private T? Read<T>(string key) where T : class =>
            Store.ReadBisectionOutcome(key, Binding.TrainId) is { } json ? Decode<T>(json) : null;

        internal string InputRow => InputKey;
        internal string PrefixRow(Bisection.Run run) => PrefixKey(run.PrefixLength, run.Repetition);
    }

    internal sealed record PrefixCheckpoint(Input Input, PrefixEvaluated Event);

    internal static Binding Bind(MergeTrainReceipt receipt, Source source) =>
        new(receipt.ReceiptId, receipt.Identity.Value, receipt.Identity.ObservedMainRevision, source);

    internal static Decision Apply(State state, Event @event, Persistence? persistence = null,
        MergeTrainReceipt? receipt = null, Recheck.IOutcomeCache? recheckCache = null)
    {
        Decision Reject() => new(Status.Rejected, state);
        Decision Replay() => new(Status.Replay, state);
        if (state.Binding != @event.Binding || (persistence is not null && persistence.Binding != state.Binding))
            return Reject();
        if (@event is PrefixEvaluated repeated &&
            state.Evaluations.Any(previous => Same(previous, repeated)))
            return Replay();
        if (state.Stage is Stage.Culprit or Stage.MainBaselineRed or Stage.Inconclusive or Stage.Unavailable)
            return Reject();

        State next;
        var saved = false;
        switch (@event)
        {
            case InputRead read when state.Stage == Stage.AttributionRequested && state.Binding.Source == Source.Bisection:
                var input = read.Input;
                if (input.Repetitions is not (1 or 2) ||
                    (input.Unavailable is null && (input.Tests.Count == 0 || state.Members.Count == 0)))
                    return Reject();
                if (persistence is not null)
                    input = persistence.ReadInput() ?? Save(persistence.InputRow, input);
                next = state with { Stage = Stage.InputSelected, Input = input, Red = state.Members.Count,
                    Budget = input.Repetitions * (1 + (int)Math.Ceiling(Math.Log2(state.Members.Count))) };
                if (input.Unavailable is { } unavailable)
                    next = Finish(next, Stage.Unavailable, "prefix-bisection unavailable", unavailable.Reason, unavailable.Evidence);
                break;
            case StartPrefixes start when state.Stage == Stage.InputSelected:
                next = start.RunnerAvailable ? state with { Stage = Stage.PrefixRunning }
                    : Finish(state, Stage.Unavailable, "prefix-bisection unavailable", "runner-absent",
                        new Dictionary<string, string> { ["mainRevision"] = state.Binding.Main });
                break;
            case PrefixEvaluated evaluated when state.Stage == Stage.PrefixRunning:
                if (!MatchesPrefix(state, evaluated)) return Reject();
                if (state.Evaluations.Count >= state.Budget)
                {
                    next = Exhausted(state);
                    break;
                }
                if (persistence is not null)
                {
                    var checkpoint = persistence.ReadPrefix(state.Prefix, state.Repetition);
                    if (checkpoint is null)
                        checkpoint = Save(persistence.PrefixRow(evaluated.Run), new PrefixCheckpoint(state.Input!, evaluated));
                    if (!Same(checkpoint.Input, state.Input) || !MatchesPrefix(state, checkpoint.Event))
                        return Reject();
                    evaluated = checkpoint.Event;
                }
                next = AdvancePrefix(state, evaluated);
                break;
            case RecheckAdmitted when state.Stage == Stage.AttributionRequested && state.Binding.Source == Source.MemberRecheck:
                next = state with { Stage = Stage.Escalated, Budget = state.Members.Count };
                break;
            case RecheckCompleted completed when state.Stage == Stage.Escalated:
                if (receipt is null || Bind(receipt, Source.MemberRecheck) != state.Binding ||
                    completed.Outcome.Members.Count != state.Budget)
                    return Reject();
                Recheck.Validate(receipt, completed.Outcome);
                next = state with { Stage = Stage.MemberRechecked, RecheckOutcome = completed.Outcome };
                break;
            case ResolveRecheck when state.Stage == Stage.MemberRechecked:
                if (receipt is null || Bind(receipt, Source.MemberRecheck) != state.Binding) return Reject();
                var outcome = state.RecheckOutcome!;
                if (recheckCache is not null)
                {
                    saved = recheckCache.TrySave(receipt, outcome);
                    if (!saved)
                        outcome = recheckCache.Read(receipt) ??
                            throw new InvalidDataException("Member recheck outcome was not saved.");
                    Recheck.Validate(receipt, outcome);
                }
                var stage = outcome.Implicated(receipt).Count > 0 ? Stage.Culprit :
                    outcome.FallbackReason is "interaction" or "all-members-failed" ? Stage.Inconclusive : Stage.Unavailable;
                next = state with { Stage = stage, RecheckOutcome = outcome };
                if (recheckCache is null || saved)
                    next = AddHungLaneEvidence(next, receipt);
                break;
            default:
                return Reject();
        }
        if (next.Verdict is not null)
        {
            var recorded = persistence?.Store.ReadBisectionOutcome(state.Binding.ReceiptId, state.Binding.TrainId);
            if (recorded is not null)
            {
                var outcome = Decode<Bisection.Result>(recorded);
                next = next with { Verdict = outcome, Stage = VerdictStage(outcome) };
            }
            else
            {
                if (next.Stage is Stage.Inconclusive or Stage.Unavailable)
                    next = AddHungLaneEvidence(next, receipt ?? persistence?.Store.TryReadReceiptByReceiptId(state.Binding.ReceiptId));
                if (persistence is not null)
                {
                    var outcome = Save(state.Binding.ReceiptId, next.Verdict!);
                    next = next with { Verdict = outcome, Stage = VerdictStage(outcome) };
                }
            }
        }
        return new(Status.Applied, next, saved);

        T Save<T>(string key, T value) where T : class =>
            Decode<T>(persistence!.Store.SaveBisectionOutcome(key, state.Binding.TrainId, JsonSerializer.Serialize(value)));
    }

    private static State AddHungLaneEvidence(State state, MergeTrainReceipt? receipt)
    {
        if (state.Stage is not (Stage.Inconclusive or Stage.Unavailable) || receipt is null ||
            Bind(receipt, state.Binding.Source) != state.Binding)
            return state;

        var evidence = state.Verdict?.Evidence is { } existing
            ? new Dictionary<string, string>(existing) : new Dictionary<string, string>();
        if (!MergeTrainHungLaneEvidence.AddReferences(receipt, evidence))
            return state;

        return state.Verdict is { } verdict
            ? state with { Verdict = verdict with { Evidence = evidence } } : state with { Evidence = evidence };
    }

    internal static void ValidateCheckpoint(State state, PrefixCheckpoint checkpoint)
    {
        if (!Same(checkpoint.Input, state.Input) || !MatchesPrefix(state, checkpoint.Event))
            throw new InvalidDataException("Stored prefix does not match its attribution input.");
    }

    private static bool MatchesPrefix(State state, PrefixEvaluated evaluated)
    {
        var run = evaluated.Run;
        var tests = state.Input!.Tests;
        var expectedVerdict = evaluated.Unavailable is not null ? "unavailable" :
            evaluated.Failed.Count == 0 ? "passing" :
            tests.ToHashSet(StringComparer.Ordinal).SetEquals(evaluated.Failed) ? "failing" : "inconclusive-split";
        return state.Binding == evaluated.Binding && run.PrefixLength == state.Prefix && run.Repetition == state.Repetition &&
            run.Tests.SequenceEqual(tests) && run.Members.SequenceEqual(state.Members.Take(state.Prefix).Select(member => member.GoalId.Value)) &&
            run.Verdict == expectedVerdict && evaluated.Failed.All(test => tests.Contains(test, StringComparer.Ordinal)) &&
            (evaluated.Unavailable is null || evaluated.Failed.Count == 0);
    }

    private static State AdvancePrefix(State state, PrefixEvaluated evaluated)
    {
        var previous = state.Evaluations.LastOrDefault();
        var next = state with { Evaluations = [.. state.Evaluations, evaluated] };
        if (evaluated.Unavailable is { } unavailable)
            return Finish(next, Stage.Unavailable, "prefix-bisection unavailable", unavailable.Reason, unavailable.Evidence);
        var tests = "tests=" + string.Join(",", state.Input!.Tests);
        if (state.Repetition > 1 && !previous!.Failed.ToHashSet(StringComparer.Ordinal).SetEquals(evaluated.Failed))
            return Inconclusive("inconclusive-flake");
        if (state.Repetition < state.Input.Repetitions)
            return Continue(next with { Repetition = state.Repetition + 1 });
        if (evaluated.Run.Verdict == "inconclusive-split") return Inconclusive("inconclusive-split");
        var fails = evaluated.Run.Verdict == "failing";
        if (state.Prefix == 0 && fails) return Finish(next, Stage.MainBaselineRed, "main-baseline-red", tests);
        var green = fails ? state.Green : state.Prefix;
        var red = fails ? state.Prefix : state.Red;
        if (red - green == 1) return Finish(next, Stage.Culprit, "culprit", member: state.Members[red - 1]);
        return Continue(next with { Green = green, Red = red, Prefix = green + (red - green) / 2, Repetition = 1 });

        State Inconclusive(string outcome) => Finish(next, Stage.Inconclusive, outcome,
            tests + " runs=" + JsonSerializer.Serialize(next.Evaluations.Select(item => item.Run)));
        static State Continue(State advanced) => advanced.Evaluations.Count >= advanced.Budget ? Exhausted(advanced) : advanced;
    }

    private static State Exhausted(State state) =>
        Finish(state, Stage.Unavailable, "prefix-bisection unavailable", "prefix-budget-exhausted",
            new Dictionary<string, string> { ["budget"] = state.Budget.ToString(), ["prefix"] = state.Prefix.ToString() });

    private static State Finish(State state, Stage stage, string outcome, string? reason = null,
        IReadOnlyDictionary<string, string>? evidence = null, MergeTrainMemberBinding? member = null) =>
        state with
        {
            Stage = stage,
            Verdict = new(outcome, reason, member, state.Evaluations.Select(item => item.Run).ToArray())
            {
                Input = state.Input?.Tests, Dropped = state.Input?.Dropped, InputTrxPaths = state.Input?.TrxPaths,
                Evidence = evidence is null ? null : new Dictionary<string, string>(evidence)
                {
                    ["receipt"] = state.Binding.ReceiptId, ["train"] = state.Binding.TrainId
                }
            }
        };

    private static Stage VerdictStage(Bisection.Result result) => result.Outcome switch
    {
        "culprit" when result.Member is not null => Stage.Culprit,
        "main-baseline-red" when result.Member is null => Stage.MainBaselineRed,
        "inconclusive-flake" or "inconclusive-split" when result.Member is null => Stage.Inconclusive,
        "prefix-bisection unavailable" when result.Member is null => Stage.Unavailable,
        _ => throw new InvalidDataException("Stored attribution verdict is invalid.")
    };

    internal static T Decode<T>(string json) where T : class =>
        JsonSerializer.Deserialize<T>(json) ?? throw new InvalidDataException("Stored attribution row is missing.");

    private static bool Same<T>(T a, T b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}
