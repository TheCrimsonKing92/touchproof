This command and setup reference preserves the earlier README operator material. The canonical guide for driving, observing, and recovering goals is [docs/operator-runbook.md](operator-runbook.md).

## Driver token accounting

Use `driver-usage register`, `driver-usage collect`, and `driver-usage report` to associate a driving session, record usage, and compare intervals. See [Driver token accounting](driver-token-accounting.md) for examples and coverage.

`driver-usage report` adds a `Context per call` line for each Claude Code session. Only individual allocated segments count, and a segment needs known fresh input, cache reads and cache writes to contribute. The line shows the included call count, median and maximum context, the target, the count strictly above target and the excluded unknown-segment count. The target defaults to 400000 tokens. Pass `--context-target <positive-integer>` to override it. Other surfaces display a message that per-call context is not reported.

## Git launch measurements

`gate-stats git [--last <n>] [--top <k>]` reads the last measured gates (default 10)
and up to 100 recent tick events from current and rotated conduct logs. It prints launch
counts, summed git wall milliseconds, uncapped and capped elapsed-time shares, and top
calling methods. Gate time is summed measured lane elapsed time; its git coverage is
slot-held test-host launches, including fixtures. Tick windows include only their flow's
launches and completions received before the window closes; persistent processes may
remain untimed. Summed parallel git durations can exceed elapsed time.

The final line is `verdict=step-2` when aggregate git time exceeds 5 percent of measured
gate time or 20 percent of tick time, otherwise `verdict=close`. Fewer than the requested
number of measured gates, or no usable ticks when gate share is below the threshold,
produces `verdict=insufficient-data`. Old rows without attempt identity or git data do not
count as measured gates. Run ten real gates after landing before using the verdict to
decide whether to replace the dominant git read paths.

## Lane wall prediction

`gate-stats lane-prediction [--last <n>] [--json]` compares recorded Balanced lane
wall predictions with first-run receipts from the same attempts. It reads the newest
10 attempts with Balanced lanes by default. Separate diagnostics identify missing or
unusable plans encountered along the way and missing, ambiguous, or unusable receipts.

Each lane shows predicted and actual wall seconds, the actual-to-predicted ratio, and the
largest recorded packing unit by predicted serial seconds. A unit is either a whole
collection or a single class. Historical plans without unit metadata show `unrecorded`.
Rerun wall seconds are listed separately by run ordinal. Each gate reports independent
predicted and actual maxima, including ties. The actual maximum is marked incomplete
when any planned lane lacks a usable first-run receipt.

Text output uses tab-separated fields. JSON returns an array with lane records, summary
fields, and structured diagnostics. Entries with no lanes carry diagnostics. Report-wide
diagnostics, including `no-eligible-gates`, have a null gate ID. Unavailable numeric
values are null in JSON.

## Integration scope authorization

`integration-scope <goal-prefix> <round-id> <full-original-sha> <full-main-sha> <approve|original-only|revoke> --text-file <reason-path> --idempotency-key <key> [--path <exact-file> ...] [--approval <intent-id>] [--json]`

The local human operator submits this typed intent for one open conductor conflict-integration round. Read its round ID and full heads from the integration journal or pending scope requirement. `approve` requires exact repository-relative files, `original-only` confirms scope without adding paths, and `revoke` names an approval intent ID. Paths cannot be directories, globs, repository metadata or traversal. Additional approvals accumulate separately from original conflicts.

Submission acknowledges queued intake. Inspect the returned intent until Applied or Rejected; only application records authority. Reuse the same idempotency key for redelivery of the same request. Prose answers do not grant file authority. A scope clarification without typed confirmation blocks dispatch and provides one command with the exact round identities.

Authority survives restart and retries within the same open round. Terminal or replacement rounds require new approval, even with identical heads. Revocation blocks future admissions; an admitted attempt settles with its captured exact scope. Approval grants no acceptance or landing permission. Merge parents, clean worktree, build and compare-and-swap restore checks still apply.

## Fleet conduct-tail sources

`project event-sources` exports home and every registered authoritative workspace as a complete conduct-tail source list. It accepts no project filter or output options and ignores the selected project. Aliases share one record: home is canonical when aliased, otherwise the stable registration order (OrdinalIgnoreCase then Ordinal) chooses the label. Different authoritative state stores remain distinct even when their repository roots match. Final labels sort ordinally; home has no special first position.

Stdout is BOM-free UTF-8, one `label=absolute-path` record per line with LF terminators, including the final record. Split each record at its first equals sign. Spaces and equals signs inside paths are literal; no quoting or escaping is added. The exporter resolves and validates the entire list before writing stdout. Registry/binding failures or unrepresentable labels/paths return exit 1, a bounded diagnostic on stderr and no source records. It does not create or migrate stores, open or create logs, change selection or configuration, or start a follower.

In Windows PowerShell or PowerShell 7, choose the file path and explicitly write successful output as BOM-free UTF-8:

```powershell
$sourceList = 'C:\operator files\fleet-sources.txt'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$previousEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = $utf8 # Decode native stdout as UTF-8 in both PowerShell versions.
    $sources = @(& .\mcg-orchestrator.cmd project event-sources)
    if ($LASTEXITCODE -ne 0) { throw 'Fleet source export failed; source list was not updated.' }
    [System.IO.File]::WriteAllText($sourceList, (($sources -join "`n") + "`n"), $utf8)
} finally {
    [Console]::OutputEncoding = $previousEncoding
}
conduct-tail follow --logs-from $sourceList
```

The installed conduct-tail starts at the end of existing logs, follows rotation and waits for missing log files to be created. Its source list is fixed for that run: export again and restart the follower after registrations change. Installing or modifying conduct-tail and resume checkpoint policy are separate operator concerns.

## Fleet attention

`attention fleet [--json] [--limit N]` reads home and every registered project through the console's workspace registry and binding authority. The default limit is 50; N must be a nonnegative integer. Duplicate flags, missing values and invalid values fail with exit 1 before stores are opened. All projects are read even with `--limit 0`.

The query lists live unresolved human waits (including owner input, landing approvals and escalations), reach-up collaboration items and owner-question holds. Answered, parked and terminal attention stays excluded, as does prospective Acceptance/Reviewer evidence. It does not select a project, create/migrate stores or acquire a state writer. The selected-project file is neither consulted nor changed. Explicit invocation root/state expectations are still verified. Existing single-project attention output is unchanged.

One proven canonical state-store path produces one read and one project outcome. Sharing a repository root alone does not merge projects. Home wins an alias group; otherwise the first registration under OrdinalIgnoreCase then Ordinal ordering wins. Remaining distinct names appear in `aliases`, sorted by the same order. Unresolved registrations remain separate. Follow-up commands bind the canonical project (displayed home uses `--project=default`) and tenant, retain full known identities and reuse existing answer/dismiss/retry templates. An unavailable or unsafe-to-qualify action is null.

A registration named `home` (case insensitive) conflicts with the fleet's home identity. It produces a `registry-unavailable` inventory diagnostic, `complete=false` and exit 1; home and other registered projects still return their rows. Rename the conflicting registration to include its workspace in the inventory.

Items sort by original UTC raised/requested time, oldest first, then project, goal, source and item ID ordinally; unknown times sort last and null goal sorts before a non-null goal. A source's unset minimum timestamp is unknown. Deduplication uses the complete `(project, source, goalId, itemId)` tuple. The limit applies after sorting; `total` counts observed unique actionable items before limiting and `omitted = total - items.length`.

