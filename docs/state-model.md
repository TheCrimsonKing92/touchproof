# Orchestrator State Model Specification

Status: normative for implementation work after 2026-07-08.

This document resolves the current ambiguity around orchestrator state. The rule is simple: durable state is written by a small set of named state transitions, and every CLI view, conductor tick, and repair command must either call those transitions or be explicitly identified as an emergency repair.

## Decisions

| Area | Decision | Rationale |
| --- | --- | --- |
| Authority | `Goal.Status` and `TaskSpec.Status` are the authoritative persisted control states for goals and tasks. `GoalLifecycleState`, readiness stages, health labels, and loop stop summaries are read-only projections over the persisted statuses plus external facts. | The incidents came from treating projections and statuses as peers. A projection may explain why a goal is blocked or clean, but it must not become a second truth source. |
| Escalated state | Escalation is a waiting state, not a terminal state. It is represented by an open `HumanInputRequest` and `Goal.Status = WaitingForHuman`; if scoped to a task, that task is `WaitingForHuman`. The loop may stop because every active goal is terminal or waiting, but "escalated" is not a durable terminal status. | Operators can answer, dismiss, park, cancel, or supersede an escalation. Calling it terminal caused loops to stop without defining the resume transition. |
| Artifact lifecycle | `dispatch.json`, heartbeat, stdout, stderr, and exit-code files are consumed-once evidence inputs. Their normalized truth is `TaskDispatchRecord`, `TaskProcessRecord`, and `TaskVerificationRecord` in the snapshot/store. After a successful consume, files are retained only for audit and display; they must never re-drive a second state mutation unless the stored cursor/token says they have not been consumed. | Re-reading artifacts after a crash caused duplicate rewind/reconcile behavior. The store must record whether evidence was applied. |
| Concurrency | State writes use an optimistic lease token: load snapshot version, compute one transition, save only if the version is unchanged, then retry from a fresh snapshot on conflict. No writer may hold an in-memory goal across external process execution and then save over newer CLI or tick changes. | Mid-tick reconciliation and CLI verbs both need to work. Last-writer-wins is the source of lost task/goal rewinds. |
| Direct SQLite repair | SQLite repair may repair persisted fields only through documented emergency commands. Each repair must append a `GoalPolicyDecision` timeline event naming the repaired field, old value, new value, and reason. It must not silently edit status, dispatch, process, or verification records. | Repair needs to exist for operator recovery, but silent store edits are indistinguishable from corruption. |
| Landing | Landing is the only writer that may move an already verified goal through accepted post-merge completion. It writes `Goal.Status = Completed` only after acceptance/merge/dogfood-record obligations for that goal boundary have passed or been explicitly recorded as not applicable. | `Completed` must mean the orchestrator is done with the goal, not merely that all worker tasks passed. |

## Gate admission and landing stores

The [gate admission and landing state machines](gate-admission-state-machines.md) specification is normative for the merge-train, cohort and solo baseline repair stores and for pending landing admission holds. It records current transitions and identifies proposed exits and bounds for later enforcement.

## Persisted Fields And Owners

The persisted state currently appears in `GoalSnapshot`, `TaskSnapshot`, `HumanInputRequestSnapshot`, and durable auxiliary stores such as run events and dogfood log entries. This table names who may write the state in normal operation.

Canonical writer names for the fields below are closed: classifier, CLI verbs, tick reconcile, landing, and SQLite repair. Conductor actions, dispatch/start/refresh/cancel commands, API-only `run`, answer/dismiss commands, verification commands, and acceptance commands are CLI verbs for ownership purposes because they must enter the same transition kernel. "Tick reconcile" includes the conductor/tick work that observes launched processes and consumes dispatch artifacts. No other component owns a write to the persisted fields in this table.

