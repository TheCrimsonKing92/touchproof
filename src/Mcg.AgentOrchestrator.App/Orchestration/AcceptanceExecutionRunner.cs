using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceExecutionRunner
{
    internal static AcceptanceRunExecutionOptions WithWorkspaceBudget(
        OrchestratorWorkspace workspace, AcceptanceRunExecutionOptions options) =>
        options with { TreeOutputStoreMaxBytes = ResolveWorkspaceBudget(workspace.OrchestratorDirectory) };

    internal static long ResolveWorkspaceBudget(string orchestratorDirectory)
    {
        var policy = ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(new DirectoryInfo(orchestratorDirectory));
        return TreeBuildOutputStoreBudget.Resolve(policy.TreeOutputStoreMaxBytes);
    }

    internal static AcceptanceRunExecutionOptions WithFocusedArtifactCustody(
        AcceptanceRunExecutionOptions options, AcceptanceAttemptArtifactCustodyContext? custody) =>
        custody is null ? options : options with { RunId = custody.AttemptId, ArtifactCustody = custody };

    internal static AcceptanceVerificationResult RunAttempt(
        IGoalAcceptanceVerifier verifier,
        string worktreePath,
        GoalId? goalId,
        IReadOnlyList<string>? changedFiles,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        CancellationToken cancellationToken,
        AcceptanceRunExecutionOptions? executionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        var executionOwner = AcceptanceExecutionOwners.CreateAttempt(
            worktreePath,
            goalId,
            stableSlotIndex,
            cancellationToken,
            executionOptions);
        return AcceptanceExecutionOwnerLifetime.Run(
            executionOwner,
            () => verifier.RunOwnedAsync(
                worktreePath,
                goalId,
                changedFiles,
                stableSlotIndex,
                stableSlotLease,
                executionOwner).GetAwaiter().GetResult()) with
        {
            AttemptId = (executionOwner as AcceptanceAttemptExecutionOwner)?.Identity.AttemptId,
            GateLanePlanPath = ((IAcceptanceRunExecutionContext)executionOwner).ResultsPrefix + AcceptanceGateLanePlan.ArtifactSuffix
        };
    }

    internal static FocusedEvidenceRunResult RunFocusedVerification(
        IGoalAcceptanceVerifier verifier,
        string worktreePath,
        GoalId? goalId,
        string request,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        bool runBaselineArm,
        CancellationToken cancellationToken,
        string integrationBranch,
        string orchestratorDirectory,
        FindingEvidenceNegativeControl? negativeControl = null, IReadOnlyList<string>? revertPaths = null, FindingEvidenceMutation? mutation = null, IReadOnlyList<string>? declaredPaths = null,
        string? projectHomeDirectory = null, Action<AcceptanceGateProgress>? progressSink = null,
        SourceRevertedEvidenceContinuation? continuation = null,
        AcceptanceFocusedRunBinding? focusedRunBinding = null,
        bool retainFocusedBaselineArtifacts = false,
        Action<FocusedEvidenceRunResult>? observeFocusedResult = null,
        bool excludeFullVerificationOnly = true)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        var options = new AcceptanceRunExecutionOptions(ProjectHomeDirectory: projectHomeDirectory,
            IntegrationBranch: integrationBranch, ProgressSink: progressSink, FocusedRunBinding: focusedRunBinding)
        {
            RetainFocusedBaselineArtifacts = retainFocusedBaselineArtifacts,
            ExcludeFullVerificationOnly = excludeFullVerificationOnly,
            TreeOutputStoreMaxBytes = ResolveWorkspaceBudget(orchestratorDirectory)
        };
        var executionOwner = AcceptanceExecutionOwners.CreateFocusedVerification(
            worktreePath,
            goalId,
            stableSlotIndex,
            cancellationToken,
            WithFocusedArtifactCustody(options, stableSlotLease?.ArtifactCustody));
        if (continuation is not null && verifier is GoalAcceptanceVerifier concrete &&
            executionOwner is IAcceptanceRunExecutionContext context)
            verifier = new GoalAcceptanceVerifier(concrete, context) { SourceRevertedContinuation = continuation };
        return AcceptanceExecutionOwnerLifetime.Run(
            executionOwner,
            () =>
            {
                var result = (negativeControl is { } mode
                    ? verifier.RunNegativeControlFocusedEvidenceOwnedAsync(worktreePath, goalId, request,
                        executionOwner, mode, stableSlotIndex, stableSlotLease, runBaselineArm, revertPaths, mutation, declaredPaths)
                    : verifier.RunFocusedEvidenceOwnedAsync(worktreePath, goalId, request, executionOwner,
                        stableSlotIndex, stableSlotLease, runBaselineArm)).GetAwaiter().GetResult();
                observeFocusedResult?.Invoke(result);
                return result;
            });
    }
}
