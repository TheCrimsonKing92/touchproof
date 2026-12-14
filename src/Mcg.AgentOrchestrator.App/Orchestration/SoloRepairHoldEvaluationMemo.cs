using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairHoldEvaluationMemo(SoloBaselineRepairStore store)
{
    private sealed record Entry(string? Candidate, string? Main, (string Epoch, long Version) Version, Evaluation Value);

    private static readonly ConditionalWeakTable<SoloBaselineRepairStore, SoloRepairHoldEvaluationMemo> Memos = new();
    private static readonly AsyncLocal<Action<GoalId>?> ComputationObserver = new();
    private readonly object _lock = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];

    internal static SoloRepairHoldEvaluationMemo For(SoloBaselineRepairStore store) =>
        Memos.GetValue(store, static owner => new(owner));

    internal T Read<T>(GoalId goal, string? candidate, string? main, Func<Evaluation, T> read)
    {
        lock (_lock)
        {
            while (true)
            {
                var version = store.ReadChangeVersion();
                if (!_entries.TryGetValue(goal, out var entry) || entry.Candidate != candidate || entry.Main != main ||
                    entry.Version != version)
                    _entries[goal] = entry = new(candidate, main, version, new(store, goal));

                try
                {
                    var value = read(entry.Value);
                    if (store.ReadChangeVersion() == version) return value;
                }
                catch
                {
                    _entries.Remove(goal);
                    throw;
                }
            }
        }
    }

    internal sealed class Evaluation(SoloBaselineRepairStore store, GoalId goal)
    {
        private readonly (IReadOnlyList<SoloRepairFinding> Active, IReadOnlyList<SoloRepairFindingRetirement> FocusedRetired)
            _candidates = store.ReadRepairCandidates(goal.Value);
        private SoloRepairRecheckScope? _scope;
        private IReadOnlyList<SoloRepairFindingRetirement>? _affected;
        private (SoloBaselineRepairStore.EvidenceFiles Files, IReadOnlyList<SoloRepairFinding> Findings)? _verified;

        internal IReadOnlyList<SoloRepairFinding> Active => _candidates.Active;
        internal IReadOnlyList<SoloRepairFindingRetirement> FocusedRetired => _candidates.FocusedRetired;

        internal IReadOnlyList<SoloRepairFindingRetirement> AffectedRetirements(SoloRepairRecheckScope? scope)
        {
            if (_affected is not null && ReferenceEquals(_scope, scope)) return _affected;

            _affected = FocusedRetired;
            if (scope is not null && FocusedRetired.Count > 0)
            {
                ComputationObserver.Value?.Invoke(goal);
                var eligibility = new SoloRepairFindingRecheckEligibility(scope);
                _affected = FocusedRetired.Where(item => eligibility.IsAffected(item.Finding)).ToArray();
            }
            _scope = scope;
            _verified = null;
            return _affected;
        }

        internal IReadOnlyList<SoloRepairFinding> ReadFindings(SoloRepairRecheckScope? scope, string? candidate, string? main,
            Func<SoloRepairFinding, SoloRepairFinding> checkProof, bool reuseEvaluation, bool includePendingOperatorMoves = true)
        {
            var affected = AffectedRetirements(scope);
            if (_verified is { } cached && cached.Files.CompareCurrent() == true) return cached.Findings;
            _verified = null;

            bool IsMainMove(SoloRepairFinding finding) =>
                includePendingOperatorMoves && SoloRepairOperatorResolutionCarryForward.IsMainMove(finding, candidate, main);
            bool HasPendingMainMove(SoloRepairFinding finding)
            {
                var destination = finding.OperatorAttributionPair! with { Main = main! };
                return SoloBaselineRepairTransitions.ReadAttribution(store, destination).State != SoloRepairAttributionState.AttributionAccepted ||
                    SoloBaselineRepairTransitions.ReadOperatorResolution(store, destination) is not null;
            }

            var retained = Active.Concat(affected.Select(item => item.Finding))
                .Where(finding => !IsMainMove(finding) || HasPendingMainMove(finding)).ToArray();
            var introduced = store.ReadFindings(goal.Value, introduced: true)
                .Where(finding => finding.ClassifiedCandidate == candidate && finding.ClassifiedMain == main ||
                    IsMainMove(finding) && HasPendingMainMove(finding)).ToArray();
            var proofPaths = retained.Concat(introduced)
                .Where(finding => finding is { Reason: null, OperatorAttributionPair: null, LaneEnvironmentVerified: true, Proof: not null })
                .Select(finding => finding.Proof!.Path);
            while (true)
            {
                var files = reuseEvaluation ? SoloBaselineRepairStore.EvidenceFiles.Capture(proofPaths) : null;
                var findings = Array.AsReadOnly(retained.Select(checkProof)
                    .Select(finding => IsMainMove(finding) ? finding with { Inherited = false } : finding)
                    .Concat(introduced.Select(checkProof)
                    .Where(finding => finding.Reason is not null || finding.OperatorAttributionPair is not null)).ToArray());
                var unchanged = files?.CompareCurrent();
                if (unchanged == false) continue;
                if (unchanged == true && files is not null) _verified = (files, findings);
                return findings;
            }
        }
    }

    internal static IDisposable ObserveComputations(Action<GoalId> observer)
    {
        var previous = ComputationObserver.Value;
        ComputationObserver.Value = observer;
        return new RestoreObserver(previous);
    }

    private sealed class RestoreObserver(Action<GoalId>? previous) : IDisposable
    {
        public void Dispose() => ComputationObserver.Value = previous;
    }
}
