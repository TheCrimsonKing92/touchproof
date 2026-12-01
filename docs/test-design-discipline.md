# Test-Design Discipline

<!-- shared-discipline:test-design-discipline -->

Use this guidance when adding or changing tests, especially tests that feed deterministic gates or exercise subprocesses, repositories, databases, or other shared resources.

a. **Deterministic asserted path.** Assert the branch, state transition, output, or artifact that proves the intended behavior; when crossing a real boundary, assert the precondition that proves that boundary is present and selected before relying on its effects.

b. **Seam every I/O boundary.** Put a controllable seam around git, process, filesystem, network, clock, and database access so tests can force success, failure, delay, and malformed responses.

c. **Narrowest layer.** Test the smallest layer that owns the invariant, and reserve real integration coverage for explicit contract tests with named resources and cleanup.

d. **All-or-nothing gate pinning.** Pin admission gates to precise inputs, outputs, and failure modes so partial success, missing evidence, or fallback behavior cannot pass as green.

e. **Parallel-safety declaration.** Declare whether the test is parallel-safe; tests using shared processes, real repositories, real databases, fixed ports, or global state need isolation or a serial collection.

f. **No silent no-ops.** Fail loudly when a dependency was not invoked, a callback was not observed, zero tests ran or matched, a result set is empty, or a cleanup step did nothing.

g. **Never assert on real wall-clock time.** Elapsed real time is a property of the machine, not of the code under test, so an assertion on it encodes "the box was idle" as a correctness condition. Take time from an injected clock/`TimeProvider` and assert the decision the code made (timed-out vs completed, the recorded duration it reported), never `stopwatch.Elapsed < N`. Synchronize on signals — `TaskCompletionSource`, an awaited event, a seam callback — never on `Sleep`/`Delay`. **Timeouts are failsafes, never assertions:** a wait bound exists so a broken test fails instead of hanging, and it must be generous enough that only a genuine hang trips it; if shortening it would change the verdict, the test is asserting on timing and is defective.

h. **Reach the OS only through an injected seam — and never assert on machine-global observations.** Process spawn, kill, and enumeration go through an injectable process host, as with git/filesystem/network/clock/database in (b). Beyond that: a test's verdict must never depend on what else exists on the machine. Whole-machine scans (`Process.GetProcesses()`), the OS PID namespace (PIDs are recycled and shared), user-session services (`dotnet build-server shutdown` tears down MSBuild/Roslyn for every concurrent build), and shared temp roots are all observations no scheduling can make correct — an unrelated process, another lane, or the operator's own conduct loop can satisfy or break them. Scope every such observation to the test's own root, registry, or handle set.

i. **Isolation is the fix; scheduling is not.** If a test can fail because the machine is busy or because something else ran concurrently, it is defective *as a test* — serializing it against other work hides the defect and buys a permanent throughput tax. Fix the test to be independent (seam the resource, scope the observation, inject the clock). Reserve declared exclusive resources for genuinely irreducible session-wide state, name that resource honestly rather than by the xUnit collection that happens to hold it, and treat each one as a standing cost to justify.

j. **Verification must be hermetic — an inherited environment can turn a real failure green.** A variable that exists only when a gate is launched a particular way can silently change the code path under test. Construct every verdict-producing child environment from an explicit allow-list and pin required values such as the repository root; a deny-list is not sufficient because every new behavior switch or credential silently reopens the leak. Whatever is not explicitly controlled is not verified. This is not hypothetical: failure #4 below is a genuine production regression that the gate *passed* on most runs because `MCG_ORCHESTRATOR_HANDOFF_*` leaked from a handoff-spawned conductor into a verification child and suppressed the very startup cleanup the test exists to check. A later deny-list still missed `MCG_ACCEPTANCE_FULL_SHARDS` and `MCG_ACCEPTANCE_CHANGE_SCOPED`, either of which could bypass the build-system-file rule and false-green its regression test. A gate that can be greened by its own launch context is producing evidence about the launcher, not the code.

