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

Culprit isolation has six seeded recipes. Cohort workflow used one prepared exact-train recipe, four full repository setups and five reduced repository setups. It now uses four recipes: the complete exact train, the full seed, the full seed with manifest and the reduced seed with manifest. Flake landing had 32 cases and three additional control setups. It now has the default, changed-test-path and changed-type recipes. Count one preparation each time a test or class fixture seeds a repository and applies its recipe. Per-test copies, production train worktree adds and the standalone culprit reach fixture are outside this count.

## Candidate measurement command

Use the worktree's script with the baseline filter to keep the run selection comparable. Group the TRX results by exact class name and retain the three requested classes and their parameterized cases.

```powershell
.\scripts\Invoke-TestSummary.ps1 `
    -Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' `
    -Filter 'FullyQualifiedName~MergeTrainInconclusiveCulpritIsolationTests|FullyQualifiedName~AcceptanceCohortWorkflowTestsMergeTrain|FullyQualifiedName~MergeTrainFlakeLandingTests'
```

## After

Conductor receipt `finding-evidence-9309ddb0bdb4fbed64bc1802` records focused evidence on `5d3bf51e019c325422e58224c293c99797653115` in `122decd6-0-20261223204452133-ee3de13e366440e78e92cf16c8e508d5.result.json`. The table uses the Tester’s selected batches. Each row sums `UnitTestResult.duration` for the exact class and takes the counters from that batch’s `MERGE_TRAIN_FIXTURE_COUNTS` line. The before column counts seeded preparations from the source at `ce8428e2b` for the same 74 cases.

| Test class | Cases passed | Sum of after case durations | Before preparations (source) | After preparations (observed) | Train worktree adds | Git starts |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 22/22 | `00:04:27.6594772` | 6 | 6 | 35 | 702 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 20/20 | `00:02:24.7886184` | 10 | 4 | 29 | 536 |
| `MergeTrainFlakeLandingTests` | 32/32 | `00:02:06.8255464` | 35 | 3 | 42 | 559 |
| Combined | 74/74 | | 51 | 13 | 106 | 1,797 |

| Test class | TRX filename suffix | SHA-256 |
| --- | --- | --- |
| `MergeTrainInconclusiveCulpritIsolationTests` | `c091f3e4f5cbcadc.trx` | `a31d0c4b00c323ae3d4d87606a1dbf19ab46d382ac93563ea426ca6a5ce1d96b` |
| `AcceptanceCohortWorkflowTestsMergeTrain` | `9f00a447995ca3cd.trx` | `960bae95adfe8ed51308d1651b1cb211e747bc09fec4a0333e5066f4b7c885fa` |
| `MergeTrainFlakeLandingTests` | `6b9cb5982bfc070e.trx` | `67760d5970efa99e4f1b65059f8040e574d1d371555c6271e0a55c0dd72ff1eb` |

The operator's retry ruling directed the Developer to use the Tester's focused run for the after count. Every target case passed, and the repository preparation counter belongs to the fixture for each exact class. Cohort workflow and flake landing each also ran in another instrumented batch, which reproduced their preparation counts of 4 and 3. Counting each class once gives **13 / 51 = 25.5%** of the baseline preparations, below the 50% threshold.

The before durations came from one worktree `Invoke-TestSummary.ps1` run of the baseline filter. The after durations came from separate focused-evidence batches with additional tests, so a duration comparison under the same filter and runner still requires the conductor to run the command above on the candidate. The CPU comparison comes from the post-landing gate metric.
