# Acceptance gate resource isolation

## Declared test settings

The optional top-level `testSettings` object in `config/acceptance-manifest.json` supplies literal
name/value pairs to gate test lanes, focused checks and reruns after their environments are sealed.
For example, `"testSettings": { "MCG_TEST_HOST_CAPACITY_SLOTS": "6" }` fixes the test host slot budget.
The shipped manifest declares none, so each host derives its own slot budget. A 2026-11-05 trial pinned 4 slots on the 24-processor conductor host, whose derived default is 3. Two gates showed per-test slot hold rising from 3.8-4.5 s to 5.7-5.9 s, lower throughput per test process (about 0.70 against 0.76-0.79 tests per second), and more first-run timing failures, so the pin was removed. A 24-slot trial earlier was worse still.
Names must match `^MCG_TEST_[A-Z0-9_]+$` exactly; duplicates, lane-owned names (including
`MCG_TEST_SLOT_TIMING_FILE`) and the operator-only `MCG_TEST_INPUT_` namespace are rejected.
Values must be non-empty strings without NUL, CR or LF; they are passed without normalization.
Manifest values override child overrides for those names. Ambient test settings are never inherited.

The operator-owned `remote-lane-executors.json` can overlay those defaults per host. An executor's
optional `testSettings` object applies to its remote lanes; top-level `localTestSettings` applies to
the conductor's local lanes. For example, `"localTestSettings":{"MCG_TEST_HOST_CAPACITY_SLOTS":"3"}`
and an executor's `"testSettings":{"MCG_TEST_HOST_CAPACITY_SLOTS":"2"}` override a manifest pin of 4
on their respective hosts. Both maps use the validation above. Omitted maps and `{}` add no overrides;
explicit `null` is invalid. An invalid executor map disables only that executor with reason
`invalid-test-settings`. An invalid local map prints `LOCAL_TEST_SETTINGS_IGNORED` and retains all
manifest defaults. Ambient values remain ignored.

Settings are captured once per attempt. The lane plan's `laneTestSettings` records each launch's
lane, execution host (`local` or configured executor id), and effective map, including remote-to-local
fallbacks. Remote jobs carry `testSettings` and `testSettingsHost`; local slot-timing ledger rows carry
`test_settings` and `test_settings_host`, including failed runs. Unlaunched or reused lanes get no
launch binding. The plan-level `testSettings` remains the declared manifest defaults. Host maps and
host references are execution metadata: manifest identity, partition reuse keys and receipt candidate
identity continue to depend only on the declared manifest settings.

The lane plan records the complete settings map, including an empty object when none are declared.
Remote jobs carry the same snapshot through the executor's sealed runner and echo it in status.
A missing or different echo for declared settings causes `BindingMismatchTestSettings` and local
fallback. After adopting this engine change, redeploy executor tools before the first experiment;
the goal's own gate still uses its conductor's current engine. Confirm the landed remote status
echo and slot-timing records before comparing experiments.

`exclusiveResourceKeys` in `config/acceptance-manifest.json` are admission constraints for shards in one
`GoalAcceptanceVerifier` invocation. They do not coordinate simultaneous goal gates and therefore cannot
make a host-global resource safe. A host-global resource must have its own cross-process lease or be moved
under a per-process/per-run identity.

The checked-in keys remain conservative until their former lane partners pass the real-process negative
control below. xUnit `DisableParallelization` means a serial collection cannot run alongside **any** other
collection in the same test process. The filter split puts those collections in separate MTP processes that
do run concurrently, and a per-collection key serializes only lanes declaring that same key; it does not
reproduce xUnit's process-wide exclusion. Each row therefore states the narrower cross-process invariant
that must hold before the split is safe. In-process xUnit behavior is supporting design evidence, not proof
that separate MTP processes do not share a resource.