| Field | Authoritative meaning | Allowed writers and timing |
| --- | --- | --- |
| `Goal.Status` | Operator-visible durable goal control state: `Draft`, `Active`, `WaitingForHuman`, `Parked`, `Verified`, `Completed`, `Failed`, `Cancelled`, `Superseded`. | Classifier creates `Draft` and may activate only through the task-assignment transition. CLI verbs may cancel, supersede, park, recover, retry, answer/dismiss human input, or manually verify through kernel transitions. CLI verification/acceptance verbs may set `Verified` when every task gate passes and no open human input remains. CLI verbs may set `Failed` only when the operator intentionally fails the goal and records the failure reason plus task implications in the same transaction. Tick reconcile may set `Verified` when deterministic gates pass, set `Failed` only when deterministic policy declares the goal unrecoverable, reopen stale terminal-with-dispatchable-work to `Active`, normalize premature `Completed` to `Verified`, or set waiting when it creates a human request. Landing may set `Completed`. SQLite repair only for logged emergency repair. |
| `TaskSpec.Status` | Durable task execution state: `Pending`, `Assigned`, `Running`, `WaitingForHuman`, `Completed`, `Failed`, `Cancelled`. | Classifier creates `Pending` tasks. CLI verbs assign, redelegate, report progress, retry, cancel, manually verify, or request/answer input through kernel transitions. Tick reconcile may set `Running` when recording dispatch/process, `Completed`/`Failed` after consumed exit evidence, or `Assigned` when requeueing an interrupted dispatch. SQLite repair only for logged emergency repair. Landing must not mutate task status; it reads terminal task state as an acceptance precondition and fails landing if the task set still needs a transition. |
| `Goal.Timeline` | Append-only audit log of state decisions, task events, dispatch/process evidence, verification, and repairs. | Every writer that changes a persisted goal/task/human-input field must append a same-transaction event. Tick reconcile, classifier, CLI verbs, and landing append through kernel methods. SQLite repair must append a `GoalPolicyDecision`. No writer may delete or reorder timeline entries; corrections are new entries. |
| `TaskVerificationRecord` / `LastVerification` / `VerificationHistory` | Normalized verification evidence for manual checks and dispatch exits. `VerificationHistory` is append-only; `LastVerification` points to the latest applied record or is cleared only when retry semantics intentionally make the task dispatchable again. | CLI verbs may append manual verification, API-only run verification, or clear verification during retry/requeue. Tick reconcile appends dispatch-exit verification exactly once per consumed exit artifact. Classifier may not write verification. Landing reads verification but does not create it except for documented acceptance evidence records outside task verification. SQLite repair may append only if reconstructing lost evidence from immutable logs, and must log the repair. |
| `TaskDispatchRecord` / `LastDispatch` | The latest dispatch intent for a task: worker, command, directory, model, prompt, complexity, base/result commits, sandbox facts. | CLI dispatch/start-dispatch verbs write dispatch intent, base commit, command, directory, model, prompt, complexity, and sandbox mode when a task is `Assigned`, and may fill result commit from the worker branch during explicit refresh/acceptance preparation. Tick reconcile may write the same fields only when it owns automatic dispatch/start or when consuming exit evidence that first makes result commit/sandbox outcome observable. Retry/requeue clears it to make a fresh dispatch legal. SQLite repair only for logged reconstruction. Worker launch code reports facts to CLI verbs or tick reconcile; it does not own writes. |
| `TaskProcessRecord` / `LastProcess` | The latest background process observation for a dispatch: process ids, log paths, exit path, start/complete, exit code, cancellation. | CLI start/refresh/cancel-dispatch verbs write the initial running process, explicit refresh completion/cancellation observations, and cancellation. Tick reconcile writes automatic completion/cancellation observations while reconciling owned processes. Retry/requeue clears stale process state after confirming no live owned process remains. SQLite repair only for logged reconstruction or cancellation correction. |
| `TaskExecutionRecord` / `LastExecution` | API-only in-process model execution result, not subscription dispatch evidence. | CLI API-only `run` writes when a non-file API run completes, and retry clears it. Tick dispatch/process reconcile, classifier, and landing must not write it. SQLite repair only for logged reconstruction. |
| `Task.AssignedAgentId` | Current worker identity for role assignment. | CLI activation, assignment, redelegation, and reassign commands write it. Classifier may set it only during initial task creation when the agent choice is part of intake. Tick reconcile, verification, and landing do not change it. SQLite repair only for logged emergency correction. |
| Verification plans and retry counters | Policy and retry bookkeeping for acceptance and redispatch decisions. | Classifier may set verification plans at task creation/refinement. CLI verbs may update plans, acknowledge subscription-limit reviews, retry, and clear the fields specified by retry semantics. Tick reconcile may increment empty-output and subscription-limit retry state when classifying dispatch results. Landing does not write them. SQLite repair only for logged emergency correction. |
| `HumanInputRequestSnapshot` fields | Durable escalation/wait record. Open requests are the source of waiting behavior. | CLI verbs may create requests when a spec, risk, provider, or recovery decision is needed, and answer/dismiss verbs complete them. Tick reconcile may create requests for deterministic recovery gates and may auto-answer or dismiss only requests marked auto-defaultable/dismissible by stale-wait policy. Classifier and landing do not write them. SQLite repair only for logged emergency close/reopen. |
| `Goal.RefinedSpec`, `SourceBacklogItemId`, dependencies, acceptance failure summary | Goal metadata and acceptance-gate memory. | Classifier writes refined spec, source backlog link, and dependencies. CLI acceptance/gate verbs write or clear latest acceptance failure. Tick reconcile and landing may read them but should not mutate except when tick reconcile is executing the same acceptance-gate transition. SQLite repair only for logged emergency correction. |
| Run events, lifecycle event files, dogfood log records | Secondary audit streams. They are not status authority. | Tick reconcile and landing append lifecycle/run/dogfood evidence generated by their transitions. CLI verbs append run/lifecycle evidence for explicit operator commands. Classifier may append intake/classification events. SQLite repair may rebuild or repair from authoritative snapshots when possible and must log the repair. Readers must not infer a different goal/task status from these streams. |

