using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorStewardCaseG(
    Func<GoalId, bool>? hasLiveAcceptanceAttempt,
    Func<GoalId, bool>? inUnreconciledGroupedGate,
    Func<Goal, bool>? hasLandingEvidence,
    Func<Goal, string?>? head,
    Func<GoalId, bool>? queuedBehindOtherOccupants = null,
    Action? beginTick = null,
    Func<GoalId, ConductorParallelAcceptanceAttempt?>? latestSoloAttempt = null)
{
    internal static readonly TimeSpan QuietThreshold = TimeSpan.FromMinutes(30);
    internal const string Actor = "conductor";
    internal const string Channel = "conductor-case-g";
    internal const string ConductorPrecedentPrefix = "steward-case=G conductor head=";
    internal const string StewardPrecedentPrefix = "steward-case=G trigger=";

    internal void BeginTick() => beginTick?.Invoke();

    internal static bool? IsQueuedBehindOtherOccupants(GoalId goal,
        ConductorBatchLoop.LiveAcceptanceCensus census, int acceptanceWidth)
    {
        var occupants = census.OccupiedCount - census.Entries.Count(entry =>
            entry.GoalIds.Contains(goal.Value, StringComparer.OrdinalIgnoreCase));
        // The known occupants can prove a hold even when the process probe is unavailable.
        if (occupants > 0 && occupants >= acceptanceWidth) return true;
        return census.CaptureFailure is null ? false : null;
    }

    internal static bool IsStranded(Goal goal, TaskSpec task, DateTimeOffset now) =>
        goal.Status == GoalStatus.Verifying &&
        goal.Tasks.All(item => item.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled) &&
        LastCompleted(goal)?.Id == task.Id &&
        goal.Timeline.Count > 0 &&
        IsQuiet(goal.Timeline.Max(item => item.OccurredAt), now);

    private static bool IsQuiet(DateTimeOffset quietSince, DateTimeOffset now) =>
        now - quietSince >= QuietThreshold;

    private static (DateTimeOffset At, string Source) QuietSince(Goal goal, ConductorParallelAcceptanceAttempt? attempt)
    {
        var timelineAt = goal.Timeline.Max(item => item.OccurredAt);
        return attempt?.CompletedAt is { } endedAt && endedAt > timelineAt
            ? (endedAt, "attempt-end") : (timelineAt, "timeline");
    }

    internal IReadOnlyList<ConductorStewardTrigger> Detect(Goal goal, DateTimeOffset now,
        Func<Goal, bool?>? acceptanceHold = null)
    {
        var task = LastCompleted(goal);
        if (task is null || !IsStranded(goal, task, now)) return [];
        string? sha;
        DateTimeOffset quietSince;
        string quietSinceSource;
        try
        {
            var attempt = latestSoloAttempt?.Invoke(goal.Id);
            (quietSince, quietSinceSource) = QuietSince(goal, attempt);
            if (!IsQuiet(quietSince, now) || GateSkipReason(goal, acceptanceHold, attempt) is not null) return [];
            sha = head?.Invoke(goal);
        }
        catch { return []; }
        if (string.IsNullOrWhiteSpace(sha)) return [];

        var counts = string.Join(", ", Enum.GetValues<WorkTaskStatus>()
            .Select(status => $"{status}={goal.Tasks.Count(item => item.Status == status)}"));
        var evidence = FormattableString.Invariant(
            $"Goal {goal.Id.Value}: quiet-since={quietSince:O}; quiet-since-source={quietSinceSource}; minutes quiet={Math.Floor((now - quietSince).TotalMinutes)}; threshold={QuietThreshold.TotalMinutes} minutes; tasks [{counts}]; no live acceptance attempt; no unreconciled grouped gate; no landing evidence.");
        var output = task.LastVerification?.AuthoritativeStandardOutput ??
            task.LastVerification?.StandardOutput ?? string.Empty;
        var start = output.LastIndexOf("WORKER_RESULT:", StringComparison.Ordinal);
        var end = start < 0 ? -1 : output.IndexOf("END_WORKER_RESULT", start, StringComparison.Ordinal);
        var workerResult = start < 0 ? output : end < 0 ? output[start..] :
            output[start..(end + "END_WORKER_RESULT".Length)];
        return [new ConductorStewardTrigger(goal.Id.Value, task.Id.Value, sha,
            ConductorStewardTriggerKind.VerifyingWithoutLiveGate, quietSince, evidence, workerResult,
            [$"quiet-since={quietSince.ToString("O", CultureInfo.InvariantCulture)}", $"branch-head={sha}", "steward-case=G"],
            goal.RefinedSpec?.AcceptanceCriteria.ToArray() ?? [])];
    }

    internal string? Recheck(Goal goal, TaskSpec task, ConductorStewardTrigger detection,
        DateTimeOffset now, Func<Goal, bool?>? acceptanceHold)
    {
        if (goal.IsTerminal) return "goal-terminal";
        if (!IsStranded(goal, task, now)) return "not-stranded";
        var attempt = latestSoloAttempt?.Invoke(goal.Id);
        var (quietSince, _) = QuietSince(goal, attempt);
        if (!IsQuiet(quietSince, now) || quietSince != detection.OccurredAt)
            return "not-stranded";

        BeginTick(); // Grouped attempts may have changed since detection.
        return GateSkipReason(goal, acceptanceHold, attempt) ??
            (string.Equals(head?.Invoke(goal), detection.CandidateSha, StringComparison.OrdinalIgnoreCase)
                ? null : "head-changed");
    }

    internal string? GateSkipReason(Goal goal, Func<Goal, bool?>? acceptanceHold,
        ConductorParallelAcceptanceAttempt? attempt)
    {
        if (hasLiveAcceptanceAttempt is null || inUnreconciledGroupedGate is null || hasLandingEvidence is null)
            return "gate-state-unavailable";
        var hasLiveGate = hasLiveAcceptanceAttempt(goal.Id);
        if (attempt is { Kind: ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind } &&
            ConductorParallelAcceptanceAttemptCoordinator.HasUnreconciledTerminalArtifact(attempt))
            return "unreconciled-solo-gate";
        if (hasLiveGate || inUnreconciledGroupedGate(goal.Id)) return "live-gate";
        if (hasLandingEvidence(goal)) return "landing-evidence";
        var queued = acceptanceHold is null ? queuedBehindOtherOccupants?.Invoke(goal.Id) ?? false : acceptanceHold(goal);
        return queued switch { true => "queued-gate", null => "live-census-unavailable", _ => null };
    }

    internal string? HoldReleaseReason(Goal goal, GoalHoldState hold)
    {
        if (goal.Status == GoalStatus.Parked) return "park-goal";
        if (goal.IsTerminal) return "goal-terminal";
        if (hasLandingEvidence?.Invoke(goal) == true) return "landing-evidence";
        var currentHead = head?.Invoke(goal);
        return !string.IsNullOrWhiteSpace(currentHead) &&
            !hold.Blocker.StartsWith($"branch-head={currentHead} ", StringComparison.OrdinalIgnoreCase)
                ? "new-candidate-head" : null;
    }

    internal static bool IsConductorRegate(OperatorIntentRecord intent) =>
        intent is { Actor: Actor, ActorKind: OperatorActorKind.Agent, Channel: Channel,
            Verb: OperatorIntentVerbs.Adjudicate, AuthenticationAssurance: OperatorIntentAdjudication.StewardAssurance };

    internal static string ComposeNote(ConductorStewardTrigger trigger, string workerResult) =>
        ConductorStewardCaseDAdmission.ComposeText(trigger.Evidence, workerResult);

    internal static bool Admits(Goal goal, TaskSpec task, AdjudicateOperatorIntentPayload payload,
        DateTimeOffset now)
    {
        var cases = (payload.EvidenceReferences ?? [])
            .Where(reference => reference?.StartsWith("steward-case=", StringComparison.Ordinal) == true).ToArray();
        return string.Equals(payload.Shape?.Trim(), "reopen-regate", StringComparison.OrdinalIgnoreCase) &&
            cases.Length == 1 && cases[0] == "steward-case=G" &&
            (payload.Precedent?.StartsWith(StewardPrecedentPrefix, StringComparison.Ordinal) == true ||
             payload.Precedent?.StartsWith(ConductorPrecedentPrefix, StringComparison.Ordinal) == true) &&
            IsStranded(goal, task, now);
    }

    private static TaskSpec? LastCompleted(Goal goal) => goal.Tasks
        .Select((task, index) => (Task: task, Index: index))
        .Where(item => item.Task.Status == WorkTaskStatus.Completed)
        .OrderBy(item => item.Task.LastVerification?.CompletedAt ?? DateTimeOffset.MinValue)
        .ThenBy(item => item.Index)
        .LastOrDefault().Task;
}

