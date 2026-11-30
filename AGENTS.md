# AGENTS

<!-- HARNESS-COUNTERPART-CONTRACT:BEGIN -->
Owns: shared repository discipline plus Codex harness operating guidance.
Counterpart: CLAUDE.md owns Claude Code harness operating guidance and links back to AGENTS.md for shared discipline.
Rule: Shared edits update BOTH AGENTS.md and CLAUDE.md contract blocks/anchor lists, or move the content to docs/operator-runbook.md or another shared home.
Driver takeover home: docs/operator-runbook.md#driver-takeover governs owner intake/pacing expiry at handoff and stop-and-ask on remembered/current instruction conflicts; both harnesses follow it.
Shared anchors:
- output-discipline
- retry-and-loop-control
- repository-rules
- architecture-and-design-discipline
- specification-discipline
- diagnosis-discipline
- dogfood-boundary
- operating-the-goal-loop
- safety
- evidence
Shared external anchors:
- [token-efficiency](docs/operator-runbook.md#token-efficiency)
<!-- HARNESS-COUNTERPART-CONTRACT:END -->

Attention is scarce. Preserve it.

Prefer short, decision-changing output over comprehensive dumps. Show what changed, what is blocked, what was verified, and what needs a decision. Suppress everything else.

> **Orchestrator operation:** [Runbook](docs/operator-runbook.md) — conductor procedure, stuck-goal playbook, state/store map. Read alongside this file for shared discipline and architecture invariants.
> **Console changes:** Apply the [responsiveness contract](docs/operator-runbook.md#console-responsiveness).
> **Test-design discipline?** Use the shared [`test-design-discipline`](docs/test-design-discipline.md) guidance and Reviewer checklist requirement.
> **Work accumulating without landings, or repeated review/correction?** Apply the shared [landing progress discipline](docs/operator-runbook.md#landing-progress-discipline) before another dispatch or full gate run.
> **Adding or splitting test source?** Follow the shared [`repository conventions`](docs/repository-conventions.md) that protect changed-test selection and isolated verification.
> **Assigning a verdict, terminal state, circuit trip, escalation, or retry-vs-fail choice?** Use [`dispositive-decision-discipline`](docs/dispositive-decision-discipline.md). One check: *could I write the justification for this outcome from what is in scope right here?* If not, the discriminating evidence was discarded upstream and the decision is a guess.

<!-- shared-discipline:output-discipline -->
## Output Discipline

All commands must minimize output by default.

- Narrow by path, pattern, and glob before running commands. Do not rely on PowerShell pipeline caps such as `| Select-Object -First N`; they create extra Codex permission prompts.
- Prefer bounded `rg`/`rg --files` for discovery. Use exact paths or symbols once known.
- Exclude generated/noisy trees when surveying source using `-g "!**/bin/**"` style globs for `bin`, `obj`, `.scratch`, `.orchestrator-prototype`, `TestResults`, and `playwright-report`.
- Do not run broad repo-root `rg` unless the path and pattern are tight.

Codex harness command guidance:

- For checked-in PowerShell scripts, prefer the repo-bounded `.\scripts\Invoke-RepoScript.ps1 <repo-relative-script.ps1> ...` to avoid repeated permission prompts.
- Run foreground CLI commands through `.\mcg-orchestrator.cmd <orchestrator-args...>`; `scripts\Invoke-OrchestratorCommand.ps1` requires explicit `-AppDll`. Keep arguments shell-plain (avoid `;`, `|`, `&`) to prevent PowerShell splitting commands.
- For operator monitoring, prefer `.\scripts\Invoke-RepoScript.ps1 scripts\Get-OrchestratorSnapshot.ps1 -GoalPrefix <goal1> <goal2>` for goals, processes, build locks and statuses.
- For SQLite, use `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-OrchestratorSqliteTool.ps1 <sqlite-tool-args...>` instead of `dotnet run --project ...`.
- If direct `git` commands prompt, use `.\scripts\Invoke-RepoScript.ps1 scripts\Invoke-Git.ps1 <git-args...>`.
- Locate, then read: use `rg -n "<name-or-pattern>" <path>` to find the line, then `.\scripts\Invoke-RepoScript.ps1 scripts\Show-RepoFileSlice.ps1 <path> <line> <count>` for a bounded window (default 80 lines, maximum 500). Use `-SymbolName <name>` to start at the first literal, case-sensitive match.
- Avoid `rg -C` until match count is known. Prefer `rg -n --count PATTERN path`, then inspect exact files/symbols.
- Read a whole file only when it is already known to contain fewer than 80 lines. The helper reports truncation as `Truncated: last line shown N; total lines T.`; request the next window only when the task needs more context.
- For `git diff`, use `git diff --stat` first, then inspect one file at a time.
- For build/test commands, use minimal verbosity and expand only failing output.
- If a command returns more than about 100 lines, stop, summarize the signal, and narrow the next command.

Good shape: `rg -n --count "ConductorDriver" src/Mcg.AgentOrchestrator.App tests/Mcg.AgentOrchestrator.Infrastructure.Tests -g "!**/bin/**" -g "!**/obj/**"`

Bad shape: `rg -n "goal|task|hosted|source-survey" .. -C 4`

<!-- shared-discipline:retry-and-loop-control -->
## Retry and Loop Control

Before repeating a command, state what changed or what is being narrowed.

Do not repeatedly run broad searches, diffs, build/test cycles, or dogfood actions hoping for a different result. If two attempts do not produce useful signal, switch strategy or ask for direction.

This repository implements an AI agent orchestrator. Avoid recursive or high-fanout behavior.

- Do not start Codex/orchestrator/subscription handoffs unless explicitly required.
- Do not run multiple agent tasks for work that can be inspected locally.
- Do not spawn workers to verify work until local evidence indicates the change is ready.
- Prefer one narrow verification command per change.

**Judging a dispatched worker's progress.** A worker showing zero stdout AND an empty worktree is NOT stalled — it is reading the brief + project context and planning. claude-cli/codex write nothing (stdout *or* files) during this phase, which is 4–6+ minutes for a complex brief. Judge a dispatch hung ONLY by a long-window absence of progress — default 15–30 min for Complex work — and confirm against the worker PROCESS (alive + CPU accumulating = thinking) before concluding, never a short empty-worktree snapshot. A short "backstop timer → cancel → re-dispatch" loop manufactures the very hang it's looking for and is the worst form of repeating-hoping-for-a-different-result; it also invites hallucinated root causes (rate-limiting, etc.) to explain the self-inflicted symptom. Inspect, don't theorize.

<!-- shared-discipline:repository-rules -->
## Repository Rules

- Treat version-controlled files as source. Build outputs, browser profiles, prototype workspace files, logs, scratch scripts, and previous run artifacts are not source structure.
- **Durable state lives in the stores, never in `.scratch`.** Canonical homes: SQLite (backlog, kernel state, collaboration-items) and tracked files (AGENTS.md, docs/, config). `--text-file` is the throwaway vehicle for long retry/note/progress/verify-manual/recover/answer/add-task text; `goal --brief-file` and `backlog-add --body-file` are the command-specific long-text forms. Once the command runs, the durable copy is the goal objective, task note, verification receipt, answer, or backlog item, so DELETE the scratch input. Clean `.scratch` as you go; never let it become a parallel faux-durable store. We keep migrating the codebase off scattered state files — do not reintroduce the same sprawl in operating habits.
- Core and Infrastructure intentionally keep flat public namespaces: `Mcg.AgentOrchestrator.Core` and `Mcg.AgentOrchestrator.Infrastructure`.
- Do not split those namespaces unless there is a strong API reason and a migration plan for consumers.

<!-- shared-discipline:architecture-and-design-discipline -->
## Architecture & Design Discipline

Before adding a member, field, case, or flag, think about the system ontology — what KIND of thing each type represents and what invariant it encodes — not just "where does my new thing compile." A change that types cleanly but violates the model is debt, not progress.

- **Every type carries an unwritten invariant. Name it before you extend it.** `AgentRole` means "an SDLC worker that executes a tracked goal Task via dispatch" — so a judge (a model the orchestrator invokes for its OWN function, never assigned a task) is NOT a role. It now lives as a `ModelFunctionBinding{Purpose, Lane, Model}` in a separate registry. Worker agents vs orchestrator-internal model functions are different kinds of thing; keep them in different homes.
- **The exclusion-set smell.** If adding a value to an enum/type forces you to special-case or exclude it almost everywhere that type is consumed, it does not belong in that type. Model it as its own concept instead of pounding a square peg into a round hole.
- **Do not restate centrally what the artifact can declare itself; a central registry of derivable facts becomes a merge hotspot.** When a shared file enumerates properties that already exist on the things it describes, every change to any of those things edits the shared file. Collisions then scale with landings multiplied by in-flight branches, and no scheduling fixes it because everything writes there. Prefer membership declared at the thing itself (an attribute, the existing collection) with the central file holding only what is genuinely central — names, exclusive resource keys, caps, measured estimates. Two guards when doing this: keep whatever proves no item silently escapes every bucket, since hand-maintained lists provide that coverage guarantee accidentally; and write the accompanying test to assert *invariants* (every class in exactly one lane, no empty lane, every declared key used) rather than a census, because a test that restates the registry breaks on every legitimate change to it.
- **Open domains take open extension points, not enum churn.** When the set of things is expected to grow (orchestrator-internal model functions: judges, samplers, summarizers, oracles), extend via a composable point — an open `Purpose` string + a registry — so the next one needs zero taxonomy change. Reserve enums for genuinely closed, exhaustive sets (the 6 SDLC roles).
- **Constraints are load-bearing; do not trade them for convenience.** The deterministic gates, subscription-budget-first posture, and evidence-over-narrative spine are invariants of this system. New work composes WITH them (e.g. an LLM judgment lands ADVISORY, never inside a deterministic gate; fan-out goes on free/cheap lanes, never the paid CLI). If a feature seems to require breaking one, that is a design signal to rethink the placement, not a license.
- **Match both the blast radius and the meaning of a control signal to the decision it drives.** Two independent axes, each load-bearing.
  - **Scope — how far the signal reaches.** Environment variables inherit into every descendant process; process-wide mutable statics reach every thread and concurrent operation inside one process. These are different hazards; do not treat them as one. Pick the narrowest channel that reaches the actual consumer, matching process boundary, lifetime, concurrency, and authority: a typed argument or scoped context first, then an explicit CLI argument, IPC, or an OS handle — reserving ambient env and mutable globals for the rare signal every reader genuinely should see. Heuristic (not proof): if unsetting it would change behavior in a process that has never heard of the feature, the scope is wrong.
  - **Meaning — what the signal actually asserts.** Separate intent from authorization from completed state: "transfer requested" is not "valid successor" and is not "authority transferred," and a perfectly-scoped flag can still encode the wrong phase. A path or token is a reference, not proof — at the point of a consequential action validate the artifact's contents, owning identity, and expiry/single-use semantics rather than trusting that a name was passed. Deriving a fact from its source beats inheriting a claim about it, but derivation must be atomic enough to survive reuse and check-then-use races: a bare pid is not an identity, so bind it to start time and image path, or hold the OS handle, and revalidate at the moment you act.
- **Choose where a value lives by what kind of value it is.** `docs/environment-variables.md` gives every `MCG_` name one of these categories; new values follow the same split.
  - **Setting** (a feature switch, capacity, timeout, budget or threshold an operator tunes): `.orchestrator/conductor-policy.json`, per project, typed and validated, reaching code as a typed argument. Log it when the conductor starts, and stamp it on any receipt it shapes. Never a new environment variable.
  - **Tool location** (an executable the orchestrator runs, such as crosswalk): a fixed path under the orchestrator data root, resolved once, with the path, version and hash recorded on every receipt that used it.
  - **Identity** (which project, data root, registry or repository a process opens): an explicit argument at the entry point. A child receives it through a deliberate handoff, never by inheriting it.
  - **Handoff** (a value the orchestrator sets for a child it launches, such as attempt ids, relaunch tokens, ready paths and log paths): an `MCG_` environment variable is the right channel here. Workers receive only the allowlisted names.
  - **Test seam** (a switch only a test flips): honored only inside test hosts; the conductor and workers never read it.
  - **Repository-owned fact** (lane membership, protected paths, exemptions): a committed `config/*.json`, changed through a goal.
  - `appsettings.json` ships in the build output and every fleet build replaces it, so it is not a place for anything an operator tunes. A rollout opt-out is none of these: land the change behind its tests and undo it by revert. A brief that asks for an environment variable setting or opt-out is a brief defect: raise a clarification instead of implementing it.
- **Make added behavior reachable from a live entry point in the same change.** Name a non-test caller that enables the behavior or a typed conductor policy setting that a live path reads and passes through. A parameter, flag, mode, or branch that only tests can enable is prohibited. For each new switch, state its default in the brief and justify that choice.
- **Put behavior where its data and invariant already live.** Prefer extending an existing seam that owns the concept over threading a parallel path; reuse the deterministic signal that already exists (e.g. select among parallel model outputs by an existing validator, not a model self-rating). Match the surrounding idiom.
- **Find the serial fraction first, and keep re-finding it (Amdahl).** Total speed-up is bounded by the part that cannot run in parallel, so before widening anything, ask: *what cannot go faster no matter how much parallelism or hardware I add?* Optimizing anywhere else buys nothing. This analysis is never finished — the bound moves as the system changes, and yesterday's answer is not today's, so re-run it from a fresh angle rather than citing the last conclusion. Three shapes to look for: an explicitly serial section (locks, single-writer designs, serial test collections); **a capacity constant, which is a serial fraction in disguise** — a cap of N means work N+1 waits, and the cap is often inherited from a mechanism that no longer exists; and **a resource held longer than the phase that needs it**, which serializes everything downstream of it for no benefit. When a limiter queues work, cut the cost it rations until the limiter can be deleted.
- **Make the computation cheap before you make it rare.** When something is slow, ask first why it costs what it costs. Is it reading or parsing far more than the answer needs (a whole table, a whole goal document, a whole log)? Launching a process per fact? Re-deriving from text something that could have been stored as a value? Fix that first: a keyed read, a narrower stored shape, one process answering many questions. A cache, a memo or a once-per-pass guard comes second, and belongs on work that is expensive by nature, such as compiling and running tests. Both are worth having. The cheaper computation is the better outcome, because it has no invalidation rule to get wrong and no key to compute, and it keeps paying as history grows. Receipt: on 2026-11-14 an audit counted about 75 avoidance mechanisms, roughly 50 of them shielding work that was costly only because of how state was stored. One admission step deserialized all 637 merge-train receipts (14.4 MB) for each held goal on each tick to find one goal's latest receipt, while a table keyed by goal already existed. A brief that adds a cache states what the uncached computation costs and why it cannot be made cheap.

<!-- shared-discipline:specification-discipline -->
## Specification Discipline — the brief is the unverified root of trust

The gates verify "did the output match the spec," never "was the spec right" — so a sloppy brief lands a plausible-but-wrong implementation on green tests. A capable worker does exactly what the brief says — quality is set or lost in the brief. Before dispatch, run the objective through this rubric; each item is a scar:

- **External-interaction contracts — happy AND unhappy path.** For every external system/API/UI touched, state the exact contract incl. failure/edge behavior.
- **Observable success.** Say what the user SEES/experiences on success, not just "it works."
- **Ownership / lifecycle / hosting — decide it.** Where it lives, its lifecycle, its dependencies. Never offer "host here OR there"; collapse options into a decision or escalate the genuine fork to the human. Don't pass under-determination downstream.
- **Own the seams.** If work spans goals/files, name the integration contract and make integration verification a first-class, OWNED step — the bugs live in the unowned seams between locally-green pieces. ("Built but not wired": a "make X work end-to-end" goal that touches only Infrastructure + tests and no App/host/CLI is almost certainly not reachable.)
- **Verification class.** Tag it: TEST-VERIFIABLE (pure logic → automated gate suffices) vs REAL-WORLD-DEPENDENT (external/UX/integration → a green test is NOT "done"; ship a human/real-world checklist as the gate). Fake-API unit tests cannot prove an integration works; that takes a real round-trip.
- **Criterion owner / role feasibility.** Before assigning a criterion, name who will satisfy it and check the enforcement-sourced [`role-capability-matrix`](docs/role-capability-matrix.md). Route evidence no worker can produce to acceptance, the operator, or context-packaging explicitly in the brief.
- **Phrasing a correction.** Before writing a second correction to the same worker, read [`worker-guidance-discipline`](docs/worker-guidance-discipline.md). A prohibition invites variants and an adjective invites interpretation; give a decision procedure the worker can run on its own output, or point at an exemplar already in the repository. Say explicitly what is unchanged, so sound analysis is not redone.

Separate the axes when scoping: WHERE it applies (which goals) vs HOW it's implemented (stage/role/function) vs WHAT the increment limits (depth vs coverage) — conflating them produces contradictory specs.

<!-- shared-discipline:diagnosis-discipline -->
## Diagnosis Discipline — empirics over theorizing

Reproduce before you theorize. When something fails — especially an external CLI, model, or tool — run the smallest command that reproduces the behavior before concluding a cause or declaring it unfixable. Do not build a verdict on documentation, web reports, or aggregate stats alone.

- **The reproducing command beats the plausible story.**
- **If you catch yourself stacking hypotheses** (cross-block, version drift, platform restriction) without having run the thing, stop and run it. Layered speculation is a smell.
- **Aggregate stats flag WHERE to look, not the diagnosis.** Scorecards and pass-rates point at a suspect; confirm the mechanism with a direct test before acting on it. A model rated "Avoid" may just be mis-invoked.
- **Ambient causes demand the strongest proof, not the weakest — never conclude "resource pressure", "load", "flakiness", "rate limit", or "emergent" without definitive proof.** They explain any symptom and test nothing, so they are the tell of an unchecked story. Produce the receipt: the exact limit and its threshold, the process that acted, and the source of the exit code. Name the mechanism or write "cause undetermined"; never ship a vibe as a cause.
- **A contention hypothesis is proven by controlled experiment or it is not proven.** "These raced," "the box was loaded," "they contended on X" is the single most over-reached explanation in this repo, because concurrent work always *co-occurs* with the symptom and co-occurrence feels like evidence. Overlap in a log, a lane running at the same time, or a timing-sensitive assertion failing are all consistent with contention AND with an ordinary defect, so none of them discriminate. Proof means a controlled comparison — the same case serialized vs concurrent, with the specific claimed resource instrumented or removed, showing the verdict flips with that variable and only that variable. Absent that, the honest output is "mechanism undetermined," and the next step is to reduce the search space (bisect the lane set, isolate the resource), not to narrate.
- **Never durably record an unproven contention hypothesis; it will be re-read as fact.** This failure mode is specific and costly: once "resource contention" is written into a handoff, backlog note, commit message, memory, or code comment, every agent that later reads it inherits it as an established finding and re-derives conclusions from it, so one cheap guess steers days of work and crowds out the real cause. Unproven mechanisms either stay out of durable records entirely or are written in a clearly-labeled hypothesis section that states what evidence would confirm or kill them. When you inherit a contention claim, treat it as suspect until you find its receipt — and if the receipt is missing, say so and re-derive rather than building on it.
- **Cross-check a consequential result against a different model *family* before acting on it.** A driving agent that reaches a diagnosis, result, or fix it intends to act on or land first gets it independently verified by a different lineage — sol/codex → Opus 5 or Fable, and Opus 5/Fable → sol. Same-family agreement is a weak check: shared lineage means shared blind spots, so concurrence confirms little. The value is in the *disagreement* — that is where the missed defect hides. Required for anything load-bearing, not a courtesy.

<!-- shared-discipline:dogfood-boundary -->
## Dogfood Boundary

For ordinary implementation or debugging, inspect and edit source directly. A goal worktree under `.orchestrator-worktrees/<goal-prefix>` contains committed files only; uncommitted config does not ride along. When a brief gives absolute target paths, use them as written.

Provider profiles, role-based dispatch sandboxes, worktree lifecycle and local-model setup: see [`docs/operator-runbook.md`](docs/operator-runbook.md#provider-profiles-dispatch-sandboxes-and-goal-worktrees).

<!-- shared-discipline:operating-the-goal-loop -->
## Operating the goal loop

Goals are driven by the autonomous conductor (`conduct --loop`); manual dispatch verbs, recovery verbs and the stuck-goal playbook are operator procedure in [`docs/operator-runbook.md`](docs/operator-runbook.md).

- Build: `scripts/Invoke-WorkerBuildCheck.ps1 <project.csproj> [project.csproj...]` returns a bounded summary and retains full output under goal artifacts.
- Test: `scripts/Invoke-TestSummary.ps1 -Target <project-or-solution>`; never raw `dotnet test`, which launches the native test apphost on Windows.
- Diagnostic builds and lock recovery: the runbook's operating discipline section.

<!-- shared-discipline:safety -->
## Safety

For a stuck worker, use `cancel-dispatch <task-number>` (add `--goal <goal-prefix>` for another goal) or stop an exact known process id with `repo-process-stop --id <pid>`. Never run broad cleanup such as `Get-Process codex | Stop-Process`; it can kill the active Codex session.

Windows Firewall prompts once per executable path that binds a non-loopback address. Spawn the app as `dotnet <App.dll>` (covered by the standing ".NET Host" allow rule), never `dotnet run`/direct apphost exe, for anything that binds `0.0.0.0` from a worktree or fresh build output.

`mcg-orchestrator.cmd` with no arguments starts an interactive REPL that stays alive and holds build outputs. Always pass a command. Build/compiler servers are disabled repo-wide (`Directory.Build.props`/`Directory.Build.rsp`), so stale-node CS2012 locks should not recur; if builds still fail with "file in use", check for lingering `Mcg.AgentOrchestrator.App`/`dotnet run` processes and run `dotnet build-server shutdown` before blaming antivirus.

Tests that spawn the real app inherit the machine environment; pin provider env vars so assertions do not depend on which providers are live on the dev machine.

Quote PowerShell test filters containing `|`, for example `--filter 'AgentCatalog|PrototypeWorkspaceSeeder|WorkerProfile|WorkerDispatch'`.

<!-- shared-discipline:evidence -->
## Evidence

Record dogfood goal-boundary evidence with `dogfood-log add <goal-prefix>` or read it with `dogfood-log list --limit <n>`. Durable entries live in `.orchestrator/dogfood-log.db`, not in `DOGFOOD_LOG.md`. Keep entries short: goal id, objective, command/action, exit code, focused result, blocker/friction, verification, next follow-up.

For subscription/API-authored work, include a `Model fit:` note with the selected model or launcher, the task shape, and whether it was adequate, overkill, or underpowered. Use this evidence to tune future model selection.

Do not paste full prompts, full logs, or long API payloads.

Keep `DOGFOOD_LOG.md` as a pointer to the SQLite-backed command surface. Do not append durable entries there. Do not load historical archives into context for routine work.

Check the backlog before proposing follow-up work: `backlog-list` reads the canonical store (`.orchestrator/backlog.db`; the `BACKLOG.md` file is legacy and being retired). Update it at goal boundaries — `backlog-close` finished items and `backlog-add` newly discovered follow-ups as self-contained entries that need no conversation history.
