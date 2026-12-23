# Merge-train test CPU profile, 2026-12-23

## Before

The starting revision is `ce8428e2b273b812ca728011179fa09d849b7b02`. The operator reported 83 passing tests at this revision using the worktree's `scripts/Invoke-TestSummary.ps1` and the following filter.

```text
FullyQualifiedName~MergeTrainInconclusiveCulpritIsolationTests|FullyQualifiedName~AcceptanceCohortWorkflowTestsMergeTrain|FullyQualifiedName~MergeTrainFlakeLandingTests
```

The retained `Invoke-TestSummary.ps1` receipt `summary-20261223T190531699-f8c2fb2e/run-identity.json` matches the filter and 83-pass count reported in operator answer `9570920d291343bea649b8708ada6ad2`. The filter also ran nine cases in the `ConfiguredTrunk`, `ManifestEscape`, `TimedOutRerunTrx` and `Verdict` siblings of `AcceptanceCohortWorkflowTestsMergeTrain`.

The durations below sum `UnitTestResult.duration` values by the class in each result's TRX test definition. They describe the target cases in that broader run. The TRX is named in the receipt and has SHA-256 `1eb9390a533cc8365e43b295f2d7c8c19de90b444041f6f79586c7f613ffcb14`.

| Test class | Cases passed | Sum of case durations |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 22 | `00:03:14.4127884` |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 20 | `00:02:27.8630710` |
| `MergeTrainFlakeLandingTests` | 32 | `00:02:53.9238070` |

The same answer supplies these per-class medians from the last ten gates that ran each class. The operator read the `LAUNCH_LOCK_CPU_BY_CLASS` entries in `.orchestrator/acceptance-gate-attempts/*/*.launch-lock-summary.txt` at 13:06 CST on December 23, 2026. These gate measurements represent a separate sample from the local run.

| Test class | Child CPU (s) | Apportioned in-process CPU (s) |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 28.3 | 114.0 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 21.2 | 73.4 |
| `MergeTrainFlakeLandingTests` | 23.9 | 62.1 |

## Dominant cost

Merge-train workspace construction and the Git reads around it are the measured hot path. The operator's retry evidence from 13:47 CST on December 23, 2026 reported the following launches across the last ten gates.

| Test class | Git starts | All starts |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 3,380 | 3,811 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 3,222 | 3,371 |
| `MergeTrainFlakeLandingTests` | 3,732 | 3,744 |

Five of those gates ran culprit isolation. They recorded 175 worktree adds and 175 worktree removals at the merge-train workspace sites, plus 520 rebases. The read sites recorded 510 `LineHistory.TryCreate` rev-list calls, 505 merge-tree calls, 505 diff calls, 325 merge-base calls and 325 other rev-list calls. The named sites account for 608 launches per gate running the class, including 35 train worktree add launches per gate.

The gate ledger measures child CPU and apportions test-host CPU by active class. The retry evidence identifies construction and adjacent reads by launch site. It provides no exclusive in-process CPU measurement for fixture construction, Git funnel reads or the remaining code under test.

## Candidate comparison

The implementation reduces seeded fixture repository preparations before the train is exercised. A preparation creates a seeded fixture and applies its recipe. A scenario receives an independent copy of that recipe. Flake landing prepares all candidate worktrees once for each of its three repository shapes. Cohort workflow shares its prepared three-member train and manifest seeds. Culprit isolation already prepared each recipe once, so its copies now preserve timestamps only for checkout files. Each scenario still constructs and removes its own production train workspaces where the test calls for them.

| Test class | Before, source count at `ce8428e2b` | Candidate, expected count from recipes |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 6 | 6 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 10 | 4 |
| `MergeTrainFlakeLandingTests` | 35 | 3 |
| Combined | 51 | 13 |

Culprit isolation has six seeded recipes. Cohort workflow used one prepared exact-train recipe, four full repository setups and five reduced repository setups. It now uses four recipes: the complete exact train, the full seed, the full seed with manifest and the reduced seed with manifest. Flake landing had 32 cases and three additional control setups. It now has the default, changed-test-path and changed-type recipes. The source-derived candidate ratio is **13 / 51 = 25.5%**. This count excludes per-test copies, production train worktree adds and the standalone culprit reach fixture.

## Candidate measurement command

Use the worktree's script with the baseline filter to keep the run selection comparable. Group the TRX results by exact class name and retain the three requested classes and their parameterized cases.

```powershell
.\scripts\Invoke-TestSummary.ps1 `
    -Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' `
    -Filter 'FullyQualifiedName~MergeTrainInconclusiveCulpritIsolationTests|FullyQualifiedName~AcceptanceCohortWorkflowTestsMergeTrain|FullyQualifiedName~MergeTrainFlakeLandingTests'
```

The candidate writes one `MERGE_TRAIN_FIXTURE_COUNTS` record per class fixture with the successful preparation count, the launch count for production train worktree adds and the number of Git processes started by that class. Record the candidate revision, that run's per-class TRX durations and those counts here once the Tester or conductor supplies the receipt. The post-landing gate metric supplies the CPU comparison.
