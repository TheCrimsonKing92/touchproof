using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// A started run owns its recorded identity and obligations until a terminal entry replaces it.
internal static class PreTesterStartedEvidence
{
    internal const string TruncatedStoredMessage = nameof(TruncatedStoredMessage);
    internal const string MalformedSelectionName = nameof(MalformedSelectionName);

    // Notices belong to the receipt for the conductor process lifetime, across driver instances.
    private static readonly ConcurrentDictionary<string, byte> DriftNotices = new(StringComparer.Ordinal);

    internal static Action<string> DriftProgress(string receiptId) => line =>
    {
        if (DriftNotices.TryAdd(receiptId, 0)) Console.WriteLine(line);
    };

    internal static bool TryAbandon(PreTesterEvidenceEntry? prior, string reason, Action<PreTesterEvidenceEntry, string> record)
    {
        if (prior?.Outcome != "started") return false;
        var abandoned = prior with { Outcome = "abandoned", ResultPath = null, FailingTests = [], AbandonmentReason = ReasonToken(reason) };
        record(abandoned, PreTesterEvidenceIndexLines.FormatMarker(abandoned));
        return true;
    }

    internal static bool HasAbandonmentReason(string message, string reason) =>
        message.EndsWith(AbandonmentSuffix(reason), StringComparison.Ordinal);

    internal static PreTesterEvidenceEntry CreateRequest(string candidateSha, string receiptId,
        IReadOnlyList<FindingEvidenceSelection> selections, IReadOnlyList<string> notRun, PreTesterEvidenceEntry? prior,
        DeveloperDeferredTestSelection diff, DeveloperDeferredTestSelection declaration, PreTesterGuardSelections guards)
    {
        var names = selections.Select(ConductorDriver.FormatFindingEvidenceSelection).ToArray();
        // A resumed run owns its recorded origins. Legacy starts carry no origin evidence.
        return new("started", candidateSha, receiptId, names, notRun, null, [],
            DiffSelections: prior is null ? SelectedOrigins(diff) : prior.DiffSelections,
            DeclaredSelections: prior is null ? SelectedOrigins(declaration) : prior.DeclaredSelections);

        string[] SelectedOrigins(DeveloperDeferredTestSelection source) =>
            source.Selections.Select(guards.UseCliProject).Select(ConductorDriver.FormatFindingEvidenceSelection)
                .Intersect(names, StringComparer.Ordinal).ToArray();
    }

    internal static void RecordStarted(PreTesterEvidenceEntry entry, Action<PreTesterEvidenceEntry, string> record) =>
        record(entry, PreTesterEvidenceIndexLines.FormatMarker(entry));

    private static string AbandonmentSuffix(string reason) =>
        "; abandoned_reason=" + ReasonToken(reason);

    internal static string ReasonToken(string reason) =>
        Regex.Replace(reason, "(?<!^)([A-Z])", "-$1").ToLowerInvariant();
}

internal sealed record PreTesterEvidenceRecorder(
    Action<GoalId, TaskId, PreTesterEvidenceEntry, string> Request,
    Action<GoalId, TaskId, PreTesterEvidenceEntry, string> Run)
{
    internal static PreTesterEvidenceRecorder FromLegacy(Action<GoalId, TaskId, string> request,
        Action<GoalId, TaskId, string> run) => new(
            (gid, tid, _, message) => request(gid, tid, message),
            (gid, tid, _, message) => run(gid, tid, message));
}