k. **Name a test for the behaviour it pins, and treat the name as a bounded input.** Use the standard three-part .NET shape — *unit under test, scenario, expected behaviour* — as documented in Microsoft's "unit testing best practices" guidance (Osherove's `UnitOfWork_StateUnderTest_ExpectedBehavior`). Two repo-specific rules follow from it. First, **drop the part the fixture already carries**: a test inside `BackgroundDispatchRunnerTests` must not begin `BackgroundDispatchRunner_`, because the class name is already in the fully-qualified name that filters and reports key on. Second, **budget the identifier at 80 characters**; today p50 is 57 and p90 is 74, so 80 is the existing shape of the suite rather than a new tax, and the 101 methods above it are the outliers to reshape. A name that only fits by chaining five conditions (`..._typed_non_self_committing_provider_exit1_dirty_with_low_integrity_evidence_commits_on_behalf`) is reporting that the test pins five things at once; split it, or move the conditions into a `[Theory]` case label where they belong. Do not add a `DisplayName` that is merely the method name re-punctuated — 2,585 of 3,187 currently are, which doubles the maintenance surface and the diff noise while adding no information; spend a `DisplayName` only when it says something the identifier cannot.

   The reason this is discipline and not style: **a test name is an input to the filesystem.** Lane filters, TRX receipts, and gate heartbeats are all named after the tests and checks they cover, so name length propagates into path length. A four-class focused-evidence request produced a 324-character TRX file name, Windows rejected the component against the 255-character NTFS limit with `ERROR_INVALID_NAME`, and MTP's TRX writer — which does not handle that exception — took the whole test host down with `0xE0434352`. The gate then recorded the host crash as a *test failure* and sent a day of diagnosis chasing the wrong lane. Shorter names reduce the pressure but cannot be the control, because the name that crashed the gate was machine-generated from a filter expression and no naming rule governs it. **Bound generated names where they meet the filesystem, not where they are composed** (`GoalAcceptanceVerifier.BoundFileName`): truncate to a fixed budget and append a stable hash so two long inputs still resolve to two files.

l. **A test earns its authority only by being shown capable of failing.** A test that passes without exercising what it claims to check is worse than no test at all: it consumes the gate's authority while reporting evidence about nothing, and it converts a detected defect into an undetected one. Three separate instances landed in a single day (2026-08-01), each with a different mechanism and the same property. (1) *Ambient short-circuit* — with `MCG_ACCEPTANCE_FULL_SHARDS` inherited, a test asserting the build-system rule passed even if you deleted the rule, because an earlier branch returned first. (2) *Weakened assertion* — a Developer greened a failing test by rewriting its fixture and downgrading `Assert.Equal` to `Assert.Contains`, hiding two live production defects. (3) *Unreached path* — a sandbox hardcoded a project path the fixture never created, so the arrange step threw and EVERY case returned the same failure exit code while asserting against seven different expected codes; separately, the one test pinning the filter mapping was an uninterpolated string that never parsed. In all three the suite was green and honest about what it ran; it simply was not asked the right question.

   The control is a **negative control**: before a test counts as evidence for a gate-relevant behaviour, demonstrate that it goes RED when that behaviour is broken, and record what red looked like. This is the executable form of (a)'s precondition rule — asserting that the boundary is present and selected is exactly what (3) omitted, and asserting it would have failed at the arrange step instead of passing seven vacuous cases. Treat these as smells that demand the negative control be shown explicitly: every parameterized case producing an identical outcome; an arrange step that can throw into the same error channel the assertions read; a test whose expected-value literals change in the same diff as the production code they cover; a stub-driven test standing in for an end-to-end criterion. None of these is banned — each is a claim that must be paid for with a demonstrated red.

   **A control whose arms cannot disagree is not a control — it is a second observation of the same state.** Before recording RED/GREEN, prove the two arms actually ran different configurations. If both produce the same result, that is the finding; do not record it as evidence. Two failure modes seen in practice: the mutation and the measurement landing in different scopes (a `global.json` `test.runner` opt-in was removed in a goal worktree while `dotnet test` ran from the repository root, where SDK configuration resolves from the *current directory* — both arms read the unmutated file and failed identically, and the pair was nearly filed as a valid control); and an arm that never executed at all (a filter matching zero tests, a build that failed before the host launched). Rule (f)'s loud-failure requirement is what catches the second; the first is only caught by checking that the arms differ, so state the mutation and the invocation scope together in the receipt. Symmetrically, a GREEN that reproduces RED's exact error is a defect in the control, not a defect in the code.

   For deterministic guards that consume operator rulings, hold the synthetic verdict constant and remove or change only the typed ruling record for the negative control. This proves the guard keys on authoritative structure rather than accommodating words in model- or worker-authored prose.

   Record each new goal's negative-control receipt in `docs/negative-controls/<goal-prefix>.md`. Never append a per-goal record to this shared discipline file: sibling goal files keep independent evidence independently mergeable. The records already present below are historical and remain here; do not relocate them retroactively. A conductor finding-evidence receipt with typed outcome `negative-control-demonstrated` for the named tests satisfies this record requirement without a per-goal markdown file.

