# Gate admission and landing state machines

This specification is normative for merge-train receipts, holds and failure attribution, cohort receipts and invalidations, solo baseline repair, and pending landing admission holds. Each model identifies current behavior and marks proposed transitions and bounds for its enforcement slice. The inventory describes executable writes in the current worktree.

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
| `merge_train_bisection_outcomes` | Cached bisection input, prefix checkpoints and verdict for receipt and train. | `MergeTrainAcceptanceStore.SaveBisectionOutcome`, called by `MergeTrainAttributionTransitions.Apply`. |
| `merge_train_member_rechecks` | Cached member recheck or skip result for receipt and train. | `MergeTrainMemberRecheckOutcomeCache`, called by `MergeTrainAttributionTransitions.Apply` for outcomes and by recheck skip for markers. |
| `MergeTrainReceiptTransitions.HoldLedger` | Qualifying hold count, held members, per-pass observation and release by receipt generation. | `HoldLedger.Update`, called when `Apply` changes a local hold. |
| `ConductorBatchLoop._reportedStaleMergeTrainReceiptIds` | Deduplicates stale diagnostics by receipt generation while the pass is waiting. | `HoldLedger.ReportStaleOnce` and `RetireStaleReports`, called by admission and owning-pass reconciliation. |

### M2 inventory

The store constructor calls `CohortAcceptanceStoreSetup.Setup`. The setup runner registers the same method at `src/Mcg.AgentOrchestrator.Execution/Persistence/StoreSetupRunner.cs:32` and invokes it when migration is required. When a schema entry needs an upgrade, `Setup` calls `CreateSchema` under the write transaction in `CohortAcceptanceStoreSetup.cs`.

| Table or structure | State carried | Writer sites and entry points |
| --- | --- | --- |
| `cohort_receipts` | Outcome, landing validity and attribution of a failed receipt. | `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:99`, `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStore.cs:338` (`SaveGateReceipt` and `SaveAttribution`). `src/Mcg.AgentOrchestrator.Execution/Persistence/CohortAcceptanceStoreSetup.cs:237` adds gate and attribution columns via the `CreateSchema` calls to `EnsureColumn` at lines 169–180 of that file. |
| `cohort_members` | Ordered binding and historical landed flag. | `CohortAcceptanceStore.SaveGateReceipt` saves the member bindings. `CohortAcceptanceStoreSetup.CreateSchema` manages the schema. |
| `cohort_landing_intents` | Historical landing intent bindings. Finalized rows retain the exact receipt and combined commit. | `CohortAcceptanceStoreSetup.CreateSchema` manages the schema. Explicit invalidation can still mark a legacy unfinished intent invalidated. |
| `cohort_invalidations` | Persisted invalidation reason and binding. Receipt reads project the overlay to withdraw landing evidence. | `CohortReceiptTransitions.Apply` records explicit invalidations. |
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
| `solo_repair_group` | Reservation, binding, deadline anchors and disposition. | `SoloBaselineRepairTransitions.Apply` |
| `solo_repair_dependency` | Acceptance obligation, linkage and group-fault anchors, and disposition. | `SoloBaselineRepairTransitions.Apply` |
| `solo_repair_check` | Claim time and request key with `NULL` result until completion, or a separately acknowledged effect. Attribution, validation and normal gate use distinct keys in this table. | `SoloBaselineRepairTransitions.Apply` |
| `solo_repair_check_execution` | Staged execution receipt for recovery. Completion and deadline reconciliation clear it in the result transaction. | `SoloBaselineRepairTransitions.Apply` |
| `solo_repair_attribution_wait` | First wait time, owning tick, request evidence, disposition and operator resolution for the goal, finding and revision pair. | `SoloBaselineRepairTransitions.Apply` and `ApplyOperatorResolution` |
| `solo_repair_conflicting_proof` | Identity and proof of a conflicting finding. | `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairStore.cs:166` (`RecordConflictingProof` from `Retain`) |
| `merge_train_passed_pair_reservation_streaks` | Merge-train acceptance schema v3, keyed by full goal ID. Stores consecutive exclusions, latest filter, release marker and update time across restarts. | Conductor tick through `PassedPairReservationStreakTable` |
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

**States.** Per cohort receipt, Absent is idle. Passed, Reprojecting and FailedAwaitingAttribution are non-terminal. Invalidated, TerminalOutcome and ReprojectionEscalated are terminal for the attempt. Finalized describes historical landings. Invalidated is terminal for a particular receipt, while Reprojecting is keyed to the retry lineage across receipts. TerminalOutcome includes failed with disposition or indeterminate attribution, infrastructure failure, and non-authoritative pass. Pair suppression and per-goal fairness debt are independent states.

**Events.** Receipt saved, focused attribution resolved, attribution effect or retraction recorded, terminal outcome consumed, landing invalidated, Ready projection matched or mismatched, deadline exceeded, suppression added or expired, overtake recorded, goal admitted or removed from eligibility, and restart.

### Legal transitions

