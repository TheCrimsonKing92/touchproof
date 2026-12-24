# Architecture

This is the authoritative map of the repository as it exists today. Project inventory is scoped
mechanically to `src/**/*.csproj` for production and `tests/**/*.csproj` for test/support. The
modular-monolith vocabulary later in this document is a proposed target, not a list of assemblies
that already exist.

## Current project topology

The `Direct production references` column records direct `ProjectReference` edges, not transitive
dependencies. `App` therefore lists Providers directly as well as through Infrastructure.

<!-- current-project-inventory:begin -->
| Project | Direct production references | Responsibility | Explicit non-responsibility |
| --- | --- | --- | --- |
| `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj` | none | Domain model, application contracts, deterministic workflow policy, conductor policy types, and current filesystem access through helpers such as `SharedJsonlFile` and policy/document readers. | No database access, child-process execution, network access, provider adapters, CLI, or host composition. |
| `src/Mcg.AgentOrchestrator.Infrastructure.Providers/Mcg.AgentOrchestrator.Infrastructure.Providers.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj` | Concrete model-provider adapters, provider defaults, smoke behavior, and agent-catalog persistence. | No executable composition, conductor lifecycle, or CLI. |
| `src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure.Providers/Mcg.AgentOrchestrator.Infrastructure.Providers.csproj`<br>`src/Mcg.AgentOrchestrator.Execution/Mcg.AgentOrchestrator.Execution.csproj` | Worktrees, build/test integration, and acceptance verification. | No CLI, executable host, or transport implementation. |
| `src/Mcg.AgentOrchestrator.Execution/Mcg.AgentOrchestrator.Execution.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure.Providers/Mcg.AgentOrchestrator.Infrastructure.Providers.csproj` | SQLite persistence, process execution, worker dispatch and artifacts, and verification records. | No worktree, build-environment or acceptance-gate code and no reference to Infrastructure or App. |
| `src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure.Providers/Mcg.AgentOrchestrator.Infrastructure.Providers.csproj` | Headless executable composition root; it contains conductor coordination, CLI, maintenance, provider wiring, and the application contracts. | No ASP.NET hosting or HTTP endpoints, and no reusable domain contracts, provider adapter implementations, or general persistence implementation. |
| `tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj` | n/a | Core policy tests and hermetic repository-documentation contracts. | No infrastructure integration coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj` | n/a | Broad infrastructure and App orchestration coverage, including persistence, workers, worktrees, conductor behavior, and acceptance. | No ownership of the separately scoped CLI or provider-environment suites. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Acceptance/Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.csproj` | `src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj`<br>`src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj` | Focused acceptance execution-owner and invocation-pipeline coverage; references App to exercise native job custody through the production host. | No ownership of broad infrastructure, CLI, or provider-environment coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Execution/Mcg.AgentOrchestrator.Infrastructure.Execution.Tests.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.Execution/Mcg.AgentOrchestrator.Execution.csproj` | Execution persistence, process identity, process launch commit, owned run root registry, sandbox boundary, and build-log coverage. | No ownership of App, broad infrastructure, CLI, or provider-environment coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/OwnerConsole/Mcg.AgentOrchestrator.Infrastructure.OwnerConsole.Tests.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj` | Owner console views, input, refresh, notifications, and question-dialog tests. | Broad infrastructure, CLI, execution, or provider-environment coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/StorageRetention/Mcg.AgentOrchestrator.Infrastructure.StorageRetention.Tests.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj` | Storage retention maintenance, journal compression, resume cursor, attempt, and operator-log tests. | Broad infrastructure, CLI, execution, or provider-environment coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Conductor/Mcg.AgentOrchestrator.Infrastructure.Conductor.Tests.csproj` | `src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj`<br>`src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj`<br>`src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj`<br>`src/Mcg.AgentOrchestrator.Execution/Mcg.AgentOrchestrator.Execution.csproj` | Conductor activation, continuity, gate lifecycle, and successor handoff tests. | Broad infrastructure, CLI, execution, or provider-environment coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj` | n/a | CLI parsing, dispatch, command, and console-view contract tests. | No executable-host ownership or non-CLI infrastructure coverage. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj` | n/a | Process-isolated provider environment and configuration behavior. | No general provider adapter ownership or orchestration coverage. |
| `tests/Mcg.AgentOrchestrator.TestSupport/Mcg.AgentOrchestrator.TestSupport.csproj` | n/a | Shared fixtures and helpers consumed by test assemblies. | It is not a runnable suite and contains no production behavior. |
| `tests/Mcg.ConductorHeapOwnerReport.Tests/Mcg.ConductorHeapOwnerReport.Tests.csproj` | n/a | Tests the standalone diagnostic under `tools/Mcg.ConductorHeapOwnerReport` through a direct project reference. | No conductor runtime behavior or memory optimization. |
| `tests/Mcg.TestAnalyzers.Tests/Mcg.TestAnalyzers.Tests.csproj` | n/a | Tests the MCG0001 analyzer and baseline ratchet and runs manifest-wide wall-clock enforcement. | No build-time analyzer configuration or test scheduling. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/RealProcessShardProbe/Mcg.AgentOrchestrator.RealProcessShardProbe.csproj` | n/a | Executable fixture used to observe real-process shard behavior. | It is not a product host or a general-purpose test runner. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/IsolatedDotnetProbe/Mcg.AgentOrchestrator.IsolatedDotnetProbe.csproj` | n/a | Minimal executable fixture for isolated `dotnet` invocation tests. | It is not product tooling or a standalone test suite. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/ConsoleIoProbe/Mcg.AgentOrchestrator.ConsoleIoProbe.csproj` | n/a | Executable fixture for redirected Console I/O preservation tests. | It is not product tooling or a standalone test suite. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/NativeArgumentProbe/Mcg.AgentOrchestrator.NativeArgumentProbe.csproj` | n/a | Apphost fixture for package-helper arguments and byte streams. | It is not product tooling or a standalone test suite. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/SupervisorLaunchProbe/Mcg.AgentOrchestrator.SupervisorLaunchProbe.csproj` | `src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj` | Executable fixture for Windows launch-authority comparisons and real supervisor handoff lifetime tests. | It is not a product host or a general-purpose test runner. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/WorktreeSerializationProbe/Mcg.AgentOrchestrator.WorktreeSerializationProbe.csproj` | `src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj` | Executable fixture for cross-process worktree creation and deterministically paused git checkout tests. | It is not a product host or a general-purpose test runner. |
| `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Fixtures/LaunchBenchmarkHelper/Mcg.AgentOrchestrator.LaunchBenchmarkHelper.csproj` | n/a | Executable fixture for measuring Windows process-launch strategies. | No product hosting or general test execution. |
<!-- current-project-inventory:end -->

