# Pre-review routing receipt negative control

In `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.PreReviewEvidenceRouting.cs`,
replace the two routing helpers with their original prose predicates. Keep both typed
writers and snapshot serialization in place so the mutation isolates routing.

```csharp
internal static int CountPriorPreReviewMappingSuppressions(Goal goal, TaskId reviewerTaskId, string candidateSha) =>
    goal.Timeline.Count(evt =>
        evt.Kind == ProgressKind.PreReviewMappingEscalationSuppressed &&
        evt.TaskId == reviewerTaskId &&
        evt.Message.Contains($"candidate_sha={candidateSha}", StringComparison.OrdinalIgnoreCase) &&
        evt.Message.Contains($"disposition={PreReviewEvidenceDisposition.MappingNeedsInput}", StringComparison.Ordinal));

internal static int GetCurrentReviewerRoundNumber(Goal goal, TaskSpec reviewerTask) =>
    1 + goal.Timeline.Count(evt =>
        evt.Kind == ProgressKind.TaskRetried &&
        evt.TaskId is not null &&
        (evt.TaskId != reviewerTask.Id ||
            !MechanicalReviewerRetryMessagePrefixes.Any(prefix => evt.Message.StartsWith(prefix, StringComparison.Ordinal))));
```

- `PreReviewRoutingTypedReceiptTests.RewordedDisplay_LeavesSuppressedCountAndReviewerRoundUnchanged`
  should fail after restoring the reworded timeline for each retry cause. The mutation
  reads one suppression instead of two and computes round two instead of round one.
  The count assertion reports the first failure when both helpers are mutated. Mutate
  only the round helper to observe the round assertion fail.
- `PreReviewRoutingTypedReceiptTests.UnrelatedTextNamingSuppressionPhrasesOrRetryPrefix_LeavesCountAndRoundUnchanged`
  should fail with two suppressions instead of one. The extra event has a receipt for
  another candidate, while its display text names the current candidate.

Acceptance runs the two focused tests with the mutation to capture RED, then restores
both helpers and reruns them to capture GREEN.