| Collection / current key | Guarded identity and lifecycle | Required cross-process invariant | Source boundary | Adjudication | Required negative control |
| --- | --- | --- | --- | --- | --- |
| `ProcessSpawningHostBound` / `xunit:ProcessSpawning`, `host:ProcessSpawningHostBound` | Breakaway job, console parent, and capture-file classes were red on the executor. | Retain the shared process-spawning key and isolated dotnet fixture lifecycle. | `AssemblyInfo.cs::ProcessSpawningHostBoundCollection`, manifest lane `ProcessSpawningHostBound` | **Local-only.** `host:ProcessSpawningHostBound` must never be listed as machine-local. | Require complete local lane receipts; remote clearance of the `ProcessSpawningSerialized` constraint does not clear these host-bound classes. |
| `CliProcessEnvironment` / no cross-shard key | Process-wide environment variables the persistent-runner and dispatch CLI fixtures overwrite: worker sandbox enablement and dispatch-start suppression. No fixture and no static hook replacement remain. | Environment mutation stays process-local and is restored; every repository root, build storage root, and attention store is per-operation. | `AssemblyInfo.cs::CliProcessEnvironmentCollection`, `CliCommandTests.cs::ClearWorkerSandboxEnv`, `CliCommandTestsPersistentRunnerCommands*`, `CliCommandTestsSubscriptionDispatchCommands` | **Keep unkeyed.** All twelve members select into `Goal lifecycle commands` only, so the collection spans one lane and needs no cross-shard key; environment variables are process-local across MTP shards, which the definition declares with `ProcessLocalTestCollection`. This replaces the cleanup-hook row below. | In the full gate, require nonzero `Goal lifecycle commands` count, complete TRX, restored parent environment, and no dispatch started by a suppressed-start test. |
| ~~`GoalWorktreeCleanupHooks` / `xunit:GoalWorktreeCleanupHooks`~~ | Superseded. Static cleanup-hook replacements became per-operation `WorktreeCleanupContext` ownership, and the GUID-rooted dotnet fixture became an explicit per-operation `DotnetBuildStorageRoot`. | n/a | Removed from `AssemblyInfo.cs` and from both lanes in `config/acceptance-manifest.json` | **Removed.** The guarded state no longer exists, so the removal gate below does not apply to it. What the collection also happened to provide — a bound on how many host-capacity-bound tests ran at once — is not a resource key and is now `HostCapacityTestBudget`. See the goal `5daaa1db` amendment. | n/a |
| `EnvMutation` / `xunit:EnvMutation` | Process environment and other process-wide test seams, restored by per-test scopes. | Environment, current-directory, and static mutations stay process-local and are restored; every path, port, store, or named OS object visible across processes is unique or independently leased. | `AssemblyInfo.cs::EnvMutationCollection`, `WorkerDispatchTestsDispatchPreparation`, `WorkerDispatchTestsModelSelectionEnvMutation` | **Retain.** Environment variables are process-local across MTP shards, but the complete lane membership has not been cleared of fixed paths, ports, or named OS resources. | In a disposable worktree under representative host load, run distinct `EnvMutation` lanes concurrently for 50-100 clean iterations and compare the parent environment before/after; require no fixed-path, process, port, or store leakage. Any flake retains the key; remove no other key in the same change. |
| `ProcessSpawning` / `xunit:ProcessSpawning` | Child processes plus process registries, launcher configuration, temporary repositories, and any endpoints they own. | Every child, PID registry, launcher file, repository, endpoint, and handle has a unique owning run and is drained, joined, and removed before that run ends. | `AssemblyInfo.cs::ProcessSpawningCollection`, `ConductorDriverTests`, `DispatchProcessHostTests`, `ProcessTreeGuiSuppressionTests` | **Retain.** Process creation is not itself shared state, but the broad collection has not been proven free of shared registries, endpoints, or launcher files across real processes. | In a disposable worktree under representative host load, run each former partner-lane pair concurrently for 50-100 clean iterations; require owned-process exit receipts, drained output, no inherited live handles, complete TRX files, and no repository/port/registry residue. Any flake retains the key; remove no other key in the same change. |
| `DotnetBuildSlots` / `xunit:DotnetBuildSlots` | Build-slot locks and artifacts beneath the fixture's GUID root, restored and deleted when the collection process exits. | Every slot path, lock, and artifact resolves below the per-process GUID root, including subprocesses; no execution falls back to the host slot root. | `AssemblyInfo.cs::DotnetBuildSlotsCollection`, `TestCollections.cs::IsolatedDotnetRootFixture`, `DotnetBuildEnvironmentManagerTests` | **P4b: reduced lane remote clearance pending; host-dependent tests stay local-only.** `FocusedRunner_Pass_ExecutesUnderLeaseAndWritesReceipt`, `LockAttribution_restart_manager_names_file_holder`, `ConductorLoopHandoffWindowsLauncherInheritsRedirectedStdoutHandle`, `ConductorLoopHandoffSuppressionFailureStillStartsSuccessor` and `LockAttribution_handle_probe_returns_results_for_real_held_file` carry `Category=LocalHostOnly` in dedicated `DotnetBuildEnvironmentManagerTestsLocalHostOnly*` classes. `ConductorBatchLoopTestsSelfHandoff` also carries the trait and the `DotnetBuildSlotsHostOnly` constraint because it exercises successor survival under the operator-host job hierarchy. Those classes share the `DotnetBuildSlotsHostOnly` xUnit collection and its isolated-root fixture. The constraint shares `xunit:DotnetBuildSlots` with `DotnetBuildSlots` and stays local because it also declares `host:DotnetBuildSlotsHostOnly`. Keep the host key out of both executor resource lists. `LaneIsolatedRootGuardTests` checks the effective lane's isolated collection membership and override clears, with named exceptions for explicit GUID storage, fake-only conductor actions, and the focused runner's GUID child-profile fallback. Owed before an operator edit: a passing focused guard receipt and the P4a ten-gate hold and an accepted remote run of the reduced lane whose executed count, summed with the local-only lane, equals the local count. Remote clearance remains pending until that run is accepted. The 50-100 iteration overlap receipts are not required for adding this machine-local key; they remain required for key removal below. Same-executor overlap is subject to the slots trigger. | In a disposable worktree under representative host load, run `DotnetBuildSlots` with a Balanced lane concurrently for 50-100 clean iterations; require distinct resolved roots, complete TRX files, released locks, and no host-slot artifacts. Any flake retains the key; remove no other key in the same change. |
| `JobAccounting` / `xunit:JobAccounting` | Windows job handles, child PID accounting, slot-pinned gate processes, and environment overrides restored by test scopes. | Job handles/names, PID records, slot files, and child ownership are unique per run, and no child or lease survives its owner. | `AssemblyInfo.cs::JobAccountingCollection`, `JobAccountingRunIdentityEvidenceTests`, `GoalAcceptanceVerifierDotnetBuildSlotTestsSlotGateJobResources` | **P4b: gate-only executor-serialized clearance; operator validation pending.** Listing this key under `executorSerializedResourceKeys` makes gate lanes remote-eligible with one host-wide lock per executor and key across attempts, so no executor holds two remote lane claims for this key at once. The basis is the per-run identity scanner and its single fixture-rooted `arbiter.lock` exception (`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/JobAccountingRunIdentityEvidenceTests.cs:10-15`), the scenario host-root guard (`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalAcceptanceLaneIsolatedRootGuardTests.cs:56-94`), and local fallback for every non-accepted remote outcome (`RemoteLaneCoordinator.RunRemoteAsync/Fallback`, `GoalAcceptanceVerifier.RemoteLanes.cs:383-387`). The operator adds the key only after landing, subject to the accepted remote run and ten-gate check below. Focused evidence and screening ignore this list; `host:` keys never belong in either list. The `GoalAcceptanceVerifier` constraint holds both `xunit:JobAccounting` and `xunit:GoalAcceptanceVerifier`. | Apply the owner-approved five-gate check under Removal gate to the verifier constraint lane; require unique job/process identities, explicit child exits, complete TRX files, and no surviving PIDs or slot leases. Revert the manifest on a collision or overlap-attributed failure. |
| `GoalAcceptanceVerifier` / `xunit:GoalAcceptanceVerifier` | Nested acceptance/build activity and process-wide verifier test hooks under a GUID-rooted dotnet directory. | Verifier hooks stay process-local; nested gates and builds inherit unique roots and leases, restore all ambient state, and leave no host-global child or artifact identity. | `AssemblyInfo.cs::GoalAcceptanceVerifierCollection`, `TestCollections.cs::IsolatedDotnetRootFixture`, `GoalAcceptanceVerifierTests`, `GoalAcceptanceLaneIsolatedRootGuardTests` | **P4b: key machine-local by construction; lane clearance pending.** Verifier hooks are process-local; the git-config writer uses a path-derived mutex (`src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.HermeticGitConfiguration.cs:27`, Windows session-local, narrower than machine-wide). `GoalAcceptanceLaneIsolatedRootGuardTests` guards discovered members of the `GoalAcceptanceVerifier` constraint: an isolated-root fixture collection or a live named exception is required, and unrestored override clears fail. Its build-slot scenario constructor checks resolve both root and nested worktrees to a temporary host root distinct from the repository and ambient live host roots; only paths are compared. Owed before an operator edit: passing focused lane/scenario-guard receipts, and the P4a ten-gate hold with accepted remote executed counts equal to local. The 50-100 iteration overlap receipts remain required for key removal; no separate overlap receipt is required for this key's machine-local identity. Clearing this key alone does not make the lane remote-eligible: every lane key must be listed, and `JobAccounting` remains uncleared (`src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneCoordinator.cs:47-58`). | In a disposable worktree under representative host load, run `GoalAcceptanceVerifier` with a Balanced lane concurrently for 50-100 clean iterations; require distinct roots, nonzero counts, complete TRX files, overlap, restored hooks/environment, and no child or artifact residue. Any flake retains the key; remove no other key in the same change. |
| `ChaosGateGit` / no cross-shard key | Each test creates a repository below a GUID-named temporary directory and deletes it in its fixture lifecycle. | Every repository and temporary root is unique, and no test mutates global git configuration or process current directory. | `ChaosGateTestBase.cs::CreateSeededRepo` | **Keep unkeyed.** Source establishes per-test repository identity; no global git configuration or current-directory mutation is part of the base fixture. This remains subject to the full-gate contamination check. | In the full gate, require a nonzero count for ChaosGateGit classes in their Balanced lane, complete TRX, independent repository roots, and no global-git/current-directory drift. |
| `ProviderEnvironment` / no cross-shard key | The extracted ProviderEnvironment assembly restores provider variables by scope; probe servers bind loopback port `0`, while connection-refused probes temporarily release an OS-selected port before use. | Provider variables stay process-local and are restored; a port identity remains owned from allocation through observation, or the test tolerates reassignment without changing its verdict. | `ProviderEnvironment/AssemblyInfo.cs::ProviderEnvironmentCollection`, `ProviderEnvironment/ProviderProbeTests.cs::ProbeServer.StartAsync`, `ProviderEnvironment/ProviderEnvironmentTestSupport.cs::GetAvailablePort` | **Keep unkeyed.** The extracted project runs on the verifier's sequential project-check path, outside the parent lane scheduler that consumes `exclusiveResourceKeys`; its assembly-local `DisableParallelization` still protects the two provider classes from each other. Cross-project admission remains goal `780f1790`. | In the full gate, require the separate provider project check to execute 18 nonzero tests with complete TRX, unique owned endpoints, restored variables, and no listening socket after completion. |

