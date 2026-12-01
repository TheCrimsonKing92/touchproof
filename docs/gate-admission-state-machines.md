# Gate admission and landing state machines

This specification is normative for merge-train receipts and holds, cohort receipts and invalidations, solo baseline repair, and pending landing admission holds. Each model identifies current behavior and marks proposed transitions and bounds for its enforcement slice. The inventory describes executable writes in the current worktree.

A state belongs to a specific receipt, landing intent, repair group, request, dependency, or reservation as identified in its model. A terminal state ends that instance's authority to wait or land. Its evidence may be retained, and fresh work may open a new instance with a new identity. An absent state is idle and has no outstanding work. Store records survive restart. Process-local trackers reset on restart. Within a pass, eligibility and Ready are projections of the current inputs.

A tick is a conductor reconciliation pass in the owning scope. A consecutive observation budget advances once per qualifying pass. Proposed tick deadlines start at entry to the named state and must be enforced when reconciliation resumes after downtime. A proposed time deadline uses elapsed time from state entry and is evaluated on the first owning pass at or after that deadline. When a deadline expires without authoritative evidence, record the reason and end automatic waiting for that attempt. An unresolved or escalated state confers no permission to run another gate or land. Any new attempt must satisfy its own admission guards.

## Inventory

Each location identifies the mutation statement, including both branches where a writer can run different SQL. An insert that also updates on conflict is listed once at the start of that statement. Schema migrations that copy or change existing state are identified separately from runtime transitions. A first-write-wins insert can record terminal evidence while a separate state or guard continues to use it.

### M1 inventory

| Table or structure | State carried | Writer sites and entry points |
| --- | --- | --- |
| `merge_train_receipts` | Exact receipt generation, gate outcome, member-wait time, counted unused passes, invalidation or recovery escalation. | `MergeTrainReceiptTransitions.Persistence.SaveReceipt` and `UpdateReceipt`, called by `MergeTrainAcceptanceStore`. |
| `merge_train_receipt_members` | Goal-to-train membership used by receipt replay. | `MergeTrainReceiptTransitions.Persistence.WriteReceiptMembers`, called by `SaveGateReceipt` and the membership backfill. |
| `merge_train_landings` | Preparation time, exact commit and prior staging ref, and completion state. | `MergeTrainReceiptTransitions.Persistence.PrepareLanding`, `CompleteLanding` and `RemoveAbandonedIntent`, called by the store after transition decisions. |
| `merge_train_ejections` | Attempt membership ejection, reason and ordinal. | `MergeTrainAcceptanceStore.RecordEjections`, called by train execution. |
| `merge_train_implicated_candidates` | Original implication of an exact candidate revision, with the main revision recorded as attribution evidence. | `MergeTrainReceiptTransitions.Persistence.RecordImplication`, called by `RecordTrainImplicatedCandidate`. |
| `merge_train_pair_suppressions` | Original suppression of an exact pair fingerprint. | `MergeTrainReceiptTransitions.Persistence.SuppressPair`, called by `SuppressPair`. |
| `merge_train_guard_renewals` | Subsequent implication and suppression intervals. | `MergeTrainReceiptTransitions.Persistence.RenewGuard`, called when a guard is recorded again after expiry. |
| `merge_train_bisection_outcomes` | Cached bisection result for receipt and train. | `MergeTrainAcceptanceStore.SaveBisectionOutcome`, called by bisection attempts. |
| `merge_train_member_rechecks` | Cached member recheck or skip result for receipt and train. | `MergeTrainMemberRecheckOutcomeCache`, called by member recheck and recheck skip. |
| `MergeTrainReceiptTransitions.HoldLedger` | Qualifying hold count, held members, per-pass observation and release by receipt generation. | `HoldLedger.Update`, called when `Apply` changes a local hold. |
| `ConductorBatchLoop._reportedStaleMergeTrainReceiptIds` | Deduplicates stale diagnostics by receipt generation while the pass is waiting. | `HoldLedger.ReportStaleOnce` and `RetireStaleReports`, called by admission and owning-pass reconciliation. |

### M2 inventory

The store constructor calls `CohortAcceptanceStoreSetup.Setup` through its initialization path. The setup runner registers the same method at `src/Mcg.AgentOrchestrator.Execution/Persistence/StoreSetupRunner.cs:32` and invokes it at line 142 when migration is required. When a schema entry needs an upgrade, `Setup` calls `CreateSchema` under the write transaction at `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:38`. The private partition migration and column helpers in `CohortAcceptanceStore.cs` have no callers. The constructor separately runs `EnsureSchema`, which applies `LegacySchemaUpgrade` to invalidate legacy prepared intents.

| Table or structure | State carried | Writer sites and entry points |
| --- | --- | --- |
| `cohort_receipts` | Outcome, landing validity and attribution of a failed receipt. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:99`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:338` (`SaveGateReceipt` and `SaveAttribution`). `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:237` adds gate and attribution columns via the `CreateSchema` calls to `EnsureColumn` at lines 169–180 of that file. |
| `cohort_members` | Ordered binding and landed flag. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:142`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:551` (receipt save and `FinalizeLanding`, called by landing and recovery). `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:237` adds member binding columns via the `CreateSchema` calls to `EnsureColumn` at lines 164–168 of that file. |
| `cohort_landing_intents` | Exact receipt, combined commit and prior integration revision, with prepared, finalized or invalidated state. A prepared row with an invalidation overlay represents RecoveryEscalated. | `CohortReceiptTransitions.Apply` owns preparation, invalidation, completed effects and `LegacySchemaUpgrade`. `CohortAcceptanceStoreSetup.CreateSchema` manages the schema. |
| `cohort_invalidations` | Persisted invalidation reason and binding. Receipt reads project the overlay and disable landing. | `CohortReceiptTransitions.Apply` owns ordinary and recovery invalidations, deadline invalidations and the escalation overlay. |
| `cohort_fairness` | Per-goal overtake counter. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:601`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:633`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:648`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:752` (`ApplyAdmissionFairness` reset, `RecordOvertake` increment, `ResetOvertake` delete, `IncrementOvertake` for attribution and admission-ledger updates. Direct callers of `ApplyAdmissionFairness` and `RecordOvertake` are in tests) |
| `cohort_pair_suppressions` | Pair fingerprint blocks grouped selection. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:659`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:717` (direct suppression or attribution effect) |
| `cohort_attribution_effects` | One-time attribution side-effect marker, including innocent-goal binding. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:699` (`EnsureAttributionSideEffects`, directly or via `SaveAttribution`) |
| `cohort_partition_receipts` | Per-member focused gate outcome, receipt identity and timing. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:314` (`SaveAttribution`). `CreateSchema` calls `EnsureReusablePartitionReceiptSchema` at line 183 of `CohortAcceptanceStoreSetup.cs`. Its migration renames the old table at `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:201`, creates its replacement at `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:202`, copies the rows at `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:215`, and drops the renamed table at `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:221`. `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:237` adds focused evidence columns via the `CreateSchema` calls to `EnsureColumn` at lines 184–185 of that file. |
| `cohort_materialization_failures` | Materialization failure identity and outcome detail. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:260` (`SaveMaterializationFailure` from cohort execution) |
| `cohort_outcome_consumptions` | Terminal outcome consumed for a cohort receipt. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.TerminalOutcomeConsumption.cs:35` (terminal receipt consumption) |
| `cohort_attribution_retractions` | Earlier attribution retracted by later evidence, including confirmation count. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.AttributionRetractions.cs:58` (focused attribution) |
| `solo_inherited_receipts` | Inherited baseline result by goal and candidate/main pair. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.SoloInheritedReceipts.cs:23` (solo main-suspect handling through the cohort store) |

