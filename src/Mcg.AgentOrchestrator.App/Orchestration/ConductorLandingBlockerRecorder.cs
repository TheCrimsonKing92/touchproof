using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorLandingBlockerRecorder
{
    internal const string DependencyWaitStagePrefix = "dependency:";
    internal const string DependencyWaitSlug = "dependency-wait";

    internal static readonly IReadOnlyDictionary<string, (string Actor, string Verb)> NextActions =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            [RecurringUnrelatedTestDisposition.HoldKey] = ("operator", "land-fix-item"),
            [RecurringUnrelatedTestDisposition.RegateKey] = ("conductor", "next-tick"),
            ["multi-repository-landing-failed"] = ("operator", "repair-multi-repository-landing"),
            ["multi-repository-tuple-landing"] = ("conductor", "next-tick"),
            ["multi-repository-acceptance-stale"] = ("conductor", "next-tick"),
            ["multi-repository-acceptance-pending"] = ("conductor", "next-tick"),
            ["multi-repository-landing-blocked"] = ("conductor", "next-tick"),
            ["criterion-evidence-hold"] = ("evidence-owner", "criterion-evidence-record"),
            ["operator-prelanding-repeat-gate"] = ("Operator", "criterion-evidence-record"),
            ["acceptance-apparatus-hold"] = ("operator", "acceptance-retry"),
            ["environmental-apparatus-hold"] = ("operator", "acceptance-retry"),
            ["evidence-mutation-lease-hold"] = ("conductor", "next-tick"),
            ["replacement-evidence-mutation-lease"] = ("conductor", "next-tick"),
            ["acceptance-width-admission"] = ("conductor", "next-tick"),
            ["gate-start-infrastructure-deferred"] = ("conductor", "next-tick"),
            ["gate-start-build-slots-busy"] = ("conductor", "next-tick"),
            ["gate-start-build-lock-blocked"] = ("conductor", "next-tick"),
            ["attempt-running-in-background"] = ("conductor", "gate-reconciliation"),
            [DependencyWaitSlug] = ("conductor", "next-tick")
        };

    internal static bool IsDependencyWaitKind(string kind) =>
        kind.StartsWith(DependencyWaitStagePrefix, StringComparison.Ordinal) &&
        kind.EndsWith("/" + DependencyWaitSlug, StringComparison.Ordinal);

    internal static void ObserveDependencyWait(
        AgentOrchestratorKernel kernel, Goal goal, DependencyWaitTransitions.Effect.ObserveWait effect,
        HashSet<GoalId> changedGoalIds)
    {
        try
        {
            var current = kernel.GetGoal(goal.Id);
            if (current.Status is not (GoalStatus.Verified or GoalStatus.Verifying))
                return;

            var wait = effect.Wait;
            var ids = wait.Binding.DependencyIds;
            var kind = DependencyWaitStagePrefix + ids + "/" + DependencyWaitSlug;
            var next = NextActions[DependencyWaitSlug];
            if (current.ObserveLandingBlocker(new GoalLandingBlocker(
                kind, wait.Reason, kind + ":" + ids, wait.Since, next.Actor, next.Verb)))
                changedGoalIds.Add(current.Id);
        }
        catch (Exception ex)
        {
            ReportFailure(goal, ex);
        }
    }

    internal static void ClearDependencyWait(
        AgentOrchestratorKernel kernel, Goal goal, DependencyWaitTransitions.Effect.ClearWait effect,
        HashSet<GoalId> changedGoalIds)
    {
        var current = kernel.GetGoal(goal.Id);
        if (DependencyWaitTransitions.State.FromPersisted(current.Id, current.LandingBlocker).Current == effect.Expected &&
            current.ClearLandingBlocker())
            changedGoalIds.Add(current.Id);
    }

    internal static void Observe(
        AgentOrchestratorKernel kernel, Goal goal, ConductorAdvanceOutcome outcome,
        DateTimeOffset observedAt, HashSet<GoalId> changedGoalIds)
    {
        try
        {
            var current = kernel.GetGoal(goal.Id);
            if (current.LandingBlocker is { } blocker && IsDependencyWaitKind(blocker.Kind))
                return;

            bool changed;
            if (outcome is ConductorAdvanceOutcome.Held held
                && (held.State is GoalLifecycleState.Verified or GoalLifecycleState.Verifying
                    || current.Status == GoalStatus.Verified))
            {
                var kind = held.Decision is { } decision
                    ? decision.Stage + "/" + decision.DiscriminatingEvidence
                    : "untyped/" + held.Owner;
                if (IsDependencyWaitKind(kind))
                    return;

                var ownerNext = ConductorHoldOwnerNextAction.For(held.Owner);
                var next = held.Decision is { } typed
                    ? NextActions.TryGetValue(typed.DiscriminatingEvidence, out var action)
                        ? action : (Actor: "unmapped", Verb: "unmapped")
                    : (Actor: ownerNext.Actor, Verb: ownerNext.Verb);
                var identity = kind + ":" + held.StableIdentity;
                var sameTypedIdentity = held.StableIdentity is not null &&
                    current.LandingBlocker is { } prior && prior.Kind == kind && prior.Identity == identity;
                changed = current.ObserveLandingBlocker(new GoalLandingBlocker(
                    kind, held.Reason.Replace('\r', ' ').Replace('\n', ' '),
                    identity, observedAt, next.Actor, next.Verb)) && !sameTypedIdentity;
            }
            else if (outcome is ConductorAdvanceOutcome.Escalated escalated
                && (escalated.State == GoalLifecycleState.Verified || current.Status == GoalStatus.Verified)
                && escalated.Decision is { Stage: "landing", DiscriminatingEvidence: "acceptance-not-accepted" }
                && escalated.Reason.TrimStart().StartsWith("acceptance passed at ", StringComparison.Ordinal))
            {
                const string kind = "landing/landing-held-after-pass";
                // The landing decision supplies the post-pass classification. The board independently
                // checks the full current candidate SHA against the latest journal outcome.
                var candidate = escalated.Reason.TrimStart()["acceptance passed at ".Length..]
                    .Split([';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                changed = current.ObserveLandingBlocker(new GoalLandingBlocker(
                    kind, PassedGateHoldEvidence.Detail(escalated.Decision, escalated.Reason),
                    kind + ":" + candidate, observedAt, "unmapped", "unmapped"));
            }
            else if (current.Status == GoalStatus.Verified &&
                (outcome is ConductorAdvanceOutcome.Escalated
                    { Decision.DiscriminatingEvidence: "criterion-evidence-rebind-outstanding" } ||
                 outcome is ConductorAdvanceOutcome.Escalated denylist &&
                    denylist.Reason.Contains(LandingDenylistOwnerGate.HoldReasonPrefix, StringComparison.Ordinal)))
            {
                var escalation = (ConductorAdvanceOutcome.Escalated)outcome;
                var kind = escalation.Decision?.DiscriminatingEvidence == "criterion-evidence-rebind-outstanding"
                    ? "landing/criterion-evidence-rebind-outstanding" : "landing/landing-denylist";
                if (IsDependencyWaitKind(kind))
                    return;

                changed = current.ObserveLandingBlocker(new GoalLandingBlocker(
                    kind, escalation.Reason, kind, observedAt, "operator",
                    kind.EndsWith("landing-denylist", StringComparison.Ordinal) ? "approve-policy-change" : "criterion-evidence-record"));
            }
            else
            {
                changed = current.ClearLandingBlocker();
            }

            if (changed) changedGoalIds.Add(current.Id);
        }
        catch (Exception ex)
        {
            ReportFailure(goal, ex);
        }
    }

    private static void ReportFailure(Goal goal, Exception ex)
    {
        try
        {
            Console.Error.WriteLine(
                $"LANDING_BLOCKER_RECORD_FAILED goal={goal.Id.Value[..8]} exception={ex.GetType().Name}");
            Console.Error.Flush();
        }
        catch
        {
            // Console diagnostics are best effort during fault isolation.
        }
    }
}