### Planner brief amendment waits

A human-input request with kind `PlannerBriefAmendment` and an amendment payload has the following sub-states. `PlannerBriefAmendmentWaitSpec` defines the transitions. The existing request, answer history, and revision hold supply the facts used to admit answers.

| State | Answer forms | Owning writer | Bound | Exit states | Bound escalation |
| --- | --- | --- | --- | --- | --- |
| Open | `--amendment accept`, `--amendment decline` | Human input registrar | 60 minutes from request creation | Accepted, Declined, RevisionRequested, Superseded, Expired | PlannerBriefAmendmentOpenStalled |
| Accepted | None | Answer coordinator or brief revision orchestration | None | None | None |
| Declined | None | Answer coordinator | None | None | None |
| RevisionRequested | `--amendment accept`, `--amendment decline` to replace the held disposition | Answer coordinator | 60 minutes from the recorded answer | Accepted, Declined, Superseded, Expired | PlannerBriefAmendmentRevisionPendingStalled |
| Superseded | None | Human input registrar or kernel lifecycle | None | None | None |
| Expired | None for the deadline outcome. Late explicit answers follow the persisted Open or RevisionRequested state. | Stalled-attention reconciliation | None | None | None |

The registrar creates and replaces requests. The answer coordinator writes the explicit disposition. A recorded answer with a matching revision hold enters RevisionRequested while the brief still needs revision. The revision path completes that hold after a brief change. The hold's amendment commands can replace a different disposition through the existing supersession path. The kernel can also close a wait through dismissal or parking. Bare answers are rejected for amendment waits.

A legacy request completed with a bare answer still needs an explicit disposition. Admission treats it as Open or, when a matching revision hold exists, as RevisionRequested. Before replacing the recorded answer, the coordinator reconciles any exited Planner dispatch and checks that the request has a matching hold.

A structured grant for an already accepted scope-only amendment can continue the existing grant workflow when recorded grants leave part of the approved scope pending. The grant validator checks the requested path and brief before applying the edit.

At or after either bound, stalled-attention reconciliation records the Expired outcome as a Decision item, using one correlation key per goal and escalation. The underlying request or hold keeps its lifecycle state. Answer admission derives the state from the persisted facts alone, so the explicit answer forms for Open and RevisionRequested remain available after the deadline. Reconciliation resolves the Decision item when an answer or another lifecycle change ends the stalled condition.

### Planner evidence waits