JSON uses an `AgentReadEnvelope`: `schema` is `mcg.fleet-attention`, `schemaVersion` is integer 1, `generatedAt` is a UTC ISO-8601 round-trip string, and `payload` is an object with these always-present fields:

| Field | Contract |
| --- | --- |
| `items` | Array of objects with exactly `project` (canonical string), `source` (`human-wait`, `collaboration-item`, or `owner-question`), `goalId` (full string or null), `itemId` (full opaque stable string), `kind` (existing source kind string), `raisedAt` (original UTC round-trip string or null), `question` (full original display question/reason), and `nextAction` (qualified command string or null). |
| `projects` | Array sorted by canonical name ordinally. Each object has `project` (string), `aliases` (string array excluding canonical name), `status` (`available` or `unavailable`), `itemCount` (pre-limit integer when available, null otherwise), and `error` (null when available, otherwise `{code, message}` strings). |
| `total`, `omitted` | Nonnegative integers covering successfully read projects only. |
| `complete` | Boolean, true only if inventory enumeration and all workspace reads succeeded. |
| `errors` | Array of enumeration failures as `{code, message}` strings; registry enumeration failure uses `registry-unavailable`. Workspace errors remain on their project outcome. |

Empty arrays and nullable fields are always emitted. Per-project errors use `missing-store`, `unreadable-store`, `unsupported-store`, or `read-failed`, based on the observed failure. A project contributes rows only after its complete read succeeds. Healthy projects' rows survive another project's failure; text prints `project-unavailable` diagnostics and JSON preserves the failed outcome. Exit 0 means complete inventory, exit 1 means incomplete inventory or argument failure. Partial totals are observed counts, never an estimate for unavailable projects. Cancellation terminates the read and cannot report complete success. Reads are independent per project, with no fleet-wide atomic snapshot.

## Backlog item detail

`backlog-show <id-prefix> [--summary] [--json]` reads a backlog item without changing state. Default human and `--json` detail remain unchanged; full JSON uses `mcg.backlog-item`.

`--summary` reports the complete id and title, status, created/updated timestamps, source goal, authoritative claim owner/version/coverage and ownership ambiguity. It gives exact counts for linked goals, replacement lineage, prerequisites (`dependencyCount`), dependents and notes. Ambiguous legacy ownership retains `legacy-owner-ambiguous`, no selected owner and the exact ambiguous linked-goal count.

Summaries explicitly list omitted body, note text and history arrays and provide a full-detail command using the complete id. JSON summaries use the distinct `mcg.backlog-item-summary` envelope (`schemaVersion: 1`, `generatedAt`, `payload`), with `omittedSections`, counts and `fullDetailCommand`; omitted payload fields are absent rather than empty placeholders. The expansion command retains `--json` for JSON summaries. Both `--summary --json` and `--json --summary` work after the id. This reduces output volume; storage reads and latency are not promised to decrease.

## Task graph repair inbox

`add-task [--goal <prefix>] <role> <description> [--before-role <role>]` submits an operator intent. It prints the intent id, pending status and replay key; no task exists until the conductor applies it. `--text-file <path>` supplies the description. Poll `operator-intent-status <id> --wait` for the applied/rejected outcome.

For ordered atomic repair use `repair-task-graph [--goal <prefix>] --plan-file <path> [--idempotency-key <key>]`. Example plan for Developer → Reviewer:

```json
{"insertions":[{"role":"Planner","description":"Plan the change","beforeRole":"Developer"},{"role":"Researcher","description":"Establish evidence","beforeRole":"Planner"},{"role":"Tester","description":"Verify the change","beforeRole":"Reviewer"}],"expectedFinalRoleOrder":["Researcher","Planner","Developer","Tester","Reviewer"],"version":1}
```

Each placement resolves against the simulated preceding insertions and requires exactly one matching role. The conductor rejects the entire plan on invalid payload, missing/ambiguous placement, final-order mismatch or a new predecessor for an already-admitted/running/completed task. Rejection changes neither tasks nor progress. Lifecycle holds survive application. Separate bare commands are separate operations; submit one plan for an atomic repair.

Bare replay binds the goal id and canonical complete request contents, independent of graph version and file location. It returns the original intent/outcome before or after application and restart. An identical later insertion requires a fresh explicit `--idempotency-key <key>`. Conflicting key reuse fails closed; plan/text contents are stored in the inbox. `--json` emits the existing intent envelope.

## Verify

```powershell
dotnet build Mcg.AgentOrchestrator.sln -c Release
.\scripts\Invoke-TestSummary.ps1 -Target tests\Mcg.AgentOrchestrator.Core.Tests\Mcg.AgentOrchestrator.Core.Tests.csproj -Configuration Release
.\scripts\Invoke-TestSummary.ps1 -Target tests\Mcg.AgentOrchestrator.Infrastructure.Tests\Mcg.AgentOrchestrator.Infrastructure.Tests.csproj -Configuration Release
dotnet run --no-build --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -c Release -- prototype
```

## Windows Setup

On a new host, run `.\mcg-orchestrator.cmd host-exclusions --apply` once from an elevated PowerShell using the same account that runs the orchestrator. `host-exclusions` without a switch reports each required root as `present` or `missing` and changes nothing. Without elevation it prints the required roots and one command to run in an elevated PowerShell. `--apply` requires elevation, adds only missing exclusions, re-reads the list, and returns nonzero if any required root remains missing or a cmdlet fails. The verb never removes exclusions and is never run automatically. NuGet packages follow `NUGET_PACKAGES` when set, otherwise the user profile's `.nuget\packages`; a `globalPackagesFolder` set only in NuGet.Config is not detected.

`user-path-sweep` reports stale sandbox entries in the current Windows user's PATH. With `--apply`, it saves the full prior value to a timestamped file in `user-path-backups` under the orchestrator state directory, removes the stale entries from the user registry PATH, and verifies the stored value. The printed backup path identifies the file for manual recovery.

From a checkout, use the launcher when you do not want to repeat the project path:

```cmd
mcg-orchestrator.cmd doctor
mcg-orchestrator.cmd goal "Build feature X"
```

To publish a local Windows executable:

```powershell
.\scripts\publish-windows.ps1
.\artifacts\mcg-agent-orchestrator-win-x64\Mcg.AgentOrchestrator.App.exe doctor
```

The default publish is framework-dependent and single-file for `win-x64`. Add `-SelfContained` when you need a larger build that does not rely on a locally installed .NET runtime.

Orchestrator-managed `dotnet test` runs write build/test artifacts under a bounded slot pool at `%TEMP%\mcg-dotnet-isolated\slots\` so Windows Firewall sees stable `testhost.exe` paths. If Windows prompts on first use, allow the `.NET testhost` path once; subsequent worker, verification, and acceptance runs reuse the same slot paths instead of creating per-goal executable locations.

---

# FUNDAMENTALS

The CLI centers on six alias verbs. All other verbs are covered in [ADVANCED](#advanced).

> **Operating the orchestrator? See [`docs/operator-runbook.md`](operator-runbook.md).** The default path is the autonomous conductor (`conduct --loop`), which owns workspace creation, dispatch, acceptance, and landing. The "Core Loop" immediately below is the lower-level **manual** verb sequence — keep it for granular or fallback control, not as the primary workflow.

## Autonomous execution

Use `conduct --loop` as the main execution primitive. The conductor advances active goals through workspace creation, role dispatch, verification, acceptance, landing, dogfood logging, and cleanup until every goal is done or escalated.

The automatic default is the Scout pipeline: Planner -> Developer -> Tester -> Reviewer. Scout is the only multi-role intake; goals created earlier with a Researcher task still run. Intake and policy gates route engagement by risk, so trivial slices can use a minimal path while broader or riskier work gets the roles and human attention it needs.

The acceptance gate remains the safety boundary: a goal lands only after its task gates, configured build/test verification, and change-risk checks pass. For operating details, policies, stuck-goal recovery, and manual fallback commands, use [`docs/operator-runbook.md`](operator-runbook.md).

## Core Loop (manual verbs — fallback; prefer `conduct --loop`)

```text
simple-goal "Build feature X" --epic "Feature X"
  (or: goal "Build feature X" --simple --epic "Feature X")
  (or: goal --brief-file brief.md --epic "Feature X")
