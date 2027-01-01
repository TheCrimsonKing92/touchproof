using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Stores finalized selections for one driver, with one current entry per goal.
internal sealed class PreTesterSelectionMemo
{
    private const int MaxEntries = 16;
    private readonly object _gate = new();
    private readonly LinkedList<GoalId> _recency = new();
    private readonly Dictionary<GoalId, (Entry Value, LinkedListNode<GoalId> Node)> _entries = new();

    internal sealed record Key(GoalId GoalId, TaskId TesterTaskId, string CandidateSha, string? IntegrationTip, string InputFingerprint);

    internal sealed record Entry(
        Key Key,
        ImmutableArray<FindingEvidenceSelection> Distinct,
        ImmutableArray<string> NotRun,
        PreTesterGuardSelections Guards,
        DeveloperDeferredTestSelection NormalizedDiff,
        DeveloperDeferredTestSelection NormalizedDeclaration,
        string Request,
        string Identity,
        string Salt,
        string ReceiptId)
    {
        internal ImmutableArray<PreTesterSelectionTiers.Deferred> DeferredToGate { get; init; } = [];

        internal static Entry CreateWithinBound(Key key, PreTesterGuardSelections guards,
            DeveloperDeferredTestSelection augmented, IReadOnlyList<FindingEvidenceSelection> declared,
            DeveloperDeferredTestSelection normalizedDiff, DeveloperDeferredTestSelection normalizedDeclaration,
            PreTesterEvidenceEntry? prior, string? superseded, string? freshReceiptId,
            Goal goal, string worktreePath, AcceptanceGateEngineSettings settings,
            Func<string, AcceptanceGateEngineSettings, PreTesterSerialEvidenceCostGuard.Inputs>? readCost)
        {
            var full = Create(key, guards, augmented, normalizedDiff, normalizedDeclaration, prior, superseded, freshReceiptId);
            if (prior?.Outcome == "started" || guards.Tiers.Blanket.Count == 0) return full;
            var inputs = readCost?.Invoke(worktreePath, settings) ??
                PreTesterSerialEvidenceCostGuard.Read(worktreePath, settings, () =>
                    PreTesterSerialEvidenceLaunch.ReadSelectionDeadline(goal, worktreePath, settings, full));
            var cost = PreTesterSerialEvidenceCostGuard.Evaluate(full.Distinct, inputs, full.Request, settings, worktreePath);
            if (cost.PredictedSeconds <= cost.BoundSeconds) return full;

            var removed = guards.Tiers.BlanketOnly(full.Distinct, declared).ToArray();
            if (removed.Length == 0) return full;
            var retained = augmented with { Selections = full.Distinct.Except(removed).ToArray() };
            return Create(key, guards, retained, normalizedDiff, normalizedDeclaration, prior, superseded, freshReceiptId)
                with
                {
                    DeferredToGate = removed.Select(item => new PreTesterSelectionTiers.Deferred(
                        item, "blanket-tier-deferred-to-gate")).ToImmutableArray()
                };
        }

        internal static Entry Create(Key key, PreTesterGuardSelections guards, DeveloperDeferredTestSelection augmented,
            DeveloperDeferredTestSelection normalizedDiff, DeveloperDeferredTestSelection normalizedDeclaration,
            PreTesterEvidenceEntry? prior, string? superseded, string? freshReceiptId)
        {
            var distinct = augmented.Selections.ToImmutableArray();
            var request = string.Join("; ", distinct.Select(ConductorDriver.FormatFindingEvidenceSelection));
            var identity = FindingEvidenceExecutionClassifier.BuildRequestIdentity(new FindingEvidenceRequest(distinct));
            var refreshId = ConductorDriver.CreateFindingEvidenceReceiptId(key.CandidateSha, "pre-tester-deferred-refresh", identity);
            var salt = superseded is not null || prior?.ReceiptId == freshReceiptId && prior?.ReceiptId == refreshId
                ? "pre-tester-deferred-refresh" : "pre-tester-deferred";
            var receiptId = ConductorDriver.CreateFindingEvidenceReceiptId(key.CandidateSha, salt, identity);
            return new(key, distinct, augmented.NotRun.ToImmutableArray(), guards,
                new(normalizedDiff.Selections.ToImmutableArray(), normalizedDiff.NotRun.ToImmutableArray()),
                new(normalizedDeclaration.Selections.ToImmutableArray(), normalizedDeclaration.NotRun.ToImmutableArray()),
                request, identity, salt, receiptId);
        }
    }