m. **Assert what the code decided, never how far a race got.** Rule (g) forbids asserting on elapsed time. This forbids the disguised form, where the assertion names a *file, marker, pid, or process state* whose existence is decided by the clock rather than by the code. The shape is always the same: the code under test bounds, cancels, kills, or otherwise races something, and the test asserts on that something's **partial progress**. Progress is a property of host speed, so the verdict becomes one too — and unlike a `stopwatch.Elapsed` assertion, nothing in the source looks like time.

   It fails in both directions, and both were live in this repo:

   - **False red — asserting the losing party got far enough.** `FocusedRunner_BudgetExceeded_KillsBuildTreeAndDoesNotRetry` gave the focused runner a five-second budget, then asserted that `descendant.json` existed. That file was written by a nested MTP test host which had to start PowerShell, `git init` and commit, boot a test host, discover tests, execute a fixture, and `Process.Start` a grandchild — all inside the same five seconds the test was asserting the runner would cut short. The arrangement was racing the stimulus it existed to arrange. Six goals' acceptance gates failed on it over 2026-08-13/14 while the runner behaved correctly every time, and it was called flaky for days. The receipts settle it: 5.798s → Failed in one lane, 5.833s → Passed in another, same code, same host, thirty seconds apart.
   - **False green — asserting the losing party had not finished yet.** `Assert.False(process.WaitForExit(100))` claims "still alive", but a busy host satisfies it even for a process that is already dying. It can only fail when the machine is *fast*, which is backwards for a liveness check, and it goes vacuous exactly when the suite is most loaded. Four instances were removed from `WorkerProcessJobsTests`; its source guard prevents recurrence.

   Three rules follow.

   1. **Assert the terminator's record, not the victim's artifacts.** When the contract is "bound it, then clean up", the subject is what the bounding code decided and wrote: termination requested, termination succeeded, state after, lease released, worktree unchanged, exit code, debris absent. The code under test writes all of that deterministically before it returns, so none of it depends on how far the doomed party got.
   2. **The arrangement must complete before the stimulus starts — and be observed to.** Have the fixture publish a readiness signal and the harness block on it, then apply the bound. `DispatchProcessHostTests.BuildGrandchildReapWrapperStartInfo` is the worked example: the wrapper waits on a start marker, and if the marker never arrives it writes a *named* failure file and exits 124, so a slow host yields a distinguishable diagnostic instead of a wrong assertion. Never let setup run inside the bound under test.
   3. **One bound per test.** A test of a *timeout* uses the cheapest subject that can trigger it. A test of a *mechanism* uses a generous, event-gated wait and no short bound. Fused, every mechanism failure reads as a timing failure and every timing failure as a mechanism bug — which is exactly why the budget test absorbed days of misdiagnosis. Splitting it produced a 5.8s budget test and a 0.58s tree-kill test, both deterministic, with no coverage lost.

   **Tells**, each of which demands an explicit justification in the way (l)'s smells do: a test that configures a budget, deadline, or timeout *for the code under test* and also asserts on an artifact produced by the process subject to that bound; any assertion whose passing condition is "has not happened yet"; and a wait bound whose verdict would change if it were **lengthened**, not merely shortened. Rule (g) already catches the shortening case; the lengthening case is what a false-green liveness assertion fails. The source guard's sanctioned exception is an immediately preceding `// test-design-discipline: allow-negative-wait - <reason>` comment; use it only when the wait result is deterministic and the reason names the controlling signal or absence of concurrent producers. Do not evade the guard by hoisting the wait into a local.

