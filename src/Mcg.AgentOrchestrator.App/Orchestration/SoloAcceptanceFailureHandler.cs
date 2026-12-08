using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Owns solo failure retention, evidence admission, retry accounting and inspectable holds.</summary>
internal sealed class SoloAcceptanceFailureHandler(
    Func<AgentOrchestratorKernel?> kernelReader,
    Action<Goal, IReadOnlyList<string>, string?, string?, IReadOnlyList<AcceptanceCheckAttribution>?, string?> recordFailure,
    Func<DateTimeOffset> utcNow,
    Func<Goal, SoloAcceptanceConsumptionContext?> readContext,
    Func<GoalId, TaskId, IReadOnlyList<string>, int> recordRetryFeedback,
    Func<Goal, string, ConductorAutonomyPolicy, AttributedFailureRouteDecision, ConductorAdvanceResult> routeFailure,
    Action<Goal, GoalLifecycleState, string> recordEscalation,
    Func<Goal, ConductorParallelAcceptanceAttempt?>? readAttempt = null,
    Func<Goal, AttributedFailureRouteDecision, AttributedFailureRouteDecision>? diagnose = null,
    Func<Goal, string, ConductorAutonomyPolicy, AcceptanceVerificationSummary, ConductorAdvanceResult?>? advanceRepair = null)
{
    internal ConductorAdvanceResult Complete(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        AcceptanceVerificationSummary acceptance, Action? afterRecord = null)
    {
        Record(goal, acceptance);
        afterRecord?.Invoke();
        if (advanceRepair?.Invoke(goal, prefix, policy, acceptance) is { } repair) return repair;
        var current = readContext(goal);
        return SoloFreshGateAdmission.TryConsume(kernelReader(), goal, prefix, policy,
            current is null ? null : new(current.CandidateSha, current.MainSha), recordEscalation)
            ?? Hold(goal, prefix, policy, SoloHoldReasons.AwaitingConsumption);
    }

    private void Record(Goal goal, AcceptanceVerificationSummary acceptance)
    {
        var checks = acceptance.FailedChecks ?? acceptance.RequiredUnmetCriteria.Select(check => check.Name).ToArray();
        var kernel = kernelReader();
        if (kernel is not null)
        {
            kernel.RecordAcceptanceFailure(goal.Id, checks, acceptance.BranchHeadSha, acceptance.MainHeadSha,
                acceptance.CheckAttributions, acceptance.BaselineAttestation, acceptance.AttemptId, acceptance.SoloFailureReceipt);
            var current = readContext(goal);
            kernel.RouteRecordedAcceptanceFailure(goal.Id, "Solo acceptance failure retained for evidence validation.",
                failure => AcceptanceFailurePairCurrency.Classify(failure.BranchHeadSha, failure.MainHeadSha,
                    current?.CandidateSha, current?.MainSha) == AcceptanceFailurePairCurrency.Currency.Current);
        }
        else
        {
            recordFailure(goal, checks, acceptance.BranchHeadSha, acceptance.MainHeadSha,
                acceptance.CheckAttributions, acceptance.BaselineAttestation);
            goal.RecordAcceptanceFailure(checks, utcNow(), acceptance.BranchHeadSha, acceptance.MainHeadSha,
                acceptance.CheckAttributions, acceptance.BaselineAttestation, acceptance.AttemptId, acceptance.SoloFailureReceipt);
        }
    }

    internal ConductorAdvanceResult Route(Goal goal, string prefix, ConductorAutonomyPolicy policy)
    {
        var current = readContext(goal);
        var evidence = SoloAcceptanceFailureReceiptReader.Read(goal, current);
        var recorded = goal.LatestAcceptanceFailure;
        var currency = AcceptanceFailurePairCurrency.Classify(recorded?.BranchHeadSha, recorded?.MainHeadSha,
            current?.CandidateSha, current?.MainSha);
        if (recorded is not null && currency != AcceptanceFailurePairCurrency.Currency.Current)
        {
            var cause = evidence.Reason == SoloHoldReasons.RevisionMismatch
                ? SoloHoldReasons.RevisionMismatch : SoloHoldReasons.CandidateMismatch;
            if (currency == AcceptanceFailurePairCurrency.Currency.Superseded && current is not null &&
                SoloFreshGateAdmission.WasAdmitted(goal, cause, current.CandidateSha, current.MainSha))
                return Hold(goal, prefix, policy, cause);
            if (SoloFreshGateAdmission.TryConsume(kernelReader(), goal, prefix, policy,
                current is null ? null : new(current.CandidateSha, current.MainSha), recordEscalation, cause) is { } consumed)
                return consumed;
        }
        var failure = evidence.Failure;
        if (evidence.Reason == SoloHoldReasons.RevisionMismatch)
        {
            if (current is not null && SoloFreshGateAdmission.WasAdmitted(goal, evidence.Reason, current.CandidateSha, current.MainSha))
                return Hold(goal, prefix, policy, evidence.Reason);
            return SoloFreshGateAdmission.TryAdmit(kernelReader(), goal, prefix, policy, current, evidence.Reason)
                ?? Hold(goal, prefix, policy, SoloHoldReasons.FreshGateUnavailable);
        }
        if (evidence.Reason == SoloHoldReasons.ReceiptAbsent)
        {
            if (goal.LatestAcceptanceFailure?.CheckAttributions?.Any(check => check.Origin == AcceptanceFailureOrigin.Inherited) == true)
                return Hold(goal, prefix, policy, SoloHoldReasons.ReceiptAbsentInherited);
            failure = SoloAttemptTrxFailureReader.Read(goal, readAttempt?.Invoke(goal));
            if (failure is null)
            {
                if (current is not null && SoloFreshGateAdmission.WasAdmitted(goal, evidence.Reason, current.CandidateSha))
                    return Hold(goal, prefix, policy, evidence.Reason);
                return SoloFreshGateAdmission.TryAdmit(kernelReader(), goal, prefix, policy, current, evidence.Reason)
                    ?? Hold(goal, prefix, policy, SoloHoldReasons.FreshGateUnavailable);
            }
        }
        var route = AttributedFailureDeveloperRoute.Decide(goal, failure, current?.CandidateSha, current?.MainSha);
        if (route.DeclineReason == SoloHoldReasons.CandidateMismatch)
        {
            if (current is not null && SoloFreshGateAdmission.WasAdmitted(goal, route.DeclineReason, current.CandidateSha, current.MainSha))
                return Hold(goal, prefix, policy, route.DeclineReason);
            return SoloFreshGateAdmission.TryAdmit(kernelReader(), goal, prefix, policy, current, route.DeclineReason)
                ?? Hold(goal, prefix, policy, SoloHoldReasons.FreshGateUnavailable);
        }
        if (!route.IsRoute)
            return Hold(goal, prefix, policy, failure is null ? evidence.Reason : route.DeclineReason!);
        return RouteIntroduced(goal, prefix, policy, failure!, route);
    }

    internal ConductorAdvanceResult RouteIntroduced(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        AttributedFailure failure, AttributedFailureRouteDecision route)
    {
        if (SoloCorrectionRetryBudget.HoldReason(goal, failure, policy.MaxCriterionRetries) is { } capReason)
            return Hold(goal, prefix, policy, capReason);
        route = diagnose?.Invoke(goal, route) ?? route;
        if (AttributedFailureDiagnosisTarget.TryHold(goal, prefix, policy, route, recordEscalation) is { } held) return held;
        // The existing accounting and route marker are included in the dispatch
        // checkpoint before any worker starts. Replay never charges another retry.
        recordRetryFeedback(goal.Id, route.DeveloperTaskId!, [route.Feedback!]);
        return routeFailure(goal, prefix, policy, route);
    }

    internal static SoloAcceptanceConsumptionContext? ReadContext(Goal goal, string? executionDirectory, GateReadyCandidateRevisionPair? revisions)
    {
        var path = executionDirectory is null ? null : GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        return path is null || revisions is null ? null : ReadCheckoutContext(path, revisions);
    }

    private static SoloAcceptanceConsumptionContext? ReadCheckoutContext(string path, GateReadyCandidateRevisionPair revisions)
    {
        if (SoloCheckoutContextObjectReader.TryRead(path, revisions.BranchRevision, revisions.MainRevision) is { } context)
            return new(revisions.BranchRevision!, revisions.MainRevision!, context.Tree, context.Baseline);

        string? Read(params string[] args)
        {
            var result = GitCli.Run(path, args);
            return result.Succeeded ? result.Output.Trim() : null;
        }
        var tree = Read("rev-parse", revisions.BranchRevision + "^{tree}");
        var baseline = Read("merge-base", revisions.BranchRevision, revisions.MainRevision);
        return tree is null || baseline is null ? null : new(revisions.BranchRevision, revisions.MainRevision, tree, baseline);
    }

    internal static bool HasVerifiedSoloCorroboration(Goal goal, AcceptanceVerificationSummary acceptance,
        string executionDirectory, string integrationBranch, Func<Goal, SoloAcceptanceConsumptionContext?> readContext,
        Func<Goal, GateReadyCandidateRevisionPair?> readCurrentRevisions)
    {
        if (acceptance.SoloFailureReceipt is not { } envelope || goal.LatestAcceptanceFailure?.SoloFailureReceipt != envelope)
            return false;

        var current = readContext(goal);
        // A solo gate can execute in the repository checkout without a dedicated goal worktree.
        var useRepositoryCheckout = current is null && GoalWorktrees.TryResolve(executionDirectory, goal.Id) is null;
        if (useRepositoryCheckout)
            current = ReadCheckoutContext(executionDirectory,
                ConductorGitRevisionReader.ReadRequiredPair(executionDirectory, integrationBranch));
        if (current is null || current.CandidateSha != acceptance.BranchHeadSha || current.MainSha != acceptance.MainHeadSha ||
            SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, current, acceptance) is not { } partition ||
            partition.Findings.Any(finding => !finding.Inherited || finding.Reason is not null))
            return false;

        var executed = partition.Findings.Select(finding => (finding.Check, finding.Identity)).ToHashSet();
        if (!executed.SetEquals(acceptance.RequiredUnmetCriteria.SelectMany(check =>
                (check.FailingTestIdentities ?? []).Select(identity => (check.Name, identity)))))
            return false;

        var latest = useRepositoryCheckout
            ? ConductorGitRevisionReader.ReadRequiredPair(executionDirectory, integrationBranch)
            : readCurrentRevisions(goal);
        return latest == new GateReadyCandidateRevisionPair(current.CandidateSha, current.MainSha);
    }

    internal ConductorAdvanceResult Hold(Goal goal, string prefix, ConductorAutonomyPolicy policy, string reason)
    {
        var failure = goal.LatestAcceptanceFailure ?? goal.RetainedAcceptanceFailure;
        var receipt = failure?.SoloFailureReceipt;
        var next = SoloHoldNextAction.For(reason);
        var detail = $"Solo acceptance correction held: {reason}; attempt={failure?.AttemptId ?? "absent"}; " +
            $"evidence={receipt?.Evidence?.Path ?? "absent"}; sha256={receipt?.Evidence?.Sha256 ?? "absent"}" +
            $"; mechanism: {next.Mechanism}; owner: {next.Owner}; next action: {next.NextAction}";
        var state = GoalLifecycle.ResolveState(goal);
        recordEscalation(goal, state, detail);
        return new(goal.Id.Value, prefix, policy.Name,
            new ConductorAdvanceOutcome.Held(state, detail)
            {
                Decision = new("solo-acceptance-correction", "Hold", 1, reason, detail,
                [
                    new("goalId", goal.Id.Value),
                    new("attemptId", failure?.AttemptId ?? "absent"),
                    new("candidateSha", failure?.BranchHeadSha ?? "absent"),
                    new("mainSha", failure?.MainHeadSha ?? "absent"),
                    new("evidencePath", receipt?.Evidence?.Path ?? "absent"),
                    new("evidenceSha256", receipt?.Evidence?.Sha256 ?? "absent")
                ])
            });
    }
}