### M3 inventory

| Table or structure | State carried | Writer sites and entry points |
| --- | --- | --- |
| `solo_repair_finding` | Rank 0 missing exact request, 1 unresolved with request, 2 introduced, 3 inherited, 4 conflicting. The payload carries the proof and pair. | `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:111` (`Retain`, including guarded rank and proof replacement) |
| `solo_repair_group` | Group reservation and nullable `repair_goal` binding. | `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:273`, `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:284` (`ReserveGroup` and `AcknowledgeRepair` from repair intake) |
| `solo_repair_dependency` | Acceptance obligation to a repair group. | `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:125`, `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:188`, `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:289`, `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:307` (`Retain` links and removes disputed proof dependencies, `AcknowledgeRepair` and `RemoveSelfDependency` clear canonical self dependencies) |
| `solo_repair_check` | Claim time and request key with `NULL` result until completion, or a separately acknowledged effect. Attribution, validation and normal gate use distinct keys in this table. | `SoloBaselineRepairTransitions.Apply` |
| `solo_repair_check_execution` | Staged execution receipt for recovery. Completion and deadline reconciliation clear it in the result transaction. | `SoloBaselineRepairTransitions.Apply` |
| `solo_repair_conflicting_proof` | Identity and proof of a conflicting finding. | `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:166` (`RecordConflictingProof` from `Retain`) |
| `SoloRepairPassedPairReservation` | In-memory goal, candidate/main pair, age, and expired pairs that cannot renew the reservation. | `SoloRepairPassedPairReservation.Observe`, `Revalidate`, `Consume`, and `EndTick` |

### M4 inventory

| Table or structure | State carried | Writer sites and entry points |
| --- | --- | --- |
| `PendingMergeTrainLandingHolds._state` | Loop-owned immutable M4 snapshot. Holds record the receipt and first-held time. Observations and terminal markers use the receipt and binding pair. Reservations record the pass and disposition. | `src/Mcg.AgentOrchestrator.App/Orchestration/PendingLandingHoldTransitions.cs` (`Apply` constructs successor snapshots) |
| `PendingMergeTrainLandingHolds.Active` | Pending receipts available to reservation evaluation. | Read-only projection of the M4 snapshot |
| `PassedMergeTrainReceiptAdmission.heldMembers`, `heldReceipts` and `landingHeldRequestIds` | Per-pass M1 input to peer reservation evaluation and member holds. | `PassedMergeTrainReceiptAdmission.Apply` records M1 observations and clears the member and receipt maps when landing moves main |
| `PendingLandingAdmissionHold.Evaluate` | Stateless proposals pairing an eligible Ready peer with a held receipt on the same main. | `PendingMergeTrainLandingHolds.ConsumeReservations` submits each proposal to `PendingLandingHoldTransitions.Apply` |
| `PassedMergeTrainReceiptAdmission.results` hold entries | Applied pass-local member hold or consumed peer reservation. | `PassedMergeTrainReceiptAdmission.Apply` publishes member holds and consumed M4 reservations |
| `SoloRepairPassedPairReservation` peer holds | Pass-local `SoloRepairPassedPairReservation` reason on competing solo results and closure of new grouped admission. | `ConductorBatchLoop.PrepareGroupedAcceptanceAdmission` and `ConductorBatchLoop.AdmitSoloAcceptance` |

## M1. Merge-train receipts and holds

**States.** Absent is idle. Passed, MemberHeld, Released and Prepared are non-terminal. Finalized, Invalidated, RecoveryEscalated and NonLandingOutcome are terminal for this receipt generation. NonLandingOutcome includes failure, infrastructure failure, receipts saved with an invalidated gate outcome, and passes without authoritative landing evidence. Pair suppression and candidate implication are independent guards on exact bindings.

### Legal transitions