n. **A wait bound must cover work proportional to the claim — pick the smallest artifact that can exhibit the behaviour.** Rule (c) says test the narrowest *layer*; this is its runtime-artifact form. When a test bounds a spawned process, everything that process does before satisfying the claim is inside the bound — startup, load, discovery, warm-up. If the fixture hands it a heavyweight artifact for convenience, the bound stops measuring the behaviour and starts measuring the artifact's fixed costs, which are a property of the host. Rule (g) forbids asserting on elapsed time; this forbids the case where the *subject* is so large that a failsafe bound becomes a de facto timing assertion.

   The worked example is `InvokeIsolatedDotnet_reuses_prebuilt_test_assembly_and_dependency_directory`. Its claim is narrow — reuse mode launches a prebuilt executable instead of rebuilding — and its assertions are good, including a probe receipt proving the executable actually ran, which is the guard against a silent no-op producing green gates that executed nothing. But the fixture points the reuse path at the repository's largest test assembly, so a 30-second failsafe had to cover an MTP host launching 83 MB and discovering across ~3,187 test methods to select a handful of probe tests. Under concurrent gate shards it exceeded the bound repeatedly, failing in two unrelated goals whose diffs never touched that path. A minimal purpose-built probe project exhibits the same behaviour with the same assertions and reduces the bounded work to near nothing.

   Two diagnostic traps this case illustrates, both worth naming because an operator hit both. First, **establish what the bound actually encloses before proposing a fix**: the fixture's 83 MB `CopyDirectory` looks like the obvious cost and is entirely *outside* the timed region, so hardlinking it — the intuitive remedy — would not have changed a single verdict. Read the code between the bound's construction and its release. Second, **raising the bound is not a fix when the work does not belong inside it**; a budget raised from 30 to 90 seconds without measuring the actual duration buys headroom against a cost that should have been removed.

   The tell: a test whose subject is a general-purpose real artifact — a full test assembly, a production database, a whole repository clone — where a purpose-built minimal one would exhibit the same behaviour. Ask what the smallest artifact is that can still fail when the behaviour breaks, and use that.

## Acceptance-Criterion Feasibility Pass

Spec refinement checks feasibility before asking how a criterion will be measured or asserted. Treat every acceptance criterion as an obligation of the executing worker role unless it is explicitly moved to the `OPERATOR-OWNED / post-landing` set. A capability-demand criterion is infeasible when the role profile says the worker cannot exercise or observe the required boundary, including concurrent or multiple goals, the live conductor or behavior spanning multiple ticks, whole-host or wall-clock performance, and build/acceptance slots or other sandbox-forbidden operations. Bare words such as `goal`, `host`, `tick`, and `test` are never enough: a rule must match both a capability verb and a resource the role lacks.

Use [`role-capability-matrix.md`](role-capability-matrix.md) to assign the evidence owner before refinement;
the feasibility detector is a deliberately narrow backstop, not a replacement for that authoring pass.

**Name the evidence owner in the brief whenever it is not the executing role, or the goal cannot converge.**
Assigning the owner mentally is not enough: the criterion has to say so in the text a Reviewer reads. A
criterion whose evidence can only exist *after* the role that must attest to it — anything owned by the
conductor, the acceptance gate, or the operator — will be verdicted `not-verifiable` by an honest Reviewer,
and a `not-verifiable` verdict is counted as not-passing. No number of worker rounds changes that; each one
re-derives the same impasse and costs a paid dispatch. Mark such criteria `OPERATOR-OWNED / post-landing` (or
name the conductor as owner) and state where the receipt will be recorded, normally
`docs/negative-controls/<goal-prefix>.md`.

