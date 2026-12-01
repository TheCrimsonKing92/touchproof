# Git funnel fall-through census

The operator recorded this Windows baseline on 2026-11-30 at main commit `25b84badc261840c76c5f161a6a2210a94078b1e`. The run covered nine Infrastructure test classes selected by launch volume. All 275 tests passed in 138 seconds. The recorder captured 1,201 records. [Operator summary and invocation method](funnel-census-summary-20261130.txt) · [Raw recorder TSV](funnel-census-25b84badc-20261130.tsv)

The ranking counts every `launched` row, for a total of 904. It excludes the 297 `served` rows. Each row groups the command and masked token string, with count ties ordered by ordinal token string. The shares in this table use all 904 launches.

| Command | Recorded argument shape | Launches | Share | Cumulative share |
| --- | --- | ---: | ---: | ---: |
| add | `add <value>` | 168 | 18.58% | 18.58% |
| worktree | `worktree <value> --porcelain <value>` | 133 | 14.71% | 33.30% |
| worktree | `worktree <value> <value> <value> <value>` | 108 | 11.95% | 45.24% |
| diff | `diff <value>` | 100 | 11.06% | 56.31% |
| status | `status --porcelain=<value> <value>` | 100 | 11.06% | 67.37% |
| worktree | `worktree <value> -b <value> <value> <value>` | 54 | 5.97% | 73.34% |
| show-ref | `show-ref` | 50 | 5.53% | 78.87% |
| worktree | `worktree <value> --porcelain` | 50 | 5.53% | 84.40% |
| show | `show <value>` | 32 | 3.54% | 87.94% |
| merge | `merge <value> -m <value> <value>` | 28 | 3.10% | 91.04% |
| revert | `revert <value> -m <value> <value>` | 28 | 3.10% | 94.14% |
| merge | `merge <value> <value>` | 8 | 0.88% | 95.02% |
| merge-base | `merge-base <value> <value> <value>` | 8 | 0.88% | 95.91% |
| commit | `commit -m <value>` | 6 | 0.66% | 96.57% |
| revert | `revert <value> <value>` | 6 | 0.66% | 97.23% |
| rev-list | `rev-list <value> <value> <value> <value>` | 4 | 0.44% | 97.68% |
| rev-parse | `rev-parse <value>` | 4 | 0.44% | 98.12% |
| worktree | `worktree <value> <value> <value>` | 4 | 0.44% | 98.56% |
| branch | `branch <value> <value>` | 3 | 0.33% | 98.89% |
| update-index | `update-index <value>` | 3 | 0.33% | 99.23% |
| checkout | `checkout <value>` | 2 | 0.22% | 99.45% |
| status | `status --porcelain` | 2 | 0.22% | 99.67% |
| symbolic-ref | `symbolic-ref <value> <value>` | 2 | 0.22% | 99.89% |
| add | `add -A` | 1 | 0.11% | 100.00% |

## Shape selection

The operator selected `worktree`, `add`, `status`, and `diff`. Those families account for 720 of 904 launches (79.65%) before any exclusions or refusals. The 70% target uses the 904 launches minus calls inside launch-measuring scopes. Newly supported forms keep launching inside `GitLaunches` scopes. The snapshot check alone requires two `worktree`, four `status`, four `diff`, and two `show-ref` launches. The warm replay also measures every call made during its replay of the landing-repair cases. [Snapshot assertions](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MultiRepositoryLandingRepairLaunchBudgetTests.cs#L165) · [Replay scope](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MultiRepositoryLandingRepairLaunchBudgetTests.cs#L39)

| Family | In-process forms | Remaining fallback examples |
| --- | --- | --- |
| `worktree` | `list --porcelain` with optional `-z`, and `add` with an explicit existing branch, `-b` and an explicit start, or `--detach` and an explicit start | Removal, ambiguous refs, occupied destinations, and locked or prunable registrations |
| `add` | One literal regular file in a detached linked checkout | Options, pathspecs, ignore rules, and unsupported checkout state |
| `status` | `--porcelain` and `--porcelain=v2 --branch` for a clean index with simple tracked edits or untracked files | Staged changes, missing tracked files, and ignore rules |
| `diff` | `diff HEAD` when all tracked files and the index match HEAD | Nonempty patches and other argument forms |

## Supplemental trace

The worker enabled `MCG_TEST_INPUT_FIXTURE_GIT_PROBE_TRACE` with `Invoke-TestSummary.ps1 -TestInput` at `079a07e64`. The nine substring filters selected 319 tests and the test runner reported 219 passed and 100 failed. The exact nine classes account for 275 results, of which 176 passed and 99 failed. The failures include Medium-integrity relabeling errors and worktree provisioning failures before snapshot calls. [Redacted worker trace](funnel-probe-trace-079a07e64-20261130.jsonl)

The trace contains 119 records. Within the nine exact classes, 46 records identify 34 `worktree add -b` probes, one `worktree list --porcelain -z`, seven `add` probes, three `update-index --refresh` probes, and one `branch -M`. The trace preserves callers and argument tokens, with `<user-home>` replacing the local home directory prefix in paths. It does not record whether a launch was inside `GitLaunches`, and the failing run did not reach the baseline snapshot probes. It cannot establish the launch-scope exclusion count or the number this candidate serves. Both the serviceable denominator and achieved share need a successful baseline scope count paired with the candidate recorder run. [Probe trace fields](../../tests/Mcg.AgentOrchestrator.TestSupport/HostCapacitySlotGitCensus.cs#L129-L155)
