# Infrastructure atomic write dispositions

The 23 in-scope files at `e824177d1` contained 29 counted calls. The candidate migrates 13 calls and keeps 16. Paths below are relative to `src/Mcg.AgentOrchestrator.Infrastructure/`. Migrated rows identify the original rename line. Kept rows use candidate line numbers.

## Migrated calls

All text writes use UTF-8 without a BOM. The byte writes retain their original bytes, and all migrated calls use the default flush behavior.

| Original call | Method | Publication |
| --- | --- | --- |
| `Onboarding/OwnerAnswerFile.cs:67` | `Write` | Writes the same answer document to `Path.Combine(directory, FileName)`. |
| `Workspaces/AcceptanceAttemptArtifactCustody.cs:65` | `Write` | Writes the same marker JSON to `MarkerPath(artifactsPath)`. |
| `Workspaces/AcceptanceClassDurationHistoryStore.cs:110` | `RecordAttempt` | Writes the same history JSON to the resolved store path under the mutex. |
| `Workspaces/AcceptanceHermeticGitConfiguration.cs:63` | `EnsureConfigFile` | Writes `expected` to `destination`, clearing `ReadOnly` once the bytes have been staged and restoring it after publication. |
| `Workspaces/AcceptanceLaneCarryShadow.cs:174` | `Complete` | Writes strict UTF-8 bytes for the same shadow record to `path`, with `CheckBudget(WritePhase, start)` before publication. |
| `Workspaces/AcceptanceLaneCarryShadow.cs:186` | `Complete`, budget-exceeded path | Writes the same budget-exceeded record to the same `path`. |
| `Workspaces/AcceptanceMtpFilterResponseFile.cs:68` | `Apply` | Writes the same response-file bytes to `spill.ResponseFilePath` and accepts a same-content concurrent winner after staging. |
| `Workspaces/AcceptanceSelectedExecutionSessionSuspension.cs:60` | `Write` | Writes `content` to `MarkerPath(home, stateDirectory)`. |
| `Workspaces/AcceptanceTestReuseShadow.cs:189` | `Complete` | Writes the same shadow record to the attempt's JSON path. |
| `Workspaces/FocusedEvidenceDeclarationFactStore.cs:162` | `Write` | Writes the same serialized envelope to `destination`. |
| `Workspaces/MultiRepositoryAcceptanceReceiptStore.cs:35` | `Write` | Writes the same receipt JSON to `ReceiptPath(receipt.GoalId)`. |
| `Workspaces/RemoteExecutorOccupancy.cs:61` | `Claim` | Writes the same marker JSON to `Path.Combine(folder, MarkerName(attempt, slotIndex))`. |
| `Workspaces/RemoteExecutorSlotArbiter.cs:44` | `WriteDemand` | Writes the same serialized demand to the attempt's `.demand` file. |

The A4 search covered readers and cleanup paths under `src/`. The custody reader opens the exact marker name, and artifact-slot reclaim and restore use directory emptiness, which treats both temporary names identically. The response file is passed by its exact path, and results-directory readers select committed artifact names or patterns such as `*.trx` and `trx-stream-*.bin`. The results-directory consumers have no leading-dot exclusion that distinguishes the old response-file temp name. The occupancy and demand readers select `*.json` and `*.demand`, respectively.

## Kept calls

| Candidate call | Method | First failed rule | Reason |
| --- | --- | --- | --- |
| `Workspaces/AcceptanceAttemptArtifactCustody.cs:140` | `RetainRetryDiagnostic` | A1 | The `sourceExists` branch stages an existing diagnostic file by copying it. |
| `Workspaces/AcceptanceAttemptResultRecord.cs:26` | `Write` | A4 | `EvidenceRetentionDecision.OwnsLegacyPath` uses the attempt ID at the start of the file name to infer ownership, and the new temp name would lose that prefix. |
| `Workspaces/AcceptanceGateOutcomeLedger.cs:179` | `WritePending` | A4 | `OrchestratorArtifactRegistry.FindUnregistered` recognizes staging files with the `cost-goal-outcome-gates.pending-` prefix and would report a GUID-only temporary file as unregistered. |
| `Workspaces/AcceptanceLaneResultsDirectory.cs:41` | `CompleteInvocation` | A1 | The timing sidecar comes from the test-host invocation. |
| `Workspaces/AcceptanceLaneResultsDirectory.cs:43` | `CompleteInvocation` | A1 | The invocation TRX comes from the test-host process. |
| `Workspaces/AcceptanceTestRunPreparation.cs:15` | `Prepare`, move used by `PublishOwnership` | A2 | The staging path is passed to the injected publication operation under a caller-owned retry policy, which would require `AtomicFile` to support a caller-supplied move and retry policy. |
| `Workspaces/GateHeartbeatArtifacts.cs:352` | `Write` | A4 | For attempt-prefixed heartbeat targets, `EvidenceRetentionDecision.OwnsLegacyPath` can attribute the old temporary name to an attempt and would lose that attribution with a GUID-only name. |
| `Workspaces/GoalAcceptanceVerifier.TestTelemetry.cs:87` | `CopyCompletedTestReceiptsToAttemptFolder` | A1 | The staged copy contains the completed TRX from the test host. |
| `Workspaces/MainBaselineDiscoveryCache.cs:132` | `TryWrite` | A2 | The temporary file is deliberately stamped with the cache clock for eviction ordering, which would require a supported pre-publication metadata operation. |
| `Workspaces/RemoteLaneRedEvidence.cs:34` | `Retain` | A1 | The staged copy contains a TRX fetched from the remote executor. |
| `Workspaces/SourceReaderFileFactsStore.cs:155` | `Publish`, staged records | A2 | Record files are staged before acquiring the publication lease and held across the budget check, which requires a staged multi-file publishing capability. |
| `Workspaces/SourceReaderFileFactsStore.cs:156` | `Publish`, publication index | A2 | The index is staged before acquiring the lease and published after the record files, which requires a staged multi-file publishing capability. |
| `Workspaces/SshRemoteLaneHandle.cs:218` | `SshRemoteLaneHandle`, result fetch loop | A1 | The source file is a test result downloaded from the executor with SCP. |
| `Workspaces/SshRemoteLaneHandle.cs:248` | `SshRemoteLaneHandle`, diagnostic fetch loop | A1 | The source file is a diagnostic downloaded from the executor with SCP. |
| `Workspaces/TreeBuildOutputStore.cs:359` | `InstallFiles`, replacement | A1 | The staged inputs include files copied from a stored build output, so the call can publish bytes produced by another process. |
| `Workspaces/TreeBuildOutputStore.cs:377` | `InstallFiles`, rollback | A1 | Rollback restores the previous destination's bytes saved in the backup. |
