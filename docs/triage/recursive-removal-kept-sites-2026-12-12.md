# Recursive directory removal dispositions

The baseline at `78a2330af` had 37 in-scope rows for 38 calls across 28 files. A row for `RolePackageRetention.cs` counted two identical calls. The candidate baseline has 10 rows, including the eight excluded rows.

## Kept calls

Locations refer to the candidate.

| File and line | Rule | Reason |
| --- | --- | --- |
| `src/Mcg.AgentOrchestrator.App/Orchestration/StorageRetentionMaintenance.ReclaimAttempts.cs:334` | A3 | `StorageRetentionRetainedBytesByReasonTests.ReportsOnlyRemainingBytesAfterPartialDirectoryDelete` holds a file open and asserts that its unlocked sibling is deleted, which requires the framework traversal to continue after a locked entry. |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TerminalBuildRootRetention.cs:73` | A3 | `TerminalBuildRootRetentionTests.FailedRemovalIsRetriedBeforeNewRootsAndConsumesBudget` uses a read-only file to force `RemovalFailed`, which the helper would clear on its first attempt. |

## Migrated calls

Locations refer to `78a2330af`.

| File and line | Retry policy |
| --- | --- |
| `src/Mcg.AgentOrchestrator.App/Cli/ProjectCliCommand.cs:344` | Default |
| `src/Mcg.AgentOrchestrator.App/Cli/ProjectCliCommand.cs:436` | Default |
| `src/Mcg.AgentOrchestrator.App/Cli/ProjectCliCommand.cs:444` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/DefaultStateMover.cs:270` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/DefaultStateMover.cs:338` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/ExecutorToolsMainSource.cs:61` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/ExecutorToolsMainSource.cs:73` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/LandingAppBuildStore.cs:70` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/LandingAppBuildStore.cs:72` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/LandingAppBuildStore.cs:96` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainReproductionBuildScope.cs:17` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/PanelJudgeInvocation.cs:33` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/PostLandingCanaryFixture.cs:74` | Attempts 1. The existing loop owns all six attempts and their backoff. |
| `src/Mcg.AgentOrchestrator.App/Orchestration/StorageRetentionMaintenance.cs:3087` | Attempts 1. The first deletion failure feeds the existing `DeferredLocked` decision. |
| `src/Mcg.AgentOrchestrator.App/Orchestration/SubscriptionCliCompleter.cs:146` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/WholeDirectoryRemoval.cs:23` | Default |
| `src/Mcg.AgentOrchestrator.App/Orchestration/WorkerBuildNuGetPrefetch.cs:251` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Persistence/StoreInspectionSnapshot.cs:183` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Processes/OwnedRunRootReaper.cs:238` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Processes/WorktreeTreeDigest.cs:132` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Workers/ProviderHoldAvailabilityProbe.cs:84` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Workers/RolePackageRetention.cs:42` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Workers/RolePackageRetention.cs:64` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Workers/RolePackageRetention.cs:90` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Workers/RolePackageRetention.cs:98` | Default |
| `src/Mcg.AgentOrchestrator.Execution/Workers/RolePackageRetention.cs:123` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DisposableTrialRoot.Teardown.cs:124` | Attempts 1. The existing loop owns all three attempts and their diagnostics. |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DisposableTrialRoot.cs:464` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBaseBuildCache.cs:424` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.FocusedEvidenceExecution.cs:751` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalRepositoryWorktreeProvisioner.cs:130` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Cleanup.cs:676` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/ImpactReplayChangedTestSupportSelection.cs:92` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteBuildCandidateCommit.cs:42` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneHandle.cs:283` | Default |
| `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/UnstoredGoalBuildRootRetention.cs:189` | Default |
