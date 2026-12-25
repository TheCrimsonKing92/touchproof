# Operator Runbook

## Console responsiveness

Owner requirement, 2026-11-10: the Doherty Threshold of **400 ms is the maximum tolerable user-visible console latency**. This is an absolute ceiling for each interaction, not an average or p95 target. It covers navigation, opening details, changing selection or project, search/filter, copy, submitting decisions/commands, manual refresh and visible state updates, including console actions that invoke typed intents. This policy establishes a product requirement; it does not claim current empirical compliance or establish a separate latency contract for the typed agent interface.

Measure from user input to the first **correct usable rendered result**, including queueing, loading and rendering. A backend response, empty shell, spinner or stale result is not completion. For visible state updates, retain the source-change/event timestamp and the first correct rendered-observation timestamp. Report discovery/polling delay separately as well as the full source-to-render delay; starting the clock at discovery must not hide earlier waiting.

Record representative cold and warm behavior, identifying the candidate, environment, dataset, interaction and observation method. Report sample count, median, p95, maximum and every observed breach of 400 ms. Do not silently discard slow observations or average them away. Improvement relative to a slow baseline does not satisfy the absolute limit. No finite sample proves a universal maximum: retain coverage and measurement limitations honestly.

Every path observed above 400 ms requires explicit remediation. Prefer eliminating avoidable work and waiting, scoped reads, reuse and correct invalidation. Preserve correctness, fresh data, selection identity, error behavior, existing CPU, memory, resource and retention requirements, deterministic gates and required review. Existing console performance work applies this ceiling alongside those requirements.

If completion within 400 ms is impossible, document the concrete constraint, affected interaction, measured attempts to reduce the delay and a reviewed workaround. Within 400 ms the workaround must provide a genuinely useful response, preserve context and keep navigation responsive while unavoidable work continues. Useful partial results, an explicit asynchronous operation with accurate progress/status, cancellation where safe and recoverable errors may support that design. An indefinite Loading message or spinner alone is unacceptable. Identify unfinished work and record actual final completion time separately; do not relabel acknowledgment as completed work or present stale data as current.

Each exception/workaround must be specific and evidence-backed, with observable UX acceptance criteria, a named owner responsible for remediation and an identified Reviewer responsible for checking the constraint, evidence and workaround. It grants no blanket exemption or automatic timeout extension. Escalate genuine product tradeoffs to the owner; routine measurements do not require escalation.

Evidence ownership when applying this policy:

- **Developer** owns implementation and cheap deterministic regression-test authoring where applicable.
- **Acceptance** runs those tests.
- **Reviewer** checks the contract and evidence, including workaround acceptance criteria.
- **Operator** owns actual interactive end-to-end measurements. Worker criteria must not require evidence only a future Operator observation can supply.

This documentation slice is verified by document review, link verification and diff review. It adds no runtime implementation, instrumentation, configuration flag, model call or heavy test suite, and requires no current measurements or future Operator evidence to accept the documentation. Existing review and acceptance gates remain intact.

<a id="provider-connections"></a>
## Provider connections

In the full-screen Windows operator console, open **Settings** and use Left or Right to reach **Provider connections**. Use Up or Down to select a profile and **c** to check it. The tab displays the last observation for each context and identifies historical worker evidence. A failed refresh appears alongside the last available observation. Press **r** to reload the configured profiles and stored evidence.

Press **s** to open the provider's native sign-in in a separate desktop window. **d** starts device-code sign-in when the installed Grok CLI advertises that option. Profiles listed under **Shared native sign-in** use the same provider credential source. For an API-key profile, follow the setup guidance shown on its row and then check the connection.

The console rechecks the selected profile when the native process exits or when you press **t** to report your return or **x** to stop waiting, whichever comes first. The native window stays open after **t** or **x** if the process is still running. The console continues monitoring it and enables sign-in for the shared credential scope after exit. Read the sign-in outcome and readiness observations separately. For example, the host CLI can report signed in while worker acceptance remains unverified.

After activating the promoted console, use a consented test account. Record a redacted desktop sign-in launched from **Provider connections**, followed by the selected row after the return check. Include the installed provider CLI versions from their version commands. Redact account details, credentials, device codes, and any other authentication material. The operator collects this evidence after landing.

## Console older than the shared store

On a newer-store read failure, goal detail loading, goal detail refresh, or the board's failed state-read row displays: "This console build is older than the shared store. You must restart the console on a current build."

The owner restarts the console on a current build. Setup does not repair a newer store. The console does not detect staleness itself. Automatic detection with a restart prompt, and routing decision detail, command handler and onboarding reads through this diagnostic, are follow-up work outside this slice.

## Atomic live task graph repair

