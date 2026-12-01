# Architecture migration — execution record

Authorized for implementation and validation on 2026-09-06. Decision basis: [system audit](triage/system-architecture-audit-2026-09-06.md). Priority remains reliability, landing throughput, then measured token efficiency without quality loss.

This is the implementation record, not a completion claim. Goal state, dispatches, evidence and backlog status remain in their canonical SQLite stores. Scratch briefs are temporary command inputs.

## Required outcomes

Status verified against source at `c2b8cbd36` on 2026-10-07. Decomposition and persistent-operation slices have
landed; remaining boundaries are recorded under [Status — 2026-10-07](#status--2026-10-07).

| Stage | Delivered architectural boundary | Status (2026-10-07) |
|---|---|---|
| Queries | Inspection uses a read capability, no writer/outbox draining, bounded goal reads and compatible CLI behavior | **Partial.** `task`/`tasks` first landed (`7c57509f`, `6497eb1c7`); `attention` bare/list/show and `next --full <goal>` moved at operator commit `45f739e42` (no recorded goal id). Read-route slices: `d0ffaaaf` (`4f32e6462`), `b0b43e54` (`4501fae7c`), `3404f2dd` (`d51f73a63`), `5d1aad98` (`4aa722028`), `64b8636e` (`cd63ec985`), goal-prefixed monitor `83ef284d` (`17629905c`), retention-plan/supervisor `fa7bcf2f` (`0a4c7c76d`), goal-diagnostics `d02cb662` (`7537e59d7`). Narrower loads/locks: `7b3d07c1` (`62a487709`), `3ee8f004` (`6af24985e`), `10abca19` (`d0318b464`), `d21e1885` (`22e29af4d`), `5dcd1653` (`b7b2658a2`), `8d69ea4c` (`6f03863dc`); query classification guard `72f7af67` (`0c4095428`). Prefixed and bare `readiness`, `status` and `next` are served read-only; bare forms share `CliCurrentGoalSelector`, keeping the session current goal when its id is present in metadata, otherwise selecting the newest-created goal (including terminal goals) with a stable enumeration-order tie-break, and loading only that goal. Bare `next` follows the prefix path's existing decline rules. Only `readiness-repair` repairs readiness. Tasks-only `status`, autonomy `next`, bare `monitor`, other writer-path reads and startup hydration remain; source boundaries are cited below. |
| Transitions | Typed lifecycle commands, goal-version conflict handling, atomic state/outbox writes, truthful committed outcomes | **Done.** Unpark (`06b62ff8`, `ac09af58`) and recovery utility (`1426d14b`, `0bd22b45`) remain landed. Goal-scoped versioned lifecycle transitions, atomic effect intents and truthful outcomes landed through `63470c38` (`cfef3b639`), `940fd3c1` (`d561ef23f`), `2c8b46ab` (`10ef02c47`), `65ab075f` (`24f7c9db9`), `3e3c42d6` (`ce88622de`) and `5330f7f6` (`e7d02a758`). Only non-lifecycle verbs reach the untransacted fallback; source-backed residuals are listed below. |
| Application | UI-free dispatch/advancement/task operations; dashboard and CLI adapt shared typed results | **Done.** `f5db9754` landed as `adb57a8f0` (2026-09-15): application-owned dispatch, advancement and task operations; old `GoalManagementCommandService.Dispatches.cs` deleted; `ApplicationBoundaryConventionTests` forbid forwarding back. |
| Acceptance | Attempt identity/lifecycle/evidence belongs to an attempt owner; verifier composes separately owned build, invocation, scheduling and adjudication | **Partial.** Attempt ownership (`6032a3d4`, `209400a8b`) and verifier slices 1–7 remain landed. Build-phase owner: `1c226573` (`57cdd1c43`); TRX taxonomy relocation: `f67b2348` (`5b12c506a`); SDK console rule: `1e66a816` (`0c39b309b`). Failure-cause adjudication: `9797ec59` (`ef8e8b259`, `9263fd56d`); overlapped batch scheduler: `8071fdac` (`1e2c65b06`, `34c38a7b2`), integrated by `c2b8cbd36`. Invocation remains verifier-owned; the seven earlier slices and source trace are listed below. |
| Workflow decisions | Conductor policy produces typed, attributed decisions; effect execution and completion are separately owned | **Partial, with stage contract enforced.** Slices 1–6 and subsequent landings are credited in the execution record below. Created, dispatch, Verifying, gate-start and landing effects have executors; Deferred/Started dispatch and unchanged-candidate holds carry decisions. The stage convention test pins two remaining exceptions against the repository ratchet. Owner digest now reads latest decisions in text and JSON; the remaining attribution inventory is listed below. |
| Hosts | Independently publishable headless runtime and optional dashboard; explicit composition and compatible entry points | **Done.** Host separation landed (`ac61f820`, `cc9167aec`); the browser dashboard was then removed (`6bae4427`, `849f62765`; `12f07e75`, `062ad484b`; `de510074`, `7a7d0a543`), including its acceptance smoke (`bee9a71f`, `655d95c4f`). |
| Persistent operation | Queryable runtime generation/readiness/ownership, safe update/child adoption and offline recovery | **Partial.** Generation status (`f77f5f6c`, `56afd4c2f`; rotated-log reading `b3a6634f`, `19a6532a6`), successor gate adoption (`f47113b2`, `5e0581b51`), main-health pauses (`01ce50dd`, `4975e8165`), gate host-health signals (`68456acf`, `c258b316b`) and off-tick retention (`6c201067`, `b705ddaca`) remain landed. Fenced offline applier: `ae7d1201` (`cd94682bb`, `4a3f63fa4`); conductor apply-intents: `7a4bef78` (`0b0367c64`); adoption census: `83e5fc4f` (`dc497bac2`); recorded worker ownership transfer: `b8e8c3cb` (`46291ab44`). Identity-unproven workers still defer adoption; source is cited below. |
| Evidence/economics | Reconciled transition → execution → acceptance → integration → activation receipts, measured coverage and matched provider trials | **Ongoing.** Hermes identity `bbf6fe7c` (`a24b9c41`); source inventory `76443477` (`cd90a071`) cut estimated prompt tokens 29.6%. Typed worker context (`29423867`, main merge `1fcb834df`), focused-evidence/receipt reuse (`29e8cbeb`, main merge `46167d98b`) and per-tick scan reductions (`1711c156`, main merge `6bda15bec`) remain landed. New evidence slices: `b1eac418` (`c41858e0a`), `e93305a0` (`6aa714c9b`), `e5eb3946` (`4a7d0bb9f`), `34a11d50` (`9e0ccb38e`), `38cacc86` (`8cabd4572`); Planner contract diagnostics `f392f031` (`83d13e567`, integrated by `4ed565b10`). No matched efficiency trial was located in this source/history trace. |

The host boundary is implemented as a plain-SDK `Mcg.AgentOrchestrator.App` headless runtime and a
one-way Web-SDK `Mcg.AgentOrchestrator.Dashboard` adapter. Use `scripts/publish-headless.ps1` and
`scripts/publish-dashboard.ps1`; dashboard commands locate only a sibling dashboard executable or
assembly and return exit code 78 with publish guidance when it is absent. The runtime conduct loop
remains the sole periodic worktree-cleanup owner.

## Migration constraints

- Read-only extraction may remove write acquisition immediately. Mutation locks may shorten only after version checks/recomputation and atomic writes protect the migrated path.
- Keep disciplined direct CAS writes during migration. Before making any further recovery operation inbox-only, provide a fenced offline applier and prove it works with the runtime down. A queued request is not a completed recovery.
- Do not infer service ownership from a `--daemon` flag. The curated board is now operated with bounded daemon mode; the service/hosting architecture still requires implementation.
- Preserve deterministic acceptance, isolated worktrees, role capabilities, structured findings and no-false-completion safeguards. A helper extraction or passing worker exit does not establish an architectural outcome.
- No concurrent ownership of the same migration seam. Sequence against live fixes, integrate current main through the conductor, then perform independent cross-family review and fresh execution validation.
- For every claimed benefit, retain baseline/candidate identity, exact inputs, observed output, meaningful negative controls and the correct evidence owner. Missing telemetry is not zero usage or proof of absence of a write.

## Status — 2026-10-07

Read-only verification at `c2b8cbd36` (the authoring-time `git rev-parse main`). Landed goal/commit pairs below
were re-derived from `git log main` and checked for ancestry at that measured main; no backlog state was queried.
The still-true landed lists are carried forward unchanged. Goals `9797ec59`, `8071fdac`, `b8e8c3cb`, `72f7af67`
and `f392f031` have landed since the premise; `01e5271b` is in flight, with no landed outcome credited here.

**Queries — partial.** `task`/`tasks` landed with `7c57509f` (`6497eb1c7`); `attention` bare/list/show and
`next --full <goal>` moved at `45f739e42` (operator commit; no goal id recorded), as the predicates in
`src/Mcg.AgentOrchestrator.App/Cli/CliAttentionQueryCommand.cs:8-13` and
`src/Mcg.AgentOrchestrator.App/Cli/CliNextFullQueryCommand.cs:11-23` confirm. Since 10-03:

- Read-route slices: `d0ffaaaf` (`4f32e6462`), `b0b43e54` (`4501fae7c`), `3404f2dd` (`d51f73a63`),
  `5d1aad98` (`4aa722028`), `64b8636e` (`cd63ec985`). The route list is
  `src/Mcg.AgentOrchestrator.App/Cli/CliReadOnlyCommandRunner.cs:8-24`.
- Goal-prefixed `monitor`: `83ef284d` (`17629905c`),
  `src/Mcg.AgentOrchestrator.App/Cli/CliStatusQueryCommand.cs:8-15`;
  `retention-plan`/`supervisor`: `fa7bcf2f` (`0a4c7c76d`),
  `src/Mcg.AgentOrchestrator.App/Cli/CliSingleGoalReportQueryCommand.cs:13-18`;
  `goal-diagnostics`: `d02cb662` (`7537e59d7`),
  `src/Mcg.AgentOrchestrator.App/Cli/CliNextFullQueryCommand.cs:16-23`.
- Narrower loads and locks: `7b3d07c1` (`62a487709`), `3ee8f004` (`6af24985e`), `10abca19` (`d0318b464`),
  `d21e1885` (`22e29af4d`), `5dcd1653` (`b7b2658a2`), `8d69ea4c` (`6f03863dc`).
  Query classification guard `72f7af67` (`0c4095428`) exposes `QueryOnlyVerbs` at
  `src/Mcg.AgentOrchestrator.App/Cli/CliCommandCapabilities.cs:23`; classification is distinct from routing.
- `readiness [goal]` is served read-only without outbox draining. Bare `readiness` keeps the
  session current goal when its id is present in metadata; otherwise it selects the newest-created goal,
  including terminal goals, with enumeration order breaking ties. It loads only that goal for the report
  (`src/Mcg.AgentOrchestrator.App/Cli/CliReadinessQueryCommand.cs`).
  `readiness-repair` is the only readiness form that repairs.
- Bare `status` and bare `next` are served read-only through `CliCurrentGoalSelector`, sharing bare readiness's
  session preference, newest-created ordering (including terminal goals) and stable enumeration-order tie-break.
  They load only the selected goal and print the matching prefix form's output
  (`src/Mcg.AgentOrchestrator.App/Cli/CliStatusQueryCommand.cs:8-49`,
  `src/Mcg.AgentOrchestrator.App/Cli/CliNextFullQueryCommand.cs:11-76`). Bare `next` retains the prefix path's
  declines for a missing items store, a missing selected goal, actionable sweep blockers or stale sweep attention.
- Remaining writer-path reads: `status [goal] --tasks-only`, bare `monitor`, and `next <goal>` with
  `--autonomy`/`--autonomy-policy`; declined prefix/bare `next` still falls back to repairing sweeps
  (`src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.cs:1043-1072,1356-1398`). Goal-prefixed
  `goal-recovery`, `dogfood-eval` and `failure-triage`
  (`src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.cs:760-787`), and goal-prefixed
  `goal-timing` (`src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.cs:743-754`), are absent from the
  read-route predicates above. The served-form partition and read-route assertions are pinned by
  `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/CliCommandCapabilitiesTestsQueryRouteConvention.cs:29-85`;
  execution without outbox effects or ambient write tags, with a writer-path tag observation control, is pinned by
  `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/CliCommandCapabilitiesTestsQueryRouteNoWriterEffects.cs:75-141`.
  `monitor-goal` is outside the state transaction
  (`src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.cs:609-619`), but remains off the read route.
  Startup still hydrates everything for any verb off that route
  (`src/Mcg.AgentOrchestrator.App/Cli/CliReadOnlyStartupHydration.cs:13-17`).

**Transitions — done (boundary met).** Unpark `06b62ff8` (`ac09af58`) and recovery utility `1426d14b`
(`0bd22b45`) remain landed. New lifecycle/outbox/effect slices: `63470c38` (`cfef3b639`), `940fd3c1`
(`d561ef23f`), `2c8b46ab` (`10ef02c47`), `65ab075f` (`24f7c9db9`), `3e3c42d6` (`ce88622de`) and
`5330f7f6` (`e7d02a758`). Park, abandon, cancel, supersede, unpark and the `stop --as` forms now use
goal-scoped versioned transitions
(`src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.GoalLifecycle.cs:26-82`).
Only non-lifecycle verbs reach `ExecuteCommandWithoutTransaction` at line 69 of that file. Park commits its
attention-resolution intent atomically
(`src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.GoalPark.cs:72-86`).
Residuals: repositories without an outbox use the state-only fallback
(`src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.GoalPark.cs:61-70`); park does not emit a
goal-events lifecycle line, pinned by
`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/CliGoalStopAliasTerminationParityTests.cs:64-70`.

**Application — done.** Application-owned dispatch, advancement and task operations remain delivered by
`f5db9754` (`adb57a8f0`). No stage-advancing landing since 10-03. The former `GoalManagementCommandService`
adapter has been deleted in the dashboard-removal history; no tracked source file remains under that name.
Dashboard removal is recorded under Hosts, whose required-outcomes column owns the independently publishable surface.

**Acceptance — partial.** Attempt ownership remains delivered (`6032a3d4`, `209400a8b`). Verifier decomposition
has started, with these seven landed slices:

- Focused-evidence resolution: `c60a7cb5`, `01c11f26d`.

- Test-tamper analysis: `6c6778ce`, `911b444bc`.

- Dotnet/MTP argument construction: `29c53339`, `3f9b33b12`.

- Slice 4, TRX taxonomy/identity and test telemetry: `c0cfa8ae`, `593bde027`.

- Slice 5, build artifact locking: `efdff7b2`, `8ec545750`.

- Slice 6, output capture/custody and command-line limits: `78053cf4`, `5de6d0b26`.

- Slice 7, process runner: `28ea80c3`, `d6815a6db`, integrated by main merge `d31fba87f`; no longer in flight.

Additional landed owners and slices:

- Build phase `1c226573` (`57cdd1c43`): `AcceptanceDotnetBuildPhase`,
  `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.DotnetBuildPhase.cs:42`.
  TRX taxonomy relocation `f67b2348` (`5b12c506a`) retained its owner; SDK console rule `1e66a816` (`0c39b309b`).
- Failure-cause adjudication `9797ec59` (`ef8e8b259`, `9263fd56d`): `AcceptanceFailureCauseAdjudicator`,
  `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.FailureCauseAdjudication.cs:137`,
  called by `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs:1130-1131`.
- Overlapped dotnet-test batch scheduling `8071fdac` (`1e2c65b06`, `34c38a7b2`), integrated by `c2b8cbd36`:
  `AcceptanceDotnetTestBatchScheduler`,
  `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.DotnetTestBatchScheduler.cs:8`;
  the verifier adapter delegates eligibility, grouping and execution at
  `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.DotnetTestBatchScheduling.cs:14-50`.

At `c2b8cbd36`, `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs` is **5351 lines**
(counting newline bytes), with ceiling **5351** at
`src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceSizeRatchet.cs:60`.
Remaining ownership boundary: invocation still belongs to `partial class GoalAcceptanceVerifier`
(`src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.ProcessRunner.cs:6-8`), despite
the landed argument-construction and process-runner decomposition slices. Acceptance remains partial.

**Workflow decisions — partial, with stage contract enforced.** Failed lifecycle remains policy-owned
(`42115646`, `615030e56`). Credits below resolve at HEAD `f3d3e5921`; each landing commit's subject
names its goal. Landed:

- Operator-intent timeline payloads: `e389f7df` (`f50d4a5ee`); atomic `adjudicate` intent on DecisionSpine:
  `798f1c58` (`4f0f434a9`).
- Slice 1, dispatch admission: `59512480` (`73e153cee`); slice 2, dispatch start:
  `0b8e1941` (`18438ee33`); slice 3, lifecycle entry and Created: `d73cb74d` (`1f8207289`).
- Slice 4, Verifying: `daa8eae4` (`47aa7c412`); slice 5, Verified: `5d686b62` (`322cead17`);
  slice 6a, post-gate landing: `12e75ca8` (`0c65e9755`); slice 6b, LandingExecutor:
  `4a2b4c38` (`a2fd2b0a9`).
- Effect executors: `DispatchStartExecutor`, `0079c3a4` (`234750bc7`, `9fe747d2f`), at
  `src/Mcg.AgentOrchestrator.App/Orchestration/DispatchStartExecutor.cs`;
  `VerifyingAttemptExecutor`, `94e59ca0` (`798ffca37`, integrated by `82e60f0e1`), at
  `src/Mcg.AgentOrchestrator.App/Orchestration/VerifyingAttemptExecutor.cs`, alongside `LandingExecutor`.
- Created workspace effects: `8a020715` (`db4631c77`),
  `src/Mcg.AgentOrchestrator.App/Orchestration/CreatedWorkspaceExecutor.cs`;
  Verified gate start: `b8c58c33` (`7c39a7fb4`),
  `src/Mcg.AgentOrchestrator.App/Orchestration/VerifiedGateStartExecutor.cs`.
- Deferred/Started dispatch decisions: `e61c95e5` (`68e436aa6`); unchanged-candidate hold:
  `33e0fc70` (`7b39436d3`); acceptance apparatus dispositions: `a7107c18` (`35765fbbc`);
  failed-goal recovery: `7898249d` (`b4102d48d`); worker build-check outcomes:
  `acdb93fd` (`e2071251a`); timed-out selection: `b29d93fd` (`6a2ad9431`).
- Repository attribution ratchet: `56614dde` (`d36c6edbf`),
  `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/WorkflowDecisionCoverageRatchetTests.cs`.
  The stage contract in `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/WorkflowDecisionStageConventionTests.cs`
  now covers the four named stage executors, with
  reasoned, sorted exceptions, per-member site counts, stale-entry checks and fixture negative controls.
- Latest-decision reader: `src/Mcg.AgentOrchestrator.Core/Reports/LatestPolicyDecisionReader.cs`.
  `src/Mcg.AgentOrchestrator.Core/Reports/OwnerDigestReport.cs` applies the digest window;
  `src/Mcg.AgentOrchestrator.App/Cli/CliOwnerDigestCommand.cs` exposes **Latest decisions** in text
  and JSON, retaining the latest decided tick when a later tick has no decision.
- Remaining: failed-dispatch recovery in `ConductorDriver.cs::ExecuteDispatchAndStart` still
  delegates without a decision (under `src/Mcg.AgentOrchestrator.App/Orchestration`). This is the
  one pinned stage exception. Pre-review evidence **escalations** in
  `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.PreReviewEvidence.cs::TryRunPreReviewEvidenceStage`
  still lack decisions; its pending holds use `PreReviewEvidenceHold`. The repository ratchet's
  `AllowList` is the complete remaining member inventory; shrink it entry by entry, together with
  stage exceptions when applicable. Latest decisions on `monitor-goal` and `attention` remain follow-up surfaces.

Conductor decomposition landed without establishing those policy outcomes:

- `ConductorDriver` slices 1–5: `98952a12` (`2a5f34941`), `db18d0d0` (`cacef6db4`), `4fac1b84` (`000b758b5`),
  `868fd04a` (`236512f41`), `6f38e132` (`b307f80db`).

- `ConductorBatchLoop` slices 1–6: `ccf8e6a1` (`3d1583dd2`), `b669e004` (`c685c6e10`), `9299e924` (`8f1475dcf`),
  `af61f4a6` (`cb355dbfb`), `6e664238` (`80da1371c`), `8c677dd2` (`efb225536`).

The remaining measured files at `c2b8cbd36` (counting newline bytes):

- `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs`: **1799 lines**.

- `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs`: **2675 lines**.

- `src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.cs`: **2097 lines**.

**Hosts — delivered surface changed.** Host separation remains landed (`ac61f820`, `cc9167aec`). The browser
dashboard project, host wiring and publish surface were removed (`6bae4427`, `849f62765`); current documentation
was updated (`12f07e75`, `062ad484b`); remaining dashboard-only code was removed (`de510074`, `7a7d0a543`);
its browser acceptance smoke was retired (`bee9a71f`, `655d95c4f`). The headless host remains the surface.
The paragraph immediately after the table describes the earlier dashboard arrangement and is retained unchanged
outside this refresh's scope. Previously recorded backlog `834495f5` (published runtime loses dependencies,
2026-09-09) was not re-verified.