Four goals hit this on 2026-08-14, three of them by different mechanisms and one from a brief written by an
operator who had applied the convention correctly an hour earlier: a Tester requiring a standard-gate receipt
to reach `Verified` while the gate requires `Verified` (a hard cycle, breakable only by an operator closing
the task); an `advisory`, `operator-owned` finding enforced as blocking; a criterion attesting to a gate that
runs after review, enforced at review; and a criterion demanding a measured post-landing acceptance receipt.
In every case the work was complete and correct, the Reviewer explicitly reported no blocker, and the goal
still could not close.

Two corollaries. **Do not ask a role for evidence its capability profile excludes** — the failure mode is
non-convergence, not merely an inefficient round. And **an authorization is evidence too**: granting one in a
clarification answer does not bind the Developer and Reviewer rounds that follow, so record it in the plan and
the goal's negative-controls file. A goal blocked on authorization ran all five roles and produced an empty
diff on 2026-08-14 because the grant lived only in a clarification thread.

**Phrase constraints by intent, not by mechanism — a constraint written as a forbidden mechanism will forbid
necessary work.** "Do not change product behaviour" and "do not modify `src/`" look equivalent when the brief
is written and diverge as soon as the work is real. On 2026-08-14 a goal moving dashboard tests into their own
project carried a `no product code changes` constraint, and creating a new test assembly required two `src/`
registrations that change no behaviour at all: an `InternalsVisibleTo` grant, and a test-impact routing entry
mapping dashboard sources to the new project. **Omitting the routing entry would not have preserved
behaviour** — dashboard source changes would have stopped selecting dashboard tests, leaving a green suite
that no longer asks the question, which is rule (l)'s failure mode arriving through the back door of an
over-broad constraint. State the property to protect and let the implementer determine which edits threaten
it.

Two practical consequences. A worker that stops on a mechanism-phrased constraint is behaving correctly, so
treat that blocker as a brief defect and fix the constraint rather than granting a one-off exception; the
same goal produced three clarification round-trips, each legitimate, each traceable to under-specification.
And when an exception genuinely is warranted, grant it narrowly — then verify it was actually needed rather
than assuming either way. That goal's next round satisfied both blockers in configuration and touched no
`src/` file, and the operator recorded that as the narrower path being sufficient. It was not: the Tester
then showed the routing selected **zero** dashboard tests, and the duplicate assembly identity underneath both
findings still required the `src/` changes. A narrower diff is not evidence of a sufficient one, and "the
mapping was added" is a different claim from "the mapping selects tests" — which is the same
record-versus-world error rule (l) exists to catch, committed here by the operator while writing about it.

An infeasible criterion raises a fixed-HIGH feasibility clarification before any measurement/assertion-shape question for that criterion. Dispatch remains blocked until the operator chooses exactly one disposition: re-scope and re-check the replacement, move the criterion to `OPERATOR-OWNED / post-landing`, or supply a worker-accessible reproducing scenario. The criterion must never silently pass through because a measurement-method clarification was answered. Independently, every worker brief sanctions an honest `BLOCKED` report that names the missing capability or scenario.

This first deterministic table is intentionally closed to those four categories. Network access, production credentials, and cross-repository requirements are known follow-up shapes; add each only with its own capability-demand rule, positive fixture, and measured false-positive receipt.

Negative-control record for goal `fa009044`: the subscription Developer that authored these tests was permitted to run only `Invoke-WorkerBuildCheck.ps1`, not the test host. Therefore no behavioral RED execution receipt was produced in the Developer task, and the successful compile is explicitly not a substitute for rule (l). Before these tests are accepted as gate evidence, the test-capable acceptance lane must record the focused RED results with the detector/service changes absent or disabled, then record the focused GREEN results with them present. This is a blocked evidence obligation, not an inferred demonstration.

Negative-control record for goal `424f2d45`: the subscription Developer was likewise restricted to `Invoke-WorkerBuildCheck.ps1`. The requested RED receipts for the dispatch-classifier and real-process-host tests therefore remain an explicit acceptance-lane obligation: run the focused tests with each corresponding production behavior disabled, record the asserted failure, restore the behavior, then record GREEN. A compile receipt is not a substitute.