## P4b executor slots decision

Keep two slots per executor for `xunit:DotnetBuildSlots` once the reduced lane passes the summed-count remote clearance above, and
`xunit:GoalAcceptanceVerifier` once its guard receipts and lane eligibility are satisfied.
A key in `executorSerializedResourceKeys` is remote-eligible for gate lanes only. The coordinator takes a
host-wide lock per executor and key, across attempts, before taking a slot; no executor holds two remote
lane claims for the same serialized key at once. Focused evidence and screening ignore this list and
continue to use `machineLocalResourceKeys` only. `host:` keys must never go in either list.

The `xunit:JobAccounting` clearance rests on bounded source evidence: the per-run job/PID/slot identity
scanner with its single remaining fixture-rooted `arbiter.lock` exception
(`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/JobAccountingRunIdentityEvidenceTests.cs:10-15`);
the scenario host-root guard proving temporary roots rather than repository/live-host state
(`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalAcceptanceLaneIsolatedRootGuardTests.cs:56-94`);
and local fallback for every non-accepted remote outcome, including remote red, incomplete TRX, binding
mismatch, lease expiry, unreachable execution and undeclared NotExecuted tests
(`RemoteLaneCoordinator.RunRemoteAsync/Fallback`, `GoalAcceptanceVerifier.RemoteLanes.cs:383-387`).
The lock lasts for the host claim: after lease expiry or timeout, an abandoned remote job may outlive it;
queued-job cancellation is best effort (`RemoteLaneCoordinator.RunRemoteAsync/Fallback`).