**Persistent operation — partial.** Landed:

- Runtime generation status in `conductor status`: `f77f5f6c`, `56afd4c2f`; reading rotated generation logs:
  `b3a6634f`, `19a6532a6`.

- Out-of-process cohort and merge-train gate runs, adopted by a successor generation: `f47113b2`, main merge
  `5e0581b51` (the branch history includes `b6ca2c00c`, naming `goal/f47113b2`). This is gate adoption.

- Main-health detection pauses gating when main is suspected red: `01ce50dd`, `4975e8165`.

- Host-health signal on every acceptance gate: `68456acf`, `c258b316b`.

- Daily storage retention moved off the tick: `6c201067`, `b705ddaca`.

Additional landings:

- Fenced offline applier `ae7d1201` (`cd94682bb`, `4a3f63fa4`):
  `src/Mcg.AgentOrchestrator.App/Orchestration/OperatorIntentGoalApplication.cs:18`; offline application
  acquires the conductor lease and refuses an active owner at lines 49-64, saves with conflict rejection and
  completes intents only after persistence at lines 84-95.
- `conductor apply-intents` entry point `7a4bef78` (`0b0367c64`):
  `src/Mcg.AgentOrchestrator.App/Cli/CliConductorCommand.cs:36-37`.
- Worker adoption census `83e5fc4f` (`dc497bac2`):
  `src/Mcg.AgentOrchestrator.App/Orchestration/WorkerAdoptionCensus.cs`.