| From | Event and guard | To | Owning writer | Bound |
| --- | --- | --- | --- | --- |
| Absent | Gate receipt recorded with authoritative landing evidence | Passed | `MergeTrainReceiptTransitions.Apply` | On save |
| Absent | Gate receipt recorded without landing authority | NonLandingOutcome | `MergeTrainReceiptTransitions.Apply` | On save |
| Passed or MemberHeld | Same known binding, blocked member, no operator hold | MemberHeld | `MergeTrainReceiptTransitions.Apply` | 1 count per qualifying observation tick |
| Passed or MemberHeld | Operator hold observed or observation limit reached | Released | `MergeTrainReceiptTransitions.Apply` | Immediate for operator hold or at 10 qualifying observation ticks |
| MemberHeld | Binding moved, is unknown, or receipt no longer observed | Passed | `MergeTrainReceiptTransitions.Apply` | Same observation or by end of pass |
| Passed | Replay observes a main advance or member head change | Passed (old selection skipped, members return to selection) | `MergeTrainReceiptTransitions.Apply` | Same owning tick |
| Passed, MemberHeld or Released | Member hold released | Invalidated | `MergeTrainReceiptTransitions.Apply` | Within 1 owning tick |
| Passed or MemberHeld | First member wait reaches its absolute deadline | Invalidated | `MergeTrainReceiptTransitions.Apply` | At 30 minutes from first member hold |
| Passed or MemberHeld | All members Ready and the receipt generation and evidence match | Prepared | `MergeTrainReceiptTransitions.Apply` | On preparation |
| Passed | No intent and no active M1 or M4 hold | Invalidated | `MergeTrainReceiptTransitions.Apply` | At 10 owning ticks spent unused |
| Prepared | Tested commit confirmed reachable from main and landing effects applied | Finalized | `MergeTrainReceiptTransitions.Apply` | On completion |
| Prepared | Recovery deadline reached without a reachable commit and recovery proves the refs can be safely reconciled | Invalidated | `MergeTrainReceiptTransitions.Apply` | At 30 minutes from preparation |
| Prepared | Recovery deadline reached and recovery cannot establish safe disposition | RecoveryEscalated | `MergeTrainReceiptTransitions.Apply` | At 30 minutes from preparation |
| Invalidated | Fresh gate receipt saved for the same identity with a later completion | Passed (new receipt generation; invalidation cleared) | `MergeTrainReceiptTransitions.Apply` | On save with authoritative evidence |
| Unsuppressed pair | Pair suppression added | Suppressed pair | `MergeTrainReceiptTransitions.Apply` | On record |
| Suppressed pair | Main or a candidate moves beyond the fingerprint, or suppression expires | Unsuppressed for fresh admission | `MergeTrainReceiptTransitions.Apply` | By the next read after binding change or at 7 days |
| Unimplicated binding | Train attribution implicates a candidate | Implicated binding | `MergeTrainReceiptTransitions.Apply` | On record |
| Implicated binding | Admission considers a different candidate revision, or the implication expires | Guard no longer applies to the admission | `MergeTrainReceiptTransitions.Apply` | By the next selection for a different revision or the first read at or after 7 days |
| Observed this pass | Next pass started | Observation cleared | `MergeTrainReceiptTransitions.Apply` | 1 pass |
| Held, released or stale-report latch | Process restart | Tracker absent | `MergeTrainReceiptTransitions.Apply` | On restart |
| Released or stale-report latch | Durable invalidation, finalization or binding retirement | Latch retired | `MergeTrainReceiptTransitions.Apply` | Within 1 owning tick |

Candidate implication follows the exact candidate revision across every main advance, including a passing remainder's landing. Repeated attribution for the same candidate during an active interval preserves its original expiry.

The receipt row retains unused ticks and the first member-wait time across observations and process restarts. The process-local qualifying hold count starts again after a lost observation or a restart. Admission reports a stale selection once while the old pass is waiting. The old pass remains readable for revalidation and remains subject to the unused-pass and member-wait deadlines. A deadline can invalidate a receipt, escalate recovery, or retire a guard. Landing authority comes from the exact tested receipt generation and matching Ready selection.

A generation is the train identity, receipt ID and gate completion time. A later gate completion with its own evidence may replace the invalidated generation under the same deterministic receipt ID. Preparation binds the generation, commit revision and prior integration revision. Replaying the exact preparation preserves its original time. Conflicting or terminal preparation is rejected. At the deadline, recovery can abandon an unreachable commit only if the staging ref still matches its recorded prior state. Otherwise it retains the intent and reports an escalation. Recovery reconciles effects only for a commit already reachable from main. Guard expiry leaves the receipt disposition and original attribution or suppression evidence intact.


## M2. Cohort receipts and invalidations

**States.** Per cohort receipt, Absent is idle. Passed, Prepared, Reprojecting and FailedAwaitingAttribution are non-terminal. Finalized, Invalidated, TerminalOutcome, RecoveryEscalated and ReprojectionEscalated are terminal for the attempt. Invalidated is terminal for a particular receipt, while Reprojecting is keyed to the retry lineage across receipts. TerminalOutcome includes failed with disposition or indeterminate attribution, infrastructure failure, and non-authoritative pass. A Prepared intent may be waiting for a reachable commit or for effects after the commit. Pair suppression and per-goal fairness debt are independent states.

**Events.** Receipt saved, focused attribution resolved, attribution effect or retraction recorded, terminal outcome consumed, prepared intent recorded, landing effects applied, landing invalidated, interrupted landing recovered, Ready projection matched or mismatched, deadline exceeded, suppression added or expired, overtake recorded, goal admitted or removed from eligibility, and restart.

### Legal transitions

