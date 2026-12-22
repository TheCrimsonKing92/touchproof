using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using M8 = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainAttributionTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Prefix 0 proves main green; the confirmed receipt supplies the failing upper bound.
// Failure is monotonic in prefix length by the operator's specification ruling.
internal static class MergeTrainPrefixBisection
{
    internal const string UnselectableTests = "unselectable-tests";
    internal const string UnselectableEvidence = "unselectable";

    internal delegate RunResult? Runner(IReadOnlyList<MergeTrainMemberBinding> prefix, string mainRevision,
        IReadOnlyList<string> tests, CancellationToken cancellationToken);
    internal sealed record RunResult(MergeTrainReproductionAttribution.RunResult? Execution,
        IReadOnlyList<string> TrxPaths, string RunId, M8.Unavailability? Unavailable = null);
    internal sealed record Run(int PrefixLength, int Repetition, IReadOnlyList<string> Members,
        IReadOnlyList<string> Tests, string Verdict, IReadOnlyList<string> TrxPaths, string RunId);
    internal sealed record Culprit(MergeTrainMemberBinding Member, string Source, string RecheckSource,
        IReadOnlyList<AcceptanceTrxFailure> Failures, MergeTrainEjection Ejection);
    internal sealed record Result(string Outcome, string? Reason, MergeTrainMemberBinding? Member,
        IReadOnlyList<Run> Runs)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Input { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<M8.DroppedIdentity>? Dropped { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string>? Evidence { get; init; }

        internal bool OrdinaryFallback => Outcome is "inconclusive-flake" or "inconclusive-split" or "main-baseline-red";
        internal IReadOnlyList<AcceptanceTrxFailure> RoutedFailures(MergeTrainReceipt receipt) =>
            MergeTrainRedAttribution.ReadFatalFailures(InputTrxPaths ?? receipt.GateTestResultPaths)
                .Where(failure => Input is null || Input.Contains(Selector(failure.TestName ?? ""), StringComparer.Ordinal))
                .Select(failure => failure with
            {
                Message = MergeTrainAttributedFailure.BoundMessage(failure.Message) + "\nprefix_trx=" +
                    string.Join(",", Runs.SelectMany(run => run.TrxPaths).Distinct(StringComparer.Ordinal)),
                StackTrace = null
            }).ToArray();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? InputTrxPaths { get; init; }
    }

    internal static Result Search(IReadOnlyList<MergeTrainMemberBinding> members, string mainRevision,
        IReadOnlyList<string> tests, bool repeat, Runner? runner, Action<Run> observe,
        CancellationToken cancellationToken) =>
        Search(new(new("in-memory", "in-memory", mainRevision, M8.Source.Bisection), members),
            SelectInput(tests, [], repeat ? 2 : 1), runner, observe, cancellationToken);

    internal static string Selector(string identity) => AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity).Trim();

