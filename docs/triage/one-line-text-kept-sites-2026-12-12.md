# Kept inline line-break replacements

| File | Candidate line | First rule failed | Reason |
| --- | ---: | --- | --- |
| `src/Mcg.AgentOrchestrator.App/Cli/AttentionReadGoalSelection.cs` | 270 | A1 | The display converts carriage returns to line feeds so it can indent continuation lines. |
| `src/Mcg.AgentOrchestrator.App/Cli/AttentionShowDecisionsTextView.cs` | 20 | A1 | The display converts carriage returns to line feeds so it can indent continuation lines. |
| `src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.Acceptance.cs` | 751 | A1 | The conduct event formatter replaces carriage returns with underscores in check names. |
| `src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.cs` | 1361 | A1 | The conduct token sanitizer replaces carriage returns with underscores. |
| `src/Mcg.AgentOrchestrator.App/Cli/GoalCitedDefectAdvisory.cs` | 48 | A1 | The citation parser converts carriage returns to line feeds before splitting the brief into lines. |
| `src/Mcg.AgentOrchestrator.Core/Application/RetryFeedbackDeliveryClassifier.cs` | 39 | A1 | The feedback hash uses text with carriage returns normalized to line feeds. |
| `src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs` | 1979 | A1 | The line-ending normalizer converts carriage returns to line feeds. |
| `src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs` | 1987 | A1 | The metadata title builder converts carriage returns to line feeds before choosing the first nonempty line. |
| `src/Mcg.AgentOrchestrator.Core/Domain/RetryAdmission.cs` | 344 | A1 | The retry admission normalizer converts carriage returns to line feeds. |
| `src/Mcg.AgentOrchestrator.Core/Models/RetryCorrectionObligation.cs` | 35 | A1 | The correction obligation normalizes carriage returns to line feeds before hashing feedback. |
| `src/Mcg.AgentOrchestrator.Execution/Processes/DispatchWorktreeCommitter.cs` | 385 | A1 | The dirty-state hash uses status output with carriage returns normalized to line feeds. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/ReviewFindingReceiptFailureDetailBuilder.cs` | 70 | A1 | The failure detail builder converts carriage returns to line feeds before splitting the stack trace. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/WorkerProfileDispatcher.cs` | 27 | A1 | The worker profile dispatcher replaces carriage returns with underscores in diagnostic detail tokens. |
| `src/Mcg.AgentOrchestrator.Execution/Workers/WorkerSpecificationArtifacts.cs` | 88 | A1 | The specification artifact normalizer converts carriage returns to line feeds. |