Only after landing may the operator back up the runtime executor configuration and add
`"executorSerializedResourceKeys": ["xunit:JobAccounting", "xunit:GoalAcceptanceVerifier"]` for the
post-landing executor-clearance check. Over the next ten gates, require an accepted remote run of each of
`Goal acceptance build slots A`, `Goal acceptance build slots B` and `Goal acceptance build slots C`
with executed count equal to its local count, no `not-eligible-exclusive-resource` row naming those
lanes, and no remote red attributable to them; revert to the backup otherwise. Clearance remains pending
until that remote run is accepted. This placement does not remove a manifest key: the 50-100 iteration
overlap receipts remain required for other removals; the dated owner decision below governs this split.

## Removal gate

**2026-11-03 owner decision.** The owner chose to validate key removals in real gates instead of the
50-100 iteration gate. The first such removal, `machine:GitHeavyLanes` (goal `bfe025bf`), passed five
gates (04:05-06:16Z) with lane medians and p90 lower and no overlap-attributed failures. This goal applies
the same approach to `xunit:JobAccounting` for `Goal acceptance build slots A`,
`Goal acceptance build slots B` and `Goal acceptance build slots C`: compare the next five gates,
confirm overlap and check for remote job-name or slot collisions, with a manifest-only revert on failure.
`Goal acceptance verifier` retains `xunit:JobAccounting`.

