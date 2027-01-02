using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorStewardActionPolicy
{
    internal sealed record Entry(string Action, bool Allowed, string EvidenceRule);

    private const string RouteEvidence = "steward-case=<letter>, steward-trigger=<key>, steward-case=<letter> trigger=<identity>, precondition";
    internal static readonly Entry CloseD = new("close D", true, "steward-case=D, steward-trigger=<key>, steward-case=D trigger=<identity>, precondition");
    internal static readonly Entry CloseE = new("close E", true, "steward-case=E, steward-trigger=<key>, steward-case=E trigger=<identity>, precondition");
    internal static readonly Entry CaseG = new("reopen-regate G", true, "steward-case=G, branch-head=<sha>, steward-case=G conductor head=<sha>");
    internal static readonly Entry LegacyG = new("reopen-regate G legacy", true, "steward-case=G, steward-case=G trigger=<identity>");
    internal static readonly Entry Apparatus = new("reopen-regate I", true, "steward-case=I, branch-head=<sha>, apparatus-gate=regate, steward-case=I trigger=<identity>; census path adds cross-goal-census=<test>|failed-goals=<n>|passed-goals=<n> per failing test and focused-evidence:<pointer>");
    internal static readonly Entry Finding = new("route NewTestFinding", true, RouteEvidence);
    internal static readonly Entry Clarification = new("route ContractClarification", true, RouteEvidence);
    internal static readonly Entry ReviewerRetry = new("route E ContractClarification", true,
        "steward-case=E, steward-trigger=<key>, developer-task=<id>, developer-close-intent=<id>, dispatch-base=<sha>, developer-dispatch=<ticks>");
    internal static readonly Entry Drift = new("route MainDriftConflict", true,
        "steward-case=H only, steward-case=H trigger=<goal>:<task>:DeveloperMainDriftConflict, steward-trigger=<key>, precondition");
    internal static readonly Entry OtherClose = new("close unlisted", false, "");
    internal static readonly Entry OtherRegate = new("reopen-regate unlisted", false, "");
    internal static readonly Entry OtherRoute = new("route unlisted", false, "");
    internal static readonly Entry VerifyManual = new("verify-manual", false, "");
    internal static readonly Entry Unsupported = new("unknown shape", false, "");

    internal static IReadOnlyList<Entry> Entries { get; } =
        [CloseD, CloseE, CaseG, LegacyG, Apparatus, Finding, Clarification, ReviewerRetry, Drift,
         OtherClose, OtherRegate, OtherRoute, VerifyManual, Unsupported];

    internal static Entry Classify(Goal goal, TaskSpec task, AdjudicateOperatorIntentPayload payload,
        DateTimeOffset now)
    {
        var shape = payload.Shape?.Trim().ToLowerInvariant();
        if (shape == "route")
        {
            return Enum.TryParse<RetryCause>(payload.Cause, true, out var cause)
                ? Route(goal, task, payload, cause) : OtherRoute;
        }
        if (shape == "reopen-regate")
        {
            if (ConductorStewardCaseG.Admits(goal, task, payload, now))
                return payload.Precedent!.StartsWith(ConductorStewardCaseG.StewardPrecedentPrefix, StringComparison.Ordinal)
                    ? LegacyG : CaseG;
            return ConductorStewardApparatusGateDetector.Admits(goal, payload) ? Apparatus : OtherRegate;
        }
        if (shape == "close")
        {
            var cases = (payload.EvidenceReferences ?? [])
                .Where(reference => reference?.StartsWith("steward-case=", StringComparison.Ordinal) == true).ToArray();
            if (cases is ["steward-case=D"] && payload.Precedent?.StartsWith("steward-case=D trigger=", StringComparison.Ordinal) == true)
                return CloseD;
            if (cases is ["steward-case=E"] && payload.Precedent?.StartsWith("steward-case=E trigger=", StringComparison.Ordinal) == true)
                return CloseE;
            return OtherClose;
        }
        return shape == "verify-manual" ? VerifyManual : Unsupported;
    }

    // The paired close receipt only exists at apply time. Adjudication checks it before retrying.
    private static Entry Route(Goal goal, TaskSpec task, AdjudicateOperatorIntentPayload payload, RetryCause cause)
    {
        var references = payload.EvidenceReferences ?? [];
        if (references.Contains("steward-case=E", StringComparer.Ordinal))
            return cause == RetryCause.ContractClarification && task.RequiredRole == AgentRole.Reviewer &&
                payload.Shape == "route" && payload.Cause == nameof(RetryCause.ContractClarification) &&
                references.Where(reference => reference?.StartsWith("steward-case=", StringComparison.Ordinal) == true)
                    .SequenceEqual(["steward-case=E"])
                ? ReviewerRetry : OtherRoute;
        return cause switch
        {
            RetryCause.NewTestFinding => Finding,
            RetryCause.ContractClarification => Clarification,
            RetryCause.MainDriftConflict when task.RequiredRole == AgentRole.Developer &&
                payload.Precedent?.StartsWith(
                    $"{ConductorStewardMainDriftDetector.CaseReference} trigger={goal.Id.Value}:{task.Id.Value}:",
                    StringComparison.Ordinal) == true &&
                payload.Precedent.EndsWith($":{ConductorStewardTriggerKind.DeveloperMainDriftConflict}", StringComparison.Ordinal) &&
                payload.EvidenceReferences?.Where(reference => reference?.StartsWith("steward-case=", StringComparison.Ordinal) == true)
                    .SequenceEqual([ConductorStewardMainDriftDetector.CaseReference]) == true => Drift,
            _ => OtherRoute
        };
    }
}