Use the [task graph inbox contract](cli-reference.md#task-graph-repair-inbox) for insertion and ordered repair. Submission acknowledges only durable inbox intake. Poll the returned intent id until Applied or Rejected; a bare replay returns that same operation even after restart. A distinct later identical insertion needs a fresh explicit idempotency key.

Durable enqueue acknowledgment is the repair linearization point. The existing goal-scoped admission mutex covers acknowledgment and native launch authorization/ownership recording. At launch it checks both pending/claimed repair and the committed ordered graph identity bound to preparation. A rejected/expired repair releases the hold; stale preparation after a changed graph requires fresh preparation. Already-admitted work is preserved: repair cannot add predecessors to it. Repair preserves operator lifecycle holds.

Operator-owned proof for goal 21da18e8 remains pending: use an isolated disposable workspace/store, configure the controllable fixture profile from `DispatchHostLifetimeHandoffTests`, create Developer → Reviewer and park before starting its live conductor. Submit one five-role plan with the loop live and the hold intact, then release through supported lifecycle. Keep Researcher blocked in the fixture; capture native admission, stop the isolated loop through its supported stop surface, reload/restart under hold and retain graph/intent/outcome receipts before supported cleanup. Preflight the exact candidate's profile, hold/release, native admission evidence and stop contracts before dispatch. Exactly five tasks and only Researcher admitted first are required; unit tests and this procedure are not that receipt.

## Host-owned worker build requests

New Developer/Tester dispatches enroll in worker-build protocol 1 before their start gate opens. The sanctioned `Invoke-WorkerBuildCheck.ps1` adapter submits project/configuration selections to that dispatch host's local named pipe through the pre-built `worker-build-request` CLI verb behind `Request-HostWorkerBuild.ps1`. `.orchestrator-context/worker-build-channel.json` is a locator, never authorization or evidence. The host checks the connected OS peer against its owned worker job and derives goal/task/dispatch authority from canonical state. Requests cannot name an executable, store, process to stop, or lease owner.

The pre-built `submit-worker-result` CLI verb implements `scripts/Submit-WorkerResult.ps1`.

The build response reports compiler outcome/exit separately from `structural_status` and composite `verification_exit`. Repair a structural `Violation` using its canonical path/type, measurement, ceiling and repair hint during the current round, then run the sanctioned helper with a fresh request. A compiler failure skips structural evaluation with explicit `Unavailable` status: fix the compiler errors and rebuild during the current round. Candidate or policy drift also leaves structural evidence unavailable: finish the intended edits and submit a fresh request for the current candidate. For unavailable instrumentation on a new host response, report the exact diagnostic and the host/operator recovery action; do not edit unrelated source or repeatedly rebuild. Missing legacy evidence remains explicitly unavailable while preserving legacy compilation acceptance. Proven `NotApplicable` permits other repositories' builds. Compiler capacity is released before scanning; evidence custody and candidate/policy checks continue through publication. Completion structural preflight remains independent and grants no additional retry budget for unavailable instrumentation.

The pipe grants its limited client rights to the host token's logon SID, read through native `GetTokenInformation(TokenLogonSid)`. `WindowsIdentity.Groups` filters logon SIDs and cannot supply that identity. Missing or unreadable token identity fails channel creation; do not substitute a user-wide ACE. LowIL access, exclusion of pipe-instance creation rights and owned-job peer admission remain required. See the [.NET group filtering implementation](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Security.Principal.Windows/src/System/Security/Principal/WindowsIdentity.cs) and [Windows token information contract](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ne-winnt-token_information_class).

Completion-only coordinators pin one build storage root at construction and use it for result creation, origin validation and their child process environment. Recovery must supply the same configured root; a result path in another root fails origin validation. Never derive the owning root from a worker-supplied result path or accept multiple roots to bypass that check.

`status --agent` exposes optional `workerBuildInvocations` metadata only for tasks with invocation records, as the last task-row field. Tasks without records retain the ordered `number`, `status`, `role`, `description`, `agent` fields, including a null `agent` when unassigned. Populated metadata retains invocation, dispatch, candidate, phase, outcome, consumed and custody-release fields; pending records include `outcome: null`. The envelope remains `mcg.status` version 1, and a missing goal label remains null. Human output is unchanged. Durable history lives in task snapshots in the existing state database. Worker output and worker-editable receipts do not certify protocol-1 builds. Pre-protocol dispatches retain their existing legacy receipt limits; completion-only operations retain `WorkerNotRunning` and their separate identity.

The phases are Requested, Authorized, WaitingForCustody, CustodyAcquired, WaitingForBuildSlot, BuildSlotAcquired, PreparingLaunch, ChildRegistered, CompilerStarted and Completed. Custody is the existing goal-evidence lease; build capacity is the ordinary first-free byte-range slot lock. They are separate observations. The canonical dispatch process record pins the host PID, start time and image path; authorization and consumption reject a missing or mismatched identity component. The host registers suspended child PID/start/image before resume, verifies current dispatch admission and candidate/scope again at resume and completion, and records terminal state before acknowledging the adapter. LowIL compiler token integrity and the process object's Low mandatory label with NoWriteUp/NoReadUp (NWNR) policy are set and independently read back through the original owned suspended-process handle before any candidate code runs; compiler environment selection omits provider credentials.

Integrity preparation changes only the owned compiler token and process mandatory label. A label API failure or inconsistent readback prevents resume and follows the existing owned-job termination and host terminal-outcome path. A Low token paired with a Medium/NWNR process object denies ordinary self-process queries; lowering the token alone is insufficient. The Medium host, parent process, repository and trusted receipt protections retain their existing policy. Same-user Low peers can obtain handles to the Low process object subject to its existing DACL; NWNR is not isolation between peers at the same integrity level. Acceptance must verify the native Medium-host path, successful Low compilation, both label readbacks, existing write-up and Medium-parent protections, failure cleanup and managed host-death recovery on the changed candidate. The toy diagnostic probe does not satisfy these obligations. See the Windows [mandatory-label policy](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-system_mandatory_label_ace) and [handle-based label update contract](https://learn.microsoft.com/en-us/windows/win32/api/aclapi/nf-aclapi-setsecurityinfo).

Compiler `TEMP`/`TMP` stays invocation-specific under the owning goal's artifacts directory (`tmp/<invocation>`), alongside the logs rather than beneath them. MSBuild adds a user directory and generated batch filename for `Exec`; a batch path beyond the limit accepted by `cmd.exe` can fail before its command starts. Integration fixture diagnostics retain the first error/exception from a bounded prefix scan as well as the output tail. These diagnostics explain failures and never authorize or classify a build. See the [retry investigation](diagnosis/35bcb7de-worker-build-retry.md) for the path control and remaining LowIL evidence gap.

| Outcome | Host observation |
| --- | --- |
| Success | Every scoped build process exited zero; candidate/scope still match |
| CompilerFailure | An owned, resumed build process exited nonzero |
| CapacityBeforeStart | Build-slot acquisition ended without acquiring a slot or launching a compiler |
| TimeoutAfterStart | Host deadline fired after an observed owned compiler start |
| Cancelled | Worker lifetime or operator authorization ended; owned termination confirmed |
| StaleCandidate | Candidate content or scope no longer matches the invocation |
| Interrupted / ApparatusFailure | Launch, supervision or reconciliation could not establish a build verdict |

An adapter disconnect is transport loss: the host retains supervision through its deadline or worker exit. Reusing an idempotency key with the same immutable payload returns the existing invocation; changing that payload rejects it. Terminal invocations never relaunch. Consumption checks the current canonical dispatch, candidate and project coverage and records application once. A stale snapshot cannot erase a host observation or clear consumption.

The host records `BuildSlotAcquired` immediately after acquiring ordinary build capacity, before filesystem/LowIL preparation or launch. A deadline in that preparation window is `Interrupted`, never `CapacityBeforeStart`; the latter rejects any recorded slot acquisition. Worker-build dispatch identity excludes provider session metadata learned or updated by heartbeat, while retaining goal, task, dispatch time, worker, directory and command binding at enrollment, launch and consumption. The shared dispatch identity used by other paths is unchanged.

After dispatch-host death, normal exited-dispatch reconciliation checks the recorded process identities, confirms children are terminal, records Interrupted (or attributable operator cancellation), and releases only the matching custody owner. Unknown liveness retains the obligation and custody; investigate the exact recorded identities using `repo-process-info` before recovery. Do not force-unlock, rewrite receipts, or repeat a worker build to hide an unresolved invocation. Recovery-count and checkpoint limits are unchanged.

Source trace from dispatch to build evidence. `GoalDispatchOperationsStart` calls `BackgroundDispatchRunner.TryStartLatestDispatch` to enroll and transport `WorkerBuildHostReference`. `Program` calls `DispatchProcessHost.Run` to install `WorkerBuildRequestHost`, and `WorkerBuildRequestChannel.ServeAsync` admits OS peers. `WorkerBuildRequestHost.Execute` owns custody, ordinary slots, and suspended child registration and resume. It durably appends each invocation transition to `WorkerBuildInvocationJournal`. During `ReconcileOutstanding`, `Consume`, and exited-dispatch reconciliation, the tick uses `WorkerBuildInvocationJournalApplier` to replay records through `WorkerBuildInvocationOperations.Store` with expected-version transactions. `Consume` then validates evidence applicability. Worker exit closes the channel, and `CancelLatestProcess` and `ExitedDispatchReconciliationExecutor` reconcile host-death obligations. `TaskSpec` and snapshot merging preserve monotonic invocation history independently of worker-attempt progress.

`state.db.acceptance-leases.sqlite` is the source of truth for acceptance-lease custody. The detached build host claims and releases leases through `GoalEvidenceOperationCoordinator` and `ReconcileSweepRemediationStore` without writing to `state.db`. The conductor tick applies the host's journal to `state.db`. Stop and drain all expand-phase processes before starting a contract-phase build. See the [acceptance lease custody design](acceptance-lease-custody-design.md).

Acceptance must execute `WorkerBuildRequestIntegrationTests`, `WorkerBuildRequestAuthorityTests`, `WorkerBuildRequestRecoveryTests`, the existing completion/legacy/slot compatibility selections, the [authority negative control](negative-controls/35bcb7de-worker-build-authority.md), and normal full acceptance. Independent cross-family implementation review remains required. Post-activation organic observation remains pending in backlog `ebd739048ebd470ba03e71893df1d5b3`; fixture evidence cannot close it. The historical `ce387eac` timeout cause remains undetermined.

On a new Windows host, run `.\mcg-orchestrator.cmd host-exclusions --apply` once from an elevated PowerShell as the same user account that runs the orchestrator. Run `host-exclusions` without a switch to inspect the required roots first; it changes nothing. New orchestrator roots must be created through `OrchestratorTempRoot`, `DotnetBuildEnvironmentManager` root resolution, `TempRootJanitor` low-integrity root resolution, or the `GoalAcceptanceVerifier` root-name members and included by `HostScanExclusionRoots`, so this verb lists the roots that the creating code owns.

Build new operator and worker tooling in .NET. Extend an existing C# tool when it owns the operation. For example, the pinned worker-tools command `wt read` already reads multiple source ranges under one shared cap. Existing PowerShell wrappers are available to run existing workflows. Put new capabilities in the native tool or orchestrator CLI. Do not introduce a Python installation requirement for repository users.

The `scripts/Invoke-OrchestratorCommand.ps1` helper requires an explicit prebuilt `-AppDll`. Foreground commands without `-AppDll` exit nonzero with one line directing the operator to `mcg-orchestrator.cmd`.

Launcher calls that omit cache selection retain the existing default cache. Launcher callers may supply `--runtime-cache-root <absolute-path>` once, before the native command; the resolver accepts `-CacheRoot <absolute-path>`. Relative, drive-relative, empty and malformed roots, missing values and duplicate prefix options are refused. Explicit roots may live outside the repository.

**If you are a new AI instance about to operate this orchestrator, read this first.** It is the canonical guide for *driving, observing, and recovering* goals. At session start, read the [operator lessons](cli-reference.md#operator-lessons) for the applicable scope; record new situation-to-rule lessons with evidence in that store. It supersedes the older "Core Loop" in `docs/cli-reference.md` (manual verbs) and the manual sequence in `.agents/skills/orchestrator-dogfood/SKILL.md` — those are fallbacks, not the default path.

Most commands below are shown through the launcher: `.\mcg-orchestrator.cmd <command> ...` (or `./mcg-orchestrator.cmd` from a POSIX shell). For Codex/operator foreground CLI calls, use `.\mcg-orchestrator.cmd <orchestrator-args...>`; `scripts/Invoke-OrchestratorCommand.ps1` requires an explicit prebuilt `-AppDll`. For other checked-in helper scripts, prefer `.\scripts\Invoke-RepoScript.ps1 <repo-relative-script.ps1> ...`; for source windows, use `.\scripts\Invoke-RepoScript.ps1 scripts\Show-RepoFileSlice.ps1 <path> <start> <count>` instead of PowerShell pipelines. For compact monitoring, use `.\scripts\Invoke-RepoScript.ps1 scripts\Get-OrchestratorSnapshot.ps1 -GoalPrefix <goal1> <goal2>`; for SQLite store reads/repairs, use `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-OrchestratorSqliteTool.ps1 ...`. In human-facing status boards and transition updates, lead with a short meaningful goal description and put the goal prefix in parentheses; never make the operator decode a stream of bare hashes. Never run the bare launcher with no command — it opens an interactive REPL that holds build-output locks.

For attention monitoring, use `attention list --summary --json` (or `attention list --json --summary`). Its `mcg.attention-summary` version 1 envelope retains every selected wait, collaboration item, provider hold, and owner-question hold, while omitting `gateEvidence` and declaring top-level `omittedSections:["gateEvidence"]`. Omission does not mean there is no gate evidence; use ordinary `attention list --json` for that section. The supported SQLite projection skips gate-obligation deserialization and projection, reducing gate work and payload. Provider policy still needs history/archive reads, and selected actionable owners still load through the existing path. Legacy repositories may load their existing kernel before skipping gate-row projection; they do not provide the SQLite optimization. This view introduces no row cap and guarantees neither elimination of historical scans nor a wall-clock speedup.

To monitor with a prepared runtime, use `.\scripts\Invoke-RepoScript.ps1 scripts\Get-OrchestratorSnapshot.ps1 -AppDll 'C:\prepared runtime\Mcg.AgentOrchestrator.App.dll' -GoalPrefix <goal1> <goal2>`; `Get-RepoProcessInfo.ps1` also accepts `-AppDll`. The selected existing file is resolved literally relative to the caller's filesystem location and used for both process inventory and bounded goal-status queries, through `MCG_ORCHESTRATOR_DOTNET_PATH` when configured. Explicit invalid or unsupported selections report unavailable results and retain available partial data without substituting another runtime. This opt-in bypasses main-app freshness resolution and launcher/build fallback only: the Active Goals SQLite helper retains its own behavior and may still build its helper. Omitting `-AppDll` preserves default behavior.

On a clean checkout, a read-only launcher may report that its current artifact and no-restore build assets are unavailable. Establish that availability prerequisite while online with `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-PackageBootstrap.ps1`, then retry the read. The bootstrap restore disables auditing only for that one asset-recovery invocation. Run the separate fail-closed vulnerability audit with `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-PackageAudit.ps1`; if that audit fails after writing error-bearing assets, rerun bootstrap before routine reads. Both online commands access configured package sources and can update NuGet's user cache; routine read-only helpers never invoke either one themselves.

For exact process ownership, command-line, or lineage inspection, use `.\scripts\Invoke-RepoScript.ps1 scripts\Get-RepoProcessInfo.ps1 -Id <pid> -IncludeChildren` (optionally `-Newest <n>`). It replaces ad-hoc `Get-CimInstance` and inline process-tree snippets. Keep every Codex harness command shell-plain and single-purpose: do not join commands with `;`, `|`, or `&`, and do not construct PID lists with comma expressions. Those forms are evaluated as separate or unmatched permission segments and cause avoidable approval prompts or sandbox routing. When an operation needs compound logic, put it in or extend a checked-in repo-bounded helper, then invoke that helper through `Invoke-RepoScript.ps1`.

Before console or terminal cleanup, follow [Console host ownership before cleanup](#console-host-ownership-before-cleanup) and run the attribution helper.

**Codex harness timeout floor:** distinguish the outer shell/tool budget from an orchestrator operation's own timeout. Give `Get-OrchestratorSnapshot.ps1` at least **120 seconds**, even for a bounded goal list; give ordinary foreground status/backlog reads at least **60 seconds**. For a helper that waits, builds, tests, or runs acceptance, set the outer budget to the helper's documented/internal maximum plus at least 30 seconds of startup and result-reconciliation margin. If a tool call yields a running cell, resume that cell with the same remaining budget instead of starting the command again. An outer timeout means the result was not collected; it is not evidence that the underlying operation failed or stalled.

---

<a id="landing-progress-discipline"></a>
## Landing progress discipline

For implementation dogfood, measure progress by accepted changes reaching `main` with required evidence. Worker completions, review rounds, diagnostics, and busy acceptance slots are intermediate work. They do not establish that the landing pipeline works. Keep the priority order: reliability and stability, landing throughput, then token efficiency without weakening quality.

**Reassess before another correction or full gate run when the same blocker recurs, when separate goals fail each other's repaired tests, or when completed work accumulates without landings.** Do not wait days for this pattern to resolve itself. Inspect current main, exact candidate commits, individual failed tests and retained receipts, and live operation handles. A long-running operation that is demonstrably advancing is a verified wait; an expired observation window is not permission to restart it.

1. **Find the shared landing constraint and give it an owner.** Record the next landing candidate, each exact blocking failure, when it was first observed, and the next discriminating experiment or repair. Use existing backlog items and goal records; keep durable evidence out of scratch files. Separate product defects, test defects, evidence-ownership defects, and unresolved mechanisms. A shared check name or concurrent execution does not prove common cause or baseline attribution.
2. **Stop feeding a blocked landing path.** Pause unrelated new intake and expansion of existing rearchitecture work while repairing the shared constraint. The pause is temporary and scoped. Name the blocker it serves, and lift the pause when that blocker resolves. It never becomes a standing intake freeze, and it never overrides an owner's current request to fill the board. Continue independent repairs that can unblock landing, and preserve useful in-flight work. Do not serialize everything or kill healthy workers merely to reduce the queue. Increase parallelism only where it can increase accepted throughput; workers cannot compensate for a broken gate or a saturated serial phase.
3. **Integrate dependent repairs before paying for acceptance again.** If A's gate fails the defect repaired by B and B's gate fails the defect repaired by A, validate a combined candidate in an isolated workspace. Give one goal explicit ownership of the integration scope, obtain cross-family review of the combined diff, and bind execution evidence to that candidate. Record which of the other goal's obligations are superseded and which remain open to prevent duplicate or divergent landings. Parent approvals and test receipts do not prove the merged tree. Remaining failures still block according to the normal acceptance policy; combining fixes is not a waiver.
4. **Repair impossible evidence ownership instead of recycling workers.** Use the role capability matrix to distinguish worker-verifiable criteria from acceptance execution, operator observation, and context-packaging obligations. A reviewer cannot produce acceptance evidence when acceptance itself waits for that reviewer. Keep those obligations pending and enforceable at their actual owner; do not drop criteria, invent evidence, or mark the goal passed to escape the cycle. A bounded, evidence-backed operator recovery is an interim measure, not a substitute for fixing the ownership rule.
5. **Exercise judgment over cross-family review.** Require consequential findings to identify the violated requirement, concrete evidence, and what would resolve the finding. Challenge incorrect claims with source or execution evidence. Preserve legitimate blockers, but do not automatically promote advisories or reviewer preferences into mandatory correction rounds. Required cross-family review remains required. Record disputed blocking findings and the evidence-backed rebuttal in the existing review or goal record; resolve them through the normal review, operator, or escalation authority rather than silently downgrading them. Before another round, identify what new evidence or changed source makes it useful; repeated agreement or reworded feedback is not new verification.
6. **Make each expensive run answer a changed question.** Reproduce narrowly, repair, then run the required acceptance scope on the candidate intended to land. Do not knowingly repeat an unchanged doomed full gate. Deferring a rerun leaves acceptance failed or pending; it never credits an unrun candidate as passed or bypasses required acceptance. Preserve failures and retries, and distinguish a diagnostic improvement from a repair of the diagnosed defect. Record known failures before integration validation, but do not automatically label them inherited, or new failures candidate-caused: causal attribution still requires discriminating evidence. Never remove assertions, weaken gates, or reduce the requested scope just to obtain green results.

At each meaningful operator checkpoint, report what reached main since the previous checkpoint, the next landing candidate, the oldest unresolved landing blocker and its age, and the action that can resolve it. If nothing landed, say so and distinguish new decision-changing evidence from repeated observation. Resume broader intake when the shared landing constraint is demonstrably resolved and the pipeline can accept changes; a locally green test or a larger review queue is not that demonstration.

This discipline comes from the September 2026 dogfood failure: completed branches accumulated behind reciprocal test failures and acceptance-owned criteria rejected at review, while the driving agent spent rounds improving diagnostics and expanding work. The lesson is to restore the landing path and its ownership rules, not to count activity as delivery.

<a id="token-efficiency"></a>
## Token efficiency

This contract applies to Codex, Claude and every orchestrated role, including drivers and reviewers. Reduce total attributable tokens per accepted landing, including driver work, delegated review, retries and corrections, without degrading results, outputs, correctness, safety or evidence quality. Smaller prompts are not success when they cause more work. Preserve existing ownership, permissions, independent review and deterministic gates.

- **Account accurately.** Character counts are a context-size proxy, never billed tokens. Missing usage is unknown, not zero. Preserve cached/fresh and reasoning/output overlap semantics; do not double count overlapping usage. Lower cost does not establish correctness.
- **Expand evidence progressively.** Read compact current state first, then relevant evidence. Keep full required plans, criteria, unresolved findings, negative evidence and owner decisions accessible within existing permissions. Never silently truncate required information or promote historical claims to current authority.
- **Bound investigations and commands.** Inspect the command contract before an unfamiliar invocation. Narrow paths, patterns and output before execution; avoid repeated broad surveys, full-file/tool dumps and rereading resolved history without changed evidence. Before retrying, identify what changed. Finish bounded investigations and retain a compact checkpoint before switching work.
- **Keep handoffs current.** Carry one authoritative current contract, explicit owners, live findings, exact candidate identities and evidence locations. Keep stable shared instructions concise in this canonical home, linked from both harness entry points; reference them instead of duplicating a growing policy appendix in each brief.
- **Package independent review.** Give reviewers scoped requirements, candidate identities, live findings and evidence locations with access to the full required evidence. Ask them to assess requirements independently, without asking them to confirm a preferred verdict. Preserve required cross-family review and the normal review and acceptance path.
- **Use the appropriate mechanism.** Prefer deterministic receipt validation, routing and packaging for mechanical work; use models for design, interpretation and substantive review.
- **Compare quality before changing workflow.** Do not globally lower model effort, downgrade models, remove roles, weaken tests or relax acceptance to save tokens. Model/effort or workflow changes require a bounded comparison of token measurements alongside first-attempt success, correction rounds, escaped defects and operator interventions. This documentation policy requires no live benchmark, operator observation or new persistent owner-evidence hold before landing.
- **Own intake.** Always assign an epic before dispatch and verify membership after creation.

<a id="driver-takeover"></a>
## Driver takeover and stale owner instructions

A driving period starts when the owner tells a driver to begin driving, and it ends at the next handoff. Owner instructions about intake, pacing, scope or winding down apply only to the period in which they were given.

- **Expire at handoff.** At takeover, prefer a fresh driver session. Treat any intake or pacing instruction remembered from an earlier period, including one replayed into a compacted context, as expired. If it might still apply, confirm it with the owner before obeying it.
- **Conflicts stop the driver.** If a remembered instruction conflicts with a current owner request, for example "wind down intake" against "refill the board", state the conflict and ask which applies. Do not keep following the older instruction while the board drains.
- **Do not write restrictions into briefs.** Never copy an intake restriction into goal briefs or backlog items ("eligible under wind-down guidance"). A restriction belongs to the driver's current instructions, not to the work.

This rule comes from the October 12-14, 2026 driving window. A month-old September instruction to wind down intake was replayed through about 34 context compactions and obeyed despite current requests to fill the board. Accepted landings fell from about 69 a day to about 18 (`docs/triage/driving-audit-2026-10-13.md`, plus the 2026-10-14 independent analyses).

<a id="driver-context-threshold"></a>
### Fresh driver session at a context threshold

- **Check per-call context.** At takeover and at each existing driver checkpoint, check before starting another unit of driver work. For the session being checked, apply `driver-usage register` and `driver-usage collect` as described in [Driver token accounting](driver-token-accounting.md) so the report includes the latest available usage. Run `driver-usage report` for the driving `--context` over a short `--from` and `--to` interval covering the latest calls. Read that session's `Context per call` line. Use its printed `target` (400000 tokens by default). If you need a different target, record it and pass `--context-target`.
- **Restart on a measured exceedance.** If `median` is strictly greater than `target`, or `above-target` is positive (`max` is strictly greater than `target` for the recent interval), write the handoff and start a fresh driver session before continuing. Treat `unknown` values and segments counted by `unknown-segments` as unmeasured. Act on a measured exceedance even when coverage is incomplete. When the report says `not reported` for the surface, follow the usual takeover preference for a fresh session.
- **Carry only the handoff file.** Before restarting, write `driver-handoff.md` outside the repository worktree. Follow **Keep handoffs current** in [Token efficiency](#token-efficiency) and list every open owner decision as unresolved. In the fresh session, use that file as the only carried state and read the current repository instructions. Apply the [takeover expiry rule](#driver-takeover) to remembered owner instructions, including pacing instructions. Keep all acceptance requirements in force through the restart.
- **Compare equal windows around adoption.** Before adopting the rule, record the adoption time, one fixed window duration, the report `--context`, and the target. Compare the window ending at adoption with the equal window starting at adoption, using the same context and target. Record the `--from` and `--to` bounds for each window. Use the same direct token measures from `driver-usage report` in both windows. Show the measures, raw totals, and the report's accepted landing count for its sessions. Divide each total by that window's count to show driver usage per accepted landing. Mark the ratio unavailable when the count is zero and retain any unknown usage and coverage limitations. Alongside the ratios, use consistent definitions and available operator records to show separate counts of owner corrections, undelivered events, and stalled goals. Include the quality measures in **Compare quality before changing workflow** in [Token efficiency](#token-efficiency).

<a id="bias-for-action"></a>
## Act first; ask only for what is the owner's to decide

A driver's default is to act and then show the evidence. Reporting that something could be done is not progress.

- **Act on reversible work.** File the defect, route the worker, answer the clarification, re-gate, refill the board. Do these without asking, then report what was done and what it showed.
- **Ask only for owner-only decisions.** These are: waivers and anything that weakens acceptance, spend or a new capability, irreversible or outward-facing actions, and a change to a standing owner instruction. When asking, bring a recommendation and the evidence for it, so the owner can decide in one reply.
- **Never invent an approval gate.** Do not record a stop rule, deferral or restriction of your own and then wait on it. If a rule you wrote is blocking useful work, drop it and say so. If you believe a stop really needs the owner, say so before stopping, not after the work has sat.
- **A measurement ends in a decision.** Do not report a result as "awaiting owner review". Report what it means, what you recommend, and what you have already started on the strength of it.
- **A driver note is not an owner decision.** Acknowledging a stalled-epic notice, or writing "driver decision" on an epic, does not change what the owner asked for. Record what you did. Do not record a policy.
- **One report per outcome.** Do not notify for "no change". Report when something landed, failed, needs the owner, or changed the plan.

This rule comes from the November 9-11, 2026 driving window. The owner corrected the driver repeatedly: "Do it bro, bias toward action over just reporting"; "you didn't give me anything with which to make a decision on impact selection"; "that restriction is wrong because you need to keep working on it". He also had to point out open decisions and clarifications the driver had not surfaced. Earlier, on 2026-11-05: "Come *on* man, why wouldn't I want you to file fixes for those defects?"

## Record discovered problems when found

Dogfood includes discovering defects and deficiencies, not just finishing the current goal. **Record a discovered problem in the canonical backlog when found; do not wait for a landing or goal boundary.**

1. Check `backlog-list` and `backlog-show` for an equivalent item. Update that item with new evidence rather than filing a duplicate; otherwise use `backlog-add`.
2. Associate the item with the appropriate structured epic. Include the observable problem, exact reproduction or evidence reference, affected behavior, and the outcome a fix must achieve. Keep an undetermined cause explicitly undetermined; do not turn a hypothesis into a durable diagnosis.
3. Keep filing separate from active intake. Recording an issue does not authorize widening the active queue. Apply the landing progress discipline and current intake policy when deciding whether to start its fix; preserve critical correctness priority.
4. Close the item only when its covered scope has been delivered and verified. A workaround, diagnosis, or filed follow-up does not establish that the defect is fixed.

## 1. Golden path (conductor-first)

The conductor drives a goal through its **entire** lifecycle. You almost never call the manual verbs.

```
# 1. Create an ordinary implementation goal
mcg-orchestrator.cmd goal "<objective>" --request-key <unique-operator-key>       # Planner + Researcher + Developer + Tester + Reviewer
mcg-orchestrator.cmd goal --brief-file <path> --request-key <unique-operator-key> # long objective via throwaway file (then delete the file)

# Explicit exception only: genuinely mechanical low-risk work, or direct operator instruction
mcg-orchestrator.cmd simple-goal "<objective>" --request-key <unique-operator-key> # single Developer task

# 2. (If the refiner raised clarifications) clear them so the goal can flow
mcg-orchestrator.cmd attention dismiss <goal-prefix>    # proceed with the brief as written

# 3. Drive it (and every other active goal) to landing
mcg-orchestrator.cmd conduct --loop --watch --policy Permissive --poll-seconds 15 --max-duration 5400

# 4. Observe
mcg-orchestrator.cmd next <goal-prefix> --full          # one-shot full inspection
```

### Cost goals: outcome metric

A brief is a cost brief when its source backlog item directly belongs to an epic whose id begins with `79801150`, has the complete tag `cost` (case-insensitive), or the brief has a case-sensitive line beginning `Expected effect` with no indentation or markup. Cost briefs must use an `## Outcome metric` section to declare at least one listed metric or use the `none` form below.

```text
## Outcome metric
metric: selection-milliseconds; direction: decrease; target: 20%; window: 5 gates
```

The line format is `metric: <name>; direction: decrease|increase; target: <value or percent>; window: <N gates>`. Targets are signed or unsigned decimal numbers, optionally followed by `%`; the window is a positive integer, optionally followed by `gate` or `gates`. Multiple metric lines are allowed and every line must be valid. Fenced examples do not count as declarations.

The closed metric names are:

- `selection-milliseconds`: selection duration recorded in the selected-execution record.
- `executed-class-count`: executed classes recorded in the selected-execution record.
- `gate-test-cpu-seconds`: test CPU recorded in the launch-lock class CPU ledger.
- `full-gate-rate`: rate derived from full-gate reasons in selected-execution records.
- `process-launches`: launches recorded in the launch-lock summary.

When no listed metric measures what the goal changes, declare `metric: none; reason: <text>` as the only metric line in the section. The reason must be nonblank and contain no semicolons. The declaration allows only the `metric` and `reason` fields. Filing records no baseline or outcome for this declaration and produces no verdict.

Author draft validation and plain `goal --brief-file` / `goal --text-file` filings apply `cost-goal-outcome-metric`. A failure prints the defect and creates no goal. Supply `--override-draft-checks <reason>` with a nonblank reason to file despite that check's failure; the `cost-goal-outcome-metric-override` conduct event records the reason, failed check and source before creation. If the audit write fails, filing stops. Passing briefs produce no override event. Baseline storage and judging the declared outcome after landing are follow-up slices.

For ordinary implementation goals, use `goal`: the normal dogfood pipeline is the Scout flow through Planner, Developer, Tester, and Reviewer; Scout is the only multi-role intake, and goals created earlier with a Researcher task still run. `simple-goal` is an explicit exception for genuinely mechanical, low-risk work or direct operator instruction. It is not a throughput shortcut, and narrow backlog items still use `goal` unless they meet that exception.

Supply a fresh `--request-key` for each intended creation. If the foreground caller times out, do not invent a new key: run `goal-intake-status <request-key>` or repeat the exact original command with the same key. The receipt state distinguishes `still-committing`, `created`, and `failed`; a terminal `created` replay returns the original goal, while reuse with different effectful inputs fails with `GOAL_INTAKE_PAYLOAD_CONFLICT`. Identical unkeyed objectives remain separate goals by design.

Set [hard dependency links](cli-reference.md#goal-dependencies) at goal creation, before starting dispatch, so dependent work waits for its prerequisites. Adding a link does not interrupt a worker already in flight.

Before writing the objective or its acceptance criteria, assign every criterion to an evidence owner using
[`role-capability-matrix.md`](role-capability-matrix.md). Put full-suite/gate evidence in acceptance,
post-landing observation with the operator, and cross-goal receipts in context-packaging instead of asking a
worker role to produce evidence outside its enforced boundary.

When a goal deliberately removes tests, declare every removed discovered identity as its own acceptance
bullet using `test-removal: Namespace.TestClass.TestMethod`. The acceptance gate credits only declarations
corroborated as present on main and absent from the candidate, and the tamper guard additionally requires
the named method to be removed by the test-file diff. Code tokens in ordinary criterion prose never create
pattern-presence or pattern-absence checks; those checks must come from an explicit structured manifest.

`conduct --loop` runs `ConductorBatchLoop`: each tick advances every eligible goal one policy-gated step through its state machine, creates worktrees, dispatches workers, waits on them, runs the acceptance suite against the worktree, applies the change-risk gate, fast-forward-merges into `main`, records the dogfood entry in SQLite, and removes the worktree. The loop ends on its own when all goals are done or escalated (`LOOP_STOP reason=all-done-or-escalated`). A landing that changes conductor/verifier/gate/build/dispatch infrastructure triggers self-relaunch by default: the loop stops admissions, drains workers, and delegates the build, self-check, and handoff to its continuity supervisor. Set `MCG_ORCHESTRATOR_SELF_RELAUNCH_ENABLED=false` (or `0`) before starting the loop to disable it. The supervisor retains the prior staged build until the new build reports `LOOP_START` and completes `MCG_ORCHESTRATOR_ACTIVATION_HEALTHY_TICKS` ticks (default 3, minimum 1). It restores the prior build on an early exit, missing `LOOP_START`, or stalled ticks only when its observed store inventory remains compatible, and records `activation/reverted`; the same failed HEAD is suppressed until HEAD advances. A successor that exits nonzero before readiness without a deliberate stop is retried once per HEAD after 60 seconds before reverting. If the restored build also fails, `activation/failed-both` requires operator attention. This fallback requires the normal supervisor restage setting to remain enabled. The separate bounded-run successor handoff runs when `--max-duration` is reached while active work remains and, by default, builds and self-checks a content-addressed successor from repository HEAD before launching it.

You do **not** need `workspace create`, `subscription-dispatch`, `start-dispatch`, `refresh-dispatch`, or `accept` by hand. A single non-loop `conduct <goal-prefix>` advances exactly one step (useful for stepping/inspection).

### `conduct` flags
| flag | meaning |
|---|---|
| `--loop` | run continuously, advancing all eligible goals each tick |
| `--watch` | sleep between ticks while goals are held (workers running) |
| `--policy <P>` | autonomy policy: `Conservative` (default) \| `Permissive` \| `Manual` |
| `--poll-seconds <n>` | seconds between ticks (15 is fine) |
| `--max-duration <s>` / `--max-iterations <n>` | bound the run |
| `--daemon` | persistent mode for controlled active-goal intake; stays alive on an empty backlog and picks up goals submitted after the loop starts |

Use `mcg-orchestrator.cmd conductor stop --drain` to stop admission and let the loop reconcile in-flight dispatches and gates before exiting. The request writes `.conduct-drain` alongside the plain-stop file. The loop reports unfinished identities in `LOOP_DRAIN` and ends with `LOOP_DRAINED` naming the count and identities it waited for. The timeout begins when the loop first observes the request and defaults to 1800 seconds. Set a positive finite duration with `--drain-timeout-seconds <n>`. On timeout, `LOOP_STOP reason=drain-timeout` includes `fallback=detach` and identifies the unfinished work. A passed gate receipt is available for landing after restart.

Use `mcg-orchestrator.cmd conductor stop` for an immediate detach at the next stop check. It creates `.conduct-stop` and takes precedence during a drain. The loop persists the detached state and exits, leaving successfully detached work for a successor to reconcile. If detachment fails, the loop cancels the dispatch so it can be requeued. Ctrl-C terminates without the detach checkpoint because the conduct-loop path has no `Console.CancelKeyPress` handler.

Check the owner with `mcg-orchestrator.cmd conductor status`. The drain request remains on disk after exit. Remove the drain file at the path printed by the command before starting a loop that should admit work. Deleting or rewriting the file during a drain leaves the active drain and deadline in effect. `conductor start --clear-stop` clears the plain-stop file only.

A `.conduct-stop` already on disk blocks board pickup only. A `conduct <goal> --watch` started with that file present reports once that it is ignoring the file for the named goal. Run the watch with the file in place. Creating or rewriting it after the watch starts still stops the watch through the detach procedure above. `conductor stop` leaves an existing file as it is, so rewrite the file to send a new stop request while it remains present.

A named-goal watch also ignores a drain file already present at startup. Creating or rewriting the drain file after the watch starts requests a drain for that watch.

`mcg-orchestrator.cmd conductor setup` preflights every versioned registered store and numbered state migration before creating or upgrading any store. Current schemas are repeatable with an active conductor. Forward migrations acquire the existing conductor lease and require a quiet workspace; an active owner prevents them. `conductor start` performs setup before launching the same managed App runtime; a setup error prevents launch.
While a conductor is live, a pending-upgrade refusal prints each pending store's path and recorded and required versions plus the `conductor setup --plan` / `conductor stop` / `conductor setup` / `conductor start --clear-stop` sequence; intent and backlog writes still go through when their own stores are current.

### Explicit workspace binding and schema transitions

The App DLL location selects executable code, not the workspace. Global `--repository-root <absolute-path>` selects the existing resolver's root; `--expected-state-directory <absolute-path>` asserts its final database directory after project, tenant and relocation selection. `--disposable-fixture` requires both paths and rejects a conflicting inherited root/project/tenant selector, a persisted project redirect, a state-directory mismatch or filesystem alias before writable startup. A correctly bound invocation can run from another CWD. Existing production environment/project/tenant selectors remain supported without fixture intent.

Use a built candidate explicitly for disposable work. The foreground and detached script parameters are `-AppDll`, `-RepositoryRoot`, `-ExpectedStateDirectory`, and `-DisposableFixture`. Bound launchers require an explicit prebuilt `-AppDll` and refuse its omission before invoking a host or creating artifacts; prepare and select the compatible runtime first. Unbound default invocations retain the normal launcher freshness/build path. Both managed launchers honor `MCG_ORCHESTRATOR_DOTNET_PATH`; detached preflight uses the same host as its child. Detached launchers ask that actual App to resolve and validate the binding before creating logs or `last-drive.json`, and place these outputs in its verified state directory. The child repeats validation before startup.

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-OrchestratorCommand.ps1 -AppDll <absolute-candidate-App.dll> -RepositoryRoot <absolute-fixture-root> -ExpectedStateDirectory <absolute-fixture-state-directory> -DisposableFixture conductor setup --plan
.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-OrchestratorCommand.ps1 -AppDll <absolute-candidate-App.dll> -RepositoryRoot <absolute-fixture-root> -ExpectedStateDirectory <absolute-fixture-state-directory> -DisposableFixture conductor setup
```

`setup --plan` reports the resolved repository/execution/project/tenant identity and each database's path, recorded/required version and proposed action without initialization. It opens only temporary locked copies for SQLite inspection, including WAL/SHM; a source that cannot be copied safely is refused. Execution rebuilds and revalidates the plan under migration ownership. A partial unexpected setup failure names completed and pending stores; no cross-database rollback is implied.

During a planned self-relaunch, staging asks the built successor for its bound `conductor setup --plan`, including state migrations, before self-check. A forward upgrade requires the previous child to have exited, an exclusive `conduct-loop.lock` probe, and its stdout log to prove the drain finished: `LOOP_RELAUNCH_REBUILD` after the last `LOOP_RELAUNCH_DRAIN`, with no `LOOP_RELAUNCH_DETACH` in that attempt (a literal drain with `active=0 liveGates=0` also qualifies). Each existing database that will advance is backed up using SQLite's online-backup API under `.orchestrator/backups/pre-upgrade-<UTC timestamp>-<successor commit>/`. The probe is released before the successor's `conductor setup` takes its own exclusive ownership; a racing loop owner causes setup to refuse. Staging re-plans and requires every store current before self-check and launch. `LOOP_HANDOFF_SCHEMA_UPGRADE` records the stores, backup path and `result=applied|failed`. An unavailable plan or a newer store keeps the existing self-check path, including its schema refusals, without setup or backup.

An upgrade failure records `LOOP_HANDOFF_FAILED phase=schema-upgrade` with completed/pending stores and the backup path. The retained runtime restarts only if its stores remain current and setup termination is confirmed; otherwise `SUPERVISOR_ESCALATED reason=schema-upgrade-incomplete` requires operator recovery. If activation fails after an applied upgrade, `SUPERVISOR_ESCALATED reason=fallback-incompatible-after-upgrade` names the advanced stores, versions and backup rather than launching the incompatible retained build. This guard lasts until activation adoption. Backups are retained until an operator removes them; the supervisor never restores them automatically.

For an upgrade failure or newer-schema refusal: use the supported stop/detach procedure, confirm the owner has exited, prepare and explicitly select the compatible new runtime, inspect its bound plan, run its setup, then start that same runtime. Do not use an older setup to repair a Newer refusal. Failed new-runtime startup leaves a stopped workspace requiring a compatible runtime or independently verified recovery; automatic downgrade is unsupported. Successor self-check and startup still require current schemas. Fallback is also suppressed if the retained build's observed store versions have changed or its inventory is unavailable.

#### Board-fill backlog snapshots

Each board-fill acquisition establishes a read-only SQLite transaction at its first database read. It sees preceding commits. Later commits appear on the next acquisition, including the reread after a same-tick contradiction-release note. The full reader materializes backlog items, notes in creation and ID order, and dependencies in sequence order. Drafting, assessment and filing acquire independently. Preferred epic ordering and stalled-epic checks acquire when their status projections need backlog rows. Each path reads live goals, claims, epic plans and membership, clock, and owner policy at its existing decision points.

Backlog schema v4 installs a store ID, an opaque revision and insert, update and delete triggers for the three projected tables. These cover `BacklogStore` add, import, field, pin, status and landing updates, note appends, dependency changes, and SQL writers with triggers enabled. Empty partial indexes prevent writable incremental BLOB handles on projected columns, including TEXT. Setup installs or repairs coverage and records the schema in one write transaction. The reader checks the revision, exact trigger and guard definitions, and SQLite schema cookie in the transaction that reads the rows. An independent connection can disable triggers, so board fill also hashes the ordered item, note and dependency projection in that transaction. SQLite scans the projection to produce three JSON arrays in one result row. A matching hash lets board fill skip materializing the managed backlog graph. Link and history rows are outside the projection. Readers with an exact schema requirement, including `BacklogStore.OpenReadOnly`, require a runtime compatible with the installed version. Board fill can still perform a full read of an older layout.

The default Windows host holds one in-memory entry. It validates the SQLite main file's physical identity through its open VFS handle, holds a delete-sharing identity handle between acquisitions and releases it on eviction or stop. Restart starts cold. Copying a database or restoring it to a new file creates a different file identity even if the copied revision matches. Follow the schema handoff backup and stopped-owner restore procedures for administrative database and WAL changes. Unsupported file identities, missing files and unavailable proof use the full reader, including its existing read errors.

`BoardFillSnapshotMeasurementTests.Bounded_windows_report_paired_costs_and_freshness` emits cold, unchanged, changed and mixed receipts. It reports repeated calling-thread CPU measurements with each arm's spread and the observed accounting increment. Deltas within that increment or with inconsistent direction are inconclusive. SQLite tracing runs separately and counts statements and rows, including production note setup and coverage repair on the writer side. The fixture checks raw contents and the selected action. Retained bytes are estimated from a managed live-heap delta across caches populated from each window's final database. The historical whole-step CPU and delivered backlog row counters serve as workload context.

### Collect an ordinary pre-Tester resolver window

After normal acceptance, verify the workspace and both live lease holders. Match the child to the healthy `ACTIVATION_ADOPTED` build and the supervisor to the same observer-capable build using `SUPERVISOR_HANDOFF` and the live owner's `SUPERVISOR_BUILD` event. Check both PIDs, process start times, and staged build identities. On first adoption the previous supervisor can transfer its lease with a child it launched without an observation grant. Match `LOOP_START` to the live child's PID and require `resolverObservationLaunch=verified` before setting a window ID.

If the supervisor is still on the previous build or the child lacks verified launch readiness, keep the window ID unset and use the [manual bounce fallback](#manual-bounce-fallback-after-loop-affecting-code-lands). Wait for the child and supervisor lease holders to exit before restarting, then check both replacement identities and the new child's `LOOP_START`. A policy request on an unverified child emits `POLICY_WARNING` with `message=pretester-resolver-launch-unverified` and leaves recording disabled.

Check that the verified child's `LOOP_START` reports `policySource=file:<resolved policy path>` for the intended project. An explicit `--policy` preset disables file reload. If a preset is active, restart under the same supervisor workflow with the file-backed policy and verify its source and launch readiness. Then set `preTesterResolverObservationWindowId` in that file to a fresh UUID. Confirm `POLICY_RELOAD` and the matching `PRE_TESTER_RESOLVER_WINDOW` recording event. An absent or null value disables recording.

The state directory holds `pretester-resolver-observation/<window-id>.jsonl` and its `.receipt.json` sidecar. The deadline is 24 hours after the first captured tick starts. A clean scheduled renewal or delegated activation checkpoints the corpus and authorizes the next supervised child to continue it. An unexpected exit, unfinished tick, or failed capture leaves the window incomplete. Reusing a UUID preserves the existing window and its deadline.

Package both files with the digest from a `complete` receipt, the healthy adoption identity, and the pinned optimization candidate and original resolver build identities. An `insufficient-coverage` receipt records the captured mix for inspection. Only `complete` qualifies for the parent goal's CPU claim. The offline command compares selections, provenance, and diagnostics against the same sealed inputs in both builds:

```powershell
dotnet <observer-App.dll> pretester-resolver-replay <corpus.jsonl> <expected-sha256> <new-receipt.json> <candidate-build.json> <oracle-build.json>
```

Each build JSON supplies `StartingRevision`, `Revision`, `AppPath` (absolute path to a staged App with its dependencies and `.git-head`), `AppSha256`, `DependencySha256` (a map from staged DLL filenames to SHA-256 digests), and `Amendments` (an array). Use optimization candidate `e0042d3f51c90944ec03ff5f0055850762505ea7` and original starting revision `08f295076eae4d1c14660a846e3c917de32d7a9d`. The compatible oracle exposes the original matching loop and selection operation from resolver blob `23f9044420b64de6750682f80404e8d51c618779`, as in revision `98f6d646e8c2bfb524e6e9a3d6bd7915a0ad114f`.

Stage each replay App from its own clean checkout with `-p:IncludeSourceRevisionInInformationalVersion=true`. Build the oracle with `-p:DebugType=embedded -p:ChecksumAlgorithm=SHA256` so the App carries the compiler's resolver source checksum. Record the checkout revision in the staged `.git-head` and hash the staged App and adjacent dependency DLLs. Supply `RepositoryPath` for the oracle and for any amended build as the absolute path to a local checkout containing its starting and actual revisions. Enumerate any amendments. Replay verifies the revision, source checksum, and binary digests, then records the actual oracle resolver blob.

The command exits 0 for equivalent results, 1 for mismatches, and 2 for invalid inputs or failed execution. The parent acceptance still owns the paired optimization CPU evidence. Associate the package with goal `85288928` before applying its current authoritative resume transition.

### Manual bounce fallback after loop-affecting code lands

Use this procedure when self-relaunch is disabled, when activation reverts, or when the running supervisor predates the automatic activation implementation. Re-arm the landed code deliberately:

1. Run `mcg-orchestrator.cmd conductor stop --drain` and record the reported PID and drain file path.
2. Wait for `LOOP_DRAINED` in `.orchestrator\logs\conduct-events.log`. If the loop reports `LOOP_STOP reason=drain-timeout`, inspect the unfinished identities in that event. Use `conductor status` to check the owner.
3. Confirm that recorded PID is no longer running with `Get-RepoProcessInfo.ps1 -Id <pid> -IncludeChildren`. An orderly exit normally removes `conduct-loop.lock`; if it remains, remove it only after the owner PID is confirmed dead.
4. Remove the recorded drain file and run `mcg-orchestrator.cmd conductor start --clear-stop`. Without an override, the launcher runs the adopted build recorded in `.orchestrator/continuity/home-build-adoption.json`. After `ACTIVATION_REVERTED`, that record still names the restored build, so a plain start relaunches the old code. To start on the current HEAD, set `$env:MCG_ORCHESTRATOR_LAUNCHER_INTREE = '1'` in the same PowerShell call before `conductor start --clear-stop`. The launcher then builds HEAD fresh. Confirm that `conductor status` reads `Generation: current with main`. When activations revert as `TickStall` because ticks run longer than the first-tick window, also set `$env:MCG_ORCHESTRATOR_ACTIVATION_STALL_MINUTES` in that call (default 10). `conductor start` binds the resolved workspace and launches that same managed runtime through `Start-OrchestratorCommand.ps1`. For an incompatible schema advance, first complete the explicit quiet setup transition described above.

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Get-OrchestratorSnapshot.ps1 -GoalPrefix <goal-prefix>
$conductorPid = Get-Content -LiteralPath .orchestrator\conduct-loop.lock -TotalCount 1
.\mcg-orchestrator.cmd conductor stop --drain
# Wait for LOOP_DRAINED or LOOP_STOP reason=drain-timeout, then verify the recorded PID is dead:
.\scripts\Invoke-RepoScript.ps1 scripts\Get-RepoProcessInfo.ps1 -Id $conductorPid -IncludeChildren
# Only after the PID is confirmed dead; a live-owner lock failure must remain visible:
if (Test-Path -LiteralPath .orchestrator\conduct-loop.lock) {
    Remove-Item -LiteralPath .orchestrator\conduct-loop.lock -ErrorAction Stop
}
# Use the drain file path printed by conductor stop --drain:
Remove-Item -LiteralPath <reported-drain-file-path> -ErrorAction Stop
# After ACTIVATION_REVERTED, build and run current HEAD instead of the adopted build:
$env:MCG_ORCHESTRATOR_LAUNCHER_INTREE = '1'
.\mcg-orchestrator.cmd conductor start --clear-stop
# Fallback launcher when the conductor CLI is unavailable:
$env:MCG_DISPATCH_MAX_RUNTIME_MIN = '120'
.\scripts\Invoke-RepoScript.ps1 scripts\Start-OrchestratorCommand.ps1 -Name conduct-loop-daemon conduct --loop --daemon --watch --poll-seconds 120 --max-duration 43200
```

#### Is the loop alive? Read the lock, then verify that PID

Do not answer this from the process list. Every direct way of asking "is the conductor running" returns a
false negative, and all of them look identical to death:

- The conductor runs as **`dotnet`**, never as `Mcg.AgentOrchestrator.App`. Filtering by the product name
  finds nothing.
- `tasklist` truncates image names at 25 characters, so even the right name may not match a longer pattern.
- `tasklist /FI "..."` is mangled by Git Bash path conversion (`/FI` becomes a path). Filter in PowerShell,
  or pipe `tasklist` to `grep` with no `/`-flags.
- `Get-Process` exits non-zero when the process is absent, which is indistinguishable from a lookup error.

The authoritative answer is the lock file, which names the current owner:

```powershell
Get-Content -LiteralPath .orchestrator\conduct-loop.lock   # line 1 = PID, then heartbeat timestamps
Get-Process -Id <pid> | Select-Object Id, ProcessName, StartTime
```

**A `LOOP_STOP` event does not mean the loop is gone.** At `--max-duration` the incumbent exits and a
successor takes the lock within seconds. Compare the lock's timestamp to the `LOOP_STOP` timestamp: a lock
written *after* the stop is a successful handoff, and the new PID's `StartTime` will match the stop moment.
Treating that as a dead loop and relaunching starts a second conductor against a lock another process owns.

Liveness is the **tick counter advancing**, not gate progress and not worker activity. An idle loop with an
empty `blocked=` list is healthy, not wedged. See the stuck-goal playbook before concluding otherwise.

#### Which binary is the running conductor actually executing?

The conductor does not execute the in-tree build. It runs from a pinned copy under `%TEMP%\mcg-run\<hash>\`,
so `src\Mcg.AgentOrchestrator.App\bin\Debug\net10.0\...dll.git-head` tells you only what the last build
produced. Those two diverge exactly when it matters: after a landing rebuilds the tree while a stale loop
keeps running. Read the marker from the run directory named on the process command line:

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Get-RepoProcessInfo.ps1 -Name dotnet -CommandContains conduct -Newest 10
Get-Content -LiteralPath "$env:TEMP\mcg-run\<hash-from-that-command-line>\Mcg.AgentOrchestrator.App.dll.git-head"
git rev-parse HEAD
```

Equal means the running conductor is current. If they differ, quantify the gap and check whether the missing
commits touch the behaviour you are reasoning about, because that is what separates "staleness explains this
symptom" from "staleness is real but irrelevant here":

```powershell
git log --oneline <marker-sha>..HEAD
git log --oneline <marker-sha>..HEAD -- <paths-you-care-about>
```

Note that the conductor runs as `dotnet.exe`, not as `Mcg.AgentOrchestrator.App`, so filtering the process
list by the product name finds nothing and reads as "the loop is dead".

#### The max-duration handoff re-stages and verifies the successor

At `--max-duration` the supervised child exits, then its still-running continuity supervisor builds repository
HEAD into the existing commit-keyed staging area, validates the staged `.dll.git-head`, self-checks the
content-addressed run directory, and launches that staged DLL with `--continuity-child`. The supervisor waits
for the successor's first `LOOP_READY ` line before recording success. The successor emits that stable prefix,
with a `ts=` timestamp, to its generation stdout and `conduct-events.log` after acquiring the loop lease, loading state,
and completing the pre-loop sweep and provider hold seed. Startup heartbeats keep the bounded readiness wait active.
`LOOP_START ` marks entry into the tick loop. If staging
or readiness fails, the supervisor records the typed cause and relaunches the incumbent command; after repeated
staging failures it stops retrying builds for the lifetime of that supervisor and keeps renewing with the
incumbent command.

Tail `.orchestrator/logs/conduct-events.log` for terminal evidence. Success is `LOOP_HANDOFF` with both
`stagedSourceCommit=<sha>` and `repositoryHead=<sha>`; failure is `LOOP_HANDOFF_FAILED phase=<phase>
reason=<cause>`. `LOOP_HANDOFF_STAGING` makes the bounded build gap visible. Set
`MCG_ORCHESTRATOR_MAX_DURATION_RESTAGE=0` (or `false`) before launch only as an operator opt-out to restore the
previous incumbent-binary renewal behavior. This setting is independent of
`MCG_ORCHESTRATOR_SELF_RELAUNCH_ENABLED`.

### Auto-resume after reboot or loop crash

Long-running unattended drives can opt into a reboot/crash watchdog. Launch the drive through `scripts\Start-OrchestratorCommand.ps1`; when the command is `conduct --loop`, the script overwrites `.orchestrator\last-drive.json` with the batch name, `AppDll` if any, original conduct arguments, policy, poll interval, and duration cap. This is a dumb last-drive journal: it is replaced on every new loop launch and is not a queue.

Install the watchdog only when you explicitly want it:

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Install-OrchestratorAutoResume.ps1
```

The installer registers one per-user scheduled task in the operator's interactive logon context. It has two triggers: at logon and a 10-minute repetition trigger. Remove it cleanly with:

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Install-OrchestratorAutoResume.ps1 -Remove
```

The scheduled task runs `scripts\Resume-OrchestratorLoop.ps1`. The resume script is idempotent: if `Get-RepoProcessInfo.ps1 -ConductLoop` finds a running loop, or `.conduct-stop` exists, it exits 0 with a `RESUME_SKIPPED` reason and launches nothing. With no running loop and no stop file, it reads `.orchestrator\last-drive.json`, increments the batch suffix (`batch60` -> `batch61`, otherwise appends `-handoff-1`), relaunches through `Start-OrchestratorCommand.ps1`, and prints the launch receipt JSON. A deliberate stop therefore stays stopped until you remove `.conduct-stop`.

---

### Project fleet rolling restart after home adoption

An adopted home build queues one background rolling restart per commit for the home supervisor's lifetime.
Different commits run in order. Enabled, running, non-home projects drain and restart one at a time;
failures leave the project's old build in the result and do not skip later projects.
The home orchestrator directory's `fleet-restart-status.txt` is the current fleet status table, replaced
after each completed pass. `FLEET_ROLLING_RESTART_PROJECT` outcomes and the `FLEET_ROLLING_RESTART`
summary in the home conduct event stream retain history; `FLEET_ROLLING_RESTART_FAILED` names pass errors.

Each project's `fleet-restart-drain.json` holds new acceptance admission while its live gate drains.
The conductor acknowledges the hold with its active-attempt count in `fleet-restart-drain.ack.json`;
only an acknowledged zero count and no live heartbeat permit a stop. After five minutes without drain,
`failed-drain-timeout` leaves the old conductor running without writing a stop request. The pass removes
its own hold on every outcome. If its owner process exits or the drain-plus-restart deadline expires,
the project conductor removes the abandoned hold and emits `FLEET_RESTART_HOLD_ABANDONED` before resuming
admission. Invalid hold or heartbeat artifacts hold admission/drain closed and report diagnostics.
Run the updated conductor runtime before relying on this admission handshake: older conductors cannot
acknowledge it and safely time out. Same-commit failures are not automatically retried; restarting the
home supervisor resets the in-memory deduplication history.

## 2. Policies (the gate you choose)

| Policy | Workers | Behavior |
|---|---|---|
| **Conservative** (default) | 4 | Auto-promotes only DocsOnly changes; **escalates every code/build change at the promote gate** for you to review the diff and promote. Does **not** auto-approve high-risk ownership areas (see §5). |
| **Permissive** | 5 | Auto-promotes any change whose acceptance suite is green, including broad changes and high-risk ownership areas. The real build/test suite still runs — promotion is never on worker word alone. Use when you accept automated acceptance as sufficient. |
| **Manual** | 1 | Escalates at every step. |

For autonomous dogfooding, `Permissive` is usually what you want; the acceptance gate is the real safety net.

---

## 3. Conceptual model

A **goal** decomposes into **tasks** (the 6 SDLC roles: Planner, Researcher, Developer, Tester, Reviewer — Ideation optional). Each task is dispatched to a role-matched **worker** (a `claude-cli`/`codex-cli` subscription process, or an API run). The **conductor** advances the goal's lifecycle:

```
Created → WorkspaceReady → Dispatched → Running → AwaitingVerification → Verified → Merged → Recorded → CleanedUp
```

Plus off-path states you will see in escalations: `AwaitingClarification`, `Failed`, `Blocked`, `AwaitingHumanInput`.

Tick outcomes in the loop output: `executed` (advanced a step), `held` (worker running, will reconcile), `escalated` (needs you), `done` (terminal).

**Trust order — believe evidence in this order, never the top one alone:**
acceptance suite output → git diff / commits in the worktree → verification records → worker prose → task `Completed` status. "Completed" is a *claim*, not proof (see `.agents/skills/orchestrator-worker-verification`).

**Judging a dispatched worker:** zero stdout *and* an empty worktree is **not** stalled — it is reading the brief and planning (4–6+ min for a complex brief). Judge "hung" only by a long-window (15–30 min) absence of file changes, and confirm the worker process is alive with CPU before concluding. Do not run a short cancel/re-dispatch loop; it manufactures the hang it looks for.

---

## What goal priority and isolation do

Goal priority changes ordering only: Critical comes before High, then Normal and Low. Priority inherits from dependents to their dependencies, so a dependency can move forward to unblock urgent work. The starvation guard promotes a waiting goal after 3 overtakes.

Use `goal-isolation <goal-prefix> solo --reason <text>` to request a solo gate, or `goal-isolation <goal-prefix> none` to allow grouping again. The conductor applies the intent on a tick. Solo excludes the goal from trains, pair cohorts and the gather window; it still reaches solo admission in priority order. Isolation is a separate property and is never a flag on `goal-priority`.

Use `provider-reset <agent-id|provider|binding-key> <ISO-8601 instant with Z or offset> --text-file <path> [--idempotency-key <key>] [--json]` to record a known usage-balance reset on the current hold's source task. The text file must contain the rationale. Ambiguous providers list their binding keys and require a specific key. The conductor applies this goal-scoped intent, then admits one real assigned-task probe at the reset; a past reset is due immediately. Without a known reset, probes back off from 30 minutes, doubling up to six hours. Only a successful dispatch clears the hold; this command never changes agent availability. The `Provider usage holds` block in `conductor status` and the `Provider usage hold:` attention item show each held binding and its next probe. The conduct log records `provider-hold-placed`, `provider-hold-probe` and `provider-hold-restored`, and `conductor status --json` and `attention --json` expose the `providerHolds` array.

Submitting High or Critical warns when more than one third of an epic's active goal members are High or Critical (`PRIORITY_DILUTION`), or when the goal overlaps another in-flight goal without a declared dependency either way (`PRIORITY_OVERLAP`). These warnings appear on stderr and in the conduct log; they never reject a flag or add dependencies. The console board shows priority in a PRIORITY column: Critical, High, Normal or Low. Goal detail says whether the level was set with goal-priority or inherited, names the dependent goal it came from, and shows solo isolation and the newest priority warning.

Priority clears to Normal on the tick after a goal ends, and inherited priority is recomputed. Isolation stays until changed explicitly. Nothing preempts running work. Priority never bypasses a dependency hold, the drain or a gate.

## 4. Observe what's happening

| Command | Shows |
|---|---|
| `next <goal-prefix>` | prioritized recommended next command for where the goal stands |
| `next <goal-prefix> --full` | full inspection: status, readiness, evidence, stage readiness, verification gates, human-input worklist, recovery plan, operator inbox |
| `status <goal-prefix>` | objective + the task list with each task's status (`[Assigned]`/`[Completed]`/`[Failed]`/...) |
| `task <goal-prefix> <n>` | one task's detail: assigned agent, dispatch command, exit code, and latest verification/failure preview; previews may be truncated |
| `context-usage [--since <ISO-8601-with-offset>] [--until <ISO-8601-with-offset>] [--role <role>] [--json]` | per-role and per-model recorded worker context usage, with unknown counts and reasons. Plain and `--rework` reports accept `--until` and use the half-open window `[since, until)`. |
| `claude-usage-backfill [--since <ISO-8601-with-offset>] [--goal <goal-prefix>] [--apply] [--json]` | computes historical Claude transcript fills read-only by default; reports filled (computed), already-known and skips by reason. `--apply` queues one workspace intent; poll `operator-intent-status <id>` for actual filled, already-known and failed counts. Only the tick writes usage, preserving every reported value and leaving unreadable usage unknown. |
| `driver-usage register`, `driver-usage collect`, `driver-usage report` | Explicitly associates a driving session, collects local token evidence through the conductor, and reports usage and accepted landings by context and interval. See [Driver token accounting](driver-token-accounting.md). |
| `promotion-facts-backfill [--apply] [--json]` | Plans promotion facts for completed goals from unambiguous `GoalLanded` events reachable from the integration branch. Dry run prints planned, already-recorded, unknown and conflicting goals plus a JSON summary; `--json` emits only JSON. `--apply` writes reconstructed facts to the migrated state store while preserving existing rows. Missing or conflicting evidence stays unknown; reruns skip recorded facts. Reconstructed sweep timestamps describe the recorded observation and can be later than the original landing. |
| `verifications <goal-prefix> <n>` | the task's stored verification history, including orchestrator-authored stdout/stderr such as planner-contract and acceptance state-guard diagnostics; use the printed artifact path when a long value is previewed |
| `finding [--goal <goal-prefix>] <stable-id-or-prefix>` | finding occurrences and their same-record evidence receipts, including missing-receipt reasons; replaces searching `.orchestrator` for a finding id. Exact ids take precedence; ambiguous prefixes show all matches. Without `--goal`, searches all listed goals. Read-only. |
| `readiness <goal-prefix>` | **start blockers** — high-risk objective terms and ownership approval (run this first when a goal won't dispatch); read-only terminal-goal diagnosis reports pending repairs without applying them |
| `readiness-repair [goal-prefix]` | apply the repairing terminal-goal sweep, surface attention, and print start blockers; can change state, as does `goal-recovery <goal-prefix>` |
| `durations` | role/complexity runtime medians plus attempts-per-task; use it to spot slow lanes and retry redundancy before changing worker mix or loop policy |
| `durations --by-model` | the same duration report sliced by model/provider; use it when a role looks slow but provider choice may be the real variable |

Listen to the stable conduct event stream first, starting at the current end so old runs are not replayed:

```bash
tail -n 0 -F .orchestrator/logs/conduct-events.log
```

For a persistent Claude Monitor, bind the tail to the Monitor shell so the tail exits when that shell exits; tearing down a Monitor without `--pid` orphans the tail child, leaving it alive after teardown:

```bash
tail --pid=$$ -n 0 -F .orchestrator/logs/conduct-events.log | grep --line-buffered -E "<event patterns>"
```

To find leaked tails, list candidates with `.\scripts\Invoke-RepoScript.ps1 scripts\Get-RepoProcessInfo.ps1 -Name tail -CommandContains conduct-events`, verify that each candidate's Monitor shell has exited, then stop each verified pid with `repo-process-stop --id <pid>`, never by image name.

The PowerShell listener runs in-process and has no tail child:

```powershell
Get-Content -LiteralPath .orchestrator\logs\conduct-events.log -Tail 0 -Wait
```

| Reader | Rotation | Reason |
|---|---|---|
| `tail -n 0 -F` in Git Bash | Safe | Git for Windows shares delete access, and `-F` reopens the active log by name. |
| `tail --pid=$$ -n 0 -F` in Git Bash | Safe | It uses the same sharing and follow mode. `--pid` controls when the follower exits. |
| PowerShell `Get-Content -Tail 0 -Wait` on Windows | Unsafe | It opens with `FileShare.ReadWrite` without `FileShare.Delete`, so rotation waits for the reader to release the file. |

The `tick-load-counters` event carries the final `TICK_LOAD_COUNTERS` line for a completed tick when the shared log gate is available. If the gate is busy, find the counters in conductor stdout or the persisted `ConductorTick` payload. The `goal_snapshot_deserialized_utf8_bytes` and `goal_snapshot_serialized_utf8_bytes` fields count logical UTF-8 bytes across goal snapshot operations through receipt delivery, including checkpoints. Each direction reports a decimal count, `0` when no operation ran, or `unknown` when the total is incomplete. The persisted payload uses the same names as separate fields with JSON numbers or `null` for unknown. See the [boundary coverage](analysis/goal-state-lean-reload-census.md#tick-snapshot-byte-coverage).

Each completed tick also prints `SOURCE_CACHE_SIZES`. The `source-cache-sizes` event carries the same line when the shared log gate is available. Read the `_entries` and `_estimated_bytes` fields for `reverse_dependency_index`, `focused_evidence_parsed_roots`, `acceptance_test_class_sources`, and `focused_evidence_declaration_facts` separately. The index counts shared file entries once across retained snapshots. The parsed-root store counts unique retained trees and applies a 64 MiB estimated tree budget alongside its source-byte limit. Pooled identifier strings are attributed to `identifier_pool`. The estimates use approximate object and array sizes and can overlap across caches.

It is JSON lines with `timestamp`, `eventKind`, `goalId`, and `detail`; the stable path survives rotation. Key `eventKind` values include `loop-start`, `loop-stop`, `loop-handoff`, `loop-relaunch`, `loop-relaunch-rollback`, `watch-transition`, `goal-escalation`, `goal-stalled`, `gate-progress`, `acceptance`, and `lock-blocker`. Treat `watch-transition` and `goal-escalation` as the immediate onward-or-operator-decision signals. `goal-stalled` is the delayed watchdog for other stable holds; do not omit it from a filter intended to detect every stuck lane. The `detail` field preserves the compact loop line (`TICK`, `held`, `escalated`, `GOAL_STALLED`, `LOOP_STOP`, `LOOP_RELAUNCH_*`, `LOOP_HANDOFF`, `LOOP_HANDOFF_FAILED`, `PHASE_TIMING`). Infrastructure-triggered `loop-relaunch` events occur only when self-relaunch was enabled. A `loop-relaunch-rollback` or infrastructure-triggered `LOOP_HANDOFF_FAILED` names the triggering goal and failed phase and reports whether the incumbent can continue; do not assume authority was reclaimed unless the event says so. <a id="gate-liveness-check"></a>`gate-progress` records phase changes and 30-second heartbeats for long acceptance checks. Use `gate-status` as the first liveness check: its RUNNING or STALLED verdict replaces any attempt-directory or process inspection. NONE covers build-slot lease occupancy only: a live acceptance coordinator or remote receipt finalization can still be running, so verify the exact attempt and process identity before concluding a terminal state, and do not restart acceptance solely because observation is absent. The verdict reads build-slot heartbeats and covers per-goal, cohort and merge-train gates alike. `PHASE_TIMING` receipts are the tick latency profile: `sweep`, `prewalk`, `per-goal-walk`, and `dispatch-prep` show where the conductor spent the tick. Use them when ticks feel slow before blaming a worker.

The advisory `program-health` kind emits `PROGRAM_HEALTH_ALERT` (decision) when landings stop while work waits or a passed train stays held, and `PROGRAM_HEALTH_CLEARED` (outcome) when the condition clears. Configure `programHealth.noLandingMinutes` (default 120) and `programHealth.heldReceiptMinutes` (default 30) in `.orchestrator/conductor-policy.json`; each accepts an integer from 1 to 10080 and is re-read each tick. State persists in `.orchestrator/program-health-state.json` to deduplicate alerts across restarts. Any integration-head change, including a direct commit, counts as a landing. The console notice clears itself after recovery; an unchanged alert does not repeat. The console uses recent event history, so an alert outside its startup horizon or recent-event cap may no longer appear in the notice strip.

The `SOLO_REPAIR_CHECK_TIMING` event records one newly staged solo repair check. Its detail identifies the request and execution host and shows lease wait, checkout preparation, and candidate and baseline totals and splits in milliseconds. The same values appear under `Timing` in the request's `focused-result.json`. An unavailable measurement reads `unknown`. A partial arm reports the measured time through interruption. A reused baseline shows `baseline=reused` and the envelope's `LinkedBaseline` names the original gate attempt, proof path, and digest. For a batch, `shared=true` marks records that include shared work. Use the request key to locate the corresponding envelope.

#### Owner console status and questions

The full-screen status line shows the conductor as `running`, `draining for restart`, `restarting`, or `stopped`. During a drain, the conductor segment shows the triggering goal prefix, the latest running worker and live gate counts, and the elapsed time since the drain started. The Activity drain row uses the same counts. At narrow widths the conductor segment stays visible as, for example, `draining 19m` or `restarting`. Restarting starts at self-relaunch handoff and ends at the next `LOOP_READY`.

While the drain is open, the notice strip displays one notice, “Restart drain since HH:mm: no new dispatch, Author or Steward rounds until the conductor restarts.” The time uses the console's local time zone. The drain row and notice clear when the drain closes, including at handoff.

Activity labels unanswered questions eligible for the Author as `Author has:`, or `Author paused for restart:` during a drain. They remain available in Decisions for you to open and answer ahead of the Author. The `decisions:` count and decision bell apply to questions that need your attention. An `author-owner-question` hold naming the item changes the label to `Needs you:` and shows the Author's reason in its details. With `features.author` disabled in the workspace policy, eligible questions start as `Needs you:`. The console uses the workspace policy file for this label. A conductor launched with a different preset can use a different effective setting.

The conductor policy also accepts a `features` object: `steward`, `author`, `selfRelaunch`, and `mergeTrains` default to `true`; `archivedSnapshotCompression` defaults to `false`. For example, `"features": { "steward": false, "archivedSnapshotCompression": true }` overrides only those two defaults. Each present value must be a JSON boolean (`true` or `false`); null and other types are rejected with the full key path and received kind. The section must be an object. Unknown keys are ignored, matching the root policy. Missing sections and keys preserve the defaults independently. `mergeTrains: false` disables trains while `true` permits them subject to the other admission conditions. The start path resolves these values once and passes typed values to the consumers for that conductor generation; restart or self-relaunch applies edits. `LOOP_START` lists all five effective `features.*` values once per loop start.

The `gate-phase-breakdown` progress line reports `shard_concurrency_effective` (the scheduler cap after host-core limiting), `shard_concurrency_peak` (the observed simultaneous shard count), `longest_lane_ms`, and `slot_wait_ms` in addition to phase durations. A value of `unavailable` means the attempt never established that measurement; it is not zero. Content-keyed reuse covers partitioned lanes and the whole-project core tests check (`partition_id=core-tests`), emitting `reuse_rule=closure`, `source_attempt_id=<attempt>`, and `closure_hash=<sha256>` in the partition-cache audit text. Reuse requires matching manifest identity, lane-filter hash (or whole-project check identity), and project dependency-closure hash. Core tests consult the closure index only when their tree-scoped lookup has no green verdict; no index entry emits `missed_lane=core-tests:no-green-verdict-for-whole-project-closure:<closure_hash>`. Forced full reruns and unavailable closure hashes execute normally, and the CLI and acceptance execution-owner whole-project checks still require an identical tree.

Transient state-store lock exhaustion is goal-scoped. `TICK_CHECKPOINT_HOLD` (or `TICK_LOAD_HOLD` for a scheduled reload) records `store`, `database`, `operation`, typed `sqlite_code`/`sqlite_extended_code`, `attempt`, `elapsed_ms`, terminal `disposition`, and `holder=unknown` unless a controlled fixture supplied an observed holder. The conductor keeps its lease, leaves the last durable baseline unchanged, and continues other goals. `TICK_CHECKPOINT_RETRY` means a later bounded checkpoint is still held; `TICK_CHECKPOINT_RECOVERED` means the pending snapshot became durable and the goal was re-admitted; `TICK_LOAD_RECOVERED` clears a scheduled-load hold after a later reload succeeds. Recovery receipts repeat the recovered episode's typed SQLite code and the last failed acquisition's `elapsed_ms` so the hold and recovery can be correlated without inference; `elapsed_ms` is not the cross-tick hold duration. Do not stop or restart the conductor merely for these receipts. Investigate only if recovery receipts do not arrive across later ticks, using the named database and operation rather than inferring a lock owner from concurrent activity.

An `ERR_REVIEW_FINDING_IDENTITY_MOVED` contract failure means an open stable finding ID was submitted at a different file/region anchor and the old anchor was not present in the system-derived touched-anchor set (`src/Mcg.AgentOrchestrator.Core/Domain/ReviewFindings.cs:858-879`). Dispatch-owned touch context comes from the reviewed commit and derived anchors (`src/Mcg.AgentOrchestrator.Core/Application/AgentOrchestratorKernel.Recording.cs:606-621`); a missing reviewed-commit baseline leaves that proof unavailable. The conductor cannot safely infer whether the code legitimately moved or the Reviewer changed the finding's identity, so it does not send ambiguous repair work to Developer. It emits an immediate `goal-escalation` with `suppression=missing-system-derived-round-diff-proof` for operator adjudication (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs:1279-1288`); normal classifiable Reviewer `needs-work` still emits only its onward `watch-transition`. Use `goals` to reconcile the derived `active-with-failed-task` condition across all roles; this visibility is report-only and does not resume pre-existing parked work.

When an operator item or status line names a receipt such as `run-event:496445`, recover its complete stored text with one command: `run-event show 496445`. This works for goal-less events such as `CanaryGateFailure`; add `--format json` for structured output. An unknown sequence exits non-zero with a not-found message. Do not reconstruct a `monitor-goal --from-cursor` call to read a single receipt.

Post-landing canary subprocess output is retained under `.orchestrator/logs` as `post-landing-canary-<full-sha>-<session>-<ordinal>-<operation>.out.log` and the matching `.err.log`. When a `CANARY_GATE` line reports a fault, glob by its SHA and use the operation suffix to distinguish worktree setup, repository inspection, build, probe, and cleanup output. Three consecutive faults with the same reason and complete normalized detail stop retrying and report `escalation=repeated-identical-fault`; the landing remains unverified rather than becoming a failed product verdict.

Keep one persistent listener when the harness can stream it. If the harness buffers a long-lived follower, make a sparse bounded read such as `Get-Content -LiteralPath .orchestrator\logs\conduct-events.log -Tail 8` after a meaningful interval; do not replace the listener with rapid state-file, process, or log polling. Query `next <goal> --full`, dispatch inventory, or an exact process lineage only when an event creates a decision point or expected heartbeats stop. A higher-level subscription command is a valid replacement only when it starts from the current cursor and demonstrably honors its goal/event filters; historical or cross-goal replay is not an operator signal.

Incident history lives in `docs/incidents/`; use it when a symptom needs narrative context beyond the current transactional records.

Judge worker progress by **worktree file changes**, not stdout bytes: `cd .orchestrator-worktrees/<prefix> && git status --short` and, from the main checkout, `git log --oneline main..goal/<prefix>`. Avoid `git -C <worktree> ...`: a permission rule for it must put the wildcard before the subcommand, which also approves `-c` options that run arbitrary commands.

For focused goal inspection, prefer the repo helpers over broad `.orchestrator` reads:

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Get-GoalDispatchInventory.ps1 <goal-prefix>
.\scripts\Invoke-RepoScript.ps1 scripts\Get-GoalTaskSummary.ps1 <goal-prefix>
.\scripts\Invoke-RepoScript.ps1 scripts\Get-WorkerResultTail.ps1 <goal-prefix> [task-prefix] [-Chars 800]
```

`Get-GoalDispatchInventory.ps1` is the ground truth for round status: it lists each dispatch generation with exit and heartbeat evidence. Use it when `status` says Running/Dispatched but the round may have died. `Get-GoalTaskSummary.ps1` shows each task's status, last failure, and blockers; use it before repair commands. `Get-WorkerResultTail.ps1` prints the newest `WORKER_RESULT`; add `[task-prefix]` when several tasks have recent results, and `-Chars` when the default tail is too short.

Per-batch loop stdout/stderr logs are fallback evidence, not the canonical event source. Use them only when the JSONL stream is missing or you need raw stdout around a specific batch:

```bash
scripts/watch-goal-pulse.sh <goal-prefix> [goal-prefix...]
scripts/watch-loop-events.sh <goal-prefix> [goal-prefix...]
```

`watch-goal-pulse.sh` is the lightweight goal pulse while workers run. `watch-loop-events.sh` follows terminal events for the named goals from per-batch logs; prefer `conduct-events.log` when it is available.

For long-running conductor/acceptance commands, keep the operator seat free by launching a bounded background command and listening to the conduct event stream. Read per-command artifacts only when the stream reports a failure or stops producing expected heartbeats:

```
.\scripts\Invoke-RepoScript.ps1 scripts\Start-OrchestratorCommand.ps1 -Name <goal>-conduct conduct --loop --watch --policy Permissive --poll-seconds 15 --max-duration 5400
.\scripts\Invoke-RepoScript.ps1 scripts\Show-OrchestratorLogArtifacts.ps1 -GoalPrefix operator -TaskPrefix <goal>-conduct -TailLines 20
```

For slow goal creation, launch with `--request-key`; the launcher JSON echoes `requestKey` with `pid`, `stdoutPath`, and `stderrPath`. Poll durable state instead of treating an empty or partial log as failure:

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Start-OrchestratorCommand.ps1 -Name goal-intake goal --brief-file <path> --request-key <unique-operator-key>
.\mcg-orchestrator.cmd goal-intake-status <unique-operator-key>
```

An abrupt process exit may leave a receipt in `still-committing`; automatic takeover is intentionally unsupported because a bare PID is not sufficient ownership proof. Confirm the original process and logs before escalating or choosing a new operator-approved key.

For worker logs, use the same bounded helper instead of ad hoc `.orchestrator` PowerShell reads:

```
.\scripts\Invoke-RepoScript.ps1 scripts\Show-OrchestratorLogArtifacts.ps1 -GoalPrefix <goal> -TaskPrefix <task> -TailLines 20
```

---

`completedAt` is the recorded pass timestamp in UTC ISO-8601. `receiptAgeSeconds` is the nonnegative whole elapsed seconds since that pass, measured with the tick clock; it does not measure approval-wait duration. `overlaps` compares the receipt-member landing-path union with other available Ready projections from the same observed main revision, excluding all receipt members and using the existing case-insensitive normalized path and directory-prefix semantics. Each row has full `goalId`, `candidateRevision`, `sharedPathCount`, up to ten ordinally sorted receipt-side `sharedPaths`, and `omittedPathCount`. Case-equivalent paths use the ordinal-smallest normalized receipt spelling. Rows are sorted by full goal ID and limited to ten, with `totalOverlapGoals` and `omittedGoalCount` computed before truncation. An empty array means no proven overlap among compatible available projections. The observation does not establish admission, landing, or the cause of receipt invalidation, and does not change admission policy.

### Remote lane offer policy

During an acceptance gate, `REMOTE_LANE_POLICY` reports each eligible lane's `decision=offer|keep-local` and `reason`. `L`/`Ln` are the local duration estimate in seconds and sample count, `R`/`Rn` the remote estimate and accepted sample count, and `F` the projected local finish before trying the lane. Every line includes `Fn`, the consecutive remote failure count for that lane/filter binding. A `remote-failing` line also includes `Fage`, the newest counted failure's age in hours to one decimal place (negative if its timestamp is ahead of the decision clock). After `DeadlineSeconds` and `CheckTimeoutSeconds`, the line ends with `projectedLocalSeconds` for the all-local gate and `projectedMixedSeconds` for the final offer set.

The planner keeps lanes under 60 seconds local (`short`). It also keeps a lane local after at least three consecutive remote failures while the newest is less than six hours old (`remote-failing`). It considers other eligible lanes in descending local duration and keeps each offer that fits the snapshot capacity and the whole-gate growth limit. The optional top-level `gateWallGrowthThreshold` in `.orchestrator/remote-lane-executors.json` defaults to `0.10` and accepts any finite, nonnegative JSON number. An invalid value disables remote lanes. The mixed projection is the greater of the remaining local finish and the longest offered remote estimate. Both local projections use the greater of the longest lane and total lane-seconds divided by host concurrency.

Free slots come from one advisory census when the plan is first evaluated. Live gate, focused-evidence, screening and unclassified claims reduce that count. Gate claims can preempt or outrank shadow work at allocation time. Offers retain the applicable `fits`, `fits-slack`, `fits-probe` or `fits-reprobe` timing label, or get `fits-growth` when the whole-gate limit admits a lane outside those timing bands. A failed probe restarts the six-hour hold, and an accepted probe clears the count.

The count comes from the last 500 ledger lines in append order: `remote-red`, `late-after-fallback`, `trx-incomplete`, `lease-expired`, `lane-timeout`, and `unexpected-not-executed` count since the latest `accepted` record. `not-eligible-exclusive-resource`, `shadow-skipped-no-executor`, `cancelled-after-grace`, and unknown outcomes neither count nor reset the streak. Remote duration estimates still use accepted runs only.

## Reading orchestrator state

This section documents only behavior verified against current source, with a repository-relative `path:start-end` citation for each claim.

- **Gate-slot reservation.** The conductor sets `reservedGateSlots` to 1 when any goal resolves to `Verifying` or `Verified`, and to 0 otherwise. It subtracts the reservation from paid-worker admission capacity when calculating `effectiveWorkerCap` (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs:197-209`, `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs:337-342`). `LOOP_START` logs a startup snapshot. Dispatch admission recomputes both values (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs:419-427`, `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs:1442-1447`). See [concurrency caps](#63-concurrency-caps).
- **`Verified` after `skip-already-merged`.** If the goal branch tip is already reachable from the integration branch, the conductor returns `Verified` without running acceptance on that pass (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.ParallelAcceptance.cs:286-315`). The acceptance journal records `Skipped` with the label `skip-already-merged` and no attempt receipt (`src/Mcg.AgentOrchestrator.App/Orchestration/GoalOperationJournal.cs:612-631`).
- **`stop-while-idle`.** This `LOOP_STOP` reason identifies a stop request or stop file honored during the idle wait (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs:264-270`, `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs:1072-1097`, `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs:2472-2473`). For questions about work eligibility and loop liveness, see backlog `2f13d826`.
- **Stalled-goal watchdog.** `GOAL_STALLED` flags a stable ownerless hold and reports the goal state, `owner=none`, `repeatedForSeconds`, and the sanitized blocker (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.HoldTracking.cs:41-67`, `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.StalledDetail.cs:7-27`). The watchdog excludes goals in `Verifying` and holds owned by a background attempt (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorGoalHoldTracker.cs:39-52`). For a long acceptance gate, see the [`gate-progress` and `gate-status` guidance](#gate-liveness-check).
- **Coverage counts with skipped tests.** In the structural coverage summary, `executed=` counts tests matched to a passing result and `recorded=` counts tests matched to any outcome. A matched `NotExecuted` result can raise `recorded=` above `executed=` and keeps that test out of the failure summary's `missing=` count (`src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant.cs:254-258`, `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant.cs:292-298`, `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant.cs:358-377`, `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant.cs:491-493`).
- **Deferring a finding.** To defer a finding by explicitly waiving the applicable acceptance criterion, use `goal-amend <goal-prefix> --waive <criterion-number|exact-text> --reason <reason>` (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.ReviewRetryBudget.cs:45-47`, `src/Mcg.AgentOrchestrator.Core/Domain/FindingStagnationDecision.cs:28-31`, `src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.cs:437-447`). The command uses one-based criterion numbers. Reviewer `criterion_index` values are zero-based (`src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.cs:489-491`).

## 5. Stuck-goal playbook (symptom → first command)

This is the most important section. Match the **observable symptom** to its cause and first command.

Before driving or reviving a parked or long-idle goal, verify that its premise still holds: inspect current `main`, check whether the requested content already landed, and reproduce the smallest reported failure or measurement. Do this before `recover`, `unpark-goal`, or another paid dispatch. If the brief is stale but the goal is still useful, replace it in place with `revise <goal> --brief-file <path> --reason-file <path>`; the new version becomes authoritative while in-flight dispatches and completed tasks remain unchanged.

Known direct-command limitation: [acceptance](cli-reference.md#acceptance-and-gate-reads) is a state-changing gate/landing operation, not a status read; it can finish the full suite and then fail at `stage=state-guard` even when the worktree evidence is otherwise usable (tracked as `550cf0f0`). Use the linked read-only gate report for inspection. After one such direct-command failure, stop; do not repeat the suite as its error text suggests. Preserve the worktree and verification evidence, then run/resume the conductor so its sweep performs the acceptance and landing path automatically.

| Symptom (in loop output or `status`) | Cause | First action |
|---|---|---|
| `escalated at WorkspaceReady - No tasks in ready batch` **but `status` shows tasks Assigned** | The goal's file scope touches a **high-risk ownership area** (`scripts/`/`.ps1`, `src/.../Infrastructure/`, build-system, config, skills) — under a non-Permissive policy these need operator approval. (Or a high-risk *objective term* like "production"/"auth".) | `readiness <goal>` to read the exact blocker; use `readiness-repair <goal>` to apply terminal-goal repairs. Re-run the loop under `--policy Permissive` (auto-approves ownership). |
| `escalated at Failed - operator action required` | A task is in `Failed` status. | `status <goal>` to find the Failed task. If that role can repair the failure, `recover <goal> --text-file <path>` resets stuck/Failed/Cancelled tasks to dispatchable; re-run the loop. If that role cannot act on the missing work (e.g. a Tester/Reviewer on a Developer defect), route the upstream task with `adjudicate --goal <goal> <upstream-task-number> route --cause <cause> --text-file <path> --evidence <reference>`; name the Developer task for a source defect. This retries the named task and invalidates downstream evidence. |
| `escalated at AwaitingClarification` | The spec-refiner asked questions. | `attention dismiss <goal>` (proceed with the brief) or answer them, then re-run. |
| `SPEC_REFINEMENT_FAILED` after a prerequisite failure | The failed refinement is retained for the goal. | Fix the prerequisite named in the diagnostic, such as a missing `spec-refiner` binding. Then run `recover <goal> <note>` to requeue refinement on the same goal. `ProtectedByLiveLease` means the current executor still owns the work. Use `revise` only when the brief itself needs to change. |
| Workers repeatedly invent evidence for an infeasible acceptance criterion | The authoritative refined brief still requires the criterion; retry notes cannot change it. | During a quiet window, run `goal-amend <goal> --waive <criterion-number|exact-text> --reason-file <path> [--actor <name>]`. The durable waiver, reason, actor, and timestamp appear in subsequent briefs and goal events. |
| A task shows `[Cancelled]` (e.g. a loop was stopped mid-dispatch on an older build) | Interrupted dispatch. | `recover <goal> --text-file <path>` — it now revives Cancelled tasks too. |
| `escalated at Verified - Acceptance verification failed` | The acceptance build/test suite failed against the worktree (a real defect, a worker-written test bug, or a gate defect). | Inspect the worktree, run the focused failing check there, fix + commit in the worktree, then re-run the conductor and let its sweep retry acceptance. If a gate defect blocks an otherwise green goal, file and fix the gate bug, then re-run acceptance through the conductor sweep rather than by repeatedly invoking direct `acceptance`; do not bypass the gate. |
| `acceptance <goal>` prints **"not accepted"** with `Tasks passed: N/5` | A task isn't verified yet (often a verification-role task); [acceptance is an operation](cli-reference.md#acceptance-and-gate-reads), so use the linked read for inspection. | `status <goal>` → if a Tester/Reviewer is `Failed`, recover only when that role can repair the failure; otherwise use the upstream Developer route above. Re-run the conductor; the goal reconciles `Failed → Active`. |
| `status <goal>` shows goal `Completed` while one or more tasks are still `[Assigned]` after a retry | Lifecycle/task desync from a retry or failed conductor pass. The conductor may refuse to start the assigned task because the persisted goal status is terminal. | First try `recover <goal> --text-file <path>`. If it remains `Completed`, use the repo-bounded repair helper: `.\scripts\Invoke-RepoScript.ps1 scripts\Set-OrchestratorGoalStatus.ps1 --status Active <goal>`; then re-run `conduct <goal> --policy Permissive`. |
| Goal is intentionally `Parked` and needs to resume | Operator parked it to stop churn or wait for external context. | `unpark-goal <goal> --text-file <path> --confirm-goal-unpark`, then re-run the loop. Use `park-goal <goal> --text-file <path> --confirm-goal-park` to pause it again. |
| A task stays `[Failed]` / `[Running]` after the real dispatch round is dead, or a retry is blocked by stale task state | The task row is pinned even though the worker round has no useful forward path. | Confirm with `scripts\Get-GoalDispatchInventory.ps1 <goal>` and `scripts\Get-GoalTaskSummary.ps1 <goal>`, then requeue only that task: `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-OrchestratorSqliteTool.ps1 requeue-task --task-number <n> --note "<why>" <goal>`. |
| `Get-GoalDispatchInventory.ps1` shows a `dispatch.json` generation with **no heartbeat and no exit** | Dispatch prep failed before the worker process started; the worker never ran, so waiting will not produce output. | Stop the loop cleanly, retire the dead dispatch artifacts, requeue the task with `requeue-task`, then relaunch the conductor. |
| Goal in `Failed` lifecycle but the work is committed in the worktree | A stage process was orphaned (e.g. a loop crash). The commit is safe. | `recover <goal> --text-file <path>`, then re-run the loop so the conductor reconciles and lands it. |
| Worker exits 0, worktree has uncommitted changes, and logs say `index.lock: Permission denied` under `.git\worktrees\<goal>` | Low-integrity worker could edit files but could not write git metadata, so conductor commit-on-behalf did not complete. | Inspect the diff, run focused tests, then from a normal-integrity operator shell change into `.orchestrator-worktrees/<goal>` and run `git add ...` and `git commit -m "<message>"` there as separate commands; use `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-Git.ps1 ...` if direct git prompts. Submit `adjudicate --goal <goal> <task> close --text-file <explanation-path> --evidence trx:<test-receipt-path>`, confirm it applied, then re-run the conductor. |
| Codex task fails with `exec error: Access is denied. (os error 5)` and stderr names `C:\Program Files\WindowsApps\...\pwsh.exe`, or fails immediately with `unexpected argument '<word>' found` after falling back to Windows PowerShell | Codex can run under same-user Low IL, but WindowsApps/package PowerShell activation can fail; Windows PowerShell 5.1 can also split `(Get-Content -Raw prompt)` into multiple native arguments. | Treat this as a launcher regression, not proof that Low IL is unusable. Verify `WorkerShell` pins a real PowerShell 7 host, preferring `%LOCALAPPDATA%\Programs\PowerShell\7\pwsh.exe`; extract/install a real filesystem `pwsh.exe` there if only the Store alias exists. Verify `DispatchProcessHost` removes WindowsApps from Low-IL `PATH`, then rerun focused `WorkerShellTests` / `DispatchProcessHostTests` before falling back to another Developer provider. |
| Low-IL dispatch shows no stdout/stderr files and no heartbeat for minutes, while process inspection shows `icacls ... /setintegritylevel ... /T` under `__dispatch-run` | The sandbox is still applying Mandatory Integrity labels before the worker launch. Older builds redirected `icacls` output without draining it, causing pipe backpressure, 120s startup timeouts, orphaned `icacls`, and duplicate retries; a completed `icacls` can also return nonzero on a previously used worktree. | Stop the loop with `.conduct-stop`, then stop only the exact orphan dispatch PIDs if the task was already retried. Verify `DispatchProcessHost.SetLowIntegrity` drains `icacls`, kills it on timeout, treats completed nonzero exits as non-fatal, and emits a `preparing-sandbox` heartbeat before restarting the conductor. |
| Goal genuinely dead / wrong, can't proceed | — | `abandon-goal <goal> --text-file <path> --confirm-goal-abandon` (remove its worktree first if a Low-IL `.mcg-sandbox` orphan blocks it). |
| Worker log shows exit 0 and file changes exist in `.orchestrator-worktrees/<prefix>` but the task is still `[Dispatched]` / reconcile loop shows `held` indefinitely | Orphaned dispatch reconcile — loop crashed after worker exited. The work is safe in the worktree. | `recover <goal> --text-file <path>` resets the stale dispatch, then re-run the loop to read the worktree commits. |
| Acceptance build fails with `MSB3491` / "file is being used by another process" after the repo-wide build-server disablement | A non-build-server process such as a running test host may still hold an output DLL. Transient; not a code defect. | Stop the exact owning process when known; otherwise `dotnet build-server shutdown` is harmless. If the goal is `AcceptanceFailed` and all work remains verified, run `acceptance-retry <goal> "<reason>" --confirm-acceptance-retry`; the next conductor tick re-runs the gate without a worker round. |
| `escalated at AwaitingClarification` and you want to provide real answers, not dismiss | Spec-refiner or another typed human wait raised design questions with stable request IDs. | `attention show <goal>` lists executable resume commands with stable IDs. Run the displayed `attention answer <goal> <id> <answer>` command verbatim (or replace `<answer>` with `--text-file <path>` for long answers); a globally unique full or short request ID also works without `<goal>`. Then re-run the loop. Use top-level `answer` only when attaching `--gate-deliverable` evidence. |
| You want two or more goals to advance concurrently | Goals with overlapping file scopes contend for the same worktree paths — running them together produces merge conflicts. | Verify non-overlapping file scopes first. Then intake all goals **before** starting a single `conduct --loop --watch --policy Permissive` — one loop tick advances every eligible goal; the slot cap (5 under Permissive) limits concurrent workers. |

<a id="choose-the-recovery-verb"></a>
### Choose the recovery verb by what is wrong

| Verb | Use when | Effect |
|---|---|---|
| `recover <goal> <note>` | A task or lifecycle record is stuck, orphaned, or out of sync. | Repairs task/lifecycle state and may make tasks dispatchable again. |
| `gate-cancel <goal-prefix> --text-file <path> [--attempt <attempt-id>]` | A solo, cohort or merge-train gate is running a stale or unwanted candidate and holds the acceptance slot. | The tick stops the attempt's process tree through its holder job, appends `GATE_CANCELLED` to the conduct event stream and frees the slot. No member gets `AcceptanceFailed`, a retry-budget change or a failure receipt. A solo goal returns to `Verified`; a goal whose task was reopened stays as it is. Poll `operator-intent-status <intent-id>`. Rejection codes: `invalid-payload`, `no-live-gate-attempt`, `attempt-not-live`, `holder-not-cancellable`, `holder-stop-unproven`, `gate-cancel-unavailable`. |
| `obligation-rebind <goal-prefix> <OldClass> <NewClass> --text-file <path>` | A selector-not-found hold names a predicted class, and another class covers the criterion. | The tick records an answered operator rebind at the current brief without an open wait or task change. The gate evaluator requires passing evidence for the replacement class. Use distinct whole CSharp identifiers beginning with A–Z; the reason file must contain non-whitespace text. One rebind per OldClass per brief; conflicting replacements retain existing answer-rebind semantics. Poll `operator-intent-status <intent-id>`. Rejection codes: `invalid-payload`, `invalid-class-name`, `no-matching-obligation`. |
| `acceptance-retry <goal> <reason> --confirm-acceptance-retry` | The goal is `AcceptanceFailed`, every task is already `Completed` or deliberately `Cancelled`, and the gate failed for an environmental reason. | Returns the goal to `Verified` for the next conductor tick, preserves task and dispatch evidence, resets the automatic acceptance retry budget, and records the operator re-gate. It does not reopen a task or emit `WorkerDispatch`, and is capped at three calls per goal. |
| `acceptance-attribution-pending` attention | The bound candidate failed again in an executed lane rerun, baseline attribution is unavailable, and cross-goal history is the only proposed apparatus basis. | Retains `AcceptanceFailed` and the original first/rerun receipts. No automatic gate, Developer reopen or retry-budget increment occurs. The existing landing attention names the candidate, main, attempt, failing identities, receipt digests and missing baseline evidence. After supplying attributable baseline evidence or a relevant verified repair, run `acceptance-retry <goal> "<reason>" --confirm-acceptance-retry`. It requires the unresolved escalation for that failure occurrence and keeps the normal operator cap and task-verification preconditions. The next normal gate reevaluates attribution; no baseline-only executor is implied. |
| `retry <goal> <task-number> <reason>` | The implementation or verification evidence is wrong and a worker must revise it. | Reopens that task, clears its latest gate evidence, and allows another worker round; downstream tasks may also be invalidated. |
| `revise <goal> --brief-file <path> [--reason-file <path>]` | The goal premise or brief is stale, but the goal should continue with corrected authority. | Creates a new authoritative brief version and reports the not-yet-started, in-flight, and completed task sets. In-flight dispatches continue from their prior snapshot and completed tasks stay unchanged. Use `revise <goal> --history` to audit versions. |
| `goal-amend <goal> --waive <criterion-number|exact-text> --reason-file <path> [--actor <name>]` | An in-flight goal has an infeasible or mis-specified acceptance criterion. | Records an auditable waiver and re-renders the criterion as explicitly waived in future worker briefs. This whole-kernel verb currently requires a quiet window. |

Additional recovery notes:

- `recover` remedies dispatch-exit and advance-fault escalations. It does not clear pre-landing rebase conflicts; repair the conflict and relaunch the conductor.
- Build-slot contention during per-goal advance holds the goal for retry. After five consecutive holds, one `INFRASTRUCTURE_ATTENTION` line names the busy holders; the goal keeps holding without escalation.

- A failed acceptance verdict is scoped to its recorded branch/main candidate pair. If either HEAD has changed, `acceptance <goal>` records the old verdict as superseded, restores the otherwise-ready goal to `Verified`, and runs one fresh gate against the current pair without consuming or bypassing the `acceptance-retry` cap. An unchanged pair remains `AcceptanceFailed` and requires the ordinary failure-specific repair path.
- If a retry is swallowed because the same completed dispatch exit artifact keeps being reconciled, stop the loop, identify the exact stale `.exit.txt` from `task <goal> <n>` or `Get-GoalDispatchInventory.ps1`, move that single exit artifact aside with a `.retired` suffix, then run `recover <goal> --text-file <path>` and `retry <goal> <task-number> --text-file <path>`. Do not delete broad log sets; preserve stdout/stderr for evidence.
- `recover` can over-reset tasks that had already passed. Bridge those back with one evidence-backed decision: `adjudicate --goal <goal> <task-number> close --text-file <explanation-path> --evidence operator-evidence:<evidence-path>`. Keep the evidence file available until the intent is `Applied`.

- **Brief revisions are versioned; verify stored criteria and next-dispatch delivery separately.** Use `revise <goal> --brief-file <path> --reason-file <path>`. Current `AgentOrchestratorKernel.ReviseGoalBriefCore` re-derives the refined criteria when the new brief declares a nonempty changed list under an H2 heading such as `## Acceptance criteria`. A plain `Acceptance criteria:` line is not recognized by `AcceptanceCriteriaParser`; inspect the declared/refined counts before dispatch. The revision receipt prints `refined-criteria=<count>` or `unchanged`, plus not-yet-started, in-flight and completed task sets. In-flight workers continue with their original dispatch snapshots; completed work is retained. Confirm the intended text in the next emitted prompt using a narrow `rg -n --count` against that exact prompt file. On 2026-09-06, a heading-only correction on `7c57509f` produced `refined-criteria=4` while retaining completed tasks. The earlier 2026-08-20 failure to regenerate refined criteria (including 27 repeated rounds on `21b284a0`, backlog `2861b909`) remains a historical warning to verify delivery, not evidence that the current revision API cannot update criteria. `answer` supplies clarification responses; `reassign-agent` affects the next dispatch.
- **`Applied` is not `delivered`. A `recover --text-file` note can be recorded and still never reach the worker.** The flag parses and the text is persisted to both `.orchestrator/goal-events/<goal>.jsonl` and `state.db`, so every journal says the guidance exists — and the next dispatch prompt can contain none of it. Operator text renders in the retry-history block (`- [still-open] Retry N of M; ...; TaskRetried: <text>`), which only appears once the retry counter is engaged; a plain `recover` of a `Failed` task can produce a prompt with no such block at all. Before concluding that guidance "did not help", grep the emitted prompt under `.orchestrator/prompts/` for a distinctive phrase from your note. On 2026-08-20 goal `ab933e32` burned a third identical worker round on unchanged instructions, and the repeat failure was initially misread as the advice being wrong rather than absent. Tracked as backlog `2861b909`.
- **Operator note text is truncated in the middle, not at the end.** Long notes render as `...[truncated N chars for prompt budget]...` with the head and tail preserved, so framing sentences survive and the decisive content in the middle is what disappears. On goal `21b284a0` this removed exactly the executed/passed/failed counts and the failing test names from an operator retry. Front-load numbers, test ids, and file paths into the first few lines; never bury them mid-note.
- **Re-apply `reassign-agent` after any `recover` or task-failure reset.** A per-task agent assignment made with `reassign-agent <goal> <task-number> <agent-id>` can revert to the role default across a reset, and the revert is silent — the next `reassign-agent` reports `from agent '<original>'`, which is the only visible sign it was undone. Confirm the intended agent in `status <goal>` after every recovery step. Tracked with the note above under backlog `2861b909`.
- `retry`, `progress`, `verify-manual`, and `adjudicate` always append typed requests to `.orchestrator/operator-intents.db`. The tick applies each request as the sole `state.db` writer; when no conductor is running, requests remain pending until one starts or until `conductor apply-intents <goal-prefix>` applies one goal's requests (see Applying intents while no conductor runs, below). `operator-intent-status <intent-id>` exposes the terminal outcome and audit fields. Wake files are one-shot notifications; SQLite remains the durable queue.
- **`Pending` is not `Applied`. Poll `operator-intent-status <intent-id>` before treating a submitted intent as delivered, and before reporting it as such.** The tick can apply or reject a submitted intent. An admitted upstream `adjudicate route` cancels running downstream dispatches before retrying the upstream task. If a cancellation fails, the route is rejected and any completed cancellations stand. For callers that retry without cancelling, the guard still refuses while a downstream task holds a running process (`Cannot retry Developer task ... while downstream Reviewer task ... has a running process`). Rejection is terminal. If that guard rejects a retry, resubmit once the blocking lane clears and confirm `status=Applied`. For recovery, submit one `adjudicate --goal <goal> <task-number> <close|reopen-regate> --text-file <path> --evidence <reference>` intent and confirm its terminal status. Use `reopen-regate` for an `AcceptanceFailed` goal and `close` otherwise.
- A lingering goal-level `Failed` display while retryable tasks are already in flight is expected noise during recovery. Judge the live state by the task process, dispatch inventory, and event stream before applying another repair.
- Classifier and recovery notes include the rule and matched evidence that triggered them. Read that evidence before retrying; it usually distinguishes provider limits, empty-output flakes, dirty worktree recovery, sandbox commit blocks, and real test failures.

### Adjudicate: the single recovery action

Use `adjudicate --goal <goal> <task-number> <close|reopen-regate|route> --text-file <explanation-path> --evidence <reference>` for evidence-backed task recovery. `close` completes and verifies a task; `reopen-regate` does that after mechanically reopening an `AcceptanceFailed` goal; `route` retries with `--cause <cause>`. Repeat `--evidence` for each receipt. Named references resolve as `trx:<path>`, `focused-evidence:<pointer-or-candidate-sha>`, `acceptance-attempt:<attempt-id>`, `control-receipt:<receipt-id>`, or `operator-evidence:<path>`. File paths may be absolute or relative to the workspace and must still exist when the tick applies the intent. Add `--reversibility <reversible|reversible-with-cost|irreversible>` and `--precedent <decision-id|rule>` when those attributes apply. The tick handles this as one intent; poll `operator-intent-status <intent-id>` for `Applied` and inspect the decision and effect receipts. An unresolved named reference is rejected with `evidence-reference-unresolved` and leaves task state unchanged.

Use `record-control-receipt --help` for the arguments to record a negative control, series, or shard. Supply the completed run's command and results, and repeat `--trx <path>` for each TRX path. The command prints the new receipt id. Use `control-receipt:<receipt-id>` for the same goal in adjudication or Lessons. The resolver hashes the JSON file stored in `operator-evidence/control-receipts` under the orchestrator directory.

For candidate-bound [criterion evidence mappings](cli-reference.md#criterion-evidence-mappings), copy obligation ids and other stable identifiers verbatim from the hold text and use its printed brief number for the criterion. Rebind mappings to the current tested candidate before merge when the hold reports a stale binding, and confirm the mapping intent is applied before recording evidence.

### Commit an operator fix and rebind criterion evidence

Run `goal-branch-commit <goal-prefix> --message <text> [--project=<name>]` after staging the fix in the goal worktree. It refuses with `WorkerDispatchLive`, `AcceptanceAttemptLive`, `NothingStaged`, or `UnstagedTrackedChanges` before committing. Untracked files are ignored. The worktree must be on the goal branch.

The verb creates one commit with the `Operator-Commit: goal-branch-commit` trailer. It submits operator intents mapping current-version acceptance obligations bound to the previous HEAD to the new HEAD, using `acceptance:full-gate`. Unbound, operator-owned and otherwise ineligible obligations stay unchanged and are listed with reasons. Output includes the new HEAD, submitted obligation ids, intent ids and statuses, and every open prospective acceptance evidence wait's id and question. Answer those waits separately before the next gate finishes.

Submission is success even while intents remain pending; the conductor applies them. Use `--wait[=<seconds>]` (300 seconds by default) to poll application. The first note intent records an incomplete rebind and recovery command; the final note identifies the submitted obligations. If submission fails after the commit, the verb exits nonzero and prints the retained HEAD, submitted and outstanding obligations, and the exact `goal-branch-commit <goal-prefix> --resume` command, including project selection. Resume requires no staged or unstaged tracked changes and verifies the HEAD trailer before using its single parent as the old binding. It reuses deterministic intent keys and skips obligations already bound to HEAD. Repeating resume adds no duplicate effects. The verb never resets, amends, or reverts the commit.

### Applying intents while no conductor runs

Starting a conductor is the normal way to apply pending intents. When one goal's pending intents must take effect while the loop stays down, run `mcg-orchestrator.cmd conductor apply-intents <goal-prefix>`. It refuses with exit 1 while a conductor runs, because that conductor applies pending intents on its next tick. Otherwise it holds `conduct-loop.lock` for the run, so no conductor can start meanwhile, and it applies only that goal's pending intents as the single `state.db` writer. It prints each applied line and exits 0, or prints `No pending operator intents for goal` with the goal prefix and exits 0. If the goal's state cannot be saved, it prints `Not applied:` with the reason and exits 1, and the claimed intents stay for the next applier run or conductor tick. An unknown or ambiguous prefix exits 1 without applying anything. Afterwards, poll `operator-intent-status <intent-id>` for each submitted intent exactly as for a tick-applied intent.

### Recovering after cancel-dispatch

After `cancel-dispatch` is `Applied`, the task is `Cancelled` and awaits an operator retry. The `CANCEL_DISPOSITION` note and CLI output name the next command, using the goal prefix and 1-based task number:

```text
adjudicate --goal <goal-prefix> <task-number> route --cause <cause> --text-file <note> --evidence <reference>
```

Choose the [retry cause and route](cli-reference.md#retry-causes) before retrying, then supply the explanation file and evidence reference described above; `adjudicate route` rejects `Unknown`. Alternatively, use `retry --goal <goal-prefix> <task-number> --text-file <note> --cause <cause>`. Keep the conductor running and poll `operator-intent-status <intent-id>` until the recovery intent is `Applied`. `close` and `reopen-regate` do not apply to a cancelled task; their rejection keeps the reason code and appends `; task is Cancelled (cancel-dispatch): use route --cause <cause>`.

### State-repair quiet window

Direct SQLite repair tools and artifact retirement still require a quiet window because they bypass the typed operator-intent inbox. Routine `retry`, `progress`, `verify-manual`, and `adjudicate` commands do not: keep the loop running and let its next tick apply them. Use this stop sequence only for direct repair commands:

```powershell
New-Item -ItemType File .conduct-stop
# wait for LOOP_STOP in .orchestrator/logs/conduct-events.log
.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-OrchestratorSqliteTool.ps1 requeue-task --task-number <n> --note "<why>" <goal>
.\scripts\Invoke-RepoScript.ps1 scripts\Get-GoalTaskSummary.ps1 <goal>
# let one next tick prove the goal is still stuck or now dispatchable
Remove-Item -LiteralPath .conduct-stop
.\mcg-orchestrator.cmd conduct --loop --watch --policy Permissive --poll-seconds 15 --max-duration 5400
```

For lifecycle repairs, use `set-goal-status` only with Core-valid `GoalStatus` values: `Draft`, `Active`, `WaitingForHuman`, `Parked`, `Verified`, `Completed`, `Failed`, `Cancelled`, `Superseded`. Invalid values poison snapshot loads; malformed goal rows are quarantined on load (landed in `1d2223c2`), which preserves the rest of the store but hides the damaged goal until repaired.

### CLI commands that write goal state directly

The **Goal-scoped write path** column refers to the `IsGoalScopedWriteCommand` route in `CliPersistentStateRunner`. Other routes may still transact or checkpoint one goal at a time, as indicated in the table. **Pollable status** means an operation-specific persisted status exposed by a CLI query. A success line or a read of the current goal or task state is a point-in-time observation.

| Verb or form | Goal-scoped write path | Pollable status |
| --- | --- | --- |
| `goal-depends --on`, `--remove`, or `--clear` | Yes, with an explicit goal and a scoped repository. Whole-kernel transaction on fallback. | No. The success line reports the post-commit dependency set. |
| `revise` with an explicit goal, without `--history` | Yes, with a scoped repository. Whole-kernel transaction on fallback. | No |
| `note` | No (dedicated goal-state transaction). | No |
| `verification-plan` with replacement text | No (dedicated goal-state transaction). | No |
| `park-goal`, alias `stop --as park` | No (dedicated lifecycle transaction). | No |
| `unpark-goal` | No (dedicated lifecycle transaction). | No |
| `cancel-goal`, alias `stop --as cancel` | No (dedicated lifecycle transaction). | No |
| `supersede-goal`, alias `stop --as supersede` | No (dedicated lifecycle transaction). | No |
| `abandon-goal`, alias `stop --as abandon` | No (dedicated lifecycle transaction and cleanup outbox). | No |
| `goal` including `--simple` and `--run` | No (creation transaction with outbox). | With `--request-key`, poll `goal-intake-status <request-key>`. |
| `simple-goal` | No (creation transaction with outbox). | With `--request-key`, poll `goal-intake-status <request-key>`. |
| `goal --from-backlog` | No (keyed creation transaction or backlog-intake checkpoint). | With `--request-key`, poll `goal-intake-status <request-key>`. |
| `backlog-intake --create-goal` or `--create-simple-goal` | No (keyed creation transaction or backlog-intake checkpoint). | With `--request-key`, poll `goal-intake-status <request-key>`. |
| `goal-replace` | No (replacement transaction with outbox). | No. The request ID identifies the replacement receipt used on resubmission. |
| `goal-delivery-retry` | No (replays goal-creation outbox delivery). | No separate retry status. `goal-intake-status` can show the original keyed creation. |
| `lifecycle-goal` | No (creation and baseline-aware progress checkpoints). | No |
| `lifecycle-simple-goal` | No (creation and baseline-aware progress checkpoints). | No |
| `run-goal` | No (baseline-aware checkpoint for the selected goal). | No |
| `goal-mark-landed` | No (single-goal checkpoint and landing audit). | No |
| `acceptance`, alias `accept` | No (goal-only acceptance and merge-guard transactions). | No for the full operation. `gate-status` shows gate activity. |
| `acceptance-queue --apply` | No (acceptance and queue checkpoints). | No |
| `acceptance-repair` | No (whole-kernel transaction). | No |
| `acceptance-retry` | No (whole-kernel transaction with audit outbox). | No |
| `conduct <goal>` | No (single-goal conduct checkpoints). | No |
| `conduct --loop` or `conduct --watch` | No (baseline-aware tick checkpoints and reconciliation). | `conductor status` shows loop liveness. Individual tick writes have no operation status. |
| `reconcile` | No (process reconciliation transaction). | No |
| `refresh-dispatch` | No (goal-state process refresh transaction). | No |
| `refresh-dispatches` | No (process refresh transactions). | No |
| `start-dispatches` | No (dispatch checkpoints). | No |
| `readiness-repair` | No (single-goal checkpoint when a repair changes state). | No |
| `goal-recovery` | No (single-goal checkpoint when the recovery sweep changes state). | No |
| `next` without `--full` | No (single-goal checkpoint when the sweep changes state). | No |
| `supervisor --apply-safe` | No (single-goal checkpoint). | No |
| `goal-amend` | No (whole-kernel transaction). | No |
| `goal-plan --create-goals` or `--create-simple-goals` | No (whole-kernel transaction). | No |
| `plan --confirm-plan` | No (whole-kernel transaction). | No |
| `intent-template --create-goal` or `--create-simple-goal` | No (whole-kernel transaction). | No |
| `recover` | No (whole-kernel transaction). | No |
| `ask-goal` | No (dedicated whole-kernel transaction). | No |
| `ask` | No (whole-kernel transaction). | No |
| `answer` or `answer --reopen` | No (whole-kernel transaction). Without `--reopen`, the answer may complete the asking task. | No |
| `reassign-agent` | No (whole-kernel transaction). | No |
| `re-delegate`, alias `redelegate` | No (whole-kernel transaction). | No |
| `supersede` for a clarification answer | No (whole-kernel transaction). | No |
| `gate-satisfied` | No (whole-kernel transaction). | No |
| `delegate` | No (whole-kernel transaction). | No |
| `advance` | No (whole-kernel transaction). | No |
| `advance-subscription` | No (whole-kernel transaction). | No |
| `run` | No (whole-kernel transaction). | No |
| `api-run` | No (whole-kernel transaction). | No |
| `verify` | No (whole-kernel transaction). | No |
| `dispatch` | No (whole-kernel transaction). | No |
| `worker-dispatch` | No (whole-kernel transaction). | No |
| `profile-dispatch` | No (whole-kernel transaction). | No |
| `profile-dispatch-ready` | No (whole-kernel transaction). | No |
| `subscription-dispatch` | No (whole-kernel transaction). | No |
| `subscription-dispatch-ready` | No (whole-kernel transaction). | No |
| `execute-dispatch` | No (whole-kernel transaction). | No |
| `start-dispatch` | No (whole-kernel transaction). | No |
| `start-subscription-ready` | No (whole-kernel transaction). | No |
| `start-subscription-ready-goals` | No (whole-kernel transaction). | No |
| `drain-goals --apply` | No (whole-kernel transaction). | No |
| `rollback-goal` | No (whole-kernel transaction). | No |
| `land` | No (whole-kernel transaction and landing checkpoints). | No |
| `workspace merge` | No (whole-kernel transaction when publishing merge state). | No |
| `workspace remove` | No (whole-kernel transaction when reconciling landed acceptance). | No |
| `goals-prune --confirm-prune` | No (whole-kernel transaction). | No |
| `project create` | No (initializes a new project store). | No |
| `goal-refinement-run` (internal CLI entry point) | No (goal refinement attachment and outbox transactions). | No |
| SQLite utility `set-goal-status` | No (offline row update). | No |
| SQLite utility `requeue-task` | No (offline row update). | No |

Use `pending --reopen` to preview the outcome without resolving any requests. Use `answer <request-id> <answer> --reopen` or `answer <request-id> --text-file <path> --reopen` to resolve an eligible clarification and return its asking task for another round. The answer becomes retry feedback and the submission invalidates dependent work. You can still record deliverables with `--gate-deliverable` on an eligible clarification.

`revise --history`, `verification-plan` without replacement text, the report forms of `next --full` and `supervisor`, and the preview forms of `acceptance-queue`, `drain-goals`, and `goals-prune` are queries. Project state moves and `state-db-maintenance` operate on the database under their own maintenance procedures. Portfolio assignments such as `epic-assign` write portfolio data. The dashboard and demo seeding have separate writers.

Use `operator-intent-status <intent-id>` for queued operations. These include `retry`, `progress`, `verify-manual`, `adjudicate`, `add-task` (also `repair-task-graph`), `cancel-dispatch`, `goal-priority`, `goal-isolation`, `provider-reset`, `integration-scope`, `approve-policy-change`, `criterion-evidence-map`, `criterion-evidence-record`, `criterion-evidence-repair`, `criterion-evidence-rephase`, `gate-cancel`, `obligation-rebind`, `repair-multi-repository-landing`, `attention answer`, `attention dismiss`, `epic-bar`, `epic-outcome-define`, and `epic-outcome-record`. [State writer inventory](triage/state-writer-inventory-2026-09-06.md).

### WorkspaceReady + no ready batch after Developer

**Symptom.** `conduct --loop` repeatedly holds or escalates a goal at `WorkspaceReady` / "no ready batch" after the Developer task completed, with Tester or Reviewer tasks still `Assigned`. In the 2026-06-27 incident, example goals `6d76b216` and `abf4967a` showed this pattern; future incidents will have different prefixes.

**Diagnosis.** First inspect the emitted `READY_BLOCKED` / held reason. A `dirty-worktree`
diagnostic includes the commit-worthy paths that prevented dispatch. Confirm it from the goal
worktree before changing policy or providers:

```powershell
cd .orchestrator-worktrees/<goal-prefix> && git status --short --untracked-files=all
```

Preserve real work. Remove only a confirmed disposable artifact; never broadly clean, stash, or
ignore the goal worktree. `recover` reports these paths and deliberately does not mutate them.

If no dirty-worktree diagnostic is present, identify the assigned-but-not-starting verification task:

```
.\mcg-orchestrator.cmd status <goal-prefix>
```

Then run the explicit dispatch preflight for that task. This must fail before any paid worker starts if the pinned `claude-cli` entry cannot authenticate from the Windows Low Integrity Level sandbox:

```
.\mcg-orchestrator.cmd subscription-dispatch <goal-prefix> <task-number>
```

If the output includes `ERR_CLAUDE_AUTH_UNAVAILABLE`, the "no ready batch" is masking a Claude auth preflight failure, not a real scheduling gap. Low IL is the Windows Low Integrity Level sandbox; it can block subprocess credential/OAuth token access needed by `claude-cli`.

**Recovery.** Switch the affected role to any non-`claude-cli` subscription provider, then rebind the stalled tasks to the new catalog entry. `gpt-5.5` was the OpenAI example used in the 2026-06-27 recovery; use the current valid non-Claude subscription model when that rotates.

```
.\mcg-orchestrator.cmd agent Tester OpenAI gpt-5.5
.\mcg-orchestrator.cmd agent Reviewer OpenAI gpt-5.5
.\mcg-orchestrator.cmd agents
.\mcg-orchestrator.cmd reassign-agent <goal-prefix> <tester-task-number> <new-tester-agent-id>
.\mcg-orchestrator.cmd reassign-agent <goal-prefix> <reviewer-task-number> <new-reviewer-agent-id>
.\mcg-orchestrator.cmd conduct <goal-prefix> --policy Permissive
```

If a `conduct --loop --watch ...` is already running, the reassigned tasks are dispatchable on the next tick; otherwise run `conduct <goal-prefix>` or restart the loop.

Notes that will save you time:
- Long text belongs in throwaway files: `retry`, `note`, `progress`, `verify-manual`, `adjudicate`, `recover`, `answer`, and `add-task` all accept `--text-file <path>`; `goal` accepts `--brief-file <path>` (also `--text-file`); `backlog-add` accepts `--body-file <path>` (also `--text-file`). Delete the scratch input after the command succeeds.
- `subscription-dispatch <task> --confirm-limit-review --text-file <path>` records a long usage-limit review note without putting it on the command line.
- A loop **crash** can leave in-flight tasks reconcilable, but it can also leave a goal in `Failed` lifecycle that `recover` followed by the conductor sweep clears. A graceful `.conduct-stop` follows the detach/fallback behavior documented in §1.
- Verification roles (Tester/Reviewer) legitimately change no files; the dispatch gate accepts their `WORKER_RESULT` as evidence. If a verification task still won't pass, `verify-manual <n> passed --text-file <path>` records an operator pass.

#### Committing after a repair versus a failed Developer round

- After a manual worktree repair, such as a stash pop or a privileged rebase finish, commit the repair on the goal branch.
- Leave a failed Developer round's uncommitted output in the worktree, including when it is present during a manual repair. Route the Developer task so the pre-dispatch failed-round checkpoint can commit the output and record a `Committed` decision bound to that dispatch. A hand-commit can leave the checkpoint with a clean worktree and later Tester findings without a Developer owner.

---

<a id="stuck-goal-signatures"></a>
### Stuck-goal signatures

Use `attention show <goal>` and typed goal/attempt state to identify the signature before acting. Poll each recovery intent with `operator-intent-status <intent-id>` to `Applied`; `Pending` is not delivery evidence. Do not bypass the gate.

**1. Verifying with no live gate**

Detector: goal `Verifying`, all tasks Completed or Cancelled, newest timeline event at least 30 minutes old, no live acceptance attempt, no unreconciled grouped gate membership, no landing evidence, and a resolved branch head.
The conductor rechecks case G and applies `reopen-regate` on the last Completed task in the detecting tick. The receipt includes `steward-case=G`, the candidate head, quiet-since time, and detection evidence. After two applied conductor regates on the same candidate head, another eligible detection raises `stranded-verifying-repeated` and cites both receipts. Landing, a different candidate head, or an applied operator decision releases the hold. The operator decisions are `adjudicate --goal <goal> <last-completed-task-number> reopen-regate`, `adjudicate ... route --cause <cause>`, `adjudicate ... close`, `park-goal`, and `abandon-goal`. Supply the note and evidence for adjudication as usual. Operator decisions leave the two-regate allowance for that head intact.
Evidence: quote goal/task ids, `quiet-since`, minutes quiet and the 30-minute threshold, task counts by status, absence of live/grouped attempts and landing evidence, head, verbatim WORKER_RESULT, and the intent/decision receipt.
Owning fix: this goal `b182b6d4` (Steward case G); incident backlog `341a7ba0`.

**2. Superseded, already-upstream goal still queued for gates**

Detector: a Verified goal has sweep blocker `completed-branch-superseded` with `cleanup=retirement required`; Verifying goals are not checked for content equivalence.
Remedy: none automatic. The goal lands through its own gate; if a passed train holds it, inspect another member for signatures 5 and 6. The sweep retires only Completed goals, and the Verified goal still has outstanding Acceptance-owned obligations. Retiring past those obligations would substitute git cherry equivalence for gate evidence and requires an owner decision.
Evidence: quote the sweep blocker, goal status, git cherry equivalence, pending obligation ids/versions, and the train member actually holding landing.
Owning fix: owner decision required for the `3f5ffcb2` shape; comparison goal `f99566c7` landed through its train with obligations satisfied.

**3. Stale worker build scope after a gate squash**

Detector: dispatch fails every tick with `Worker build scope Git merge-base failed (exit=1)`.
Remedy: in that goal worktree, rename `.orchestrator-context/worker-build-scope.json` to `worker-build-scope.json.retired` so the next dispatch can establish a current scope.
Evidence: quote the merge-base failure, old scope baseline and current head, retired file path, and the next dispatch/build receipt.
Owning fix: goal `83db4cfc`.

**4. Same-row size-ratchet conflict**

Detector: merge conflict in the same source-size ratchet ceiling row after main and the goal both changed its measured source.
Remedy: merge main in the goal worktree, set the row to the merged tree's measurement using the rule at `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceSizeRatchet.cs:579-615` (sum line counts for the matching partial class across eligible source files), commit at once, then `adjudicate --goal <goal> <task-number> route --cause MainDriftConflict --text-file <note> --evidence <reference>`.
Evidence: quote the conflicted row, merged-tree measurement and contributing files, merge commit, and applied route intent.
Owning fix: backlog `234b30e4`.

**5. Stale Planner evidence wait under a superseded brief**

Detector: `attention show <goal>` lists an open Planner evidence wait whose criterion or brief version has been superseded by the current revision.
Remedy: `attention answer <goal> <id> --text-file <note>` naming the superseding revision and explaining how it settles that wait; use the exact id displayed by `attention show`.
Evidence: quote wait id, old and current brief/criterion versions, superseding revision, and the durable answer receipt.
Owning fix: backlog `7170763e`.

**6. Passed grouped receipt held on evidence waits**

Detector: the grouped gate receipt passed, but one or more members still have open evidence waits that hold the train.
Remedy: answer each wait with `attention answer <goal> <id> --text-file <note>`, citing the grouped receipt id and its TRX for that member and criterion.
Evidence: quote receipt id, candidate/member identity, TRX path and passing result, wait ids, and each durable answer receipt.
Owning fix: goal `4ebdcef5`.

---

<a id="steward-and-author"></a>
## Steward and Author

### Steward: bounded recovery

The Steward detects three recovery cases and builds retry feedback containing the current criteria, trigger evidence, a decision procedure, diagnosis and instruction. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.cs` ::ConductorStewardTriggerKind; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardRetryTemplate.cs` ::Compose.)

| Trigger | Retry instruction |
|---|---|
| Developer no-change/no-commit rejection with a confirmed failing candidate | Reproduce the named failing test on the same candidate and input, quote the assertion, fix it and recheck. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.cs` ::Detect and ::TryFindConfirmedRed; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardRetryTemplate.cs` ::Compose.) |
| Planner output contract rejection (`planner-output-contract-rejected`) | Check each citation against an exact tracked path at HEAD and each required mapping field against the output contract. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.cs` ::Detect; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardRetryTemplate.cs` ::Compose.) |
| Acceptance failure naming a disabled-collection class added by the candidate, with its collection resolved | Rename the class so its name contains the required acceptance-lane substring for that collection, then check the collection guard. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.cs` ::Detect; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardDeterministicRoute.cs` ::BuildCollectionText.) |

Recognized Planner and collection-guard diagnostics can produce a deterministic route; otherwise the Steward invokes a model round. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardDeterministicRoute.cs` ::TryBuild; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardHost.DeterministicRoute.cs` ::StartRound.)

A permitted proposal submits an Agent-actor `adjudicate` intent with a `route` payload for the triggering task; the route policy permits only `NewTestFinding` or `ContractClarification` causes and reversible actions. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardHost.cs` line 305; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardAdjudication.cs` ::ConductorStewardRoutePolicy.RejectionReason.)

The Steward may close a task for admitted cases D and E. It routes other admitted actions to a worker or raises an owner question. A rejected proposal, an explicit `ask-owner`, or a recurring trigger after an applied route raises a question, holds the goal with `steward-owner-question`, and emits `goal-escalation`. The conductor handles case G directly when Steward servicing is enabled. On startup it closes pending historical `VerifyingWithoutLiveGate` triggers as superseded.

Under the workspace's orchestrator directory, `steward-triggers.db` tracks triggers and `steward-rounds/` holds timestamped JSON model-round receipts containing the trigger, session, exit code, output and failure. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardHost.cs` ::CreateDefault; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardModelRound.cs` ::WriteReceipt.) Outcomes appear as `steward` events in `logs/conduct-events.log`; owner questions also appear in `goal-events/`. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardHost.cs` ::Record and ::Question; `src/Mcg.AgentOrchestrator.App/Orchestration/OrchestratorWorkspace.cs` ::ConductEventsLogPath and ::GoalLifecycleEventsDirectory; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductEventLogWriter.cs` ::CurrentFileName.)

To turn the Steward off, set `MCG_ORCHESTRATOR_STEWARD_ENABLED` to `false` (case-insensitive) or `0` before starting the conductor; unset means enabled, and the setting is read when the default host is created. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardHost.cs` ::EnabledEnvironmentVariable and ::CreateDefault.)

### Author: evidence-backed answers

The Author handles unanswered, nonterminal clarification items with a `spec-clarification:` correlation key and open `SpecClarification` human-input requests attached to a `WaitingForHuman` task; it skips items with a pending or claimed human answer intent. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorItems.cs` ::Detect and ::HasQueuedHumanAnswer.) Its checked answer is submitted as an Agent-actor `answer` intent with source-line evidence references and recorded as `answer-submitted`. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorOwnerClassCheck.cs` ::Evaluate; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::SubmitCheckedAnswer.)

The Author escalates model `ask-owner` results, acceptance-feasibility forks, and answers flagged for authority widening, acceptance weakening, spending beyond budget, irreversible action, external disclosure or missing source-line evidence. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::ProcessCompleted and ::SubmitCheckedAnswer; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorOwnerClassCheck.cs` ::Rules and ::Evaluate.) Escalation records `owner-question`, holds the goal with `author-owner-question`, and emits a `goal-escalation` conduct event plus a goal lifecycle escalation. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` line 213 and ::Escalate; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorOwnerQuestion.cs` ::Raise.)

Claim state lives in `author-claims.db` under the workspace's orchestrator directory, in the `author_claims` table: `identity`, `claimed_at`, `outcome` and `intent_id` identify the item, round and submitted intent; active outcomes are `in-flight` and `ready`. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::CreateDefault; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorClaimStore.cs` ::Open, ::TryClaim and ::Preserve.) Completion outcomes include `answer-submitted`, `owner-question`, `model-failure`, `unparseable`, `submit-failed`, and `superseded` when the item is no longer eligible, including when a human answer is already queued. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::Harvest, ::ProcessCompleted, ::IsStillEligible and ::SubmitCheckedAnswer; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorItems.cs` ::HasQueuedHumanAnswer.)

An Author model round has a ten-minute process timeout; its JSON receipt records exit code, output and failure in `author-rounds/`, and outcomes emit `author` conduct events in `logs/conduct-events.log`. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorModelRound.cs` ::DispatchAsync and ::WriteReceipt; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::CreateDefault and ::Record; `src/Mcg.AgentOrchestrator.App/Orchestration/OrchestratorWorkspace.cs` ::ConductEventsLogPath; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductEventLogWriter.cs` ::CurrentFileName.) To turn the Author off, set `MCG_ORCHESTRATOR_AUTHOR_ENABLED` to `false` (case-insensitive) or `0` before starting the conductor; unset means enabled, and the default host reads the setting at creation. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::EnabledEnvironmentVariable, ::ResolveEnabled and ::CreateDefault.)

#### Author subscription selection and fallback

The `conductor-author` entry in `model-functions.json` owns Author launch selection. With no entry, Author keeps the Claude `sonnet` default. An explicit `Subscription` accepts `claude-cli` or `codex-cli`; it never selects a paid API from the binding's `Model`. Codex uses the existing CLI authentication, effective model normalization and default subscription reasoning effort. Claude retains plan permission mode; Codex always uses the read-only sandbox. The prompt, answer validation, evidence requirements, owner escalation and Agent-attributed answer intents apply to both.

For a Claude primary with one Codex alternate, configure the binding's subscription fields as follows (retain its existing `Purpose`, `Lane` and `Model` fields):

```json
"Subscription": { "WorkerProfileName": "claude-cli", "ModelAlias": "sonnet" },
"SubscriptionFallback": { "WorkerProfileName": "codex-cli", "ModelAlias": "gpt-6.1-sol", "ReasoningEffort": "high" }
```

The alternate is considered only after a failed invocation supplies authoritative provider diagnostic or whole-invocation refusal evidence. Echoed source/prompt text, authentication failure, invalid transport, cancellation and timeout do not independently authorize fallback. There is one alternate and a shared two-invocation item allowance: its second invocation is reserved in `author-claims.db` before launch. Interrupted second invocations remain consumed across shutdown/restart. Missing, unsupported, same-provider or unavailable alternates and spent allowances emit explicit terminal reasons and leave the item for operator action. Healthy primary execution does not inspect or launch the alternate.

Each `author-rounds/` receipt records actual `launcher`, effective `model`, `reasoningEffort`, `roundId` and `attempt`. An alternate receipt links `primaryReceipt` and carries `primaryExhaustion` with diagnostic provenance and verbatim reset/cooldown text; the original exit status and raw diagnostics remain in the primary receipt. An absent reset time stays unknown. A round can contain two sequential ten-minute process invocations.

Before accepting a candidate Codex path, the operator runs an isolated clarification grounded in source or brief evidence, records candidate/item/round identity, and inspects both the successful Codex receipt and resulting Agent-attributed answer intent. This real subscription check belongs to the operator; deterministic tests use fake processes and isolated stores and cannot satisfy it.

### When to defer and when to intervene

1. For a clarification or human-input item, give the Author about ten minutes, then inspect that item's `author_claims.claimed_at`, `outcome` and `intent_id` before answering. The ten-minute allowance follows the model timeout, while claim state distinguishes a round still awaiting processing from a completed one. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorModelRound.cs` ::DispatchAsync; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorClaimStore.cs` ::TryClaim, ::Preserve and ::Complete.) If it remains `in-flight` beyond `claimed_at` plus ten minutes and no conductor is running, treat the round as failed for this procedure; do not wait indefinitely for that claim. Claims are inserted once with `INSERT OR IGNORE`, and normal shutdown records unfinished rounds as `model-failure`. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorClaimStore.cs` ::TryClaim; `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::Stop.) For any other `in-flight` or `ready` claim still pending after the allowance, stop passive waiting and inspect conductor progress and goal holds before proceeding: a `ready` claim is skipped while an owner-question hold excludes the goal or another round for the goal is running. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::Harvest and ::HarvestReady.)
2. Answer by hand only when the claim is `owner-question`, the round failed (`model-failure`, `unparseable` or `submit-failed`, or the failed-round condition in step 1), or the Author's answer is wrong; read the escalation or round receipt first, when available. These outcomes and receipts are recorded by `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorHost.cs` ::Harvest, ::ProcessCompleted and ::SubmitCheckedAnswer, and `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorAuthorModelRound.cs` ::WriteReceipt.
3. Correct a wrong answer by superseding it rather than submitting a duplicate: use `supersede <goal-id> <item-id> --text-file <replacement-file>` for both a collaboration clarification and an answered human-input clarification, using the corresponding clarification or request id. (`src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Tasks.cs` lines 621-640 and line 656.) A duplicate answer to a resolved item is rejected. (`src/Mcg.AgentOrchestrator.App/Orchestration/OperatorIntentCoordinator.Answers.cs` line 72 and line 108.)
4. For any of the three Steward trigger kinds, let the round finish and inspect its `steward` outcome event before retrying by hand; if it submitted a route, check that intent's outcome before issuing another retry. Route submission and reconciliation are recorded separately. (`src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardHost.cs` ::Record and ::ReconcileSubmittedRoutes.)

---

### Holding work until something else lands

The table above is for goals that are stuck. This is for a goal that is running fine and should not be, because a fix it needs is still on its way. Decide by asking what event ends the hold.

| Situation | Verb | What it does |
|---|---|---|
| A new goal needs another goal's change | `goal --brief-file <path> --depends-on <goal>` (repeatable) | Records the link when the goal is created. The goal is held until the dependency lands. File it now; do not keep the brief back by hand. |
| A goal already in flight is burning host time or paid rounds for a cause that has its own fix goal | `goal-depends <goal> --on <fix-goal>` | Holds the goal at the dispatch-start gate. Work already in flight finishes. The goal resumes by itself when the fix lands, and reports `held reason=waiting_on_dependency_<id>` until then. |
| A goal should stop and nothing in the system will tell us when to resume | `park-goal <goal> --text-file <path> --confirm-goal-park` | Stops it until someone runs `unpark-goal`. If you can name the landing that ends the hold, use the dependency instead. |
| One running worker round is wrong | `cancel-dispatch <task-number> --goal <goal>` | Stops that process. It does not hold the goal. |

When a plain-brief filing cites a live goal with a waste cue in its Measured premise, filing output now proposes `DEPENDENCY_SUGGESTION goal=<new8> cited=<cited8> status=<cited status> command=goal-depends <cited8> --on <new8>` to hold the cited goal until the new fix lands; applying the hold remains the operator's judgment.

When you find a goal wasting gate-host time or paid rounds and the cause has a fix filed or in flight, link the two in the same turn and say so in your report. Reporting the waste and leaving it running is the mistake this section exists to prevent (2026-11-12: a goal's 1,490-class evidence run competed with gates for hours after the cause was known and a fix was filed).

Before adding the link, read what is in flight for the goal (`Get-GoalCard`, the latest evidence attempt) so you can say what will finish and what will wait. After adding it, confirm the next tick reports the dependency hold.

## 6. Autonomous conductor-loop lifecycle

This section describes what the loop does on every goal's behalf so you can verify it ran correctly and know when to intervene.

### 6.1 Goal-state lifecycle

Each goal advances through `GoalLifecycleState` identifiers in order:

```
Created
  → WorkspaceReady          # isolated git worktree created at .orchestrator-worktrees/<8-char-prefix>
  → Dispatched              # first eligible task sent to a role-matched worker
  → Running                 # worker process active; loop ticks poll for output
  → AwaitingVerification    # worker exited; acceptance suite queued
  → Verified                # acceptance suite green; change-risk gate evaluable
  → Merged                  # goal branch merged into main (landing action)
  → Recorded                # SQLite dogfood-log entry written
  → CleanedUp               # worktree removed; goal is terminal
```

Off-path states you will see in escalations: `AwaitingClarification` (refiner raised questions), `AwaitingHumanInput` (conductor needs an operator decision), `Failed` (a task exhausted retries), `Blocked` (operator hold). These stop the normal sequence; use §5 to clear them.

**Loop-exit and handoff conditions.** A plain `conduct --loop` batch run halts automatically and prints `LOOP_STOP reason=all-done-or-escalated` when every active goal has reached a terminal state (`CleanedUp`, `Failed`, `Blocked`) or been escalated. Goals created *after* a plain loop started are **not** picked up after that terminal stop — start a new `conduct --loop` to process them. Landing conductor infrastructure triggers a drain/build/self-check activation by default. `MCG_ORCHESTRATOR_SELF_RELAUNCH_ENABLED=false` disables this path; use the manual bounce in §1 then. `LOOP_RELAUNCH_ROLLBACK` or `LOOP_HANDOFF_FAILED` reports a failed handoff, while `ACTIVATION_REVERTED` reports a successor that failed during its healthy-tick window and names both builds and the reason. Separately, when `--max-duration` expires while active work remains, the continuity supervisor stages repository HEAD, waits for the successor's `LOOP_READY` line (emitted after lease acquisition, state load, the pre-loop terminal sweep, and the provider hold seed), and emits `LOOP_HANDOFF` with both source commits on success or `LOOP_HANDOFF_FAILED` with the typed cause before falling back to the incumbent command. Manual relaunch is still needed after a deliberate `.conduct-stop`/Ctrl-C, after creating new goals following an all-done stop, and once after landing a change to the handoff implementation itself because the already-running supervisor is old code. Use `conduct --loop --daemon` only for controlled active-goal intake: it stays alive on an empty backlog and picks up goals submitted later, but it is not a safe "drain the backlog" mode.

### 6.2 Orchestrator-commit-on-behalf + merge to main

Workers write files only inside their isolated worktree (`.orchestrator-worktrees/<prefix>`), on branch `goal/<prefix>`. When a worker succeeds with uncommitted changes, the conductor auto-stages and commits them before running the acceptance suite. Follow the [worktree repair and failed Developer round rule](#committing-after-a-repair-versus-a-failed-developer-round) when recovering a worktree. A successfully landed goal produces two paired commits visible in `git log main`:

```
Orchestrator-committed worker edits for goal <full-goal-id>
Integrate goal/<prefix>: <goal-title-slug>
```

The first commit is made on `goal/<prefix>` inside the worktree. The second merges that branch into `main` via the `integration` branch (fast-forward). If you see both commits for a goal, the loop ran to completion for it. If you see only the first, the acceptance gate or change-risk gate stopped the landing — `status <goal>` and `next <goal> --full` explain why.

If the worker ran at low integrity and git metadata under `.git\worktrees\<prefix>` rejects `index.lock`, the worker may exit 0 with a correct dirty worktree and no commit. Treat that as operator recovery, not an implementation failure: inspect the diff, run focused tests, commit the worker changes from a normal-integrity shell, then record manual verification and run acceptance.

### 6.2.1 Split-history rebase materialization

With `core.autocrlf=true`, a rebase can replay a byte-exact content commit before the later commit that declares the path `-text`. Git can exit 0 with the final blob and attributes correct while the working file remains CRLF-materialized; porcelain status may report it dirty or remain cache-blind. `workspace rebase <goal-prefix>` therefore treats Git exit 0 as provisional: `GoalWorktrees` scans tracked EOL materialization independently of porcelain status, then verifies the resolved worktree, branch/index/blob identity, effective attributes, operation state, raw bytes, and final clean status before reporting integration readiness.

When every dirty path is a tracked regular file with a clean index, effective `-text`, no binary/filter/diff driver, and a byte difference proven to be CRLF-only, `GoalWorktrees` preserves exact preimages under the worktree Git metadata, checks out only those paths, and prints a rematerialization receipt naming the writer, paths, and preimage directory. Any semantic or unowned change, bare-CR/mixed binary shape, unsupported mode, active Git operation, identity drift, command failure, or incomplete verification returns `IncompleteMaterialization` and refuses readiness. Inspect the named worktree and preserved preimages; copy any preimages needed for later diagnosis before `workspace remove`, because worktree removal deletes their per-worktree Git metadata. Do not reset the branch, rewrite its history, change expected hashes, waive whitespace gates, or apply process-wide conversion flags.

### 6.2.2 Manual landing for escalated risk

Security-risk and build-system goals may intentionally stop at the landing gate even after acceptance passes. When the escalation is only "review before landing", land out-of-band from the repository root on the main checkout and record it:

```powershell
git diff --stat main...goal/<goal-prefix>
git diff main...goal/<goal-prefix>
git switch -c verify/<goal-prefix> main
git merge --no-ff goal/<goal-prefix>
# run the goal's own new test classes here, on the scratch branch
git switch main
git merge --no-ff goal/<goal-prefix>
.\mcg-orchestrator.cmd goal-mark-landed <goal-prefix> --confirm-goal-mark-landed
```

Use this only after reviewing the diff and confirming the branch is the intended `goal/<prefix>`. Pre-landing verification merges happen on a scratch branch such as `verify/<prefix>`, never on `main`; `main` moves only at the actual landing step. Until the c0624af9 verification fix lands, a goal can reach `Verified` without executed self-tests, so before any hand-landing run the goal's own new/changed test classes and keep the receipts. `goal-mark-landed` records the out-of-band merge, writes a durable retired terminal disposition, and lets the conductor continue record/cleanup steps; it is not a replacement for acceptance or review.

### 6.2.3 Optional remote mirror

Remote mirroring is optional functionality, disabled unless `config/mirror.json` opts in. The conductor owns publication of fleet-adopted builds through the separate policy-controlled scan and push path in section 6.2.4. That path does not enable or change optional mirror behavior.

For repositories separately authorized to use the optional feature, the file names git remotes already configured in the repository; the conductor uses plain `git push`, so it works with GitHub, GitLab, Gitea, Bitbucket, and bare SSH/filesystem remotes without forge APIs. This configuration illustrates the capability, not an instruction to enable it here:

```json
{
  "enabled": true,
  "remotes": ["origin", "backup"],
  "push": { "main": true, "goalBranch": true, "tags": true }
}
```

When that optional feature is enabled, after a durable landing the conductor enqueues mirror debt and starts a trusted background mirror worker; later conduct/reconcile ticks start the same background worker for due retries. The terminal sweep does not run `git push` inline. Each remote is independent: reachable remotes can push while unreachable/auth-failing remotes record `conductor:mirror:<remote>` as `MirrorFailed classification=TRANSIENT` and retry on later ticks with backoff. Mirror state lives in `.orchestrator/git-mirror-state.json`; mirror failure never escalates the goal or blocks record/cleanup. Optional mirror debt is independent of adopted-build publication.

<a id="operator-publication-after-an-accepted-landing"></a>
### 6.2.4 Publication after fleet build adoption

The conductor owns pushing each fleet-adopted build. Required acceptance, review, change-risk gates, post-landing canary checks and applicable restart/activation handoffs remain prerequisites. Publication starts only after `FLEET_BUILD_ADOPTED` is recorded with empty `pending=` and `failed=` lists. A clean scan never waives those prerequisites.

Set `adoptedBuildPushEnabled` in the home project's `conductor-policy.json` in its orchestrator state directory to enable automatic publication (default `false`). The trigger reloads the policy at each finalized adoption; no restart is needed to change the switch. `LOOP_START` records the setting. Automatic publication targets the configured `origin` remote's single push destination and the workspace integration branch. Multiple push destinations, an absent target branch or a failed fetch hold publication; the service never creates a remote branch or changes remotes.

Generic patterns live in `config/adopted-build-leak-patterns.json`. The operator must create `leak-scan/owner-patterns.json` under the per-user orchestrator data root. Both files use a JSON object mapping pattern names to regular-expression strings. The private file must cover the operator's absolute home paths and mail name, using JSON-escaped regex syntax. Never commit it or its real values. Missing owner patterns hold with `owner-patterns-missing`; empty, malformed or unreadable pattern files also hold.

The service resolves the adopted commit once, fetches the actual push destination's branch, requires that refreshed tip to be an ancestor of the adopted commit, and scans only added text lines in the unified diff from that tip to the adopted commit. Generic families cover GitHub tokens, provider secret keys, AWS access-key IDs, PEM private-key headers and Slack bot/user tokens. This is bounded pattern evidence over that diff; it does not scan outgoing historical versions, commit messages or binary payloads.

A clean scan permits one ordinary push of the exact adopted SHA with one explicit branch refspec. A later local commit is never included. There is no force option, tag publication or goal-branch publication. A concurrent remote advance can reject the push; it is held without retrying or forcing. The service then queries the same destination with `ls-remote` and requires the observed branch SHA to equal the scanned SHA.

Success appends `ADOPTED_BUILD_PUSHED commit=<sha> remote=<name> added_lines=<count>`. A scan hit, non-fast-forward, missing patterns, git failure or failed post-push verification appends `ADOPTED_BUILD_PUSH_HELD reason=<reason>` and raises an operator attention item. For non-default repositories, these events also carry `repository=<key>` after the remote field. Attention contains file and line locations for every match, or the failure reason; home attention supplies the next `push-adopted` verb, while non-default attention identifies `repository=<key>` and directs manual publication from that checkout. It never includes matched content, private patterns, git stderr or destination URLs. A `push-unverified` hold means the push may already have reached the destination; inspect the remote before retrying.

For an operator retry after resolving the hold, run `push-adopted <commit> [--remote <name>] [--branch <name>]`. Defaults are `origin` and the workspace integration branch. This explicit command uses the same scanner and service and does not require the automatic switch. Exit 0 means pushed and independently verified; exit 1 means held or invalid arguments. Review the attention item and conduct events before retrying, and retain bounded publication evidence in the existing goal/operator records. Do not waive a finding, repair history, force-push or broaden the destination through this verb.

### 6.2.5 Multi-repository goals

1. **Declare repositories.** Use plain `goal` mode with one `--repositories default,<key>[,<key>...]` flag. Include `default` for the home repository and use registered project names for the other keys; choose this mode when creating a multi-repository goal instead of the simple, run or backlog intake modes. For a prepared brief, run `.\mcg-orchestrator.cmd goal --brief-file <path> --repositories default,<key>`.

2. **Scope each repository.** In the brief's `## Scope` section, put paths relative to their own repository under a label on its own line. Use `In scope:` for home and `In scope, <description> (key <key>):` for another declared key. For example, replace `companion` with the registered key:

   ```text
   ## Scope
   In scope:
   - `src/HomeFile.cs`
   In scope, companion repository (key companion):
   - new `src/CompanionFile.cs`
   ```

   Put the whole word `new` before each not-yet-existing path on the same line, under that repository's own label. Scope resolution keeps existing paths or paths declared new for that key. If intake warns that a scope key is undeclared, correct the label to a declared key and resubmit the scope; that block's paths were ignored.

3. **Request evidence and review every candidate.** Have the Tester set `repository` to the declared key in its `evidence_request`, alongside the `selections` entries containing `test_project` and `test_class`. The conductor routes this request using that repository's own engine settings; an omitted key or `default` selects home. If refused with a declared-key list, correct the key; if the target is unavailable, resolve the named target failure before requesting again. The Reviewer reads `diff-summary.<key>.md` and `diff.<key>.patch` in worker context for each non-default key. A `not yet provisioned` notice means no candidate diff is available yet; obtain the candidate artifacts before completing review. Report a missing repository artifact as a review blocker.

4. **Inspect tuple landing.** Treat landing as an ordered sequence of repository landings. If it fails, inspect the `multi-repository-landing-failed` hold: it names the failing repository, the landing error, compensating commits as `key:sha`, and keys requiring manual repair. Use those receipts to inspect compensation and determine which repositories need operator repair.

5. **Repair the hold.** First inspect `Manual repair required`. If it lists keys, keep the goal held and escalate those keys and the failure receipts to the operator: the repair verb refuses with `manual-repair-required` while the failure record lists any key, even after checkout repairs. If the list is empty, resolve the reported landing cause, then invoke `.\mcg-orchestrator.cmd repair-multi-repository-landing <goal-prefix>`. This queues repair for the next conductor tick. After successful repair, re-gate every declared repository before landing again. The registered usage is:

   ```text
   Usage: repair-multi-repository-landing <goal-prefix> [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--json]
   ```

6. **Publish each repository.** Complete the acceptance, review, canary and applicable restart/activation prerequisites in section 6.2.4 for home adopted-build publication. After finalized home adoption, with publication enabled and no pending or failed fleet members, the conductor pushes each declared non-default repository's landed commit to its configured integration branch on `origin`, using the home generic and owner leak-pattern files. This requires the tuple's landed `default` commit to equal the adopted home commit; an unmatched adoption performs only home publication. Matching records run in goal-id order and their non-default keys in declared order, collapsing identical key/commit/branch attempts. Each attempt emits `ADOPTED_BUILD_PUSHED` or `ADOPTED_BUILD_PUSH_HELD` carrying `repository=<key>`. A HELD home or non-default repository does not stop the remaining repositories. Manually publish only a HELD repository after resolving its hold, from its own checkout; `push-adopted` retries home publication.

### 6.3 Concurrency caps

Build GC controls are off by default: `buildGcConserveMemory=false`, `buildGcConserveMemoryLevel=5`, and `buildGcHeapCount=0`. Conserve memory independently sets `DOTNET_GCConserveMemory` to the level when enabled; a positive heap count independently sets `DOTNET_GCHeapCount` in uppercase hexadecimal (16 becomes `10`), which acts only on Server GC processes such as csc. These keys reach worker build checks, completion and exit-reconcile builds, solo gates and focused-evidence attempts, and grouped gate attempts (cohorts and merge trains). Worker builds read the file once per invocation before the project loop, completion builds read it at each launch, and gate and focused-evidence attempts capture the adopted policy after the next tick's `POLICY_RELOAD`; existing attempts retain their snapshot and builds already running keep their environment. The conductor must run without `--policy` for file reloads. A/B three windows of similar load: **baseline** (conserve false, heap count 0), **heap count 4** (heap count 4, conserve off), and **conserve level 5** (conserve true at level 5, heap count 0). Confirm one `POLICY_RELOAD` at each switch and compare csc peak working set and build wall time per build kind (worker build check, completion build, gate lane). Revert by returning to baseline values. In the baseline, gates and completion builds still inherit whatever `DOTNET_GCConserveMemory` the conductor was launched with (`mcg-orchestrator.cmd` sets 7), while worker build checks get none; record that inheritance in each comparison. An explicit heap count may change DATAS behavior and raise memory, so measure rather than assume a reduction.

Build-root age retention is off at `buildRootRetentionDays=0`; the owner sets the window in days (1 to 365). The independent `terminalBuildRootMaxBytes` aggregate goal-root budget defaults to null (absent or null means no budget); 0 is a real zero-byte budget. Budget pressure permits reclaiming eligible terminal roots inside the window, oldest lease first, while non-terminal, registered and live-owner roots stay protected. At most 2 roots are reclaimed per sweep, and each enabled sweep writes one `SWEEP_BUILD_ROOT_RETENTION` line with `size-budget-bytes`, remaining `goal-root-bytes`, `retained-not-terminal-bytes`, `retained-window-bytes`, combined `retained-owner-bytes` and `incomplete-roots`. Links are excluded; incomplete measurements show lower bounds (`>=N`) or `unknown` and cannot trigger budget deletion of that root. Lease-less or foreign roots that no registered store knows are reclaimed after the age window by the `SWEEP_UNSTORED_BUILD_ROOT_RETENTION` pass, 25 inspections and 1 GiB per sweep. The stored and unstored retention passes append `reclaimed-bytes-by-reason` to their summaries before any store-availability fields. The stored pass reports `age` for roots outside the window, `size-budget` for roots reclaimed solely under budget pressure, and `leftover` for folders from earlier sweeps. The unstored pass reports `lease-aged` for expired leases and `lease-absent` for missing lease folders or files. The comma-separated `reason:bytes` entries sum to `bytes=`, and the field reads `none` when zero bytes were reclaimed. A sweep with candidate goal roots, an effective window of zero days, and no byte budget writes one `SWEEP_BUILD_ROOT_RETENTION window-days=0 reclaimed=0 bytes=0 skipped=0 reasons=retention-disabled` line. This includes an absent window key or an unreadable policy when no budget applies. A sweep with no candidate goal roots emits no build-root retention line.
Each owned-root sweep also emits one `SWEEP_TREE_OUTPUT_STORE_RETENTION` line, including when `buildRootRetentionDays=0`. The sweep applies one aggregate `treeOutputStoreMaxBytes` budget (default 20 GiB) across the isolated root's repository stores, alongside each store's publish and restore trimming. It evicts eligible entries oldest last-write first, up to 100 per sweep. It skips linked, unreadable or held stores and never follows links. The line reports remaining `stored-bytes` for measured stores only, the resolved `size-budget-bytes`, `reclaimed` entries, their reclaimed `bytes`, and `skipped` stores counted once each when skipped wholly or partly. A positive `skipped` means unmeasured stores may hold more bytes and budget enforcement is best effort. The `reclaimed-bytes-by-reason` field reads `tree-output-store:<bytes>` when bytes were reclaimed and `none` when zero bytes were reclaimed.

Three independent constraints bound useful parallelism:

**Paid-worker admission capacity.** `maxConcurrentPaidWorkers` is bounded by the paid-worker admission pool, currently 9. This is a memory-headroom limit, independent of build capacity: the 47.9-GiB operator host recorded a paid-worker peak of 1,750,343,680 bytes on 2026-08-08, and allocating no more than one third of physical memory to paid workers gives `floor(51,385,864,192 / 3 / 1,750,343,680) = 9`. The remaining two thirds cover the OS, builds, and acceptance gates. A gate-ready goal reserves one admission slot, so the effective cap is at most 8 while that reservation is active. `LOOP_START` reports the configured cap, admission capacity, reserved slots, and effective cap; policy-file values above the capacity produce a load warning. This fixed host-derived limit should be revisited when memory-aware admission is implemented.

**Build capacity and test artifacts.** Builds share two machine-wide file locks under the isolated dotnet root. Test execution is not slot-confined: acceptance receipts live beneath `.orchestrator/acceptance-gate-attempts/<goal-id>/`, pre-review focused receipts beneath `.orchestrator/pre-review-evidence-attempts/<goal-id>/`, and operator test commands use invocation-owned directories. Both receipt roots follow the goal artifact retention plan and `Show-TestDurations.ps1` reads both by default. Per-goal build artifacts remain reusable under the isolated dotnet goal root.

Two historical Windows Firewall rule populations can remain on an operator machine. Rules named `MCG-testhost-slot*` belong to the retired stable-slot test hosts and become removable after the slot-free gate has soaked cleanly for at least three days. Prompt-generated, per-executable rules are separate: they may still serve deliberately retained application or worktree executables and must remain until an administrator confirms that each executable path is no longer used.

An administrator may partially reverse the obsolete rule population once:

```powershell
.\scripts\Remove-TestSlotFirewallRules.ps1
```

The script is idempotent, matches only `MCG-testhost-slot*`, and writes every removed rule definition to `.orchestrator/firewall-rule-removal/` before reporting success. Keep that receipt so a rule can be reconstructed if the soak premise proves wrong. It does not inspect or remove prompt-generated per-executable rules. Reversing those requires an elevated, rule-by-rule review in Windows Firewall: verify the executable path is retired, export or otherwise preserve the rule definition, and remove only that confirmed rule. This is a one-time operator action; the orchestrator never mutates firewall policy at runtime.

**Provider rate-limit.** Each worker holds a `claude-cli` or `codex-cli` subscription session. Under heavy load the shared subscription can hit the provider's session rate-limit, causing workers to exit with zero bytes of output and retry in a loop. If you observe this pattern (workers exit-1 repeatedly with empty output), reduce the number of concurrent in-flight goals or stagger goal intake. There is no orchestrator-side setting that bypasses the upstream limit.

---

## 7. State & store map

For a project whose trunk has another name, register it with `project create <name> --root <path> --integration-branch master`. `project show <name>` displays the integration branch. Older registrations and the default workspace use `main`. This first slice configures workspace fallback/diff and landing refs; acceptance and other conductor paths still require the follow-up branch-setting slices before end-to-end operation on such a repository.

Durable state lives in stores, never in `.scratch`.

`project emit-manifest [name] --out <path>` writes a new acceptance manifest from the stored project model and owner answers. Choose a scratch path outside the repository and project model directory with an existing parent; existing destinations and the name `acceptance-manifest.json` are refused. Unanswered gate facts print `Refused:`, `Blocked` and open engine `OwnerQuestion` lines; record those answers with `project answer` and retry. After emission, run `project compare-manifest <name> --manifest <emitted>` and `project compare-manifest-engine <name> --manifest <emitted>` before any installation. For net-health phase 1 evidence, use a scratch path outside the data root too, run both comparisons again against the untouched hand manifest, and record the exact output lines.

`project check-manifest [name]` checks whether onboarding today reproduces the installed manifest byte for byte; omit the name to use the active project, or use `project check-manifest --all` to check every project in name order. It writes nothing and never measures: fresh discovery reuses stored measurements only for units still present, plus the recorded owner answers. Verdicts are `Match`, `Differs` (with a zero-based byte offset, one-based line and bounded installed/learned excerpts), `Refused` (with unanswered facts), `NotInstalled`, `Skipped` for default, or `Unreadable`. A single check exits 0 only for Match; `--all` continues after failures and exits 0 when every project is Match, NotInstalled or Skipped.

| Location | What |
|---|---|
| `.orchestrator/state.db` | the kernel plus goal-intake request ledger: goals, tasks, dispatches, verifications, and keyed `still-committing`/`created`/`failed` receipts (SQLite, single-writer) |
| `.orchestrator/backlog.db` | the backlog (use `backlog-list`/`backlog-add`/`backlog-show`/`backlog-close`; this is the source of truth, not `BACKLOG.md`) |
| `.orchestrator/dogfood-log.db` | dogfood goal-boundary evidence (use `dogfood-log list`/`dogfood-log add`; this is the source of truth, not `DOGFOOD_LOG.md`) |
| `.orchestrator/collaboration-items.db` | clarifications / operator-input items |
| `.orchestrator/experiments.db` | pre-registered experiment specs and single-shot outcomes (`experiment-add`, `experiment-show`, `experiment-decide`). Use `experiment-extend` to record a longer target while the original pre-registered stop count stays recorded. Use `experiment-add-pair <experiment> --baseline <goal-prefix> --comparison <goal-prefix> --reason-file <path>` for an open `goal-cohort` with `incrementalMembers: true`; goals must be undispatched and absent from every open cohort (spec prefixes conservatively reserve matching ids), and optional `pairingRule: lower-brief-sha256-is-comparison` assigns the lower UTF-8 objective digest to comparison. |
| `.orchestrator/agents.json` | the agent catalog (which model each role uses) — see the roster-change caveat below |
| `.orchestrator/logs/conduct-events.log` | canonical structured conduct event stream (JSON lines with `eventKind`; stable path, rotated by size; listen from the current end) |
| `%LOCALAPPDATA%\Mcg.AgentOrchestrator\conduct-sources.json` | labelled absolute conduct log paths for home and the registered projects |
| `.orchestrator/logs/`, `.orchestrator/prompts/` | per-dispatch worker logs (`*.out.log`/`*.err.log`/`*.exit.txt`) and the rendered worker prompts |
| `.orchestrator-worktrees/<goal-prefix>` | the goal's isolated git worktree on branch `goal/<prefix>` |
| `.orchestrator-context/<goal-id>` | worker context artifacts for a goal |

The conductor publishes `conduct-sources.json` at startup and the registry republishes it after a save. An explicit registry directory receives its own source list. The version 1 document lists home first, followed by the registered project sources in label order. Each path is the workspace's current `conduct-events.log` path, including when that file has yet to be created. Readers can reopen the file after a registry change to see the complete replacement. A failed publish leaves the previous document in place and reports `CONDUCT_SOURCES_PUBLISH_FAILED`.

```json
{
  "schemaVersion": 1,
  "sources": [
    { "label": "home", "path": "C:\\src\\mcg-agent-orchestrator\\.orchestrator\\logs\\conduct-events.log" },
    { "label": "tools", "path": "C:\\Users\\operator\\AppData\\Local\\Mcg.AgentOrchestrator\\projects\\tools\\logs\\conduct-events.log" }
  ]
}
```

`landing-approval-held` carries `operator: "decision"` and a `landingApproval` object with `holdId`, `goalId`, `candidate`, `fingerprint`, `matches` (an array of `rule` and `path` pairs), and the exact `approveCommand`. After the grouped admission gate confirms clearance, `landing-approval-released` carries `operator: "outcome"` and the same hold identity. The `event_id` suffix distinguishes recurrences of the same hold. A goal omitted from admission or a failed evaluation leaves an active hold open. A restart recovers holds from the active log and retained rotations. A hold whose event has aged out can be reported again after restart.

`--text-file` is the uniform throwaway vehicle to pass long text past the command-length cap for `retry`, `note`, `progress`, `verify-manual`, `adjudicate`, `recover`, `answer`, and `add-task`. `goal --brief-file <path>` and `backlog-add --body-file <path>` are the preferred command-specific forms, with `--text-file` aliases still accepted by current CLI help. The durable copy becomes the goal objective, task note, verification receipt, answer, or backlog item, so **delete the scratch input** afterward.

### Experiments

Register a trial with `experiment-add --spec <path>`; it prints a stable id, also usable by unique prefix. The JSON spec has this shape:

```json
{
  "hypothesis": "A shorter brief reduces rounds per landing",
  "intervention": { "kind": "brief-or-prompt-change", "description": "Remove the repeated preamble manually" },
  "baseline": { "kind": "before-after-window", "since": "2026-10-01T00:00:00Z", "until": "2026-10-02T00:00:00Z" },
  "metrics": ["rounds-per-landing", "landings-per-hour"],
  "guardrail": { "metric": "productive-rounds", "breachIf": { "metric": "productive-rounds", "op": "<", "changePercent": -10 } },
  "stopRule": { "count": 5, "unit": "goals" },
  "decisionRule": {
    "keepIf": [{ "metric": "rounds-per-landing", "op": "<=", "changePercent": -10 }],
    "revertIf": [{ "metric": "rounds-per-landing", "op": ">", "changePercent": 10 }]
  }
}
```

Intervention kinds are `config-flag`, `policy`, `brief-or-prompt-change`, `model-swap`, and `evidence-only-code-spike`. Baselines are `before-after-window`, `alternating-gates` (with window bounds), `twin-goal` (with `twinGoalId` and a different, non-blank `comparisonGoalId` naming the goal receiving the intervention), or `goal-cohort` (with `baselineGoalIds` and `comparisonGoalIds`). For a twin trial, replace the example's baseline with `{"kind":"twin-goal","twinGoalId":"<baseline-goal>","comparisonGoalId":"<intervention-goal>"}`. For a cohort trial, use `{"kind":"goal-cohort","baselineGoalIds":["<baseline-goal-1>","<baseline-goal-2>"],"comparisonGoalIds":["<comparison-goal-1>","<comparison-goal-2>"]}` in the `--spec` JSON. Older stored specs without `comparisonGoalId` or the cohort lists still load. Optional `epicId` must resolve in the portfolio. The metric menu is `rounds-per-landing`, `productive-rounds`, `expected-overhead-rounds`, `wasted-rounds`, and `landings-per-hour`; select one to three distinct metrics and one different guardrail metric. Stop units are only counted `gates`, `goals`, or `ticks`, with a positive count.

`experiment-show <experiment> [--as-of <timestamp-with-offset>]` prints the spec, stop progress, a fresh `reading: keep|revert|inconclusive`, and a separate stored `outcome:`. A before/after reading compares the baseline window with baseline end to show time. Round metrics retain RoundValueReport's terminal-goal cohort by final dispatch time; landings per hour counts completed goals' earliest `GoalLanded` events in each half-open window divided by its declared duration. Keep and revert rules each require all conditions; conditions compare percentage change `(comparison - baseline) / baseline * 100` with `<`, `<=`, `>`, or `>=`. Conflicting rules, missing data or a zero baseline yield inconclusive. A breached guardrail prevents keep; revert still requires the revert rule. Landings per hour with no landings or zero duration is unavailable. Alternating-gates readings and tick progress remain explicitly unavailable. Goals progress counts terminal goals by final dispatch from comparison start (or creation when no window is recorded).

A twin-goal reading resolves both goal ids by full id or unique prefix and prints the resolved ids. It uses each goal's round totals over an unbounded window, with the twin as `baseline` and the intervention goal as `comparison`, for each declared metric and the guardrail. `--as-of` affects stop progress only for twins. Landings per hour has no per-goal meaning and is unavailable; if a rule requires it, the reading is inconclusive with that metric named. Undeclared, unknown or ambiguous ids, goals that have not landed, missing round totals, ids resolving to the same goal, and zero baseline values also yield inconclusive with the missing metric and any goal diagnostic named. A legacy twin spec without `comparisonGoalId` still shows the available baseline values and an unavailable comparison. Twin readings use the same keep, revert and guardrail rules as before/after readings, including the watcher's guardrail questions and config-flag auto-revert actions described below.

A goal-cohort reading pools each side's round totals: rounds per landing is the side's total rounds divided by its total landed goals, rather than an average of per-goal ratios. Each member resolves by full id or unique prefix; `cohort goals:` lists the resolved ids in spec order, with aliases of the same goal counted once per side. Any unknown, ambiguous, unlanded or totals-less member makes that side unavailable and the reading inconclusive, naming the member and its side; a goal resolved on both sides also makes the reading inconclusive. Registration checks list shape only: both lists must be non-empty, contain no blanks or repeats, and be disjoint, with ids trimmed and compared case-insensitively. Cohorts use the twin reading's unbounded window and keep, revert and guardrail rules. Landings per hour is unavailable, and `--as-of` affects stop progress only.

`hours-to-land` is the mean of per-goal start-to-landing hours, is available only for twin-goal and goal-cohort baselines, and needs a landing event for every member.

For a `config-flag` experiment, an optional intervention `flagTarget` names `fileKind`, `propertyName`, and boolean `valueToApply`. The `conductor-policy` kind allows `acceptanceAttemptBelowNormalPriority`, `cascadeTesterCheapFirst`, and `cascadeMechanicalReworkCheap`. The `remote-lane-executors` kind allows exactly `focusedEvidenceShadow`: true means `focusedEvidence.mode` is `shadow`, false means `off`. The executors mode member must already exist; apply refuses missing, invalid, or mode-absent files without changing their bytes. An absent section or mode reads as off for keep/revert eligibility. Omit `priorValue`: the conductor captures it on first apply. Existing specs without a target remain readable and use the manual intervention flow.

Submit `experiment-apply-flag <experiment> [--operator-actor <actor>] [--actor-kind <human|agent>] [--idempotency-key <key>]`, then poll `operator-intent-status <intent-id>`. This queues the workspace-scoped `experiment-apply-flag` intent; its handler requires an authenticated **Mutate** tier or higher, validates the open experiment and allowlist, captures the prior value before writing, and atomically changes only the named property in `<workspace>/.orchestrator/conductor-policy.json` or the existing `focusedEvidence.mode` token in the host's `.orchestrator/remote-lane-executors.json`, resolved from the workspace execution directory. Other properties, including unknown ones, and formatting are preserved; policy comments are preserved too. An executors candidate is validated with the focused-evidence loader before replacement; the temporary file is flushed to disk before replacement. Both files are untracked host state; apply and revert create no commit or land record. Missing or invalid files are rejected. Replaying an applied flag is a no-op; decided experiments reject apply. Apply failures are recorded on the intent. A missing policy property captures its effective policy default, and revert restores that value explicitly; an absent executors mode is refused before prior capture. **Policy precondition:** run the conductor using the workspace policy file, without `--policy <preset>`; a preset ignores file changes. Follow the conductor restart/relaunch procedure when a running process must reload policy settings.

On each eligible tick, an open, applied config-flag experiment with a **revert** reading or a breached **guardrail** queues one workspace `experiment-revert-flag` intent using the conductor's existing Steward Mutate assurance. This assurance is restricted to revert intents from the `conductor` agent on the `conductor-experiment-revert` channel; it cannot apply a flag. Eligibility requires a captured prior value and the targeted policy or executors file holding the value to apply; prior capture alone does not prove a successful apply. The same handler restores the recorded prior boolean value, mapping it to off/shadow for the executors file, including when the experiment has already been decided. Revert is a host-state edit with no commit. The controller records `refuted` with `operator-intent:<intent-id>` evidence after successful submission; the intent status proves whether the file restoration completed. A stable persisted idempotency key suppresses duplicate intents across ticks and conductor restarts. Submission failure leaves the experiment open for retry and falls through to the existing owner question. There is no revert CLI command in this slice; the revert verb is a typed intent.

A **keep** reading changes no policy or executors file. For an open config-flag experiment with a captured prior value, a met stop rule, a clear guardrail and the targeted file still holding the applied value, the conductor first files the open `experiment-flag-keep-<experiment id>` backlog item to make that value the default and remove the flag, then records `confirmed` with `backlog:<item id>` evidence. Repeated ticks and restart after filing but before deciding reuse the same item; an existing item is preserved, including if an operator has closed it. Successful confirmation skips the owner question. A failed filing or decision leaves the open experiment eligible for retry and falls through to the existing question. Other readings remain an **owner decision**, including interventions without a flag target and keeps with drifted target files; an unmet stop rule alone does not raise a question. Record these once with `experiment-decide <experiment> --outcome <confirmed|refuted|inconclusive> --evidence <reference> --action <text>`. Both evidence and action are required. A decided outcome cannot be replaced, and showing never changes it. Add/show/decide write only the experiment store and read goal state without taking a writer transaction. Delete a scratch spec after add; its durable copy is in the experiment store. Recording the brief-preamble trial is a post-landing Operator step. Use `experiment-extend <experiment> --count <n> --reason <text>` to record a longer target while the original pre-registered stop count stays recorded.

On a conductor tick with eligible goals, the experiment observer reads the current persisted goal history through the same read-only state path as `experiment-show`, including terminal goals excluded from the conductor's working set. An experiment automatically refuted by the flag revert controller or confirmed by the flag keep controller skips owner questions. For other open experiments, the observer appends an `experiment-reading-due` decision event when the experiment reaches its `stop-rule` (goals unit only) or breaches its `guardrail`. The detail carries the experiment id, trigger, observed stop count, stop-rule-met flag, verdict and guardrail-breached flag. The guardrail is evaluated from its own metric even when keep or revert metrics are unavailable, so it can trip before the stop rule is met while `experiment-show` still prints inconclusive. Missing guardrail data does not count as a breach. Each trigger raises one goal-less decision question in the attention queue, keyed `experiment-reading-due:<experiment id>:<trigger>`, asking the owner to run `experiment-show` and record the result with `experiment-decide`. Both triggers can fire for the same experiment. Persisted questions suppress repeat events and items across ticks and conductor restarts, including after acknowledgement; a recovering guardrail does not re-arm them. After a recorded decision, the next eligible tick automatically resolves both trigger questions. Idle ticks skip this observer, and the owner console does not yet display these goal-less questions. Observer failures go to the console error stream and leave the tick running; it opens no goal-state writer transaction.

Two experiments overlap when the union of each experiment's metrics and guardrail shares at least one exact metric name and their active windows strictly intersect. Each window starts at baseline end (or creation when no baseline end exists) and ends at decided-at, or remains open-ended while undecided. Windows that only touch at a boundary, or whose end is at or before their own start, do not overlap; decided experiments still count when their windows intersect. `experiment-add` still stores the new experiment and prints one `overlap:` warning per overlapping experiment with its full id, hypothesis and shared metrics before printing the new id as usual. Overlap only warns and never refuses an add. `experiment-show` appends an `overlaps:` section with each other experiment's full id, open or decided state and shared metrics, or `overlaps: none`; it writes no store and leaves the reading and stored outcome unchanged. Overlap uses the active windows, independently of `--as-of`.

### ast-outline Planner trial

This section pre-registers a Planner-only trial of **ast-outline v1.9.0** before any trial round runs. The owner's 2026-11-14 private-virtual-environment check parsed CSharp files, including partial types; execution from an orchestrator worker sandbox remains unmeasured. Lower Planner input size is a hypothesis, not a result. The experiment registry's metric menu above has no token measure, so this section is the pre-registration record. Freeze this protocol before the first with-tool round; the later readout must not rewrite it.

**Hypothesis and arms.** Outline-first inspection lowers median Planner input size per round, with no rise in Planner contract failures or clarifications. A round is one Planner dispatch on a new goal; retries after rejection and replans each count as separate rounds in both arms. Do not aggregate a goal's planning episode.

- With-tool arm: ten measured Planner rounds on new goals with v1.9.0 available and named in the Planner guidance.
- Historical arm: the most recent comparable Planner rounds without the tool, up to ten, ordered by completion time. Comparable means a Planner dispatch on a new goal that ran without the tool named in the Planner guidance. If fewer than ten qualify, take every eligible round and cap the with-tool arm at the same count. Slice (d) selects and measures these rounds later; this slice selects none.
- A measured round has ended and has every measure read by the decision rule: input size, contract-failure status and clarification status. Target ten measured rounds per arm, subject only to the predeclared historical fallback. There is no outcome-dependent early stopping or later adjustment of sample or threshold.

**Accounting and exclusions.** Use provider-reported tokens per dispatch: `InputTokens` for input size and `OutputTokens` for output size. Report `CachedInputTokens` as a separate column without adding it to or subtracting it from input size. The ledger takes round totals from the context-package receipt or provider usage (`src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:78-85`); repeated calls and tool-related content within a dispatch are not separated. The totals include whatever the provider counts for tool calls and output, including ast-outline output. Claude CLI input totals already include raw input, cache creation and cache reads (`src/Mcg.AgentOrchestrator.Execution/Workers/ClaudeTranscriptUsageReader.cs:127-131`). Any need to establish a different provider's cache-inclusive or cache-exclusive interpretation is a gap for slice (a), not a later accounting choice.

Only rounds with `UsageReported` true (input, cached input and output all reported, `src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:26-31`) enter the input median. Exclude and list rounds with unreported usage, state their count, and replace them with the next eligible round in the same arm until the fixed sample size is reached. Do not impute missing values. Rounds cancelled, killed or timed out before the Planner returns output are aborted: exclude them from the median and both failure counts, and report the aborted count per arm. Output rejected by the Planner contract is a contract failure, not an abort. A round stopped by a clarification is still a round.

Count rounds, not individual events. A round contributes one contract failure if a Planner contract rejection ended it, and one clarification if a clarification request ended it; repeated events within that round add nothing. The ledger uses the first ending event in the dispatch window (`src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:57-74`). Attribute a clarification only to a human-input request on the Planner task, timestamped from its dispatch up to, but excluding, the next dispatch of that task. Requests on other roles' tasks, collaboration items and premise-invalid clarifications routed from other roles are not attributable. Compare the counts of affected rounds between arms.

A with-tool round stays in its arm even if the tool is never invoked: the intervention is availability plus guidance. Report successful invocation count per round. A tool invocation that fails to execute in the sandbox counts as not invoked, is reported separately, and shows slice (b) is incomplete. If no with-tool round successfully invokes the tool, the outcome is remove.

**Measures and current recording sources.** Slice (a), **Planner trial per-round measurement recording**, owns every gap below. Close the recording gaps before the arms start; a gap in any measure read by the decision rule blocks the trial from starting. Historical missing values remain unavailable and follow the exclusions above.

| Per-round measure | Current recording source or gap |
| --- | --- |
| Input size | `src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:78-85` records `InputTokens` from the dispatch receipt or provider usage. Use its unadjusted value for the median. |
| Cached input size (separate column) | `src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:78-85` records `CachedInputTokens`. |
| Output size | `src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:78-85` records `OutputTokens`. |
| Wall time | `src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:73-83` records the dispatch timestamp and first ending timestamp; use `EndedAt - DispatchedAt`. |
| Planner contract failures | `src/Mcg.AgentOrchestrator.Execution/Processes/CompletedProcessOutcomeBuilder.cs:225-244` records the rejection diagnostic; `src/Mcg.AgentOrchestrator.Core/Reports/TaskOutcomeClassification.cs:64-67` names the `planner-output-contract-rejected` rule. **Gap, slice (a):** project the rejection evidence onto its Planner dispatch. The ledger's generic `Failed` stop cause (`src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:97-105`) cannot distinguish contract rejection from other failures; do not count every failed round as a contract failure. |
| Clarifications | `src/Mcg.AgentOrchestrator.Core/Application/HumanInputRequestRegistrar.cs:153-157` appends `HumanInputRequested` on the task; `src/Mcg.AgentOrchestrator.Core/Reports/WorkerRoundLedger.cs:97-105` maps it to `Clarification`. Apply the task and dispatch-window attribution above. |
| Whether the Developer round needed no replan | **Gap, slice (a):** no recorded association and outcome establishes this per Planner round today. A Planner round whose Developer execution is missing or unfinished is recorded as **not observed** and excluded from the replan-need count; it must not be counted as needing no replan. |
| Tool invocation count and execution failures | **Gap, slice (a):** record successful invocations and failed sandbox executions per with-tool Planner dispatch. |

**Decision rule.** Adopt for Planner only if the with-tool median `InputTokens` is at most **80%** of the historical median (a fall by a fifth or more, inclusive), neither the contract-failure round count nor the clarification round count exceeds its historical counterpart, and the with-tool arm contains a successful tool invocation. Apply the rule only to the fixed measured samples, including the historical-size fallback above. Every other outcome is **remove**. Output size, wall time and replan need are descriptive measures, not additional adoption conditions.

**Sandbox reachability finding: insufficient.** `project fleet require` alone checks presence; it does not establish read-only tool execution inside a Planner sandbox. `src/Mcg.AgentOrchestrator.App/Cli/ProjectFleetCommand.cs:23-31` records a project requirement, and `src/Mcg.AgentOrchestrator.App/Cli/ProjectFleetCommand.cs:62-63` makes missing requirements a fleet-start failure. `src/Mcg.AgentOrchestrator.App/Orchestration/ProjectEnvironmentResolver.cs:80-89` checks a named environment variable is set or looks on the resolved host search path; `src/Mcg.AgentOrchestrator.App/Orchestration/ProjectEnvironmentResolver.cs:93-101` tests file existence. Neither executes the tool nor verifies its version. `src/Mcg.AgentOrchestrator.App/Orchestration/ProjectFleetSupervisor.cs:43-61` gates child startup and passes the resolved environment to the conductor, not a permission grant to the worker. The home project is skipped (`src/Mcg.AgentOrchestrator.App/Orchestration/ProjectFleetSupervisor.cs:32-35`). The Claude read-only shell allowlist contains named git subcommands and rg, but no ast-outline command (`src/Mcg.AgentOrchestrator.Execution/Workers/ProviderCommandBuilder.cs:7-10`).

Slice (b), **Planner sandbox ast-outline reachability**, must supply the missing capability: permission and access for the Planner's read-only command to execute the externally installed tool, a version check that the reachable tool is v1.9.0, and measured execution from inside the actual Planner sandbox with read access to source and no write grant. Choose and verify the mechanism in that slice. The private-environment check does not settle sandbox reachability.

**Constraints and follow-up slices.** Install the tool outside the repository, pinned to v1.9.0, for Planner use only. The Planner may execute it to inspect source files with read access and no write access granted for this use. No orchestrator code depends on ast-outline, and nothing is installed or provisioned for any role other than Planner. This documentation slice installs nothing, changes no role guidance or instrumentation, and runs no trial rounds.

1. (a) **Planner trial per-round measurement recording:** close the named recording gaps so every trial measure is captured per Planner round.
2. (b) **Planner sandbox ast-outline reachability:** establish and measure the pinned external tool's read-only reachability. Finish (a) and (b) before any with-tool round.
3. (c) **Planner trial guidance:** name the tool in Planner guidance for the with-tool arm only.
4. (d) **Planner trial execution and readout:** select the arms, run the trial and publish the measures, exclusions and outcome against this frozen decision rule.

### Replay harness contract

`ReplayHarnessCase` records a case id, recorded timestamp, recorded and candidate decisions, and replayability with a reason for an excluded case. `ReplayHarnessResult` retains all cases, the decision diff (replayable cases with a candidate decision that differs ordinally from the recorded decision), and named numeric modeled outcomes. Its replayability rate is replayable cases divided by all cases; zero cases report `n/a` (not applicable), while cases with none replayable report `0.000`.

`ReplayHoldoutSplit` orders cases by recorded timestamp, then case id, and partitions at a timestamp. Training includes every case at or before the split, including ties. Every evaluation holdout case is strictly later than every training case. Its `Learn` callback receives only the training cases; the holdout stays outside the learner's input.

`experiment-train-backtest` adopts this contract first. Each failed receipt becomes a case, including exclusions with reasons `pair`, `recent`, `no-culprit` or `ambiguous`. The recorded decision is the newest-member baseline modeled from recorded membership: receipts do not record the actual dropped member. The candidate is the risk-ordered policy learned from training cases and applied only to holdout cases. Later passing receipts still supply retrospective culprit labels; feature values use only receipts strictly earlier than each decision. The existing report lines retain their format, with one added `replay:` line showing replayability and the diff count. The result exposes policy hits, landings, gate minutes and training/evaluation decision-point counts as modeled outcomes.

Follow-up slices, in order:

1. Fold `gate-stats replay` onto the contract.
2. Fold `impact-replay` and its checkpoint store onto the contract.
3. Build a candidate commit into an isolated runtime and feed it a recorded corpus, reusing the slice 1 corpus importer and runner.
4. Retire the old command names once every replay reports through one harness.

### Provider profiles, dispatch sandboxes, and goal worktrees

These operating details and validation receipts were moved from AGENTS.md. Dated validation describes the recorded check; verify current profiles before dispatch.

Task descriptions also drive complexity classification: start inspection work with `Summarize `/`Report `/`Inspect ` and avoid risk keywords (auth, migration, rollback) unless the task genuinely carries that risk.

Goals that touch files should get an isolated workspace: `workspace create` adds a git worktree under `.orchestrator-worktrees/<goal-prefix>` on branch `goal/<goal-prefix>`, and dispatches/verifications for that goal then run there instead of the shared repository root. `acceptance` fast-forwards the goal branch automatically when possible and prints the manual merge command otherwise; `workspace remove` cleans up after merge. Worktrees contain committed files only - uncommitted config does not ride along.

Anthropic subscription work goes through the `claude-cli` profile (claude CLI in print mode), validated end-to-end 2026-06-10. Two requirements: the model must be a valid claude CLI name (full ids like `claude-sonnet-4-6` or CLI aliases `sonnet`/`haiku`/`opus`; the old default `claude-sonnet` is rejected with exit 1), and the command must carry a permission mode — without one, print-mode claude denies every file edit, replies BLOCKED, and still exits 0, which the exit-code auto-pass records as a completed task. The default profile carries both, profile repair upgrades stale saved catalogs, and the patch-capability gate refuses Developer dispatch through permission-less claude templates. Claude resolves relative paths from the dispatch working directory correctly (no absolute-path requirement like qwen).

OpenAI subscription work goes through the `codex-cli` profile. On a ChatGPT account, codex accepts only `gpt-5.5`; `gpt-5.3-codex` and `gpt-5.5-codex` are rejected with 400 (validated 2026-06-11). Built-in defaults use gpt-5.5 and stale saved catalogs repair on load. There is no CLI surface for a custom subscription alias — `agent <role> <provider> <model>` reapplies the built-in default; hand-edit the workspace `agents.json` if a custom alias is needed.

Dispatch sandboxes resolve by task role (2026-06-11): the templates carry `{sandboxMode}`/`{permissionMode}` placeholders, and Developer/Tester dispatches expand to codex `workspace-write` / claude `bypassPermissions` while Planner/Researcher/Reviewer expand to `read-only` / `plan`. Non-implementation roles cannot modify the worktree; their prompt requirements state this too. (Enforced in code/tests; first live pipeline validation still pending.)

Local-model file work uses `qwen-code-cli` as the harness (how) against LlamaCpp `llama-server` at `http://127.0.0.1:8080/v1` (what). The profile takes `{openaiBaseUrl}` / `{openaiApiKey}` from the selected provider, `{approvalMode}` from the role (`yolo` for Developer/Tester, `plan` for read-only roles including Ideation), and `--bare` so the startup prompt fits a 16k server context (default qwen-code at repo root is ~25728 tokens and 400s). Thinking must be disabled via the repo's `.qwen/settings.json` (`generationConfig.reasoning: false` per model). Task briefs should state absolute target paths because qwen-code's write tool rejects relative paths. qwen-code rewrites `.qwen/settings.json` at exit with its startup view — never hand-edit that file while a qwen process is running. Start the backend with `.\scripts\Start-LlamaServer.ps1` (do not pass `-ot` through `Invoke-RepoScript.ps1`; `;` splits the tensor override). Default context is 16384.

#### Worktree write boundary invariant

On Windows, Codex Developer and Tester workers may write inside their worktree. The sandbox denies writes outside the worktree. `WorktreeWriteProbe` runs before provider startup through the existing preflight launcher and lowers its child to the worker's Low integrity before attempting writes. The probe adds neither an operator-level launch identity nor a Medium-integrity full-access worker mode. One write attempt in host-owned scratch checks the boundary before dispatch.

### Changing which model a role uses

`agent <role> <provider> <model> [name]` replaces the role's primary agent. `agent-add <role> <provider> <model> [name]` adds an alternate roster seat eligible for automatic routing. Run `models refresh` to populate the inventory, or pass `--allow-unlisted` when adding an undiscovered seat. To assign a model to one task, use `reassign-agent <task-number> --model <provider>/<model>`.

**Without subscription flags, both verbs set the API model and can leave the subscription half stale, and the subscription half is the one that dispatches.** They write `Model.ModelName`, while omitted subscription or complex-model values can retain values from whatever previously occupied that id or role. Under the default `ExecutionPolicy=PreferSubscription`, the worker CLI is invoked with `{subscriptionModelName}` and `{subscriptionReasoningEffort}` from `workers.json` templates — so verify both halves after every roster change.

The `agents` listing prints both halves on one line without marking the conflict:

```
Developer: Codex developer id=openai-developer ... api=OpenAI/gpt-5.6-sol reasoning=medium subscription=codex-cli model=gpt-5.5 reasoning=low
                                                    ^^^ what the command set                ^^^ what actually dispatches
```

Use `--subscription-model <alias>` and `--subscription-reasoning <effort>` with `agent` or `agent-add` to set the subscription launch values. After any roster change, re-run `agents` and confirm the API and subscription halves agree before letting a dispatch form; edit `.orchestrator/agents.json` only for fields that the command did not set, such as an independently selected `ComplexModel.ModelName`. Tracked as backlog `fd4a5ed5`.

An acknowledged `reassign-agent` is resolved again at the final application pre-start boundary: the next command takes its harness, model, and reasoning from the assigned agent, never from the former dispatch record. A reassignment before start authorization keeps the prepared attempt pending and rebuilds its command at that boundary. A reassignment after an authorized start leaves that running attempt and its recorded owner unchanged, reports `effect=next-attempt`, and applies to the following attempt. A role mismatch, missing agent, unavailable profile, or unsupported API-only harness rebind produces a typed hold and launches nothing; it never falls back to the former provider.

Dogfood goal-boundary evidence is durable SQLite state, not a tracked markdown append log.

```powershell
mcg-orchestrator.cmd dogfood-log list --limit 10
mcg-orchestrator.cmd dogfood-log add <goal-prefix>
mcg-orchestrator.cmd record-goal <goal-prefix>   # compatibility alias for add + render
```

`DOGFOOD_LOG.md` remains only as a pointer for operators and should not receive new durable entries.

### Claude API reviewer alongside subscription workers

Subscription exhaustion and API credit exhaustion are independent. The local `claude-api-reviewer` custom worker profile uses provider identity `AnthropicApi`, while `claude-cli` retains `Anthropic`. Keep those identities distinct so a subscription cooldown does not suppress API reviews. Both routes use the Anthropic model family; different billing identities do not constitute independent model review.

`scripts/Invoke-ClaudeApiReviewer.ps1` accepts only the Reviewer role. It imports a Windows DPAPI-encrypted `SecureString`, places the decrypted key only in the child process environment, and launches Claude with `--bare` (API authentication), explicit read-only tool permissions, and the prompt on stdin. It does not set a user, machine, or parent-process API key. Run it as the Windows user who saved the credential. `scripts/Test-ClaudeApiReviewer.ps1` checks the process boundary with a fake executable and no provider calls; run that test with Windows PowerShell.

The custom profile's command template is:

```text
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<absolute-repo-path>\scripts\Invoke-ClaudeApiReviewer.ps1" -Role {role} -CredentialPath "<absolute-encrypted-credential-path>" -WorkingDirectory {workingDirectory} -PromptPath {promptPath} -Model {subscriptionModelName} -ReasoningEffort {subscriptionReasoningEffort}
```

Use `AutoLoadsRepositoryPolicy=false`: the orchestrator must embed repository policy because `--bare` skips automatic policy loading. The Reviewer agent uses provider `AnthropicApi`, model and subscription alias `claude-opus-5-5`, worker profile `claude-api-reviewer`, and `IsProviderRoutingConstrained=true`. Set both `Model.ReasoningEffort` and `Subscription.ReasoningEffort` explicitly to `high`; a blank placeholder leaves the PowerShell argument without a value. `ExecutionPolicy=SubscriptionOnly` selects the external worker mechanism in the existing schema; this launcher is **API billed**, despite that legacy policy name. The wrapper supports a `-Probe` mode in place of `-PromptPath`, limited to one turn and $0.25.

The custom provider identity currently uses the generic 100k prompt budget and does not supply reliable API cost or skill telemetry to the orchestrator. Check spend in Anthropic's Console. Real reviews have no launcher spending cap; the probe cap applies only to `-Probe`. Validation on 2026-10-19: a live Opus API probe and an independent launcher review both exited 0; local process-boundary tests passed. After a graceful catalog reload, the conductor started goal `115e4f1b` task 4 through `claude-api-reviewer` at 14:31:20Z; process inspection confirmed the child Claude command used `--bare` and `claude-opus-5-5`. This is launch evidence, not the goal's completed review or acceptance verdict. Model fit: Claude Opus 5.5 was adequate for the launcher/routing review; its configuration warning required explicit effort, and its unverified CLI-flag concern was resolved by the successful live executions.

Keep the OpenAI Reviewer alternate. A running conductor reloads the agent roster but retains its worker-profile catalog: after adding this profile, use the [documented graceful stop/relaunch](#manual-bounce-fallback-after-loop-affecting-code-lands) before routing work to it. A fresh CLI's successful preflight does not prove the incumbent has loaded the profile. Change pending assignments with `reassign-agent`; do not interrupt healthy running reviews. When replacing a role's default while preserving alternates, reorder its entries in `agents.json` rather than using `agent`, which replaces the role's entries. Verify the resulting profile and model using `agents` and `subscription-plan <goal>` before starting work. A budget hold can trigger the conductor's alternate selection subject to its pin and substitution rules; an alternate entry alone does not guarantee recovery from every error.

A Claude API review of OpenAI-authored work supplies the different-family review itself; do not recursively launch another review just to review the review. Provider submission authorization is recorded under [General operating discipline](#general-operating-discipline).

### Move the default project's state to the user data root

Use a [state repair quiet window](#state-repair-quiet-window): all goals must be terminal (Completed, Failed, Cancelled or Superseded), with no running dispatches or processes, no held conductor lock and no pending `.conduct-stop`. Draft, Parked and Verified goals still block the move. Stop other board writers too. Follow the stop steps in the existing [graceful stop and relaunch procedure](#manual-bounce-fallback-after-loop-affecting-code-lands), wait for `LOOP_STOP`, and confirm the recorded conductor PID is no longer running before proceeding.

The stop sequence leaves `.conduct-stop` in the repository root. Only after `LOOP_STOP` and that PID check, remove it with `Remove-Item -LiteralPath .conduct-stop` immediately before running the move or undo below; the verb refuses while the file is present. Removing it lifts launcher stop authority, including the auto-resume guard, so keep launchers and auto-resume paused throughout the remaining quiet window. After a successful move or undo, relaunch through the linked procedure.

```powershell
mcg-orchestrator.cmd project move-default-state --dry-run
mcg-orchestrator.cmd project move-default-state
# To reverse, in another quiet window:
mcg-orchestrator.cmd project move-default-state --undo --dry-run
mcg-orchestrator.cmd project move-default-state --undo
```

The verb verifies the copied tree and state database, retains `.orchestrator.backup-<UTC timestamp>` beside the original location, and records a per-repository destination under the user data root. The old `.orchestrator` path continues to work through a directory junction (a directory symlink on non-Windows hosts). Undo restores the current moved tree to a real directory, falling back to the backup only if the moved tree cannot be read, and clears the registry record. Backups and the moved tree are retained for manual cleanup; a retained destination blocks another forward move until the operator removes it. Run this on the live board only after the relocation goal lands.

### State backup and restore

Use `scripts\Backup-OrchestratorState.ps1` for machine-local `.orchestrator` backups. It writes timestamped archives to `%USERPROFILE%\backups\mcg-orchestrator\` by default, snapshots SQLite stores with `sqlite3 .backup`, includes the goal/event/log artifact directories plus `agents.json` and `workers.json`, verifies an extracted copy with row counts when `-VerifyRestore` is supplied, and retains the latest 7 daily plus 4 weekly archives unless overridden.

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Backup-OrchestratorState.ps1 -VerifyRestore
.\scripts\Invoke-RepoScript.ps1 scripts\Backup-OrchestratorState.ps1 -Install -DailyAt 03:20
```

To restore after a machine loss, first restore git branches and worktrees from origin. Then stop the conductor, extract the selected backup zip, copy the extracted `.orchestrator` directory back to the repository root, and restart normal operator commands. For a single-store repair, keep the current `.orchestrator` directory intact and replace only the intended restored `*.db` file after verifying the archive in a scratch directory.

For rare lifecycle/task desync repair, `scripts\Set-OrchestratorGoalStatus.ps1` / `Invoke-OrchestratorSqliteTool.ps1 set-goal-status` update both the indexed `goals.status` column and the serialized snapshot in `.orchestrator/state.db`. They are operator recovery tools, not normal workflow commands; prefer `recover`, `retry`, and `conduct` first. Use only Core-valid statuses, and make the write during a quiet window after `LOOP_STOP`.

---

## 8. Operating discipline (hard-won)

### Acceptance holder handoff and bounce evidence

New owned acceptance attempts publish an independently locked `<metadata>.holder.json` before
launch. The child claims its exact PID, start time and image and a named, non-breakaway Windows
job before running the verifier. The lease binds the attempt, candidate and logical slot;
it is separate from physical build permits and goal leases. Conductor stop checkpoints follow
durable holder detach (or exact cancellation and terminal publication). A successor reconciles
these records every admission tick, including holders of terminal or out-of-scope goals.
Result publication, heartbeat age, lease expiry and root exit do not release an occupied job.
An independent compiled managed custodian (`dotnet App.dll __acceptance-custodian`) acquires the named job handle before holder
assignment, outside that job. It survives conductor and holder exit, waits for job completion
notifications, and publishes `<metadata>.holder-settled.json` only after accounting proves zero
active processes. The receipt binds the job name and full holder identity. A missing job name
without this receipt remains a hold. Kill-on-close remains enabled so loss of the final custody
handle cancels the bound tree. App supplies the absolute muxer from its loaded shared runtime and
the current App assembly closure with explicit repository/state/project/tenant selectors. The
internal command verifies workspace binding before custody and opens no state database or conductor
lock. Readiness and attachment messages bind the exact job, holder and custodian identities; only
validated native assignment permits transfer of the holder's transient job handle. Startup failure
retains up to 8192 diagnostic characters while draining stderr concurrently. Readiness retains its
30-second production bound and diagnostic draining its five-second bound.
The `claim` lease receipt measures custody startup latency.

Custody performance evidence is Operator-owned and stays pending until the immutable final candidate
exists. In an idle window, use isolated old/new workspaces (never roll back the live runtime), the same
absolute dotnet host, Windows host, configuration and bounded holder fixture. On each revision collect
at least five fresh successful production `AcceptanceHolderLease.Claim` admissions; record immutable
revision, application/host paths, configuration and every `claim` receipt's `DurationMilliseconds`.
Use the same count per revision and record raw values, median, minimum and maximum; keep unsuccessful
attempts separate. Run the holder fixture through natural exit and bound native settlement for every
sample. Do not measure during live acceptance. An unchanged or slower result is valid; removal of the
second runtime/compiler path is the architectural delivery, and no speed-up is presumed. After landing,
record activated native custody on that runtime: exact host/App identity, job name, holder and custodian
PID/start/image, membership excluding the custodian, and successful bound durable settlement. Pre-landing
test receipts do not satisfy this activation observation.

The bounded fixture entrypoint is the test-only `Mcg.AgentOrchestrator.SupervisorLaunchProbe.dll
acceptance-claim <absolute-fixture-root> <fresh-token>`. Launch it with the selected absolute dotnet
host and redirected stdin/stdout/stderr. Read its JSON admission receipt, retain the exact reported
custodian process handle, send `exit` on stdin, and require both processes to exit zero and the
reported settlement file to match the job/holder identity. Bound readiness and exit waits at 60 seconds
as hang detectors. The receipt includes raw `AdmissionMilliseconds`, host/App paths, custodian identity,
and the production lease's `claim` timing. Repeat with a fresh root/token per sample. The fixture adapts
the old/new `Claim` signatures only in test code; use the same fixture source/hash on both isolated
application revisions. `AcceptanceJobCustodianLaunchTests.ProductionClaimLaunchesCompiledCustodyAndSettles`
exercises this entrypoint and verifies that custody startup creates no state directory.
Retention also preserves unsettled holder artifacts, including evidence whose goal owner is absent.
Unreadable claims and legacy attempts with live or uninspectable identities remain capacity holds;
do not clear them by changing lease age or lowering gate width. For a complete recorded PID/start/image
identity that is absent or recycled, admission terminalizes any running attempt, preserves a published
verdict, and writes `<metadata>.legacy-holder-terminal.json` plus `ACCEPTANCE_HOLDER_RELEASE` before
reusing the slot. This receipt records holder identity absence, not legacy descendant containment.
Retention revalidates the identity and receipt. A graceful stop retains unresolved legacy occupancy
and reports `legacy-detach-capacity-fenced` without preventing worker detach/checkpoint publication.
After identity-bound inspection proves the **entire** legacy predecessor tree settled (including
orphan shards), retain that evidence in the goal artifacts and run
`scripts/Confirm-LegacyAcceptanceHolderSettlement.ps1 -MetadataPath <canonical-attempt.json> -EvidencePath <durable-evidence-file> -ConfirmEntireTreeSettled`.
The switch is an explicit operator attestation of whole-tree exit; the command does not infer it
from PID death. It refuses a live/uninspectable recorded holder and publishes a receipt bound to
attempt, candidate, slot, launch time and recorded PID/start/image. The script also accepts settlement when all recorded holder activity predates the host boot (overridable with `-HostBootTime`). Without that proof, a live PID whose start time cannot be read is refused with `holder PID is owned by a process whose start time cannot be read`. Admission revalidates that
receipt and holder absence/reuse, then terminalizes metadata before releasing capacity; retention
uses the same proof. A pending published result remains reserved until its normal verdict mapper
publishes terminal metadata. An unrelated recycled PID is never killed. Missing/malformed receipts
for incomplete or uninspectable identities remain holds; collect the missing tree evidence before retrying recovery.
For terminal legacy metadata with no recorded PID, the evidence must also prove no launcher
remains pending. Running unresolved launches cannot be recovered with this command.
When legacy start/image fields are incomplete, a live PID can be proven recycled if its current
creation time differs from a recorded holder start, or, without that start, is strictly later than
the recorded `LastHeartbeatAt` (parallel) or `ReconciledAt` (grouped). That observation must fall
between attempt creation and settlement confirmation. Attempt creation alone cannot prove reuse;
without a usable observation, retain the fence and collect the missing identity/tree evidence.
The receipt freezes that observation in `HolderObservedAt`, so later verdict/reconciliation
timestamps cannot invalidate it. When no earlier observation exists, confirmation establishes
root absence at `ConfirmedAt`; a PID created strictly later cannot re-fence the settled attempt.

The Operator owns this real-world check after focused Acceptance receipts pass:

1. Use a bounded `conduct --loop` with a real acceptance gate and prove at least two shards are
   active under the same recorded holder. Retain its attempt, slot, PID/start/image and named job.
2. Request the documented conductor stop, wait for successful exit and retain
   `ACCEPTANCE_HOLDER_DETACH` (or `ACCEPTANCE_HOLDER_CANCEL`) from the conduct event log and
   the matching durable lease receipt. Restart with the supported conductor startup command;
   preserve publish/rebuild handoff preconditions when exercising self-relaunch.
3. Retain `ACCEPTANCE_HOLDER_ADOPT` from the successor and continuous identity-bound job/tree
   observations through cleanup and subsequent admission. Assert maximum concurrent holder
   trees for that slot is exactly one. Snapshots alone do not prove the maximum: combine them
   with claim, terminalization and job-settlement receipts.
4. Exercise a stale/recycled recorded holder identity. Require the unrelated replacement process
   to survive and the old bound job to settle before admission. Also run the focused negative
   control with the tree occupancy decision replaced by PID-only liveness: the assertion that
   admission remains blocked after root death with active descendants must fail, with nonzero
   test discovery. Restore the occupancy decision and require the same selection to pass.
5. Report lease receipt `DurationMilliseconds` for detach, adopt and cancellation, successor
   startup-to-adoption time, and added handoff phases against a matched baseline. These are
   measurements, not host-speed correctness thresholds. A refused/unproven cancellation is
   a hold or loud stop failure, never a successful cancel receipt.

### General operating discipline

- **Keep artifacts independently useful.** Retain labels, tests, comments, and UI components for the behavior, information, or live constraint they contribute. Use affirmative current-contract guidance and keep removal history in scoped review evidence. Authors, Planners, Developers, Testers, and Reviewers apply the shared [decision procedure and live-invariant exceptions](test-design-discipline.md#tautological-labels-tests-comments-and-ui-components-are-considered-harmful).

- **Carry standing provider authorization forward.** The operator has authorized repository submissions to configured providers, including Anthropic and Grok, for orchestrator work: source, paths, commit IDs and test evidence (broadened and reiterated 2026-10-19: "ALL submissions to Anthropic, Grok, etc. are explicitly allowed. Do not ask again"). Ordinary review payload changes, task boundaries and context compaction do not reset that authorization. If automatic approval review rejects an authorized review, report the existing authorization and concrete review scope when resolving that tool failure; continue unaffected implementation and validation. Do not park goals or ask the operator for the same permission again. Credentials must never be included in prompts or logs. This guidance does not disable platform approval controls or authorize unrelated disclosures.

- **One canonical path.** Prefer `conduct --loop`; the manual verbs (`subscription-dispatch → start-dispatch → refresh-dispatch → accept`) are granular fallback only.
- **Backlog is candidate input, not an automatic queue.** A stale/open backlog can contain obsolete, overlapping, or underspecified work. Before daemon mode, curate a small active set with `backlog-list` + filtered `backlog-intake "<heading>" --create-goal --backlog-coverage <full|slice>` for ordinary implementation goals; use `backlog-intake "<heading>" --create-simple-goal --backlog-coverage <full|slice>` only for the explicit `simple-goal` exception, not because an item looks narrow. Choose `full` only when the goal covers the complete source item; choose `slice` when remaining work must stay Open. Any `goal-plan --create-*` command likewise requires `--backlog-coverage <full|slice>`; avoid unfiltered or multi-filter batch creation unless you have reviewed dependencies and file scopes. Keep daemon runs bounded with `--max-duration` until the active set is proven healthy.
- **Keep long waits out of the foreground.** Use `scripts\Start-OrchestratorCommand.ps1` through `scripts\Invoke-RepoScript.ps1` for long acceptance/conductor runs, then keep one listener on `.orchestrator/logs/conduct-events.log`. Use `next <goal> --full`, `Find-OrchestratorLocks.ps1`, or `Show-OrchestratorLogArtifacts.ps1` only at a decision point or after expected stream heartbeats stop. Avoid raw `Start-Sleep` loops and broad `.orchestrator` filesystem commands.
- **State writes vs a running loop.** `retry`, `progress`, `verify-manual`, and `adjudicate` are safe during the loop because they append to `operator-intents.db` and the tick alone mutates `state.db`. `backlog-add` also uses a separate store. Direct repair tools and remaining whole-kernel verbs such as `goal --brief-file`, `abandon-goal`, `park-goal`, and `unpark-goal` still bypass the inbox; serialize those between loop runs until their migrations land. Read-only inspection (`status`, `next`, git on worktrees, loop output) is always free.
- **Check for `Verifying` goals before committing to `main`.** Any commit to `main`, including docs-only commits, changes the main identity and makes every in-flight acceptance gate against the previous main stale. Defer the commit until those gates finish.
- **Use the bounded worker build path.** Routine Developer/Tester builds run as `scripts/Invoke-WorkerBuildCheck.ps1 <project.csproj> [project.csproj...]`, never as a raw build when the helper can express the target. The helper pins errors-only console behavior, retains complete captured output beneath the isolated goal artifacts root, returns a one-line project/error/warning/character/elapsed summary on success, and on failure returns every exact compiler-error line plus bounded context and the complete-log path. A log-write failure is a failed build apparatus result, never PASS. Multi-project requests build through one traversal invocation and print `build-plan:`.
  Routine requests explicitly build requested roots plus every completion-required source owner. The managed scope query shares the completion resolver; `build-scope` displays requested, required, and final roots before execution. Dispatch pins the configured integration merge-base, worktree, branch, and dispatch identity in `.orchestrator-context/worker-build-scope.json`, preserving the goal baseline across corrections. One invocation publishes fresh full coverage with per-root exit/log evidence. Source or scope mutation, unresolved ownership, missing/foreign projects, and compiler failures prevent success. Existing receipts and transitive references provide no coverage credit. For a goal dispatched before this metadata existed, the operator can initialize it once with `-InitializeScopeIntegrationBranch <configured-integration-branch>` on the helper; ordinary goal builds fail clearly when metadata is missing. Explicit-target investigations remain available through `Invoke-WorkerBuildDiagnostic.ps1`. Focused test execution, full acceptance, and live admission observation still require their respective owners.
- **Keep exceptional diagnostics bounded.** If the normal helper cannot express the required build arguments, use `scripts/Invoke-WorkerBuildDiagnostic.ps1 build <project-or-solution> <diagnostic-arguments...>`. It passes an argument array without evaluating shell text, closes child stdin, drains stdout/stderr, preserves the child exit code, retains the full output in isolated goal artifacts, and returns only counts, elapsed time, and the log path. This diagnostic summary is not normal worker build evidence; inspect or excerpt the retained log only for a named missing diagnostic.
- **Build gate evidence without analyzers.** Analyzers and code-style enforcement do not run in worker builds, focused-evidence builds or any acceptance gate build (solo, cohort and merge-train, remote-lane prebuilds, trusted-main baseline). The 2026-10-26 Infrastructure.Tests measurement reduced csc peak from 3,726 to 2,577 MB, build time from 42 to 19 s and warnings from 28,556 to 286. No analyzer rule is configured as an error, so no gate verdict changed; NuGet audit is unaffected. Targeted rules may return later as errors in a separate dedicated check. The self-relaunch app build, post-landing canary app build and CLI stable-slot builds still run analyzers and produce no gate evidence.
- **Scope the test suite to the changed project**, not the whole solution; run it foreground (or poll). Use `scripts/Invoke-TestSummary.ps1 -Target <project>` for compact results. The helper builds by default and launches the managed .NET 10 Microsoft.Testing.Platform assembly through `dotnet`; use `-NoBuild` only when the existing managed assembly is known current. Do not substitute raw `dotnet test`, which launches the generated native apphost on Windows.
- **Supply explicit test inputs** with `scripts/Invoke-TestSummary.ps1 -TestInput 'MCG_TEST_INPUT_NAME=value'` (multiple entries use PowerShell array syntax: `-TestInput @('MCG_TEST_INPUT_ALPHA=value1', 'MCG_TEST_INPUT_BETA=value2')`). Names must match the case-sensitive reserved prefix pattern `^MCG_TEST_INPUT_[A-Z0-9_]+$`, be unique, and have non-empty values. Inputs are applied after the environment scrub; inherited variables with that prefix are still stripped unless explicitly supplied. Only names appear in `Test inputs passed:` and the `testInputNames` array of `MTP_TERMINAL_SUMMARY`, never values. Unprefixed or invalid names, duplicate names, and empty values cause `TEST INPUT FAILURE` before the build. For `GroupedGateAttemptLegacyRestoreTests.RealHistoryRestore`, pass `-TestInput 'MCG_TEST_INPUT_GROUPED_GATE_ATTEMPTS_COPY=<copy path>'`.

  ### Managed test filter syntax

  `Invoke-TestSummary.ps1 -Filter` accepts `FullyQualifiedName=Class` for an exact class and `FullyQualifiedName~Class` for a wildcard class match that also includes same-prefix sibling classes. It also accepts `FullyQualifiedName!~Class`, `Name~Method`, `Name!~Method`, and `Category!=Trait`.

  Use `FullyQualifiedName~Class.Method` or `FullyQualifiedName=Class.Method` to select a declared test method in one class. The runner checks the selected project's source for the class and method. A dotted value with no confirmed pair uses the class filter. Use the declared method name even when the test has a `DisplayName`.

  ```powershell
  .\scripts\Invoke-TestSummary.ps1 -Target tests\Mcg.AgentOrchestrator.Infrastructure.Tests\Mcg.AgentOrchestrator.Infrastructure.Tests.csproj -Filter 'FullyQualifiedName~MtpTestRunnerScriptTests.MtpPartitionBuildStderrDoesNotOverrideSuccessfulExitCode'
  ```

  To specify the class and method predicates explicitly, use `-Filter 'FullyQualifiedName=Class&Name~Method'`. `Name~` matches a substring of the declared method name.

  Use `|` only for positive alternatives of the same predicate kind, and use `&` between representable clauses of different kinds or exclusions. Use parentheses for grouping. `&` binds more tightly than `|`. Current manifest filters that refine one class alternative with a nested class exclusion are also supported. Expressions a single managed-runner invocation cannot represent, such as `FullyQualifiedName~A|Name~B`, `FullyQualifiedName~A&FullyQualifiedName~B`, or a negative predicate under `|`, terminate before build, discovery, or execution with `MTP test filter '<expression>' is unsupported: <specific construct> Supported syntax: ...`. These expressions produce no TRX. `DisplayName` filters are rejected.
- **Provider requirements:** `claude-cli` needs a valid model id (`claude-sonnet-4-6`/`sonnet`/`haiku`/`opus`) **and** a permission mode (the default profile carries both). `codex-cli` on a ChatGPT account accepts `gpt-5.5`. API runs (`run`/`api-run`) have **no file access** — embed needed data in the task description, and route file-touching work through subscription dispatches.
- **The brief is the unverified root of trust.** The gates verify "output matched the spec," never "was the spec right." A sloppy brief lands a plausible-but-wrong implementation on green tests. Specify external contracts (happy *and* unhappy path), observable success, ownership/lifecycle, and the verification class before dispatch.
- **Shared-service changes ripple to integration tests.** A brief that changes a widely-consumed service (the failure classifier, the binding resolver, a kernel API) must require the worker to find that service's consumers (a call-site / reverse-dependency search) and run the **dependent integration tests** (e.g. `RunGoalService_*`) in self-verify — not just the changed file's own unit tests. Otherwise the ripple is caught only by the full-suite acceptance gate, costing a Developer-retry cycle. Observed 2026-06-25: two lanes changing `DispatchFailureClassifier` and the binding resolver both escalated at acceptance on `RunGoalService_*` because their briefs scoped self-verify too narrowly.
- **Reproduce before you theorize.** When an external CLI/model/tool fails, run the smallest reproducing command before concluding a cause.
- **Retire terminal ghosts durably.** `goal-mark-landed` now writes a retired terminal disposition after out-of-band landing, and terminal sweeps suppress standing retired dispositions. Once 4f970f1d lands, `abandon-goal` will do the same for abandoned goals; until then, treat abandon retirement as in progress rather than guaranteed.

### Console host ownership before cleanup

Run `console-ownership` before any console or terminal cleanup. Generic Terminal entries, OpenConsole and conhost names do not establish ownership. Never select processes for cleanup by age, count, parentlessness or process name alone.

```powershell
.\mcg-orchestrator.cmd console-ownership --harness-pid <current-harness-pid> --receipts <receipts.json>
.\mcg-orchestrator.cmd console-ownership --snapshot <snapshot.json> --harness-pid <current-harness-pid> --receipts <receipts.json> --json
```

Omit `--snapshot` for one live inventory capture through the repository process inspector. An unavailable capture refuses attribution. Both input files contain JSON arrays. Snapshot records have `processId`, `parentProcessId` (zero when absent), `name`, `startTime` and `commandLine`. Receipt records have `processId`, `startTime` and nonempty `dispatchId`. Supply receipts from the launch owner; automatic receipt recording is follow-up work. There is no default receipts path. `--json` emits one object with summary counts, result, refusal and withheld, unplaced and candidate arrays; suppressed groups have no candidates. Pre-classification refusals have null counts, an explicit refusal reason and detail, and empty arrays. For example:

```json
[{"processId":52301,"parentProcessId":0,"name":"OpenConsole.exe","startTime":"2026-11-14T05:57:30.207Z","commandLine":"OpenConsole.exe -Embedding"}]
```

```json
[{"processId":52301,"startTime":"2026-11-14T05:57:30.207Z","dispatchId":"dispatch-example"}]
```

Times must be ISO 8601 strings with an explicit offset or `Z`. Identity comparison normalizes to UTC and permits at most one second of precision difference, inclusive; reports use UTC milliseconds. Harness-owned hosts are always withheld, even with a receipt. The harness chain includes the harness itself, its ancestors and console hosts descended from the harness, with each parent hop guarded by start times. Siblings beneath a shared terminal ancestor are outside that chain. A parent starting later than its child cannot establish ancestry. A candidate needs a receipt matching its own identity, or the identity of its immediate launched parent present in the snapshot, with that parent's start time no later than the host. Parent links alone never authorize a candidate, and receipt attribution does not propagate through arbitrary descendants.

On ambiguity the verb exits non-zero, reports unplaced hosts and suppresses the entire candidate group, including otherwise matched hosts. Missing, unreadable or malformed receipts also cause refusal. Stop cleanup and obtain the missing attribution evidence; do not guess from the process inventory. A sibling console host outside the harness chain may legitimately force refusal.

After a resolved report, stop only its printed exact candidate ids through `scripts/Stop-RepoProcess.ps1`, one id per invocation. Immediately before stopping, re-run the verb and confirm that both the id and start time still identify the intended process. A report is an observation, not durable authorization for a reused id. The verb itself only reports; it never modifies a process.

```powershell
.\scripts\Invoke-RepoScript.ps1 scripts\Stop-RepoProcess.ps1 -Id <printed-candidate-pid>
```

### Manual verbs and subscription execution checks

- **Build/test processes:** `Directory.Build.props` (`UseSharedCompilation=false`) + `Directory.Build.rsp` (`-nodeReuse:false`) disable the Roslyn/MSBuild build servers REPO-WIDE and prevent the old CS2012 lock-holding daemons.
- At a landing, the conductor records the dogfood entry in `.orchestrator/dogfood-log.db`; you still close the finished backlog item (`backlog-close`). Record discovered problems [when found](#record-discovered-problems-when-found), using an existing equivalent item or `backlog-add`, rather than waiting for the landing.

**Manual lower-level verbs (fallback / granular control only — prefer `conduct --loop`):** `subscription-dispatch <n>` → `start-dispatch <n> --confirm-dispatch-start` (the cost guard blocks ONLY on an *anomalous* prompt — disproportionate to task complexity, ≥2× the per-complexity ceiling, or batch total ≥2× the batch ceiling; routine/legitimately-large Complex briefs proceed silently, so `--confirm-large-paid-subscription-start` is needed only when a genuinely bloated prompt trips it) → wait on the printed pid → `refresh-dispatch <n>` → operator gate → `accept`. `acceptance`/`accept` fast-forwards only when main has not advanced mid-goal; otherwise run the printed merge on a scratch verification branch first, then land on `main` only once the evidence is acceptable. Direct `acceptance` also has a known state-guard caveat; follow the runbook's stuck-goal guidance before invoking or retrying it. ApiOnly tasks (e.g. the local Reviewer) run via `run <n>` with no file access — output reflects prompt text, not branch state; close HUMAN_INPUT with `answer <request-id> --text-file <path>`, then `verify-manual <n> passed --text-file <path>`. To put an operator note into an undispatched task's brief, use `progress <n> running --text-file <path>` → `progress <n> failed --text-file <path>` → `retry <n> --text-file <path>`.

When the task involves subscription/dogfood execution:

- Verify worker profiles before starting subscription tasks.
- Treat `Write-Output {promptPath}` profiles as echo-only, not real execution.
- After dispatch, confirm evidence, process logs, exit code, and verification records; never trust task status alone.
- When credits are constrained, inspect existing continuations/evidence/logs and cancel stale work before starting new agents.

### Guidance receipts

Historical examples moved from worker guidance are retained here under their source topics.

**Dispositive decisions — outcomes chosen after discriminating evidence was discarded upstream:** Five instances of this shipped in a single day.

**Architecture & Design Discipline — modeling a judge as a worker role:** It was first hacked in as `AgentRole.Judge` and immediately required an `AgentRoles.Worker` exclusion set everywhere roles are enumerated; that churn was the tell.

**Architecture & Design Discipline — registry ownership:** `config/acceptance-manifest.json` is the worked example: it names every test class in literal lane-filter strings, and `AcceptanceGateEngineSettingsTests` restates the whole manifest again as a hardcoded census of lane names and durations. On 2026-08-14 three goals blocked on that one file, two of them within ten minutes of a single landing — and the landing that caused both was a **deletion** goal, not a decomposition one: removing dead production code removed its test classes, which required editing lane filters. Any goal that adds, removes, renames, or relocates a test touches it. Sequencing the decomposition goals against each other did not help, because the collision arrived from a third goal nobody had sequenced against.

**Architecture & Design Discipline — control signals:** (Scar: backlog `0624e65d`.)

**Architecture & Design Discipline — serial fraction:** Receipt (2026-08-13): the acceptance gate ran 17 shards in 798s wall, but its longest single shard was 473s and its shortest 28s — a 17x spread, so 473s is the floor at any width, and the two slowest were slow because they were *serialized by collection attributes*, not because they were large. Splitting those files would have bought nothing; making them hermetic is the only thing that moves the floor. Measure before prescribing: that spread was invisible until per-shard elapsed times were read out of the event stream.

**Specification Discipline — observable integration:** (the Discord listener that deleted its own forum post compiled and passed fake-API tests; the gateway built but never hosted; `postResult` left optional so the operator saw nothing)

**Specification Discipline — external contracts:** (Discord interaction-ack semantics were unspecified → improvised wrongly.)

**Diagnosis Discipline — empirical reproduction:** A web search said `gpt-5.3-codex-spark` was "exec-restricted on ChatGPT accounts" and the outcome scorecard rated it Avoid (0 completed / 2 failed); both were misleading. A single ~17-second `codex exec --model gpt-5.3-codex-spark ... </dev/null` proved spark works fine and isolated the real bug: the judge runner never closed the child's stdin, so codex blocked forever on "Reading additional input from stdin…" → 180s timeout. One empirical test turned "unsalvageable" into a two-line fix (`RedirectStandardInput=true` + `StandardInput.Close()`).

**Diagnosis Discipline — ambient causes:** Worked example: a Tester's test command returned exit 124 and it was blamed on resource pressure; the worker `.err.log` proved a codex ~124-second tool-call timeout killed a build+test run bundled into one command — a specific, fixable mechanism, not an ambient condition.

**Safety — firewall:** (root cause and one-time setup: DOGFOOD_LOG 2026-06-11 firewall entry)

### Prior-task stdout consumers

The inventory covers reads of `TaskVerificationRecord.AuthoritativeStandardOutput`, its backing `FullStandardOutput`, and the snapshot round trip. Run `rg -n -w -t cs 'AuthoritativeStandardOutput|FullStandardOutput' src -g '!**/bin/**' -g '!**/obj/**' -g '!**/.scratch/**' -g '!**/.orchestrator-prototype/**'` and trace forwarded values to their consumers. The table also names the context entry points that consume the projection helpers. A preview that contains a complete terminal block can serve some tail consumers. A fallback can still yield incomplete results when the omitted middle contains relevant text.

| Kind | Source file | Portion needed | Bounded preview acceptable? |
| --- | --- | --- | --- |
| Conductor steward triggers | [ConductorStewardTriggers.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.cs) | Tail containing the `WORKER_RESULT` block for trigger evidence. | Yes, as fallback context. |
| Conductor steward triggers | [ConductorStewardTriggers.CaseD.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.CaseD.cs) | Block markers, `blockers` and `commit` for eligibility. Terminal block for trigger evidence. | Eligibility requires authoritative output on the block-based path. Trigger evidence can use a preview. |
| Conductor steward triggers | [ConductorStewardTriggers.CaseE.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardTriggers.CaseE.cs) | Block markers, `commit` and `blockers` for eligibility. Terminal block for trigger evidence. | Eligibility's stdout checks use authoritative output. Trigger evidence can use a preview. |
| Conductor steward triggers | [ConductorStewardCaseG.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardCaseG.cs) | Last `WORKER_RESULT` block, or available text when its start marker is absent. | Yes, as fallback context. |
| Conductor steward triggers | [ConductorStewardAnsweredBlockerDetector.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorStewardAnsweredBlockerDetector.cs) | Last `WORKER_RESULT` block for the trigger. | Yes, if it retains the start marker. |
| Kernel recording and evidence parsing | [AgentOrchestratorKernel.Recording.cs](../src/Mcg.AgentOrchestrator.Core/Application/AgentOrchestratorKernel.Recording.cs) | Whole text for criteria and contract correction lines and human-input and Planner evidence directives, including their test names. The `criteria_self_check` field for the task note. | A preview can supply `criteria_self_check`. Directive parsing has a preview fallback that can lose directives. Correction scanning and test-name recovery use authoritative text. |
| Kernel recording and evidence parsing | [DeveloperReportEvidence.cs](../src/Mcg.AgentOrchestrator.Core/Application/DeveloperReportEvidence.cs) | Deferred `tests` field. | Yes, if it retains the field. |
| Kernel recording and evidence parsing | [DeveloperDeferredNoChangeRound.cs](../src/Mcg.AgentOrchestrator.Core/Application/DeveloperDeferredNoChangeRound.cs) | `blockers` and `tests` fields, plus the rationale text matched in the whole output. | No. The check requires authoritative stdout. |
| Kernel recording and evidence parsing | [DeveloperBuildReportEvidence.cs](../src/Mcg.AgentOrchestrator.Core/Application/DeveloperBuildReportEvidence.cs) | `tests` class names and `commands` build invocation IDs. | No. Build-report evidence requires authoritative stdout. |
| Kernel recording and evidence parsing | [DispatchFailureClassifier.cs](../src/Mcg.AgentOrchestrator.Core/Application/DispatchFailureClassifier.cs) | Evidence-bound outcome fields and their block structure. | Yes, as a fallback when the relevant block is retained. |
| Kernel recording and evidence parsing | [DispatchEvidenceSummaries.cs](../src/Mcg.AgentOrchestrator.Core/Application/DispatchEvidenceSummaries.cs) | Whole dispatch stdout, enumerated line by line. | No for authoritative dispatch evidence. |
| Kernel recording and evidence parsing | [PlannerAmendmentBatchRecorder.cs](../src/Mcg.AgentOrchestrator.Core/Application/PlannerAmendmentBatchRecorder.cs) | `blockers` field appended to the accompanying clarification. | Yes, if it retains the blocker field. |
| Kernel recording and evidence parsing | [ReviewerWorkerResultBlockers.cs](../src/Mcg.AgentOrchestrator.Core/Application/ReviewerWorkerResultBlockers.cs) | Whole dispatch stdout for evidence-line scans. | No for authoritative dispatch evidence. |
| Kernel recording and evidence parsing | [WorkerWriteIntegrityObservation.cs](../src/Mcg.AgentOrchestrator.Core/Application/WorkerWriteIntegrityObservation.cs) | `blockers` field matched to the host observation. | No. The match uses the authoritative report. |
| Kernel recording and evidence parsing | [WorkerResultBlockers.TerminalContract.cs](../src/Mcg.AgentOrchestrator.Core/Application/WorkerResultBlockers.TerminalContract.cs) | Terminal block markers and required role-specific fields, including `tests` and `blockers`. | No. Terminal-contract assessment uses authoritative stdout. |
| Kernel recording and evidence parsing | [TaskSpec.cs](../src/Mcg.AgentOrchestrator.Core/Domain/TaskSpec.cs) | Whole text and availability metadata for compaction, snapshot restore and history reconciliation. | The preview may be stored separately. The authoritative slot requires complete text. |
| Kernel recording and evidence parsing | [ModelProviderContracts.cs](../src/Mcg.AgentOrchestrator.Core/Models/ModelProviderContracts.cs) | Whole text when initializing authority and merging same-round records. | A retained value can supply authority only when the record declares it complete. |
| Kernel recording and evidence parsing | [WorkerWriteIntegrityObservationProducer.cs](../src/Mcg.AgentOrchestrator.Execution/Processes/WorkerWriteIntegrityObservationProducer.cs) | Whole-output character count and the `blockers` write-denial report from `FullStandardOutput`. | No. A preview can also understate the length checked by the producer. |
| Kernel recording and evidence parsing | [BackgroundDispatchRunner.cs](../src/Mcg.AgentOrchestrator.Execution/Processes/BackgroundDispatchRunner.cs) | Whole-output character count for usage reporting. | The preview length is a fallback. The original count preserves the full measure. |
| Kernel recording and evidence parsing | [ConductorParallelAcceptanceAttempts.PassedReceiptReuse.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.PassedReceiptReuse.cs) | Whole text included in the serialized acceptance-context hash. | No. A stored digest would require a corresponding change to the fingerprint contract. |
| Kernel recording and evidence parsing | [PreTesterNamedTestClasses.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/PreTesterNamedTestClasses.cs) | Test class names anywhere in the Planner output. | Fallback only. A preview can omit class names. |
| Kernel recording and evidence parsing | [CliPersistentStateRunner.cs](../src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.cs) | Whole successful manual-verification stdout forwarded into the operator intent payload. | No. The payload uses authoritative stdout. |
| Prompt and context projection | [PromptContextFormatter.cs](../src/Mcg.AgentOrchestrator.Core/Application/PromptContextFormatter.cs) | Whole prior Planner plan for inline evidence. | No. Missing authoritative Planner evidence throws. |
| Prompt and context projection | [WorkerVerificationEvidence.cs](../src/Mcg.AgentOrchestrator.Execution/Workers/WorkerVerificationEvidence.cs) | Whole rejected plan for repair. Whole ordinary output for the source receipt and parsing, with named `WORKER_RESULT` fields and a prose excerpt in the projection. | Rejected plan requires complete text. Ordinary projection can use a marked non-authoritative preview when an unavailable reason is recorded. |
| Prompt and context projection | [WorkerArtifactWriter.cs](../src/Mcg.AgentOrchestrator.Execution/Workers/WorkerArtifactWriter.cs) | `criteria_self_check`, complete durable research and Planner plan blocks, and ordinary evidence projections. | A preview can supply the self-check and can serve ordinary projection as marked context. Durable blocks require authoritative capture. |
| Prompt and context projection | [DeveloperWorkerResultContextSection.cs](../src/Mcg.AgentOrchestrator.Core/Application/DeveloperWorkerResultContextSection.cs) | Complete Developer `WORKER_RESULT` block. | Yes, if it retains the whole block. |
| Prompt and context projection | [ReviewerEvidenceBriefSection.cs](../src/Mcg.AgentOrchestrator.Core/Application/ReviewerEvidenceBriefSection.cs) | Whole stdout reproduced in the evidence brief. | Fallback only. The brief receives only the retained text. |
| Prompt and context projection | [ConductorDriver.IncompleteScopeRetryContext.cs](../src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.IncompleteScopeRetryContext.cs) | Tail with `files`, `tests`, `blockers`, `assigned_scope_complete` and up to 25 preceding prose lines capped at 2,500 characters. | Yes, as fallback context when it retains the result marker and relevant text. |
| Prompt and context projection | [WorkerProfileDispatcher.cs](../src/Mcg.AgentOrchestrator.Execution/Workers/WorkerProfileDispatcher.cs) (via projection helpers) | Whole rejected plan in the mandatory `task/rejected-planner/stdout` artifact. Ordinary current and prior-task evidence projections. | Rejected plan requires complete text. Ordinary projection follows the marked-preview rule. |
| Prompt and context projection | [WorkerCommandTemplate.cs](../src/Mcg.AgentOrchestrator.Execution/Workers/WorkerCommandTemplate.cs) (via projection helpers) | Ordinary prior-task projection bytes and validation state for the hash-bound compatibility handoff. | A marked preview can supply the projection. The pointer binds the delivered projection bytes. |
| Prompt and context projection | [WorkerCompatibilityHandoffSource.cs](../src/Mcg.AgentOrchestrator.Execution/Workers/WorkerCompatibilityHandoffSource.cs) (via projection helpers) | Ordinary prior-task projection bytes for the compatibility pointer's integrity check. | A marked preview can supply the projection when its bytes match the pointer. |
| Console readers | [OwnerGoalVerifiedSectionReader.cs](../src/Mcg.AgentOrchestrator.App/Console/OwnerGoalVerifiedSectionReader.cs) | Whole verification artifact within the console byte cap, using the recorded log file when the in-record text is unsuitable. | No. The reader checks the captured text or the file. |

The search also finds write-only inputs in `AgentTaskRunner.cs`, `CliCommandHandlers.System.cs`, `CompletedProcessOutcomeBuilder.cs`, `LocalProcessVerifier.cs`, `ManualVerificationRecorder.cs` and `WorkerDispatchCompletionClassifier.cs`. `OrchestratorSnapshots.cs` declares the snapshot member that `TaskSpec.cs` reads.

Rejected-Planner repair needs the entire plan because a head-and-tail preview can omit instructions or evidence in its middle. A legacy snapshot can recover the file only when the complete text matches what was retained and fits the 16,384-character recovery bound. Missing or unreadable logs, blank paths, and within-bound mismatches also make legacy recovery unavailable.

#### Write-time storage comparison

Use the supplied 2026-08-16 census of 10,212 logs, including 1,252 over the recovery bound, with a mean of 30,799 bytes and a maximum of 7,674,871 bytes. The mean implies about 314,519,388 bytes across all logs. The subset's original byte total is unknown. If all 1,252 crossed the 16,384 UTF-16 code-unit bound and the logs are stored as UTF-8, the subset holds at least 20,514,020 bytes and at most approximately the all-log total.

The estimates price raw payload bytes before record overhead, compression, or request charges. At a rate of `P` dollars per GiB-month, multiply the byte total by `P / 1,073,741,824`. The example rate is $0.02/GiB-month.

| Write-time representation | Bytes per log | Bytes for 1,252 logs | Illustrative cost per month for 1,252 logs | Information preserved |
| --- | ---: | ---: | ---: | --- |
| SHA-256 digest stored as 64 ASCII hex characters | 64 | 80,128 | $0.00000149 | Can authenticate the planned capture bytes at any length when a trusted digest is recorded at capture and the original bytes remain readable. |
| Last 8,192 UTF-16 code units as UTF-8, at 1–3 bytes per code unit | 8,192–24,576 | 10,256,384–30,769,152 | $0.00019104–$0.00057312 | Preserves the retained tail's information, including a complete terminal block when it fits. |
| Extracted fields encoded as UTF-8 JSON with an assumed 2,048-byte budget | Up to 2,048 | Up to 2,564,096 | Up to $0.00004776 | Preserves the selected fields that fit, such as `tests`, `commands`, `commit` and `blockers`. |

If a representation replaces full payload storage, savings equal the original subset bytes minus the corresponding table total. A digest stored alongside the original logs adds 80,128 bytes and leaves their original storage cost in place. Hashing existing files now cannot establish what was originally captured for the 1,252 historical logs. A tail or extracted fields cannot supply a complete over-bound rejected plan. Persistence changes and conversion of existing logs belong to a follow-up.

---

## 9. Where else to look

- `AGENTS.md` — output/diagnosis/spec discipline and architecture invariants (read after this).
- `.agents/skills/orchestrator-worker-verification/SKILL.md` — how to verify a worker result before trusting it.
- `next <goal> --full` — authoritative live goal inspection; `readiness [goal]` reads terminal-goal diagnosis and start blockers through the read-only route, without outbox draining. Bare `readiness` keeps the session current goal when its id is present in goal metadata; otherwise it selects the newest-created goal (including terminal goals), with metadata enumeration order breaking creation-time ties. It loads only the selected goal for the report. `readiness-repair <goal>` is the only readiness form that repairs; it and `goal-recovery <goal>` run repairing terminal-goal sweeps and can change state.
## Executor admission

Each executor entry in `.orchestrator/remote-lane-executors.json` accepts an optional finite positive `costBudget` alongside `slots` (still a hard cap of 1–16). Omitting `costBudget` preserves slot-only admission regardless of lane cost; cost admission applies only when a budget is explicitly configured. Invalid explicit budgets disable configuration loading. One unit is one average CPU core during the remote test phase. Cost is the median successful CPU-seconds divided by test-phase seconds for that lane and executor in the retained 500-line history, with a 0.5 minimum and a 2.0 default when unsampled. Build and queue durations do not contribute. Light (at most 1.0) and heavy (at least 1.5) are explanatory labels; admission uses the numeric cost and permits equality with the budget.

The recommended initial explicit `costBudget` of 4.0 fits three light lanes or two representative 1.9-unit heavy lanes, while leaving headroom on an eight-core executor. These are tunable starting settings, not trial-proven thresholds. Slot and cost reservations are atomic within one coordinator and freeze until release; separate coordinators share OS slot locks but do not share cost accounting. Keep current operational slot caps until the post-landing rollout, then set each executor's slot cap to 3 and `costBudget` to 4.0 and compare ten gates using remote share, remote timeouts and gate wall time. Lane-less focused-evidence and worker-build claims reserve the unsampled cost of 2.0, so an explicit 4.0 budget permits at most two of those claims per coordinator and executor.

Each remote health-ledger run records `admission`: executor, concurrency including the candidate, other reserved lane names, reserved cost and sample count, cost class, effective budget (null for slot-only admission), and total cost after admission. Concurrency includes lanes awaiting execution. The host freezes its deadline using at least five successful samples at that exact executor and admission concurrency (1.5× median). Otherwise it uses 2.0× the existing overall remote median; absent usable history retains the check timeout. The deadline has a 300-second floor and the check-timeout ceiling; shorter check timeouts decline remote execution and fall back locally. Existing records without admission metadata remain readable and contribute to overall history.

Pause new work with `executor-set-enabled <existing-id> false`; resume with `executor-set-enabled <existing-id> true`. These queue native workspace intents through the same attribution, Mutate authorization, audit and idempotency path as `executor-set-slots`. Inspect the returned intent identity, then poll `operator-intent-status <intent-id>` until `Applied` or `Rejected`. Enqueue success alone does not change admission. The sole configuration owner updates the existing host `.orchestrator/remote-lane-executors.json` atomically, retaining unrelated bytes and a backup. Missing `enabled` defaults to true; present values must be JSON booleans. This command changes admission only.

Configuration capture is the linearization boundary. Atomic application affects subsequent captures, including a later tick (workspace intents are serviced before the goal walk). Existing attempts keep their immutable captured settings, including pending offers; already owned jobs continue polling, collecting, validating, settling and cleaning up exactly as before. Disabling does not cancel work, change an earlier verdict or mark a host unhealthy. Reenable permits future captures; it does not revise an earlier fallback.

Capture points: gate lanes load in `GoalAcceptanceVerifier.LoadRemoteLanes`; focused remote-first loads at `RemoteFirstFocusedEvidence.RunAsync`; shadow at `RemoteFocusedEvidenceShadow.Start`; worker-build captures placement configuration in `CompletionBuildEvidenceCoordinator` before `RemoteWorkerBuildCheck.RunAsync`; screening loads once per `executor-screen` invocation (including its candidate loop); self-test captures its selected entry at command start. Background health probes capture when selected by `ConductorRemoteExecutorProbe.Evaluate`; tools reconciliation captures at `ConductorExecutorToolsDeploy.Run`. Newly selected work skips disabled hosts before occupancy, tools-digest or screening probes. Existing handle receipt/settlement paths retain their bindings. When all applicable entries are disabled, new admission records `no-enabled-executor` and follows the existing local fallback or screening idle policy.

The effect is limited to the activated updated runtime and its updated consumers. Older binaries ignore `enabled`; activate the updated runtime using the existing restart/publish handoff procedure before relying on the setting. This is not fleet-wide immediate revocation. `remote-executors` and Fleet show disabled configured hosts separately from historical health, without scheduling a probe. No live fleet change or deployment is part of verifying this command.

## Running the directory-link mutation case

On a host that already supports directory symbolic links, run this from a clean checkout of the intended candidate. The test class is in the global namespace: its full method identity is `AcceptanceSourceMutationTests.Apply_DirectoryLink_ThrowsInvalidDataWithoutChangingBytes`. The runner accepts an exact class filter combined with the full method symbol using `Name~`; use this copyable selection:

```powershell
git status --short
git rev-parse HEAD
.\scripts\Invoke-TestSummary.ps1 -Target tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj -Filter 'FullyQualifiedName=AcceptanceSourceMutationTests&Name~Apply_DirectoryLink_ThrowsInvalidDataWithoutChangingBytes'
```

Verify all three checks before reporting a successful execution:

1. **Discovered:** the per-TRX summary shows `total=1`, and the result names the method above. `ZERO TESTS` (exit code 27) means the selection failed. Do not add a namespace or substitute display-name text.
2. **Executed:** the named case is reported passed, with `passed=1 failed=0 skipped=0`. A successful command exit alone does not prove the case passed.
3. **Candidate identity:** record the full 40-character SHA from `git rev-parse HEAD` and the clean status with the command and result evidence. Keep the checkout at that SHA through the build and execution; the command builds from that checkout, so do not add `-NoBuild`. The runner does not record the commit for you.

An unavailable capability produces a skip reason beginning `capability-unavailable:directory-link`, followed by the original exception message. Report it as a capability skip, never a pass. When both the mutation code and the directory-link test are unchanged against the candidate's comparison baseline, report this unrelated pre-existing skip as a retained limitation, never as a pass or as missing candidate evidence. This procedure requires no privilege or host-security changes and does not establish that any configured executor has the capability.