    internal static M8.Input SelectInput(IReadOnlyList<string> tests, IReadOnlyList<M8.DroppedIdentity> omitted,
        int repetitions)
    {
        var dropped = omitted.ToList();
        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in tests.Distinct(StringComparer.Ordinal))
        {
            var selector = Selector(identity);
            if (ConductorAcceptanceCohortFocusedAttribution.TrySelect([selector], []) is null)
                dropped.Add(new(identity, "unselectable-identity", []));
            else if (seen.Add(selector))
                selected.Add(selector);
        }
        var cap = AcceptanceFailureAttributionPlanner.MaxCandidateRerunIdentities;
        var reason = selected.Count > cap
            ? "identity-cap-exceeded" : selected.Count == 0 ? tests.Count == 0
                ? "no-final-run-failures" : UnselectableTests : null;
        if (reason is null) return new(selected, dropped, repetitions);
        var evidence = new Dictionary<string, string>
        {
            ["identities"] = string.Join(",", tests), ["selectedCount"] = selected.Count.ToString()
        };
        if (reason == UnselectableTests || selected.Count > cap)
            evidence[UnselectableEvidence] = DescribeUnselectable(
                dropped.Skip(omitted.Count).Select(item => item.Identity).Concat(selected.Skip(cap)));
        return new(selected, dropped, repetitions, new(reason, evidence));
    }

    internal static string DescribeUnselectable(IEnumerable<string> identities) =>
        JsonSerializer.Serialize(identities.Select(identity => new
        {
            identity,
            reason = ConductorAcceptanceCohortFocusedAttribution.TrySelect([Selector(identity)], []) is null
                ? "not fully qualified" : "capped"
        }));

    internal static Result Search(M8.State state, M8.Input input, Runner? runner, Action<Run> observe,
        CancellationToken cancellationToken, M8.Persistence? persistence = null)
    {
        if (state.Members.Count == 0) throw new ArgumentException("Bisection requires members.", nameof(state));
        cancellationToken.ThrowIfCancellationRequested();
        var binding = state.Binding;
        state = M8.Apply(state, new M8.InputRead(binding, input), persistence).RequireAccepted();
        if (state.Verdict is { } refused) return refused;
        // A recovered experiment may already have the prefix that settles it, even if the runner is gone.
        state = M8.Apply(state, new M8.StartPrefixes(binding, runner is not null ||
            persistence?.ReadPrefix(0, 1) is not null), persistence).RequireAccepted();
        while (state.Stage == M8.Stage.PrefixRunning)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (persistence?.ReadPrefix(state.Prefix, state.Repetition) is { } checkpoint)
            {
                M8.ValidateCheckpoint(state, checkpoint);
                state = M8.Apply(state, checkpoint.Event, persistence).RequireAccepted();
                continue;
            }
            if (runner is null)
            {
                var run = new Run(state.Prefix, state.Repetition, PrefixMembers(state), state.Input!.Tests,
                    "unavailable", [], "no-result");
                state = M8.Apply(state, new M8.PrefixEvaluated(binding, run, [],
                    new("runner-absent", new Dictionary<string, string> { ["mainRevision"] = binding.Main })),
                    persistence).RequireAccepted();
                continue;
            }
            var evaluated = Evaluate(state, runner, observe, cancellationToken);
            state = M8.Apply(state, evaluated, persistence).RequireAccepted();
        }
        return state.Verdict ?? throw new InvalidDataException("Bisection ended without a terminal verdict.");
    }

    private static M8.PrefixEvaluated Evaluate(M8.State state, Runner runner, Action<Run> observe,
        CancellationToken cancellationToken)
    {
        var tests = state.Input!.Tests;
        var members = PrefixMembers(state);
        RunResult? result = null;
        M8.Unavailability? unavailable = null;
        try
        {
            result = runner(state.Members.Take(state.Prefix).ToArray(), state.Binding.Main, tests, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            observe(new(state.Prefix, state.Repetition, members, tests, "cancelled", [], "cancelled"));
            throw;
        }
        catch (Exception ex)
        {
            unavailable = new("runner-failed:" + ex.GetType().Name,
                new Dictionary<string, string> { ["exception"] = ex.Message });
        }
        unavailable ??= result?.Unavailable ?? Interpret(result?.Execution, tests);
        var failed = unavailable is null
            ? result!.Execution!.Failures.Select(failure => Selector(failure.TestName ?? ""))
                .Distinct(StringComparer.Ordinal).ToArray()
            : [];
        var run = new Run(state.Prefix, state.Repetition, members, tests, unavailable is not null ? "unavailable" :
            failed.Length == 0 ? "passing" : failed.Length == tests.Count ? "failing" : "inconclusive-split",
            result?.TrxPaths ?? [], result?.RunId ?? "no-result");
        if (unavailable is not null)
        {
            var evidence = new Dictionary<string, string>
            {
                ["prefix"] = run.PrefixLength.ToString(), ["repetition"] = run.Repetition.ToString(),
                ["selections"] = string.Join(",", tests), ["trx"] = string.Join(",", run.TrxPaths),
                ["runId"] = run.RunId, ["mainRevision"] = state.Binding.Main
            };
            foreach (var (key, value) in unavailable.Evidence)
                evidence[key] = value;
            unavailable = unavailable with { Evidence = evidence };
        }
        observe(run);
        return new(state.Binding, run, failed, unavailable);
    }

    private static string[] PrefixMembers(M8.State state) =>
        state.Members.Take(state.Prefix).Select(member => member.GoalId.Value).ToArray();

    private static M8.Unavailability? Interpret(MergeTrainReproductionAttribution.RunResult? execution,
        IReadOnlyList<string> tests)
    {
        if (execution is null) return Refuse("runner-returned-no-result", "execution", "absent");
        var selected = tests.ToHashSet(StringComparer.Ordinal);
        if (!selected.SetEquals(execution.ExecutedTests.Select(Selector)))
            return Refuse("executed-tests-mismatch", "executedTests", string.Join(",", execution.ExecutedTests));
        foreach (var failure in execution.Failures)
        {
            if (!selected.Contains(Selector(failure.TestName ?? "")))
                return Refuse("failure-outside-selection", "failedTest", failure.TestName ?? "");
            if (!AcceptanceTrxOutcomeTaxonomy.IsFatal(failure.Outcome))
                return Refuse("non-fatal-outcome", "outcome", failure.Outcome ?? "");
            if (ApparatusInfrastructureSignatures.Match(failure.Message, failure.StackTrace) is { } signature)
                return Refuse("apparatus-signature", "signature", signature.ToString()!);
        }
        return null;

        static M8.Unavailability Refuse(string reason, string key, string value) =>
            new("unusable-result:" + reason, new Dictionary<string, string> { [key] = value });
    }

    internal static bool HasExternalHistory(CrossGoalTestFailureHistory history,
        IReadOnlyList<MergeTrainMemberBinding> members, IReadOnlyList<string> tests, DateTimeOffset now)
    {
        Dictionary<string, HashSet<string>>? intersection = null;
        foreach (var member in members)
        {
            var read = history.Read(member.GoalId, tests, now);
            if (intersection is null)
                intersection = read.ToDictionary(pair => pair.Key, pair => pair.Value.ToHashSet(StringComparer.OrdinalIgnoreCase));
            else
                foreach (var pair in intersection)
                    pair.Value.IntersectWith(read.TryGetValue(pair.Key, out var goals) ? goals : []);
        }
        return intersection?.Any(pair => pair.Value.Count > 0) == true;
    }

    internal static Culprit? ResolveCulprit(Result? result, MergeTrainReceipt receipt, string workspacePath,
        IReadOnlyList<MergeTrainMemberBinding> members)
    {
        if (result?.Member is { } bisected)
            return CreateCulprit(bisected, "bisection", "bisection", result.RoutedFailures(receipt));
        if (result is { Member: null, Outcome: "prefix-bisection unavailable", Reason: UnselectableTests } &&
            MergeTrainPartialStackFrameAttribution.TryAttribute(receipt, workspacePath, members) is { Member: { } owner } partial)
            return CreateCulprit(owner, MergeTrainPartialStackFrameAttribution.Source, partial.RecheckSource, partial.RoutedFailures);
        return null;

        // Parent reconciliation reads this receipt-bound envelope for both attribution sources.
        Culprit CreateCulprit(MergeTrainMemberBinding member, string source, string recheckSource,
            IReadOnlyList<AcceptanceTrxFailure> failures) => new(member, source, recheckSource, failures,
                new(member.GoalId, MergeTrainEjectionReason.RedAttributedMember, [],
                    $"Dropped after RED receipt {receipt.ReceiptId}.\nbisection=" + JsonSerializer.Serialize(failures)));
    }

    internal static IReadOnlyList<AcceptanceTrxFailure>? ReadEjectionFailures(MergeTrainReceipt receipt, string detail) =>
        MergeTrainReproductionAttribution.ReadEjectionFailures(receipt,
            detail.Replace($"Dropped after RED receipt {receipt.ReceiptId}.\nbisection=",
                $"Dropped after RED receipt {receipt.ReceiptId}.\nreproduction=", StringComparison.Ordinal));
}