subscription-dispatch 1                # prepare dispatch for the first task
start-dispatch 1 --confirm-dispatch-start
refresh-dispatch 1                     # collect result once the worker exits
accept                                 # merge to main when all tasks pass
```

Use `next` at any point to see the prioritized recommended next command for where the goal stands. Use `next --full` for a complete inspection view.

## `next` / `next --full`

```text
next [goal-id]
next [goal-id] --full
```

`next` prints prioritized recommended follow-up commands covering pending human input, failed tasks, failed verification, running dispatches, missing verification, assigned work, and pending tasks.

`next --full` expands the view with the full goal inspection: status, monitor, readiness preflight, evidence summary, stage readiness, verification gates, verification and human-input worklists, subscription plan, model outcomes, loop health, failure triage, recovery plan, supervisor plan, and operator inbox.

## `goal`

```text
goal <objective>
goal --brief-file <path>
goal --brief-file <path> --summary
goal --brief-file <path> --depends-on <goal-prefix>
goal <objective> --simple
goal --brief-file <path> --simple
```

`goal <objective>` creates and activates a goal for delegation; the automatic default is the Scout pipeline (Planner → Developer → Tester → Reviewer). Scout is the only multi-role intake; goals created earlier with a Researcher task still run. Pass `--brief-file <path>` to read the objective from a file instead of the command line — useful for long multi-line briefs.

Pass `--summary` for a compact text receipt after standalone creation commits: outcome, full goal id, persisted status, selected pipeline, task ids/status/roles, and confirmed epic/backlog links. It omits the brief and JSON plan, displays at most ten task rows with titles limited to 120 Unicode characters (including an ellipsis when shortened), and reports omitted tasks. Warnings remain complete. Keyed replay describes the existing durable goal. Existing input, pipeline, role, link, dependency, request-key and autonomy options remain available; `--simple`, `--run`, `--from-backlog` and other command aliases reject summary mode before mutation. Without `--summary`, output is unchanged.

Pass `--simple` to create a single-Developer goal (equivalent to `simple-goal`). `simple-goal <objective>` and `simple-goal --brief-file <path>` are the direct single-task forms.

Before creation, `goal` with an inline objective, `--brief-file` or `--text-file` prints early brief diagnostics as `BRIEF-LINT <severity> <kind>: <message> remedy: <remedy>`, one line per finding. `revise <goal-id> --brief-file <path>` and `revise <goal-id> --text-file <path>` print the same diagnostics before recording the revision. Clean briefs add no output. The severity is `blocks-dispatch` for Git-directory references or unscoped skill definition filenames, `blocks-cli-start` for readiness high-risk words, or `advisory` for inline heading splits and missing test-removal declarations. These lines never block creation or revision and do not change exit codes; existing dispatch and start checks still apply. Diagnostics inspect the brief only, so later task text can introduce additional dispatch risks.

### Epic membership at goal creation

Pass `--epic <id-or-title>` to select an existing epic. When you omit this option, a replacement or retry uses its predecessor's recorded epic. Other new goals, and successors of older goals without a recorded epic, use the source backlog item's epic. This applies to CLI creation, backlog intake, and board fill.

If creation cannot resolve one epic, the command returns `GOAL_EPIC_REQUIRED` before creating the goal or reserving intake. Pass an existing epic or use `epic-assign <backlog-id> <epic>`. For batch intake, every new goal needs an epic before the batch starts creating goals.

### Goal dependencies

The repeatable `--depends-on <goal-prefix>` flag records each dependency in the same commit that creates the goal, holds the goal until the dependency lands, and is refused with `--simple`, `--run`, `--from-backlog` and `--backlog-item`.

`goal-depends <goal> --on <dependency>` records a hard dependency used by the conductor's dispatch-start gate. It does not interrupt workers already in flight. Use `goal-depends <goal> --remove <dependency>` to remove one link, or `goal-depends <goal> --clear` to remove all links. Supply exactly one of these flags; self-dependencies and cycles are rejected, as are removal of an absent link and clearing an empty dependency set.

After plain-brief `goal` filing commits and applies explicit dependencies, it can print `DEPENDENCY_SUGGESTION goal=<new8> cited=<cited8> status=<cited status> command=goal-depends <cited8> --on <new8>` to standard error (including summary mode) and append the identical line to the conduct event log. The proposed command holds the cited goal until the newly filed fix goal lands; applying that hold remains the operator's judgment. The advisory never changes dependencies, and an advisory failure only prints an unavailable note without failing filing. Keyed replays do not repeat the advisory.

Only Markdown ATX (`#`) or Setext (underlined) sections titled `Measured premise` are scanned, case-insensitively with an optional trailing colon. Each section extends through nested subsections to the next heading of the same or higher level; repeated sections are all scanned. A citation is a standalone eight-hex prefix or full 32-hex goal ID, case-insensitively, with no adjoining letter, digit or underscore. It must uniquely resolve against all kernel goals before eligibility filtering. The containing bullet (including wrapped lines and multiple sentences, excluding nested bullets) or prose sentence must also contain a whole-word or whole-phrase cue: `attempt`, `ran`, `running`, `in flight`, `burning`, `host time`, or `paid round`. Phrase words allow whitespace variation; there is no stemming or punctuation substitution (`attempts`, `paid rounds`, and `in-flight` do not match). Prose sentences end at `.`, `?`, or `!` followed by whitespace or paragraph end; cues never cross paragraph boundaries. Link labels and inline code count; link destinations and fenced code blocks do not, and fenced headings do not affect section boundaries. Terminal goals, the new goal itself, and pairs with a direct dependency in either direction are excluded. Each qualifying cited goal produces one line, in order of its first qualifying occurrence; IDs render as lowercase eight-hex prefixes and status as the goal status name.

## `backlog-list`

`backlog-list [--all] [--newest-first] [--limit <n>] [--status <value>] [--text <pattern>|--text=<leading-dash-pattern>] [--json]`

Lists backlog items oldest first by default. Use `backlog-list --status Open --newest-first --limit 20` to select recent matching items. `--newest-first` orders by creation time descending, then ID ascending for equal instants, after status/text filtering and before the optional limit. Omitting the limit returns every match; zero returns none. `--all` retains its existing status behavior; ordering does not change membership.

Human and JSON output use the same selected IDs and order. `--json` retains the existing full rows and versioned `mcg.backlog-list` envelope. Listing is read-only and does not change priority, claims, or automatic intake. This option does not change storage reads or promise lower latency.

## `author-draft`

```text
author-draft <backlog-id-prefix>
```