| From | Event and guard | To | Owning writer | Status and bound |
| --- | --- | --- | --- | --- |
| Absent | Authoritative passing receipt saved | Passed | `CohortAcceptanceStore.SaveGateReceipt` | Current |
| Absent | Failed receipt eligible for further attribution, or outcome with no landing authority | FailedAwaitingAttribution or TerminalOutcome, according to evidence | `CohortAcceptanceStore.SaveGateReceipt` | Current persistence. Pending attribution is modeled from the receipt and its outstanding evidence |
| FailedAwaitingAttribution | Focused attribution accepted or recorded as indeterminate | TerminalOutcome | `CohortAcceptanceStore.SaveAttribution` | Current attribution update, including partition proofs |
| FailedAwaitingAttribution | Evidence still unresolved | TerminalOutcome with attribution recorded as unresolved | `CohortReceiptTransitions.Apply` | Proposed after 30 minutes from entering this state |
| Passed | Exact stored receipt has authoritative evidence and the binding has no conflicting intent or invalidation | Prepared | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.PrepareLanding` | Current. Preparation requires fewer than 30 minutes from receipt completion. Exact replay preserves the preparation time |
| Passed or Prepared | Required evidence lost, binding or branch changed, or landing rejects state | Invalidated | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.InvalidateLanding` or recovery | Current. The overlay and any prepared intent update commit in the same transaction |
| Finalized | Explicit invalidation withdraws landing evidence | Invalidated, with finalized intent retained | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.InvalidateLanding` | Current. Finalized landing lookups exclude the invalidation overlay |
| Prepared | Commit on integration branch and landing coverage recorded | Prepared with landed members, pending effects | `CohortAcceptanceStore.FinalizeLanding` | Current, during ordinary landing or recovery |
| Prepared | Landing effects completed for the exact prepared receipt | Finalized | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.CompleteLandingEffects` | Current. Completed effects can finalize after the recovery deadline when the tested commit reached the landing branch |
| Prepared | Tested commit absent, interrupted integration safely restored or found already clear | Invalidated | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.RecoverPreparedLandings` | Current. Recovery records the overlay and invalidates the exact intent |
| Passed | Landing disposition deadline reached without a prepared intent | Invalidated | `CohortReceiptTransitions.Apply` via preparation or recovery | Current at 30 minutes from receipt completion. The invalidation overlay prevents later preparation |
| Prepared | Landing disposition deadline reached and the tested commit is absent | Invalidated or RecoveryEscalated with landing disabled | `CohortReceiptTransitions.Apply` via a landing retry or recovery | Current at 30 minutes from preparation. Safe restoration invalidates the intent. Failed rollback records an invalidation overlay and retains the prepared identity |
| Legacy prepared intent | `LegacySchemaUpgrade` selects prepared intents with a non-current-format cohort id | Invalidated intent | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.EnsureSchema` | Current. Repeated initialization preserves the terminal intent |
| Invalidated after binding mismatch | Fresh Ready projection requested | Reprojecting for this retry lineage | `ConductorDriver.RunAcceptanceCohort` | Current request, with no persisted retry budget |
| Reprojecting | Fresh attempt passes the post-gate Ready binding check or reaches a terminal gate outcome | Retry lineage resolved | `CohortReceiptTransitions.Apply` | Proposed within 3 ticks. Fresh selection alone leaves the budget running, and the invalidated receipt cannot authorize landing |
| Reprojecting | Projection still disagrees or no admissible binding can be proved | ReprojectionEscalated | `CohortReceiptTransitions.Apply` | Proposed on the third consecutive mismatch or after 3 ticks in this state, whichever comes first |
| Unsuppressed pair | Pair suppressed by cohort execution | Suppressed pair | `CohortAcceptanceStore.SuppressPair` | Current |
| Unsuppressed pair | Attribution effect requests suppression | Suppressed pair | `CohortAcceptanceStore.EnsureAttributionSideEffects` | Current, once per attribution effect |
| Suppressed pair | Main moves beyond the binding or suppression expires | Unsuppressed for fresh admission | `CohortReceiptTransitions.Apply` | Proposed, by next tick after main moves or after 7 days, whichever comes first |
| No fairness debt or debt | Innocent goal overtaken in applying an attribution effect | Fairness debt incremented | `CohortAcceptanceStore.IncrementOvertake` | Current, at most once per effect. The two test entry points in the inventory also exercise counter mutation |
| Fairness debt | Solo or train admission resets debt | No fairness debt | `CohortAcceptanceStore.ResetOvertake` | Current at admission |
| Fairness debt | Goal loses eligibility, or fairness budget reached without admission | No fairness debt on ineligibility, or explicit fairness disposition with no outstanding counter | `CohortReceiptTransitions.Apply` | Proposed, next tick after loss of eligibility or after 10 ticks from first debt. Proposed cap of 3 overtakes forces this disposition earlier |
| Persisted receipt, intent or guard | Process restart | Same durable state, recovery resumes | `CohortAcceptanceStore.RecoverPreparedLandings` | Current for prepared intents and the sweep of expired Passed receipts without intents. Retry-lineage bookkeeping is pending |

Passed exits on preparation or invalidation. Recovery checks for expired Passed receipts even if no landing was attempted. Prepared exits on finalized effects or recovery disposition. At the bound, a landing retry or recovery pass checks whether Git can reach the tested commit from the landing branch. If the commit is absent, either pass can restore the integration ref before recording the disposition. The deadline grants no landing authority. FailedAwaitingAttribution and Reprojecting each have a separate proposed timeout because focused verification and a fresh Ready projection arrive from different events. The proposed reprojection budget follows the project and ordered goal pair across new receipt IDs until that lineage reaches a disposition. The model treats aged fairness debt and suppressed pairs as guards with their own exits. Forced fairness disposition cannot bypass eligibility, evidence checks or available slots.

`SaveAttribution` may refine an already recorded failed receipt. Any distinct attribution and retraction must retain the evidence and preserve one-time application of side effects. Partition receipts, attribution effects, retractions, materialization failures and inherited solo receipts record observations through the inventory writers. Terminal outcome consumption is idempotent, and a consumption marker grants no further authority. `CohortReceiptTransitions.Apply` checks the stored receipt and intent in one write transaction. It keeps terminal intents closed and requires the exact live receipt for ordinary invalidation. Recovery can invalidate an observed prepared intent whose receipt evidence no longer matches.

## M3. Solo baseline repair groups, checks and attribution requests

**States.** An absent group or request is idle. A repair group is Reserved or Bound while it has an outstanding obligation. Bound includes the case where the recorded goal is missing or terminal and no validated repair exists. The group becomes Satisfied when reachable landing and exact validation evidence discharge the obligation. IntakeEscalated and RepairEscalated are terminal dispositions for this attempt. The stored binding and findings can remain as evidence. A dependent goal's obligation is Linked until it is Satisfied, Withdrawn or Escalated.

A goal with retained findings to reconcile is AwaitingCurrentRevisions when either the current candidate revision or the integration revision is unavailable. The persisted wait is keyed by goal ID. The first missing observation counts as tick one. Resolved records that both revisions were available together. A new owning tick with missing revisions can start a fresh wait after resolution. RevisionWaitEscalated ends automatic waiting and requires operator recovery.

A check is Requested before claim, Claimed with a null result, or ExecutionStaged until the result is committed. CheckCompleted and CheckUnresolved are terminal for that request. An attribution check shares this lifecycle and adds an evidence decision for its finding and candidate/main pair. AttributionWaiting, FocusedPassedOnUnmovedPair and ProofUnresolved are non-terminal while admission waits. AttributionAccepted and AttributionEscalated end that wait. A focused check can complete while its evidence decision remains outstanding.

PassedPairReserved holds the next available solo gate turn for an otherwise admissible Verified goal with at least one retained finding and current verified evidence for all its retained findings. PassedPairReservationReleased ends that reservation.

Intake, binding, dependency and attribution disposition remain pending for transition enforcement. The table describes their current projections and proposed exits.

