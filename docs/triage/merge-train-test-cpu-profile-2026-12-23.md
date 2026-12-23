# Merge-train test CPU profile, 2026-12-23

## Before

The starting revision is `ce8428e2b273b812ca728011179fa09d849b7b02`. The operator reported 83 passing tests at this revision using the worktree's `scripts/Invoke-TestSummary.ps1` and the following filter.

```text
FullyQualifiedName~MergeTrainInconclusiveCulpritIsolationTests|FullyQualifiedName~AcceptanceCohortWorkflowTestsMergeTrain|FullyQualifiedName~MergeTrainFlakeLandingTests
```

The retained `Invoke-TestSummary.ps1` receipt `summary-20261223T190531699-f8c2fb2e/run-identity.json` matches the filter and 83-pass count reported in operator answer `9570920d291343bea649b8708ada6ad2`. The filter also ran nine cases in the `ConfiguredTrunk`, `ManifestEscape`, `TimedOutRerunTrx` and `Verdict` siblings of `AcceptanceCohortWorkflowTestsMergeTrain`.

The before column in the [duration comparison](#after) gives the TRX case-duration sums for the 74 target cases in that broader run.

The gate-ledger CPU medians below come from a separate sample of the last ten gates that ran each class. The operator read the `LAUNCH_LOCK_CPU_BY_CLASS` entries in `.orchestrator/acceptance-gate-attempts/*/*.launch-lock-summary.txt` at 13:06 CST on December 23, 2026, and supplied them in answer `9570920d291343bea649b8708ada6ad2`.

| Test class | Median child CPU (s) | Median apportioned in-process CPU (s) |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 28.3 | 114.0 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 21.2 | 73.4 |
| `MergeTrainFlakeLandingTests` | 23.9 | 62.1 |

A per-bucket in-process CPU split cannot be measured in a worker worktree.

## Fixture setup

The change targets seeded fixture repository setup. A preparation seeds a repository and applies its fixture recipe before the train runs. A per-scenario copy gives a scenario its own copy of a prepared repository. The counts cover these two fixture operations and exclude production train worktree adds and the standalone culprit reach fixture.

Culprit isolation has six seeded recipes. Cohort workflow used one prepared exact-train recipe, four full repository setups and five reduced repository setups. It now uses four recipes for the complete exact train, the full seed, the full seed with manifest and the reduced seed with manifest. Flake landing previously prepared a repository for each of its 32 cases and three additional controls. It now prepares all candidate worktrees once per recipe for the default, changed-test-path and changed-type repository shapes.

The retired `f88c7e54` change (`ab26764ec`) used `CohortCandidateTemplate.Copy` with timestamp restoration for every file. The current snapshot restores timestamps only for checkout files. On Windows, each excluded `.git` or `.orchestrator` file avoids two timestamp reads and two timestamp writes.

## Measurement command

The operator ran this command for both measurements in `.orchestrator-worktrees/122decd6` using the script from the measured revision.

```powershell
.\scripts\Invoke-TestSummary.ps1 `
    -Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' `
    -Filter 'FullyQualifiedName~MergeTrainInconclusiveCulpritIsolationTests|FullyQualifiedName~AcceptanceCohortWorkflowTestsMergeTrain|FullyQualifiedName~MergeTrainFlakeLandingTests'
```

## After

Each run overlapped one acceptance gate on the host (`6524248c` before, `078c88e3` after). The operator started the after command at 15:16 CST. Both receipts are under `C:\Users\miles\AppData\Local\Temp\Low\mcg-tests`.

| Run | Measured revision | Retained receipt | TRX SHA-256 | Result |
| --- | --- | --- | --- | --- |
| Before | `ce8428e2b273b812ca728011179fa09d849b7b02` | `summary-20261223T190531699-f8c2fb2e` | `1eb9390a533cc8365e43b295f2d7c8c19de90b444041f6f79586c7f613ffcb14` | 83/83 passed |
| After | `4bed8613fd87f2e63e4886e482ea6e0e645300cf` | `summary-20261223T211854657-d5647f13` | `2e02484dfc8d87a0e50838d65ad29e01c99b310f090d5ac3266280f60fb18aeb` | 83/83 passed |

The duration table sums `UnitTestResult.duration` by exact test class for the 74 target cases. The sums measure case wall-clock time. The post-landing gate ledger supplies the CPU outcome metric.

| Test class | Cases | Before (s) | After (s) | After/before |
| --- | ---: | ---: | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 22 | 194.4 | 75.5 | 0.39 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 20 | 147.9 | 57.1 | 0.39 |
| `MergeTrainFlakeLandingTests` | 32 | 173.9 | 63.6 | 0.37 |
| Combined | 74 | 516.2 | 196.2 | 0.38 |

The before preparation counts come from the source at `ce8428e2b`. The after preparation counts come from the Tester's `MERGE_TRAIN_FIXTURE_COUNTS` lines on `5d3bf51e019c325422e58224c293c99797653115`, whose fixture sources match `4bed8613f`. Conductor receipt `finding-evidence-9309ddb0bdb4fbed64bc1802` records those observed counts in `122decd6-0-20261223204452133-ee3de13e366440e78e92cf16c8e508d5.result.json`.

| Test class | Before preparations (source) | Before per-scenario copies (source) | After preparations (observed) | After per-scenario copies (source) |
| --- | ---: | ---: | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 6 | 15 | 6 | 15 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 10 | 11 | 4 | 20 |
| `MergeTrainFlakeLandingTests` | 35 | 0 | 3 | 35 |

The copy counts come from the fixture call sites. Culprit isolation routes five cases through `WithInconclusiveReachFailure` and ten through `WithTwoInconclusiveFailures` at both revisions. Cohort workflow copied a prepared repository for the eleven exact-train theory rows before and for all twenty cases after. Flake landing now copies a prepared repository for each of its 32 cases and three additional controls.

Culprit isolation still used six preparations while its summed case duration fell from 194.4 s to 75.5 s. `MergeTrainFixtureSnapshot.IsCheckoutFile` skips timestamp restoration for `.git` and `.orchestrator` files, reducing filesystem metadata operations on each copy and plausibly contributing to the drop. The paired runs measure whole-case duration, so the size of that contribution remains unquantified.
