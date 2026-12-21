using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Attempt coordinators that launch a child carry the workspace's state identity into its metadata.
internal static class OwnedChildAttemptCoordinatorFactory
{
    internal static ConductorParallelAcceptanceAttemptCoordinator CreateInline(string purpose, string integrationBranch) =>
        new(Path.Combine(OrchestratorTempRoot.GetPurposeDirectory(purpose), Guid.NewGuid().ToString("N")),
            integrationBranch, runInline: true, acquireStableSlotLease: (_, _) => null);

    internal static ConductorGroupedGateAttemptCoordinator CreateGroupedGate(
        OrchestratorWorkspace workspace, DotnetBuildStorageRoot? buildStorageRoot) =>
        new(
            Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts"),
            eventSink: line => new ConductEventLogWriter(workspace.ConductEventsLogPath)
                .Append("acceptance-cohort", null, line),
            buildStorageRoot: buildStorageRoot,
            stateDirectory: workspace.OrchestratorDirectory,
            projectName: OwnedChildWorkspaceResolver.RecordedProjectName(workspace),
            hostBootTime: LegacyAcceptanceHolderSettlement.CurrentHostBootTime);

    internal static ConductorParallelAcceptanceAttemptCoordinator CreateGate(
        OrchestratorWorkspace workspace, DotnetBuildStorageRoot? buildStorageRoot,
        ConductorParallelAcceptanceTryRunPreSlot tryRunPreSlot, bool runInline) =>
        new(
            Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
            workspace.IntegrationBranch, workspace.ExecutionDirectory,
            tryRunPreSlot: tryRunPreSlot,
            runInline: runInline,
            conductEventLogWriter: new ConductEventLogWriter(workspace.ConductEventsLogPath),
            buildStorageRoot: buildStorageRoot,
            stateDirectory: workspace.OrchestratorDirectory,
            projectName: OwnedChildWorkspaceResolver.RecordedProjectName(workspace),
            hostBootTime: LegacyAcceptanceHolderSettlement.CurrentHostBootTime);

    internal static ConductorParallelAcceptanceAttemptCoordinator CreateFocusedEvidence(
        OrchestratorWorkspace workspace, DotnetBuildStorageRoot? buildStorageRoot) =>
        new(
            Path.Combine(workspace.OrchestratorDirectory, "pre-review-evidence-attempts"),
            workspace.IntegrationBranch, workspace.ExecutionDirectory,
            conductEventLogWriter: new ConductEventLogWriter(workspace.ConductEventsLogPath),
            buildStorageRoot: buildStorageRoot,
            stateDirectory: workspace.OrchestratorDirectory,
            projectName: OwnedChildWorkspaceResolver.RecordedProjectName(workspace),
            hostBootTime: LegacyAcceptanceHolderSettlement.CurrentHostBootTime,
            readPreReviewEvidenceCapacity: PreReviewEvidenceLaunchCapacity.CreateHostReader(buildStorageRoot));

    internal static SoloRepairCheckAttemptCoordinator CreateSoloRepairCheck(
        OrchestratorWorkspace workspace, DotnetBuildStorageRoot? buildStorageRoot) =>
        new(workspace, buildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot());

    internal static (PreTesterTestImpactPlanAttemptCoordinator? PreTester, PreReviewPlanningAttemptCoordinator? PreReview)
        CreateTestImpactPlanning(OrchestratorWorkspace workspace, bool runInCurrentProcess) =>
        runInCurrentProcess ? (null, null) : (CreatePreTesterTestImpactPlan(workspace), CreatePreReviewPlanning(workspace));

    private static PreTesterTestImpactPlanAttemptCoordinator CreatePreTesterTestImpactPlan(OrchestratorWorkspace workspace) =>
        new(Path.Combine(workspace.OrchestratorDirectory, "pre-tester-test-impact-plan-attempts"), workspace.ExecutionDirectory);

    internal static UnchangedCandidatePlanningAttemptCoordinator CreateUnchangedCandidatePlanning(OrchestratorWorkspace workspace) =>
        new(Path.Combine(workspace.OrchestratorDirectory, "unchanged-candidate-planning-attempts"),
            workspace.ExecutionDirectory, workspace.IntegrationBranch);

    private static PreReviewPlanningAttemptCoordinator CreatePreReviewPlanning(OrchestratorWorkspace workspace) =>
        new(Path.Combine(workspace.OrchestratorDirectory, "pre-review-planning-attempts"),
            workspace.ExecutionDirectory, workspace.IntegrationBranch);
}