| From | Event and guard | To | Owning writer | Status and bound |
| --- | --- | --- | --- | --- |
| Absent | Authoritative passing receipt saved | Passed | `CohortAcceptanceStore.SaveGateReceipt` | Current |
| Absent | Failed receipt eligible for further attribution, or outcome with no landing authority | FailedAwaitingAttribution or TerminalOutcome, according to evidence | `CohortAcceptanceStore.SaveGateReceipt` | Current persistence. Pending attribution is modeled from the receipt and its outstanding evidence |
| FailedAwaitingAttribution | Focused attribution accepted or recorded as indeterminate | TerminalOutcome | `CohortAcceptanceStore.SaveAttribution` | Current attribution update, including partition proofs |
| FailedAwaitingAttribution | Evidence still unresolved | TerminalOutcome with attribution recorded as unresolved | `CohortReceiptTransitions.Apply` | Proposed after 30 minutes from entering this state |
| Passed | Required evidence lost, binding or branch changed, or landing rejects state | Invalidated | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.InvalidateLanding` | Current. Explicit invalidation records an overlay |
| Finalized | Explicit invalidation withdraws landing evidence | Invalidated, with finalized intent retained | `CohortReceiptTransitions.Apply` via `CohortAcceptanceStore.InvalidateLanding` | Current. Finalized landing lookups exclude the invalidation overlay |
| Reprojecting | Fresh attempt passes the post-gate Ready binding check or reaches a terminal gate outcome | Retry lineage resolved | `CohortReceiptTransitions.Apply` | Proposed within 3 ticks. Fresh selection alone leaves the budget running, and the invalidated receipt cannot authorize landing |
| Reprojecting | Projection still disagrees or no admissible binding can be proved | ReprojectionEscalated | `CohortReceiptTransitions.Apply` | Proposed on the third consecutive mismatch or after 3 ticks in this state, whichever comes first |
| Unsuppressed pair | Pair suppressed by cohort execution | Suppressed pair | `CohortAcceptanceStore.SuppressPair` | Current |
| Unsuppressed pair | Attribution effect requests suppression | Suppressed pair | `CohortAcceptanceStore.EnsureAttributionSideEffects` | Current, once per attribution effect |
| Suppressed pair | Main moves beyond the binding or suppression expires | Unsuppressed for fresh admission | `CohortReceiptTransitions.Apply` | Proposed, by next tick after main moves or after 7 days, whichever comes first |
| No fairness debt or debt | Innocent goal overtaken in applying an attribution effect | Fairness debt incremented | `CohortAcceptanceStore.IncrementOvertake` | Current, at most once per effect. The two test entry points in the inventory also exercise counter mutation |
| Fairness debt | Solo or train admission resets debt | No fairness debt | `CohortAcceptanceStore.ResetOvertake` | Current at admission |
| Fairness debt | Goal loses eligibility, or fairness budget reached without admission | No fairness debt on ineligibility, or explicit fairness disposition with no outstanding counter | `CohortReceiptTransitions.Apply` | Proposed, next tick after loss of eligibility or after 10 ticks from first debt. Proposed cap of 3 overtakes forces this disposition earlier |
| Persisted receipt, intent or guard | Process restart | Same durable state | Store setup | Current. Startup leaves historical intent rows untouched. Retry-lineage bookkeeping is pending |

Finalized `cohort_landing_intents` rows remain as read-only history for branch-retirement, TRX-evidence and finalized-landing readers. FailedAwaitingAttribution and Reprojecting each have a separate proposed timeout because focused verification and a fresh Ready projection arrive from different events. The proposed reprojection budget follows the project and ordered goal pair across new receipt IDs until that lineage reaches a disposition. The model treats aged fairness debt and suppressed pairs as guards with their own exits. Forced fairness disposition cannot bypass eligibility, evidence checks or available slots.

`SaveAttribution` may refine an already recorded failed receipt. Any distinct attribution and retraction must retain the evidence and preserve one-time application of side effects. Partition receipts, attribution effects, retractions, materialization failures and inherited solo receipts record observations through the inventory writers. Terminal outcome consumption is idempotent, and a consumption marker grants no further authority. `CohortReceiptTransitions.Apply` checks the stored receipt and intent in one write transaction. Explicit invalidation requires the exact live receipt and preserves finalized intent rows.

## M3. Solo baseline repair groups, checks and attribution requests

**States.** An absent group or request is idle. A group is Reserved during intake and Bound after acknowledgment. Reachable landing and exact validation project Satisfied for the current main. The first timely validation is recorded. IntakeEscalated, Retired and RepairEscalated end the current intake's authority and preserve its record for audit. A validated successor requires a new intake identity. A dependent's Linked obligation can project Satisfied from the same evidence or exit through Withdrawn or Escalated. An Escalated obligation exits to Withdrawn through FixedOnMain or OperatorRetired when the last finding that depends on it is retired.

A goal with retained findings to reconcile is AwaitingCurrentRevisions when either the current candidate revision or the integration revision is unavailable. The persisted wait is keyed by goal ID. The first missing observation counts as tick one. Resolved records that both revisions were available together. A new owning tick with missing revisions can start a fresh wait after resolution. RevisionWaitEscalated ends automatic waiting and requires operator recovery.

A check is Requested before claim, Claimed with a null result, or ExecutionStaged until the result is committed. CheckCompleted and CheckUnresolved are terminal for that request. AttributionWaiting and ProofUnresolved persist for the finding and candidate/main pair and share the finding's first-wait time while it remains unresolved. FocusedPassedOnUnmovedPair is an observation that immediately exits to AttributionEscalated. AttributionAccepted and AttributionEscalated are immutable dispositions for their pair.

PassedPairReserved holds the next available solo gate turn for an otherwise admissible Verified goal with at least one retained finding and current verified evidence for all its retained findings. PassedPairReservationReleased ends that reservation.

**Events.** Finding retained, current revisions unavailable, both current revisions resolved, revision wait deadline reached, repair intake reserved, goal acknowledged, repair landed and validated, proof disputed or replaced, canonical self-link cleared, repair goal missing or terminal, repair deadline, escalated link released, exact check requested or claimed, result staged or recovered, result committed, effect acknowledged, claim or evidence deadline, candidate or main moved, focused proof accepted, and restart.

Passed-pair reservation events include an eligible pair observed in acceptance order, gate admission, evidence invalidation, loss of Verified eligibility, and the end of a tick without admission.

### Legal transitions

| From | Event and guard | To | Owning writer | Status and bound |
| --- | --- | --- | --- | --- |
| Absent or Resolved revision wait with findings to reconcile | Either current candidate or integration revision is unavailable on a new owning tick | AwaitingCurrentRevisions | `SoloBaselineRepairTransitions.Apply` | The first missing observation counts as tick one. The coordinator projects the hold at `src/Mcg.AgentOrchestrator.App/Orchestration/SoloBaselineRepairCoordinator.cs:267` |
| AwaitingCurrentRevisions | Both current revisions are observed together before escalation | Resolved | `SoloBaselineRepairTransitions.Apply` | Resume ordinary repair or attribution reconciliation on the observed pair |
| AwaitingCurrentRevisions | Either revision remains unavailable on the tenth distinct owning tick | RevisionWaitEscalated | `SoloBaselineRepairTransitions.Apply` | Bound of 10 owning ticks, including tick one. Partial reads and restart preserve the count. The escalation records the missing revision roles and retains the admission hold |
| Open revision and attribution waits | Observe-due runs once per owning pass identity before admission, including drain, census failure and unavailable scope | Count missing revisions or reconcile timely staged or recovered proof before the 60-minute deadline decision | `SoloBaselineRepairTransitions.Apply` | `SoloBaselineRepairCoordinator.ObserveDue` shares the tick across both entry points. Full acceptance width permits eligible focused checks with a free build permit. Both full records AcceptanceQueue as hold owner and launches nothing. |
| AwaitingCurrentRevisions | Parent goal is Completed, Cancelled or Superseded on the next owning pass | Withdrawn | `SoloBaselineRepairTransitions.Apply` | Record parent status and time before aging. Replay preserves the row and withdrawal is final. |
| AttributionWaiting or ProofUnresolved | Parent goal is Completed, Cancelled or Superseded on the next owning pass | Withdrawn | `SoloBaselineRepairTransitions.Apply` | Record parent status and time before proof reconciliation, escalation or launch. Replay preserves the row. |
| RevisionWaitEscalated | A later missing or resolved observation arrives | RevisionWaitEscalated | `SoloBaselineRepairTransitions.Apply` | Replays and rejected observations leave the row unchanged. The coordinator reconciles delivery through its existing escalation writer and continues to withhold admission |
| Absent group | Inherited finding needs canonical repair intake | Reserved | `SoloBaselineRepairTransitions.Apply` | First reservation anchors the clock for the group key |
| Reserved | Keyed intake returns a goal with confirmed epic membership before expiration | Bound | `SoloBaselineRepairTransitions.Apply` | Acknowledgment and self-link withdrawal are atomic |
| Reserved | Intake or epic membership is unresolved | IntakeEscalated | `SoloBaselineRepairTransitions.Apply` | After 10 owning ticks following the reservation anchor. Duplicate tick identities count once |
| Bound | The bound repair has reachable landing evidence and exact focused validation on current main | Satisfied | `SoloBaselineRepairTransitions.Apply` | Record the first timely validation and recheck current evidence on later observations |
| Bound | Missing, Failed, Cancelled or Superseded goal without reachable landing evidence | Retired | `SoloBaselineRepairTransitions.Apply` | Within 1 owning tick of detection. Preserve the old binding for audit and end its authority |
| Bound | No validated repair at the repair deadline | RepairEscalated | `SoloBaselineRepairTransitions.Apply` | At 7 days (168 hours UTC) from binding. Preserve evidence and require a recovery decision |
| Retired, IntakeEscalated or RepairEscalated | An explicitly validated successor is supplied with a new intake identity | Bound | `SoloBaselineRepairTransitions.Apply` | Start a new binding clock and preserve the prior goal for audit |
| Absent or Withdrawn obligation | Newly retained inherited proof needs another repair goal | Linked | `SoloBaselineRepairTransitions.Apply` | Atomic with finding write. A new link after withdrawal requires the current link generation |
| Linked | Conflicting proof invalidates this link and no independent supporting finding remains | Withdrawn | `SoloBaselineRepairTransitions.Apply` | Preserve the inactive link record |
| Linked | Bound goal is the dependent, observed at acknowledgment or reconciliation | Withdrawn | `SoloBaselineRepairTransitions.Apply` | Guarded by the stored binding. Atomic when acknowledged |
| Linked | A usable bound repair has reachable landing and verified validation | Satisfied | `SoloBaselineRepairTransitions.Apply` | Record the first timely satisfaction and recheck current evidence |
| Linked | No usable group, repair or validation by the obligation deadline | Escalated | `SoloBaselineRepairTransitions.Apply` | At the next owning tick after the link first observes a missing, retired or escalated group, or at 7 days (168 hours UTC) from linkage, whichever comes first. A successor bound before the next tick clears the group fault without restarting the linkage clock |
| Escalated | FixedOnMain after the exact case passes on current main beyond the finding's baseline on an owning tick | Withdrawn | `SoloBaselineRepairTransitions.Apply` | Retire the dependent's finding with the validated revision and receipt. Withdraw the link atomically when no other active finding needs it |
| Escalated | OperatorRetired via `resolve-attribution <goal> retired` with an explanation and evidence and no unresolved attribution at the current pair | Withdrawn | `SoloBaselineRepairTransitions.Apply` | Retire one finding, oldest escalation first. Withdraw the link atomically when no other active finding needs it. The next owning tick reevaluates the hold |
| Escalated | Main is unmoved, or exact validation fails or is unavailable | Escalated | `SoloBaselineRepairTransitions.Apply` | The dependent stays held with the escalated-link reason |
| Absent check | Exact check requested | Requested | `SoloBaselineRepairCoordinator` check reconciliation | Current as a pending result when execution or stable slots are deferred |
| Requested | Runner has request ownership and verifier slot | Claimed | `SoloBaselineRepairTransitions.Apply` | Persist the UTC claim time once per request key |
| Claimed | Verifier evidence retained before the deadline | ExecutionStaged | `SoloBaselineRepairTransitions.Apply` | Stage before completion. Replaying identical evidence preserves the original receipt |
| Claimed or ExecutionStaged | Bound verifier result recovered or completed before the deadline | CheckCompleted or CheckUnresolved | `SoloBaselineRepairTransitions.Apply` | Record the result and clear staging in the same transaction |
| Absent check | Independently performed normal-gate or coordinator effect acknowledged | CheckCompleted | `SoloBaselineRepairTransitions.Apply` | First write wins under that effect key |
| Claimed or ExecutionStaged | Deadline reached on revisit or when stage or complete arrives | CheckCompleted or CheckUnresolved | `SoloBaselineRepairTransitions.Apply` | At 60 minutes from claim, reconcile any matching staged receipt first. Without one, record CheckUnresolved and retain the original request key |
| Claimed or ExecutionStaged, or terminal | New launch considered with less than 10 minutes remaining or with a terminal result | Existing state retained | `src/Mcg.AgentOrchestrator.App/Orchestration/SoloRepairCheckAttemptCoordinator.cs:67` | The refused launch exits without writing the claim row or attempt record. `MinimumLaunchBudget` is defined at `src/Mcg.AgentOrchestrator.Execution/Persistence/SoloBaselineRepairTransitions.cs:30` |
| Absent attribution | An owning pass observes a finding that needs focused attribution | AttributionWaiting, ProofUnresolved or AttributionEscalated | `SoloBaselineRepairTransitions.Apply` | Persist the first wait and apply the pair-change rule when there is an unresolved wait to carry forward |
| AttributionWaiting or ProofUnresolved | Exact focused result classifies the finding as introduced or inherited on the current pair and passes retained-proof conflict checks | AttributionAccepted | `SoloBaselineRepairTransitions.Apply` | Check recovered and staged classifications before the deadline decision. Introduced can still block admission, and inherited opens a repair obligation |
| AttributionWaiting | Authoritative focused pass for a moved pair, or exact replacement proof | AttributionAccepted | `SoloBaselineRepairTransitions.Apply` | Reuse a pass where the exact request permits it and evidence revalidates |
| AttributionWaiting | Focused pass for the original, unmoved pair | FocusedPassedOnUnmovedPair | `SoloBaselineRepairTransitions.Apply` | Process the observation and its escalation in the same transition |
| AttributionWaiting | Unresolved evidence, conflicting proof, or missing exact request | ProofUnresolved or AttributionEscalated | `SoloBaselineRepairTransitions.Apply` | Preserve the pair's first-wait time and record the unresolved evidence. An inconclusive focused result on a pair with a fresh budget escalates immediately |
| AttributionWaiting, FocusedPassedOnUnmovedPair or ProofUnresolved | Pair changes or exact replacement is accepted | Superseded with fresh classification for the new pair, or AttributionAccepted | `SoloBaselineRepairTransitions.Apply` | On the next owning tick. A previously unseen pair carries an unresolved wait younger than 60 minutes. If that wait is already at least 60 minutes old, the first wait or unresolved observation starts a fresh 60-minute budget and preserves the original first-wait time in evidence |
| FocusedPassedOnUnmovedPair | Exact proof verifies a focused pass on the original pair | AttributionEscalated for this pair | `SoloBaselineRepairTransitions.Apply` | Within 1 tick, on the first observation. Retain disputed proof, hold admission and preserve the existing charge |
| AttributionWaiting or ProofUnresolved | Evidence remains insufficient after reconciling recovered or staged proof, including when preparation or a Requested, Claimed or ExecutionStaged check stalls | AttributionEscalated | `SoloBaselineRepairTransitions.Apply` | On the first owning observation at or after 60 minutes from first wait recorded for this pair. Preparation and focused execution share the pair's deadline, including a fresh deadline after an exhausted carried wait. Replay, reprojection and restart preserve it. Escalation names the focused request when present, or the pair and incomplete preparation when preparation stalls |
| Superseded | The finding is observed again at this pair | Attribution resumes or escalates | `SoloBaselineRepairTransitions.Apply` | The existing pair keeps its recorded deadline |
| AttributionAccepted | Pair changes | Accepted disposition retained for the old pair. The new pair starts from Absent attribution with fresh classification | `SoloBaselineRepairTransitions.Apply` | The old row remains terminal |
| AttributionEscalated | Pair changes | Escalated disposition retained for the old pair. A previously unseen pair starts from Absent attribution with fresh classification | `SoloBaselineRepairTransitions.Apply` | The old row stays readable for audit. If the carried wait is exhausted, the new pair's first wait or unresolved observation starts a fresh 60-minute budget and records the original first-wait time in evidence. The same escalation identity applies if the new pair escalates |
| Retained finding | The existing classifier recognizes a synthetic fixture identity | Operator-owned repair evidence hold | `SoloBaselineRepairCoordinator.TryAdvance` | Immediately on the first owning tick under the same 60-minute maximum. The escalation delivery is recorded once per goal and finding |
| Absent attribution, AttributionWaiting or ProofUnresolved | An owning pass proves the test identity absent at both candidate and main through complete scans of the current pair | Finding retired before focused attribution | `SoloBaselineRepairStore.Retire` via `SoloBaselineRepairCoordinator` | Recheck the pair immediately before recording the finding identity and both revisions. Retirement writes no attribution row |
| AttributionEscalated | Operator `resolve-attribution` intent for the current pair with an explanation and at least one evidence reference | AttributionAccepted with one of three recorded resolutions: inherited opens a repair obligation, introduced retains the admission block for this pair, or retired retires the finding | `OperatorIntentAttributionResolutionApplier` via `SoloBaselineRepairTransitions` | The conductor tick that applies the intent ends this escalation. The original row and the resolution remain readable for audit. Other admission gates still apply. |
| Reserved, Bound, Linked, or Claimed with or without staged result | Restart | Persisted state retained and reconciled from keyed intake, proof and claim records | `SoloBaselineRepairTransitions.Apply` on coordinator observation | Deadlines and dispositions survive restart. Legacy clocks without an anchor start at the first owning observation |
| Eligible goal with retained findings | First in acceptance order with exact-pair evidence and gate-independent solo checks satisfied | PassedPairReserved | `SoloRepairPassedPairReservation.Observe` | Current, 3-tick bound starts with this tick even when the gate is occupied |
| PassedPairReserved | Reserved goal admitted through the solo gate | PassedPairReservationReleased | `SoloRepairPassedPairReservation.Consume` | Current, immediate within the 3-tick bound |
| PassedPairReserved | Evidence is no longer current, no findings remain, or the goal leaves the eligible Verified set | PassedPairReservationReleased | `SoloRepairPassedPairReservation.Revalidate` | Current, on observation within the 3-tick bound |
| PassedPairReserved | Tick ends without admission and budget is exhausted | PassedPairReservationReleased, expired for this pair | `SoloRepairPassedPairReservation.EndTick` | Current, 3-tick bound. The next pass uses ordinary ordering and the expired pair cannot renew |
| PassedPairReservationReleased, expired for this pair | First grouped admission attempt after the 3-tick bound, deferred while merge trains are disabled or another reservation is live | Seat the unchanged eligible pair or log `result=not-seated` once with the reserved goal and excluding filter | `SoloRepairPassedPairReservation.SeatAttempt.Resolve` | Current, selection priority expires after this attempt even if no train forms |
| Expired seat attempt | Terminal `result=not-seated` | Increment the streak once and retain the excluding filter | `SoloRepairPassedPairReservation.SeatAttempt.Resolve` | Pending attempts leave the streak intact |
| Eligible goal | Streak reaches `PassedPairReservationExpiryBound = 3` | PassedPairReservationReleased, ordinary admission | `SoloRepairPassedPairReservation.Observe` | Acquisition reads the streak. The tick logs `result=released reason=repeated-unseated` with the goal prefix and last filter once per streak and persists the marker |
| Goal with a streak | Actual train membership or solo admission | Zero streak, clear filter and marker | `SoloRepairPassedPairReservation.RecordTrainResult` and `SoloAdmissionPass.ConsumeIfAdmitted` | A new pair can reserve again |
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
| No reservation held in this pass | M3 passed-pair reservation suppressed by three or more consecutive exclusions | No PassedPairPeerHeld for this goal | `SoloRepairPassedPairReservation.Observe` | Ordinary peer ordering applies across relaunches |
| No reservation held in this pass | M3 passed-pair reservation is active | PassedPairPeerHeld | `ConductorBatchLoop.PrepareGroupedAcceptanceAdmission` and `ConductorBatchLoop.AdmitSoloAcceptance` | Current, close new grouped admission and record the named solo hold within the 3-tick bound |
| PassedPairPeerHeld | Pass ends, reserved goal is admitted, or its eligibility is lost | Pass-local hold ends | `ConductorBatchLoop.AdmitSoloAcceptance` | Current, re-evaluate next pass. After admission spare solo slots follow ordinary admission within the 3-tick bound |
| PassedPairPeerHeld | Third tick ends without reserved admission | No reservation held next pass | `SoloRepairPassedPairReservation.EndTick` | Current, 3-tick bound. Ordinary fairness resumes on the next pass |

The binding key is the receipt ID and the train identity digest. A retry with a new pair starts its own budget. Observing a different digest under the same receipt ID ends the former pending binding. The process keeps terminal markers for every ended pair, including pairs dropped by the unobserved sweep. A later retry of an ended pair leaves that marker intact.

Expiry removes M4 reservation authority and produces no landing eligibility. Peers return to ordinary admission under their own Ready projection and admission checks. A valid M1 member hold follows M1's distinct bound. An unchanged binding keeps its outstanding reservation during the pass while its source is valid. Each new pass requires a fresh proposal.

## M5. Dependency waits

**States.** Absent, Waiting, Released, Escalated, EdgeDropped, and AgedOut.

The dependent and the full blocking dependency ID form the wait binding. The evaluator follows edge order for an ordinary wait. During an established wait it checks unresolved terminal dependencies before considering age and uses dependency ID order when several qualify. A different blocking binding starts a new clock.

| From | Event and guard | To | Owning writer and observable result |
| --- | --- | --- | --- |
| Absent or Waiting | The first unresolved dependency blocks a Verified or Verifying goal | Waiting | `DependencyWaitTransitions.Apply` records a typed `dependency-wait` blocker. Re-observation and restart use its persisted `Since`. |
| Waiting | The dependency lands and no blocking edge remains | Released | `DependencyWaitTransitions.Apply` clears the wait. |
| Absent or Waiting | A Failed or Retired dependency is terminal without landing | Escalated | `DependencyWaitTransitions.Apply` names the dependency and terminal status. The conductor sets the dependent aside and retains the edge. |
| Waiting | A dependency is abandoned (`Cancelled`) or `Superseded` | Escalated | `DependencyWaitTransitions.Apply` retains the edge and supplies the terminal reason for the existing set-aside path. Re-observation retains the escalation and the edge. |
| Absent | A dependency is `Cancelled` or `Superseded` and has no recorded wait | EdgeDropped | `DependencyWaitTransitions.Apply` authorizes the reconciler to remove the edge, record `DEPENDENCY_EDGE_DROPPED`, and re-evaluate remaining edges. |
| Waiting | The first owning tick at or after 24 hours on the same binding | AgedOut | `DependencyWaitTransitions.Apply` uses the persisted `Since`. The set-aside reason gives the dependency's landing blocker kind and reason, its current hold when available, or `blocker unavailable`. The deadline retains the edge and the landing hold. |
| Escalated or AgedOut | The blocking dependency lands | Escalated or AgedOut | `DependencyWaitTransitions.Apply` retires the ended wait. Existing dependency set-aside recovery readmits the dependent on the next tick. Any remaining edge still governs eligibility. |

The [transition function](../src/Mcg.AgentOrchestrator.App/Orchestration/DependencyWaitTransitions.cs) returns effects for the reconciler and landing-blocker recorder. Landing-side admission and readmission use the same transition decision to assess the hold. Escalated and AgedOut keep the blocker and its `conductor` / `next-tick` board action while their binding blocks. Release and edge removal are reflected by landing evidence and the remaining edge set. A terminal binding cannot return to Waiting.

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

## M7. Focused-evidence attempts

**States.** Requested, CapturePending, Running, Completed, Reconciled, Superseded, and Invalidated.

An episode follows one requested attempt. A capture can restart within that episode when its compute inputs change. Completed attempts and their terminal dispositions are reconstructed from the existing attempt metadata. Reconciled carries one verdict: Green, ActionableRed, Inconclusive, or ApparatusFailure.

| From | Event and guard | To | Owning writer and observable result |
| --- | --- | --- | --- |
| Requested | The next owning tick sees an eligible request after normal admission checks | CapturePending or Running | `FocusedEvidenceAttemptTransitions.Apply` starts capture preparation or takes available launch inputs. |
| Requested or CapturePending | The request is replaced or no longer applies | Superseded or Invalidated | `FocusedEvidenceAttemptTransitions.Apply` closes the old episode. |
| CapturePending | An owning tick sees changed compute inputs before the bound | CapturePending | `FocusedEvidenceAttemptTransitions.Apply` retains the first pending timestamp, increments the restart count, and exposes the new fingerprint. A hold reports elapsed time since the goal's first hold and whether capture is running, restarted, or completed-not-taken. Reported age never decreases, even if the clock moves backward. |
| CapturePending | An owning tick can take the completed capture for the current inputs | Running | `FocusedEvidenceAttemptTransitions.Apply` authorizes consumption and launch with the captured deadline. |
| CapturePending | `PendingBound` is reached at 30 seconds from the first pending `TryTake`, including across capture restarts | Running | `FocusedEvidenceAttemptTransitions.Apply` selects `ComputeDeclaredOnly` and the existing declared maximum for launch. |
| Running | The attempt publishes a result before the timeout disposition wins | Completed | `FocusedEvidenceAttemptTransitions.Apply` records the observed outcome and completion time. Published completion takes precedence over overdue cancellation. |
| Running | The owning tick is past the recorded `FocusedEvidenceAttemptDeadline.BoundFor` and the holder has settled without published results | Completed | `FocusedEvidenceAttemptTransitions.Apply` selects overdue cancellation (Inconclusive). The bound uses recorded check timeout and grace plus the existing cleanup and additional execution allowances. |
| Running or Completed | The attempt observer establishes a process or artifact failure before reconciliation | Completed | `FocusedEvidenceAttemptTransitions.Apply` records the apparatus failure and its evidence. |
| Completed | The first owning tick whose snapshot contains the eligible completion | Reconciled | `FocusedEvidenceAttemptTransitions.Apply` stamps `ReconciledAt` with the tick time and retains the verdict. |
| Running or Completed | The applicable candidate or request changes | Superseded or Invalidated | `FocusedEvidenceAttemptTransitions.Apply` records the successor or stale candidate disposition. |
| Reconciled | ActionableRed recurs without a Tester dispatch or operator reset and the existing rule trips | Reconciled | `FocusedEvidenceAttemptTransitions.Apply` authorizes `PRE_TESTER_RED_LOOP` at three or more runs (repeat or grew) and at the five-run cap. The detail lists each candidate SHA and all failing identities before selections. |
| Superseded or Invalidated | A late result arrives | Same terminal state | `FocusedEvidenceAttemptTransitions.Apply` rejects the result without changing attempt metadata. |

### M7 inventory

| Store or source | State and evidence | Owning writer |
| --- | --- | --- |
| `FocusedEvidenceDeadlineCaptureStep` | Requested, CapturePending, first pending observation, compute-input fingerprint, restarts, capture consumption and declared fallback. The step retains the goal's first hold time and highest reported age across restarts, consumption and declared fallback until discard. | `FocusedEvidenceAttemptTransitions.Apply` |
| `ConductorParallelAcceptanceAttempts.cs` attempt metadata | Running, completion, overdue cancellation, reconciliation time, successor and stale-candidate disposition. | `FocusedEvidenceAttemptTransitions.Apply` |
| `ConductorDriver.PreTesterDeferredEvidence.cs` timeline | ActionableRed run window, decision, round identities and selection detail. | `FocusedEvidenceAttemptTransitions.Apply` |

## M8. Merge-train failure attribution

**States.** AttributionRequested, InputSelected, PrefixRunning, MemberRechecked, Escalated, Culprit, MainBaselineRed, Inconclusive, and Unavailable.

The binding is the receipt ID, train identity and attribution source. PrefixRunning names the expected prefix and repetition. Unavailable carries a reason and evidence and never implicates a member. For Inconclusive and Unavailable, the retained `hung-lane` artifacts are an attribution input. The transition records artifact paths and stack-derived test identities or their unavailable reasons. The diagnostics describe the stopped invocation and carry no member implication.

| From | Event and guard | To | Owning writer and observable result |
| --- | --- | --- | --- |
| AttributionRequested | One receipt input read selects final-run fatal identities and records each dropped identity | InputSelected | `MergeTrainAttributionTransitions.Apply` freezes the input and repetition count. |
| AttributionRequested | The input read is unreadable, inconsistent, over the identity cap or yields no selectable identities | Unavailable | `MergeTrainAttributionTransitions.Apply` records the reason after one selection pass. |
| InputSelected | One start decision finds a runner or a recoverable prefix checkpoint | PrefixRunning | `MergeTrainAttributionTransitions.Apply` sets prefix 0 as the first evaluation. |
| InputSelected | One start decision finds no runner or checkpoint | Unavailable | `MergeTrainAttributionTransitions.Apply` records `runner-absent`. |
| PrefixRunning | A complete evaluation advances a repetition or narrows the green and red bounds | PrefixRunning | `MergeTrainAttributionTransitions.Apply` checkpoints each evaluation. At most r × (1 + ⌈log₂ n⌉) evaluations for n members and r repetitions (one or two), each subject to the focused verifier's execution limits. |
| PrefixRunning | Prefix 0 consistently fails, or the passing and failing bounds become adjacent | MainBaselineRed or Culprit | `MergeTrainAttributionTransitions.Apply` records the verdict within the evaluation budget. Only the adjacent-bound exit implicates a member. |
| PrefixRunning | Repetitions disagree, or the same proper subset fails on every repetition | Inconclusive | `MergeTrainAttributionTransitions.Apply` records the flake or split within the evaluation budget. |
| PrefixRunning | The runner is unavailable, execution evidence is unusable, or the evaluation budget is exhausted | Unavailable | `MergeTrainAttributionTransitions.Apply` records the cause and diagnostic evidence within the evaluation budget. |
| AttributionRequested | One recheck admission decision accepts the receipt for the existing escalation path | Escalated | `MergeTrainAttributionTransitions.Apply` opens one sweep for the receipt's ordered members. |
| Escalated | The sweep returns evidence for the receipt or reports an input refusal | MemberRechecked | `MergeTrainAttributionTransitions.Apply` validates the roster after at most one focused verification per member in the owning pass. |
| MemberRechecked | One resolution classifies the sweep. A pass and fail implicate the failing members. A complete all-pass or all-fail sweep is inconclusive. An input refusal or execution failure without an attributable split is unavailable. | Culprit, Inconclusive or Unavailable | `MergeTrainAttributionTransitions.Apply` persists the sweep before implication and uses the first recorded outcome on replay. |
| PrefixRunning | Restart reads matching input and checkpoints | PrefixRunning or a terminal verdict | `MergeTrainAttributionTransitions.Apply` restores completed evaluations in order and retains the consumed budget. Cancellation propagates and makes no terminal write. |
| Any recorded state | An identical prefix event is replayed, or a stale binding or out-of-order event arrives | Same recorded state | `MergeTrainAttributionTransitions.Apply` replays or rejects without another write. |

### M8 inventory

| Store or source | State and evidence | Owning writer |
| --- | --- | --- |
| `merge_train_bisection_outcomes` | Input, dropped identities, prefix/repetition checkpoints and the terminal outcome. | `MergeTrainAttributionTransitions.Apply` |
| `merge_train_member_rechecks` | Validated member sweep and fallback reason. | `MergeTrainAttributionTransitions.Apply` |
| Receipt TRX, failed-lane coverage and attempt-bound lane rerun evidence | Final-run selection uses explicit rerun artifacts where available. Legacy ambiguity is recorded on the input. | Existing gate evidence writers |
| Receipt `hung-lane` artifacts | Attribution input to Inconclusive and Unavailable. The stopped invocation's bounded stdout tail, last heartbeat and test identities or typed unavailable reasons survive a passing rerun and gate cleanup. | `MergeTrainAcceptanceStore` retains the content-bound artifacts for `MergeTrainAttributionTransitions.Apply` |

## M9. Selection dispositions

**Instance.** One planned selector and one snapshot of evidence scoped to it. Identities form case-sensitive ordinal sets. The selector is opaque.

**Initial state.** Unclassified. On receipt of evidence, the first matching row wins.

**Terminal states.** All eight dispositions below are terminal for this selector. A rerun supplies a new snapshot.

The sole owning writer is `src/Mcg.AgentOrchestrator.Core/Application/SelectionDispositionReducer.cs`. It returns a disposition using only the supplied facts. Consumer routing belongs to subsequent slices.

| Precedence | From | Event and guard | To | Owning writer and effect | Terminality |
| --- | --- | --- | --- | --- | --- |
| 0 | Unclassified | Missing evidence or identity collection, blank or null selector or identity | AmbiguousOrMissingResults | `SelectionDispositionReducer.Reduce` rejects malformed evidence. | Terminal |
| 1 | Unclassified | Compiler or build diagnostic marker, except when failures are empty and there is a skipped identity or a discovered identity outside execution | CompilerDiagnostic | `SelectionDispositionReducer.Reduce` reports the diagnostic even before discovery. | Terminal |
| 2 | Unclassified | Infrastructure failure marker | InfrastructureFailure | `SelectionDispositionReducer.Reduce` attributes the run to infrastructure. | Terminal |
| 3 | Unclassified | A failing identity also executed | ExecutedFailure | `SelectionDispositionReducer.Reduce` recognizes a real failure even with partial results. | Terminal |
| 4 | Unclassified | Discovery, execution, failures and skips are all empty, regardless of expectations | ZeroMatch | `SelectionDispositionReducer.Reduce` records no match. | Terminal |
| 5 | Unclassified | Unsupported failure, empty expectations, execution without result files, or an expected identity neither executed nor skipped | AmbiguousOrMissingResults | `SelectionDispositionReducer.Reduce` reports insufficient coverage. | Terminal |
| 6 | Unclassified | Gate-only execution marker | GateOnlyExecution | `SelectionDispositionReducer.Reduce` preserves gate attribution. | Terminal |
| 7 | Unclassified | All-skipped marker and at least one expected member skipped without execution, with all others executed or skipped | ProvenStaticSkip | `SelectionDispositionReducer.Reduce` recognizes the proven skips alongside any passes. | Terminal |
| 8 | Unclassified | Every expected identity executed and none failed | ExecutedPass | `SelectionDispositionReducer.Reduce` confirms complete passing execution. | Terminal |
| 9 | Unclassified | Remaining evidence includes an unexecuted expected skip without corroboration | AmbiguousOrMissingResults | `SelectionDispositionReducer.Reduce` withholds a pass. | Terminal |

## M10. Train member admission

**States.** Each waiting passed receipt binds a goal to a candidate and observed main.
`TrainMemberAdmissionTransitions.Decide` derives one disposition from the current bindings,
their M1 decisions and the member's Ready projection. Only the receipt selector checks the
whole train. The batch loop defers solo replay without recording a goal result, then reads
the bindings again after the receipt pass, before grouped or solo acquisition.

| State | Legal transition and bound | Owning writer |
| --- | --- | --- |
| NoReceipt | No binding remains after landing or expiry. FreshAdmissionAllowed immediately. | TrainMemberAdmissionTransitions.Decide |
| ReceiptLandable | A matching LandNow and current revisions give the train first turn. Landing removes the binding. The next owning pass reassesses any remaining receipt under M1's ten unused passes. | TrainMemberAdmissionTransitions.Decide |
| ReceiptHeldRepairable | Missing evidence, unresolved decisions and holds retain ReceiptFirst with the decision owner and wake. Recheck at the next receipt pass. M1 releases at ten qualifying observations, 30 minutes of member wait or seven days of guard age as applicable. M4 retains its pending landing deadline. | TrainMemberAdmissionTransitions.Decide |
| BindingObsolete | Revision drift keeps the member blocked until the receipt pass records Retire or removes the binding. The M1 unused-pass limit also applies. | TrainMemberAdmissionTransitions.Decide |
| ReleasedToFreshAdmission | Every binding has a named Retire decision or qualifies for the grouped peer exception below. FreshAdmissionAllowed immediately for that path, subject to seniority and operator checks. | TrainMemberAdmissionTransitions.Decide |

When a member has a refused-carry hold, the batch excludes that member from grouped work.
Its eligible peers may regroup because the old train cannot run with that member.
Solo replay still requires retirement or disappearance of the receipt to protect landing order.
An unreadable binding snapshot defers replay and holds new admission until the next tick.

An overlapping loser retains its own decision and names the selected receipt through
`EarlierSelectionKept`. Once that train lands, the next receipt pass can retire the
loser for stale main. Each remaining binding can still block the member independently.

## K19S. Temporary source-arm custody

`SourceArmCustodyTransitions` owns the detached source arm. Each exit resolves synchronously within the current evidence run, including cancellation and exceptional unwinding. The arm takes no new lease.

**States.** Requested, CandidateChecked, Provisioned, Fenced, Mutated, Running, Restored, RestorationUnverified, and Preserved.

| From | Named exit | Bound | Destination and evidence |
| --- | --- | --- | --- |
| Requested | CheckCandidate | current evidence run | CandidateChecked after candidate and diff validation, otherwise Preserved. |
| CandidateChecked | Provision | current evidence run | Provisioned after detached creation at a fresh direct child of the baselines root, otherwise Preserved. |
| Provisioned | Fence | current evidence run | Fenced after labelling, exact path match, candidate HEAD and empty porcelain including untracked files. Preserved on mismatch or incomplete inspection. |
| Fenced | Mutate | current evidence run | Mutated after edits complete, Running for cleanup on interruption. |
| Mutated | Start | current evidence run | Running for focused execution or immediate cleanup. |
| Running | Restore | current evidence run | Restored after successful removal and confirmed absence, RestorationUnverified on failure, timeout, exception or remaining directory. |
| RestorationUnverified | PreserveTree | current evidence run | Preserved with the original restoration outcome, reason and absolute path in the receipt. |

Restored and Preserved are terminal. Only Restored verifies restoration for deferral.
The fence guards against drift and mistakes. An adversary with write access to the baselines root can race the check.
A refused fence leaves the tree intact and returns inconclusive evidence. Removal runs once, with no fallback deletion.

## K19. Goal worktree custody

**States.** Missing, LeaseUnavailable, Recovering, OwnerRefused, Verified, Prepared, and AmbiguousPreserved.

`WorktreeCustodyTransitions` owns the missing-worktree decision. A resolved
checkout with no outstanding recovery enters Prepared directly. An incomplete
preparation requires verification even if the Git link resolves.

| From | Named exit | Bound | Destination and evidence |
| --- | --- | --- | --- |
| Missing | AfterLease | current tick | Recovering on acquisition, LeaseUnavailable on refusal. |
| LeaseUnavailable | Complete | current tick | Record the refusal and return to Missing for a later tick. |
| Recovering | AfterRecovery | held 30-minute lease | Verified on verified reuse or restoration at the preserved tip, OwnerRefused on either owner check, Missing on transient inspection failure, AmbiguousPreserved on unsafe or unclassified evidence. |
| OwnerRefused | Complete | current tick | Record the refusal and return to Missing for a later tick. |
| Verified | Complete | current tick | Prepared after the recovery receipt under the root lock. |

Under the lease and root lock, only a confirmed missing checkout authorizes
one exact-path add. A changed path or branch tip, tracked edits, a partial
tree, a redirected path or Git link, locked or foreign registrations, stale
HEAD and foreign metadata preserve the checkout. A temporary inspection
failure such as an unavailable listing permits a later tick.

**Terminal states.** Prepared ends a successful attempt. AmbiguousPreserved
(ambiguous-preserved) ends automatic recovery. The failed receipt identifies
the path, branch and reason. Restart, lease expiry and a resolving path leave
the stop in force pending explicit intervention.

## Gaps

1. **96061fbd, M1 Released with a persisted Passed receipt.** The tick limit releases the in-memory hold, but the stored pass has no invalidation writer. Restart also loses the release latch. Apply the [M1 durable invalidation on release](#m1-merge-train-receipts-and-holds) within one tick.
2. **48c5ef66, M3 FocusedPassedOnUnmovedPair.** The [M3 unmoved-pair escalation](#m3-solo-baseline-repair-groups-checks-and-attribution-requests) records the disputed focused pass on its first observation. The coordinator holds admission for the pair and preserves the request's original charge.
3. **Solo repair group pointing at an abandoned repair goal, M3 Bound.** `SoloBaselineRepairTransitions.Apply` retires the binding within one owning tick of detecting a missing or abandoned goal without reachable landing evidence. The [M3 transition](#m3-solo-baseline-repair-groups-checks-and-attribution-requests) preserves the record and accepts a validated successor only with a new intake identity.
4. **eaf43ed7, M2 Reprojecting after post-gate BindingChanged.** Invalidation ends the old receipt, but cohort execution requests fresh Ready projection with no bound across consecutive mismatches. Apply the [M2 reprojection disposition](#m2-cohort-receipts-and-invalidations) within three ticks of the first mismatch.
5. **M1 Passed and MemberHeld.** A changed or unknown binding or lost observation can drop the local hold and readmit its members. The unused-pass and member-wait deadlines settle the retained receipt. The ten-tick hold release counts qualifying observations.
6. **M1 Prepared.** Recovery skips an unmatched or non-authoritative receipt or a commit that is not reachable. Failed or interrupted completion can leave the row prepared with no time bound. The live landing path and recovery both call the finalization writer. The M1 recovery-deadline transition must own final disposition from either caller.
7. **M2 Passed and Prepared.** The 30-minute landing-disposition deadlines now govern unused passes and interrupted preparation. Recovery preserves a reachable commit for completed-effect finalization and records RecoveryEscalated when rollback fails at the bound.
8. **M2 FailedAwaitingAttribution and Fairness debt.** Completion of focused attribution has no deadline in this store. Counter resets depend on admission, and persisted debt has no cap or age exit. Route attribution through the M2 unresolved disposition and debt through the proposed eligibility, time and overtake limits.
9. **M1 and M2 Suppressed pair, and M1 implicated binding.** M1 pair suppression follows the fingerprint and expires at seven days. M1 candidate exclusion follows the candidate revision across main advances and expires at seven days. Apply the M2 suppression deadline in the cohort slice.
10. **M2 intent ownership.** `CohortReceiptTransitions.Apply` now serializes landing-intent and invalidation writes. Normal landing, recovery and the explicit `LegacySchemaUpgrade` event share this owner.
11. **M3 Reserved, Bound and Linked.** `SoloBaselineRepairTransitions.Apply` ends unresolved intake after 10 owning ticks and unvalidated repair after 7 days. An unusable link escalates on the next owning tick after it observes group loss or disposition, or after 7 days from linkage, whichever comes first.
12. **M3 Requested, Claimed, ExecutionStaged, AttributionWaiting and ProofUnresolved.** The attribution wait starts with the first owning observation of the pair and includes verifier and prepare deferral, null-result claims, abandoned staging, missing evidence and conflicting proof. The first owning observation at or after 60 minutes reconciles qualifying recovered or staged proof before escalating with the retained evidence.
13. **M1 Released and stale-report latches.** Owning-pass reconciliation retires the latches after the tracked receipt generation leaves the waiting set.
14. **M4 Pending and Expired.** The first owning pass at or after 30 minutes expires the hold even without reservation evaluation. Expiry removes the receipt from pending observations and the entry retires within one tick. Its binding keeps an exhausted-budget marker until restart.
15. **M3 AwaitingCurrentRevisions.** The coordinator holds admission while either revision is missing. The persisted [M3 revision wait](#m3-solo-baseline-repair-groups-checks-and-attribution-requests) resolves when both revisions are available together or escalates on the tenth distinct owning tick. Acceptance completion and the goal walk share each pass identity.
16. **M5 Waiting.** `DependencyWaitTransitions.Apply` implements the [24-hour age exit and terminal escalation](#m5-dependency-waits). A Waiting dependent retains a Cancelled or Superseded edge and is set aside. Without an established wait, the edge is dropped and audited.
17. **M8 hung-lane evidence, resolved.** The train retains stdout, heartbeat and in-progress test evidence from silence stops and timeouts for Inconclusive and Unavailable attribution. This slice absorbs 77d2a46b and 7ca1ee6b.
18. **M8 skip markers.** `MergeTrainMemberRecheckSkip` also writes early-return markers for the conductor. They carry no implication and are separate from sweep outcomes.
19. **M8 within-lane ordering.** Where older receipts lack bound rerun records, conflicting pass and fatal rows leave the run order ambiguous. The bisection drops those identities as `final-run-ambiguous` and records their TRX references.
20. **M8 checkpoint rows.** Input and completed prefixes share the bisection outcome table under derived keys. A member sweep interrupted before persistence starts again under the next owning pass's sweep bound.
21. **M7 operator and holder writers.** The `OperatorCancel`, `SupersededMainStop` and `HolderLease` partials retain their own stop, invalidation and holder-settlement metadata writes.

22. **K19 creation.** The separate `ConductorWorkspacePreparation.Create` route checks existing directories independently of the missing-worktree receipt.

23. **M10 replay 54d11b73, resolved.** A solo replay during attempt reconciliation could move main before the train decision. ReceiptFirst defers that replay through the receipt pass. A member already decided by other work still counts toward M1 unused-pass expiry.

## Enforcement follow-ups

1. **Merge-train receipts and holds.** Add `MergeTrainReceiptTransitions.Apply` as the sole transition function for receipt dispositions, hold bookkeeping and intent resolution. Route receipt saves, hold observations and release, normal landing and prepared-landing recovery through it. Add a model test that drives every non-terminal M1 state to an exit within its bound, including release and restart, interrupted preparation and suppression expiry.
2. **Cohort receipts and invalidations.** `CohortReceiptTransitions.Apply` now owns Passed and Prepared landing disposition and all intent and invalidation table updates. Pending slices cover attribution and retractions with the 30-minute unresolved disposition, reprojection lineage with the three-tick budget and repeated mismatches, pair suppression expiry, and fairness debt eligibility, tick and overtake limits.
3. **Solo baseline repair groups, checks and attribution requests.** `SoloBaselineRepairTransitions.Apply` owns writes for checks, staged execution, revision waits, repair groups and dependencies. The binding model covers bounded exits, restart and replay. The same transition type owns attribution waits and their dispositions, including a focused pass on the unmoved pair and an operator resolution on the conductor tick. M3 enforcement is complete.
4. **Pending landing admission holds.** `PendingLandingHoldTransitions.Apply` owns the receipt lifetime and reservation disposition. It validates proposals before the admission pass publishes consumed reservations. The ownership and model tests cover the writer boundary, bounded exits, retries, unchanged main, expired entry retirement and restart.
5. **Dependency waits.** `DependencyWaitTransitions.Apply` owns edge reconciliation and wait lifetime. The ownership and model tests cover the mutation boundary, landing, terminal status, abandonment, supersession, the persisted deadline, and replay.
6. **Merge-train failure attribution.** `MergeTrainAttributionTransitions.Apply` owns attribution outcome writes. The model and ownership tests cover bounded exits, prefix recovery, runner refusals and replay. Inconclusive and Unavailable outcomes use the retained hung-lane evidence described in Gap 17.

Each follow-up confirms or adjusts its proposed bounds and exercises expiry with a controlled tick or clock. Cover successful exit, timeout and replay for every applicable state. Exercise rejected transitions so deadlines cannot grant landing authority or revive a terminal binding.
7. **K19 temporary source-arm restoration.** K19S records the fence and restoration exits exercised by `WorktreeCustodyLifecycleModelTests`.