Remove at most one key per change. Before removing it, run its former partner lanes concurrently for 50-100
clean real-process iterations in a disposable worktree under representative host load, then run one full
acceptance gate (currently 17 parent shards plus the ProviderEnvironment project check). Every run must
record the exact commit, start/end intervals proving overlap,
nonzero test counts, complete TRX paths, exit codes, and cleanup evidence. Any flake, zero-test run, missing
receipt, nondeterminism, or leaked repository, environment, process, port, slot, job, or filesystem state
retains the key. Unit-test timing and stub runners do not satisfy this gate.

The baseline for comparison is goal `a9920536`: 18 shard verdicts, 2,244,894 ms total shard work, and
595,660 ms wall clock. Post-change performance remains unclaimed until the real acceptance workflow records
the corresponding receipt.

### Baseline receipt

The clean `a9920536` acceptance run on 2026-08-09 produced these shard durations:

| Lane | Duration (s) | Lane | Duration (s) |
| --- | ---: | --- | ---: |
| Worker dispatch fixtures | 354.0 | Goal worktree cleanup | 327.3 |
| Goal acceptance build slots (since 2026-11-03 split into A, B and C) | 326.0 | Goal lifecycle commands | 248.4 |
| Process spawning | 230.2 | Dotnet build slots | 201.2 |
| Remainder | 176.6 | Remainder balance A | 136.6 |
| Chaos gate | 75.1 | Worker profiles | 45.8 |
| Remainder balance B | 33.1 | Goal acceptance verifier | 30.5 |
| Cli | 11.4 | Provider environment | 11.3 |
| Conduct watch sweep scoping | 10.0 | Worker sandbox planner | 9.3 |
| Dashboard validation | 9.2 | Worker shell | 9.1 |

