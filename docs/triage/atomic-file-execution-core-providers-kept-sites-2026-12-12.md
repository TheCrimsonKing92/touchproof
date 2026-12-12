# AtomicFile dispositions in Execution, Core, and Infrastructure.Providers

## Kept replacement calls

| File | Candidate line | First rule failed | Reason |
| --- | ---: | --- | --- |
| `src/Mcg.AgentOrchestrator.Execution/Persistence/ModelFunctionCatalogStore.cs` | 88 | A3 | The replacement retains the previous catalog as a backup. |
| `src/Mcg.AgentOrchestrator.Execution/Persistence/StateDatabaseOfflineConversion.cs` | 249 | A1 | The replacement publishes a converted SQLite database. |
| `src/Mcg.AgentOrchestrator.Execution/Processes/DispatchProcessHost.cs` | 1181 | A4 | Dispatch-log retention groups temp files by dispatch prefix, so migration needs compatible temp names as well as a helper that can enforce terminal-write precedence under the caller's lock, support caller-controlled retries, and open the durable stream with WriteThrough. |
| `src/Mcg.AgentOrchestrator.Execution/Processes/GrokSignInWriteBack.cs` | 135 | A1 | The staged copy contains the provider CLI's own sign-in file bytes. |
| `src/Mcg.AgentOrchestrator.Execution/Verification/NormalizedTestResultWriter.cs` | 85 | A4 | Attempt retention uses the old temp name's attempt-ID prefix to determine ownership, which a GUID-only basename would lose. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/DispatchExitArtifact.cs` | 50 | A4 | Dispatch-log retention uses the old temp name's dispatch prefix to group it with the dispatch, which a GUID-only basename would lose. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/WorkerProfiles.cs` | 734 | A3 | The replacement retains the previous worker profiles as a backup. |
| `src/Mcg.AgentOrchestrator.Infrastructure.Providers/AgentCatalogStore.cs` | 259 | A3 | The replacement retains the previous agent catalog as a backup. |

## Migrated replacement calls

| File | Original line at `49bbe12fa` | Disposition |
| --- | ---: | --- |
| `src/Mcg.AgentOrchestrator.Core/Domain/TrxCoherenceVerdictStore.cs` | 110 | `AtomicFile.WriteAllText` writes the compacted verdicts as UTF-8 without a BOM, with the platform newline after every verdict. |
| `src/Mcg.AgentOrchestrator.Execution/Persistence/ModelInventoryStore.cs` | 46 | `AtomicFile.WriteAllText` writes the inventory or declarations JSON as UTF-8 without a BOM. |
| `src/Mcg.AgentOrchestrator.Execution/Processes/GitIdleGapHistory.cs` | 81 | `AtomicFile.WriteAllText` writes the merged history JSON as UTF-8 without a BOM under the existing named mutex. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/HermesAcpAdapter.cs` | 154 | `AtomicFile.WriteAllText` writes the terminal receipt JSON as UTF-8 without a BOM, followed by the platform newline. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/RolePackageRetention.cs` | 167 | `AtomicFile.WriteAllText` writes the retention manifest JSON as UTF-8 without a BOM. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/WorkerBuildProjectScope.cs` | 64 | `AtomicFile.WriteAllText` writes the scope metadata JSON using the existing `UTF8Encoding(false)`. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/WorkerContextPackageBuilder.cs` | 272 | `AtomicFile.WriteAllBytes` writes the inventory bytes directly and accepts a concurrent publication of identical bytes. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/WorkerResultSubmission.cs` | 163 | `AtomicFile.WriteAllText` writes the submission JSON as UTF-8 without a BOM. |

All eight migrations retain the original destination and use ordinary buffered writes without an explicit flush to disk.
