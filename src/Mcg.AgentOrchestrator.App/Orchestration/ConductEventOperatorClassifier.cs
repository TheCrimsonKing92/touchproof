using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductEventOperatorClassifier
{
    internal const string Decision = "decision";
    internal const string Outcome = "outcome";

    internal static string? Classify(string eventKind, string detail)
    {
        if (eventKind is "goal-stalled" or "worker-capacity-stalled" or "experiment-reading-due")
        {
            return Decision;
        }

        var tokens = detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool HasToken(string token) => tokens.Contains(token, StringComparer.Ordinal);
        bool StartsWithToken(string token) => detail.StartsWith(token, StringComparison.Ordinal)
            && (detail.Length == token.Length || char.IsWhiteSpace(detail[token.Length]));
        var stewardKind = tokens.Length >= 3 && tokens[0].StartsWith("trigger=", StringComparison.Ordinal)
            && tokens[2].StartsWith("case=", StringComparison.Ordinal) ? tokens[1] : null;

        return eventKind switch
        {
            "train-receipt-held" when StartsWithToken("TRAIN_RECEIPT_HELD") => Decision,
            "train-receipt-released" when StartsWithToken("TRAIN_RECEIPT_RELEASED") => Decision,
            "train-receipt-expired" when StartsWithToken("TRAIN_RECEIPT_EXPIRED") => Decision,
            "train-receipt-member-refused" when StartsWithToken("TRAIN_RECEIPT_MEMBER_REFUSED") => Decision,
            "rebase-automerge" when StartsWithToken("REBASE_CONFLICT_AUTOMERGE") && HasToken("result=merged") && !HasToken("result=refused") => Outcome,
            "rebase-automerge" when StartsWithToken("REBASE_CONFLICT_AUTOMERGE") && HasToken("result=refused") && !HasToken("result=merged") => Decision,
            "cohort-attribution-retracted" when StartsWithToken("COHORT_ATTRIBUTION_RETRACTED") => Decision,
            "host-health" when StartsWithToken("HOST_HEALTH_DEGRADED") => Decision,
            "main-full-verification" when StartsWithToken(MainFullVerificationCoordinator.HoldEvent) => Decision,
            "main-full-verification" when StartsWithToken(MainFullVerificationCoordinator.Event) && HasToken("result=passed") => Outcome,
            "host-health" when StartsWithToken("HOST_HEALTH_RECOVERED") => Outcome,
            "program-health" when StartsWithToken("PROGRAM_HEALTH_ALERT") => Decision,
            "program-health" when StartsWithToken("PROGRAM_HEALTH_CLEARED") => Outcome,
            CapabilityHealthMonitor.EventKind when StartsWithToken(CapabilityHealthMonitor.DegradedEvent) => Decision,
            CapabilityHealthMonitor.EventKind when StartsWithToken(CapabilityHealthMonitor.RestoredEvent) => Outcome,
            "invariant-breach" when (StartsWithToken("INVARIANT_BREACH") || StartsWithToken("INVARIANT_CLEARED"))
                && InvariantKind(tokens) == ConductorInvariantThresholds.FinishedUnreconciledKind => null,
            "invariant-breach" when StartsWithToken("INVARIANT_BREACH") => Decision,
            "invariant-breach" when StartsWithToken("INVARIANT_CLEARED") => Outcome,
            "remote-executor-health" when StartsWithToken("REMOTE_EXECUTOR_WARNING") => Decision,
            "remote-executor-health" when StartsWithToken("REMOTE_EXECUTOR_RECOVERED") => Outcome,
            "executor-tools-deploy" when StartsWithToken("EXECUTOR_TOOLS_DEPLOY") && HasToken("outcome=failed") => Decision,
            "executor-tools-deploy" when StartsWithToken("EXECUTOR_TOOLS_DEPLOY") && HasToken("outcome=deployed") => Outcome,
            "state-log-divergence" when StartsWithToken("STATE_LOG_DIVERGENCE") =>
                ClassifyStateLogDivergence(tokens),
            "host-health" when StartsWithToken("HOST_HEALTH_FOREGROUND_LOCK_ARMED") => Decision,
            "host-health" when StartsWithToken("HOST_HEALTH_FOREGROUND_LOCK_DISARMED") => Outcome,
            "host-health" when StartsWithToken("HOST_HEALTH_PAGED_POOL_HIGH") => Decision,
            "host-health" when StartsWithToken("HOST_HEALTH_PAGED_POOL_NORMAL") => Outcome,
            "host-health" when StartsWithToken("HOST_HEALTH_WORKER_SANDBOX_OFF") => Decision,
            "host-health" when StartsWithToken("HOST_HEALTH_WORKER_SANDBOX_ON") => Outcome,
            "host-health" when StartsWithToken("HOST_HEALTH_REPOSITORY_LOW_WRITABLE") => Decision,
            "host-health" when StartsWithToken("HOST_HEALTH_REPOSITORY_LOW_WRITABLE_CLEARED") => Outcome,
            "test-impact-degraded" when StartsWithToken("TEST_IMPACT_DEGRADED") => Outcome,
            "test-impact-headroom-low" when StartsWithToken("TEST_IMPACT_HEADROOM_LOW") => Decision,
            "sweep-blocker" => HasToken(ReconcileSweepRemediationCoordinator.AcceptanceQueueOwnerField)
                ? null : Decision,
            "loop-handoff" when StartsWithToken("ACTIVATION_REVERTED")
                || StartsWithToken("ACTIVATION_MAIN_REVERT_HELD")
                || StartsWithToken("ACTIVATION_FAILED_BOTH")
                || StartsWithToken("LOOP_HANDOFF_FAILED")
                || StartsWithToken("SUPERVISOR_ESCALATED") => Decision,
            "loop-handoff" when StartsWithToken("SUPERVISOR_CRASHED") && tokens.Length >= 2
                && tokens[1] == "source=unhandled" => Decision,
            "supervisor-handoff" when StartsWithToken("SUPERVISOR_HANDOFF_ABANDONED") => Decision,
            "loop-handoff" or "adopted-build-push" when StartsWithToken("ADOPTED_BUILD_PUSH_HELD") => Decision,
            "goal" or "goal-landing" when StartsWithToken("GOAL") && tokens.Length >= 4
                && tokens[1].StartsWith("goal=", StringComparison.Ordinal)
                && tokens[2].StartsWith("result=", StringComparison.Ordinal) && tokens[3] == "state=Failed" =>
                tokens[2] == "result=held" && HasConductorOwnedHold(tokens) ? null : Decision,
            "goal" or "goal-landing" when StartsWithToken("GOAL") && tokens.Length >= 4
                && tokens[1].StartsWith("goal=", StringComparison.Ordinal)
                && tokens[2] == "result=held" && tokens[3].StartsWith("state=", StringComparison.Ordinal)
                && StructuredHoldOwner(tokens) == nameof(ConductorHoldOwner.Operator) => Decision,
            "steward" when stewardKind is "kind=ask-owner" or "kind=model-failure" => Decision,
            "steward" when stewardKind is "kind=route" or "kind=close" => Outcome,
            LandingApprovalHoldEvents.HeldKind when StartsWithToken(LandingApprovalHoldEvents.HeldDetail) => Decision,
            LandingApprovalHoldEvents.ReleasedKind when StartsWithToken(LandingApprovalHoldEvents.ReleasedDetail) => Outcome,
            "goal-escalation" => StartsWithToken("GOAL") &&
                (IsAuthorEligibleEscalation(tokens) || IsAuthorEligibleDependencyHold(tokens)) ? null : Decision,
            "author" => StructuredField(tokens, "kind", start: 0) switch
            {
                "answer" or "grounded-answer" or "frozen-fact-ruling" or AuthorScopeGrantEligibility.DecisionAction
                    or "recommendation-applied" or "no-action" => Outcome,
                "ask-owner" or "model-failure" => Decision,
                _ => null
            },
            "acceptance" when HasToken("result=failed") || HasToken("result=blocked") => Decision,
            "canary-gate" when HasToken("result=failed") => Decision,
            "acceptance-cohort" when detail.StartsWith("ACCEPTANCE_COHORT ", StringComparison.Ordinal)
                && HasToken("outcome=failed") => Decision,
            "loop-handoff" when StartsWithToken("ACTIVATION_ADOPTED") || StartsWithToken("FLEET_BUILD_ADOPTED") => Outcome,
            ProjectIdleStopMonitor.EventKind when StartsWithToken(ProjectIdleStopMonitor.EventName) => Outcome,
            "loop-handoff" or "adopted-build-push" when StartsWithToken("ADOPTED_BUILD_PUSHED") => Outcome,
            "loop-relaunch" when (StartsWithToken("LOOP_RELAUNCH_SCHEDULED") && !HasToken("reason=home-build-adopted"))
                || StartsWithToken("LOOP_RELAUNCH_NOT_REQUIRED") => Outcome,
            ConductProgressEventClassifier.UpgradeDrainKind when HasToken("state=Escalated") => Decision,
            "judge-panel" when StartsWithToken("PANEL_CASE") => Outcome,
            ConductorJudgeSuspensionEvent.Kind when StartsWithToken(ConductorJudgeSuspensionEvent.Token) => Decision,
            "failure-clusters" when StartsWithToken("FAILURE_CLUSTERS_DAILY") => Outcome,
            "acceptance" when HasToken("result=passed") => Outcome,
            ConductRoutineRollup.EventKind when StartsWithToken(ConductRoutineRollup.Event) => Outcome,
            "canary-gate" when HasToken("result=passed") => Outcome,
            "acceptance-cohort" when (detail.StartsWith("ACCEPTANCE_COHORT ", StringComparison.Ordinal)
                && HasToken("outcome=passed"))
                || StartsWithToken("ACCEPTANCE_COHORT_RECONCILED_DEAD")
                || StartsWithToken("ACCEPTANCE_COHORT_CHILD_COMPLETED") => Outcome,
            "board-fill-draft" when StartsWithToken("BOARD_FILL_DRAFT") =>
                TypedFileable(tokens) == "false" ? null : Decision,
            "board-fill-draft" when StartsWithToken("BOARD_BELOW_TARGET") => Decision,
            "board-fill-draft" when StartsWithToken("BOARD_TARGET_RECOVERED") => Outcome,
            "board-fill-draft" when StartsWithToken("BOARD_FILL_PROGRAM_STARVED") => Decision,
            "board-fill-draft" when StartsWithToken("BOARD_FILL_PROGRAM_COVERED") => Outcome,
            "board-fill-filed" when StartsWithToken("BOARD_FILL_FILED") =>
                StructuredField(tokens, "result") == "refused" && StructuredField(tokens, "terminal") == "false"
                    ? null : Decision,
            _ => null
        };
    }

    private static bool HasConductorOwnedHold(string[] tokens) =>
        StructuredHoldOwner(tokens) is nameof(ConductorHoldOwner.BackgroundAttempt) or nameof(ConductorHoldOwner.AcceptanceQueue)
            or nameof(ConductorHoldOwner.DurableOutbox) or nameof(ConductorHoldOwner.WorkerCapacity)
            or nameof(ConductorHoldOwner.BuildCapacity);

    private static string? StructuredHoldOwner(string[] tokens)
    {
        const string ownerPrefix = "owner=";
        string? owner = null;
        for (var index = 4; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.StartsWith("reason=", StringComparison.Ordinal) ||
                token.StartsWith("decision=", StringComparison.Ordinal))
                break;
            if (!token.StartsWith(ownerPrefix, StringComparison.Ordinal))
                continue;
            if (owner is not null)
                return null;
            owner = token[ownerPrefix.Length..];
        }

        return owner;
    }

    private static string? TypedFileable(string[] tokens)
    {
        const string fileablePrefix = "fileable=";
        string? fileable = null;
        for (var index = 1; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.StartsWith("reasons=", StringComparison.Ordinal))
                break;
            if (!token.StartsWith(fileablePrefix, StringComparison.Ordinal))
                continue;
            if (fileable is not null)
                return null;
            fileable = token[fileablePrefix.Length..];
        }

        return fileable;
    }

    private static bool IsAuthorEligibleDependencyHold(string[] tokens)
    {
        const string reason = "reason=dependency_escalated:";
        return tokens.Length == 5
            && tokens[1].StartsWith("goal=", StringComparison.Ordinal) && tokens[1].Length > "goal=".Length
            && tokens[2] == "result=held" && tokens[3] == "author-eligible=true"
            && tokens[4].StartsWith(reason, StringComparison.Ordinal) && tokens[4].Length > reason.Length;
    }

    private static bool IsAuthorEligibleEscalation(string[] tokens)
    {
        if (tokens.Length < 5 || !tokens[1].StartsWith("goal=", StringComparison.Ordinal)
            || tokens[2] != "result=escalated" || tokens[3] != "state=AwaitingHumanInput")
            return false;

        var eligible = false;
        for (var index = 4; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.StartsWith("reason=", StringComparison.Ordinal) ||
                token.StartsWith("decision=", StringComparison.Ordinal))
                break;
            if (token.StartsWith("slot=", StringComparison.Ordinal))
                continue;
            if (eligible || token != "author-eligible=true")
                return false;
            eligible = true;
        }
        return eligible;
    }

    private static string? StructuredField(string[] tokens, string name, int start = 1)
    {
        var prefix = name + "=";
        string? value = null;
        for (var index = start; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.StartsWith("reason=", StringComparison.Ordinal))
                break;
            if (token.Equals(name, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (value is not null || !token.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            value = token[prefix.Length..];
        }

        return value;
    }

    private static string? InvariantKind(string[] tokens)
    {
        const string kindPrefix = "kind=";
        return tokens.Length >= 2 && tokens[1].StartsWith(kindPrefix, StringComparison.Ordinal)
            ? tokens[1][kindPrefix.Length..]
            : null;
    }

    private static string? ClassifyStateLogDivergence(string[] tokens)
    {
        int? Count(string name)
        {
            var matches = tokens.Where(token => token.StartsWith(name + "=", StringComparison.Ordinal)).ToArray();
            return matches.Length == 1 && int.TryParse(matches[0].AsSpan(name.Length + 1),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var count) ? count : null;
        }
        var lost = Count("lost");
        var repeated = Count("repeated");
        return lost > 0 || repeated > 0 ? Decision : lost == 0 && repeated == 0 ? Outcome : null;
    }
}