The resulting production graph is:

```text
Core                          -> none
Infrastructure.Providers      -> Core
Execution                     -> Core, Infrastructure.Providers
Infrastructure                -> Core, Infrastructure.Providers, Execution
App                           -> Core, Infrastructure,
                                 Infrastructure.Providers
```

The two other checked-in projects are deliberately outside this census:
`scripts/OrchestratorSqliteTools/OrchestratorSqliteTools.csproj` is a test-referenced SQLite
utility, and `tools/Mcg.HiddenLauncher/Mcg.HiddenLauncher.csproj` is a standalone Windows helper.
The solution and acceptance manifest serve different execution purposes and are not project-
inventory authorities.

## Current state and artifact ownership

Path ownership, persistence implementation, and runtime write authority are separate concerns.
Where the code has no single owner, this table records the gap instead of inventing one.

| State or artifact | Authoritative owner or seam today | Lifecycle and write authority |
| --- | --- | --- |
| Goal/kernel state (`.orchestrator/state.db`) | App's [`OrchestratorWorkspace.Create`](../src/Mcg.AgentOrchestrator.App/Orchestration/OrchestratorWorkspace.cs) composes the database path and assigns it to the positional `OrchestratorWorkspace.SqliteStatePath` record member; Infrastructure's `SqliteOrchestratorStateRepository` implements persistence. | Durable workspace state. Conductor ticks are the normal state writer; operator mutations are queued through typed intents. |
| Run events (`run-events.db`) | `OrchestratorWorkspace` resolves the path; Infrastructure's `SqliteRunEventStore` implements the append store. | Append-oriented run evidence retained and pruned by workspace storage maintenance. |
| Backlog (`backlog.db`) | `OrchestratorWorkspace` resolves the path; Infrastructure's `BacklogStore` owns persistence. | Repository-level durable work inventory spanning individual goals. |
| Collaboration (`collaboration-items.db`) | Infrastructure's `CollaborationItemStore` owns persistence, but it and App's `GoalBoardCommand` independently construct the path. | Durable collaboration items. Current gap: there is no single workspace path property. |
| Operator intents (`operator-intents.db`) | Infrastructure's `SqliteOperatorIntentStore.DatabaseFileName` is the shared filename seam and the store owns persistence. | Durable queued operator requests; the next conductor tick applies them as the goal-state writer and records an outcome. |
| Dogfood log (`dogfood-log.db`) | `OrchestratorWorkspace` resolves the path; Infrastructure's `DogfoodLogStore` owns persistence. | Durable goal-boundary evidence. `DOGFOOD_LOG.md` is only a pointer to this store. |
| Goal worktrees | Infrastructure's `GoalWorktrees` owns creation, lookup, and cleanup below `.orchestrator-worktrees`. | Created for file-touching goals, retained while work is reviewed, then removed after integration or explicit cleanup. |
| Dispatch artifacts | Infrastructure's `WorkerArtifactWriter` writes per-task context, prompts, output, heartbeat, and verification receipts. | Per-dispatch evidence retained under the workspace and later bounded by artifact-retention policy. |
| Acceptance/gate artifacts | Infrastructure's `GoalAcceptanceVerifier` emits gate attempts; App's acceptance coordination and `GoalArtifactRetentionPlanner` coordinate use and retention. | Per-attempt evidence retained for review and maintenance. Current gap: `acceptance-gate-attempts` is repeated as a literal rather than owned by one path seam. |

