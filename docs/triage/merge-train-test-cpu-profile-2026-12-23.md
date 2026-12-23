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

## Gate launch profile

The operator's retry evidence from 13:47 CST on December 23, 2026 identified merge-train workspace construction and the surrounding Git reads as frequent launch sites. It reported the following launches across the last ten gates.

| Test class | Git starts | All starts |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 3,380 | 3,811 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 3,222 | 3,371 |
| `MergeTrainFlakeLandingTests` | 3,732 | 3,744 |

Five of those gates ran culprit isolation. They recorded 175 worktree adds and 175 worktree removals at the merge-train workspace sites, plus 520 rebases. The read sites recorded 510 `LineHistory.TryCreate` rev-list calls, 505 merge-tree calls, 505 diff calls, 325 merge-base calls and 325 other rev-list calls. The named sites account for 608 launches per gate running the class, including 35 train worktree add launches per gate.

The gate ledger measures child CPU and apportions test-host CPU by active class. Launch counts report how often Git started. They cannot rank fixture construction, in-process Git funnel reads and the remaining code under test by test-host CPU. No exclusive three-bucket CPU measurement was collected, so the largest bucket remains undetermined.

## Fixture preparation comparison

Operator adjudication `2757327bc249479abfbcfb0c5d2fa8bd` approved seeded fixture repository preparations as the unit for the after/before comparison. A preparation creates a seeded fixture and applies its recipe. This count measures fixture setup before the train runs. The production train workspace adds and Git launches in the gate profile use separate units.

A scenario receives an independent copy of its recipe. Flake landing prepares all candidate worktrees once for each of its three repository shapes. Cohort workflow shares its prepared three-member train and manifest seeds. Culprit isolation already prepared each recipe once. The copies still use the file-by-file approach used in `f88c7e54`. On Windows, skipping timestamp restoration for `.git` metadata and `.orchestrator` files saves two timestamp reads and two timestamp writes per excluded file. The paired runs did not isolate the CPU cost of that work.

Culprit isolation has six seeded recipes. Cohort workflow used one prepared exact-train recipe, four full repository setups and five reduced repository setups. It now uses four recipes: the complete exact train, the full seed, the full seed with manifest and the reduced seed with manifest. Flake landing had 32 cases and three additional control setups. It now has the default, changed-test-path and changed-type recipes. Count one preparation each time a test or class fixture seeds a repository and applies its recipe. Per-test copies, production train worktree adds and the standalone culprit reach fixture are outside this count.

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

The preparation counts use the source at `ce8428e2b` for the before column and the Tester's `MERGE_TRAIN_FIXTURE_COUNTS` lines for the after column. Conductor receipt `finding-evidence-9309ddb0bdb4fbed64bc1802` records those observed counts on `5d3bf51e019c325422e58224c293c99797653115` in `122decd6-0-20261223204452133-ee3de13e366440e78e92cf16c8e508d5.result.json`.

| Test class | Before preparations (source) | After preparations (observed) |
| --- | ---: | ---: |
| `MergeTrainInconclusiveCulpritIsolationTests` | 6 | 6 |
| `AcceptanceCohortWorkflowTestsMergeTrain` | 10 | 4 |
| `MergeTrainFlakeLandingTests` | 35 | 3 |
| Combined | 51 | 13 |

The candidate used **13 / 51 = 25.5%** of the baseline preparations, below the 50% threshold. Culprit isolation still used six preparations while its summed case duration fell from 194.4 s to 75.5 s. Limiting timestamp restoration to checkout files is a plausible contributor because it reduces filesystem metadata writes on each copy. The paired runs measure the combined change, so the contribution from copying remains unquantified.