Runs one synchronous Author round with the clarification Author's launcher (`claude --model sonnet --permission-mode plan -p`) and ten-minute bound, using the backlog title, body, annotations and active `author` / `author:brief` lessons. Run from the repository root checked out at current main HEAD with no tracked edits; a different checkout or a main change during the round fails with a receipt.

Draft markdown and a JSON receipt go under `.orchestrator/author-drafts` (or the selected project's/tenant's state directory). The receipt records the item id, main SHA, model exit code and individual checks for the four sections, declared criteria, owner sentences with verification classes, and tracked premise file citations with valid lines. Failed checks retain the draft, print their details and exit 1. A stale premise writes only a receipt with its reason and evidence, prints the reason and exits 2. Model failures or malformed JSON exit 1 with a failure receipt.

Every draft prints its path and `goal --brief-file "<draft-path>" --backlog-item <item-id> --backlog-coverage full` for separate filing; exit 0 means all checks passed. Drafting reads the backlog without schema writes; it never files a goal, submits an intent or updates the backlog.

## `accept`

```text
accept [goal-id] [--skip-verify] [--keep-workspace] [--autonomy <policy>]
```

Runs the goal acceptance check, fast-forwards the goal branch into `main`, auto-records a dogfood log entry, and removes the goal worktree. Stops before any gate that has not passed. Do not use `--skip-verify` to land an otherwise green goal; if a gate defect blocks landing, file and fix the gate bug, then re-run acceptance. Add `--keep-workspace` to skip worktree removal and `--autonomy` to override the default policy.

## `stop`

```text
stop <goal-id-prefix> <reason> --as cancel|park|rollback|abandon|supersede
```

Stops a goal using the named disposal mode:

- `cancel` — mark the goal stopped
- `supersede` — mark the goal stopped with replacement implied
- `park` — pause the goal for later resumption
- `rollback` — revert the goal branch to its pre-work state
- `abandon` — remove all goal artifacts including the worktree

## `config`

```text
config agents
config profiles
config policy
config doctor
```

Displays read-only configuration state. `agents` lists role-to-model assignments; `profiles` lists saved worker command templates; `policy` lists autonomy policy presets; `doctor` runs the setup health check (equivalent to the standalone `doctor` verb).

---

# ADVANCED

## Interactive Console

```powershell
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj
.\mcg-orchestrator.cmd
```

The same verbs run as one-shot CLI commands:

```powershell
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- goal "Build feature X"
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- doctor
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- provider-smoke openai --confirm-paid-smoke 4
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- agents
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- agent Reviewer OpenAI gpt-5.2 "OpenAI reviewer"
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- status
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- next
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- subscription-dispatch 3
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- start-dispatch 3 --confirm-dispatch-start
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- refresh-dispatch 3
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- accept
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- tasks status Assigned role Developer
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- brief 3
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- verify 4 "dotnet --version"
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- verify-manual 4 passed "Manual smoke looked correct"
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- pending
```

## Full Verb Surface

```text
doctor
host-exclusions [--apply]
user-path-sweep [--apply]
provider-smoke [openai|anthropic|ollama] [--confirm-paid-smoke] [task-number]
author-draft <backlog-id-prefix>
goal <objective>
goal-depends <goal> --on <dependency> | --remove <dependency> | --clear
goals
agents
agent <role> <provider> <model> [name]
status
status [goal-id]
monitor [goal-id]
acceptance [goal-id]
evidence [goal-id]
stages [goal-id]
gates [goal-id]
verify-needed [goal-id]
input-needed [goal-id]
next [goal-id]
subscription-plan [goal-id]
advance [goal-id]
advance-subscription [goal-id] --confirm-subscription-advance [--confirm-large-paid-subscription-start]
delegate [goal-id]
task <task-number|task-id-prefix>
tasks [status <status>] [role <role>] [id <task-id-prefix>] [evidence <kind>] [event <kind>]
add-task <role> <description>
verification-plan <task-number> [plan]
brief <task-number>
timeline
timeline [goal-id]
task-timeline <task-number>
pending
run <task-number> [--confirm-paid-api-run] [--confirm-large-paid-api-prompt]
api-run <task-number> [--confirm-paid-api-run] [--confirm-large-paid-api-prompt]
retry <task-number> <message> [--cause <cause>]
dispatch <task-number> <worker-name> <command>
worker-profiles
worker-profile <name> <command-template>
worker-profile-check [name]
provider-connections [--json]
provider-connections check --profile <profile-id> [--json]
worker-profile-export <path>
worker-profile-import <path> [merge|replace]
worker-dispatch <task-number> <worker-name> <command-template>
profile-dispatch <task-number> <profile-name>
profile-dispatch-ready <profile-name>
subscription-dispatch <task-number>
subscription-dispatch-ready
start-subscription-ready --confirm-batch-start [--confirm-large-paid-subscription-start]
execute-dispatch <task-number> --confirm-dispatch-start [--confirm-large-paid-subscription-start]
start-dispatch <task-number> --confirm-dispatch-start [--confirm-large-paid-subscription-start]
start-dispatches --confirm-batch-start [--confirm-large-paid-subscription-start]
refresh-dispatch <task-number>
refresh-dispatches
logs <task-number> [stdout|stderr|exit|all]
cancel-dispatch <task-number>
verify <task-number> <command>
verify-manual <task-number> <passed|failed> <note>
verifications <task-number>
operator-intent-status <intent-id> [--wait [seconds]]
lessons [--applies-to <scope>] [--all] [--json]
lesson record --situation <text> --rule <text> --evidence <reference> [--applies-to <scope>] [--actor-kind human|agent]
criterion-evidence-map --goal <g> --criterion <brief-number> [--version <v>] <acceptance|operator> <required-scope> <finding-stable-id> <candidate-sha>
progress <task-number> <running|completed|failed|cancelled> <message>
ask <task-number> <question>
ask-goal <question>
answer <request-id> <answer>
models [refresh]
models declare <provider>/<model> [--profile <name>]
models undeclare <provider>/<model> [--profile <name>]
reassign-agent [--goal <goal-prefix>] <task-number> --model <provider>/<model> [--effort <level>] [--profile <name>]
model-functions
model-function-add <purpose> <lane> <provider> <model> [name]
accept [goal-id] [--skip-verify] [--keep-workspace] [--autonomy <policy>]
stop <goal-id-prefix> <reason> --as cancel|park|rollback|abandon|supersede
config <agents|profiles|policy|doctor>
conduct <goal-id-prefix> [--policy <Conservative|Permissive|Manual>]
exit
```

`progress <goal-prefix> <task-number> completed <message>` (also current-goal and `--goal` forms) queues completion together with a manual passed attestation when issued through the human CLI contract. Use inline text or `--text-file <path>`; the receipt preserves the resolved note, including file whitespace. The local CLI defaults to `--actor-kind human`, with actor `operator`, channel `cli` and assurance `local-process`; `--operator-actor <name>` supplies attribution. This is local-process attribution, not authentication of a physical person. Automation must use `--actor-kind agent`, which never requests automatic attestation. Worker reports, imported progress without an explicit attestation request and other progress statuses do not gain receipts.

Completion and its attestation persist together. The receipt represents manual observation; automated verification, criterion evidence, protected-path approval and goal acceptance retain their existing requirements. A distinct completion request for an already-completed task is rejected with `verify-manual <goal-prefix> <task-number> passed <note>` guidance. `verify-manual` remains available for separate attestations.

Each bare progress command creates a fresh request. Supply the same `--idempotency-key <key>` to replay an earlier request: identical payload and attribution return the retained intent/outcome without reapplying, including after restart or a task retry. Changed payload under that key conflicts. Use a new key for a distinct operation.