Negative-control record for goal `badac7c6`: the subscription Developer was likewise permitted to run only `Invoke-WorkerBuildCheck.ps1`, so no behavioral RED receipt exists yet for `CliAttentionCollidingPrefixesRoundTripShownIds`, `CliAttentionAnswerKeepsPeerIdStable`, `CliAttentionFullCorrelationKeyEscapesTrueCollision`, `CliAttentionSingleTokenTopicShowsRoundTripCorrelationKey`, or `ClarificationBodyUsesPersistedTopicKey`. A test-capable acceptance lane must run those focused tests with the clarification-id resolver/display and persisted-topic-key behavior absent or disabled and retain the failing receipt, then rerun them at the final commit and retain the passing receipt. A compile-only result is not evidence for this obligation.

Negative-control record for goal `809634e8`: the Developer task added slot-busy deferral/classifier, operator-item episode, and `run-event show` regression tests but is restricted to `Invoke-WorkerBuildCheck.ps1`. No behavioral RED execution receipt can be produced in this lane. Before these tests count as gate evidence, the test-capable acceptance lane must run each focused test with its corresponding production branch disabled to record the expected RED (Unhealthy circuit/failed receipt, generic classifier result, missing attention item, and unrecognized command), then run the focused GREEN set. A successful worker build is not a substitute for these four negative controls.

Motivating incidents: goal `6987f4eb` stabilized the flaky ProgressiveReviewSteering / InquiryDispatcher gate churn tracked by backlogs `3d3dbbf4` and `16ba6136`. Goal `f2cdd6d7` then produced 4 failures in a 3,460-test run, and the TRX receipts — not the lane-overlap correlation everyone reasoned from first — gave three *different* causes: two `ParallelAcceptance` tests tripped a fixed ~1s outcome poll (50 × 20ms) used as a correctness bound, which is exactly the defect (g) forbids; a snapshot test correctly caught `taskkill` leaking `ERROR: The process "N" not found.` to stderr because the script piped only stdout to `Out-Null`; and a CLI test caught a real regression from `bc642e02` (moving `backlog-list` to `RequiresKernelBacklogState` silently turned on startup cleanup, since `RunsStartupCleanup` is derived from `SkipsKernelState`) that the gate had been masking per (j). The lesson that generalizes: read the receipt before naming a mechanism — the concurrency story fit the overlap evidence and was wrong about three of the four.

**Enforcement (the point of this section — prevention, not cleanup):** these rules only hold if they are checked mechanically. Add a lint/analyzer that fails the build on: `Process.Start`/`Process.Kill`/`Process.GetProcesses`/`Process.GetProcessById` used directly in test code, `Thread.Sleep`/`Task.Delay` used as synchronization, assertions over `Stopwatch`/`DateTime.Now`/`DateTimeOffset.UtcNow`, and test classes touching `GitCli` or a real DB without an explicit serial-collection marker or documented isolation. For (m), `WorkerProcessJobs_test_sources_reject_negative_wait_assertions` now fails on `Assert.False` wrapping any `WaitForExit`/`WaitForExitAsync`/`SpinUntil`/`Wait`, since a negative assertion over a wait bound is always the false-green shape. The other half needs a heuristic rather than a rule: flag any test method that both assigns a bound constant consumed by the code under test (`budgetSeconds`, `TimeoutSeconds`, a `Deadline`) and asserts on `File.Exists`/`Directory.Exists` for a path handed to a spawned process, and require the author to say which side of the race the artifact is on. For (k), the check is cheap enough to write first: a test that reflects over the test assemblies and fails on any method identifier longer than 80 characters, on a `DisplayName` that collapses to its own method name, and on a `DisplayName` that repeats its declaring class. Ratchet it with a frozen baseline of today's outliers that may only shrink, so the rule binds on new tests immediately instead of waiting for a full rename. Until the remaining analyzer coverage exists, the Reviewer checklist below is the enforcement.

