using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// A member run owns an isolated partition and fresh build output, never a train identity.
internal static class MergeTrainMemberRecheckRunner
{
    internal delegate MergeTrainFocusedRecheckRunner.RunResult? Runner(MergeTrainMemberBinding member,
        string observedMainRevision, ConductorCohortFocusedSelection selection, CancellationToken token);

    internal static Runner Create(IGoalAcceptanceVerifier verifier, OrchestratorWorkspace workspace,
        GoalWorktreeCleanupHooks cleanupHooks, Func<string, string?, CancellationToken, DotnetBuildEnvironmentLease> acquireLease) =>
        (member, main, selection, token) =>
        {
            using var partition = GoalWorktrees.CreateAcceptancePartitionWorkspace(workspace.ExecutionDirectory, main,
                new(member.GoalId, member.BranchRevision, member.CandidateRevision, member.LandingPaths,
                    member.ResourceKeys, member.ChangeRiskTier, member.AutoPromotionDisposition,
                    member.MergeStatus, member.MergeReason, member.BriefVersion),
                workspace.IntegrationBranch, cleanupHooks, requireCurrentMain: false);
            var runId = "train-member-recheck-" + Guid.NewGuid().ToString("N");
            using var lease = AcquireLease((id, cancellationToken) =>
                acquireLease(id, partition.TreeRevision, cancellationToken), runId, token);
            using var build = new MergeTrainReproductionBuildScope(lease.Environment);
            var tree = MergeTrainReproductionTree.Read(partition.Path);
            if (tree != partition.TreeRevision)
                throw new MergeTrainMemberRecheckUnavailableException(new("tree-mismatch", detail: "before-run"));
            var result = AcceptanceExecutionRunner.RunFocusedVerification(verifier, partition.Path, member.GoalId,
                selection.Request, lease.Environment.BuildPermitIndex, lease, runBaselineArm: false, token,
                workspace.IntegrationBranch, workspace.OrchestratorDirectory,
                projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull,
                focusedRunBinding: new(build.Environment, runId));
            partition.AssertGoalBranchesUnchanged();
            if (MergeTrainReproductionTree.Read(partition.Path) != tree)
                throw new MergeTrainMemberRecheckUnavailableException(new("tree-mismatch", detail: "after-run"));
            var (interpreted, _) = ReadEvidence(result, selection, member, main, partition.TreeRevision, tree,
                build.Environment.ArtifactsPath);
            // The decision reads these files after this scope has disposed its build output.
            var evidenceRoot = Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts", runId);
            Directory.CreateDirectory(evidenceRoot);
            var paths = interpreted.TestResultPaths.Select((source, index) =>
            {
                var destination = Path.Combine(evidenceRoot, $"member-{index}.trx");
                File.Copy(source, destination, overwrite: false);
                return destination;
            }).ToArray();
            return new(runId, main, interpreted with { TestResultPaths = paths },
                result.Arms?.Sum(arm => arm.NotRunSelections?.Count ?? 0) ?? 0, ReadCpuMilliseconds(result.Checks));
        };

    internal static (ConductorCohortFocusedPassResult Interpreted, MergeTrainReproductionProvenance Provenance) ReadEvidence(
        FocusedEvidenceRunResult result, ConductorCohortFocusedSelection selection, MergeTrainMemberBinding member,
        string main, string expectedTree, string tree, string buildOutputRoot)
    {
        var interpreted = ConductorAcceptanceCohortFocusedAttribution.Interpret(result, selection) with { TreeRevision = tree };
        if (interpreted.Kind != ConductorCohortFocusedPassKind.Executed)
        {
            var kind = interpreted.Kind == ConductorCohortFocusedPassKind.SelectionRejected
                ? "selection-rejected" : "infrastructure-failure";
            throw new MergeTrainMemberRecheckUnavailableException(
                new("invalid-evidence", detail: $"unusable-run:{kind}:{interpreted.Detail}"));
        }

        if (result.OutcomeReason is FindingEvidenceOutcomeReason.CandidateInconclusive or FindingEvidenceOutcomeReason.ApparatusFailure)
            interpreted = interpreted with { Kind = ConductorCohortFocusedPassKind.InfrastructureFailure };
        var provenance = new MergeTrainReproductionProvenance(main, member.CandidateRevision, expectedTree, tree,
            buildOutputRoot, result.Checks.Select(check => check.ArtifactsPath ?? "").ToArray(),
            AcceptanceTrxCodeBaseReader.Read(interpreted.TestResultPaths));
        if (MergeTrainReproductionEvidenceCheck.InvalidReason(provenance, member, main) is { } invalidReason)
            throw new MergeTrainMemberRecheckUnavailableException(new("invalid-evidence", detail: invalidReason));
        return (interpreted, provenance);
    }

    internal static DotnetBuildEnvironmentLease AcquireLease(
        Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireLease, string runId, CancellationToken token)
    {
        try { return acquireLease(runId, token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            throw new MergeTrainMemberRecheckUnavailableException(
                MergeTrainMemberRecheckUnavailable.Threw(exception, "build-lease-not-acquired"));
        }
    }

    internal static long? ReadCpuMilliseconds(IReadOnlyList<AcceptanceCheckResult> checks)
    {
        if (checks.Count == 0) return null;
        long total = 0;
        foreach (var check in checks)
        {
            var cpu = GateLaneReceipt.FromSummary(check.Name, 0, TimeSpan.Zero, check.ResultSummary,
                GateLoadSample.Unavailable("not-sampled")).CpuMilliseconds;
            if (!cpu.IsAvailable || cpu.Value is not { } value || value < 0 || value >= long.MaxValue - total) return null;
            total += (long)value;
        }
        return total;
    }
}