The four longest measured exclusive-resource chains were:

```text
xunit:GoalWorktreeCleanupHooks  Goal worktree cleanup 327.3s + Goal lifecycle commands 248.4s     = 575.7s
xunit:EnvMutation               Worker dispatch fixtures 354.0s + Worker profiles 45.8s          = 399.8s
xunit:DotnetBuildSlots          Dotnet build slots 201.2s + Remainder 176.6s                     = 377.8s
xunit:JobAccounting             Goal acceptance build slots (since 2026-11-03 split into A, B and C) 326.0s + Goal acceptance verifier 30.5s = 356.5s
```

Since the 2026-11-03 split, the three build-slot lanes no longer share this key with the verifier.

### Goal `6bb531ff` lane-composition amendment

The table above remains the measured **before** receipt. This candidate separates tests by resource ownership
without removing `xunit:GoalWorktreeCleanupHooks`:

- `Cli` gains 84 source-declared goal-lifecycle test attributes. The 24 hook-owning attributes plus 280 tests
  selected from the lane's other class families stay in `Goal lifecycle commands` (388 old-lane attributes in
  total). Three of the moved tests that create build leases use the process-local `IsolatedDotnetRoot` fixture
  collection and assert cleanup success; they do not rejoin the cross-process key.
- `Goal worktree parallel` owns the 8 `GoalWorktreeTestsCreationResolution` and 16
  `GoalWorktreeTestsSqliteTooling` attributes and declares no exclusive key. The remaining 125 source-declared
  worktree-cleanup attributes stay in `Goal worktree cleanup`.
- Until the operator-owned receipt exists, the manifest apportions the old measured lane values by those
  source-declared memberships: `Cli` 65.2s (its measured 11.4s baseline plus the moved share) /
  `Goal lifecycle commands` 194.6s and
  `Goal worktree parallel` 52.7s / `Goal worktree cleanup` 274.6s. These are scheduling estimates, not a
  measured performance claim. Their pre-split aggregates remain 259.8s and 327.3s (rounding aside).

The provisional keyed chain is therefore `194.6 + 274.6 = 469.2s`, versus the measured 575.7s before chain.
Acceptance must replace the four provisional lane estimates with `PHASE_PROGRESS`/`shard-complete` values and
report the actual keyed-chain reduction. A small or absent measured reduction closes this slice without
re-architecting the retained cleanup-hook dependency.

### Post-change comparison method

The operator-owned acceptance run must record the exact commit and retain every manifest-declared parent
`shard-complete` line, each separate extracted-project check receipt, the `phase=shards-complete elapsed_ms`
line, and the terminal `EVIDENCE_END duration_s` line. First verify that every named lane and extracted project
emitted a successful gating verdict. Sum the parent-shard elapsed values for parent-shard work and record the
extracted checks separately; reconstruct every exclusive-key chain from the manifest and the parent shard
values. The shard-phase
wall clock is `shards-complete elapsed_ms`; `EVIDENCE_END duration_s` is the end-to-end cross-check and must
not be substituted for the shard-phase number.

