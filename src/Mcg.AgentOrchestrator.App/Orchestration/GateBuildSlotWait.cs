using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>
/// Holds a Verified gate in awaiting-build-slot with one queue ticket and no acceptance attempt
/// (src/Mcg.AgentOrchestrator.App/Orchestration/GateBuildSlotWait.cs:22-49).
/// The launch path checks the wait before creating an attempt, including when reserving a regate successor
/// (src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs:923-946,1430-1466).
/// Capacity or the five-minute bound hands the same ticket to lease acquisition and its existing busy fault
/// (src/Mcg.AgentOrchestrator.App/Orchestration/GateBuildSlotWait.cs:33-60 and
/// src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs:1992-2032).
/// </summary>
internal sealed class GateBuildSlotWait(
    DotnetBuildStorageRoot storageRoot,
    TimeProvider timeProvider,
    ConductEventLogWriter? events,
    TimeSpan? maxWait = null,
    string? stateDirectory = null)
{
    internal const string StateName = "awaiting-build-slot";
    internal const string EventKind = "gate-build-slot-wait";
    internal static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(5);

    private readonly object _sync = new();
    private readonly Dictionary<GoalId, Episode> _episodes = new();
    private readonly BuildPermitWaitQueue _queue = new(storageRoot, timeProvider);
    private readonly TimeSpan _maxWait = maxWait ?? DefaultMaxWait;

    internal static string TicketKey(GoalId goalId) => $"gate:goal-{goalId.Value}";

    internal bool ShouldWait(GoalId goalId)
    {
        lock (_sync)
        {
            var snapshot = ObserveCapacity(goalId);
            if (!snapshot.Readable || snapshot.UnheldPermits > snapshot.WaitingTickets)
            {
                EndEpisode(goalId, snapshot.Readable ? "slot-free" : "snapshot-unreadable");
                return false;
            }

            if (!_episodes.TryGetValue(goalId, out var episode))
            {
                episode = new Episode(timeProvider.GetTimestamp(), Guid.NewGuid());
                _episodes.Add(goalId, episode);
                Emit(goalId, episode, "enter", "slots-unavailable");
            }

            if (timeProvider.GetElapsedTime(episode.StartedAt) < _maxWait)
                return true;

            if (!episode.Expired)
            {
                Emit(goalId, episode, "exit", "wait-bound");
                _episodes[goalId] = episode with { Expired = true };
            }

            return false;
        }
    }

    internal void ReconcileEligibility()
    {
        if (stateDirectory is null)
            return;

        lock (_sync)
        {
            if (_episodes.Count == 0)
                return;

            IReadOnlyDictionary<string, string> statuses;
            try
            {
                var state = SqliteOrchestratorStateRepository.OpenReadOnly(Path.Combine(stateDirectory, "state.db"));
                statuses = state.ListConductLoopGoalStatusesByIdAsync(_episodes.Keys.Select(id => id.Value).ToArray())
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // Retain the last known eligibility while the state store is unavailable.
                return;
            }

            foreach (var (goalId, episode) in _episodes.ToArray())
            {
                statuses.TryGetValue(goalId.Value, out var status);
                // An expired wait has handed its ticket to the launch path. Verifying confirms
                // that handoff; the lease waiter removes the ticket after acquisition.
                if (status != nameof(GoalStatus.Verified) &&
                    !(status == nameof(GoalStatus.Verifying) && episode.Expired))
                    ReleaseUnderLock(goalId);
            }
        }
    }

    internal void Release(GoalId goalId)
    {
        lock (_sync)
            ReleaseUnderLock(goalId);
    }

    internal static void ReleaseUnusedTicket(DotnetBuildStorageRoot storageRoot, TimeProvider timeProvider, GoalId goalId)
    {
        var queue = new BuildPermitWaitQueue(storageRoot, timeProvider);
        var claimant = Claimant(goalId);
        if (File.Exists(queue.TicketPath(claimant.Key)))
            TryRemoveTicket(queue, claimant);
    }

    private WorkerBuildCapacitySnapshot ObserveCapacity(GoalId goalId)
    {
        var claimant = Claimant(goalId);
        try
        {
            // Register first so the advisory snapshot sees the same queue position as the lease waiter.
            _queue.Register(claimant);
            return WorkerBuildCapacityGate.ReadHostSnapshot(
                storageRoot, timeProvider, WorkerBuildCapacityGate.IsExecutionLockHeld, claimant.Key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WorkerBuildCapacitySnapshot.Unreadable;
        }
    }

    private void ReleaseUnderLock(GoalId goalId)
    {
        if (_episodes.ContainsKey(goalId) && TryRemoveTicket(_queue, Claimant(goalId)))
            EndEpisode(goalId, "ineligible");
    }

    private static bool TryRemoveTicket(BuildPermitWaitQueue queue, BuildPermitClaimant claimant)
    {
        try
        {
            queue.Remove(claimant);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The queue will expire the unrefreshed ticket if removal remains unavailable.
            return false;
        }
    }

    private void EndEpisode(GoalId goalId, string reason)
    {
        if (_episodes.Remove(goalId, out var episode) && !episode.Expired)
            Emit(goalId, episode, "exit", reason);
    }

    private void Emit(GoalId goalId, Episode episode, string transition, string reason) =>
        events?.AppendRequired(EventKind, goalId.Value,
            $"state={StateName} transition={transition} reason={reason}", timeProvider.GetUtcNow(),
            $"{EventKind}:{goalId.Value}:{episode.Id:N}:{transition}");

    private static BuildPermitClaimant Claimant(GoalId goalId) =>
        new(TicketKey(goalId), BuildPermitClaimantKind.Gate, Environment.ProcessId, OwnerBound: false);

    private sealed record Episode(long StartedAt, Guid Id, bool Expired = false);
}

internal sealed class GateAwaitingBuildSlotException(string goalDirectory)
    : AcceptanceArtifactWriterLeaseBusyException(goalDirectory, observedAttemptId: null, message: GateBuildSlotWait.StateName);