Track each prospective request by goal, criterion version and declared evidence role. A post-implementation request alone never blocks earlier work. Before a candidate exists, the first mismatch between the declared role and an operator request routes the Planner with `CriterionEvidenceOwnerMismatch`. A repeat for that criterion version requires operator adjudication.

| State | Answer forms | Writer | Bound | Exit states |
| --- | --- | --- | --- | --- |
| `Open` | Operator evidence via `attention answer` | Registrar on a Planner evidence request | 60 minutes to a named operator decision for an operator-addressed pre-candidate duty | Answered, Superseded, Retired |
| `Answered` | None | Authorized answer submission | Terminal | None |
| `Superseded` | None | Brief replacement or accepted re-plan withdrawing the request | Terminal | None |
| `Retired` | None | Terminal transition or kernel sweep | Terminal | None |

The terminal transition and sweep dismiss open Planner-identified prospective requests on Completed, Cancelled and Superseded goals and record the outcome once per request. Post-landing checks remain open for follow-up. Closed states reject every input.

This slice implements retirement and models the other decisions. Three follow-ups remain:

1. Schedule deadline checks, deliver the named decision and reconcile stalled attention. At expiry the model raises `PlannerEvidenceOpenStalled` and keeps the request open.
2. Route consistency, hold and recording decisions through the shared transition table.
3. Verify each absorbed backlog item against its own acceptance criteria.

### Unchanged-candidate hold exits

`UnchangedCandidatePolicy.Evaluate` checks for a Reviewer finding route and Developer recovery before applying the fallback hold. The rung identifies the decision, so both retry routes have action `Route`.

| State | Decision evidence | Owning writer | Bound | Exit | Bound escalation |
| --- | --- | --- | --- | --- | --- |
| Proceed (rung 0, Proceed) | `proceed` | Conductor | Immediate, no waiting bound | Continue dispatch when no prior verdict holds the candidate. | No bound escalation applies. |
| Hold (rung 1, Hold) | `unchanged-candidate` | Candidate author, operator or human adjudicator | Conductor stall threshold for an ownerless hold | Change the candidate, submit operator retry guidance for the held role or reopen it through human adjudication. | The conductor reports `ownerless-hold-stalled` at the threshold. |
| FindingRoute (rung 2, Route) | `developer-retry-new-source-finding` | `UnchangedCandidateFindingRoute` | One retry per Reviewer verdict and candidate identity | Dispatch the Developer retry (`developer-retry`) with cause `NewSourceFinding` for routed findings from a `needs-work` review. | If admission fails, escalate with `UNCHANGED_CANDIDATE_FINDING_ROUTE_FAILED` and mark the held task with `UNCHANGED_CANDIDATE_FINDING_ROUTE_ESCALATED` if present. |
| DeveloperAutomaticRetry (rung 3, Route) | `developer-automatic-retry` | `FailedGoalRecoveryRetryIssuer` | Only `ContractClarification` qualifies for automatic retry after a Developer `revision-requested` verdict. | Issue the Developer retry (`developer-retry`) with cause `ContractClarification`. | Any other non-empty recovery step returns `Escalate` with `developer-automatic-retry-failed`. |

## Authoritative State And Projections

`Goal.Status` answers "what may the orchestrator do to this goal next?" It is the control state. `TaskSpec.Status` answers the same question for an individual task.

`GoalLifecycleState` answers "where does this goal appear in the conductor lifecycle right now?" It is derived from `Goal.Status`, task statuses, `LastDispatch`, `LastProcess`, open human input, workspace facts, merge facts, dogfood-record facts, and cleanup facts. It must be recomputed on read and must not be persisted as a competing status.

When persisted control state and derived lifecycle disagree, repair the persisted control state through a named transition. Do not special-case the projection to hide the disagreement. For example, a goal with `Goal.Status = Completed` and an `Assigned` task is invalid persisted state; the repair transition is to reopen it to `Active` with a timeline event, or to cancel/supersede the task and record why.

## Legal Task Transitions

Normal task flow:

```text
Pending -> Assigned -> Running -> Completed
```

Allowed off-path transitions:

| From | To | Writer | Conditions |
| --- | --- | --- | --- |
| `Pending` | `Assigned` | Classifier or CLI verbs | A role-matched available agent is selected. |
| `Assigned` | `Running` | Tick reconcile or CLI verbs | A dispatch is recorded, or a recorded dispatch process starts. |
| `Pending` | `Cancelled` | CLI verbs | No dispatch/process exists for the task; cancellation reason is recorded. This is legal for operator stop/abandon without first assigning the task. |
| `Assigned` | `Cancelled` | CLI verbs | No owned process is live, or the dispatch intent is abandoned before process start; cancellation reason is recorded and stale dispatch intent/process fields are cleared or marked abandoned in the same transaction. |
| `Running` | `Completed` | Tick reconcile or CLI verbs | Exit/manual/API evidence passes verification and no open task-scoped human request remains. |
| `Running` | `Failed` | Tick reconcile or CLI verbs | Exit/API evidence fails, worker result has a hard blocker, or empty-output/no-evidence policy rejects success. |
| `Running` | `Cancelled` | CLI verbs | The owned process was cancelled or confirmed not live and the cancellation is recorded. |
| `Pending` / `Assigned` / `Running` | `WaitingForHuman` | CLI verbs or tick reconcile | An open task-scoped `HumanInputRequest` is created. |
| `WaitingForHuman` | `Running` | CLI verbs or tick reconcile | The task has a running process or recorded dispatch to resume. |
| `WaitingForHuman` | `Assigned` | CLI verbs or tick reconcile | No running process remains and no passing verification exists. |
| `WaitingForHuman` | `Completed` | CLI verbs or tick reconcile | A passing verification already exists and the human answer removed the last blocker. |
| `WaitingForHuman` | `Cancelled` | CLI verbs | Operator cancels the task while it is waiting; open task-scoped human requests are completed with the cancellation reason in the same transaction. |
| `Failed` / `Cancelled` / `Completed` | `Assigned` | CLI verbs or tick reconcile | No live owned process remains; latest verification/dispatch/process/execution are cleared as specified; downstream invalidation is applied when retrying upstream work. |
| `Running` | `Assigned` | Tick reconcile | The process is confirmed detached/interrupted, artifacts are not consumable, and the retry/requeue event records the evidence. |

Illegal transitions must fail fast, not silently coerce:

- `Assigned` directly to `Completed` without verification, unless an explicit manual completion command records a passing verification in the same transaction.
- `Running` to `Assigned` while a tracked process is live.
- Any retry of `WaitingForHuman` while an answer-required request remains open.
- Any task-status mutation by landing.
- Any task cancellation that leaves a live owned process running or leaves dispatch/process fields implying the task is still dispatchable/running.

## Legal Goal Transitions

Normal goal flow:

```text
Draft -> Active -> Verified -> Completed
```

Allowed off-path transitions:

| From | To | Writer | Conditions |
| --- | --- | --- | --- |
| `Draft` | `Active` | Classifier, CLI verbs, or tick reconcile | At least one task is assigned or dispatchable. |
| `Active` | `WaitingForHuman` | CLI verbs or tick reconcile | At least one open goal- or task-scoped human input request exists. |
| `WaitingForHuman` | `Active` | CLI verbs or tick reconcile | All open requests for the goal are completed and at least one task is not completed/cancelled. |
| `WaitingForHuman` | `Verified` | CLI verbs or tick reconcile | All open requests are completed and all task verification gates pass. |
| `Active` | `Verified` | CLI verbs or tick reconcile | Every task gate passes and no open human input remains. |
| `Verified` | `Completed` | Landing | Acceptance, integration, dogfood recording, and cleanup obligations have completed or been explicitly waived. |
| `Active` / `WaitingForHuman` / `Verified` | `Parked` | CLI verbs | Operator records a reason; open waits are completed with the park reason. |
| `Parked` | `Active` | CLI verbs | Operator records a resume reason and dispatchable work exists. |
| `Draft` / `Active` / `WaitingForHuman` / `Parked` / `Verified` | `Cancelled` or `Superseded` | CLI verbs | No owned process is live, or cancellation has been recorded first. |
| `Active` / `WaitingForHuman` / `Parked` / `Verified` | `Failed` | CLI verbs or tick reconcile | Operator intentionally fails the goal, or deterministic policy declares it unrecoverable; failure reason and task implications are recorded in the same transaction. |
| Any terminal-with-dispatchable-work except `Completed` after landing | `Active` | Tick reconcile or CLI verbs | A stale terminal status conflicts with non-terminal tasks; repair event records old status and reason. |
| `Completed` | `Verified` | Tick reconcile or CLI verbs | Completion was premature: task gates pass but landing/cleanup is incomplete. |