## Current runtime seams

- **Conductor:** coordination and loop behavior are concentrated in `App/Orchestration`; Core contains
  policy contracts, but there is no Runtime or Conductor production project. This is a currently
  over-centralized App responsibility.
- **Acceptance:** Infrastructure's `GoalAcceptanceVerifier` owns project selection, builds, tests,
  evidence collection, and acceptance checks in one broad verifier; App owns queueing, status,
  landing, and retention coordination. The verifier is presently over-centralized.
- **CLI:** parsing, handlers, persistence runners, and console views live in `App/Cli`; there is no
  CLI production project.
- **Providers:** concrete adapters live in `Infrastructure.Providers`; App still owns registry,
  client, defaults, smoke-runner, and scripted-provider composition.
- **Operator inbox:** App records escalations locally and projects them into the attention queue.
  Typed operator intents remain a separate persistence/control seam.

## Placement rules

Today, add behavior at the seam that already owns its data and invariant: domain contracts and
deterministic policy in Core; external I/O implementations in the matching Infrastructure assembly;
state, process, worker, worktree, and acceptance implementations in Infrastructure; and host-only
composition, CLI, and conductor coordination in App. Extend an existing seam before
creating a parallel path, and do not describe a test assembly as proof that a production boundary
already exists.

### Proposed modular-monolith target (not current assemblies)

This higher-level placement vocabulary is proposed by the architecture-map goal. It does not claim
that the named projects exist today, and it does not silently supersede the pending extraction
slices in [infrastructure-assembly-decomposition.md](infrastructure-assembly-decomposition.md).
That document remains the slice-by-slice execution record; future research must reconcile each
extraction with the compiled dependency graph.

| Target module | Intended placement |
| --- | --- |
| Core | Domain model, stable contracts, and deterministic policy without external I/O. |
| Runtime/Conductor | Goal/task lifecycle, scheduling, conductor coordination, and runtime state transitions. |
| Infrastructure | Persistence, processes, workers, worktrees, build/test execution, and acceptance mechanics behind Core/Runtime contracts. |
| CLI | Command parsing, command handlers, terminal presentation, and CLI-specific application flow. |
| Adapters | Provider and operator-communications integrations with external systems. |
| App composition root | Executable startup and dependency wiring only; it selects modules and adapters without owning their behavior. |

## Canonical guidance

This map owns topology and placement, not operating or governance procedures:

- [Operator runbook](operator-runbook.md)
- [Repository conventions](repository-conventions.md)
- [Role capability matrix](role-capability-matrix.md)
- [Test-design discipline](test-design-discipline.md)
- [Dispositive decision discipline](dispositive-decision-discipline.md)