`operator-intent-status` reads the intent once and prints one status line, with exit code 0, when no option is supplied. Add `--wait [seconds]` (or `--wait=seconds`) to poll once per second until Applied, Rejected or the deadline, printing only the final status line. The duration is a positive integer and defaults to 300 seconds; the option may appear before or after the intent id. With `--wait`, exit codes are 0 for Applied, 2 for Rejected (including its outcome text), and 3 for Pending or Claimed at the deadline. Invalid arguments and missing intents retain exit code 1.

`task` accepts either a display number or a task id prefix. `tasks` lists the current goal's tasks and can filter by `status`, `role`, task `id` prefix, evidence kind, and timeline event kind. Evidence kinds include `none`, `execution`, `dispatch`, `process`, `running-process`, `completed-process`, `verification`, `passed-verification`, and `failed-verification`. Timeline event kinds match `ProgressKind` names such as `TaskDispatchRecorded` or `TaskVerificationRecorded`. `add-task` appends a custom task to the current goal and delegates it immediately when a matching available agent role exists. Valid roles are `Planner`, `Researcher`, `Developer`, `Tester`, and `Reviewer`. `verification-plan <task-number>` prints the current task plan; add plan text to update the pre-work verification checklist included in task details and prompts. Use `task-timeline` to inspect only the events for one task.

`advance` executes the top-priority next action only when it is safe and fully specified, such as starting or refreshing a recorded dispatch or delegating pending work; it stops before API-backed model execution so `run <task-number>` or `api-run <task-number>` remains an explicit operator choice. `advance-subscription` follows the same safety policy, but prepares a provider-mapped subscription worker dispatch instead of directly running an assigned OpenAI or Anthropic task; add `--confirm-subscription-advance` when deliberately using that path, and add `--confirm-large-paid-subscription-start` when the selected paid subscription prompt is large enough to require explicit cost confirmation. `delegate` reruns role-based assignment for pending tasks.

### Retry causes

`retry <task-number> <message> --cause <cause>` queues a retry of a failed, cancelled, or rework-needed task. The message is required so clearing execution or verification evidence has an explicit rework reason. An admitted retry preserves prior execution and verification history, clears the latest verification gate, and moves assigned tasks back to `Assigned` so they can be run or dispatched again. Running tasks must be refreshed or cancelled before retrying, and tasks waiting for human input must be answered first. Invalid causes are rejected with the valid cause names. Omitting `--cause` defaults to `Unknown`: when the conductor applies the intent, it parks the goal in `WaitingForHuman` for a required, non-dismissible cause clarification. Answer with a valid non-`Unknown` cause to resume the original retry automatically.

Changed-context retries are admitted to `SameRole`. When admission prevents another attempt in the same unsuccessful context, the cause selects the following route:

| Cause | Route | Evidence owner / action |
|---|---|---|
| `NewSourceFinding` | `UpstreamImplementation` | Developer |
| `MainDriftConflict` | `UpstreamImplementation` | Developer |
| `NewTestFinding` | `EvidenceLane` | Tester |
| `CriterionEvidenceOwnerMismatch` | `EvidenceLane` | Tester |
| `EnvironmentApparatusFailure` | `EnvironmentalHold` | Human recovery choice; supply environment recovery evidence |
| `ProviderInterruption` | `EnvironmentalHold` | Human recovery choice; supply provider recovery evidence |
| `ContractClarification` | `HumanClarification` | Human clarification |
| `Unknown` | `HumanClarification` | Human clarification; operator retry intents require cause classification first |
| `UnchangedContextRepeat` | `AcceptanceRegate` when no blocking findings remain | Human recovery choice before re-gating; otherwise blocking findings route to Tester, Developer, or human clarification |
| `ProviderBudgetRecovery` | `AcceptanceRegate` when no blocking findings remain | Human recovery choice before re-gating; otherwise blocking findings route to Tester, Developer, or human clarification |

Role routing requires an actionable target task; a missing or cancelled target opens a human recovery choice. `AcceptanceRegate` does not itself restore verification or mark work complete.

### Acceptance and gate reads

`acceptance <goal>` runs the full acceptance gate for a `Verified` goal and attempts to fast-forward the goal branch into `main`; it can change state and journals gate and landing evidence. It also prints an acceptance summary: accepted/not accepted, task counts, open verification, pending human input, and blockers with suggested actions. A passed gate is journaled before the pre-merge criterion-evidence check, so a passing receipt can still be followed by a blocked merge. Cleanup is deferred to the conductor sweep; criterion-evidence intents must be applied by a tick (or the offline intent applier) before merge. Use `gates <goal>` for a read-only task-gate report. `evidence` rolls up execution, dispatch, process, verification, and pending-human-input evidence across every task so the goal can be audited from one command. `stages` maps each SDLC task to a readiness state such as `ReadyToRun`, `InProgress`, `NeedsVerification`, `VerificationFailed`, or `Verified`, with the next command for that stage. `gates` reports whether each task is accepted for completion. `verify-needed` lists only open verification work and prints a suggested command for each task that is not ready, missing verification, or has failed verification. A task gate passes only when the task is completed and its latest verification succeeded. A goal is marked `Completed` only after every task gate passes.

### Operator lessons

`lessons [--applies-to <scope>]` lists active situation-to-rule lessons from the operator lesson store. Add `--all` to include retired lessons or `--json` for structured output. Record an evidence-backed lesson with `lesson record --situation "<situation>" --rule "<rule>" --evidence operator-evidence:<repo path> --actor-kind agent`; quote a reference containing spaces. Optional `--applies-to <scope>` tags can be repeated. Recording queues an operator intent for a conductor tick, prints its id for `operator-intent-status`, and warns when no conductor is active.

### Criterion evidence mappings

`criterion-evidence-map --goal <g> --criterion <brief-number> [--version <v>] <acceptance|operator> <required-scope> <finding-stable-id> <candidate-sha>` queues a candidate-bound ownership mapping for the conductor. `--criterion` uses the 1-based number in the brief, not a positional zero-based index or an obligation id. Copy stable identifiers from the hold's printed command verbatim; commands that take an `<obligation-id>` need that exact id. Before merge, mappings and evidence must match the tested candidate SHA; a stale binding can block merge even after the gate passes.

### Human input

`ask <task-number> <question>` opens a task-scoped human input request. `ask-goal <question>` opens a goal-scoped request when the orchestrator needs clarification that is not tied to one task. `input-needed` lists only pending human input for the current or selected goal, including task context when available, and prints the `answer <request-id> <answer>` command for each open request. `pending` keeps the broader all-goals pending-input view. Model-backed agents, foreground dispatches, and refreshed background dispatches can request operator input by emitting a line that starts with `HUMAN_INPUT:` followed by the exact question; the task and goal pause until the request is answered.

## Dispatch Internals

`dispatch` records work intent and marks the task running. `execute-dispatch <task-number> --confirm-dispatch-start` runs the latest dispatch command synchronously from the recorded working directory, records stdout/stderr/exit code, and marks the task completed on exit code `0` or failed otherwise, unless stdout or stderr includes `HUMAN_INPUT:` and pauses the task for operator input. Add `--confirm-large-paid-subscription-start` when the recorded paid subscription dispatch has a large prompt.