`Failed` is a goal-level terminal control state only when the operator intentionally fails the goal or a deterministic policy declares it unrecoverable. A failed task alone does not require `Goal.Status = Failed`; it may leave the goal `Active` with a repair action.

Loop stop condition: a bounded `conduct --loop` may stop when every selected goal is either durable-terminal (`Completed`, `Failed`, `Cancelled`, `Superseded`) or waiting/parked with no automatic transition available. The stop reason may say "all done or waiting"; it must not imply escalations are terminal.

## Artifact Lifecycle

Dispatch artifacts are evidence envelopes, not the source of truth:

1. `RecordTaskDispatch` persists dispatch intent before a process may start.
2. `RecordTaskProcessStarted` persists process identity and artifact paths.
3. Heartbeat/stdout/stderr/exit files may be read by refresh/reconcile while the process is running or after it exits.
4. When an exit is classified, the writer appends exactly one `TaskVerificationRecord`, updates `TaskProcessRecord.CompletedAt` and `ExitCode`, and transitions task status.
5. The writer records a consume marker in durable state. Until a dedicated marker exists, the tuple `(LastProcess.ExitCodePath, LastProcess.CompletedAt, LastVerification.Command, LastVerification.CompletedAt)` is the minimum idempotency key: if it matches, the artifact has already been consumed.
6. After consumption, artifact files remain audit material. Cleanup may delete them only after their normalized records and any bounded stdout/stderr previews or paths are durable.

Re-derivation is allowed only for display and repair. It must not create a second task transition unless the stored consume marker shows the artifact was never applied.

## Concurrency Rule

All state mutations must be serialized through optimistic snapshot versioning:

1. A writer loads the current snapshot and version.
2. It validates the transition against the state it loaded.
3. It writes the new snapshot, timeline event, and any event-store append in one transaction if the version is unchanged.
4. On conflict, it discards the computed mutation, reloads, and re-evaluates the transition from current state.

Tick reconcile must split long work into short transactions. It may record "dispatch started" before launching a process, release the lease while the process runs, and later reacquire the lease to consume exit evidence. CLI verbs use the same version rule. SQLite repair bypasses only through emergency commands that still append repair evidence.

## Incident Checks

The 2026-07-07/08 incidents should be tested against this model before implementation is accepted:

- Closed backlog items `eb71c8b8`, `64848d84`, and `a9126041` must map to either a legal transition or a logged repair, not a projection-only fix.
- Open/active incident items `c7344bf2`, `51022b21`, and `59698301` must identify the unowned field or transition they exposed and add the missing writer guard.
- Goal `694f8eae`, task `7084e833`, must not be able to double-rewind: once a dispatch exit artifact is consumed into verification/process/task status, a later tick may display it but cannot reapply it without an unconsumed marker.
- A goal with terminal `Goal.Status` and `Assigned`/`Running` tasks is invalid persisted state. The next tick or repair command must either reopen to `Active` or convert tasks to a justified terminal status in the same transaction.

## Implementation Requirements

- Add a single transition service or equivalent kernel boundary for every status write. Callers may be CLI verbs, tick reconcile, classifier, landing, or SQLite repair, but they must not each implement separate status logic.
- Make every persisted-field write produce a timeline or event-store entry in the same transaction.
- Add idempotency for dispatch artifact consumption before broadening automatic refresh/reconcile.
- Treat projections as read models. Tests should assert projections from snapshots, not write projected states back into snapshots.
- Add adversarial tests for illegal transitions, lease conflicts, stale terminal-with-work repair, waiting/escalation resume, and consumed dispatch artifacts.