**Events.** Finding retained, current revisions unavailable, both current revisions resolved, revision wait deadline reached, repair intake reserved, goal acknowledged, repair landed and validated, proof disputed or replaced, canonical self-link cleared, repair goal missing or terminal, repair deadline, exact check requested or claimed, result staged or recovered, result committed, effect acknowledged, claim or evidence deadline, candidate or main moved, focused proof accepted, and restart.

Passed-pair reservation events include an eligible pair observed in acceptance order, gate admission, evidence invalidation, loss of Verified eligibility, and the end of a tick without admission.

### Legal transitions

| From | Event and guard | To | Owning writer | Status and bound |
| --- | --- | --- | --- | --- |
| Absent or Resolved revision wait with findings to reconcile | Either current candidate or integration revision is unavailable on a new owning tick | AwaitingCurrentRevisions | `SoloBaselineRepairTransitions.Apply` | The first missing observation counts as tick one. The coordinator projects the hold at `src/Mcg.AgentOrchestrator.App/Orchestration/SoloBaselineRepairCoordinator.cs:267` |
| AwaitingCurrentRevisions | Both current revisions are observed together before escalation | Resolved | `SoloBaselineRepairTransitions.Apply` | Resume ordinary repair or attribution reconciliation on the observed pair |
| AwaitingCurrentRevisions | Either revision remains unavailable on the tenth distinct owning tick | RevisionWaitEscalated | `SoloBaselineRepairTransitions.Apply` | Bound of 10 owning ticks, including tick one. Partial reads and restart preserve the count. The escalation records the missing revision roles and retains the admission hold |
| RevisionWaitEscalated | A later missing or resolved observation arrives | RevisionWaitEscalated | `SoloBaselineRepairTransitions.Apply` | Replays and rejected observations leave the row unchanged. The coordinator reconciles delivery through its existing escalation writer and continues to withhold admission |
| Absent group | Inherited finding needs canonical repair intake | Reserved | `SoloBaselineRepairStore.ReserveGroup` | Current, first reservation wins for the group key |
| Reserved | Keyed intake returns a goal with confirmed epic membership | Bound | `SoloBaselineRepairStore.AcknowledgeRepair` | Current, same binding may be acknowledged again |
| Reserved | Intake or epic membership still unresolved | IntakeEscalated | Pending follow-up | Proposed after 10 ticks from reservation |
| Bound | Other canonical repair landed on main and exact focused validation passed | Satisfied | `SoloBaselineRepairCoordinator.ReconcileSoloRepairs` | Current projected disposition, backed by persisted check result and reachable landing evidence |
| Bound | Canonical goal missing or terminal without the required evidence | RepairEscalated for this binding, or Bound to a validated successor under a new intake identity | Pending follow-up | Proposed within 1 tick of detection. Preserve the old binding for audit and retire its authority |
| Bound | No validated repair at the repair deadline | RepairEscalated | Pending follow-up | Proposed at 7 days from binding. Keep its evidence and require an explicit recovery decision |
| Unlinked obligation | Newly retained inherited proof needs another repair goal | Linked | `SoloBaselineRepairStore.Retain` | Current, same transaction as finding write |
| Linked | Conflicting evidence invalidates the proof supporting this link | Withdrawn | `SoloBaselineRepairStore.RemoveConflictingDependency` | Current, only when there is no independent supporting finding |
| Linked | Bound goal is the dependent, observed at acknowledgment | Withdrawn | `SoloBaselineRepairStore.AcknowledgeRepair` | Current, atomic with binding |
| Linked | Bound goal is the dependent, observed while reconciling | Withdrawn | `SoloBaselineRepairStore.RemoveSelfDependency` | Current, guarded by the stored group binding |
| Linked | Other canonical repair has reachable landing and verified validation | Satisfied | `SoloBaselineRepairCoordinator.ReconcileSoloRepairs` | Current as an admission projection. The dependency row can remain |
| Linked | No usable group, repair or validation by the obligation deadline | Escalated | Pending follow-up | Proposed by next tick after group escalation or 7 days from linkage, whichever comes first |
| Absent check | Exact check requested | Requested | `SoloBaselineRepairCoordinator` check reconciliation | Current as a pending result when execution or stable slots are deferred |
| Requested | Runner has request ownership and verifier slot | Claimed | `SoloBaselineRepairTransitions.Apply` | Persist the UTC claim time once per request key |
| Claimed | Verifier evidence retained before the deadline | ExecutionStaged | `SoloBaselineRepairTransitions.Apply` | Stage before completion. Replaying identical evidence preserves the original receipt |
| Claimed or ExecutionStaged | Bound verifier result recovered or completed before the deadline | CheckCompleted or CheckUnresolved | `SoloBaselineRepairTransitions.Apply` | Record the result and clear staging in the same transaction |
| Absent check | Independently performed normal-gate or coordinator effect acknowledged | CheckCompleted | `SoloBaselineRepairTransitions.Apply` | First write wins under that effect key |
| Claimed or ExecutionStaged | Deadline reached on revisit or when stage or complete arrives | CheckCompleted or CheckUnresolved | `SoloBaselineRepairTransitions.Apply` | At 60 minutes from claim, reconcile any matching staged receipt first. Without one, record CheckUnresolved and retain the original request key |
| Claimed or ExecutionStaged, or terminal | New launch considered with less than 10 minutes remaining or with a terminal result | Existing state retained | `src/Mcg.AgentOrchestrator.App/Orchestration/SoloRepairCheckAttemptCoordinator.cs:67` | The refused launch exits without writing the claim row or attempt record. `MinimumLaunchBudget` is defined at `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairTransitions.cs:30` |
| Absent attribution | Admission revisits a retained finding that needs focused attribution | AttributionWaiting | `SoloBaselineRepairCoordinator.ReconcileSoloRepairs` | Current projection, keyed request selected when the pair is ready for attribution |
| AttributionWaiting | Exact focused result classifies the finding as introduced or inherited, with pair unchanged during execution | AttributionAccepted | `SoloBaselineRepairStore.Retain` | Current, revised evidence goes through the existing finding guards. Introduced can still block admission, and inherited opens a repair obligation |
| AttributionWaiting | Authoritative focused pass for a moved pair, or exact replacement proof | AttributionAccepted | `SoloBaselineRepairCoordinator.ReconcileSoloRepairs` | Current projection. Reuse a pass only where the exact request permits it and evidence revalidates |
| AttributionWaiting | Focused pass for the original, unmoved pair | FocusedPassedOnUnmovedPair | `SoloBaselineRepairCoordinator.ReconcileSoloRepairs` | Current projection, the completed check leaves admission waiting |
| AttributionWaiting | Unresolved evidence, conflicting proof, or missing exact request | ProofUnresolved | `SoloBaselineRepairCoordinator.ReconcileSoloRepairs` | Current hold projection |
| AttributionWaiting, FocusedPassedOnUnmovedPair or ProofUnresolved | Pair changes or exact replacement is accepted | Fresh classification for new pair, or AttributionAccepted | Pending follow-up | Proposed by the next tick on external pair change or replacement. Exact replacement is already recognized by current evidence projection |
| FocusedPassedOnUnmovedPair | Exact proof can be verified but the focused pass cannot discharge the original finding | AttributionEscalated for this pair | Pending follow-up | Proposed within 1 tick. Record disputed evidence and end automatic waiting without granting landing or charging the same request again |
| AttributionWaiting or ProofUnresolved | Evidence still insufficient, including prepare or verifier deferral | AttributionEscalated | Pending follow-up | Proposed after 60 minutes from first wait for the pair. Reprojection and same-key replay preserve the deadline |
| Reserved, Bound, Linked, or Claimed with or without staged result | Restart | Persisted state retained and reconciled from keyed intake, proof and claim records | `SoloBaselineRepairCoordinator` reconciliation | Check deadlines survive restart. Deadline enforcement for other states is pending |
| Eligible goal with retained findings | First in acceptance order with exact-pair evidence and gate-independent solo checks satisfied | PassedPairReserved | `SoloRepairPassedPairReservation.Observe` | Current, 3-tick bound starts with this tick even when the gate is occupied |
| PassedPairReserved | Reserved goal admitted through the solo gate | PassedPairReservationReleased | `SoloRepairPassedPairReservation.Consume` | Current, immediate within the 3-tick bound |
| PassedPairReserved | Evidence is no longer current, no findings remain, or the goal leaves the eligible Verified set | PassedPairReservationReleased | `SoloRepairPassedPairReservation.Revalidate` | Current, on observation within the 3-tick bound |
| PassedPairReserved | Tick ends without admission and budget is exhausted | PassedPairReservationReleased, expired for this pair | `SoloRepairPassedPairReservation.EndTick` | Current, 3-tick bound. The next pass uses ordinary ordering and the expired pair cannot renew |
| PassedPairReserved | Process restarts | Absent | `ConductorBatchLoop` initialization | Current, process-local state. The 3-tick bound starts afresh on a new reservation |