- Recorded inherited-worker ownership transfer `b8e8c3cb` (`46291ab44`):
  `src/Mcg.AgentOrchestrator.App/Orchestration/WorkerAdoptionTransfer.cs:13-22,63-65`, wired through
  `src/Mcg.AgentOrchestrator.App/Orchestration/ConductorLifecycleRecorder.cs:51-69`.

Remaining: workers whose identity is unproven are deferred rather than adopted
(`src/Mcg.AgentOrchestrator.App/Orchestration/WorkerAdoptionTransfer.cs:13-21`). A census and a recorded transfer
for identity-proven workers do not establish safe adoption for that deferred set; the stage remains partial.

**Evidence/economics — ongoing.** Earlier landings remain: Hermes identity `bbf6fe7c` (`a24b9c41`), source
inventory `76443477` (`cd90a071`, estimated prompt-token reduction 29.6%), typed worker context `29423867`
(main merge `1fcb834df`), focused-evidence/receipt reuse `29e8cbeb` (main merge `46167d98b`) and per-tick scan
reductions `1711c156` (main merge `6bda15bec`). New evidence slices: round-value `b1eac418` (`c41858e0a`),
false-fail accounting `e93305a0` (`6aa714c9b`), failure-clusters `e5eb3946` (`4a7d0bb9f`), lane-reuse-shadow
`34a11d50` (`9e0ccb38e`), landing-admission receipts `38cacc86` (`8cabd4572`), and Planner contract diagnostics
`f392f031` (`83d13e567`, integrated by `4ed565b10`). No matched efficiency trial was located in this
source/history trace;
these landings alone are not a matched provider measurement, and no trial or backlog store state was queried.