`brief` prints a role-specific prompt for the selected task, including the verification plan and the `HUMAN_INPUT:` directive agents should use when they cannot proceed without operator input. `worker-dispatch` writes that brief under `.orchestrator/prompts` and expands a command template. Supported placeholders are `{promptPath}`, `{goalId}`, `{taskId}`, `{role}`, and `{title}`. This is the generic bridge for local coding-agent CLIs; configure the template for the tool you actually use.

`worker-profile` saves a reusable template by name. `worker-profile-check [name]` validates that saved profile commands are locally resolvable. `worker-profile-export <path>` writes the current profile catalog to a JSON file. `worker-profile-import <path> [merge|replace]` imports another catalog, merging by default or replacing the current catalog when requested. `profile-dispatch` uses a saved profile to create a prompt file and dispatch command. `profile-dispatch-ready` creates dispatches for all currently assigned tasks using one saved profile and reports the generated prompt paths. `subscription-plan` shows each task's effective complexity/model choice, how it maps to `codex-cli` or `claude-cli`, whether the profile exists, whether the executable resolves locally, and whether the task is ready to prepare. `subscription-dispatch` chooses `codex-cli` for assigned OpenAI agents and `claude-cli` for assigned Anthropic agents, passing the selected subscription model explicitly to avoid external CLI defaults. `subscription-dispatch-ready` applies that mapping to all assigned tasks. `start-subscription-ready --confirm-batch-start` combines subscription dispatch preparation with starting every eligible background worker process; add `--confirm-large-paid-subscription-start` when the prepared paid prompt batch is large. The default profile is `local-echo`.

`start-dispatch <task-number> --confirm-dispatch-start` starts the latest dispatch command in a hidden PowerShell process, writes stdout/stderr/exit code under `.orchestrator/logs`, and records the process id. `start-dispatches --confirm-batch-start` starts every running task that has a recorded dispatch and no currently running process, allowing local workers to run concurrently, and reports ready/skipped task reasons. Add `--confirm-large-paid-subscription-start` when starting a large paid prepared dispatch. `refresh-dispatch` checks whether one process has exited; `refresh-dispatches` checks every running background process and reports ready/skipped task reasons. Completed background dispatches record the same verification evidence and task completion/failure as foreground execution, including `HUMAN_INPUT:` pause detection from captured stdout or stderr. Use `logs <task-number> [stdout|stderr|exit|all]` to inspect captured process output through the orchestrator.

`cancel-dispatch` terminates the tracked background process tree and marks the task cancelled.

`cancel-dispatch <task-number> --completion-build-operation <exact-operation-id>` enqueues cancellation of the attached completion-build operation, including after retry or recovery clears the worker metadata. The conductor validates its original dispatch, receipt, child identity and lease owner before acting. Matching terminal build evidence takes precedence over cancellation; unknown identity or unconfirmed termination retains custody. This operation-only path does not complete or cancel the current task. Conductor reconciliation also discovers attached operations independently of `LastProcess` and never restarts their completed workers.

`verify` runs a local command and appends the result to the task history. `verify-manual` appends human-observed pass/fail evidence without running a command. Both update the latest verification shown in `task`, `monitor`, and task briefs. Use `verifications <task-number>` to inspect the retained evidence trail.

## Agent Configuration

`agents` lists the role-to-model assignments used for delegation and `run`. `agent <role> <provider> <model> [name]` replaces the agent for one SDLC role and saves the catalog to `.orchestrator/agents.json`.

Example:

```powershell
dotnet run --project src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj -- agent Developer Anthropic claude-sonnet-4-6 "Claude developer"
```

Valid roles are `Planner`, `Researcher`, `Developer`, `Tester`, and `Reviewer`. Providers must match a registered model provider such as `OpenAI`, `Anthropic`, or `Ollama` for API-backed execution to succeed.

## Model Providers

Without credentials, API-backed execution uses deterministic offline providers named `OpenAI` and `Anthropic`. This keeps orchestration behavior verifiable without network access. Use `subscription-dispatch <task-number>` for subscription-capable agents first; `api-run <task-number>` is the explicit API-backed fallback and refuses subscription-capable tasks once subscription work, model output, or verification evidence exists. Add `--confirm-paid-api-run` in the CLI when intentionally running an OpenAI or Anthropic task through the API. Large paid API prompts also require `--confirm-large-paid-api-prompt` in the CLI. Local Ollama execution does not require those flags.

Set these environment variables to use live API providers:

```powershell
$env:OPENAI_API_KEY = "<api-key>"
$env:OPENAI_MODEL = "gpt-5.2"
$env:ANTHROPIC_API_KEY = "<api-key>"
$env:ANTHROPIC_MODEL = "claude-sonnet-4-6"
```

The OpenAI adapter calls the Responses API. The Anthropic adapter calls the Messages API. Both adapters are covered by offline fake-HTTP tests for request shape, authentication headers, response parsing, and HTTP error handling.

### Ollama (Local Models)