The check key binds the requested selection and revision pair. Requested has no persisted row or deadline. The 60-minute window begins at claim and replays preserve the timestamp across restart. An unfinished legacy claim acquires its timestamp on its first valid observation. A new launch requires a nonterminal check and at least 10 minutes remaining when a claim timestamp exists (`MinimumLaunchBudget`, `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairTransitions.cs:30`). A refusal exits before writing the claim row or attempt record (`src/Mcg.AgentOrchestrator.App/Orchestration/SoloRepairCheckAttemptCoordinator.cs:67`). The runner checks the deadline on revisit, and the coordinator also applies Deadline when observing a child attempt (`src/Mcg.AgentOrchestrator.App/Orchestration/SoloBaselineRepairCoordinator.cs:484`). No background sweep expires idle requests. At the deadline, only evidence already staged for that key can be reconciled. Late execution cannot replace a terminal result or supply evidence to the timeout transition.

`Retain` records missing evidence, unresolved requests, introduced or inherited proof, and contradictions using the ranks in the inventory. Verified exact replacements and contradictions follow the SQL guards. The finding and conflicting proof rows are evidence. Their effect on waiting is modeled by AttributionWaiting, ProofUnresolved or Linked, each with a bounded exit. Validation for a repair requires exact evidence on current main and cannot be satisfied by the dependent goal's own binding. Finishing a check, escalating, or withdrawing a dependency does not itself authorize admission.

## M4. Pending landing admission holds

**States.** Hold states are Absent, Pending, Expired and Released. Reservation dispositions are Reserved, Consumed and Dropped. Pending, Expired and Reserved have bounded exits. Expired ends the timer and remains tracked until retirement. Released and retired Expired markers prevent revival of the same binding until restart.

PassedPairPeerHeld is a pass-local hold on new competing admissions derived from the M3 passed-pair reservation. That reservation can span up to three ticks and leaves existing gate, cohort and merge-train occupants running.

**Events.** Retryable landing observed, existing hold observed, binding changes, receipt no longer observed, main moves after landing, owning tick starts, peer reservation proposal or application, pass ends, and process restart.

### Legal transitions

