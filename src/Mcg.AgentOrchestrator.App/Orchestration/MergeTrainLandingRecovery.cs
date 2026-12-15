using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using PreparedLanding = Mcg.AgentOrchestrator.Infrastructure.MergeTrainLandingRecovery;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Restores goal effects only after every member's evidence mutation lease is held.
internal static class MergeTrainLandingRecovery
{
    internal static bool Recover(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IGoalLifecycleEventWriter eventWriter,
        MergeTrainAcceptanceStore store,
        string integrationBranch,
        Func<Goal, string, IDisposable?> tryAcquireEvidenceMutationLease,
        List<(ConductorLandingReceipt Receipt, string TrainId, string ReceiptId)> pending,
        Action<Goal, LandingResult> afterSuccessfulLanding,
        AcceptanceFailingTestIndex? index, Func<DateTimeOffset> utcNow, Action<ConductorLandingReceipt>? sink)
    {
        var censusPending = false;
        var goalsById = kernel.Goals.ToDictionary(goal => goal.Id);
        foreach (var recovery in store.RecoverPreparedLandings(
                     workspace.ExecutionDirectory, workspace.IntegrationBranch, LandingExecutor.IntegrationBranchName, Console.WriteLine))
        {
            if (pending.Any(item => item.TrainId == recovery.Receipt.Identity.Value && item.ReceiptId == recovery.Receipt.ReceiptId))
                continue;

            // The prepared commit is reachable on main. Keep the intent recoverable until its census rows are durable.
            if (!MergeTrainFlakeLandingPolicy.TryRecordLanded(recovery.Receipt, index, utcNow, out var exemption))
            {
                censusPending = true;
                Console.WriteLine(AcceptanceFlakeLandingPolicy.CensusRecoveryPending);
                continue;
            }

            var goals = recovery.Receipt.Identity.Members
                .Select(member => goalsById.TryGetValue(member.GoalId, out var goal) ? goal : null)
                .ToArray();
            if (goals.Any(goal => goal is null))
            {
                ReportBlockedRecovery(recovery, "A prepared landing member is missing.");
                continue;
            }

            var resolvedGoals = goals.Cast<Goal>().ToArray();
            var evidenceMutationLeases = new Stack<IDisposable>();
            try
            {
                foreach (var goal in resolvedGoals.OrderBy(goal => goal.Id.Value, StringComparer.Ordinal))
                {
                    var lease = tryAcquireEvidenceMutationLease(goal, "conductor:merge-train-recovery");
                    if (lease is null)
                    {
                        break;
                    }
                    evidenceMutationLeases.Push(lease);
                }
                if (evidenceMutationLeases.Count != resolvedGoals.Length)
                {
                    censusPending |= exemption is not null;
                    ReportBlockedRecovery(recovery, "An evidence mutation lease is unavailable.");
                    continue;
                }

                var changedFiles = recovery.Receipt.Identity.Members
                    .SelectMany(member => member.LandingPaths)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                foreach (var goal in resolvedGoals)
                {
                    AcceptanceCriterionEvidence.BindPassedMergeTrainFullGateObligations(goal, recovery.Receipt, kernel);
                }
                var evidenceDiagnostic = AcceptanceCriterionEvidence.RebindRecordAndDescribeOutstanding(
                    resolvedGoals,
                    goalId => recovery.Receipt.Identity.Members.Single(member => member.GoalId == goalId).CandidateRevision,
                    kernel,
                    $"merge-train-receipt:{recovery.Receipt.ReceiptId}", integrationBranch,
                    workspace.ExecutionDirectory);
                if (evidenceDiagnostic is not null)
                {
                    if (!ReportBlockedRecovery(recovery, evidenceDiagnostic))
                        Console.WriteLine($"MERGE_TRAIN_RECOVERY_HELD train={recovery.Receipt.Identity.Value} detail={evidenceDiagnostic}");
                    continue;
                }
                foreach (var goal in resolvedGoals)
                {
                    GoalOperationJournal.Completed(
                        workspace.ExecutionDirectory,
                        goal,
                        "conductor:land",
                        $"Recovered merge train receipt {recovery.Receipt.ReceiptId} after main advanced.");
                    eventWriter.AppendGoalLanded(
                        goal.Id,
                        $"train/{recovery.Receipt.Identity.Value}",
                        GoalWorktrees.BranchName(goal.Id), LandingAdmissionReceipt.Recovered(
                            recovery.Receipt.Identity.Members.Single(member => member.GoalId == goal.Id).CandidateRevision));
                    StateEffectProposalApplier.ApplyLandedProposals(
                        kernel,
                        goal,
                        workspace,
                        changedFiles,
                        Console.WriteLine);
                    var landingResult = new LandingResult(
                        goal.Id.Value,
                        goal.Id.Value[..8],
                        new LandingDecision.Promote(),
                        $"train/{recovery.Receipt.Identity.Value}",
                        MainAdvanced: true,
                        "Recovered exact tested merge train landing after main advanced.",
                        recovery.CommitRevision,
                        changedFiles);
                    afterSuccessfulLanding(goal, landingResult);
                }
                pending.AddRange(resolvedGoals.Select(goal => (
                    new ConductorLandingReceipt(goal.Id.Value, changedFiles, recovery.CommitRevision,
                        GateLanePlanPath: recovery.Receipt.GateLanePlanPath, PreviousMainSha: recovery.Receipt.Identity.ObservedMainRevision),
                    recovery.Receipt.Identity.Value,
                    recovery.Receipt.ReceiptId)));
            }
            finally
            {
                while (evidenceMutationLeases.TryPop(out var lease))
                {
                    lease.Dispose();
                }
            }
        }
        Flush(pending, store, sink);
        return censusPending;

        bool ReportBlockedRecovery(PreparedLanding recovery, string detail)
        {
            if (store.RecordBlockedRecovery(recovery, detail) is not { } escalation) return false;
            Console.WriteLine(escalation);
            return true;
        }
    }

    internal static void Flush(
        List<(ConductorLandingReceipt Receipt, string TrainId, string ReceiptId)> pending,
        MergeTrainAcceptanceStore? store, Action<ConductorLandingReceipt>? sink)
    {
        if (sink is null)
            return;
        foreach (var item in pending)
            sink(item.Receipt);
        foreach (var item in pending.DistinctBy(item => item.TrainId))
            store?.CompleteLandingEffects(item.TrainId, item.ReceiptId);
        pending.Clear();
    }
}