internal sealed record LiveAcceptanceOccupant(string Label, IReadOnlyList<string> GoalIds);

internal static class LiveAcceptanceOccupantListing
{
    internal static (IReadOnlySet<string> All, IReadOnlySet<string> Excluded) LandingExclusions(
        ConductorDriver driver, int tick, Action<string> emit,
        ConductorAcceptanceCapacitySnapshot registered, ConductorAcceptanceCapacitySnapshot active)
    {
        var allMembers = driver.GetActiveCohortGateMemberGoalIds((memberGoalIds, detail) =>
        {
            var memberIds = memberGoalIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            emit(
                $"ACCEPTANCE_COHORT_INFLIGHT tick={tick} goal={memberIds[0][..8]} " +
                $"members={string.Join(',', memberIds.Select(id => id[..8]))} {detail}");
        });
        if (registered.ActiveRootCount == active.ActiveRootCount) return (allMembers, allMembers);

        // A separate live root sharing any member keeps its exclusion.
        var completed = registered.ActiveRoots.Except(active.ActiveRoots)
            .SelectMany(root => root.MemberGoalIds).ToHashSet(StringComparer.Ordinal);
        completed.ExceptWith(active.ActiveRoots.SelectMany(root => root.MemberGoalIds));
        return (allMembers, allMembers.Except(completed).ToHashSet(StringComparer.Ordinal));
    }