| From | Event and guard | To | Owning writer | Status and bound |
| --- | --- | --- | --- | --- |
| Absent | Authoritative passed receipt returns a retryable hold before landing mutation | Pending | `PendingLandingHoldTransitions.Apply` | First retry records the timer start |
| Pending | Existing hold observed or retry returns the same binding | Pending | `PendingLandingHoldTransitions.Apply` | Record the observation and replay the original first-held timestamp |
| Pending | Owning tick starts at or after the deadline | Expired | `PendingLandingHoldTransitions.Apply` | First owning tick at or after 30 minutes, independent of reservation evaluation |
| Pending | Binding changes, M1 releases the receipt, the landing stops being retryable, or the observation sweep finds the receipt missing | Released | `PendingLandingHoldTransitions.Apply` | Immediate when reported or by the observation sweep in that pass |
| Pending | Successful train landing moves main | Released | `PendingLandingHoldTransitions.Apply` | Immediate in the landing pass |
| Expired | Pass ends or the next owning tick starts after an interrupted pass | Retired with Expired marker | `PendingLandingHoldTransitions.Apply` | Within 1 tick. The receipt leaves pending observations at expiry and the exhausted marker stays until restart |
| No reservation | Eligible nonmember has a Ready projection on the same main as an observed Pending receipt before its deadline or a valid M1 member-held receipt | Reserved | `PendingLandingHoldTransitions.Apply` | One proposal per eligible goal in deterministic receipt order |
| Reserved | Apply reservation to this pass's result and exclude the goal from admission | Consumed | `PendingLandingHoldTransitions.Apply` | Within 1 pass |
| Reserved | Pass ends, the binding or main changes, or M4 authority expires before application | Dropped | `PendingLandingHoldTransitions.Apply` | Within 1 pass, including cleanup on the next owning tick if the pass is interrupted |
| Observed this pass | Next pass starts | Observation cleared | `PendingLandingHoldTransitions.Apply` | Within 1 pass |
| Released or retired Expired | Retry or existing-hold observation for the same terminal binding | Same terminal binding | `PendingLandingHoldTransitions.Apply` | Reject until restart. Release any different held binding for the same receipt and drop its outstanding reservations immediately |
| Process-local state | Process restart | Absent | `PendingLandingHoldTransitions.Apply` | Clears terminal markers and outstanding reservations. A subsequent retry starts one new lifetime with the owning-tick deadline at 30 minutes |
| No reservation held in this pass | M3 passed-pair reservation is active | PassedPairPeerHeld | `ConductorBatchLoop.PrepareGroupedAcceptanceAdmission` and `ConductorBatchLoop.AdmitSoloAcceptance` | Current, close new grouped admission and record the named solo hold within the 3-tick bound |
| PassedPairPeerHeld | Pass ends, reserved goal is admitted, or its eligibility is lost | Pass-local hold ends | `ConductorBatchLoop.AdmitSoloAcceptance` | Current, re-evaluate next pass. After admission spare solo slots follow ordinary admission within the 3-tick bound |
| PassedPairPeerHeld | Third tick ends without reserved admission | No reservation held next pass | `SoloRepairPassedPairReservation.EndTick` | Current, 3-tick bound. Ordinary fairness resumes on the next pass |

The binding key is the receipt ID and the train identity digest. A retry with a new pair starts its own budget. Observing a different digest under the same receipt ID ends the former pending binding. The process keeps terminal markers for every ended pair, including pairs dropped by the unobserved sweep. A later retry of an ended pair leaves that marker intact.

Expiry removes M4 reservation authority and produces no landing eligibility. Peers return to ordinary admission under their own Ready projection and admission checks. A valid M1 member hold follows M1's distinct bound. An unchanged binding keeps its outstanding reservation during the pass while its source is valid. Each new pass requires a fresh proposal.

## M5. Dependency waits

**States.** Absent has no recorded wait. Waiting is keyed by the dependent and its currently blocking dependency IDs in evaluator order. Each tick re-evaluates the edges. Released, Escalated, EdgeDropped, and AgedOut end the wait for that binding. A later blocking edge can start a new wait.