## A test wrapper that exists to avoid a deadlock is an API defect, not a test fix

**(o) If a test needs a wrapper to keep the production API from deadlocking, the API has the
wrong shape.** The wrapper is the test compensating for a design fault, and it costs fidelity at
exactly the point the behaviour is most delicate.

Worked example, goal `69f78bdd`, 2026-08-16. `GoalRefinementTests` produced `output_bytes=0` for
571 seconds across 72 focused-evidence runs — a hang, not a failure, so `tests_executed` came back
`unknown` and no round could surface it as red. Cause: `GoalRefinementGate.EnsureRefined` is
synchronous over an asynchronous provider call
(`GoalRefinementGate.cs:47`, `service.RefineAsync(...).GetAwaiter().GetResult()`). Under xUnit's
`SynchronizationContext` the blocking call owns the context, so the continuation delivering the
provider response can never run.

The accepted fix wraps the call in `Task.Run` and bounds every wait. That is correct for the
round and the hang is genuinely gone. But note what the test now exercises: *calling a blocking
API from a threadpool thread* — a shape **no production caller uses**. The test can no longer
catch a regression in the hold-then-release behaviour it nominally covers, because it is not
driving the production sequence.

Diagnostic questions, in order:

1. Does any production caller invoke this the way the test must? If no, the test is measuring the
   wrapper.
2. Does the API do more than its name says? `EnsureRefined` is three operations — a cheap query
   (is a spec attached), a mutation (sync operator answers into the spec), and a paid provider
   call that can block for the full refinement timeout. A caller cannot tell from the call site
   which it is getting.
3. Is it safe only by accident? Console hosts and ASP.NET Core install no `SynchronizationContext`,
   so this cannot deadlock in production today. That is a property of the current hosting model,
   not of the design, and nothing in the code records the dependency.

The structural fix is to split by intent so the gate cannot block: a pure predicate for "is the
spec attached", answer-sync as its own deliberate step, and attachment owned by the durable
coordinator. Callers then hold the task instead of waiting on a thread — which is the
`consumers_held=true` semantic already recorded in the coordinator's receipt, currently implicit
in a blocked thread and therefore unassertable. The test becomes enqueue, assert held, pump the
coordinator, assert attached: no wrapper, and the same sequence the conductor drives.

Corollary: **prefer bounding a wait to removing it, but treat a bound as a hang detector rather
than a fix.** Bounded waits turn a hang into a red, which is necessary and not sufficient. A test
that still needs a bound to be safe is still describing an API that can block indefinitely.

**(p) A test that would pass with the behaviour broken is not evidence of the behaviour.** Before
accepting any test as proof, name the input that makes it fail. If you cannot, it pins
configuration or documents an intention; it does not demonstrate anything. This is rule (l)'s
record-versus-world error in its cheapest form — asserting on the description of the system
instead of the system.

Three instances on 2026-08-16, all found only by executing what had already been accepted:

- Goal `8ab0a29d`, review finding `MTP-OPTIN-NO-EVIDENCE-01`. The criterion's test loaded
  `Directory.Build.props` and four csproj files with `XDocument` and compared property text. It
  passed whether or not `dotnet test` worked. The executable test alongside it,
  `Native_MTP_dotnet_test_runs_a_repository_project_in_one_step`, was failing the whole time on a
  stray `-maxcpucount:1` that reached the test application's argv.
- Goal `ea3d7766`. A legacy-snapshot recovery path was accepted as resolving "handoff wedges all
  dispatch", guarded by `candidate.Length > VerificationTextBounds.BoundThreshold || !candidate.Equals(...)`.
  Recovery therefore succeeded only when the snapshot fit inside the preview — only when nothing
  had been lost. The receipt validating it necessarily used a short output, so it could not have
  failed. The defect resurfaced three rounds later.
- Goal `e5c18520`. The negative-control document specified a class filter it called singular that
  matched two tests, and a mutation that did not compile. The control could not produce a receipt
  at all, which nobody discovered until the controls were run.

