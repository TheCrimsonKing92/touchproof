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

## Comparable before and after runs

Use the worktree's script for both runs. The trailing dots restrict the selection to the three requested classes and include their parameterized cases.

```powershell
.\scripts\Invoke-TestSummary.ps1 `
    -Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' `
    -Filter 'FullyQualifiedName~MergeTrainInconclusiveCulpritIsolationTests.|FullyQualifiedName~AcceptanceCohortWorkflowTestsMergeTrain.|FullyQualifiedName~MergeTrainFlakeLandingTests.'
```

The conductor's instrumented baseline is pending under decision `32fd85d8fe1443ed8c494f737a7e79c1`. The baseline needs per-class TRX durations and counts of fixture repositories constructed and Git processes started. The dominant cost and its counting unit remain undetermined. The after section requires the same selection and measurement setup, per-class TRX durations and dominant-unit counts, and a combined after/before count ratio of at most 0.5.