| From | Event and guard | To | Owning writer and observable result |
| --- | --- | --- | --- |
| Absent or Waiting | The first unresolved dependency still blocks a Verified or Verifying goal | Waiting | The [evaluator](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDependencyHoldEvaluator.cs#L78) supplies the full ID. The [recorder](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorLandingBlockerRecorder.cs#L39) writes a typed `dependency-wait` blocker. Re-observing the same identity preserves `Since` ([Goal.cs:280](../src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs#L280)). |
| Waiting | The dependency lands and no blocking edge remains | Released | The evaluator skips completed dependencies ([ConductorDependencyHoldEvaluator.cs:53](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDependencyHoldEvaluator.cs#L53)). The reconciler clears the wait on that tick ([ConductorDependencyEdgeReconciler.cs:51](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDependencyEdgeReconciler.cs#L51)). |
| Waiting | A Failed or Retired dependency is terminal without landing | Escalated | The evaluator names the dependency and terminal status ([ConductorDependencyHoldEvaluator.cs:61](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDependencyHoldEvaluator.cs#L61)). The conductor sets the dependent aside with that reason ([ConductorBatchLoop.cs:1385](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs#L1385)). |
| Waiting | A dependency is abandoned (`Cancelled`) or `Superseded` | EdgeDropped today, Escalated under the proposed model | The reconciler currently removes the edge, records `DEPENDENCY_EDGE_DROPPED` with the full ID and status, and re-evaluates remaining edges ([ConductorDependencyEdgeReconciler.cs:33](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDependencyEdgeReconciler.cs#L33), [ConductorDependencyEdgeReconciler.cs:40](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDependencyEdgeReconciler.cs#L40)). Proposed escalation uses the named terminal dependency and the existing set-aside path. |
| Waiting | The first owning tick at or after 24 hours of waiting on the same dependency binding | AgedOut with escalation (proposed) | Measure dependency-wait age from the persisted `Since` ([Goal.cs:280](../src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs#L280)). The proposed transition names the dependency and its current landing blocker kind and reason ([Goal.cs:269](../src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs#L269)), falling back to its current hold ([Goal.cs:238](../src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs#L238)) or reporting that its blocker is unavailable. |

## M6. Dispatch-start reservation holds

Each episode binds a goal, task, latest prepared dispatch and the reservation receipt that blocked its start. The refusal points back to the owner receipt, which can belong to an earlier dispatch with the same retry context.

| From | Event and guard | To |
| --- | --- | --- |
| Prepared | Admission and launch record a process | Started |
| Prepared | Admission refuses a start while another owner holds the reservation | Owner held |
| Owner held | The first conductor tick observes the owner's expiry at or before the current time and finds neither a claim nor a start | Eligible |
| Eligible | Recovery confirmation and admission allow the start and the process is recorded | Started |
| Eligible | The dispatch remains Running without a process or start claim | Stalled |
| Stalled | A worker start is recorded | Started |
| Stalled | The third qualifying tick still sees the same expired, unclaimed episode at the recovery boundary | Re-derived |
| Prepared, Owner held, Eligible or Stalled | The dispatch or receipt is released or replaced, or the task leaves Running | Released |

`ConductorBatchLoop.ReadmitResolvedSetAsideGoals` owns re-admission to the same tick's dispatch-start walk in [ConductorBatchLoop.DependencyReadmission.cs:85](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.DependencyReadmission.cs#L85). The normal start path still validates reservation takeover.

`ReservationBlockedStartBound` counts qualifying ticks independently of set-aside selection. The first expired tick counts as one, and the first two ticks allow the start path to proceed. On tick three the conductor rechecks the episode in the same goal state store used by dispatch-start claims. One transaction returns the task to assignment and records the typed policy decision with the goal, task, receipt and tick count. A recorded start or an outstanding start claim closes the episode to automatic re-derivation. Tick counts are local to the active conductor run.

## Gaps

1. **96061fbd, M1 Released with a persisted Passed receipt.** The tick limit releases the in-memory hold, but the stored pass has no invalidation writer. Restart also loses the release latch. Apply the [M1 durable invalidation on release](#m1-merge-train-receipts-and-holds) within one tick.
2. **48c5ef66, M3 FocusedPassedOnUnmovedPair.** The request has a completed pass, but the current evidence check requires a changed pair for an attribution pass to discharge the finding. An exact replacement is a separate event for which no producer is guaranteed. Apply the [M3 unmoved-pair escalation](#m3-solo-baseline-repair-groups-checks-and-attribution-requests) within one tick.
3. **Solo repair group pointing at an abandoned repair goal, M3 Bound.** Acknowledgment only sets an empty binding or confirms the same goal. The coordinator resolves the stored goal, including one that can no longer supply repair evidence. Apply the [M3 retire-or-rebind transition](#m3-solo-baseline-repair-groups-checks-and-attribution-requests) within one tick of detecting the missing or terminal goal.
4. **eaf43ed7, M2 Reprojecting after post-gate BindingChanged.** Invalidation ends the old receipt, but cohort execution requests fresh Ready projection with no bound across consecutive mismatches. Apply the [M2 reprojection disposition](#m2-cohort-receipts-and-invalidations) within three ticks of the first mismatch.
5. **M1 Passed and MemberHeld.** A changed or unknown binding or lost observation can drop the local hold and readmit its members. The unused-pass and member-wait deadlines settle the retained receipt. The ten-tick hold release counts qualifying observations.
6. **M1 Prepared.** Recovery skips an unmatched or non-authoritative receipt or a commit that is not reachable. Failed or interrupted completion can leave the row prepared with no time bound. The live landing path and recovery both call the finalization writer. The M1 recovery-deadline transition must own final disposition from either caller.
7. **M2 Passed and Prepared.** The 30-minute landing-disposition deadlines now govern unused passes and interrupted preparation. Recovery preserves a reachable commit for completed-effect finalization and records RecoveryEscalated when rollback fails at the bound.
8. **M2 FailedAwaitingAttribution and Fairness debt.** Completion of focused attribution has no deadline in this store. Counter resets depend on admission, and persisted debt has no cap or age exit. Route attribution through the M2 unresolved disposition and debt through the proposed eligibility, time and overtake limits.
9. **M1 and M2 Suppressed pair, and M1 implicated binding.** M1 pair suppression follows the fingerprint and expires at seven days. M1 candidate exclusion follows the candidate revision across main advances and expires at seven days. Apply the M2 suppression deadline in the cohort slice.
10. **M2 intent ownership.** `CohortReceiptTransitions.Apply` now serializes landing-intent and invalidation writes. Normal landing, recovery and the explicit `LegacySchemaUpgrade` event share this owner.
11. **M3 Reserved, Bound and Linked.** Intake can await epic assignment. A live canonical repair may never land or validate. A linked goal can outlive any usable repair or evidence. The M3 intake, repair and obligation deadlines end those waits with an explicit disposition.
12. **M3 Requested, Claimed, ExecutionStaged, AttributionWaiting and ProofUnresolved.** Verifier deferral, a null-result claim, abandoned staging, missing evidence and conflicting proof are recoverable in some cases, but none has a guaranteed deadline. Use the M3 check deadline and evidence disposition. Reconcile recovered proof before timing out a check.
13. **M1 Released and stale-report latches.** Owning-pass reconciliation retires the latches after the tracked receipt generation leaves the waiting set.
14. **M4 Pending and Expired.** The first owning pass at or after 30 minutes expires the hold even without reservation evaluation. Expiry removes the receipt from pending observations and the entry retires within one tick. Its binding keeps an exhausted-budget marker until restart.
15. **M3 AwaitingCurrentRevisions.** The coordinator holds admission while either revision is missing. The persisted [M3 revision wait](#m3-solo-baseline-repair-groups-checks-and-attribution-requests) resolves when both revisions are available together or escalates on the tenth distinct owning tick. Acceptance completion and the goal walk share each pass identity.
16. **M5 Waiting.** The age exit and escalation on abandonment or supersession are proposed. The current reconciler drops those terminal edges and has no dependency-wait deadline. Apply the [M5 exits](#m5-dependency-waits) through the conductor's dependency transition owner.

## Enforcement follow-ups

1. **Merge-train receipts and holds.** Add `MergeTrainReceiptTransitions.Apply` as the sole transition function for receipt dispositions, hold bookkeeping and intent resolution. Route receipt saves, hold observations and release, normal landing and prepared-landing recovery through it. Add a model test that drives every non-terminal M1 state to an exit within its bound, including release and restart, interrupted preparation and suppression expiry.
2. **Cohort receipts and invalidations.** `CohortReceiptTransitions.Apply` now owns Passed and Prepared landing disposition and all intent and invalidation table updates. Pending slices cover attribution and retractions with the 30-minute unresolved disposition, reprojection lineage with the three-tick budget and repeated mismatches, pair suppression expiry, and fairness debt eligibility, tick and overtake limits.
3. **Solo baseline repair groups, checks and attribution requests.** `SoloBaselineRepairTransitions.Apply` now owns check, staged-execution and revision wait row writes. The check model covers recovered and abandoned staging, replay and stale completion. The revision wait model covers resolution, partial reads, restart, replay and the ten-tick escalation. The remaining slices cover intake, binding, dependencies and attribution disposition, including abandoned binding and a focused pass on the unmoved pair.
4. **Pending landing admission holds.** `PendingLandingHoldTransitions.Apply` owns the receipt lifetime and reservation disposition. It validates proposals before the admission pass publishes consumed reservations. The ownership and model tests cover the writer boundary, bounded exits, retries, unchanged main, expired entry retirement and restart.
5. **Dependency waits.** Route edge reconciliation and wait lifetime through `DependencyWaitTransitions.Apply`. Cover landing, terminal status, abandonment, supersession, and age escalation from the persisted wait clock across replay.

Each follow-up confirms or adjusts its proposed bounds and exercises expiry with a controlled tick or clock. Cover successful exit, timeout and replay for every applicable state. Exercise rejected transitions so deadlines cannot grant landing authority or revive a terminal binding.