For a direct like-for-like comparison, subtract the baseline wall clock: `postWallMs - 595,660`. Because
test durations can move between runs, also compare normalized scheduler overhead:

```text
baselineCriticalChain = 327,300 + 248,400 = 575,700 ms
baselineSchedulerOverhead = 595,660 - 575,700 = 19,960 ms
postSchedulerOverhead = postWallMs - postLongestExclusiveChainMs
```

A post-run overhead below 19,960 ms is an improvement; above 19,960 ms is a regression. A lower direct wall
clock with materially less than 2,244,894 ms of shard work is workload drift, not sufficient performance
evidence. Any missing/failed lane, incomplete receipt, or cleanup failure is a correctness regression
regardless of timing.

No exclusive key or shard-cap setting changed in this goal. Key-aware admission can remove only avoidable
idle time above the retained critical chain. With baseline durations, its predicted effect is therefore
between 0 and `595,660 - 575,700 = 19,960 ms` saved (at most 3.35%), for a shard-phase wall clock between
575,700 and 595,660 ms. A materially larger saving would require changed lane durations or a broken chain
and must be reconciled from the per-shard receipt rather than attributed to this scheduler change.

### Goal `5daaa1db` amendment: measured overlap cost, cause not established

Removing `xunit:GoalWorktreeCleanupHooks` and its collection let `Goal lifecycle commands` and
`Goal worktree cleanup` overlap, and let the cleanup lane's own classes overlap each other for the first
time. The first full gate at that candidate failed one test and produced almost no wall-clock gain.

Measured from the two lane receipts, same lane filter:

```text
baseline  operator-gate-20260907225105071 ...goal-worktree-cleanup.trx  213 cases, summed 1305.2s, serial
candidate 5daaa1db-0-20260912152523352    ...goal-worktree-cleanup.trx  232 cases, summed 12925.7s, wall 1237s
per-case candidate/baseline ratio over the 125 cases at or above one second in the baseline:
  median 10.53x, mean 12.05x, min 2.09x, max 40.45x
Cli_acceptance_lands_after_transient_state_write_lock_releases: 3.5-11.8s across five baseline
  receipts, 100.0s at the candidate, of which 60s was its own WaitAsync hang guard expiring.
```

That is the whole of what the receipts establish: per-operation ownership made these cases overlap, and at
this concurrency each case took about ten times as long while the lane wall clock moved 1305s to 1237s —
5%. The two runs are not a controlled comparison. They differ in case count (213 against 232) and in
concurrency at the same time, they were taken on an unmeasured host with the gate already running up to
`maxConcurrentShards` test processes at once (each at xUnit's default `maxParallelThreads` of
`Environment.ProcessorCount`), and no serialized-versus-concurrent run at a fixed case set and fixed
concurrency was taken. Host load and a remaining contention path in these fixtures — git subprocesses,
worktree file I/O and SQLite — are both consistent with these numbers, and nothing here separates them.
No cause is claimed and no host threshold is asserted. Settling it requires the controlled comparison in
the criterion 6 paragraph below, run at a recorded concurrency over one case set.

`HostCapacityTestBudget` bounds how many host-capacity-bound tests run at once inside one test process:
one slot per eight logical processors, clamped to `[2, 4]`, overridable with
`MCG_TEST_HOST_CAPACITY_SLOTS`. `HostCapacityBoundTestBase` takes a slot for each test body, and the
`GoalWorktreeTestBase` and `CliCommandTestBase` families derive from it. It is a bounded load cap adopted
while the cause is unestablished — its own value is unproven until that comparison runs, and its
`[2, 4]` clamp is a conservative default, not a measured host limit.

This is deliberately **not** an exclusive resource key and **not** a nonparallel collection:

- It admits several tests at once and imposes no ordering, so it protects no shared state and cannot
  substitute for either mechanism. Fixtures that mutate process-global state keep their collection.