## Validation — 2026-09-06 12:47 UTC (historical)

- Main remains `6e1b66b5`; conductor `17752` is driving the curated board in bounded daemon mode from staged directory `1B478E1D2A2C86480A703F9A09C95216221476806FC62DEC4079DF0792930B75`. The migration stages above remain incomplete.
- Hook correction `936ffd2e` explicitly declares PowerShell for both configured hooks. Seven managed tests passed. Actual Claude Code 2.1.261 / Opus 5 executed the benign echo and blocked the compound echo; actual Grok 1.0.5 / grok-4.6 executed a benign echo with both hooks discovered. Correct spaced roots and owned teardown were checked; both final fixture roots and the temporary provider home were removed. Candidate `972f68d5` includes these tracked receipts and passed fresh Opus review (`de5a430c-c3167d74-20260906123249.out.log`). Full acceptance remains required. The intermediate `29f78a96` failed the real Claude benign command because the default Git Bash shell parsed the PowerShell suffix; the abandoned inner-only wrapper also failed its PowerShell control. Neither is credited as successful evidence.
- Recovery candidate `f34157a4` passed 34 independently run reconciliation/advance tests and fresh Opus review. Process-evidence candidate `b4f9b81b` passed fresh Opus review; its remaining real-pid-to-public-receipt composition gap is explicitly advisory, and historical process failures remain unresolved. Both goals are in full acceptance. Old failed Reviewer verdicts blocked both after Developer corrections resolved their findings; fresh-review intents `5ee6e035aa8b4b5b8813a8e37356b229` and `335ea086ddeb4ab98de2361fff15f980` applied and ordinary verification resumed. Backlog `2997f01a`, related to existing routing owner `1cf61a3d`, records that generation-transition defect.
- Gate-floor candidate `bec72dc2` did not establish its timing target. Real observation `operator-full-gate-a1088fcb-20260906T122242877` emitted CS2012 on the shared Core output and later terminated with `DotnetBuildSlotsBusyException`; it has no passing result. The real scheduler's two permits alias the same writable artifact directory. Controlled Windows file sharing reproduced a sharing violation only for overlapping writes to that shared path; serialized writes and simultaneous writes to separate paths succeeded. Receipt `artifact-overlap-bec72dc2.json` records the assembly identity and deliberately limited conclusion: this tests artifact ownership, not every compiler actor or the later slot exception. Backlog `469a7d48` is delivered to existing goal `a1088fcb` via Applied retry `02979a88cd7c4d859892d9b80c5c5f9d`; no competing implementation goal was created.
- CLI dispatch candidate `8730fbd2` has Developer-supplied real CLI/API green receipts, but the caller-lifetime-only baseline did not isolate the killing actor. The candidate detaches starter ownership and must still prove the complete ownership transition, real public-adapter negative control, deliberate cancellation and operator repeat. Tester requested the missing public-path coverage. Do not equate a `runtime-owned` diagnostic with an established persistent runtime owner.
- User-reported Hermes `0xc0000142` is corroborated by Windows Application Popup events for `hermes.exe` at 01:06:36Z and `python.exe` at 01:09:35Z. They predate current gates and their mechanism remains undetermined. Fresh owned identity verification at 12:43:42Z passed with pinned commit `5fc308a7`, exit 0 and confirmed job teardown (`hermes-identity-recheck-direct/receipt.json`). The preceding checked-launcher invocation returned 1 without output or a receipt and produced no new popup; that CLI-path failure is a separate observation. Backlog `bb525652`, related to Hermes parent `aa9c7fd6`, retains launch provenance and the required contained-path investigation. Version success does not establish ACP or model fit.