The Ollama provider auto-detects a running Ollama server at startup — no API key required. Install [Ollama](https://ollama.com), pull a model, and the orchestrator picks it up automatically.

```powershell
winget install Ollama.Ollama
ollama pull qwen3:8b
```

Override the defaults with environment variables:

```powershell
$env:OLLAMA_BASE_URL = "http://localhost:11434"   # default
$env:OLLAMA_MODEL = "qwen3:8b"                    # default
```

The Ollama adapter uses the OpenAI-compatible chat completions API, so it also works with other local inference servers (vLLM, LM Studio) that expose the same endpoint. Thinking-model output (e.g. Qwen3 reasoning) is captured as fallback content when the model exhausts its token budget before producing a final answer.

### Smoke Testing

`provider-connections` lists the effective worker catalog and prior observations without probing or writing. `provider-connections check --profile codex-cli` performs one bounded host status check and retains its allowlisted metadata; `--json` uses the versioned `mcg.provider-connections` envelope. Codex uses `login status`, Claude uses `auth status --json`, and Grok/custom profiles show unsupported host probing plus recorded worker evidence or unknown. Host sign-in, selected Claude credential material and historical worker outcomes remain separate, with original UTC times and age. Checks never initiate login, a sandbox or a model request. A report returns exit 0 for all readiness states; invalid syntax/selection or report failure returns nonzero. After activation, record redacted installed-host checks of the configured Codex, Claude and Grok profiles against the promoted build.

Use `provider-smoke [openai|anthropic|ollama]` after configuring one provider to make a live, minimal request and print the provider response, stop reason, and token usage. Omitting the provider tests reachable local Ollama only and does not fall back to paid providers. Use `provider-smoke openai --confirm-paid-smoke` or `provider-smoke anthropic --confirm-paid-smoke` only when deliberately making a paid smoke request. The command skips unconfigured providers and fails if no selected live provider is available. Add a task number, for example `provider-smoke openai --confirm-paid-smoke 4`, to append the successful smoke result to that task's verification history. Use `provider-smoke all --confirm-all` only when intentionally comparing every configured provider.

## Setup Doctor

`doctor` reports:

- whether `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, and Ollama are configured
- whether the app is using live API mode or offline scripted provider mode
- whether every SDLC role has an agent and each agent references a registered provider
- whether saved worker profile commands are resolvable locally through PowerShell

`doctor` does not make network calls. Use `provider-smoke` when you want to prove live model connectivity.

## Semantic Acceptance Judges / Model Functions

`models refresh` updates the workspace inventory from the Codex cache, Grok CLI and Anthropic API when configured. It also probes declared Claude models. `models` reads the saved inventory and shows discovery sources, probe results, availability and roster usage.

`reassign-agent --model` pins a task to an inventory model. Supply `--profile` when the model appears under multiple worker profiles. Goal intake accepts a role option such as `--developer model:anthropic/claude-haiku-5-5@high`. The goal's optional `--profile` applies to all its inventory role selections. An inventory assignment persists across retries and holds if the selected profile loses discovery evidence or the dispatch fails. An explicit roster reassignment replaces it.

`agent-add` requires inventory membership for the supplied models. Use `--allow-unlisted` to add a seat before inventory discovery.

`model-functions` lists the orchestrator's internal model function bindings — models the orchestrator invokes for its own functions such as acceptance judges, not worker agents assigned to goal tasks. `model-function-add <purpose> <lane> <provider> <model> [name]` registers a new binding. Unlike agent role assignments, model functions use an open `purpose` string and are stored under `.orchestrator/model-functions.json`. They compose with deterministic gates — LLM judgment results land advisory and never replace a deterministic acceptance gate.

## Monitoring

`monitor [goal-id]` reports task status counts, pending human input, last timeline event time, and attention items for:

- pending human input
- failed tasks
- failed verification results
- running dispatches
- completed tasks that do not yet have verification evidence

## Autonomous Conductor

The conductor drives a goal through its full lifecycle in discrete, policy-gated steps. Each call to `conduct` advances the goal exactly once; the operator can loop it externally or call it from a script.

```text
conduct <goal-id-prefix> [--policy <Conservative|Permissive|Manual>]
```

### Autonomous execution

For a full SDLC goal, the conductor advances the automatic default Scout worker chain from Planner → Developer → Tester → Reviewer. Scout is the only multi-role intake; goals created earlier with a Researcher task still run.
Workers make edits only in the goal worktree; the orchestrator owns committing verified worker edits.
After review, the acceptance gate runs the configured build and test suite against that worktree.
If the goal is clean and low risk under the active policy, the conductor auto-promotes it by merging to `main` without human sign-off.
Risky landings, failed gates, conflicts, human-input states, or repeatedly troubled attempts escalate to the operator for review instead of landing automatically.

### Lifecycle states

The conductor follows a deterministic state machine:

```
Created → WorkspaceReady → Dispatched → Running → AwaitingVerification
        → Verified → Merged → Recorded → CleanedUp
```

Error states — `Failed`, `Blocked`, and `AwaitingHumanInput` — always escalate to the operator inbox regardless of policy and require human action before the conductor can resume.

At each state the conductor decides `Auto` (proceed) or `Escalate` (pause and page the operator) based on the active policy. Held states (`Dispatched`, `Running`, `AwaitingVerification`) are also `Auto`: the conductor returns immediately and the operator should call `conduct` again after workers have had a chance to make progress.

### Autonomy policy presets

| Preset | Workers | Auto-promote threshold | Merging |
|---|---|---|---|
| `Conservative` *(default)* | 4 | DocsOnly changes only | Escalates for code/build changes |
| `Permissive` | 5 | All change types (DocsOnly → Broad) | Auto for all passing changes |
| `Manual` | 1 | None | Escalates at every step |

Conductor policy currently provides no cost ceiling because the shipped providers do not expose comparable, authoritative spend. Retired budget keys in older policy files are accepted and ignored.

**`Auto`** means the conductor proceeds without human sign-off. **`Escalate`** means the conductor writes a blocker to the operator inbox (and pages Discord) and returns without advancing the state.

The default policy is `Conservative`. Override per-invocation with `--policy`, or persist a custom policy in `.orchestrator/conductor-policy.json`.

### Integration-branch landing

When the goal reaches `Verified`, the conductor runs three gates before promoting to `main`:

1. **Acceptance verification** — runs the configured test/build suite against the goal worktree. A failing suite escalates immediately; no merge is attempted.
2. **Change-risk gate** — classifies the changed files (`DocsOnly`, `Behavior`, `Build`, `Security`, or `Broad`) and compares the risk against the policy's `AutoPromoteRiskThreshold`. If the change is riskier than the threshold, the conductor escalates rather than auto-promoting.
3. **Integration-branch merge** — `LandingExecutor` fast-forward merges the goal branch into `main` via the integration branch. If the engine decides `Escalate` (for example, because the branch cannot be fast-forwarded cleanly), the escalation reason is written to the operator inbox.

When all three gates pass the goal moves to `Merged`, then to `Recorded` (written to `.orchestrator/dogfood-log.db`), then to `CleanedUp` (worktree removed).

### Operator notifications

Escalations are recorded in the local operator inbox: run `operator-inbox` to inspect items and `operator-inbox-ack` to acknowledge them.

## Next Slices

- Add a Windows UI or tray host once the headless behavior is stable.
# Executor admission settings

`executor-set-enabled <existing-executor-id> <true|false> [--operator-actor <actor>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--json]` queues an authenticated workspace intent. The boolean accepts exactly `true` or `false`, case-insensitive. The response identifies the persisted intent and its current disposition; submission is not application. Poll `operator-intent-status <intent-id>` for `Applied` or `Rejected` after the conductor tick. Application requires Mutate authority, rejects steward assurance, rechecks that the executor exists, and uses the existing backed-up, audited atomic settings writer. Conflicting idempotency-key reuse rejects without mutation.

The setting is the executor's JSON `enabled` member in the existing host `remote-lane-executors.json`; absent means enabled. Disabled executors remain configured, addressable by this command and `executor-set-slots`, and visible in `remote-executors` (JSON `admissionEnabled`, text `admission` row) and the Fleet view. Historical-only hosts have no configured admission value. No status query probes a disabled host. See [admission timing and runtime scope](operator-runbook.md#executor-admission).

### Impact replay progress and checkpoints

`impact-replay --limit 2 --out <directory>` retains the existing stdout summary and report names.
Flushed JSON progress goes to stderr: startup, loading, selection, checkout, source/impact analysis,
evidence reading, case completion and cleanup. Each event includes run/attempt identity, UTC time,
monotonic phase/run elapsed seconds, last-progress elapsed seconds and independent input/case counters.
Unknown input totals are null. Requested limit still counts replayable plus unreplayable attempts;
skipped inputs do not consume it. Abandoned selections remain replayable.

A labelled heartbeat during a long phase is emitted at most once per 30 seconds. It updates observation
time, without advancing completed counts or last-progress time. It proves neither progress nor correctness.
Cancellation is cooperative between synchronous operations; the current operation may finish first.

The explicitly chosen output directory owns `impact-replay.checkpoint.db` alongside `impact-replay.json`
and `impact-replay.md`. This versioned SQLite report artifact retains immutable run configuration,
runtime/source identity, completed case outcomes/diagnostics, and owned checkout cleanup state. Each case
commits atomically before cleanup and before the next case. Repeated invocations add new run identities;
they never resume a run. One writer owns an output directory via a transient OS file lease (`.db.writer.lock`, removed on
close/process exit), while independent readers remain available.
The operator retains/deletes the directory as a report bundle; no automatic sweep adopts arbitrary output
paths, and no durable replay state belongs in scratch directories.

`impact-replay --status --checkpoint-file <directory>/impact-replay.checkpoint.db` opens an existing
checkpoint read-only and prints all run identities, counters, errors and cleanup records as JSON.
Missing, corrupt or unsupported databases fail without creation or repair. Stored `Running` or
`Finalizing` displays as `incomplete/unknown`, even with a stale observation timestamp; staleness does not
establish a crash cause or completion. Inspect the last timestamp and monotonic last-progress separately.
A completed checkpoint means reports reconciled and were published and owned checkouts were cleaned;
it is not a safety verdict. Reports name their run/checkpoint, whose state is authoritative for completion.
Failed/cancelled runs retain previously committed cases. If checkpoint persistence fails, the command
fails visibly and reports unconfirmed durability together with the original and cleanup errors.

Before landing, Operator uses a small candidate replay to observe flushed stderr and query committed
cases while it is still running, then reconciles final counts/classifications with the reports. A fast
finished run alone does not supply the required in-flight observation.

## Recorded-round experiments

`experiment-replay` is an operator command for the home orchestrator project. Run foreground commands through `.\mcg-orchestrator.cmd experiment-replay <args>`. For a candidate runtime with explicit repository/project binding, `scripts/Invoke-OrchestratorCommand.ps1` requires an explicit prebuilt `-AppDll`. It does not dispatch workers or invoke models. Developer/Tester test-execution permissions remain unchanged.

1. `experiment-replay import --json` inventories the most recent 100 ended Developer rounds in the last 30 UTC days. The JSON includes `corpusIdentity`, source hashes, linked solo-gate retries, failing test identities and unknown/excluded reasons. Repeating an unchanged import adds zero records. Population selection precedes source copying; only selected goals' gate metadata is scanned. Gate-owner `developerRoundLink` provenance must match the exact task, dispatch, base, candidate and observed main before result/TRX evidence is read or copied. Older receipts without that provenance report `unsupported-history`, distinct from a missing subsequent gate, and remain unknown with zero replayable cases when none are linked. New solo gates record this link only when their owning goal has a unique candidate-producing Developer dispatch with matching main provenance; historical links are never inferred. Source receipts are retained with corpus references under `experiment-replay/evidence`; state lives in the versioned `experiment-replay.db`. Import does not remove shared acceptance evidence, and disposable replay checkouts use the owned temp root.
2. Produce the **read-only, no-code value-bound analysis** using existing `gate-stats cpu` and exact-linked per-gate receipts. Deduplicate failed-gate test CPU, show coverage/exclusions and identify confirmed catchable defects. Successful gates and total gate CPU are not avoidable test CPU. Include candidate procedure costs separately when available. Save an operator receipt with `project`, the import's `corpusIdentity`, positive `optimisticAvoidableTestCpuMilliseconds`, `sourceReceipts` (`identity` file path and `sha256`), and an `analysis` explaining attribution and exclusions. A zero/unknown bound requires an operator decision before expensive replay.
3. `experiment-replay register --value-bound <receipt.json> [--seed <int>] --json` refreshes the inventory at its registration cutoff and checks that the bound covers the identical inventory. It freezes 20 replayable cases, runtime/toolchain/configuration hashes, schedule seed, two warmups per arm, three measured repetitions and the calibration/bootstrap rule. Fewer than 20 cases records `insufficient-corpus`; no historical build starts. Registration is immutable. A stopped registration is retained under `experiment-replay/stops`.
4. `experiment-replay run --registration <id> --json` runs a single project-scoped shadow experiment. It copies no code into main and performs no remote writes. The implementation runtime is isolated from disposable historical candidate worktrees. Restore/build/toolchain prerequisites have separate retained receipts. Each procedure resets its checkout, uses fresh results/temp directories and measures selection, discovery, tests and procedure setup/cleanup in the existing contained job boundary. Priority, power mode, host identity, executable hashes, launch counts, CPU ms, peak memory and wall ms remain in the receipts. Aggregate validity requires recorded suspended-root assignment before resume, a no-breakaway job, a retained accounting handle, confirmed empty-job cleanup and final ledger reads. Exact job totals, CPU and peak are separate from observed executable counts and their explicit nonnegative unattributed residual. Missing or contradictory accounting, including a negative residual, fails closed. Incomplete executable counts are lower bounds; executable-level comparisons are unavailable when either arm is incomplete. Aggregate conclusions use only the job ledger.
5. A/A executes ten randomized pairs of identical union selections across three cases. Absolute signed bias must be at most 5%, and its 95% pair-bootstrap interval must lie within +/-10% of mean A/A CPU. Failure stops interpretation for operator review. After passing calibration, arms A (changed classes) and B (changed plus guarded impact selection) execute sequential randomized pairs. The no-test baseline is analytic zero and is never launched or warmed up. Invalid cases remain visible without replacement; cancellation/deadline leaves the run incomplete. No favorable-result stopping or automatic rerun is supported.
6. `experiment-replay report --run <id> [--json]` reads retained evidence without initializing providers or workers. Reports show absolute A/B costs, case means, B-minus-A differences, 95% case-bootstrap intervals (10,000 seeded resamples), denominators and inconclusive states. Reproduced same-test historical failures form the catch denominator; retry disagreements, unreproduced reds, apparatus/non-test failures and ambiguous linkage remain separate. Reports make no winner, ROI or deployment claim.

Resource receipts record the fixed 10 ms observer interval, PID-plus-creation-time identity key and held-handle job membership checks. Scheduling is independently assessed: the seam applies below-normal priority to the root and checks observed children, without job-wide priority enforcement. Unobserved children leave the registered all-child priority requirement unmet, even with valid aggregate accounting; the runner stops inconclusive. Version 2 reports expose these distinct validity fields. Legacy receipts retain their strict attribution verdict; the original failed warmup remains failed. Before any fresh f88 warmups or pairs, the operator must retain a timestamped prospective protocol amendment with motivation and the new helper identity, after focused verification and bounded real-process confirmation. This change authorizes no expensive comparison or release of the landing hold.

After a completed historical run, `experiment-replay fault --run <id> --spec <faults.json> --json` executes three disposable mutation/control cases separately. The specification is an array of three objects with distinct registered `caseId`s, one each of `shape`: `reflection-signature`, `deleted-assertion-plus-defect`, `renamed-fixture`; each supplies `patchPath` and exact `expectedTests`. The deleted-assertion case also supplies `defectPatchPath`, applied before the assertion-removal patch. Each case runs an unmodified full-reference control, selected mutant A/B and an independent full-reference mutant. The deleted-assertion case additionally runs the incorrect behavior with its original assertion. Patch hashes, seed, candidate identity and oracle receipts are retained. A nondiscriminating oracle is `unsupported/nonpositive`, excluded from catches and misses. Injection supplements history and cannot substitute for a corpus/calibration stop. Existing outcomes cannot be rerun under the same run identity.

Foundation acceptance covers the corpus, registration, replay/accounting and report infrastructure through the unchanged deterministic checks and full acceptance gate on the final candidate, with no gate exemption. The owner-approved foundation/pilot split credits no empirical criterion as passed.

Before interpreting comparisons or adopting optimizations, follow-up backlog item `48be24ecc9744352af3483f015d150c2` under epic `e32a2729` must supply the real eligible corpus, actual same-host paired schedule/accounting, A/A calibration, registered differences and confidence intervals, historical optimistic value bound, historical catch-rate/cost pilot and failure-shaped fault-injection control receipts. The operator must cross-check candidate execution against existing gate apparatus for identical selected tests and reconcile resource boundaries/units. These empirical obligations remain mandatory in the follow-up; they are no longer prelanding prerequisites for this foundation. A compiled command or synthetic fixture result does not establish empirical success.

Independent review remains required before landing. The owner-authorized temporary Codex review exception applies until `2026-11-11T17:00Z`; after that deadline, cross-family review is required again.