    internal static ConductorAcceptanceCapacitySnapshot WithoutPassedTrainRoots(
        ConductorAcceptanceCapacitySnapshot capacity, IReadOnlyList<MergeTrainReceipt> currentPasses,
        IReadOnlyDictionary<string, HashSet<string>>? ejectedByAttempt = null)
    {
        if (capacity.ActiveRoots.Count == 0 || currentPasses.Count == 0) return capacity;

        // The gate can publish its verdict before the grouped owner settles its registration.
        // A later run of the same train still owns a slot.
        return new(capacity.ActiveRoots.Where(root => !currentPasses.Any(receipt =>
            root.StartedAt != default && root.StartedAt <= receipt.CompletedAt &&
            ((root.Key == ConductorDriver.TrainGateRunIdentity(receipt.Identity.Members.Select(member => member.GoalId.Value)) &&
              root.MemberGoalIds.SetEquals(receipt.Identity.Members.Select(member => member.GoalId.Value))) ||
             IsEjectedOuterTrain(root, receipt, ejectedByAttempt)))).ToArray());
    }

    // Registration retains the original roster after ejection. Exact matching alone therefore
    // excludes the survivors before their passed receipt reaches the landing pass.
    private static bool IsEjectedOuterTrain(ConductorAcceptanceCapacityRoot root, MergeTrainReceipt receipt,
        IReadOnlyDictionary<string, HashSet<string>>? ejectedByAttempt)
    {
        var attempt = receipt.Recheck?.TrainAttemptId ?? receipt.GateAttemptId;
        if (attempt is null || ejectedByAttempt is null ||
            !ejectedByAttempt.TryGetValue(attempt, out var ejected) || ejected.Count == 0 ||
            root.Key != ConductorDriver.TrainGateRunIdentity(root.MemberGoalIds)) return false;

        var survivors = receipt.Identity.Members.Select(member => member.GoalId.Value);
        return root.MemberGoalIds.IsProperSupersetOf(survivors) &&
            root.MemberGoalIds.Except(survivors, StringComparer.Ordinal).All(ejected.Contains);
    }

    internal static IReadOnlyList<LiveAcceptanceOccupant> ListLiveAcceptanceOccupants(
        IReadOnlyList<ConductorParallelAcceptanceAttempt> activeAttempts,
        IReadOnlySet<string> activeAttemptIds,
        ConductorAcceptanceCapacitySnapshot activeCohorts,
        IReadOnlyList<GateLoadContextProbe.LiveGateOccupant> liveGates,
        string? mainVerificationRunId = null)
    {
        var occupants = new Dictionary<string, LiveAcceptanceOccupant>(StringComparer.OrdinalIgnoreCase);
        var claimedProcessIds = new HashSet<int>();
        var claimedGoalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimedRunIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attemptId in activeAttemptIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(attemptId)) claimedRunIds.Add(attemptId.Trim());
            var attempt = activeAttempts.FirstOrDefault(candidate =>
                string.Equals(candidate.AttemptId, attemptId, StringComparison.Ordinal));
            if (attempt is null)
            {
                occupants.TryAdd($"attempt:{attemptId}", new($"attempt:{ConductorBatchLoop.ShortIdentity(attemptId)}", []));
                continue;
            }