Evidence paths above are under `.orchestrator/operator-evidence/rearchitecture-20260906/` unless an exact dispatch log is named under `.orchestrator/logs/`. Anthropic review remains authorized and actual Claude reviews continued successfully throughout this interval.

## Earlier integrated state — 2026-09-06 11:45 UTC

- Four slices passed independent review and full acceptance: ingestion `3b9d6b12` → `fee18b42`, SQLite recovery utility `1426d14b` → `0bd22b45`, unpark `06b62ff8` → `ac09af58`, and source inventory `76443477` → `cd90a071`. Their accepted owning source/tests match the separately tested candidates. The unpark gate's intermediate handoff-log assertion was corrected only after a controlled delayed-observation experiment; terminal timeout assertions and separate pending-event coverage remain. Owning handoff class passed 7/7 before final review/acceptance. Receipt: `unpark-handoff-correction.json`.
- Activation `835e5b9c` used staged App SHA-256 `ed94a191cedfc0e0c57bbc4443e21460a8432c459cabd2a34084b24cd387c3df`, conductor PID 37116, ready at 10:35:23Z. It stopped deliberately at 11:04:33Z after tick 71 to resume the separately authorized gate-floor review; exact process absence was verified. These four integrated changes were active during the run. Receipt: `activation-835e5b9c.json`.
- Recovery's final source review passed, but full gate `e9fb9f63-0-20260906103606670-e137b50793b04385891c6420f64da44a` failed. An independent fresh integrated checkout of `d6e741f8` reproduced seven failures in 204 tests (197 passed), while both retained fixture hash tests passed. Incremental checkout reproduced CRLF materialization left behind by an attributes-only commit; rematerializing only the two fixture paths from the unchanged index restored their exact hashes. Disabling only the unconditional default reconciliation hook changed the two detached-live-process failures to 2/2 passing; the experimental edit was restored. Correct scoped process ownership and the remaining routing/exit contracts still require a reviewed fix. Receipts: `recovery-integrated-reproduction.json`, `fixture-incremental-checkout/result.json`, and `recovery-full-gate-failures.json`. The conductor has routed the failed gate to Developer; no waiver or contention diagnosis was made.
- Following the user's renewed explicit authorization of Anthropic repository review, automatic approval allowed the previously denied payload. Host 31480 started at 11:07:50Z but died before recording a Claude child or terminal artifact; this was not a completed reviewer launch. The same authorized read-only review then ran directly as Claude process 34028, completing at 11:23:14Z with exit 0 and a `needs-work` verdict on exact candidate `e20251f7`, with its checkout unchanged. Its blockers were the fixed test census, landed Hermes lane membership, and the measured serial resource chain. The two cleanup-hook lanes sum to 727766.659ms against 727773.221ms total lane execution; both declare the same exclusive key. The performance criterion remains unmet. Full review and provenance: `a108-direct-authorized-review.out.log` and `a108-direct-authorized-review.json`. Retry intent `9212e826d22546aba80af50357172fd5` applied the findings. The operator resolved the integration conflict at `b6fdd9fc`, retaining both new partitions and Hermes coverage; 38 manifest tests passed before the idle goal checkout fast-forwarded. Re-measurement and remaining corrections still belong to the goal.
- Recovery candidate `fa6b4f75` cleared all seven independently reproduced failures (`recovery-seven-regressions-fa6b4f75.log`). Subsequent Opus review found two new issues: the reconciler's live-process pre-gate bypassed injected identity/liveness seams, and its no-heartbeat branch silently held work on bare PID liveness. The conductor routed these to Developer; the earlier green tests do not waive these findings or establish a complete recovery fix.
- Process evidence candidate `20c9ffa9` adds a bounded fixture correction to `b3cde4a2`: test output may contain a probe apphost without its managed assembly, so only complete adjacent output can override the sibling project output. Six tests failed in focused attempt `c82be303-0-20260906112831234-66663e88a721422a89dbe6aed707a840`; all six now pass through both the sealed managed runner and the acceptance-style isolated layout. Receipts: `c82-focused-failures.json`, `process-evidence-probe-complete-closure-network.log`, `process-evidence-probe-gate-layout.log`. The operator's real Windows diagnostic harness also passed one bounded iteration, preserving actual identity and owned-job observations (`process-evidence-operator-harness.log`). These are diagnostic and fixture receipts, not a claim that the original intermittent process failures are fixed.
- Hook candidate `e095d506` passed its source review and six focused tests but failed the real Claude Code 2.1.261 operator check: both benign and compound echo calls executed even though the intended worktree-local hook ran. An unpaid reproduction proves that the rendered PowerShell `-Command` wrapper emits exit 1 with the hook's blocking stderr; the script's required exit 2 is lost. The existing test only asserts nonzero. The [Claude hook protocol](https://code.claude.com/docs/en/hooks) treats 1 as non-blocking. Evidence: `hook-real-harnesses.json`, `hook-real-claude.out.log`, `hook-transport-counterexample.json`. The installed Grok 1.0.5/grok-4.6 check cancelled before a tool result and remains inconclusive. The exact exit-code correction has been routed; these checks used generic disposable fixtures, not private source.
- Backlog `10ccd4af5ab640f2b2e1bb0234bf89d3` records the separate foreground-dispatch lifetime failure. An actual no-model CLI/API comparison with valid criteria attestation completes via API but loses the CLI dispatch host before worker completion (`application-adapters-attested-baseline-835e5b9c/result.json`). Caller-owned job lifetime is a hypothesis requiring a controlled caller-lifetime/handle experiment, not an established cause. Persistent runtime ownership must not depend on an optional dashboard remaining open.
- Managed filter translation drops the distinction between Boolean `&` and `|`: the actual translator emits identical argv for a union and intersection across disjoint class/method predicates. Backlog `b62f9223` is intaken behind focused-evidence project inventory. Its acceptance requires exact selected sets or explicit rejection, preserving supported manifest grammar and the managed runner. The initial mixed-filter zero-test invocation and mistaken executable override are excluded from recovery test evidence.

## Earlier operator receipts (status at recording time)

- Recovery candidate `f4efba14` adds only byte-preserving attributes to the existing `b752a84c` work. Its tree is identical to independently tested `165acafc`: 12/12 focused Infrastructure tests and 2/2 Core tests passed. Disabling reservation readmission and the conductor reconcile hook produced two failures; restoring the former direct terminal-record construction produced four failures out of five; restoring the candidate returned 12/12 green. Six fresh sparse checkouts prove the original fixtures change under `core.autocrlf=true`, while the attributes preserve both Git blobs under `true`, `false` and `input`; a text-diff control remains textual. The anonymized Opus check covered only the generic Git byte contract, not repository source. Final recovery source review, full acceptance and landing remain required. Receipt: `recovery-validation-f4efba14.json` under the operator evidence root.
- Unpark `825670b9` incorporates exactly the operator-tested fixture corrections; its production remains identical to `eea46ca7`. After conductor 39096 stopped cleanly at 08:58:55Z, six actual CLI edge cases passed the stated contracts with the runtime stopped, including preserved open human waits and a truthful committed-state diagnostic on projection failure. Receipt: `unpark-validation-825670b9.json`. Full acceptance `06b62ff8-0-20260906084704636-98e906db2c3841c4aedb9014478a37b8` subsequently failed the unchanged `AliveSuccessorHardCeilingReportsAliveTimeout` assertion; mechanism remains undetermined. The focused baseline was green, which does not establish candidate causality.
- Ingestion `23179575` moves complete-log reading, decision selection, normalization, caching and bounded snapshots into the existing `ProcessLogReader` owner. `BackgroundDispatchRunner` now sequences that collaborator and its measured ceiling drops from 3263 to 2660. Independent owning regression execution passed 35/35, zero skipped (`result-tests-23179575.log`). Final-source independent review and full acceptance remain required; a partial file alone is not counted as a new architectural boundary.
- Recovery utility and source-inventory full gates failed different process-lifecycle tests. Their diagnostic Developer rounds reproduced each utility failure individually and the inventory failure 26 times with passing results and no speculative edits. Both rounds then hit the existing no-change rejection despite their previously committed, independently validated implementations. Explicit operator verification receipts distinguish that diagnostic round from absence of implementation and preserve the failed full gates; no failure is waived or attributed to contention.
- Backlog `3afd37b17b6c41b389196a12748fb1ee` is intaken as `c82be3038e36448c914bb45cfc650dfe` to preserve discriminating identity/exit evidence and run controlled reproductions for these recurring process-lifecycle failures. It links the investigation to existing remainder-reliability work `26663491`; diagnostics may land while unresolved causes stay open. Current `OwnedProcessLaunchException.ComposeMessage` already projects native error and job facts, so the older `f7ba4a40` premise must not be implemented again.
- Gate-floor local review preparation completed while the daemon was stopped. Source inspection established that preparation writes local prompt/Git artifacts and starts no worker without `--confirm-dispatch-start`; automatic approval review approved that narrower action. Actual external transmission of the previously blocked payload remains unapproved, so goal `a1088fcb` is parked. No review process was started, and the measured 330-second lane criterion remains unmet.

- Activation `3f1ed91f`: conductor PID 39144 reported ready at 2026-09-06T07:06:16.9990673Z; staged App SHA-256 `70D1C83794F15243DF0C5915142BD3F8E3576C3B74497C9D9729928FB4200960`. The landed task-query command passed its live smoke. The conductor later stopped deliberately at 08:07:18.2375831Z, tick 173; exact PID absence was verified. Receipt: `activation-3f1ed91f.json`.
- Recovery utility goal `1426d14b`, candidate `920777ec`: both actual write verbs now preserve the competing writer's objective under the same controlled overlap that lost it in the baseline. Active and stopped-runtime comparisons passed, and the owning managed class passed 41/41 with zero skips. Actual utility SHA-256 `b67f22936b73b29b49634435389f2b505cc043dd837c97820d6dce714ddbbaba`. Independent Opus source review passed; operator verification intent `fc0a72a0` supplies its assigned offline observation. Full acceptance and landing remain required. Consolidated receipt: `maintenance-validation-920777ec.json`.
- Unpark candidate `84f28120` fixes the reproduced cross-goal lost update. Actual CLI dry-run, repeated-command, same-goal update and process-kill-before-writer-release rehearsals also passed. It is not ready to land: an unwritable event projection produces exit 1 and empty stdout after a durable transition; independent review confirmed that defect and the fabricated conflict status. A separate recovery-state fixture retains an open human-input row but changes its task from WaitingForHuman to Assigned during goal snapshot hydration. Developer correction `1fc805d5` requires preservation tests and review of that seam, without changing global recovery behavior. Receipts: `unpark-candidate-84f28120/`, `unpark-edges-active-84f28120/`, `unpark-edges-human-wait-84f28120/`.
- Worker-result authority goal `3b9d6b12`, candidate `dfabcc13`: independent managed execution passed 35/35 owning tests, including oversized valid results, malformed/absent results, preview bounds and stale finding replacement. First operator invocation failed NuGet restore under restricted network access and ran no tests; only `result-tests-dfabcc13-authorized.log` is a green execution receipt. Cross-family review and full acceptance remain required.
- Inventory acceptance on rebased `69785941` failed the unchanged sequential RunGoalService test at its 30-second local cancellation deadline. The unchanged class subsequently passed 17/17 in isolation; that does not establish the original missing-wake mechanism. Review rejected candidate `41dd10c8`, which only removed the deadline. Candidate `afe00335` changes the waiter to a level signal for the current tracked exit artifact and restores an explicit bounded timeout; it still requires verification and review. Inventory production source and its earlier matched source/token receipts are unchanged.
- Backlog `1df85dca` is intaken as goal `be5e06b0` for prospective acceptance evidence versus planning prerequisites. Its four criteria preserve genuine missing-design-input waits and require later operator evidence to remain an acceptance obligation. It follows the existing evidence-owner routing slice to avoid concurrent changes to that seam. Keyed intake's prefix failure recurred (existing items `893b28e6` and `7744230e`); using the complete backlog ID resolved it.

- Initial query goal: `7c57509f1c9341868530141eab01fb7f`, request key `rearchitecture-20260906-query-isolation`, five-role pipeline, slice of architecture owner `16ea5b17`.
- The first new runtime inherited a restricted Git environment and could not create the goal branch. It was orderly stopped, and the same curated board restarted with authorized Git/provider access. The next runtime created the worktree and started its Researcher; no duplicate goal was created.
- Hermes candidate `85a11e2b816b0a500420d5f49144df5e329e5051`: App build passed. Version-only identity probe exited 0; release `v2026.8.27`, head/peeled commit `5fc308a70719a83cccdbba4c0e39c23f5a8239d5`, annotated tag `fcebd62163497e77e5de00d26d2ed86cb4ef8761`, clean installation and confirmed version-job teardown. Raw receipts: `.orchestrator/operator-evidence/rearchitecture-20260906/hermes-identity/`. Reviewer retry intent `a289f9748621439fbd9d015e44d83700` was applied; acceptance still required.
- Reconciliation prerequisite `e9fb9f63`: Reviewer blocker confirmed against current source. `StaleDispatchProcessReconciler` constructs a terminal record with null verification and treats unavailable heartbeat as no live process. Developer retry `bac9fa538bcf4b5fa6ff800620dde751` directs use of existing authoritative refresh outcomes, preservation of Hold/Live/unknown evidence, and exact-once terminal-result application. No waiver was issued.
- Query candidate `2da2bdb4`: App build passes. In the same controlled fixture (31 synthetic goals, separate connection holding `BEGIN IMMEDIATE`), baseline `8ff16e2b` did not complete inside the 8-second writer window; candidate explicit task query completed while the writer remained held in 4546ms, exit 0 and unchanged goal snapshots. This proves that path's read behavior, not a population latency improvement. Candidate still falls back to mutation authority for implicit selection and missing/ambiguous targets, and the new tests incorrectly permit that behavior. Both this defect and the actual CLI test-project ownership mismatch were recorded on Reviewer task 5 before acceptance. Receipts: `.orchestrator/operator-evidence/rearchitecture-20260906/queries/`.
- Hermes acceptance attempt `bbf6fe7c-0-20260906034559313-8e6097172fad4d31b9a0b370b073a6cb` failed the disabled-collection ownership invariant: Hermes process tests mapped to Remainder while sharing the `ProcessSpawning` collection with two other lanes without a shared exclusive resource. The conductor routed the concrete TRX failure to Developer. Version identity success does not waive this gate.
- Hermes corrected candidate `6d2d3bfb` declared its actual process-test lane ownership. Acceptance `bbf6fe7c-0-20260906042501159-8df508baffc045a6a0edf467e6754f73` passed; the goal landed at `a24b9c41612457dd119f1977b167c84dcaaccd1e` at 04:45:04Z. Postlanding canary receipt: run-event `903187`. Parent Hermes fit backlog remains open.
- Query candidate `3d4891ae52a756f8b4d89a22880faf68bccf2b9f`: sanctioned App build passed; actual App SHA-256 `e25fb4ceb95937775fc9a2f6bc42ccc3099d1b8619f68543563431e50f05feb4`. Eighteen controlled writer-held calls (three each explicit task, implicit task, implicit tasks, missing goal, missing task, invalid flag) all completed with expected exits/output and unchanged goal snapshots. Six live-runtime task/tasks calls exited zero. Startup is included in timings and still hydrates state; this does not complete lazy host composition. Raw receipts: `queries/candidate-3d4891ae-matrix/` and `queries/candidate-3d4891ae-live/` under the operator evidence root. Runtime-stopped validation remains pending.
- The same query candidate's owning CLI test class ran 12 tests: 10 passed and two failed because help text and inbox mutation expectations were wrong. Independent Opus review confirmed both defects and identified combined invalid-target/flag error precedence. A deliberate negative control disabled only the read-route branch in an isolated checkout; explicit query and outbox-boundary tests failed at the forbidden transaction sentinel. The candidate was restored. These receipts establish useful controls, not a green candidate. Earlier malformed/zero-test method-filter invocations are excluded.
- Gate-floor candidate `e20251f70e1af00a6c56a00810c4d3c6b8878250`: 46 focused overlap/early-scheduling/manifest/collection tests passed. Full operator observation `operator-full-gate-a1088fcb-20260906T045946520` completed with six effective/peak concurrent shards in 800458ms and failed. A new test subclass broke a fixed 13-class census; the focused baseline control passed. Longest lane was Goal lifecycle commands at 406043.708ms, above the goal's 330-second ceiling; Worker dispatch fixtures took 336441.703ms. Structural coverage overlap was 79762.169ms. No contention cause is claimed. Raw start/result/progress/TRX receipts live in `gate-parallel-observation/`. This was an operator verifier observation, without state mutation, integration or acceptance. Two earlier probes with incomplete invocation context are explicitly excluded in `gate-probe/invocation-correction.md`.
- Source inventory baseline used the actual renderer on the retained e9 worktree with fixed goal/task input: 1765 indexed files, 33998 UTF-8 bytes, 8500 estimated tokens and 136 lines mentioning generated harness profiles. This is the production estimator, not billed tokens. Candidate comparison must use identical source/input and preserve useful source coverage. Raw receipts: `inventory-probe/baseline/`. Backlog `5745b4f4` is intaken as goal `76443477`; its future before/after measurement is operator-owned, not an implementation prerequisite.
- Backlog `1cf61a3d` records a separate routing defect: current writable defects and pending execution evidence are conflated, causing paid no-change Developer rounds or repeated Tester requests against unchanged broken tests. It is intaken as goal `3cc198ee`, depending on recovery `e9fb9f63`; coordinate its Driver changes with the policy owner. Focused evidence project-inventory backlog `7839db17` is intaken as `aab291fd`, depending on gate-floor `a1088fcb`.
- Query candidate `d20802780144cf1dc527242875c02def00c6c8d0` passed the owning CLI class (14/14). Disabling only its read-route branch produced 12 failures, including explicit query and outbox-boundary calls at the transaction sentinel; restoring the exact candidate returned 14/14 green. The same App SHA-256 `6917a5d510e7d281bb75bb7caeb732938f6c1a4aa109848be0bc9b567be46736` passed 18 held-writer, six live-runtime and six stopped-runtime calls. Consolidated receipt: `queries/candidate-d2080278-validation.json`. Independent Opus review `7c57509f-57005f9d-20260906054907.out.log` passed the source contract, with operator completion and full acceptance still separate.
- Source-inventory candidate `6c374626` reduced the matched artifact from 33998 to 23933 bytes and 8500 to 5984 estimated tokens (29.6%), with 136 generated-harness references reduced to zero. Exact file sets removed 404 harness files, one harness prep receipt and one generated handoff file; no indexed source/test/docs/scripts/config/guidance paths were lost. However, the actual candidate followed a Git-listed directory junction outside its declared root and read the marker class while reporting traversal complete. Receipt: `inventory-probe/link-candidate-6c374626/`. The initial Reviewer pass did not see the operator evidence: the emitted prompt contained none of the supplied junction receipt. A Reviewer retry supplies the reproduction through retry history; acceptance must retain this current blocker. Supplementary file-set evidence with the wrong baseline DLL identity is excluded in `inventory-comparison-identity-verified.json`; the original byte/token comparison used the correct identities.
- Operator intake correction: seven migration/source-inventory briefs used plain acceptance headings that the parser did not recognize, resulting in one fallback refined criterion despite four written requirements. The existing versioned `revise` API re-derived four criteria after a formatting-only correction, preserving all criterion text, owners, dependencies and completed work. Stored bytes and exact criterion lists were inspected: `criteria-format-verified.json`. The two newly intaken evidence fixes declare four criteria under the recognized H2 heading. In-flight workers retain their original dispatch snapshots; verify subsequent prompt delivery separately.
- Query operator finding `rv-7c57509f-17` received the actual stopped-runtime receipt and an actual CLI write-positive control on the same candidate and synthetic database. The note mutation waited for the eight-second external writer, completed in 8156ms after release, advanced only its goal from version 7 to 8 and committed its marker. The completed evidence reached the Reviewer through explicit `CriterionEvidenceOwnerMismatch` retry context. Review passed and full acceptance started. Receipt: `queries/candidate-d2080278-write-positive-control/result.json`. A retry initially omitted the required cause; its resulting clarification was answered before resubmitting with the explicit classification.
- Inventory candidate `5495ad7113537cb4c0138433dac02e668d88c409` checks link-bearing ancestors. The actual renderer excludes the previously leaked junction target and reports the skipped boundary. With the same input and source tree, it retains 23933 bytes / 5984 estimated tokens and the exact legitimate file set from `6c374626`. Actual Infrastructure SHA-256: `1EACB7D6AF311E41B449C7A005925E82B070529194392AE79297D66E6DD47F96`. Receipts: `inventory-probe/validation-5495ad71.json` and `link-candidate-5495ad71/`. These operator observations do not replace independent review or acceptance.
- Writer-inventory evidence identifies a recovery utility outside the conductor protocol. The actual `set-goal-status` utility reads before `BEGIN IMMEDIATE` and replaces the snapshot without an expected-version condition. A controlled two-connection WAL experiment preserved another writer's committed objective in the serialized arm, but silently lost it in the overlapping arm (both exited zero and reached version 3). Indexed and snapshot objectives then disagreed. Only synthetic databases were touched. Backlog `9829af20` owns the bounded utility fix; `requeue-task` independently reproduced the same lost update in its own serialized/overlapped comparison. Receipts: `maintenance-writer-probe/result.json` and `maintenance-requeue-probe/result.json`. This supports preserving and hardening direct recovery; it does not establish a universal sole-writer decision.
- Query acceptance `7c57509f-0-20260906063919588-e612b2f5d62248e3a7d7e201b148339e` passed and integration `6497eb1c7b75c1ffa5572b5f43d79065880917d9` landed. The integrated branch was rebased to `24afe447`; comparison with tested `d2080278` changes only the two operator documentation files, with identical production and test source. The next runtime activation must use the landed source.
- Inventory review exposed a fresh recurrence of existing backlog `845349a5`: its complete 20599-character result parses, but the actual runtime's retained 20000-character text loses `skills` and `confidence`. The persisted verification then has `WorkerResultPresent=false` and no merged findings, despite valid raw closures. Actual runtime Infrastructure SHA-256: `266514BEAAD74E9352D60D5BAC97E8F1572AF8B5196D1EBFC8CA4111382FCF03`. Paired actual-method receipts are `inventory-probe/review-5495-raw-parse.json` and `review-5495-retained-parse.json`. Retry intent `089fba36` requests only a compact result from the same completed review; the conductor invalidated the current acceptance attempt before redispatch. The underlying artifact-authority fix must preserve bounds without discarding decision evidence.