The check is one question, and it is the same one `dispositive-decision-discipline` asks of a
verdict: **would this have failed before the fix?** Answer it with a concrete input, not with "the
test passed". A green run proves the assertion held; it says nothing about whether the assertion
could ever have been red.

Corollary for negative controls: a control whose RED arm fails for an unrelated reason proves
nothing. Record the RED failure *message*, not just the count, and check it against the predicted
one. The four controls on `e5c18520` were only trustworthy because each RED was confirmed to fail
for its stated cause — `Assert.NotEqual` on the slot, the missing adoption message, `LiveMatch`
instead of `DeadOrRecycled`, and the empty occupancy collection.

Related: backlog `dfa78c8d` tracks the same failure applied to closing review findings rather than
to writing tests.

## Cross-Tick Conductor Tests

Use the held-attempt cross-tick fixture only for invariants that are cross-tick by nature: counters, markers, live attempts, deferral bookkeeping, and requeue state that must survive a tick boundary. It is never for convenience and never a substitute for a narrower single-tick unit test. Every such test must carry the `CrossTick` category and a 30-second timeout as a hang detector; assert ordering and state, never elapsed time. `ParallelAcceptanceFairness_LiveOldest_AllowsDeclaredCapacityAcrossTicks` is the worked example. Follow-on coverage for post-loop-stop auto-requeue (`0b81147a`), recovery-marker clearing, stale-dispatch escalation recovery, and the max-duration handoff/rebuild race belongs with each corresponding fix rather than in this harness slice.

## Tautological labels, tests, comments, and UI components are considered harmful.

Retain an artifact when it contributes independently useful behavior, information, or a meaningful constraint. Prefer affirmative guidance describing the surviving contract and current vocabulary. The Pink Elephant Principle is a practical heuristic: repeatedly mentioning a retired concept keeps it salient to humans and agents; it is not a universal empirical claim. Keep specific retired names and removal history in scoped migration/review evidence.

Authors, Planners, Developers, Testers, and Reviewers apply this decision procedure:

1. Name the user/system failure the artifact independently detects or prevents, and the behavior or information that changes if it is removed.
2. If the only answer is that an old name must stay absent or a current name must appear verbatim, delete the artifact or retain the check only as one-time migration/review evidence. Do not add permanent guards solely to memorialize a deleted symbol, file, flag, component, or implementation spelling.
3. For a claimed meaningful boundary, identify the violating behavior, live invariant, and owning seam. Prefer exercising the surviving observable contract there over repository grep, reflection, or exact-source strings. Historical assertions do not become architecture boundaries merely by relabeling them. Replace a removed test only when a distinct surviving contract needs coverage.

Labels and UI components should help a user understand a state, distinction, or action; delete decoration that merely restates its context. Preserve accessible names, necessary units/disambiguation, genuine negative safety and authorization properties, explicit compatibility rejection contracts, and security/architecture boundaries that protect a live invariant. Explicit negative constraints remain appropriate for these boundaries.

Production comments should explain a current invariant, non-obvious rationale, external constraint, or actionable limitation. Remove comments that merely paraphrase nearby code; rewrite obsolete implementation history around its surviving reason. Preserve subtle failure-mode explanations, protocol compatibility, security boundaries, and temporary workarounds with a live reason. Git history and scoped change records carry historical narratives. Inspect the directly related production seam during cleanup and change only clearly redundant or obsolete comments; this is not a mechanical purge.

Keep required deterministic gates, declared test-removal procedures, and independent review intact. Do not automatically replace deleted tests or add self-referential policy tests, source censuses of this policy's wording, or tests asserting the deleted tests' absence.

## Reviewer Checklist

- Reviewers must check new and changed tests against the `test-design-discipline` guidance before judging residual risk and acceptance readiness.
- When a candidate adds or changes a procedure document under `docs/negative-controls/` that names a script, or a script under `scripts/` that a criterion cites as evidence, reviewers must require a committed test that executes the procedure at least to its first receipt in a disposable directory.
- For each new or changed optional parameter, flag, mode, or switch, the Reviewer names the non-test call site as `path:line` that can enable the non-default behavior. Block the review if any such call site is missing.