            var key = attempt.OwnerProcessId > 0
                ? $"pid:{attempt.OwnerProcessId}"
                : $"attempt:{attempt.AttemptId}";
            AddAttributedOccupant(key, $"goal:{ConductorBatchLoop.ShortIdentity(attempt.GoalId)}", [attempt.GoalId]);
            if (attempt.OwnerProcessId > 0)
            {
                claimedProcessIds.Add(attempt.OwnerProcessId);
            }
            claimedGoalIds.Add(attempt.GoalId);
        }

        foreach (var root in activeCohorts.ActiveRoots.OrderBy(root => root.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(root.Key)) claimedRunIds.Add(root.Key.Trim());
            var memberIds = root.MemberGoalIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            AddAttributedOccupant(
                $"cohort:{root.Key}",
                memberIds.Length == 0 ? $"root:{ConductorBatchLoop.ShortIdentity(root.Key)}" : $"goal:{ConductorBatchLoop.ShortIdentity(memberIds[0])}",
                memberIds);
            claimedGoalIds.UnionWith(memberIds);
        }

        if (mainVerificationRunId is not null)
        {
            claimedRunIds.Add(mainVerificationRunId);
            occupants.Add(mainVerificationRunId, new("main-full-verification", []));
        }

        foreach (var gate in liveGates.OrderBy(gate => gate.Identity, StringComparer.OrdinalIgnoreCase))
        {
            if (!gate.CountsForOwnProjectAcceptance)
            {
                continue;
            }

            if ((gate.ProcessId is > 0 && claimedProcessIds.Contains(gate.ProcessId.Value)) ||
                (!string.IsNullOrWhiteSpace(gate.GoalId) && claimedGoalIds.Contains(gate.GoalId)) ||
                (!string.IsNullOrWhiteSpace(gate.RunId) && claimedRunIds.Contains(gate.RunId.Trim())))
            {
                continue;
            }

            var label = !string.IsNullOrWhiteSpace(gate.GoalId)
                ? $"goal:{ConductorBatchLoop.ShortIdentity(gate.GoalId)}"
                : gate.ProcessId is > 0 ? $"pid:{gate.ProcessId.Value}" : $"slot:{gate.SlotIndex}";
            occupants.TryAdd(LiveAcceptanceOccupantKey.For(gate),
                new(label, string.IsNullOrWhiteSpace(gate.GoalId) ? [] : [gate.GoalId]));
        }

        return occupants.Values.OrderBy(value => value.Label, StringComparer.OrdinalIgnoreCase).ToArray();

        void AddAttributedOccupant(string key, string label, IReadOnlyList<string> goalIds)
        {
            if (occupants.TryGetValue(key, out var existing))
                occupants[key] = existing with { GoalIds = existing.GoalIds.Union(goalIds, StringComparer.OrdinalIgnoreCase).ToArray() };
            else
                occupants.Add(key, new(label, goalIds));
        }
    }

    internal static ConductorBatchLoop.LiveAcceptanceCensus CaptureStewardAcceptanceOccupants(
        Func<IReadOnlyList<ConductorParallelAcceptanceAttempt>> captureAttempts,
        Func<ConductorAcceptanceCapacitySnapshot> captureCohorts,
        Func<string?>? captureMainRunId = null,
        Func<IReadOnlyList<GateLoadContextProbe.LiveGateOccupant>>? probe = null)
    {
        try
        {
            var attempts = captureAttempts();
            var ids = attempts.Select(attempt => attempt.AttemptId).ToHashSet(StringComparer.Ordinal);
            var cohorts = captureCohorts();
            var mainRunId = captureMainRunId?.Invoke();
            try
            {
                var liveGates = (probe ?? GateLoadContextProbe.CaptureLiveGateOccupants)();
                return ConductorBatchLoop.BuildLiveAcceptanceCensus(attempts, ids, cohorts, liveGates, mainRunId);
            }
            catch (Exception ex) when (ex is GateLoadContextProbe.LoadProbeUnavailableException or IOException or UnauthorizedAccessException)
            {
                return ConductorBatchLoop.BuildLiveAcceptanceCensus(attempts, ids, cohorts, [], mainRunId) with { CaptureFailure = ex };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new ConductorBatchLoop.LiveAcceptanceCensus([], ex);
        }
    }
}