- It is per-process, so it makes no cross-process claim. The rows above still govern that question.
- It caps load, so it can only reduce overlap, never introduce an interleaving that did not already occur.

Criterion 6 stays open and operator-owned, and is unmet at the current candidate. The predeclared
comparison is: rerun both lanes at the delivered candidate with `MCG_TEST_HOST_CAPACITY_SLOTS` and shard
concurrency held fixed across the compared runs, and report commit identity, runner class, per-lane
start/end, selected counts, summed case seconds and actual overlap, noting any case-count difference that
limits comparability. Delivery requires a demonstrable reduction in the affected serial critical path. The
5% above is the number that must improve; the removed attributes are not themselves the result. The
focused receipt at 4a96f18f (121/121 over the caller-correction, host-capacity and landing-lock classes)
is focused evidence of those classes only and contributes nothing to this criterion.

## Isolation by class trait

Declare `[Xunit.Trait("Isolation", "ConstraintName")]` on a class that needs a configured
constraint. Classes without an Isolation trait join the eight-lane Balanced pool. Each
constraint has its own reserved resources and lane count. The gate keeps xUnit collections
together and packs each destination using the last five attempts of class-duration history.
One class has at most one distinct Isolation value. A constraint may hold several resources,
and the scheduler serializes any lanes that share a resource. The existing three
`ProcessSpawning` lanes carry no exclusive keys.

Local Infrastructure partitions select `Isolation=ConstraintName` or
`Isolation!=ConstraintName` through the managed MTP runner. Remainder includes the former
Chaos gate slice. The candidate's gate plan records generated constraint lanes and their
membership.

## 2026-11-04: Remainder joins the balanced pool (historical)

The shipped pool now has eight lanes and explicitly lists `Remainder` in
`poolEligibleLaneNames`. This is the smallest mechanism that preserves the raw filter contract:
removing Remainder's `Category!=HostIntegration` clause would also remove it from the local
Remainder partition, whose runner reads the manifest lane filters directly. Explicit eligibility
leaves those filters, focused evidence, membership diagnostics and owner console inputs unchanged.
Structural coverage continues using the expanded lanes and the existing scanner complement.

Eligibility cannot override resource keys, owned collections or build-system requirements, and
each eligible lane's trait exclusions must already be supplied by the pool. `IsConstrained` is
unchanged. Isolated process spawning A and B and Remainder merge train and ratchet remain
standalone. Every generated pool lane and the residual still exclude HostIntegration; resource
keys, the five-attempt history window and residual behavior are unchanged.

The objective's measurements at main `f0959b4a3` motivate this change: gate attempt
`fc422919-0-20261104191831468` took 1,668 s, with Remainder running from about 41 s to 1,604 s
after every other lane had finished. Its median rose from 680 s before 2026-10-29 to 1,527 s
since 2026-11-04 05:45Z, while its test count grew from roughly 15,400 to 19,700 and summed
test time roughly doubled. The attempt recorded 1,598 s holding three host-capacity slots,
189 s waiting, and 15,725 test-seconds (effective parallelism about ten). Its manifest estimate
of 415.6 s understates the observed roughly 1,560 s span. These are supplied measurements,
not a new controlled experiment or proof of a contention mechanism.

The one-time coverage identity change from Remainder joining the pool is expected.
`ResolveIdentity` still flattens the pool: changing only `laneCount` leaves its coverage lanes
unchanged, although the effective acceptance plan hash includes pool settings and changes.
The new layout takes effect in gates after adoption; this goal's gate uses the conductor's
current engine. Acceptance owns execution of the committed placement and identity regressions.

After adoption, the operator compares five home gates with the preceding five for gate wall,
longest lane, and local versus remote lane counts. The expected long pole is Isolated process
spawning B or a Balanced lane at roughly 1,000-1,100 s; this remains an unverified expectation.
If gates get slower or host pressure rises, revert only the manifest pool settings: remove
`poolEligibleLaneNames` and restore `laneCount` to four.