    internal int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    internal Entry? TryGet(Key key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key.GoalId, out var entry)) return null;
            _recency.Remove(entry.Node);
            if (entry.Value.Key != key)
            {
                _entries.Remove(key.GoalId);
                return null;
            }

            _recency.AddFirst(entry.Node);
            return entry.Value;
        }
    }

    internal void Store(Entry entry)
    {
        var goalId = entry.Key.GoalId;
        lock (_gate)
        {
            if (_entries.Remove(goalId, out var old)) _recency.Remove(old.Node);
            _entries.Add(goalId, (entry, _recency.AddFirst(goalId)));
            if (_entries.Count <= MaxEntries) return;
            _entries.Remove(_recency.Last!.Value);
            _recency.RemoveLast();
        }
    }

    internal static string Fingerprint(Goal goal, TaskSpec tester, string rawTestsField, string baseCommit,
        string worktreePath, string executionBasis, PreTesterEvidenceEntry? prior, string? superseded, string? freshReceiptId)
    {
        // Match PreTesterNamedTestClasses.Select's Planner lookup without resolving source files.
        var planner = goal.Tasks.TakeWhile(task => task.Id != tester.Id)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Planner && task.Status == WorkTaskStatus.Completed);
        var plannerOutput = planner?.LastVerification?.AuthoritativeStandardOutput ?? planner?.LastVerification?.StandardOutput;

        // Match the open requests eligible for AddOpenFindingSelections.
        var openRequests = goal.Tasks
            .Where(task => task.RequiredRole is AgentRole.Tester or AgentRole.Reviewer)
            .SelectMany(task => task.LastVerification?.MergedReviewFindings ?? [])
            .Where(finding => finding.State == ReviewFindingState.Open && finding.EvidenceRequest is not null)
            .Select(finding => new
            {
                finding.StableId,
                Request = FindingEvidenceExecutionClassifier.BuildRequestIdentity(finding.EvidenceRequest!)
            })
            .Distinct()
            .OrderBy(finding => finding.StableId, StringComparer.Ordinal)
            .ThenBy(finding => finding.Request, StringComparer.Ordinal);

        var inputs = new
        {
            rawTestsField,
            Brief = PreTesterNamedTestClasses.Harvest(goal.Objective),
            Planner = PreTesterNamedTestClasses.Harvest(plannerOutput),
            openRequests,
            baseCommit,
            worktreePath,
            executionBasis,
            // Resuming a started entry restores its ordered selections and not-run list.
            Prior = prior is null ? null : new { prior.Outcome, prior.ReceiptId, prior.Selections, prior.NotRun },
            superseded,
            freshReceiptId
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs)));
    }
}

internal static class PreTesterSelectionInputs
{
    internal static string NormalizeDeclaration(string testsField)
    {
        if (string.IsNullOrWhiteSpace(testsField)) return testsField;
        var deferred = testsField.IndexOf("deferred", StringComparison.OrdinalIgnoreCase);
        var afterDeferred = deferred + "deferred".Length;
        if (deferred >= 0 &&
            (deferred == 0 || char.IsWhiteSpace(testsField[deferred - 1])) &&
            (afterDeferred == testsField.Length || !char.IsLetterOrDigit(testsField[afterDeferred])))
            return testsField;

        var separator = testsField.IndexOf(" - ", StringComparison.Ordinal);
        var names = separator < 0 ? testsField : testsField[(separator + 3)..];
        var declaration = $"deferred - {names}";
        return DeveloperDeferredTestClassNames.Parse(declaration).Count > 0 ? declaration : testsField;
    }

    internal static void AddNamedAndOpenFindingSelections(List<FindingEvidenceSelection> selected, Goal goal,
        TaskSpec tester, string worktreePath, AcceptanceGateEngineSettings settings,
        Func<string, string, IReadOnlyList<string>> resolveSiblingClasses)
    {
        foreach (var selection in PreTesterNamedTestClasses.Select(goal, tester, worktreePath))
        {
            if (FindingEvidenceRequestNormalization.TryNormalize(new FindingEvidenceRequest([selection]), settings,
                    (_, _) => [], out var normalized, out _, out _, out _))
                selected.AddRange(normalized.Selections);
        }

        // Open requests follow diff, declaration, Brief and Planner selections.
        DeveloperDeferredTestSelectionNormalization.AddOpenFindingSelections(selected, goal, settings, resolveSiblingClasses);
    }
}
